using System.ComponentModel;
using Microsoft.Win32;

namespace DimensionalRadio.Core.Lighting;

/// <summary>
/// 精粤主板灯控后端，兼容两代内置 USB 灯控：
/// V1（0416:A125）用 302 字节 HID 特性报告逐灯写两路 ARGB，每路最高按 100 颗灯珠处理；
/// V2（1A86:E30B）只用 HID 命令切静态灯效，整区显示一个颜色。V2 要让每颗灯珠不同色必须额外开 CDC 串口，
/// 官方也没给出现成协议文档，所以这里先不做。
/// 协议参考 OpenRGB 的 JGINYUEInternalUSBController / JGINYUEInternalUSBV2Controller。
/// </summary>
public sealed class JginyueLightingBackend : IDisposable
{
    private const string LogTag = "精粤灯效";
    private const ushort V1VendorId = 0x0416;
    private const ushort V1ProductId = 0xA125;
    private const ushort V2VendorId = 0x1A86;
    private const ushort V2ProductId = 0xE30B;
    private const int V1ZoneCount = 2;
    private const int V1LedsPerZone = 100;
    private const int V1FeatureSize = 302;
    private const int V2ReportSize = 64;

    private readonly object _gate = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;

    private bool _enabled;
    private bool _active;
    private bool _disposed;
    private bool _loggedUnavailable;
    private long _nextConnectAttemptAt;
    private WebLedFrame? _latestFrame;
    private bool _dirty;
    private JginyueDevice? _device;

    public JginyueLightingBackend()
    {
        _loop = Task.Run(() => LoopAsync(_cts.Token));
    }

    public string StatusText => !_enabled ? "未启用" : _device is not null ? "已连接" : "未检测到精粤灯控设备";

    public void Configure(bool enabled)
    {
        lock (_gate)
        {
            if (_disposed || _enabled == enabled) return;
            _enabled = enabled;
            if (_wake.CurrentCount == 0) try { _wake.Release(); } catch { }
            if (!enabled)
            {
                _latestFrame = null;
                _dirty = false;
            }
            else
            {
                _nextConnectAttemptAt = 0;
            }
        }
    }

    public void SetActive(bool active)
    {
        lock (_gate)
        {
            if (_disposed || _active == active) return;
            _active = active;
            if (_wake.CurrentCount == 0) try { _wake.Release(); } catch { }
            if (!active)
            {
                _latestFrame = null;
                _dirty = false;
            }
            else
            {
                _nextConnectAttemptAt = 0;
            }
        }
    }

    public void Send(WebLedFrame frame)
    {
        lock (_gate)
        {
            if (_disposed || !_enabled || !_active) return;
            _latestFrame = frame;
            _dirty = true;
        }
    }

    private async Task LoopAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {

                bool shouldRun;
                long nextAttempt;
                lock (_gate)
                {
                    shouldRun = _enabled && _active && !_disposed;
                    nextAttempt = _nextConnectAttemptAt;
                }

                if (!shouldRun)
                {
                    ReleaseDevice();
                    await _wake.WaitAsync(token);
                    continue;
                }

                await Task.Delay(120, token);

                if (_device is null)
                {
                    if (Environment.TickCount64 >= nextAttempt) Connect();
                    continue;
                }

                WebLedFrame? frame = null;
                lock (_gate)
                {
                    if (_dirty && _latestFrame is not null)
                    {
                        frame = _latestFrame;
                        _dirty = false;
                    }
                }

                if (frame is null) continue;

                try
                {
                    ApplyFrame(_device, frame);
                }
                catch (Exception exception)
                {
                    ReleaseDevice();
                    ScheduleRetry(exception);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常退出。
        }
        catch (Exception exception)
        {
            RadioLog.Warn($"{LogTag}：后台线程异常", exception);
        }
        finally
        {
            ReleaseDevice();
        }
    }

    private void Connect()
    {
        var interfaces = HidDeviceApi.Enumerate();

        if (TryConnectV1(interfaces)) return;
        if (IsJginyueBoard() && TryConnectV2(interfaces)) return;

        ScheduleRetry();
    }

