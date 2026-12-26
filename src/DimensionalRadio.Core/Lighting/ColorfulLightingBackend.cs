using System.ComponentModel;
using Microsoft.Win32;

namespace DimensionalRadio.Core.Lighting;

/// <summary>
/// 七彩虹主板灯控后端：直接打开主板自带的 HID 灯控接口，
/// 按每包 20 颗灯珠、65 字节报告连续写入整条灯带数据。
/// 协议来自 Nollie 的 SignalRGB 七彩虹插件；设备不回报灯珠总数，只能按主板型号查表。
/// </summary>
public sealed class ColorfulLightingBackend : IDisposable
{
    private const string LogTag = "七彩虹灯效";
    private const ushort VendorId = 0x2F4C;
    private const ushort UsagePage = 0xFF01;
    private const ushort Usage = 0x0001;
    private const int PacketLeds = 20;
    private const int PacketSize = 65;
    private const int SharingViolation = 32;

    private static readonly HashSet<ushort> ProductIds =
    [
        0x1020, 0x1018, 0x1017, 0x1013, 0x1006, 0x1000
    ];

    private static readonly Dictionary<string, int> BoardLedCounts = new(StringComparer.OrdinalIgnoreCase)
    {
        ["iGame X870E VULCAN OC V14"] = 460,
        ["iGame Z890 VULCAN X V20"] = 340,
        ["iGame Z890 VULCAN W V20"] = 340,
        ["iGame Z890 FLOW V20"] = 340,
        ["CVN X870 ARK FROZEN V14"] = 220,
        ["COLORFIRE B850M-MEOW WIFI7"] = 200,
        ["iGame B850M ULTRA-S V14"] = 460,
        ["iGame B850M ULTRA-OC"] = 460,
        ["BATTLE-AX B850M-PLUS S WIFI7"] = 220,
        ["BATTLE-AX B850M-PLUS WIFI7"] = 220,
        ["BATTLE-AX B650M-PLUS WIFI"] = 200,
        ["BATTLE-AX B650M-D PRO"] = 200,
        ["iGame Z790D5 FLOW"] = 240,
        ["iGame Z790D5 Loong Edition V20"] = 240,
        ["iGame B760M ULTRA Z D5"] = 240,
        ["BATTLE-AX B760M-PLUS S WIFI7"] = 220,
        ["COLORFIRE B650M-MEOW WIFI ORANGE"] = 220,
        ["CVN Z690M GAMING FROZEN"] = 220,
        ["CVN B550M GAMING FROZEN"] = 220,
        ["BATTLE-AX B650M-WHITE WIFI"] = 200,
        ["BATTLE-AX B650M-E PRO"] = 200
    };

    /// <summary>按型号名排好序的支持列表，设置页的提示直接读这里，别再抄一份。</summary>
    public static IReadOnlyList<string> SupportedModels { get; } =
        BoardLedCounts.Keys.OrderBy(static x => x, StringComparer.OrdinalIgnoreCase).ToArray();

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
    private ColorfulDevice? _device;

    public ColorfulLightingBackend()
    {
        _loop = Task.Run(() => LoopAsync(_cts.Token));
    }

    public string StatusText => !_enabled ? "未启用" : _device is not null ? "已连接" : "未检测到七彩虹灯控设备";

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

                await Task.Delay(100, token);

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
        var candidates = HidDeviceApi.Enumerate()
            .Where(item => item.VendorId == VendorId &&
                           ProductIds.Contains(item.ProductId) &&
                           item.UsagePage == UsagePage &&
                           item.Usage == Usage &&
                           item.InterfaceNumber is 1 or 2)
            .OrderByDescending(item => item.InterfaceNumber)
            .ToList();

        if (candidates.Count == 0)
        {
            ScheduleRetry();
            return;
        }

        var board = ReadBoardProduct();
        if (string.IsNullOrEmpty(board) || !BoardLedCounts.TryGetValue(NormalizeBoardName(board), out var ledCount))
        {
            ScheduleRetry(message: $"识别到七彩虹灯控设备，但主板型号“{board ?? "未知"}”不在支持列表，稍后自动重试");
            return;
        }
        if (ledCount % PacketLeds != 0)
        {
            ScheduleRetry(message: $"七彩虹主板“{board}”灯珠数量配置不是 {PacketLeds} 的倍数，已跳过");
            return;
        }

