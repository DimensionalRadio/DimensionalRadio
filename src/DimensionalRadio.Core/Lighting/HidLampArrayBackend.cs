using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace DimensionalRadio.Core.Lighting;

/// <summary>
/// HID LampArray 后端：不经过 WinRT 和 MSIX 包身份，直接按 HID 报告读写灯珠。
/// 枚举、描述符解析和上报格式参考 Ilyomix/glowback 的实现（MIT）。
/// Windows 动态光效本身也在控制同一台设备时会抢灯，所以检测到系统对设备开了动态光效时只提示一次。
/// </summary>
public sealed class HidLampArrayBackend : IDisposable
{
    private const string LogTag = "HID LampArray";

    private const int HidpFeature = 2;
    private const uint HidpOk = 0x00110000;
    private const ushort Page = 0x59;

    // LampArray 集合与用法编号，见 HID Usage Tables 1.4 第 25 章。
    private const ushort CAttrs = 0x02;
    private const ushort CReq = 0x20;
    private const ushort CResp = 0x22;
    private const ushort CMulti = 0x50;
    private const ushort CRange = 0x60;
    private const ushort CCtrl = 0x70;

    private const ushort UCount = 0x03;
    private const ushort UKind = 0x07;
    private const ushort UMinInterval = 0x08;
    private const ushort UWidth = 0x04;
    private const ushort UHeight = 0x05;
    private const ushort UId = 0x21;
    private const ushort UX = 0x23;
    private const ushort UY = 0x24;
    private const ushort UZ = 0x25;
    private const ushort URedLevels = 0x28;
    private const ushort UGreenLevels = 0x29;
    private const ushort UBlueLevels = 0x2A;
    private const ushort UIntLevels = 0x2B;
    private const ushort UR = 0x51;
    private const ushort UG = 0x52;
    private const ushort UB = 0x53;
    private const ushort UI = 0x54;
    private const ushort UFlags = 0x55;
    private const ushort UAuto = 0x71;

    private const uint DigcfPresent = 0x02;
    private const uint DigcfDeviceInterface = 0x10;
    private const uint OpenExisting = 3;
    private const uint ShareReadWrite = 3;
    private const uint GenericReadWrite = 0xC0000000;

    private readonly object _gate = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private readonly List<HidLampDevice> _devices = [];
    private readonly Dictionary<string, string> _skipLogged = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _dynamicLightingWarned = new(StringComparer.OrdinalIgnoreCase);

    private bool _enabled;
    private bool _active;
    private bool _disposed;
    private long _nextScanAt;
    private WebLedFrame? _latestFrame;
    private bool _dirty;
    private bool _loggedNoDevice;

    private readonly record struct LampPoint(int Index, double U, double V);

    public HidLampArrayBackend()
    {
        _loop = Task.Run(() => LoopAsync(_cts.Token));
    }

    public string StatusText => !_enabled ? "未启用" : _devices.Count > 0 ? $"已连接（{_devices.Count} 台设备）" : "未检测到 HID LampArray 设备";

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
            if (_wake.CurrentCount == 0) try { _wake.Release(); } catch { }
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
                long nextScanAt;
                lock (_gate)
                {
                    shouldRun = _enabled && _active && !_disposed;
                    nextScanAt = _nextScanAt;
                }
                if (!shouldRun)
                {
                    ReleaseDevices();
                    await _wake.WaitAsync(token);
                    continue;
                }

                await Task.Delay(50, token);

                var now = Environment.TickCount64;
                if (now >= nextScanAt) RefreshDevices(now);

                WebLedFrame? frame = null;
                lock (_gate)
                {
                    if (_dirty && _latestFrame is not null)
                    {
                        frame = _latestFrame;
                        _dirty = false;
                    }
                }

                if (frame is null || _devices.Count == 0) continue;

                now = Environment.TickCount64;
                foreach (var device in _devices.ToArray())
                {
                    if (now < device.NextAllowedAt) continue;
                    try
                    {
                        ApplyFrame(device, frame);
                        device.NextAllowedAt = Environment.TickCount64 + Math.Max(device.MinIntervalMs, 16);
                    }
                    catch (Exception exception)
                    {
                        RemoveDevice(device, exception);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常退出。
        }
        finally
        {
            ReleaseDevices();
        }
    }

