using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using DimensionalRadio.Core.Storage;

namespace DimensionalRadio.Core.Lighting;

/// <summary>
/// 蓝天（Clevo）/ 同方（TongFang）模具笔记本键盘背光后端：
/// 覆盖机械革命、神舟、机械师、七彩虹将星等大量同模具国产游戏本。
/// 优先走原生 WMI（root\WMI 的 CLEVO_GET.SetKBLED），不可用时自动回退 InsydeDCHU.dll（单区）。
/// </summary>
public sealed class ClevoLightingBackend : IDisposable
{
    private const string LogTag = "蓝天/同方键盘";
    private const string WmiNamespace = @"root\WMI";
    private const string CimNamespace = @"root\CIMV2";
    private const string PreferredInstanceName = @"ACPI\PNP0C14\0_0";
    private const string MethodName = "SetKBLED";
    private const int LoopIntervalMs = 50;
    private const long RetryIntervalMs = 15_000;
    private const int ColorThreshold = 2;

    private const byte ZoneLeft = 0xF0;
    private const byte ZoneCenter = 0xF1;
    private const byte ZoneRight = 0xF2;
    private const byte ZoneAll = 0xF0;

    private const int DchuCommandColor = 103; // 0x67

    private static readonly Regex SubsysRegex = new(
        @"SUBSYS_([0-9A-Fa-f]{4})1558",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    // 参考 LapRGB / CppKeyboardColour 的已知单区与三区 PCI 子系统 ID 表（厂商 1558 = Clevo）
    private static readonly Dictionary<int, string> KnownTripleZoneModels = new()
    {
        [0x6A01] = "P650RS-G Hybrid",
        [0x6A02] = "P650RS-G Discrete",
        [0x7709] = "P775TXX"
    };

    private static readonly Dictionary<int, string> KnownSingleZoneNames = new()
    {
        [0xA550] = "NP50RXX",
        [0x5015] = "NH70XX",
        [0x866D] = "NKNP50XX",
        [0x25A1] = "PC50DXX",
        [0xA554] = "A715XX",
        [0xA650] = "NP50SXX",
        [0x0157] = "CV15SXX",
        [0xA553] = "NP60SXX",
        [0x0353] = "V360EXX",
        [0x866C] = "NP50PXX",
        [0x2566] = "V175RXX",
        [0x2564] = "V265RXX",
        [0x0156] = "NP70RXX",
        [0xA552] = "NP70RXX",
        [0x8535] = "W230SXX",
        [0x0255] = "V370EXX",
        [0x015A] = "V150RXX",
        [0x8511] = "NP55HXX",
        [0x5630] = "NP50RNX"
    };

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SetDchuDataDelegate(int command, [In] byte[] buffer, int length);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int WriteAppSettingsDelegate(int page, int command, int length, [In] byte[] buffer);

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

    private bool _modelProbed;
    private int _detectedModelId;
    private string? _detectedModelName;
    private bool _detectedClevoHardware;

    private WmiSession? _wmiSession;
    private InsydeSession? _insydeSession;

    public ClevoLightingBackend()
    {
        _loop = Task.Run(() => LoopAsync(_cts.Token));
    }

    public string StatusText
    {
        get
        {
            if (!_enabled) return "未启用";
            var modelSuffix = _detectedModelName is { Length: > 0 } name ? $"，{name}" : string.Empty;
            if (_wmiSession is { } wmi)
                return $"已连接（WMI {(wmi.TripleZone ? "三区" : "单区")}{modelSuffix}）";
            if (_insydeSession is not null)
                return $"已连接（InsydeDCHU 单区{modelSuffix}）";
            if (_detectedClevoHardware)
                return "检测到蓝天模具，未就绪（需安装 Control Center 或注册 CLEVOMOF.dll）";
            return "未检测到蓝天 / 同方键盘背光";
        }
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
                bool enabled, active, dirty;
                WebLedFrame? frame;
                lock (_gate)
                {
                    enabled = _enabled;
                    active = _active;
                    dirty = _dirty;
                    frame = _latestFrame;
                    _dirty = false;
                }

                if (!enabled || !active)
                {
                    Disconnect();
                    await _wake.WaitAsync(token);
                    continue;
                }

                if (_wmiSession is null && _insydeSession is null)
                {
                    var now = Environment.TickCount64;
                    if (now >= _nextConnectAttemptAt)
                    {
                        _nextConnectAttemptAt = now + RetryIntervalMs;
                        TryConnect();
                    }
                }

                if (dirty && frame is not null)
                {
                    if (_wmiSession is { } wmi)
                    {
                        if (!wmi.Push(frame))
                        {
                            Disconnect();
                            _nextConnectAttemptAt = Environment.TickCount64 + RetryIntervalMs;
                        }
                    }
                    else if (_insydeSession is { } insyde)
                    {
                        if (!insyde.Push(frame))
                        {
                            Disconnect();
                            _nextConnectAttemptAt = Environment.TickCount64 + RetryIntervalMs;
                        }
                    }
                }

                await Task.Delay(LoopIntervalMs, token);
            }
        }
        catch (OperationCanceledException)
        {
            // 正常退出。
        }
        finally
        {
            Disconnect();
        }
    }

    private void TryConnect()
    {
        ProbeModelOnce();

        // 仅明确识别为三区型号时走三区语义；单区及未知型号默认走单区（0xF0），避免对单区机型多发无效 WMI 并享受单区色彩优化。
        var isKnownTriple = _detectedModelId != 0 && KnownTripleZoneModels.ContainsKey(_detectedModelId);

        if (WmiSession.TryOpen(tripleZone: isKnownTriple) is { } wmi)
        {
            _wmiSession = wmi;
            _loggedUnavailable = false;
            RadioLog.Info($"{LogTag}：已通过 WMI 连接（{(wmi.TripleZone ? "三区" : "单区")}）{FormatModelSuffix()}");
            return;
        }

        if (InsydeSession.TryOpen() is { } insyde)
        {
            _insydeSession = insyde;
            _loggedUnavailable = false;
            RadioLog.Info($"{LogTag}：WMI 不可用，已回退 InsydeDCHU.dll 连接（{insyde.DllPath}）{FormatModelSuffix()}");
            return;
        }

        if (!_loggedUnavailable)
        {
            _loggedUnavailable = true;
            if (_detectedClevoHardware)
                RadioLog.Info($"{LogTag}：检测到蓝天模具{FormatModelSuffix()}，但 WMI 与 InsydeDCHU.dll 均不可用");
            else
                RadioLog.Info($"{LogTag}：未检测到蓝天 / 同方键盘背光通道");
        }
    }

    private void ProbeModelOnce()
    {
        if (_modelProbed) return;
        _modelProbed = true;

        object? locator = null;
        object? service = null;
        object? collection = null;
        try
        {
            var locatorType = Type.GetTypeFromProgID("WbemScripting.SWbemLocator");
            if (locatorType is null) return;
            locator = Activator.CreateInstance(locatorType);
            if (locator is null) return;

            service = Invoke(locator, "ConnectServer", ".", CimNamespace);
            if (service is null) return;

            collection = Invoke(service, "ExecQuery", "SELECT PNPDeviceID FROM Win32_PnPEntity WHERE PNPDeviceID LIKE '%SUBSYS_%1558%'");
            if (collection is not System.Collections.IEnumerable enumerable) return;

            foreach (var item in enumerable)
            {
                if (item is null) continue;
                try
                {
                    var pnpId = GetProp(item, "PNPDeviceID")?.ToString();
                    if (string.IsNullOrWhiteSpace(pnpId)) continue;
                    var match = SubsysRegex.Match(pnpId);
                    if (!match.Success) continue;

                    _detectedClevoHardware = true;
                    _detectedModelId = Convert.ToInt32(match.Groups[1].Value, 16);
                    if (KnownTripleZoneModels.TryGetValue(_detectedModelId, out var tripleName))
                        _detectedModelName = tripleName;
                    else if (KnownSingleZoneNames.TryGetValue(_detectedModelId, out var singleName))
                        _detectedModelName = singleName;
                    else
                        _detectedModelName = $"0x{_detectedModelId:X4}";
                    break;
                }
                finally
                {
                    ReleaseCom(item);
                }
            }
        }
        catch
        {
            // 型号探测失败不影响主通道连接。
        }
        finally
        {
            ReleaseCom(collection);
            ReleaseCom(service);
            ReleaseCom(locator);
        }
    }

    private string FormatModelSuffix() =>
        _detectedModelName is { Length: > 0 } name ? $"（{name}）" : string.Empty;

    private void Disconnect()
    {
        var wmi = Interlocked.Exchange(ref _wmiSession, null);
        wmi?.Dispose();
        var insyde = Interlocked.Exchange(ref _insydeSession, null);
        insyde?.Dispose();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _active = false;
            _latestFrame = null;
            _dirty = false;
        }

        _cts.Cancel();
        try { _loop.Wait(TimeSpan.FromMilliseconds(400)); } catch { }
        Disconnect();
        _cts.Dispose();
    }

    private static object? Invoke(object target, string method, params object?[] args) =>
        target.GetType().InvokeMember(method, BindingFlags.InvokeMethod, null, target, args);

    private static object? GetProp(object target, string prop) =>
        target.GetType().InvokeMember(prop, BindingFlags.GetProperty, null, target, null);

    private static void SetProp(object target, string prop, object? value) =>
        target.GetType().InvokeMember(prop, BindingFlags.SetProperty, null, target, [value]);

    private static void ReleaseCom(object? obj)
    {
        if (obj is null || !Marshal.IsComObject(obj)) return;
        try { Marshal.FinalReleaseComObject(obj); } catch { }
    }

    private static bool IsClose(LedColor a, LedColor b) =>
        Math.Abs(a.R - b.R) <= ColorThreshold &&
        Math.Abs(a.G - b.G) <= ColorThreshold &&
        Math.Abs(a.B - b.B) <= ColorThreshold;

    /// <summary>原生 WMI 通道：root\WMI → CLEVO_GET.SetKBLED。</summary>
    private sealed class WmiSession : IDisposable
    {
        private object? _locator;
        private object? _service;
        private object? _instance;
        private object? _method;
        private object? _inParams;
        private object? _dataProperty;
        private LedColor? _lastLeft;
        private LedColor? _lastCenter;
        private LedColor? _lastRight;
        private int _consecutiveErrors;

        public bool TripleZone { get; }

        private WmiSession(
            object locator, object service, object instance,
            object method, object inParams, object dataProperty, bool tripleZone)
        {
            _locator = locator;
            _service = service;
            _instance = instance;
            _method = method;
            _inParams = inParams;
            _dataProperty = dataProperty;
            TripleZone = tripleZone;
        }

        public static WmiSession? TryOpen(bool tripleZone)
        {
            object? locator = null;
            object? service = null;
            object? collection = null;
            object? selected = null;
            object? method = null;
            object? inParams = null;
            object? inParamsTemplate = null;
            object? properties = null;
            object? dataProperty = null;
            try
            {
                var locatorType = Type.GetTypeFromProgID("WbemScripting.SWbemLocator");
                if (locatorType is null) return null;
                locator = Activator.CreateInstance(locatorType);
                if (locator is null) return null;

                service = Invoke(locator, "ConnectServer", ".", WmiNamespace);
                if (service is null) return null;

                collection = Invoke(service, "ExecQuery", "SELECT * FROM CLEVO_GET");
                if (collection is not System.Collections.IEnumerable enumerable) return null;

                foreach (var item in enumerable)
                {
                    if (item is null) continue;
                    var instanceName = GetProp(item, "InstanceName")?.ToString();
                    if (string.Equals(instanceName, PreferredInstanceName, StringComparison.OrdinalIgnoreCase))
                    {
                        ReleaseCom(selected);
                        selected = item;
                        break;
                    }
                    if (selected is null)
                        selected = item;
                    else
                        ReleaseCom(item);
                }

                if (selected is null) return null;

                var methods = GetProp(selected, "Methods_");
                if (methods is null) return null;
                try { method = Invoke(methods, "Item", MethodName); }
                finally { ReleaseCom(methods); }
                if (method is null) return null;

                inParamsTemplate = GetProp(method, "InParameters");
                if (inParamsTemplate is null) return null;

                inParams = Invoke(inParamsTemplate, "SpawnInstance_");
                if (inParams is null) return null;

                properties = GetProp(inParams, "Properties_");
                if (properties is null) return null;
                dataProperty = Invoke(properties, "Item", "Data");
                if (dataProperty is null) return null;

                var session = new WmiSession(locator, service, selected, method, inParams, dataProperty, tripleZone);
                locator = service = selected = method = inParams = dataProperty = null;
                return session;
            }
            catch
            {
                return null;
            }
            finally
            {
                ReleaseCom(properties);
                ReleaseCom(inParamsTemplate);
                ReleaseCom(dataProperty);
                ReleaseCom(inParams);
                ReleaseCom(method);
                ReleaseCom(selected);
                ReleaseCom(collection);
                ReleaseCom(service);
                ReleaseCom(locator);
            }
        }

        public bool Push(WebLedFrame frame)
        {
            try
            {
                if (!TripleZone)
                {
                    var center = frame.ResolveSingleZoneColor();
                    if (_lastLeft is { } prev && IsClose(prev, center)) return true;
                    SendZone(ZoneAll, center);
                    _lastLeft = center;
                }
                else
                {
                    var left = frame.SampleNormalized(0.18, 0.5);
                    var center = frame.SampleNormalized(0.50, 0.5);
                    var right = frame.SampleNormalized(0.82, 0.5);

                    if (_lastLeft is not { } pl || !IsClose(pl, left))
                    {
                        SendZone(ZoneLeft, left);
                        _lastLeft = left;
                    }
                    if (_lastCenter is not { } pc || !IsClose(pc, center))
                    {
                        SendZone(ZoneCenter, center);
                        _lastCenter = center;
                    }
                    if (_lastRight is not { } pr || !IsClose(pr, right))
                    {
                        SendZone(ZoneRight, right);
                        _lastRight = right;
                    }
                }
                _consecutiveErrors = 0;
                return true;
            }
            catch (Exception ex)
            {
                _consecutiveErrors++;
                if (_consecutiveErrors == 1)
                    RadioLog.Warn($"{LogTag}：WMI 写入失败：{ex.Message}");
                return _consecutiveErrors < 5;
            }
        }

        private void SendZone(byte zoneCode, LedColor color)
        {
            if (_instance is null || _inParams is null || _dataProperty is null) return;
            // 小端 32 位：[Green, Red, Blue, ZoneCode]
            uint packet = ((uint)zoneCode << 24) | ((uint)color.B << 16) | ((uint)color.R << 8) | color.G;
            SetProp(_dataProperty, "Value", unchecked((int)packet));
            var outParams = Invoke(_instance, "ExecMethod_", MethodName, _inParams);
            ReleaseCom(outParams);
        }

        public void Dispose()
        {
            ReleaseCom(_dataProperty);
            ReleaseCom(_inParams);
            ReleaseCom(_method);
            ReleaseCom(_instance);
            ReleaseCom(_service);
            ReleaseCom(_locator);
            _dataProperty = _inParams = _method = _instance = _service = _locator = null;
        }
    }

    /// <summary>回退通道：动态加载系统或 Control Center 自带的 InsydeDCHU.dll（单区）。</summary>
    private sealed class InsydeSession : IDisposable
    {
        private IntPtr _handle;
        private readonly SetDchuDataDelegate _setDchuData;
        private readonly WriteAppSettingsDelegate? _writeAppSettings;
        private LedColor? _lastColor;
        private bool _loggedFirstStatus;
        private bool _loggedPushError;

        public string DllPath { get; }

        private InsydeSession(
            IntPtr handle,
            string dllPath,
            SetDchuDataDelegate setDchuData,
            WriteAppSettingsDelegate? writeAppSettings)
        {
            _handle = handle;
            DllPath = dllPath;
            _setDchuData = setDchuData;
            _writeAppSettings = writeAppSettings;
        }

        public static InsydeSession? TryOpen()
        {
            foreach (var candidate in EnumerateCandidatePaths())
            {
                if (!NativeLibrary.TryLoad(candidate, out var handle)) continue;
                try
                {
                    if (!NativeLibrary.TryGetExport(handle, "SetDCHU_Data", out var setDchuPtr))
                    {
                        NativeLibrary.Free(handle);
                        continue;
                    }

                    var setDchu = Marshal.GetDelegateForFunctionPointer<SetDchuDataDelegate>(setDchuPtr);
                    WriteAppSettingsDelegate? writeApp = null;
                    if (NativeLibrary.TryGetExport(handle, "WriteAppSettings", out var writeAppPtr))
                        writeApp = Marshal.GetDelegateForFunctionPointer<WriteAppSettingsDelegate>(writeAppPtr);

                    return new InsydeSession(handle, candidate, setDchu, writeApp);
                }
                catch
                {
                    NativeLibrary.Free(handle);
                }
            }
            return null;
        }

        private static IEnumerable<string> EnumerateCandidatePaths()
        {
            var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            var sysRoot = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

            yield return Path.Combine(AppContext.BaseDirectory, "InsydeDCHU.dll");
            if (!string.IsNullOrEmpty(sysRoot))
                yield return Path.Combine(sysRoot, "System32", "InsydeDCHU.dll");
            if (!string.IsNullOrEmpty(pf))
            {
                yield return Path.Combine(pf, "ControlCenter", "InsydeDCHU.dll");
                yield return Path.Combine(pf, "OEM", "Control Center", "InsydeDCHU.dll");
                yield return Path.Combine(pf, "Control Center", "InsydeDCHU.dll");
            }
            if (!string.IsNullOrEmpty(pf86))
            {
                yield return Path.Combine(pf86, "ControlCenter", "InsydeDCHU.dll");
                yield return Path.Combine(pf86, "OEM", "Control Center", "InsydeDCHU.dll");
                yield return Path.Combine(pf86, "Control Center", "InsydeDCHU.dll");
            }
            yield return "InsydeDCHU.dll";
        }

        public bool Push(WebLedFrame frame)
        {
            var color = frame.ResolveSingleZoneColor();
            if (_lastColor is { } prev && IsClose(prev, color)) return true;

            try
            {
                // 按 MusicCatRGB 实测结论：厂商 DLL 生效时也会返回非零状态回显（如 103 / 1），
                // 不能把非零返回值当失败中止后续调用，仅首帧记录一次便于排查。
                var dchuData = new byte[] { color.G, color.R, color.B, ZoneAll };
                var dchuStatus = _setDchuData(DchuCommandColor, dchuData, dchuData.Length);

                int? colorStatus = null;
                int? modeStatus = null;
                if (_writeAppSettings is not null)
                {
                    var colorData = new byte[] { color.G, color.R, color.B };
                    colorStatus = _writeAppSettings(2, 81, colorData.Length, colorData);

                    var modeData = new byte[] { 0x08 };
                    modeStatus = _writeAppSettings(2, 32, modeData.Length, modeData);
                }

                if (!_loggedFirstStatus)
                {
                    _loggedFirstStatus = true;
                    RadioLog.Info($"{LogTag}：InsydeDCHU 首帧状态回显 SetDCHU_Data(103)={dchuStatus}, WriteAppSettings(2,81)={colorStatus?.ToString() ?? "-"}, WriteAppSettings(2,32)={modeStatus?.ToString() ?? "-"}");
                }

                _lastColor = color;
                _loggedPushError = false;
                return true;
            }
            catch (Exception ex)
            {
                if (!_loggedPushError)
                {
                    _loggedPushError = true;
                    RadioLog.Warn($"{LogTag}：InsydeDCHU 调用异常：{ex.Message}");
                }
                return false;
            }
        }

        public void Dispose()
        {
            var handle = Interlocked.Exchange(ref _handle, IntPtr.Zero);
            if (handle != IntPtr.Zero) NativeLibrary.Free(handle);
        }
    }
}