    private bool TryConnectV1(List<HidInterfaceInfo> interfaces)
    {
        var candidates = interfaces
            .Where(item => item.VendorId == V1VendorId &&
                           item.ProductId == V1ProductId &&
                           item.FeatureReportLength >= V1FeatureSize &&
                           item.OutputReportLength >= 16)
            .ToList();
        if (candidates.Count == 0) return false;

        Exception? lastError = null;
        foreach (var candidate in candidates)
        {
            IntPtr handle = IntPtr.Zero;
            try
            {
                handle = HidDeviceApi.Open(candidate.Path, overlapped: false);

                var outputLength = Math.Max(16, candidate.OutputReportLength);
                for (var zone = 1; zone <= V1ZoneCount; zone++)
                {
                    // 0x05：设置灯带参数。第 5 字节置 1 让固件进入直连模式。
                    var header = new byte[outputLength];
                    header[0] = 0x05;
                    header[1] = (byte)zone;
                    header[2] = V1LedsPerZone;
                    header[3] = 0x01;
                    header[4] = 0x00;
                    header[5] = 0x01;
                    HidDeviceApi.Write(handle, header, outputLength);
                }

                var device = JginyueDevice.ForV1(handle, Math.Max(V1FeatureSize, candidate.FeatureReportLength));
                handle = IntPtr.Zero;
                _device = device;
                lock (_gate)
                {
                    _loggedUnavailable = false;
                    _nextConnectAttemptAt = 0;
                }
                RadioLog.Info($"{LogTag}：已连接精粤灯控 V1（{V1ZoneCount} 路 ARGB，每路 {V1LedsPerZone} 颗灯珠）");
                return true;
            }
            catch (Exception exception)
            {
                HidDeviceApi.Close(handle);
                lastError = exception;
            }
        }
        ScheduleRetry(lastError);
        return true;
    }

    private bool TryConnectV2(List<HidInterfaceInfo> interfaces)
    {
        var candidates = interfaces
            .Where(item => item.VendorId == V2VendorId &&
                           item.ProductId == V2ProductId &&
                           item.InputReportLength >= V2ReportSize &&
                           item.OutputReportLength >= V2ReportSize)
            .ToList();
        if (candidates.Count == 0) return false;

        Exception? lastError = null;
        foreach (var candidate in candidates)
        {
            IntPtr handle = IntPtr.Zero;
            try
            {
                handle = HidDeviceApi.Open(candidate.Path, overlapped: true);

                // 0x0F：查询 MCU 状态和 ARGB 分区位图；第 4 字节每位对应一个分区，随后每字节是该区最大灯珠数。
                var request = new byte[V2ReportSize];
                request[0] = 0x01;
                request[1] = 0x0F;
                HidDeviceApi.WriteOverlapped(handle, request, V2ReportSize, 1000);

                var response = new byte[V2ReportSize];
                var read = HidDeviceApi.ReadOverlapped(handle, response, V2ReportSize, 1000);
                if (read < 13 || response[1] != 0x0F)
                    throw new InvalidOperationException("精粤灯控 V2 没有返回分区信息");

                var zones = new List<V2Zone>();
                var zoneMask = response[4];
                for (var bit = 0; bit < 8; bit++)
                {
                    if ((zoneMask & (1 << bit)) == 0) continue;
                    var leds = Math.Clamp((int)response[5 + bit], 1, 255);
                    zones.Add(new V2Zone(1 << bit, leds));
                }
                if (zones.Count == 0)
                    throw new InvalidOperationException("精粤灯控 V2 没有报告可用的 ARGB 分区");

                var device = JginyueDevice.ForV2(handle, zones);
                handle = IntPtr.Zero;
                _device = device;
                lock (_gate)
                {
                    _loggedUnavailable = false;
                    _nextConnectAttemptAt = 0;
                }
                RadioLog.Info($"{LogTag}：已连接精粤灯控 V2（{zones.Count} 个 ARGB 区，整区同色）");
                return true;
            }
            catch (Exception exception)
            {
                HidDeviceApi.Close(handle);
                lastError = exception;
            }
        }
        ScheduleRetry(lastError);
        return true;
    }

