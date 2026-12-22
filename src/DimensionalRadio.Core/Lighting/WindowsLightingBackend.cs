using System.Runtime.InteropServices;
using Windows.Devices.Enumeration;
using Windows.Devices.Lights;
using Windows.Foundation.Metadata;
using Windows.UI;

namespace DimensionalRadio.Core.Lighting;

// 【已冻结 · 保留待用】
// 这套 WinRT LampArray + 稀疏 MSIX 包身份 + com.microsoft.windows.lighting 扩展的后台控光方案先冻结，
// 当前不接入 LightingService；等以后有正式数字签名证书、能正常分发稀疏身份包时再启用。
// 冻结期间改由 HidLampArrayBackend 直接走 HID LampArray 控制设备，代码参考 Ilyomix/glowback。
/// <summary>
/// Windows 动态光效（HID LampArray）后端。
/// Win10 只能前台控制；Win11 要后台接管必须走打包身份 + com.microsoft.windows.lighting 扩展，
/// 再由用户在“设置 > 个性化 > 动态光效 > 背景光控制”里启用本应用，否则系统会直接忽略写入。
/// </summary>
[Obsolete("已冻结：等待正式数字签名后与稀疏 MSIX 一起启用；当前使用 HidLampArrayBackend。")]
public sealed class WindowsLightingBackend : IDisposable
{
    private const string LogTag = "Windows 动态光效";

    private readonly object _gate = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private readonly List<LampDevice> _devices = [];
    private readonly bool _ambientApiSupported;
    private readonly bool _hasPackageIdentity;

    private bool _enabled;
    private bool _active;
    private bool _disposed;
    private long _nextScanAt;
    private WebLedFrame? _latestFrame;
    private bool _dirty;
    private string _loggedState = string.Empty;

    private sealed class LampDevice
    {
        public string Id = string.Empty;
        public LampArray Lamp = null!;
        public List<LampPoint> Points = [];
        public long NextAllowedAt;
        public bool Failed;
        public bool Available = true;
    }

    private readonly record struct LampPoint(int Index, double U, double V);

    public WindowsLightingBackend()
    {
        _ambientApiSupported = SupportsAmbientApi();
        _hasPackageIdentity = HasPackageIdentity();
        _loop = Task.Run(() => LoopAsync(_cts.Token));
    }

    public void Configure(bool enabled)
    {
        lock (_gate)
        {
            if (_disposed || _enabled == enabled) return;
            _enabled = enabled;
            if (!enabled)
            {
                _latestFrame = null;
                _dirty = false;
            }
            else
            {
                _nextScanAt = 0;
            }
        }
    }

