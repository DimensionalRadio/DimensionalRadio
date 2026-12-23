using System.Runtime.InteropServices;

namespace DimensionalRadio.Core.Lighting;

/// <summary>iCUE 侧的一台设备和它的灯珠位置。</summary>
public sealed record CorsairDeviceView(string Type, string Model, int PhysicalLayout, int LogicalLayout, int LedCount, int CapsMask);

public sealed record CorsairLedPositionView(int LedId, string LedIdName, double Top, double Left, double Width, double Height);

public sealed record CorsairProtocolView(string SdkVersion, string ServerVersion, int SdkProtocolVersion, int ServerProtocolVersion, bool BreakingChanges);

/// <summary>
/// Corsair iCUE 动态加载接管：先用随程序分发的官方 redist DLL，没有时再找本机 iCUE 安装目录里的 SDK DLL。
/// 优先 v4 会话接口（iCUE 4/5），找不到再退回 v3 老接口（iCUE 3）。
/// </summary>
public sealed class CorsairLightingBackend : IDisposable
{
    private const string LogTag = "iCUE 灯效";
    private const int DeviceIdLength = 128;
    private const int MaxRepeatedFailureLogs = 2;

    private readonly object _gate = new();
    private IntPtr _library;
    private string? _libraryPath;
    private int _api; // 0 未加载，3 = v3，4 = v4
    private volatile bool _connected;
    private bool _v4ConnectCalled;
    private bool _enabled;
    private bool _active;
    private bool _disposed;
    private long _nextRetryAt;
    private int _layerPriority = -1;
    private string? _failureLogKey;
    private int _failureLogCount;
    private readonly List<Device> _devices = [];

    // ---- v4 导出 ----
    private V4ConnectDelegate? _v4Connect;
    private V4DisconnectDelegate? _v4Disconnect;
    private V4GetSessionDetailsDelegate? _v4GetSessionDetails;
    private V4GetDevicesDelegate? _v4GetDevices;
    private V4GetLedPositionsDelegate? _v4GetLedPositions;
    private V4SetLedColorsBufferDelegate? _v4SetLedColorsBuffer;
    private V4FlushBufferDelegate? _v4FlushBuffer;
    private V4SetLayerPriorityDelegate? _v4SetLayerPriority;
    private V4SessionCallback? _v4SessionCallback;
    private static readonly V4AsyncCallbackDelegate V4AsyncCallback = (_, _) => { };
    private static readonly IntPtr V4AsyncCallbackPtr = Marshal.GetFunctionPointerForDelegate(V4AsyncCallback);
    private int _v4SessionState;

    // ---- v3 导出 ----
    private V3HandshakeDelegate? _v3Handshake;
    private V3GetDeviceCountDelegate? _v3GetDeviceCount;
    private V3GetDeviceInfoDelegate? _v3GetDeviceInfo;
    private V3GetLedPositionsDelegate? _v3GetLedPositions;
    private V3SetLedColorsAsyncDelegate? _v3SetLedColors;
    private V3SetLayerPriorityDelegate? _v3SetLayerPriority;
    private V3GetLastErrorDelegate? _v3GetLastError;
    private V3ProtocolDetails _v3Protocol;
    private static readonly V3AsyncCallbackDelegate V3AsyncCallback = (_, _, _) => { };
    private static readonly IntPtr V3AsyncCallbackPtr = Marshal.GetFunctionPointerForDelegate(V3AsyncCallback);

    private sealed class Device
    {
        public int Index;
        public byte[] IdBytes = new byte[DeviceIdLength];
        public string IdText = string.Empty;
        public string Model = string.Empty;
        public string TypeName = "CDT_Unknown";
        public int PhysicalLayout;
        public int LogicalLayout;
        public int CapsMask = 1;
        public List<LedPosition> Leds = [];
        public LedColor[] Colors = [];
    }

    private readonly record struct LedPosition(uint Id, double X, double Y, double Width, double Height);

    public string StatusText => !_enabled ? "未启用" : _connected ? $"已连接（{_devices.Count} 台设备）" : "等待 iCUE 服务";

    public void Configure(bool enabled)
    {
        lock (_gate)
        {
            if (_disposed) return;
            var wasEnabled = _enabled;
            _enabled = enabled;
            if (enabled)
            {
                _nextRetryAt = 0;
                if (!wasEnabled) ResetFailureLog();
                return;
            }

            _active = false;
            if (_connected) ApplyLayerPriority(0);
            if (_api == 4 && _v4ConnectCalled)
            {
                _v4Disconnect?.Invoke();
                _v4ConnectCalled = false;
            }
            _connected = false;
            _layerPriority = -1;
            _nextRetryAt = 0;
            ResetFailureLog();
        }
    }