    private static void ApplyFrame(JginyueDevice device, WebLedFrame frame)
    {
        if (device.V2Zones is not null)
        {
            ApplyV2(device, device.V2Zones, frame);
            return;
        }

        var buffer = device.Buffer;
        for (var zone = 1; zone <= V1ZoneCount; zone++)
        {
            Array.Clear(buffer);
            // 0x04：逐灯数据特性报告，第 1 字节是分区号，后面每颗灯珠 R、G、B 各一字节。
            buffer[0] = 0x04;
            buffer[1] = (byte)zone;
            for (var i = 0; i < V1LedsPerZone; i++)
            {
                var color = ResolveColor(frame, i, V1LedsPerZone);
                var offset = 2 + i * 3;
                buffer[offset] = color.R;
                buffer[offset + 1] = color.G;
                buffer[offset + 2] = color.B;
            }
            HidDeviceApi.SetFeature(device.Handle, buffer, device.Buffer.Length);
        }
    }

    private static void ApplyV2(JginyueDevice device, List<V2Zone> zones, WebLedFrame frame)
    {
        var color = frame.ResolveSingleZoneColor();
        var buffer = device.Buffer;
        for (var index = 0; index < zones.Count; index++)
        {
            var zone = zones[index];
            Array.Clear(buffer);
            // 0x01/0x01：下发 ARGB 配置；0x11 是静态模式，最多可带 8 个颜色，这里只给一个整区颜色。
            buffer[0] = 0x01;
            buffer[1] = 0x01;
            buffer[2] = (byte)zone.AreaId;
            buffer[3] = 0x11;
            buffer[4] = (byte)zone.LedCount;
            buffer[5] = 0x01;
            buffer[6] = 0x80;
            buffer[7] = 0xFF;
            buffer[8] = color.R;
            buffer[9] = color.G;
            buffer[10] = color.B;
            HidDeviceApi.WriteOverlapped(device.Handle, buffer, V2ReportSize, 500);
            if (index + 1 < zones.Count) Thread.Sleep(10);
        }
    }

    private static LedColor ResolveColor(WebLedFrame frame, int index, int ledCount)
    {
        if (!frame.IsImage) return frame.Solid ?? LedColor.Black;
        if (ledCount <= 1) return frame.ResolveSingleZoneColor();
        var u = index / (double)(ledCount - 1);
        return frame.SampleNormalized(u, 0.5);
    }

    private static bool IsJginyueBoard()
    {
        try
        {
            using var bios = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
            if (bios is null) return false;
            foreach (var name in new[] { "BaseBoardManufacturer", "SystemManufacturer" })
            {
                var value = (bios.GetValue(name) as string)?.Trim() ?? string.Empty;
                if (value.Contains("JGINYUE", StringComparison.OrdinalIgnoreCase) || value.Contains("精粤", StringComparison.Ordinal))
                    return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    private void ScheduleRetry(Exception? exception = null)
    {
        lock (_gate)
        {
            _nextConnectAttemptAt = Environment.TickCount64 + 15000;
            if (_loggedUnavailable) return;
            _loggedUnavailable = true;
        }

        if (exception is null)
            RadioLog.Info($"{LogTag}：未检测到精粤灯控设备，稍后自动重试");
        else
            RadioLog.Warn($"{LogTag}：连接精粤灯控失败，稍后自动重试", exception);
    }

    private void ReleaseDevice()
    {
        var device = _device;
        _device = null;
        if (device is null) return;
        try { HidDeviceApi.Close(device.Handle); } catch { }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _enabled = false;
            _active = false;
            _latestFrame = null;
            _dirty = false;
        }

        _cts.Cancel();
        try { _loop.Wait(TimeSpan.FromMilliseconds(600)); } catch { }
        _cts.Dispose();
    }

    private sealed record V2Zone(int AreaId, int LedCount);

    private sealed class JginyueDevice
    {
        public IntPtr Handle { get; private init; }
        public List<V2Zone>? V2Zones { get; private init; }
        public byte[] Buffer { get; private init; } = [];

        public static JginyueDevice ForV1(IntPtr handle, int featureLength) => new()
        {
            Handle = handle,
            Buffer = new byte[featureLength]
        };

        public static JginyueDevice ForV2(IntPtr handle, List<V2Zone> zones) => new()
        {
            Handle = handle,
            V2Zones = zones,
            Buffer = new byte[V2ReportSize]
        };
    }
}