    private void RefreshDevices(long now)
    {
        _nextScanAt = now + 5000;
        var openPaths = new HashSet<string>(_devices.Select(device => device.Path), StringComparer.OrdinalIgnoreCase);
        var foundAny = false;

        foreach (var info in EnumerateLampArrays())
        {
            foundAny = true;
            if (openPaths.Contains(info.Path)) continue;

            HidLampDevice? device = null;
            try
            {
                device = HidLampDevice.Open(info);
                device.SetAutonomous(false);
                BuildPoints(device);
                _devices.Add(device);
                _skipLogged.Remove(info.Path);
                var lampIds = string.Join(",", device.Lamps.Select(lamp => lamp.Id));
                var firstLamp = device.Lamps[0];
                RadioLog.Info($"{LogTag}：发现 {device.Name}（{device.Lamps.Count} 颗灯珠，{device.VendorId:X4}:{device.ProductId:X4}，灯珠 ID {lampIds}，通道上限 {firstLamp.RedLevels}/{firstLamp.GreenLevels}/{firstLamp.BlueLevels}/{firstLamp.IntensityLevels}，单批 {device.Batch} 颗）");

                if (!_dynamicLightingWarned.Contains(info.Path) && DynamicLightingEnabled(info.Path) == true)
                {
                    _dynamicLightingWarned.Add(info.Path);
                    RadioLog.Warn($"{LogTag}：{device.Name} 的 Windows 动态光效仍然开着，会和次元电台抢灯；请到“设置 > 个性化 > 动态光效”关闭该设备的动态光效");
                }
            }
            catch (Exception exception)
            {
                device?.Dispose();
                var key = $"{info.Path}|{exception.Message}";
                if (!_skipLogged.ContainsKey(info.Path) || _skipLogged[info.Path] != key)
                {
                    _skipLogged[info.Path] = key;
                    RadioLog.Warn($"{LogTag}：无法接管 {info.Name}：{exception.Message}");
                }
            }
        }

        if (foundAny)
        {
            _loggedNoDevice = false;
        }
        else if (!_loggedNoDevice)
        {
            _loggedNoDevice = true;
            RadioLog.Info($"{LogTag}：未发现 HID LampArray 设备");
        }
    }

    private void ApplyFrame(HidLampDevice device, WebLedFrame frame)
    {
        if (device.Lamps.Count <= 0) return;

        var colors = new LedColor[device.Lamps.Count];
        if (!frame.IsImage)
        {
            Array.Fill(colors, frame.Solid ?? LedColor.Black);
        }
        else if (device.Lamps.Count == 1 || device.Points.Count == 0)
        {
            var sample = frame.ResolveSingleZoneColor();
            Array.Fill(colors, sample);
        }
        else
        {
            for (var i = 0; i < colors.Length; i++)
            {
                var point = device.Points[i];
                colors[i] = frame.SampleNormalized(point.U, point.V);
            }
        }
        device.Send(colors);
    }

    private void RemoveDevice(HidLampDevice device, Exception exception)
    {
        RadioLog.Warn($"{LogTag}：{device.Name} 连接中断：{exception.Message}");
        try { device.Close(); } catch { }
        _devices.Remove(device);
        _nextScanAt = Math.Min(_nextScanAt, Environment.TickCount64 + 2000);
    }

    private void ReleaseDevices()
    {
        if (_devices.Count == 0) return;
        foreach (var device in _devices)
        {
            try { device.SetAutonomous(true); } catch { }
            try { device.Close(); } catch { }
        }
        _devices.Clear();
        _nextScanAt = 0;
    }