        Exception? lastError = null;
        foreach (var candidate in candidates)
        {
            IntPtr handle = IntPtr.Zero;
            try
            {
                handle = HidDeviceApi.Open(candidate.Path, overlapped: false);
                if (candidate.OutputReportLength < PacketSize)
                {
                    HidDeviceApi.Close(handle);
                    continue;
                }

                var device = new ColorfulDevice(handle, ledCount, board, Math.Max(PacketSize, candidate.OutputReportLength));
                handle = IntPtr.Zero;
                _device = device;
                lock (_gate)
                {
                    _loggedUnavailable = false;
                    _nextConnectAttemptAt = 0;
                }
                RadioLog.Info($"{LogTag}：已连接 {board}（{ledCount} 颗灯珠，HID 接口 {candidate.InterfaceNumber}）");
                return;
            }
            catch (Win32Exception exception) when (exception.NativeErrorCode == SharingViolation)
            {
                HidDeviceApi.Close(handle);
                ScheduleRetry(message: "iGame Center 正在占用七彩虹灯控设备，请退出 iGame Center，稍后自动重试");
                return;
            }
            catch (Exception exception)
            {
                HidDeviceApi.Close(handle);
                lastError = exception;
            }
        }

        ScheduleRetry(lastError);
    }

    private static void ApplyFrame(ColorfulDevice device, WebLedFrame frame)
    {
        var totalPackets = device.LedCount / PacketLeds;
        for (var packetIndex = 0; packetIndex < totalPackets; packetIndex++)
        {
            var buffer = device.Buffer;
            buffer[0] = 0x00;
            buffer[1] = 0x01;
            buffer[2] = 0x00;
            buffer[3] = 0x88;
            buffer[4] = (byte)packetIndex;

            for (var i = 0; i < PacketLeds; i++)
            {
                var ledIndex = packetIndex * PacketLeds + i;
                var color = ResolveColor(frame, ledIndex, device.LedCount);
                var offset = 5 + i * 3;
                buffer[offset] = color.R;
                buffer[offset + 1] = color.G;
                buffer[offset + 2] = color.B;
            }
            HidDeviceApi.Write(device.Handle, buffer, buffer.Length);
        }

        var end = device.Buffer;
        Array.Clear(end);
        end[1] = 0x01;
        end[3] = 0x88;
        end[4] = 0xFF;
        HidDeviceApi.Write(device.Handle, end, end.Length);
    }

    private static LedColor ResolveColor(WebLedFrame frame, int index, int ledCount)
    {
        if (!frame.IsImage) return frame.Solid ?? LedColor.Black;
        if (ledCount <= 1) return frame.ResolveSingleZoneColor();
        var u = index / (double)(ledCount - 1);
        return frame.SampleNormalized(u, 0.5);
    }

    private static string? ReadBoardProduct()
    {
        try
        {
            using var bios = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
            return (bios?.GetValue("BaseBoardProduct") as string)?.Trim();
        }
        catch
        {
            return null;
        }
    }

    private static string NormalizeBoardName(string value)
    {
        var parts = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return string.Join(' ', parts);
    }

    private void ScheduleRetry(Exception? exception = null, string? message = null)
    {
        lock (_gate)
        {
            _nextConnectAttemptAt = Environment.TickCount64 + 15000;
            if (_loggedUnavailable) return;
            _loggedUnavailable = true;
        }

        if (message is not null)
            RadioLog.Info($"{LogTag}：{message}");
        else if (exception is not null)
            RadioLog.Warn($"{LogTag}：连接七彩虹灯控失败，稍后自动重试", exception);
        else
            RadioLog.Info($"{LogTag}：未检测到七彩虹灯控设备，稍后自动重试");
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

    private sealed class ColorfulDevice(IntPtr handle, int ledCount, string board, int outputLength)
    {
        public IntPtr Handle { get; } = handle;
        public int LedCount { get; } = ledCount;
        public string Board { get; } = board;
        public byte[] Buffer { get; } = new byte[outputLength];
    }
}