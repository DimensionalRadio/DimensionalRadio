using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;

namespace DimensionalRadio.Core.Lighting;

/// <summary>
/// ASUS Aura 灯效后端：优先通过 Armoury Crate 的 aura.sdk.1 COM 接口控灯；
/// 未安装服务时，参考 asusctl 协议回退到直连华硕笔记本键盘背光 HID。
/// </summary>
public sealed class AsusAuraLightingBackend : IDisposable
{
    private const string LogTag = "ASUS Aura";
    private const string ProgId = "aura.sdk.1";
    private const ushort AsusVendorId = 0x0B05;
    private static readonly ushort[] LaptopAuraProductIds =
        [0x1854, 0x1866, 0x1869, 0x18C6, 0x19B6, 0x1A30, 0x1ABE, 0x1B4C];

    private const string AtkAcpiPath = @"\\.\ATKACPI";
    private const uint IoctlAtkAcpi = 0x0022240Cu;
    private const uint MethodDsts = 0x53545344u;
    private const uint MethodDevs = 0x53564544u;
    private const uint TufRgbModeDeviceId = 0x00100056u;
    private const uint TufRgbMode2DeviceId = 0x0010005Au;
    private const uint TufKbPowerStateDeviceId = 0x00100057u;
    private const uint TufKbBrightnessDeviceId = 0x00050021u;
    private const uint DstsPresenceBit = 0x00010000u;
    // 开启 Awake 背光门控（bit 18..19 = 0x0C << 16）；优先不带 BIT(8)（0x100）写 BIOS 位，
    // 兼容新款 EC 且不磨损 Flash，返回非 1 时再回退带标志位的旧版写法。
    private const uint TufKbPowerAwakeValue = 0x000C00BDu;
    private const uint TufKbPowerAwakeLegacyValue = 0x000C01BDu;
    private const long TufKeepAliveIntervalMs = 25_000;
    private const byte TufOpcodeSet = 0xB3;
    private const int TufSyncColorThreshold = 2;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFileW(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes,
        uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        IntPtr hDevice, uint dwIoControlCode, byte[] lpInBuffer, int nInBufferSize,
        byte[] lpOutBuffer, int nOutBufferSize, out int lpBytesReturned, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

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
    private AuraSession? _session;
    private HidAuraSession? _hidSession;
    private TufAcpiSession? _tufSession;
    private LedColor? _lastTufColor;
    private long _nextTufKeepAliveAt;
    private long _nextGHelperProbeAt;
    private bool _gHelperRunning;

    public AsusAuraLightingBackend()
    {
        _loop = Task.Run(() => LoopAsync(_cts.Token));
    }

    public string StatusText =>
        !_enabled ? "未启用"
        : _session is not null ? "已连接（Aura SDK）"
        : _hidSession is not null ? $"已连接（笔记本键盘背光 HID，{_hidSession.Name}）"
        : _tufSession is not null
            ? (_tufSession.BrightnessZero
                ? "已连接（华硕 TUF 键盘背光 ACPI，亮度为 0 请按 Fn+↑）"
                : IsGHelperRunning()
                    ? "已连接（华硕 TUF 键盘背光 ACPI · 检测到 G-Helper 运行中，如自动熄灭请关闭其背光超时）"
                    : "已连接（华硕 TUF 键盘背光 ACPI）")
        : "未检测到 ASUS Aura 服务或笔记本背光";

    private bool IsGHelperRunning()
    {
        var now = Environment.TickCount64;
        if (now < _nextGHelperProbeAt) return _gHelperRunning;
        _nextGHelperProbeAt = now + 5000;

        try
        {
            var processes = Process.GetProcessesByName("GHelper");
            var running = processes.Length > 0;
            foreach (var p in processes) p.Dispose();
            _gHelperRunning = running;
        }
        catch
        {
            _gHelperRunning = false;
        }

        return _gHelperRunning;
    }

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
                    if (_session is not null || _hidSession is not null || _tufSession is not null) ReleaseSession();
                    await _wake.WaitAsync(token);
                    continue;
                }

                await Task.Delay(80, token);

                if (_session is null && _hidSession is null && _tufSession is null)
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

                if (frame is null)
                {
                    // 静态颜色长时间没变时定时重发 Awake 状态、亮度与当前颜色，防止 EC 空闲自动息灯。
                    if (_tufSession is { } tufIdle &&
                        _lastTufColor is { } lastColor &&
                        (lastColor.R | lastColor.G | lastColor.B) != 0 &&
                        Environment.TickCount64 >= _nextTufKeepAliveAt)
                    {
                        var keepAliveError = KeepAliveTuf(tufIdle, lastColor);
                        if (keepAliveError is not null)
                        {
                            ReleaseSession();
                            ScheduleRetry(keepAliveError);
                        }
                    }
                    continue;
                }