    public void SetActive(bool active)
    {
        lock (_gate)
        {
            if (_disposed || _active == active) return;
            _active = active;
            if (!active)
            {
                _latestFrame = null;
                _dirty = false;
            }
            else
            {
                _nextScanAt = 0;
            }
        }
        if (!active) ResetDevices();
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
                await Task.Delay(50, token);

                bool shouldRun;
                lock (_gate) shouldRun = _enabled && _active && !_disposed;
                if (!shouldRun) continue;

                if (Environment.TickCount64 >= _nextScanAt) await RefreshDevicesAsync(token);

                WebLedFrame? frame = null;
                List<LampDevice> snapshot;
                lock (_gate)
                {
                    if (_dirty && _latestFrame is not null)
                    {
                        frame = _latestFrame;
                        _dirty = false;
                    }
                    snapshot = [.. _devices];
                }

                if (frame is null || snapshot.Count == 0) continue;

                var now = Environment.TickCount64;
                foreach (var device in snapshot)
                {
                    if (device.Failed || now < device.NextAllowedAt) continue;
                    if (!device.Lamp.IsConnected) continue;
                    try
                    {
                        ApplyFrame(device, frame);
                        var interval = device.Lamp.MinUpdateInterval.TotalMilliseconds;
                        device.NextAllowedAt = Environment.TickCount64 + (long)Math.Max(interval, 16);
                    }
                    catch (Exception exception)
                    {
                        device.Failed = true;
                        RadioLog.Warn($"{LogTag}：写入 {device.Id} 失败，等待设备重新枚举", exception);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常退出。
        }
    }

    private static void ApplyFrame(LampDevice device, WebLedFrame frame)
    {
        var count = device.Lamp.LampCount;
        if (count <= 0) return;

        if (!frame.IsImage)
        {
            var color = frame.Solid ?? LedColor.Black;
            device.Lamp.SetColor(Color.FromArgb(255, color.R, color.G, color.B));
            return;
        }

        if (device.Points.Count == 0)
        {
            var average = frame.AverageColor();
            device.Lamp.SetColor(Color.FromArgb(255, average.R, average.G, average.B));
            return;
        }

        var colors = new Color[device.Points.Count];
        var indices = new int[device.Points.Count];
        for (var i = 0; i < device.Points.Count; i++)
        {
            var point = device.Points[i];
            var sample = frame.SampleNormalized(point.U, point.V);
            colors[i] = Color.FromArgb(255, sample.R, sample.G, sample.B);
            indices[i] = point.Index;
        }
        device.Lamp.SetColorsForIndices(colors, indices);
    }

    private async Task RefreshDevicesAsync(CancellationToken token)
    {
        lock (_gate) _nextScanAt = Environment.TickCount64 + 10000;
        try
        {
            var infos = await DeviceInformation.FindAllAsync(LampArray.GetDeviceSelector());
            var next = new List<LampDevice>();
            foreach (var info in infos)
            {
                if (token.IsCancellationRequested) return;
                LampArray? lamp = null;
                try
                {
                    lamp = await LampArray.FromIdAsync(info.Id);
                }
                catch
                {
                    // 设备在枚举途中被拔掉就跳过。
                }
                if (lamp is null || !lamp.IsConnected || !lamp.IsEnabled || lamp.LampCount <= 0) continue;

                var device = new LampDevice
                {
                    Id = info.Id,
                    Lamp = lamp
                };
                if (_ambientApiSupported && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621)
                    && ApiInformation.IsPropertyPresent("Windows.Devices.Lights.LampArray", "IsAvailable"))
                {
                    try { device.Available = lamp.IsAvailable; }
                    catch { device.Available = false; }
                }
                BuildPoints(device);
                next.Add(device);
            }

            var availableCount = next.Count(device => device.Available);
            lock (_gate)
            {
                _devices.Clear();
                _devices.AddRange(next);
                _nextScanAt = Environment.TickCount64 + (next.Count == 0 ? 10000 : 30000);
                var state = !_ambientApiSupported
                    ? $"legacy:{next.Count}"
                    : !_hasPackageIdentity
                        ? $"unpackaged:{next.Count}"
                        : $"ambient:{next.Count}:{availableCount}";
                if (_loggedState == state) return;
                _loggedState = state;
                if (_ambientApiSupported && !_hasPackageIdentity)
                {
                    if (next.Count > 0)
                        RadioLog.Info($"{LogTag}：发现 {next.Count} 台 LampArray 设备，当前未以打包身份运行，后台控光不会生效");
                }
                else if (_ambientApiSupported && next.Count > 0 && availableCount == 0)
                {
                    RadioLog.Info($"{LogTag}：发现 {next.Count} 台 LampArray 设备，系统尚未允许本应用后台控光；请到“设置 > 个性化 > 动态光效 > 背景光控制”启用次元电台");
                }
                else if (next.Count > 0)
                {
                    RadioLog.Info(_ambientApiSupported
                        ? $"{LogTag}：发现 {next.Count} 台 LampArray 设备，其中 {availableCount} 台已允许本应用后台控光"
                        : $"{LogTag}：发现 {next.Count} 台 LampArray 设备");
                }
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            lock (_gate) _nextScanAt = Environment.TickCount64 + 15000;
            RadioLog.Warn($"{LogTag}：枚举 LampArray 设备失败", exception);
        }
    }

    private static void BuildPoints(LampDevice device)
    {
        var lamp = device.Lamp;
        var count = lamp.LampCount;
        var box = lamp.BoundingBox;
        var hasBox = box.X > 0.0001 || box.Y > 0.0001;

        var raw = new List<(int Index, double X, double Y)>(count);
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        for (var i = 0; i < count; i++)
        {
            var info = lamp.GetLampInfo(i);
            var x = info.Position.X;
            var y = info.Position.Y;
            raw.Add((i, x, y));
            minX = Math.Min(minX, x);
            minY = Math.Min(minY, y);
            maxX = Math.Max(maxX, x);
            maxY = Math.Max(maxY, y);
        }

        var spanX = maxX - minX;
        var spanY = maxY - minY;
        if (hasBox || spanX > 0.0001 || spanY > 0.0001)
        {
            foreach (var (index, x, y) in raw)
            {
                var u = spanX > 0.0001 ? (x - minX) / spanX : hasBox ? x / box.X : 0.5;
                var v = spanY > 0.0001 ? (y - minY) / spanY : hasBox ? y / box.Y : 0.5;
                device.Points.Add(new LampPoint(index, Math.Clamp(u, 0, 1), Math.Clamp(v, 0, 1)));
            }
            return;
        }

        // 没有位置信息就按单行排开，至少能跟整帧主色变化。
        var columns = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(count * 2.0)));
        for (var i = 0; i < count; i++)
            device.Points.Add(new LampPoint(i, columns <= 1 ? 0.5 : (i % columns) / (double)(columns - 1), 0.5));
    }

    private static bool SupportsAmbientApi()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621)) return false;
        try
        {
            return ApiInformation.IsPropertyPresent("Windows.Devices.Lights.LampArray", "IsAvailable");
        }
        catch
        {
            return false;
        }
    }

    private static bool HasPackageIdentity()
    {
        try
        {
            var length = 0u;
            var result = GetCurrentPackageFullName(ref length, null);
            return result != 15700; // APPMODEL_ERROR_NO_PACKAGE
        }
        catch
        {
            return false;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetCurrentPackageFullName(ref uint packageFullNameLength, System.Text.StringBuilder? packageFullName);

    private void ResetDevices()
    {
        List<LampDevice> snapshot;
        lock (_gate) snapshot = [.. _devices];
        foreach (var device in snapshot)
        {
            try
            {
                if (device.Lamp.IsConnected)
                    device.Lamp.SetColor(Color.FromArgb(255, 0, 0, 0));
            }
            catch
            {
                // 设备已断开就算了。
            }
        }
    }

    private void ClearDevices()
    {
        ResetDevices();
        lock (_gate)
        {
            _devices.Clear();
            _nextScanAt = 0;
        }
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
        }

        _cts.Cancel();
        try { _loop.Wait(TimeSpan.FromMilliseconds(300)); } catch { }
        ClearDevices();
        _cts.Dispose();
    }
}