    public void SetActive(bool active)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _active = _enabled && active;
            if (!_connected) return;
            ApplyLayerPriority(_active ? 255 : 0);
        }
    }

    public void Send(WebLedFrame frame)
    {
        lock (_gate)
        {
            if (_disposed || !_enabled || !_active) return;
            if (!EnsureConnected()) return;
            if (_layerPriority != 255) ApplyLayerPriority(255);

            if (_api == 4) SendV4Frame(frame);
            else if (_api == 3) SendV3Frame(frame);
        }
    }

    public CorsairProtocolView GetProtocolDetails()
    {
        lock (_gate)
        {
            if (_disposed) return EmptyProtocol();
            EnsureConnected();
            if (!_connected) return _api == 3 ? ToView(_v3Protocol) : EmptyProtocol();

            if (_api == 3) return ToView(_v3Protocol);

            if (_api == 4 && _v4GetSessionDetails is not null)
            {
                unsafe
                {
                    V4SessionDetails details = default;
                    if (_v4GetSessionDetails(&details) == 0)
                    {
                        return new CorsairProtocolView(
                            FormatVersion(details.ClientVersion),
                            FormatVersion(details.ServerVersion),
                            4,
                            details.ServerVersion.Major > 0 ? 4 : 0,
                            false);
                    }
                }
            }

            return EmptyProtocol();
        }
    }

    public int GetDeviceCount()
    {
        lock (_gate)
        {
            if (_disposed) return 0;
            EnsureConnected();
            return _connected ? _devices.Count : 0;
        }
    }

    public CorsairDeviceView? GetDeviceInfo(int index)
    {
        lock (_gate)
        {
            if (_disposed) return null;
            EnsureConnected();
            if (!_connected || index < 0 || index >= _devices.Count) return null;
            var device = _devices[index];
            return new CorsairDeviceView(device.TypeName, device.Model, device.PhysicalLayout, device.LogicalLayout, device.Leds.Count, device.CapsMask);
        }
    }

    public IReadOnlyList<CorsairLedPositionView> GetLedPositions(int index)
    {
        lock (_gate)
        {
            if (_disposed) return [];
            EnsureConnected();
            if (!_connected || index < 0 || index >= _devices.Count) return [];

            var device = _devices[index];
            var result = new List<CorsairLedPositionView>(device.Leds.Count);
            foreach (var led in device.Leds)
            {
                result.Add(new CorsairLedPositionView(
                    unchecked((int)led.Id),
                    led.Id.ToString(),
                    led.Y,
                    led.X,
                    led.Width,
                    led.Height));
            }
            return result;
        }
    }

    public void SetLedsColors(IReadOnlyList<(uint LedId, LedColor Color)> colors)
    {
        lock (_gate)
        {
            if (_disposed || colors.Count == 0) return;
            if (!EnsureConnected()) return;
            if (_layerPriority != 255) ApplyLayerPriority(255);

            var touched = new HashSet<int>();
            foreach (var (ledId, color) in colors)
            {
                foreach (var device in _devices)
                {
                    for (var i = 0; i < device.Leds.Count; i++)
                    {
                        if (device.Leds[i].Id != ledId) continue;
                        device.Colors[i] = color;
                        touched.Add(device.Index);
                    }
                }
            }

            SendCurrentColors(touched.Count == 0 ? null : touched);
        }
    }

    public void SetAllLedsColors(IReadOnlyList<int> deviceIndexes, LedColor color)
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (!EnsureConnected()) return;
            if (_layerPriority != 255) ApplyLayerPriority(255);

            var selected = SelectDevices(deviceIndexes);
            foreach (var index in selected)
            {
                var device = _devices[index];
                Array.Fill(device.Colors, color);
            }
            SendCurrentColors(selected);
        }
    }

    public void SetImage(IReadOnlyList<int> deviceIndexes, WebLedFrame frame)
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (!EnsureConnected()) return;
            if (_layerPriority != 255) ApplyLayerPriority(255);

            var selected = SelectDevices(deviceIndexes);
            foreach (var index in selected) FillDeviceFromFrame(_devices[index], frame);
            SendCurrentColors(selected);
        }
    }

    private HashSet<int> SelectDevices(IReadOnlyList<int> deviceIndexes)
    {
        var result = new HashSet<int>();
        if (deviceIndexes.Count == 0)
        {
            for (var i = 0; i < _devices.Count; i++) result.Add(i);
            return result;
        }

        foreach (var index in deviceIndexes)
            if (index >= 0 && index < _devices.Count) result.Add(index);
        return result;
    }

    private void SendV4Frame(WebLedFrame frame)
    {
        foreach (var device in _devices) FillDeviceFromFrame(device, frame);
        SendCurrentColors(null);
    }

    private void SendV3Frame(WebLedFrame frame)
    {
        foreach (var device in _devices) FillDeviceFromFrame(device, frame);
        SendV3Colors();
    }

    private void FillDeviceFromFrame(Device device, WebLedFrame frame)
    {
        if (device.Colors.Length != device.Leds.Count)
            device.Colors = new LedColor[device.Leds.Count];
        if (device.Leds.Count == 0) return;

        if (!frame.IsImage)
        {
            Array.Fill(device.Colors, frame.Solid ?? LedColor.Black);
            return;
        }

        if (device.Leds.Count == 1)
        {
            device.Colors[0] = frame.ResolveSingleZoneColor();
            return;
        }

        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        foreach (var led in device.Leds)
        {
            minX = Math.Min(minX, led.X);
            minY = Math.Min(minY, led.Y);
            maxX = Math.Max(maxX, led.X + Math.Max(led.Width, 0.001));
            maxY = Math.Max(maxY, led.Y + Math.Max(led.Height, 0.001));
        }

        var spanX = maxX - minX;
        var spanY = maxY - minY;
        for (var i = 0; i < device.Leds.Count; i++)
        {
            var led = device.Leds[i];
            var cx = led.X + led.Width * 0.5;
            var cy = led.Y + led.Height * 0.5;
            var u = spanX > 0.001 ? (cx - minX) / spanX : 0.5;
            var v = spanY > 0.001 ? (cy - minY) / spanY : 0.5;
            device.Colors[i] = frame.SampleNormalized(u, v);
        }
    }

    private void SendCurrentColors(HashSet<int>? only)
    {
        if (_api == 4) SendV4Colors(only);
        else if (_api == 3) SendV3Colors();
    }

    private unsafe void SendV4Colors(HashSet<int>? only)
    {
        if (_v4SetLedColorsBuffer is null || _v4FlushBuffer is null) return;
        try
        {
            var sentAny = false;
            Span<V4LedColor> buffer = stackalloc V4LedColor[512];
            foreach (var device in _devices)
            {
                if (only is not null && !only.Contains(device.Index)) continue;
                if (device.Leds.Count == 0) continue;

                var count = Math.Min(device.Leds.Count, buffer.Length);
                for (var i = 0; i < count; i++)
                {
                    var color = device.Colors.Length == device.Leds.Count ? device.Colors[i] : LedColor.Black;
                    buffer[i] = new V4LedColor
                    {
                        Id = device.Leds[i].Id,
                        R = color.R,
                        G = color.G,
                        B = color.B,
                        A = 255
                    };
                }

                fixed (byte* idPtr = device.IdBytes)
                fixed (V4LedColor* colorsPtr = &buffer[0])
                {
                    var error = _v4SetLedColorsBuffer(idPtr, count, colorsPtr);
                    if (error != 0)
                    {
                        HandleRuntimeError(error);
                        return;
                    }
                    sentAny = true;
                }
            }

            if (!sentAny) return;
            var flushError = _v4FlushBuffer(V4AsyncCallbackPtr, IntPtr.Zero);
            if (flushError != 0) HandleRuntimeError(flushError);
        }
        catch (Exception exception)
        {
            LogRepeatedFailure("v4-send", "v4 发送灯效失败", exception);
        }
    }

    private unsafe void SendV3Colors()
    {
        if (_v3SetLedColors is null) return;
        try
        {
            var total = 0;
            foreach (var device in _devices) total += device.Leds.Count;
            if (total == 0) return;

            var colors = new V3LedColor[total];
            var cursor = 0;
            foreach (var device in _devices)
            {
                for (var i = 0; i < device.Leds.Count; i++)
                {
                    var color = device.Colors.Length == device.Leds.Count ? device.Colors[i] : LedColor.Black;
                    colors[cursor++] = new V3LedColor
                    {
                        LedId = unchecked((int)device.Leds[i].Id),
                        R = color.R,
                        G = color.G,
                        B = color.B
                    };
                }
            }

            fixed (V3LedColor* ptr = colors)
            {
                var sent = _v3SetLedColors(colors.Length, ptr, V3AsyncCallbackPtr, IntPtr.Zero);
                if (!sent)
                {
                    var sendError = ReadV3LastError();
                    LogRepeatedFailure($"v3-send-{sendError}", $"v3 发送灯效返回失败（错误码 {sendError}）");
                }
            }
        }
        catch (Exception exception)
        {
            LogRepeatedFailure("v3-send", "v3 发送灯效失败", exception);
        }
    }

    private bool EnsureConnected()
    {
        if (_connected) return true;
        var now = Environment.TickCount64;

        // 连接可能比 Connect 调用晚到，回调里先到了 Connected 就直接枚举，不用再发起一次连接。
        if (_api == 4 && Volatile.Read(ref _v4SessionState) == 6)
        {
            _connected = true;
            _layerPriority = -1;
            ApplyLayerPriority(0);
            EnumerateV4();
            ResetFailureLog();
            return true;
        }

        if (_api != 0 && now < _nextRetryAt) return false;

        if (_api == 0 && !TryLoadLibrary())
        {
            _nextRetryAt = now + 15000;
            return false;
        }

        if (_api == 4) ConnectV4();
        else if (_api == 3) ConnectV3();
        return _connected;
    }

    private bool TryLoadLibrary()
    {
        if (_library != IntPtr.Zero) return true;
        var path = FindLibrary();
        if (path is null)
        {
            LogRepeatedFailure("missing-sdk", "未找到 iCUE SDK，稍后自动重试");
            _nextRetryAt = Environment.TickCount64 + 15000;
            return false;
        }

        if (!NativeLibrary.TryLoad(path, out var library))
        {
            LogRepeatedFailure($"load-{path}", $"加载 {path} 失败");
            _nextRetryAt = Environment.TickCount64 + 30000;
            return false;
        }

        _library = library;
        _libraryPath = path;

        if (TryLoadV4Exports(library))
        {
            _api = 4;
            _v4SessionCallback = OnV4SessionState;
            RadioLog.Info($"{LogTag}：已加载 {Path.GetFileName(path)}（v4 接口）");
            return true;
        }

        if (TryLoadV3Exports(library))
        {
            _api = 3;
            RadioLog.Info($"{LogTag}：已加载 {Path.GetFileName(path)}（v3 接口）");
            return true;
        }

        LogRepeatedFailure($"exports-{path}", $"{Path.GetFileName(path)} 没有可用的 iCUE 导出函数");
        NativeLibrary.Free(library);
        _library = IntPtr.Zero;
        _api = 0;
        _nextRetryAt = Environment.TickCount64 + 30000;
        return false;
    }

    private bool TryLoadV4Exports(IntPtr library)
    {
        if (!TryGetDelegate<V4ConnectDelegate>(library, "CorsairConnect", out var connect) ||
            !TryGetDelegate<V4GetSessionDetailsDelegate>(library, "CorsairGetSessionDetails", out var details) ||
            !TryGetDelegate<V4GetDevicesDelegate>(library, "CorsairGetDevices", out var devices) ||
            !TryGetDelegate<V4GetLedPositionsDelegate>(library, "CorsairGetLedPositions", out var positions) ||
            !TryGetDelegate<V4SetLedColorsBufferDelegate>(library, "CorsairSetLedColorsBuffer", out var buffer) ||
            !TryGetDelegate<V4FlushBufferDelegate>(library, "CorsairSetLedColorsFlushBufferAsync", out var flush) ||
            !TryGetDelegate<V4SetLayerPriorityDelegate>(library, "CorsairSetLayerPriority", out var priority) ||
            !TryGetDelegate<V4DisconnectDelegate>(library, "CorsairDisconnect", out var disconnect))
        {
            return false;
        }

        _v4Connect = connect;
        _v4Disconnect = disconnect;
        _v4GetSessionDetails = details;
        _v4GetDevices = devices;
        _v4GetLedPositions = positions;
        _v4SetLedColorsBuffer = buffer;
        _v4FlushBuffer = flush;
        _v4SetLayerPriority = priority;
        return true;
    }

    private bool TryLoadV3Exports(IntPtr library)
    {
        if (!TryGetDelegate<V3HandshakeDelegate>(library, "CorsairPerformProtocolHandshake", out var handshake) ||
            !TryGetDelegate<V3GetDeviceCountDelegate>(library, "CorsairGetDeviceCount", out var count) ||
            !TryGetDelegate<V3GetDeviceInfoDelegate>(library, "CorsairGetDeviceInfo", out var info) ||
            !TryGetDelegate<V3GetLedPositionsDelegate>(library, "CorsairGetLedPositionsByDeviceIndex", out var positions) ||
            !TryGetDelegate<V3SetLedColorsAsyncDelegate>(library, "CorsairSetLedsColorsAsync", out var setColors))
        {
            return false;
        }

        _v3Handshake = handshake;
        _v3GetDeviceCount = count;
        _v3GetDeviceInfo = info;
        _v3GetLedPositions = positions;
        _v3SetLedColors = setColors;
        _v3GetLastError = TryGetDelegate<V3GetLastErrorDelegate>(library, "CorsairGetLastError", out var lastError) ? lastError : null;
        _v3SetLayerPriority = TryGetDelegate<V3SetLayerPriorityDelegate>(library, "CorsairSetLayerPriority", out var priority) ? priority : null;
        return true;
    }

    private void ConnectV4()
    {
        if (_v4Connect is null) return;
        try
        {
            _connected = false;
            Volatile.Write(ref _v4SessionState, 0);
            _v4ConnectCalled = true;
            var error = _v4Connect(_v4SessionCallback!, IntPtr.Zero);
            if (error != 0 && error != 1)
            {
                _v4ConnectCalled = false;
                LogRepeatedFailure($"v4-connect-{error}", $"连接 iCUE 失败（错误码 {error}）");
                _nextRetryAt = Environment.TickCount64 + 10000;
                return;
            }

            var deadline = Environment.TickCount64 + 2500;
            while (Environment.TickCount64 < deadline)
            {
                var state = Volatile.Read(ref _v4SessionState);
                if (state == 6) break;                         // CSS_Connected
                if (state is 3 or 4 or 5) break;               // 超时 / 拒绝 / 断开
                Thread.Sleep(25);
            }

            var sessionState = Volatile.Read(ref _v4SessionState);
            if (sessionState != 6)
            {
                LogRepeatedFailure($"v4-session-{sessionState}", $"未连接到 iCUE 服务（会话状态 {sessionState}）");
                _nextRetryAt = Environment.TickCount64 + 10000;
                return;
            }

            _connected = true;
            _layerPriority = -1;
            ApplyLayerPriority(0);
            EnumerateV4();
            ResetFailureLog();
            RadioLog.Info($"{LogTag}：已连接 iCUE（v4），识别到 {_devices.Count} 台设备");
        }
        catch (Exception exception)
        {
            LogRepeatedFailure("v4-connect-ex", "连接 iCUE v4 时出错", exception);
            _nextRetryAt = Environment.TickCount64 + 10000;
        }
    }

    private unsafe void EnumerateV4()
    {
        _devices.Clear();
        if (_v4GetDevices is null || _v4GetLedPositions is null) return;

        try
        {
            Span<V4DeviceInfo> infos = stackalloc V4DeviceInfo[64];
            var filter = new V4DeviceFilter { DeviceTypeMask = -1 };
            var count = 0;
            fixed (V4DeviceInfo* infoPtr = &infos[0])
            {
                var error = _v4GetDevices(&filter, infos.Length, infoPtr, &count);
                if (error != 0)
                {
                    LogRepeatedFailure($"v4-enum-{error}", $"枚举 iCUE 设备失败（错误码 {error}）");
                    HandleRuntimeError(error);
                    return;
                }

                count = Math.Clamp(count, 0, infos.Length);
                Span<V4LedPosition> positionBuffer = stackalloc V4LedPosition[512];
                for (var i = 0; i < count; i++)
                {
                    var info = infos[i];
                    var device = new Device
                    {
                        Index = i,
                        IdText = ReadFixedString(info.Id, DeviceIdLength),
                        Model = ReadFixedString(info.Model, DeviceIdLength),
                        TypeName = MapV4DeviceType(info.Type)
                    };
                    for (var b = 0; b < DeviceIdLength; b++) device.IdBytes[b] = info.Id[b];

                    var positionCount = 0;
                    fixed (byte* idPtr = device.IdBytes)
                    fixed (V4LedPosition* positionPtr = &positionBuffer[0])
                    {
                        var positionError = _v4GetLedPositions(idPtr, positionBuffer.Length, positionPtr, &positionCount);
                        if (positionError == 0 && positionCount > 0)
                        {
                            positionCount = Math.Clamp(positionCount, 0, positionBuffer.Length);
                            for (var p = 0; p < positionCount; p++)
                            {
                                var pos = positionBuffer[p];
                                // v4 给的是中心点，补上单位宽高，后续统一按矩形中心采样。
                                device.Leds.Add(new LedPosition(pos.Id, pos.Cx - 0.5, pos.Cy - 0.5, 1, 1));
                            }
                        }
                    }

                    if (device.Leds.Count == 0 && info.LedCount > 0)
                        FillFallbackPositions(device, Math.Min(info.LedCount, 512));

                    device.Colors = new LedColor[device.Leds.Count];
                    _devices.Add(device);
                }
            }
        }
        catch (Exception exception)
        {
            LogRepeatedFailure("v4-enum-ex", "枚举 v4 设备时出错", exception);
        }
    }

    private void ConnectV3()
    {
        if (_v3Handshake is null || _v3GetDeviceCount is null || _v3GetDeviceInfo is null || _v3GetLedPositions is null)
            return;

        try
        {
            _connected = false;
            _v3Protocol = _v3Handshake();
            if (_v3Protocol.ServerProtocolVersion == 0)
            {
                LogRepeatedFailure("v3-handshake", "未连接到 iCUE 服务");
                _nextRetryAt = Environment.TickCount64 + 10000;
                return;
            }

            if (_v3SetLayerPriority is not null)
            {
                _v3SetLayerPriority(0);
                _layerPriority = 0;
            }

            var count = Math.Clamp(_v3GetDeviceCount(), 0, 64);
            _devices.Clear();
            unsafe
            {
                for (var i = 0; i < count; i++)
                {
                    var infoPtr = _v3GetDeviceInfo(i);
                    if (infoPtr == IntPtr.Zero) continue;
                    var info = *(V3DeviceInfo*)infoPtr;

                    var device = new Device
                    {
                        Index = _devices.Count,
                        Model = ReadAnsiString(info.Model),
                        TypeName = MapV3DeviceType(info.Type),
                        PhysicalLayout = info.PhysicalLayout,
                        LogicalLayout = info.LogicalLayout,
                        CapsMask = info.CapsMask
                    };
                    for (var b = 0; b < DeviceIdLength; b++) device.IdBytes[b] = info.DeviceId[b];
                    device.IdText = ReadFixedString(info.DeviceId, DeviceIdLength);

                    var positionsPtr = _v3GetLedPositions(i);
                    if (positionsPtr != IntPtr.Zero)
                    {
                        var positions = *(V3LedPositions*)positionsPtr;
                        if (positions.PLedPosition != null && positions.NumberOfLed > 0)
                        {
                            var ledCount = Math.Clamp(positions.NumberOfLed, 0, 512);
                            for (var p = 0; p < ledCount; p++)
                            {
                                var pos = positions.PLedPosition[p];
                                device.Leds.Add(new LedPosition(
                                    unchecked((uint)pos.LedId),
                                    pos.Left,
                                    pos.Top,
                                    pos.Width,
                                    pos.Height));
                            }
                        }
                    }

                    if (device.Leds.Count == 0 && info.LedsCount > 0)
                        FillFallbackPositions(device, Math.Min(info.LedsCount, 512));

                    device.Colors = new LedColor[device.Leds.Count];
                    _devices.Add(device);
                }
            }

            _connected = true;
            ResetFailureLog();
            RadioLog.Info($"{LogTag}：已连接 iCUE（v3），识别到 {_devices.Count} 台设备");
        }
        catch (Exception exception)
        {
            LogRepeatedFailure("v3-connect-ex", "连接 iCUE v3 时出错", exception);
            _nextRetryAt = Environment.TickCount64 + 10000;
        }
    }

    private static void FillFallbackPositions(Device device, int count)
    {
        if (count <= 0) return;
        var columns = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(count * 2.0)));
        var rows = Math.Max(1, (int)Math.Ceiling(count / (double)columns));
        for (var i = 0; i < count; i++)
        {
            var col = i % columns;
            var row = (i / columns) % rows;
            device.Leds.Add(new LedPosition((uint)i, col, row, 1, 1));
        }
    }

    private void ApplyLayerPriority(int priority)
    {
        if (_layerPriority == priority) return;
        try
        {
            if (_api == 4 && _v4SetLayerPriority is not null)
            {
                var error = _v4SetLayerPriority((uint)priority);
                if (error == 0) _layerPriority = priority;
                else HandleRuntimeError(error);
            }
            else if (_api == 3 && _v3SetLayerPriority is not null)
            {
                if (_v3SetLayerPriority(priority)) _layerPriority = priority;
            }
            else
            {
                _layerPriority = priority;
            }
        }
        catch (Exception exception)
        {
            LogRepeatedFailure("layer-priority", "设置灯效层级失败", exception);
        }
    }

    private void LogRepeatedFailure(string key, string message, Exception? exception = null)
    {
        if (!string.Equals(_failureLogKey, key, StringComparison.Ordinal))
        {
            _failureLogKey = key;
            _failureLogCount = 0;
        }

        if (_failureLogCount >= MaxRepeatedFailureLogs) return;
        _failureLogCount++;
        if (exception is null) RadioLog.Warn($"{LogTag}：{message}");
        else RadioLog.Warn($"{LogTag}：{message}", exception);
    }

    private void ResetFailureLog()
    {
        _failureLogKey = null;
        _failureLogCount = 0;
    }

    private void HandleRuntimeError(int error)
    {
        if (error is 1 or 5) // CE_NotConnected / CE_ConnectionLost
        {
            _connected = false;
            _layerPriority = -1;
            _nextRetryAt = Environment.TickCount64 + 10000;
        }
    }

    private void OnV4SessionState(IntPtr context, IntPtr eventData)
    {
        if (eventData == IntPtr.Zero) return;
        var state = Marshal.ReadInt32(eventData);
        Volatile.Write(ref _v4SessionState, state);
        if (state is 1 or 3 or 4 or 5) _connected = false;
    }

    private int ReadV3LastError() => _v3GetLastError?.Invoke() ?? 0;

    private static CorsairProtocolView EmptyProtocol() => new(string.Empty, string.Empty, 0, 0, false);

    private static CorsairProtocolView ToView(V3ProtocolDetails details) => new(
        Marshal.PtrToStringAnsi(details.SdkVersion) ?? string.Empty,
        Marshal.PtrToStringAnsi(details.ServerVersion) ?? string.Empty,
        details.SdkProtocolVersion,
        details.ServerProtocolVersion,
        details.BreakingChanges != 0);

    private static string FormatVersion(V4Version version) =>
        version.Major == 0 && version.Minor == 0 && version.Patch == 0
            ? string.Empty
            : $"{version.Major}.{version.Minor}.{version.Patch}";

    private static string ReadAnsiString(IntPtr pointer) =>
        pointer == IntPtr.Zero ? string.Empty : Marshal.PtrToStringAnsi(pointer) ?? string.Empty;

    private static unsafe string ReadFixedString(byte* buffer, int length)
    {
        var end = 0;
        while (end < length && buffer[end] != 0) end++;
        return end == 0 ? string.Empty : Marshal.PtrToStringAnsi((IntPtr)buffer, end) ?? string.Empty;
    }

    private static string MapV4DeviceType(int type) => type switch
    {
        0x0001 => "CDT_Keyboard",
        0x0002 => "CDT_Mouse",
        0x0004 => "CDT_MouseMat",
        0x0008 => "CDT_Headset",
        0x0010 => "CDT_HeadsetStand",
        0x0020 => "CDT_FanLedController",
        0x0040 => "CDT_LedController",
        0x0080 => "CDT_MemoryModule",
        0x0100 => "CDT_Cooler",
        0x0200 => "CDT_Motherboard",
        0x0400 => "CDT_GraphicsCard",
        0x0800 => "CDT_Touchbar",
        0x1000 => "CDT_GameController",
        _ => "CDT_Unknown"
    };

    private static string MapV3DeviceType(int type) => type switch
    {
        1 => "CDT_Mouse",
        2 => "CDT_Keyboard",
        3 => "CDT_Headset",
        4 => "CDT_MouseMat",
        5 => "CDT_HeadsetStand",
        6 => "CDT_CommanderPro",
        7 => "CDT_LightingNodePro",
        8 => "CDT_MemoryModule",
        9 => "CDT_Cooler",
        10 => "CDT_Motherboard",
        11 => "CDT_GraphicsCard",
        12 => "CDT_Touchbar",
        _ => "CDT_Unknown"
    };

    private static bool TryGetDelegate<T>(IntPtr library, string export, out T? value) where T : Delegate
    {
        if (NativeLibrary.TryGetExport(library, export, out var address) && address != IntPtr.Zero)
        {
            try
            {
                value = Marshal.GetDelegateForFunctionPointer<T>(address);
                return true;
            }
            catch
            {
                // 导出存在但签名不匹配，按不可用处理。
            }
        }
        value = null;
        return false;
    }

    private static string? FindLibrary()
    {
        var local = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "lighting", "iCUESDK.x64_2019.dll"),
            Path.Combine(AppContext.BaseDirectory, "iCUESDK.x64_2019.dll"),
            Path.Combine(AppContext.BaseDirectory, "lighting", "iCUESDK.dll"),
            Path.Combine(AppContext.BaseDirectory, "iCUESDK.dll")
        };
        foreach (var path in local)
        {
            if (File.Exists(path)) return path;
        }

        var roots = new List<string>();
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        if (!string.IsNullOrEmpty(programFiles)) roots.Add(Path.Combine(programFiles, "Corsair"));
        if (!string.IsNullOrEmpty(programFilesX86)) roots.Add(Path.Combine(programFilesX86, "Corsair"));

        var candidates = new List<FileInfo>();
        foreach (var root in roots)
        {
            if (!Directory.Exists(root)) continue;
            try
            {
                var options = new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    MatchCasing = MatchCasing.CaseInsensitive
                };
                foreach (var file in Directory.EnumerateFiles(root, "*cuesdk*.dll", options))
                {
                    var name = Path.GetFileName(file).ToLowerInvariant();
                    if (!name.EndsWith(".dll", StringComparison.Ordinal)) continue;
                    if (name.Contains("arm64", StringComparison.Ordinal) || name.Contains("x86", StringComparison.Ordinal)) continue;
                    candidates.Add(new FileInfo(file));
                }
            }
            catch
            {
                // 某个目录没权限就继续找别的。
            }
        }

        if (candidates.Count == 0) return null;

        return candidates
            .OrderByDescending(file => file.Name.Contains("x64", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(file => file.Name.StartsWith("icuesdk", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(file => file.LastWriteTimeUtc)
            .Select(file => file.FullName)
            .FirstOrDefault();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                if (_connected) ApplyLayerPriority(0);
                if (_api == 4 && _v4ConnectCalled)
                {
                    _v4Disconnect?.Invoke();
                    _v4ConnectCalled = false;
                }
            }
            catch (Exception exception)
            {
                RadioLog.Warn($"{LogTag}：释放 iCUE 会话失败", exception);
            }

            _connected = false;
            _devices.Clear();
            // iCUE SDK 自带原生后台线程与异步回调，运行期不 Free DLL，避免卸载后触发 UAF 崩溃。
            _library = IntPtr.Zero;
        }
    }

    // ---------------- 原生结构 ----------------

    [StructLayout(LayoutKind.Sequential)]
    private struct V4Version
    {
        public int Major;
        public int Minor;
        public int Patch;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct V4SessionDetails
    {
        public V4Version ClientVersion;
        public V4Version ServerVersion;
        public V4Version ServerHostVersion;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct V4DeviceInfo
    {
        public int Type;
        public fixed byte Id[DeviceIdLength];
        public fixed byte Serial[DeviceIdLength];
        public fixed byte Model[DeviceIdLength];
        public int LedCount;
        public int ChannelCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct V4DeviceFilter
    {
        public int DeviceTypeMask;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct V4LedPosition
    {
        public uint Id;
        public double Cx;
        public double Cy;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct V4LedColor
    {
        public uint Id;
        public byte R;
        public byte G;
        public byte B;
        public byte A;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct V3ProtocolDetails
    {
        public IntPtr SdkVersion;
        public IntPtr ServerVersion;
        public int SdkProtocolVersion;
        public int ServerProtocolVersion;
        public byte BreakingChanges;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct V3DeviceInfo
    {
        public int Type;
        public IntPtr Model;
        public int PhysicalLayout;
        public int LogicalLayout;
        public int CapsMask;
        public int LedsCount;
        public int ChannelsCount;
        public IntPtr Channels;
        public fixed byte DeviceId[DeviceIdLength];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct V3LedPosition
    {
        public int LedId;
        public double Top;
        public double Left;
        public double Height;
        public double Width;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct V3LedPositions
    {
        public int NumberOfLed;
        public V3LedPosition* PLedPosition;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct V3LedColor
    {
        public int LedId;
        public int R;
        public int G;
        public int B;
    }

    // ---------------- 导出委托 ----------------

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void V4SessionCallback(IntPtr context, IntPtr eventData);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void V4AsyncCallbackDelegate(IntPtr context, int error);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int V4ConnectDelegate(V4SessionCallback callback, IntPtr context);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int V4DisconnectDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private unsafe delegate int V4GetSessionDetailsDelegate(V4SessionDetails* details);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private unsafe delegate int V4GetDevicesDelegate(V4DeviceFilter* filter, int sizeMax, V4DeviceInfo* devices, int* size);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private unsafe delegate int V4GetLedPositionsDelegate(byte* deviceId, int sizeMax, V4LedPosition* positions, int* size);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private unsafe delegate int V4SetLedColorsBufferDelegate(byte* deviceId, int size, V4LedColor* colors);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int V4FlushBufferDelegate(IntPtr callback, IntPtr context);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int V4SetLayerPriorityDelegate(uint priority);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void V3AsyncCallbackDelegate(IntPtr context, [MarshalAs(UnmanagedType.I1)] bool success, int error);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate V3ProtocolDetails V3HandshakeDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int V3GetDeviceCountDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr V3GetDeviceInfoDelegate(int deviceIndex);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr V3GetLedPositionsDelegate(int deviceIndex);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private unsafe delegate bool V3SetLedColorsAsyncDelegate(int size, V3LedColor* colors, IntPtr callback, IntPtr context);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int V3GetLastErrorDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private delegate bool V3SetLayerPriorityDelegate(int priority);
}