    private static List<LampArrayInfo> EnumerateLampArrays()
    {
        var results = new List<LampArrayInfo>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        HidD_GetHidGuid(out var hidGuid);
        var set = SetupDiGetClassDevsW(ref hidGuid, null, IntPtr.Zero, DigcfPresent | DigcfDeviceInterface);
        if (set == IntPtr.Zero || set == new IntPtr(-1)) return results;

        try
        {
            for (uint index = 0; ; index++)
            {
                var data = new SpDeviceInterfaceData { cbSize = (uint)Marshal.SizeOf<SpDeviceInterfaceData>() };
                if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref hidGuid, index, ref data)) break;

                SetupDiGetDeviceInterfaceDetailW(set, ref data, IntPtr.Zero, 0, out var needed, IntPtr.Zero);
                if (needed == 0) continue;

                var buffer = Marshal.AllocHGlobal((int)needed);
                try
                {
                    Marshal.WriteInt32(buffer, IntPtr.Size == 8 ? 8 : 6);
                    if (!SetupDiGetDeviceInterfaceDetailW(set, ref data, buffer, needed, out _, IntPtr.Zero)) continue;
                    var path = Marshal.PtrToStringUni(IntPtr.Add(buffer, 4));
                    if (string.IsNullOrEmpty(path) || !seenPaths.Add(path)) continue;

                    var handle = CreateFileW(path, 0, ShareReadWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
                    if (handle == new IntPtr(-1) || handle == IntPtr.Zero) continue;
                    try
                    {
                        if (HidD_GetPreparsedData(handle, out var preparsed) == 0) continue;
                        try
                        {
                            var caps = new HidpCaps();
                            if (!IsHidpOk(HidP_GetCaps(preparsed, ref caps))) continue;
                            if (caps.UsagePage != Page || caps.Usage != 0x01) continue;

                            var attributes = new HidAttributes { Size = (uint)Marshal.SizeOf<HidAttributes>() };
                            if (HidD_GetAttributes(handle, ref attributes) == 0) continue;

                            var nameBuffer = new byte[512];
                            var name = HidD_GetProductString(handle, nameBuffer, (uint)nameBuffer.Length) != 0
                                ? DecodeProductName(nameBuffer)
                                : string.Empty;
                            results.Add(new LampArrayInfo(
                                path,
                                string.IsNullOrWhiteSpace(name) ? "LampArray" : name,
                                attributes.VendorID,
                                attributes.ProductID));
                        }
                        finally
                        {
                            HidD_FreePreparsedData(preparsed);
                        }
                    }
                    finally
                    {
                        CloseHandle(handle);
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }

        return results;
    }

    private static string DecodeProductName(byte[] buffer)
    {
        var text = Encoding.Unicode.GetString(buffer);
        var end = text.IndexOf('\0');
        if (end >= 0) text = text[..end];
        return text.Trim();
    }

    private static void BuildPoints(HidLampDevice device)
    {
        var lamps = device.Lamps;
        if (lamps.Count == 0) return;

        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        foreach (var lamp in lamps)
        {
            minX = Math.Min(minX, lamp.X);
            minY = Math.Min(minY, lamp.Y);
            maxX = Math.Max(maxX, lamp.X);
            maxY = Math.Max(maxY, lamp.Y);
        }

        var spanX = maxX - minX;
        var spanY = maxY - minY;
        if (spanX > 0.0001 || spanY > 0.0001)
        {
            for (var i = 0; i < lamps.Count; i++)
            {
                var lamp = lamps[i];
                var u = spanX > 0.0001 ? (lamp.X - minX) / spanX : 0.5;
                var v = spanY > 0.0001 ? (lamp.Y - minY) / spanY : 0.5;
                device.Points.Add(new LampPoint(i, Math.Clamp(u, 0, 1), Math.Clamp(v, 0, 1)));
            }
            return;
        }

        if (device.WidthMicrometers > 0 || device.HeightMicrometers > 0)
        {
            for (var i = 0; i < lamps.Count; i++)
            {
                var lamp = lamps[i];
                var u = device.WidthMicrometers > 0 ? lamp.X / (double)device.WidthMicrometers : 0.5;
                var v = device.HeightMicrometers > 0 ? lamp.Y / (double)device.HeightMicrometers : 0.5;
                device.Points.Add(new LampPoint(i, Math.Clamp(u, 0, 1), Math.Clamp(v, 0, 1)));
            }
            return;
        }

        var columns = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(lamps.Count * 2.0)));
        for (var i = 0; i < lamps.Count; i++)
        {
            device.Points.Add(new LampPoint(i, columns <= 1 ? 0.5 : (i % columns) / (double)(columns - 1), 0.5));
        }
    }