                var error = ApplyFrame(frame);
                if (error is not null)
                {
                    ReleaseSession();
                    ScheduleRetry(error);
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
            ReleaseSession();
        }
    }

    private void Connect()
    {
        object? sdk = null;
        object? collection = null;
        var devices = new List<AuraDevice>();
        try
        {
            var type = Type.GetTypeFromProgID(ProgId);
            if (type is null)
            {
                if (!TryConnectLaptopHid() && !TryConnectTufAcpi()) ScheduleRetry();
                return;
            }

            sdk = Activator.CreateInstance(type);
            if (sdk is null)
            {
                if (!TryConnectLaptopHid() && !TryConnectTufAcpi()) ScheduleRetry();
                return;
            }

            Invoke(sdk, "SwitchMode");
            collection = Invoke(sdk, "Enumerate", 0u);
            if (collection is null)
            {
                ReleaseObjects(sdk, collection, devices);
                sdk = null;
                if (!TryConnectLaptopHid() && !TryConnectTufAcpi()) ScheduleRetry();
                return;
            }

            devices = ReadDevices(collection);
            ReleaseCom(collection);
            collection = null;

            if (devices.Count == 0)
            {
                try { Invoke(sdk, "ReleaseControl", 0u); } catch { }
                ReleaseObjects(sdk, collection, devices);
                sdk = null;
                if (!TryConnectLaptopHid() && !TryConnectTufAcpi()) ScheduleRetry();
                return;
            }

            var session = new AuraSession(sdk, devices);
            sdk = null;
            devices = [];
            _session = session;
            lock (_gate)
            {
                _loggedUnavailable = false;
                _nextConnectAttemptAt = 0;
            }
            RadioLog.Info($"{LogTag}：已连接 ASUS Aura SDK，{session.Devices.Count} 台设备（{string.Join("、", session.Devices.Select(device => device.Name))}）");
        }
        catch (Exception exception)
        {
            ReleaseObjects(sdk, collection, devices);
            if (!TryConnectLaptopHid() && !TryConnectTufAcpi()) ScheduleRetry(exception);
        }
    }

    // 参考 Minlor/LumiSync 与 G-Helper：TUF / 天选系列走 \\.\ATKACPI 的 DSTS/DEVS 控制键盘背光。
    // 流式推色只发 0xB3（RAM/EC 实时生效），绝不发 0xB4 写 BIOS Flash。
    private bool TryConnectTufAcpi()
    {
        var handle = CreateFileW(AtkAcpiPath, 0xC0000000u, 3u, IntPtr.Zero, 3u, 0x80u, IntPtr.Zero);
        if (handle == new IntPtr(-1) || handle == IntPtr.Zero) return false;

        try
        {
            uint? targetDeviceId = null;
            foreach (var candidateId in new[] { TufRgbModeDeviceId, TufRgbMode2DeviceId })
            {
                if (TryQueryDsts(handle, candidateId, out var status) && (status & DstsPresenceBit) != 0)
                {
                    targetDeviceId = candidateId;
                    break;
                }
            }

            if (targetDeviceId is null)
            {
                CloseHandle(handle);
                return false;
            }

            byte? originalBrightness = null;
            byte preferredBrightness = 3;
            var brightnessZero = false;
            if (TryQueryDsts(handle, TufKbBrightnessDeviceId, out var brightnessStatus)
                && (brightnessStatus & DstsPresenceBit) != 0)
            {
                var level = (byte)(brightnessStatus & 0x03u);
                originalBrightness = level;
                if (level > 0) preferredBrightness = level;
                else brightnessZero = true;
            }

            var session = new TufAcpiSession(handle, targetDeviceId.Value, brightnessZero, preferredBrightness, originalBrightness);
            var liftedBrightness = brightnessZero;
            WakeTufBacklight(session, sendPowerState: true, touchBrightness: true);
            liftedBrightness = liftedBrightness && !session.BrightnessZero;

            _tufSession = session;
            _nextTufKeepAliveAt = Environment.TickCount64 + TufKeepAliveIntervalMs;
            lock (_gate)
            {
                _loggedUnavailable = false;
                _nextConnectAttemptAt = 0;
            }
            var suffix = liftedBrightness ? $"，已自动唤醒并将亮度拉起至 {session.PreferredBrightness} 档" : $"，已发送唤醒，亮度为0={session.BrightnessZero}";
            RadioLog.Info($"{LogTag}：已通过 ATKACPI 接管华硕 TUF 笔记本键盘背光（0x{targetDeviceId.Value:X8}{suffix}）");
            return true;
        }
        catch
        {
            CloseHandle(handle);
            return false;
        }
    }

    private static bool TrySetTufPowerState(IntPtr handle, uint state)
    {
        var input = new byte[16];
        BitConverter.GetBytes(MethodDevs).CopyTo(input, 0);
        BitConverter.GetBytes(8u).CopyTo(input, 4);
        BitConverter.GetBytes(TufKbPowerStateDeviceId).CopyTo(input, 8);
        BitConverter.GetBytes(state).CopyTo(input, 12);
        var output = new byte[16];
        return DeviceIoControl(handle, IoctlAtkAcpi, input, input.Length, output, output.Length, out var ret, IntPtr.Zero)
            && ret >= 4
            && BitConverter.ToInt32(output, 0) == 1;
    }

    private static void WakeTufBacklight(TufAcpiSession tuf, bool sendPowerState, bool touchBrightness)
    {
        if (sendPowerState && !TrySetTufPowerState(tuf.Handle, TufKbPowerAwakeValue))
            TrySetTufPowerState(tuf.Handle, TufKbPowerAwakeLegacyValue);

        if (!TryQueryDsts(tuf.Handle, TufKbBrightnessDeviceId, out var status) || (status & DstsPresenceBit) == 0)
            return;

        var level = (byte)(status & 0x03u);
        if (level > 0)
        {
            tuf.PreferredBrightness = level;
            tuf.BrightnessZero = false;
            if (touchBrightness) TrySetTufBrightness(tuf.Handle, level);
        }
        else if (TrySetTufBrightness(tuf.Handle, tuf.PreferredBrightness))
        {
            tuf.BrightnessZero = false;
        }
        else
        {
            tuf.BrightnessZero = true;
        }
    }

    private Exception? KeepAliveTuf(TufAcpiSession tuf, LedColor color)
    {
        try
        {
            WakeTufBacklight(tuf, sendPowerState: false, touchBrightness: true);
            if (!TrySetTufColor(tuf.Handle, tuf.DeviceId, TufOpcodeSet, color, out _))
                return new Win32Exception(Marshal.GetLastWin32Error());

            _nextTufKeepAliveAt = Environment.TickCount64 + TufKeepAliveIntervalMs;
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    private static bool TrySetTufBrightness(IntPtr handle, byte level)
    {
        var input = new byte[16];
        BitConverter.GetBytes(MethodDevs).CopyTo(input, 0);
        BitConverter.GetBytes(8u).CopyTo(input, 4);
        BitConverter.GetBytes(TufKbBrightnessDeviceId).CopyTo(input, 8);
        BitConverter.GetBytes(0x80u | (uint)(level & 0x7F)).CopyTo(input, 12);
        var output = new byte[16];
        return DeviceIoControl(handle, IoctlAtkAcpi, input, input.Length, output, output.Length, out var ret, IntPtr.Zero)
            && ret >= 4
            && BitConverter.ToInt32(output, 0) == 1;
    }

    private static bool TryQueryDsts(IntPtr handle, uint deviceId, out uint value)
    {
        var input = new byte[12];
        BitConverter.GetBytes(MethodDsts).CopyTo(input, 0);
        BitConverter.GetBytes(4u).CopyTo(input, 4);
        BitConverter.GetBytes(deviceId).CopyTo(input, 8);
        var output = new byte[16];
        if (!DeviceIoControl(handle, IoctlAtkAcpi, input, input.Length, output, output.Length, out var ret, IntPtr.Zero)
            || ret < 4)
        {
            value = 0;
            return false;
        }
        value = BitConverter.ToUInt32(output, 0);
        return true;
    }

    // 参考 G-Helper Aura.cs：优先用 0x5D 0xBC Direct Mode 实时推色（易失性、无闪烁）；
    // 不支持 0xBC 的旧机型自动回退 0x5D 0xB3 + 0x5D 0xB4（Apply）+ 0x5D 0xB5（Set）。
    private bool TryConnectLaptopHid()
    {
        var candidates = HidDeviceApi.Enumerate()
            .Where(iface => iface.VendorId == AsusVendorId && LaptopAuraProductIds.Contains(iface.ProductId))
            .OrderByDescending(iface => iface.UsagePage == 0xFF31)
            .ThenByDescending(iface => iface.FeatureReportLength >= 17)
            .ToArray();

        foreach (var iface in candidates)
        {
            IntPtr handle = IntPtr.Zero;
            try
            {
                handle = HidDeviceApi.Open(iface.Path, overlapped: false);
                var name = string.IsNullOrWhiteSpace(iface.Name) ? $"0x{iface.ProductId:X4}" : iface.Name;
                var reportLength = Math.Max(17, iface.FeatureReportLength);
                var useDirect = false;
                try
                {
                    var initDirect = new byte[reportLength];
                    initDirect[0] = 0x5D;
                    initDirect[1] = 0xBC;
                    initDirect[2] = 0x01;
                    HidDeviceApi.SetFeature(handle, initDirect, initDirect.Length);
                    Thread.Sleep(50);
                    useDirect = true;
                }
                catch
                {
                    useDirect = false;
                }

                _hidSession = new HidAuraSession(handle, name, reportLength, useDirect);
                lock (_gate)
                {
                    _loggedUnavailable = false;
                    _nextConnectAttemptAt = 0;
                }
                RadioLog.Info($"{LogTag}：已通过直连 HID 接管华硕笔记本键盘背光（{name}，PID=0x{iface.ProductId:X4}，模式={(useDirect ? "Direct 0xBC" : "Static 0xB3 回退")}）");
                return true;
            }
            catch
            {
                HidDeviceApi.Close(handle);
            }
        }
        return false;
    }

    private static List<AuraDevice> ReadDevices(object collection)
    {
        var devices = new List<AuraDevice>();
        var count = Convert.ToInt32(Get(collection, "Count"));
        for (var i = 0; i < count; i++)
        {
            var raw = GetItem(collection, i);
            if (raw is null) continue;

            object? lightsCollection = null;
            var lights = new List<object>();
            try
            {
                lightsCollection = Get(raw, "Lights");
                if (lightsCollection is null)
                {
                    ReleaseCom(raw);
                    continue;
                }

                var lightCount = Convert.ToInt32(Get(lightsCollection, "Count"));
                for (var j = 0; j < lightCount; j++)
                {
                    var light = GetItem(lightsCollection, j);
                    if (light is not null) lights.Add(light);
                }

                if (lights.Count == 0)
                {
                    ReleaseCom(lightsCollection);
                    ReleaseCom(raw);
                    continue;
                }

                devices.Add(new AuraDevice(
                    raw,
                    lightsCollection,
                    [.. lights],
                    Convert.ToString(Get(raw, "Name")) ?? "Aura 设备",
                    Convert.ToUInt32(Get(raw, "Type")),
                    Convert.ToInt32(Get(raw, "Width")),
                    Convert.ToInt32(Get(raw, "Height"))));
            }
            catch
            {
                foreach (var light in lights) ReleaseCom(light);
                ReleaseCom(lightsCollection);
                ReleaseCom(raw);
            }
        }
        return devices;
    }

    private Exception? ApplyFrame(WebLedFrame frame)
    {
        var tuf = _tufSession;
        if (tuf is not null)
        {
            try
            {
                // 单区键盘优先使用内置光效为单区调优的颜色，避免采样波谷或频谱空隙发暗。
                var color = frame.ResolveSingleZoneColor();
                var isBlack = (color.R | color.G | color.B) == 0;
                var wakingFromBlack = _lastTufColor is { R: 0, G: 0, B: 0 } && !isBlack;
                var keepAliveDue = !isBlack && Environment.TickCount64 >= _nextTufKeepAliveAt;

                if (wakingFromBlack || keepAliveDue)
                {
                    WakeTufBacklight(tuf, sendPowerState: wakingFromBlack, touchBrightness: true);
                    _nextTufKeepAliveAt = Environment.TickCount64 + TufKeepAliveIntervalMs;
                }
                else if (_lastTufColor is { } prev)
                {
                    var diff = Math.Max(Math.Abs(color.R - prev.R), Math.Max(Math.Abs(color.G - prev.G), Math.Abs(color.B - prev.B)));
                    if (diff < TufSyncColorThreshold) return null;
                }

                // 严格只发 0xB3（RAM/EC 实时生效），不在高频流里发 0xB4 写 BIOS Flash。
                if (!TrySetTufColor(tuf.Handle, tuf.DeviceId, TufOpcodeSet, color, out var result))
                    return new Win32Exception(Marshal.GetLastWin32Error());

                if (result == 1) _lastTufColor = color;
                return null;
            }
            catch (Exception exception)
            {
                return exception;
            }
        }

        var hid = _hidSession;
        if (hid is not null)
        {
            try
            {
                // 单区键盘优先使用内置光效为单区调优的颜色，避免采样波谷或频谱空隙发暗。
                var color = frame.ResolveSingleZoneColor();
                if (hid.LastColor is { } prev)
                {
                    var diff = Math.Max(Math.Abs(color.R - prev.R), Math.Max(Math.Abs(color.G - prev.G), Math.Abs(color.B - prev.B)));
                    if (diff < TufSyncColorThreshold) return null;
                }

                var sentDirect = false;
                if (hid.UseDirectMode)
                {
                    try
                    {
                        var direct = new byte[hid.ReportLength];
                        direct[0] = 0x5D;
                        direct[1] = 0xBC;
                        direct[2] = 0x01;
                        direct[3] = 0x01;
                        direct[9] = color.R;
                        direct[10] = color.G;
                        direct[11] = color.B;
                        HidDeviceApi.SetFeature(hid.Handle, direct, direct.Length);
                        sentDirect = true;
                    }
                    catch
                    {
                        hid.UseDirectMode = false;
                    }
                }

                if (!sentDirect)
                {
                    var setMode = new byte[hid.ReportLength];
                    setMode[0] = 0x5D;
                    setMode[1] = 0xB3;
                    setMode[2] = 0x00;
                    setMode[3] = 0x00; // Static
                    setMode[4] = color.R;
                    setMode[5] = color.G;
                    setMode[6] = color.B;
                    HidDeviceApi.SetFeature(hid.Handle, setMode, setMode.Length);

                    var apply = new byte[hid.ReportLength];
                    apply[0] = 0x5D;
                    apply[1] = 0xB4;
                    HidDeviceApi.SetFeature(hid.Handle, apply, apply.Length);

                    var set = new byte[hid.ReportLength];
                    set[0] = 0x5D;
                    set[1] = 0xB5;
                    HidDeviceApi.SetFeature(hid.Handle, set, set.Length);
                }

                hid.LastColor = color;
                return null;
            }
            catch (Exception exception)
            {
                return exception;
            }
        }

        var session = _session;
        if (session is null) return null;

        try
        {
            var singleZone = frame.ResolveSingleZoneColor();
            foreach (var device in session.Devices)
            {
                for (var i = 0; i < device.Lights.Length; i++)
                {
                    var color = ResolveColor(device, frame, i, singleZone);
                    var packed = (uint)(color.R | (color.G << 8) | (color.B << 16));
                    var light = device.Lights[i];
                    // 颜色属性是 ULONG，位布局为 R | G<<8 | B<<16。
                    light.GetType().InvokeMember("Color", BindingFlags.SetProperty, null, light, [packed]);
                }
                Invoke(device.Raw, "Apply");
            }
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    private static LedColor ResolveColor(AuraDevice device, WebLedFrame frame, int index, LedColor average)
    {
        if (!frame.IsImage) return frame.Solid ?? LedColor.Black;

        // 键盘或带点阵的设备按行优先坐标取画面颜色。
        if (device.Width > 0 && device.Height > 0 && (device.Width > 1 || device.Height > 1))
        {
            var x = index % device.Width;
            var y = Math.Min(index / device.Width, device.Height - 1);
            var u = device.Width > 1 ? x / (double)(device.Width - 1) : 0.5;
            var v = device.Height > 1 ? y / (double)(device.Height - 1) : 0.5;
            return frame.SampleNormalized(u, v);
        }

        // 没有点阵尺寸的分区键盘沿横向铺开，其余主板、内存、风扇等设备取整帧平均色。
        if (device.IsKeyboard && device.Lights.Length > 1)
        {
            var u = index / (double)(device.Lights.Length - 1);
            return frame.SampleNormalized(u, 0.5);
        }

        return average;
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
            RadioLog.Info($"{LogTag}：未检测到 ASUS Aura SDK 或设备，稍后自动重试");
        else
            RadioLog.Warn($"{LogTag}：连接 ASUS Aura 失败，稍后自动重试", exception);
    }

    private static bool TrySetTufColor(IntPtr handle, uint deviceId, byte cmd, LedColor color, out int result)
    {
        var input = new byte[18];
        BitConverter.GetBytes(MethodDevs).CopyTo(input, 0);
        BitConverter.GetBytes(10u).CopyTo(input, 4);
        BitConverter.GetBytes(deviceId).CopyTo(input, 8);
        input[12] = cmd;
        input[13] = 0x00; // 静态单色
        input[14] = color.R;
        input[15] = color.G;
        input[16] = color.B;
        input[17] = 0x00; // speed = 0
        var output = new byte[16];
        if (!DeviceIoControl(handle, IoctlAtkAcpi, input, input.Length, output, output.Length, out var ret, IntPtr.Zero))
        {
            result = 0;
            return false;
        }
        result = ret >= 4 ? BitConverter.ToInt32(output, 0) : 0;
        return true;
    }

    private void ReleaseSession()
    {
        var tuf = _tufSession;
        _tufSession = null;
        _lastTufColor = null;
        _nextTufKeepAliveAt = 0;
        if (tuf is not null)
        {
            // 退出或停止接管时尽量把 TUF 键盘亮度恢复到接管前的原始档位。
            if (tuf.OriginalBrightness is { } orig)
            {
                try { TrySetTufBrightness(tuf.Handle, orig); } catch { }
            }
            try { CloseHandle(tuf.Handle); } catch { }
        }

        var hid = _hidSession;
        _hidSession = null;
        if (hid is not null)
        {
            if (hid.UseDirectMode)
            {
                try
                {
                    var exitDirect = new byte[hid.ReportLength];
                    exitDirect[0] = 0x5D;
                    exitDirect[1] = 0xBC;
                    exitDirect[2] = 0x00;
                    HidDeviceApi.SetFeature(hid.Handle, exitDirect, exitDirect.Length);
                }
                catch { }
            }
            try { HidDeviceApi.Close(hid.Handle); } catch { }
        }

        var session = _session;
        _session = null;
        if (session is null) return;

        try { Invoke(session.Sdk, "ReleaseControl", 0u); } catch { }
        foreach (var device in session.Devices) device.Release();
        ReleaseCom(session.Sdk);
    }

    private static void ReleaseObjects(object? sdk, object? collection, IEnumerable<AuraDevice> devices)
    {
        foreach (var device in devices) device.Release();
        ReleaseCom(collection);
        ReleaseCom(sdk);
    }

    private static void ReleaseCom(object? value)
    {
        if (value is null || !Marshal.IsComObject(value)) return;
        try { Marshal.FinalReleaseComObject(value); } catch { }
    }

    private static object? Get(object target, string name) =>
        target.GetType().InvokeMember(name, BindingFlags.GetProperty, null, target, null);

    private static object? GetItem(object collection, int index) =>
        collection.GetType().InvokeMember("Item", BindingFlags.GetProperty | BindingFlags.InvokeMethod, null, collection, [index]);

    private static object? Invoke(object target, string name, params object?[] args) =>
        target.GetType().InvokeMember(name, BindingFlags.InvokeMethod, null, target, args);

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

    private sealed class TufAcpiSession(IntPtr handle, uint deviceId, bool brightnessZero, byte preferredBrightness, byte? originalBrightness)
    {
        public IntPtr Handle { get; } = handle;
        public uint DeviceId { get; } = deviceId;
        public bool BrightnessZero { get; set; } = brightnessZero;
        public byte PreferredBrightness { get; set; } = preferredBrightness;
        public byte? OriginalBrightness { get; } = originalBrightness;
    }

    private sealed class HidAuraSession(IntPtr handle, string name, int reportLength, bool useDirectMode)
    {
        public IntPtr Handle { get; } = handle;
        public string Name { get; } = name;
        public int ReportLength { get; } = reportLength;
        public bool UseDirectMode { get; set; } = useDirectMode;
        public LedColor? LastColor { get; set; }
    }

    private sealed class AuraSession(object sdk, List<AuraDevice> devices)
    {
        public object Sdk { get; } = sdk;
        public List<AuraDevice> Devices { get; } = devices;
    }

    private sealed class AuraDevice(object raw, object lightsCollection, object[] lights, string name, uint type, int width, int height)
    {
        public object Raw { get; } = raw;
        public object LightsCollection { get; } = lightsCollection;
        public object[] Lights { get; } = lights;
        public string Name { get; } = name;
        public uint Type { get; } = type;
        public int Width { get; } = width;
        public int Height { get; } = height;

        public bool IsKeyboard => Type >= 0x00080000 && Type < 0x00090000;

        public void Release()
        {
            foreach (var light in Lights) ReleaseCom(light);
            ReleaseCom(LightsCollection);
            ReleaseCom(Raw);
        }
    }
}