    /// <summary>检测 Windows 系统「动态光效」全局开关及单独开启的设备数量。</summary>
    internal static (bool GlobalEnabled, int EnabledDeviceCount) QueryWindowsDynamicLightingState()
    {
        try
        {
            var globalEnabled = false;
            using (var lighting = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Lighting"))
            {
                if (lighting is not null)
                {
                    globalEnabled = lighting.GetValue("AmbientLightingEnabled") switch
                    {
                        int number => number != 0,
                        byte[] bytes when bytes.Length > 0 => bytes[0] != 0,
                        _ => true
                    };
                }
            }

            var enabledDevices = 0;
            using (var devices = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Lighting\Devices"))
            {
                if (devices is not null)
                {
                    foreach (var name in devices.GetSubKeyNames())
                    {
                        using var device = devices.OpenSubKey(name);
                        var isOn = device?.GetValue("AmbientLightingEnabled") switch
                        {
                            int number => number != 0,
                            byte[] bytes when bytes.Length > 0 => bytes[0] != 0,
                            _ => false
                        };
                        if (isOn) enabledDevices++;
                    }
                }
            }

            return (globalEnabled, enabledDevices);
        }
        catch
        {
            return (false, 0);
        }
    }

    private static bool? DynamicLightingEnabled(string path)
    {
        try
        {
            using var lighting = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Lighting");
            if (lighting?.GetValue("AmbientLightingEnabled") is int global && global == 0) return false;

            var devicePath = path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
            using var devices = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Lighting\Devices");
            if (devices is null) return null;
            foreach (var name in devices.GetSubKeyNames())
            {
                if (!string.Equals(name, devicePath, StringComparison.OrdinalIgnoreCase)) continue;
                using var device = devices.OpenSubKey(name);
                var value = device?.GetValue("AmbientLightingEnabled");
                return value switch
                {
                    int number => number != 0,
                    byte[] bytes when bytes.Length > 0 => bytes[0] != 0,
                    _ => null
                };
            }
            return null;
        }
        catch
        {
            return null;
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
        try { _loop.Wait(TimeSpan.FromMilliseconds(500)); } catch { }
        _cts.Dispose();
    }

    private static bool IsHidpOk(int status) => (uint)status == HidpOk;

    private sealed record LampArrayInfo(string Path, string Name, ushort VendorId, ushort ProductId);

    private sealed class HidLampDevice : IDisposable
    {
        private readonly record struct FieldInfo(int DataIndex, ushort Usage, int BitSize, int ReportCount, int LinkCollection);
        private readonly record struct Slot(int Offset, int Size);

        private IntPtr _handle;
        private IntPtr _preparsed;
        private int _featureLength;
        private readonly Dictionary<ushort, byte> _reportIds = new();
        private readonly Dictionary<ushort, int> _linkCollections = new();
        private readonly Dictionary<ushort, List<FieldInfo>> _fields = new();
        private readonly Dictionary<ushort, byte[]> _templates = new();

        private Slot _mCount;
        private Slot _mFlags;
        private List<Slot> _mIds = [];
        private List<Slot>[] _mRgbi = [];
        private int _batch;
        private Slot _cAuto;
        private Slot _qId;

        public string Path { get; }
        public string Name { get; }
        public ushort VendorId { get; }
        public ushort ProductId { get; }
        public int Kind { get; private set; }
        public int MinIntervalMs { get; private set; }
        public int WidthMicrometers { get; private set; }
        public int HeightMicrometers { get; private set; }
        public int Batch => _batch;
        public List<HidLamp> Lamps { get; } = [];
        public List<LampPoint> Points { get; } = [];
        public long NextAllowedAt { get; set; }

        private HidLampDevice(string path, string name, ushort vendorId, ushort productId, IntPtr handle, IntPtr preparsed)
        {
            Path = path;
            Name = name;
            VendorId = vendorId;
            ProductId = productId;
            _handle = handle;
            _preparsed = preparsed;
        }

        public static HidLampDevice Open(LampArrayInfo info)
        {
            var handle = CreateFileW(info.Path, GenericReadWrite, ShareReadWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
            if (handle == new IntPtr(-1) || handle == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "无法打开 HID 设备");

            if (HidD_GetPreparsedData(handle, out var preparsed) == 0)
            {
                var error = Marshal.GetLastWin32Error();
                CloseHandle(handle);
                throw new Win32Exception(error, "无法读取 HID 描述符");
            }

            var device = new HidLampDevice(info.Path, info.Name, info.VendorId, info.ProductId, handle, preparsed);
            try
            {
                var caps = new HidpCaps();
                if (!IsHidpOk(HidP_GetCaps(preparsed, ref caps)))
                    throw new InvalidOperationException("读取 HID 能力描述失败");
                if (caps.FeatureReportByteLength <= 0)
                    throw new InvalidOperationException("设备没有特性报告");

                device._featureLength = caps.FeatureReportByteLength;
                device.Discover(caps.NumberFeatureValueCaps);
                device.ReadAttributes();
                return device;
            }
            catch
            {
                device.Dispose();
                throw;
            }
        }

        private unsafe void Discover(int valueCapCount)
        {
            if (valueCapCount <= 0) throw new InvalidOperationException("设备没有 HID 特性值描述");

            var count = (ushort)Math.Min(valueCapCount, ushort.MaxValue);
            var caps = new HidpValueCaps[Math.Max(1, valueCapCount)];
            var status = HidP_GetValueCaps(HidpFeature, caps, ref count, _preparsed);
            if (!IsHidpOk(status)) throw new InvalidOperationException($"读取 HID 值描述失败（{status:X8}）");

            for (var i = 0; i < count; i++)
            {
                var cap = caps[i];
                if (cap.UsagePage != Page) continue;

                _reportIds.TryAdd(cap.LinkUsage, cap.ReportID);
                _linkCollections.TryAdd(cap.LinkUsage, cap.LinkCollection);
                if (!_fields.TryGetValue(cap.LinkUsage, out var fields))
                {
                    fields = [];
                    _fields[cap.LinkUsage] = fields;
                }

                if (cap.IsRange != 0)
                {
                    for (var k = 0; k <= cap.UsageMax - cap.UsageMin; k++)
                        fields.Add(new FieldInfo(cap.DataIndexMin + k, (ushort)(cap.UsageMin + k), cap.BitSize, 1, cap.LinkCollection));
                }
                else
                {
                    fields.Add(new FieldInfo(cap.DataIndexMin, cap.UsageMin, cap.BitSize, cap.ReportCount, cap.LinkCollection));
                }
            }

            foreach (var required in new[] { CAttrs, CReq, CResp, CMulti, CCtrl })
            {
                if (!_reportIds.ContainsKey(required))
                    throw new InvalidOperationException($"LampArray 描述符不完整，缺少集合 0x{required:X2}");
            }

            foreach (var pair in _reportIds)
            {
                var template = new byte[_featureLength];
                fixed (byte* pointer = template)
                {
                    var statusInitialize = HidP_InitializeReportForID(HidpFeature, pair.Value, _preparsed, pointer, (uint)_featureLength);
                    if (!IsHidpOk(statusInitialize)) template[0] = pair.Value;
                }
                _templates[pair.Key] = template;
            }

            _mCount = Locate(CMulti, UCount)[0];
            _mFlags = Locate(CMulti, UFlags)[0];
            _mIds = Locate(CMulti, UId);
            _mRgbi = [Locate(CMulti, UR), Locate(CMulti, UG), Locate(CMulti, UB), Locate(CMulti, UI)];
            _batch = Math.Min(_mIds.Count, _mRgbi.Min(slots => slots.Count));
            if (_batch <= 0) throw new InvalidOperationException("LampArray 多灯报告没有可用槽位");

            _cAuto = Locate(CCtrl, UAuto)[0];
            _qId = Locate(CReq, UId)[0];
        }

        private unsafe List<Slot> Locate(ushort collection, ushort usage)
        {
            var slots = new List<Slot>();
            if (!_fields.TryGetValue(collection, out var fields))
                throw new InvalidOperationException($"LampArray 缺少集合 0x{collection:X2}");

            foreach (var field in fields)
            {
                if (field.Usage != usage) continue;
                if (field.BitSize <= 0 || field.BitSize % 8 != 0)
                    throw new InvalidOperationException($"LampArray 字段 0x{usage:X2} 不是字节对齐的");

                var size = field.BitSize / 8;
                var template = _templates[collection];
                var buffer = (byte[])template.Clone();
                fixed (byte* report = buffer)
                {
                    var status = 0;
                    if (field.ReportCount == 1)
                    {
                        var data = new HidpData
                        {
                            DataIndex = (ushort)field.DataIndex,
                            RawValue = field.BitSize >= 32 ? uint.MaxValue : (uint)((1UL << field.BitSize) - 1)
                        };
                        uint length = 1;
                        status = HidP_SetData(HidpFeature, ref data, ref length, _preparsed, report, (uint)_featureLength);
                    }
                    else
                    {
                        var ones = new byte[size * field.ReportCount];
                        Array.Fill(ones, (byte)0xFF);
                        fixed (byte* usageValue = ones)
                        {
                            status = HidP_SetUsageValueArray(
                                HidpFeature, Page, (ushort)field.LinkCollection, usage,
                                usageValue, (ushort)ones.Length, _preparsed, report, (uint)_featureLength);
                        }
                    }

                    if (!IsHidpOk(status))
                        throw new InvalidOperationException($"无法定位 LampArray 用法 0x{usage:X2}（{status:X8}）");
                }

                var offset = -1;
                for (var i = 0; i < _featureLength; i++)
                {
                    if (buffer[i] != template[i])
                    {
                        offset = i;
                        break;
                    }
                }
                if (offset < 0) throw new InvalidOperationException($"无法映射 LampArray 用法 0x{usage:X2}");

                for (var k = 0; k < field.ReportCount; k++)
                    slots.Add(new Slot(offset + k * size, size));
            }

            if (slots.Count == 0)
                throw new InvalidOperationException($"LampArray 集合 0x{collection:X2} 中没有用法 0x{usage:X2}");
            slots.Sort((left, right) => left.Offset != right.Offset ? left.Offset.CompareTo(right.Offset) : left.Size.CompareTo(right.Size));
            return slots;
        }

        private void ReadAttributes()
        {
            var attributes = GetReport(CAttrs);
            var rawCount = GetUsageValue(attributes, CAttrs, UCount, 0);
            var count = (int)Math.Min(rawCount, 1024u);
            Kind = (int)GetUsageValue(attributes, CAttrs, UKind, 0);
            WidthMicrometers = (int)GetUsageValue(attributes, CAttrs, UWidth, 0);
            HeightMicrometers = (int)GetUsageValue(attributes, CAttrs, UHeight, 0);
            var rawInterval = GetUsageValue(attributes, CAttrs, UMinInterval, 0);
            MinIntervalMs = Math.Max(1, (int)Math.Ceiling(rawInterval / 1000.0));

            for (var i = 0; i < count; i++)
            {
                var request = CloneTemplate(CReq);
                Put(request, _qId, i);
                SendReport(request);
                var response = GetReport(CResp);
                Lamps.Add(new HidLamp(
                    (int)GetUsageValue(response, CResp, UId, (uint)i),
                    (int)GetUsageValue(response, CResp, UX, 0),
                    (int)GetUsageValue(response, CResp, UY, 0),
                    (int)GetUsageValue(response, CResp, UZ, 0),
                    ReadLevelCount(response, URedLevels),
                    ReadLevelCount(response, UGreenLevels),
                    ReadLevelCount(response, UBlueLevels),
                    ReadLevelCount(response, UIntLevels)));
            }

            if (Lamps.Count == 0) throw new InvalidOperationException("LampArray 报告 0 颗灯珠");
        }

        private int ReadLevelCount(byte[] response, ushort usage)
        {
            var value = (int)GetUsageValue(response, CResp, usage, 255);
            return Math.Clamp(value, 1, 255);
        }

        public void SetAutonomous(bool autonomous)
        {
            var buffer = CloneTemplate(CCtrl);
            Put(buffer, _cAuto, autonomous ? 1 : 0);
            SendReport(buffer);
        }

        public void Send(IReadOnlyList<LedColor> colors)
        {
            var count = Math.Min(colors.Count, Lamps.Count);
            for (var start = 0; start < count; start += _batch)
            {
                var chunk = Math.Min(_batch, count - start);
                var buffer = CloneTemplate(CMulti);
                Put(buffer, _mCount, chunk);
                Put(buffer, _mFlags, start + _batch >= count ? 1 : 0);

                for (var k = 0; k < chunk; k++)
                {
                    var lamp = Lamps[start + k];
                    var color = colors[start + k];
                    Put(buffer, _mIds[k], lamp.Id);
                    Put(buffer, _mRgbi[0][k], ScaleChannel(color.R, lamp.RedLevels));
                    Put(buffer, _mRgbi[1][k], ScaleChannel(color.G, lamp.GreenLevels));
                    Put(buffer, _mRgbi[2][k], ScaleChannel(color.B, lamp.BlueLevels));
                    Put(buffer, _mRgbi[3][k], lamp.IntensityLevels);
                }
                SendReport(buffer);
            }
        }

        private static int ScaleChannel(byte value, int levels) =>
            Math.Clamp((value * levels + 127) / 255, 0, levels);

        private byte[] CloneTemplate(ushort collection) => (byte[])_templates[collection].Clone();

        private unsafe byte[] GetReport(ushort collection)
        {
            var buffer = CloneTemplate(collection);
            fixed (byte* pointer = buffer)
            {
                if (HidD_GetFeature(_handle, pointer, (uint)_featureLength) == 0)
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "读取 HID 特性报告失败");
            }
            return buffer;
        }

        private unsafe void SendReport(byte[] buffer)
        {
            fixed (byte* pointer = buffer)
            {
                if (HidD_SetFeature(_handle, pointer, (uint)_featureLength) == 0)
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "写入 HID 特性报告失败");
            }
        }

        private unsafe uint GetUsageValue(byte[] report, ushort collection, ushort usage, uint fallback)
        {
            fixed (byte* pointer = report)
            {
                var status = HidP_GetUsageValue(
                    HidpFeature, Page, (ushort)_linkCollections[collection], usage,
                    out var value, _preparsed, pointer, (uint)_featureLength);
                return IsHidpOk(status) ? value : fallback;
            }
        }

        private static void Put(byte[] buffer, Slot slot, int value)
        {
            if (slot.Offset < 0 || slot.Size < 0 || slot.Offset + slot.Size > buffer.Length) return;
            var unsigned = unchecked((uint)value);
            for (var i = 0; i < slot.Size; i++)
                buffer[slot.Offset + i] = (byte)(unsigned >> (8 * i));
        }

        public void Close()
        {
            if (_preparsed != IntPtr.Zero)
            {
                HidD_FreePreparsedData(_preparsed);
                _preparsed = IntPtr.Zero;
            }
            if (_handle != IntPtr.Zero && _handle != new IntPtr(-1))
            {
                CloseHandle(_handle);
                _handle = IntPtr.Zero;
            }
        }

        public void Dispose() => Close();
    }

    private readonly record struct HidLamp(
        int Id,
        int X,
        int Y,
        int Z,
        int RedLevels,
        int GreenLevels,
        int BlueLevels,
        int IntensityLevels);

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDeviceInterfaceData
    {
        public uint cbSize;
        public Guid InterfaceClassGuid;
        public uint Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HidAttributes
    {
        public uint Size;
        public ushort VendorID;
        public ushort ProductID;
        public ushort VersionNumber;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HidpCaps
    {
        public ushort Usage;
        public ushort UsagePage;
        public ushort InputReportByteLength;
        public ushort OutputReportByteLength;
        public ushort FeatureReportByteLength;
        public ushort Reserved0, Reserved1, Reserved2, Reserved3, Reserved4, Reserved5, Reserved6, Reserved7;
        public ushort Reserved8, Reserved9, Reserved10, Reserved11, Reserved12, Reserved13, Reserved14, Reserved15, Reserved16;
        public ushort NumberLinkCollectionNodes;
        public ushort NumberInputButtonCaps;
        public ushort NumberInputValueCaps;
        public ushort NumberInputDataIndices;
        public ushort NumberOutputButtonCaps;
        public ushort NumberOutputValueCaps;
        public ushort NumberOutputDataIndices;
        public ushort NumberFeatureButtonCaps;
        public ushort NumberFeatureValueCaps;
        public ushort NumberFeatureDataIndices;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HidpValueCaps
    {
        public ushort UsagePage;
        public byte ReportID;
        public byte IsAlias;
        public ushort BitField;
        public ushort LinkCollection;
        public ushort LinkUsage;
        public ushort LinkUsagePage;
        public byte IsRange;
        public byte IsStringRange;
        public byte IsDesignatorRange;
        public byte IsAbsolute;
        public byte HasNull;
        public byte Reserved;
        public ushort BitSize;
        public ushort ReportCount;
        public ushort Reserved2_0, Reserved2_1, Reserved2_2, Reserved2_3, Reserved2_4;
        public uint UnitsExp;
        public uint Units;
        public int LogicalMin;
        public int LogicalMax;
        public int PhysicalMin;
        public int PhysicalMax;
        public ushort UsageMin;
        public ushort UsageMax;
        public ushort StringMin;
        public ushort StringMax;
        public ushort DesignatorMin;
        public ushort DesignatorMax;
        public ushort DataIndexMin;
        public ushort DataIndexMax;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HidpData
    {
        public ushort DataIndex;
        public ushort Reserved;
        public uint RawValue;
    }

    [DllImport("hid.dll", SetLastError = true)]
    private static extern void HidD_GetHidGuid(out Guid hidGuid);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern byte HidD_GetPreparsedData(IntPtr hidDeviceObject, out IntPtr preparsedData);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern byte HidD_FreePreparsedData(IntPtr preparsedData);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern byte HidD_GetAttributes(IntPtr hidDeviceObject, ref HidAttributes attributes);

    [DllImport("hid.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern byte HidD_GetProductString(IntPtr hidDeviceObject, [Out] byte[] buffer, uint bufferLength);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern unsafe byte HidD_GetFeature(IntPtr hidDeviceObject, byte* reportBuffer, uint reportBufferLength);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern unsafe byte HidD_SetFeature(IntPtr hidDeviceObject, byte* reportBuffer, uint reportBufferLength);

    [DllImport("hid.dll")]
    private static extern int HidP_GetCaps(IntPtr preparsedData, ref HidpCaps capabilities);

    [DllImport("hid.dll")]
    private static extern int HidP_GetValueCaps(int reportType, [Out] HidpValueCaps[] valueCaps, ref ushort valueCapsLength, IntPtr preparsedData);

    [DllImport("hid.dll")]
    private static extern unsafe int HidP_GetUsageValue(
        int reportType, ushort usagePage, ushort linkCollection, ushort usage,
        out uint usageValue, IntPtr preparsedData, byte* report, uint reportLength);

    [DllImport("hid.dll")]
    private static extern unsafe int HidP_InitializeReportForID(
        int reportType, byte reportId, IntPtr preparsedData, byte* report, uint reportLength);

    [DllImport("hid.dll")]
    private static extern unsafe int HidP_SetData(
        int reportType, ref HidpData dataList, ref uint dataListLength,
        IntPtr preparsedData, byte* report, uint reportLength);

    [DllImport("hid.dll")]
    private static extern unsafe int HidP_SetUsageValueArray(
        int reportType, ushort usagePage, ushort linkCollection, ushort usage,
        byte* usageValue, ushort usageValueByteLength, IntPtr preparsedData, byte* report, uint reportLength);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern IntPtr SetupDiGetClassDevsW(ref Guid classGuid, string? enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(
        IntPtr deviceInfoSet, IntPtr deviceInfoData, ref Guid interfaceClassGuid, uint memberIndex,
        ref SpDeviceInterfaceData deviceInterfaceData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern bool SetupDiGetDeviceInterfaceDetailW(
        IntPtr deviceInfoSet, ref SpDeviceInterfaceData deviceInterfaceData, IntPtr deviceInterfaceDetailData,
        uint deviceInterfaceDetailDataSize, out uint requiredSize, IntPtr deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern IntPtr CreateFileW(
        string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes,
        uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}