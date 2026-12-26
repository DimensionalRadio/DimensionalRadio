using System.ComponentModel;
using System.Diagnostics;

namespace DimensionalRadio.Core.Lighting;

/// <summary>
/// 机械键盘灯控。协议和按键布局支持主流公版方案（如中颖 SinoWealth 258A:010C、FL/1STPLAYER、逐键/整包特性报告、
/// 0xFF1C 写入、单包写入、QMK SignalRGB、AULA Nova98 和 RK 流式特性报告），全部以原生 C# 直连 HID。
/// 不加载 JS，不联网下载脚本，按 VID/PID 和 HID 接口信息匹配型号。
/// </summary>
public sealed partial class KeyboardLightingBackend : IDisposable
{
    private const string LogTag = "键盘灯效";
    private const int RetryDelayMs = 15000;
    private const int FrameIntervalMs = 50;

    private enum ColorOrder { Rgb, Grb }

    // U/V 用 0..254 表示在灯布画布上的相对位置，U=255 表示这个键没有屏幕坐标（只有灯珠占位）。
    private readonly record struct KeySlot(ushort LedId, byte U, byte V)
    {
        public bool HasColor => U != 255;
    }

    private abstract record Profile(
        string Name,
        ushort VendorId,
        ushort ProductId,
        int Interface,
        int UsagePage,
        int Usage,
        int Collection,
        string? Hint,
        KeySlot[] Slots)
    {
        public bool MatchesEndpoint(HidInterfaceInfo iface)
        {
            if (VendorId != iface.VendorId
                || ProductId != iface.ProductId
                || (Interface >= 0 && Interface != iface.InterfaceNumber)
                || (UsagePage >= 0 && UsagePage != iface.UsagePage)
                || (Usage >= 0 && Usage != iface.Usage)
                || (Collection >= 0 && Collection != iface.Collection))
            {
                return false;
            }

            // 同一 MI/UsagePage/Usage 下常有多个顶层集合（如 258A:010C 同时暴露 Feat=6、Feat=520、Feat=0），
            // 必须按协议最小报告长度过滤，防止误连到短报告集合导致发包失败。
            return this switch
            {
                FeatureBlockProfile block => iface.FeatureReportLength >= block.ReportLength,
                FeaturePerKeyProfile or RkStreamFeatureProfile => iface.FeatureReportLength >= 64,
                GroupedOutputProfile => iface.OutputReportLength >= 64,
                FlProfile or NrfWriteProfile => iface.OutputReportLength >= 64,
                SimpleWriteProfile simple => iface.OutputReportLength >= simple.ReportLength,
                QmkSignalRgbProfile qmk => iface.OutputReportLength >= qmk.ReportLength,
                AulaNovaProfile aula => iface.OutputReportLength >= aula.ReportLength,
                _ => true
            };
        }
    }

    private sealed record FlProfile(
        string Name, ushort VendorId, ushort ProductId, string? Hint, KeySlot[] Slots)
        : Profile(Name, VendorId, ProductId, 2, 0xFF1B, 0x0091, 0, Hint, Slots);

    private sealed record FeaturePerKeyProfile(
        string Name, ushort VendorId, ushort ProductId,
        int Interface, int UsagePage, int Usage, int Collection,
        string? Hint, KeySlot[] Slots,
        byte StartByte9, byte RefreshByte2, bool ExtraReportAfterGet, int DelayMs)
        : Profile(Name, VendorId, ProductId, Interface, UsagePage, Usage, Collection, Hint, Slots);

    private sealed record FeatureBlockProfile(
        string Name, ushort VendorId, ushort ProductId,
        int Interface, int UsagePage, int Usage, int Collection,
        string? Hint, KeySlot[] Slots,
        byte[] Header, int ReportLength, ColorOrder Order, byte[]? InitPacket)
        : Profile(Name, VendorId, ProductId, Interface, UsagePage, Usage, Collection, Hint, Slots);

    private sealed record NrfWriteProfile(
        string Name, ushort VendorId, ushort ProductId, string? Hint, KeySlot[] Slots,
        bool KeyInit, bool LedShow, int ChunkSize = 56, int DelayMs = 0, int PacketCount = 7, bool IrokInit = false)
        : Profile(Name, VendorId, ProductId, 1, 0xFF1C, 0x0092, -1, Hint, Slots);

    private sealed record SimpleWriteProfile(
        string Name, ushort VendorId, ushort ProductId, int Interface, string? Hint, KeySlot[] Slots,
        byte[] Header, int ReportLength, ColorOrder Order)
        : Profile(Name, VendorId, ProductId, Interface, -1, -1, -1, Hint, Slots);

    private sealed record QmkSignalRgbProfile(
        string Name, ushort VendorId, ushort ProductId, int Interface, string? Hint, KeySlot[] Slots,
        int ReportLength, int LedsPerPacket = 9)
        : Profile(Name, VendorId, ProductId, Interface, -1, -1, -1, Hint, Slots);

    private sealed record AulaNovaProfile(
        string Name, ushort VendorId, ushort ProductId, int Interface, int UsagePage, string? Hint, KeySlot[] Slots,
        int ReportLength, int ChunkSize, int PacketCount, int DelayMs = 14)
        : Profile(Name, VendorId, ProductId, Interface, UsagePage, -1, -1, Hint, Slots);

    private sealed record RkStreamFeatureProfile(
        string Name, ushort VendorId, ushort ProductId, string? Hint, KeySlot[] Slots,
        int DataZones, byte[] FakeZones)
        : Profile(Name, VendorId, ProductId, 1, 0xFF00, 1, 5, Hint, Slots);

    // 64 字节 Output Report 0x09 0x08 颜色分组流（如 AULA Hero 68 HE Air，纯易失性实时帧）。
    private sealed record GroupedOutputProfile(
        string Name, ushort VendorId, ushort ProductId,
        int Interface, int UsagePage, int Usage, int Collection,
        string? Hint, KeySlot[] Slots,
        int DelayMs = 1)
        : Profile(Name, VendorId, ProductId, Interface, UsagePage, Usage, Collection, Hint, Slots);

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

    private Profile? _profile;
    private HidInterfaceInfo _interface;
    private IntPtr _handle;

    public KeyboardLightingBackend()
    {
        _loop = Task.Run(() => LoopAsync(_cts.Token));
    }

    private static string[]? _cachedSupportedModels;

    public static IReadOnlyList<string> SupportedModels =>
        _cachedSupportedModels ??= AllProfiles.Select(profile => profile.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    // 中颖 SinoWealth 258A:010C 520 字节 Feature Report 0x06 实时单键 RGB 流包头（易失性，不写板载 Flash）。
    private static byte[] CreateSinoWealthLiveHeader() => [0x06, 0x08, 0x00, 0x00, 0x01, 0x00, 0x7A, 0x01];

    // 标准 6 行（共 126 颗槽位）2D 坐标表，按 activeColumns 铺满横向宽度：
    // 如 AULA F87 Pro 实测 17 列（col 0..16），F75 16 列，带小键盘配列 21 列。
    private static KeySlot[] BuildSinoWealthSlots(int activeColumns = 21)
    {
        var maxCol = Math.Max(1, activeColumns - 1);
        var slots = new KeySlot[126];
        var index = 0;
        for (var col = 0; col < 21; col++)
        {
            var u = (byte)(Math.Min(col, maxCol) * 254 / maxCol);
            for (var row = 0; row < 6; row++)
            {
                var v = (byte)(row * 254 / 5);
                slots[index++] = new KeySlot((ushort)(col * 6 + row), u, v);
            }
        }
        return slots;
    }

    private long _nextConflictProbeAt;
    private string? _conflictingApp;

    private string? DetectConflictingApp()
    {
        var now = Environment.TickCount64;
        if (now < _nextConflictProbeAt) return _conflictingApp;
        _nextConflictProbeAt = now + 5000;

        string[] processNames = ["SignalRgb", "AULA", "AULA_F87", "AULA_F75", "AULA_F99"];
        foreach (var procName in processNames)
        {
            try
            {
                var procs = Process.GetProcessesByName(procName);
                var running = procs.Length > 0;
                foreach (var p in procs) p.Dispose();
                if (running)
                {
                    _conflictingApp = procName.StartsWith("AULA", StringComparison.OrdinalIgnoreCase)
                        ? "狼蛛官方驱动"
                        : "SignalRGB";
                    return _conflictingApp;
                }
            }
            catch
            {
                // 忽略进程枚举权限异常。
            }
        }

        _conflictingApp = null;
        return null;
    }

    public string StatusText
    {
        get
        {
            if (!_enabled) return "未启用";
            if (_handle == IntPtr.Zero) return "未检测到支持的键盘";
            var name = _profile?.Name ?? "键盘";
            var conflict = DetectConflictingApp();
            return conflict is null
                ? $"已连接（{name}）"
                : $"已连接（{name} · 检测到 {conflict} 运行中，如闪烁请关闭其灯效）";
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

                if (_handle == IntPtr.Zero)
                {
                    if (Environment.TickCount64 >= nextAttempt) Connect();
                    await Task.Delay(120, token);
                    continue;
                }
                await Task.Delay(FrameIntervalMs, token);

                WebLedFrame? frame = null;
                lock (_gate)
                {
                    if (_dirty && _latestFrame is not null)
                    {
                        frame = _latestFrame;
                        _dirty = false;
                    }
                    else if (_profile is FeatureBlockProfile block && IsSinoWealth0608Profile(block) && _latestFrame is not null)
                    {
                        // 中颖 0x06 0x08 实时流停发会超时退回板载背光，必须按 20Hz 持续保活重发。
                        frame = _latestFrame;
                    }
                }

                if (frame is null) continue;

                try
                {
                    ApplyFrame(frame);
                }
                catch (Exception exception)
                {
                    ReleaseDevice();
                    ScheduleRetry("写入键盘灯效失败", exception);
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
        var candidates = new List<(Profile Profile, HidInterfaceInfo Interface, int Score)>();
        foreach (var iface in interfaces)
        {
            foreach (var profile in AllProfiles)
            {
                if (!profile.MatchesEndpoint(iface)) continue;
                candidates.Add((profile, iface, Score(profile, iface)));
            }
        }

        if (candidates.Count == 0)
        {
            ScheduleRetry($"未检测到支持的机械键盘（内置 {AllProfiles.Length} 款型号），稍后重试");
            return;
        }

        var conflictingKeys = candidates
            .GroupBy(item => (item.Interface.VendorId, item.Interface.ProductId))
            .Where(group => group.Select(item => item.Profile.GetType()).Distinct().Count() > 1)
            .Select(group => group.Key)
            .ToHashSet();

        Exception? lastError = null;
        foreach (var candidate in candidates.OrderByDescending(item => item.Score))
        {
            if (candidate.Score == 0 && conflictingKeys.Contains((candidate.Interface.VendorId, candidate.Interface.ProductId)))
            {
                // 同 VID/PID 存在多种私有协议且设备名完全没命中，跳过盲发初始化包以免打乱未知键盘。
                continue;
            }
            IntPtr handle = IntPtr.Zero;
            try
            {
                handle = HidDeviceApi.Open(candidate.Interface.Path, overlapped: false);
                _handle = handle;
                _profile = candidate.Profile;
                _interface = candidate.Interface;
                InitializeProfile(candidate.Profile);
                lock (_gate)
                {
                    _loggedUnavailable = false;
                    _nextConnectAttemptAt = 0;
                    _dirty = _latestFrame is not null;
                }
                RadioLog.Info($"{LogTag}：已连接 {candidate.Profile.Name}（{candidate.Interface.Name}，接口 {candidate.Interface.InterfaceNumber}，Feat={candidate.Interface.FeatureReportLength}，Out={candidate.Interface.OutputReportLength}）");
                return;
            }
            catch (Exception exception)
            {
                lastError = exception;
                _profile = null;
                _handle = IntPtr.Zero;
                HidDeviceApi.Close(handle);
            }
        }

        ScheduleRetry("打开键盘 HID 接口失败", lastError);
    }

    private static int Score(Profile profile, HidInterfaceInfo iface)
    {
        var product = NormalizeText(iface.Name);
        if (product.Length == 0) return 0;
        var hint = NormalizeText(profile.Hint);
        if (hint.Length > 0)
        {
            if (string.Equals(product, hint, StringComparison.OrdinalIgnoreCase)) return 4;
            if (product.Contains(hint, StringComparison.OrdinalIgnoreCase)) return 3;
            if (product.Length >= 4 && hint.Contains(product, StringComparison.OrdinalIgnoreCase)) return 2;
        }
        var name = NormalizeText(profile.Name);
        if (name.Length > 0 && product.Contains(name, StringComparison.OrdinalIgnoreCase)) return 1;
        return 0;
    }

    private static string NormalizeText(string? text) =>
        string.IsNullOrEmpty(text) ? string.Empty : new string(text.Where(char.IsLetterOrDigit).ToArray());

    private void InitializeProfile(Profile profile)
    {
        switch (profile)
        {
            case FlProfile:
                WriteOutput([0x01, 0x0D], 64);
                WriteOutput([0x01, 0x15], 64);
                WriteOutput([0x01, 0x0A], 64);
                WriteOutput([0x01, 0x02], 64);
                WriteOutput([0x01, 0x07, 0x00, 0x00, 0x00, 0x0E, 0x00, 0x04, 0x03, 0xFF], 64);
                WriteOutput([0x01, 0x17, 0x00, 0x00, 0x00, 0x01, 0x01], 64);
                WriteOutput([0x01, 0x08, 0x00, 0x00, 0x00, 0x0D, 0x02, 0x03, 0x03, 0xFF, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x01], 64);
                break;
            case FeatureBlockProfile { InitPacket: { } initPacket } block:
                SendFeature(initPacket, block.ReportLength);
                break;
            case NrfWriteProfile { IrokInit: true }:
                WriteOutput([0x04, 0x01, 0x00, 0x01], 64);
                WriteOutput([0x04, 0x66, 0x01, 0x06, 0x09], 64);
                WriteOutput([0x04, 0x02, 0x00, 0x02], 64);
                break;
            case NrfWriteProfile { KeyInit: true }:
                WriteOutput([0x04, 0x8C, 0x00, 0x0B, 0x30, 0x50, 0x01], 64);
                break;
            case QmkSignalRgbProfile qmk:
                WriteOutput([0x00, 0x25], qmk.ReportLength);
                Thread.Sleep(30);
                break;
            case AulaNovaProfile aula:
            {
                var mode = new byte[aula.ReportLength];
                mode[1] = 0xAA;
                mode[2] = 0x23;
                mode[3] = 0x10;
                mode[7] = 0x01;
                mode[9] = 0x14;
                mode[10] = 0xA3;
                mode[11] = 0x2E;
                mode[12] = 0xFF;
                mode[13] = 0xFF;
                mode[18] = 0x06;
                mode[19] = 0x04;
                mode[23] = 0xAA;
                mode[24] = 0x55;
                WriteOutput(mode, aula.ReportLength);
                Thread.Sleep(50);
                break;
            }
        }
    }

    private void ApplyFrame(WebLedFrame frame)
    {
        switch (_profile)
        {
            case FlProfile profile:
                ApplyFl(profile, frame);
                break;
            case FeaturePerKeyProfile profile:
                ApplyFeaturePerKey(profile, frame);
                break;
            case FeatureBlockProfile profile:
                ApplyFeatureBlock(profile, frame);
                break;
            case NrfWriteProfile profile:
                ApplyNrfWrite(profile, frame);
                break;
            case SimpleWriteProfile profile:
                ApplySimpleWrite(profile, frame);
                break;
            case QmkSignalRgbProfile profile:
                ApplyQmkSignalRgb(profile, frame);
                break;
            case AulaNovaProfile profile:
                ApplyAulaNova(profile, frame);
                break;
            case RkStreamFeatureProfile profile:
                ApplyRkStreamFeature(profile, frame);
                break;
            case GroupedOutputProfile profile:
                ApplyGroupedOutput(profile, frame);
                break;
        }
    }

    // FL/1STPLAYER：7 行各 18 颗灯（第 8 行只发 6 颗），最后两条命令提交。
    private void ApplyFl(FlProfile profile, WebLedFrame frame)
    {
        var rgb = new byte[432];
        foreach (var slot in profile.Slots)
        {
            var offset = slot.LedId * 3;
            if (offset + 2 >= rgb.Length) continue;
            var color = Sample(frame, slot);
            rgb[offset] = color.R;
            rgb[offset + 1] = color.G;
            rgb[offset + 2] = color.B;
        }

        for (var row = 0; row <= 7; row++)
        {
            var packet = new byte[64];
            packet[0] = 0x01;
            packet[1] = 0x0F;
            packet[4] = (byte)row;
            var count = row == 7 ? 18 : 54;
            packet[5] = (byte)count;
            Array.Copy(rgb, row * 54, packet, 6, count);
            WriteOutput(packet, 64);
        }
        WriteOutput([0x01, 0x0F, 0x01, 0x00, 0x00, 0x36], 64);
        WriteOutput([0x01, 0x0F, 0x01, 0x00, 0x01, 0x2D], 64);
    }

    // 65 字节特性报告：先发开启刷新命令，再发 7 包逐键数据（每包 16 颗灯），最后全灭包 + 提交 + 读回状态。
    private void ApplyFeaturePerKey(FeaturePerKeyProfile profile, WebLedFrame frame)
    {
        var slots = profile.Slots;
        var data = new byte[7 * 64];
        var count = Math.Min(slots.Length, 112);
        for (var i = 0; i < count; i++)
        {
            var slot = slots[i];
            var offset = i * 4;
            data[offset] = (byte)slot.LedId;
            if (!slot.HasColor) continue;
            var color = Sample(frame, slot);
            data[offset + 1] = color.R;
            data[offset + 2] = color.G;
            data[offset + 3] = color.B;
        }

        var start = new byte[65];
        start[1] = 0x04;
        start[2] = 0x20;
        start[9] = profile.StartByte9;
        SendFeature(start, 65);
        var read = GetFeature(65);
        if (profile.ExtraReportAfterGet)
        {
            var echo = read ?? new byte[65];
            SendFeature(echo, echo.Length);
        }

        for (var packetIndex = 0; packetIndex < 7; packetIndex++)
        {
            var packet = new byte[65];
            Array.Copy(data, packetIndex * 64, packet, 1, 64);
            SendFeature(packet, 65);
            if (profile.DelayMs > 0) Thread.Sleep(profile.DelayMs);
        }

        SendFeature(new byte[65], 65);
        var refresh = new byte[65];
        refresh[1] = 0x04;
        refresh[2] = profile.RefreshByte2;
        SendFeature(refresh, 65);
        GetFeature(65);
    }

    // 一整包特性报告：固定包头 + 按键 LED 的 RGB 数据，缺的字节补 0，设备自己按报告长度收。
    private void ApplyFeatureBlock(FeatureBlockProfile profile, WebLedFrame frame)
    {
        var buffer = new byte[profile.ReportLength];
        Array.Copy(profile.Header, buffer, Math.Min(profile.Header.Length, buffer.Length));
        foreach (var slot in profile.Slots)
        {
            var offset = profile.Header.Length + slot.LedId * 3;
            if (offset + 2 >= buffer.Length) continue;
            var color = Sample(frame, slot);
            buffer[offset] = profile.Order == ColorOrder.Rgb ? color.R : color.G;
            buffer[offset + 1] = profile.Order == ColorOrder.Rgb ? color.G : color.R;
            buffer[offset + 2] = color.B;
        }
        SendFeature(buffer, profile.ReportLength);
    }

    private static bool IsSinoWealth0608Profile(FeatureBlockProfile block) =>
        block.ReportLength >= 520
        && block.Header.Length >= 8
        && block.Header[0] == 0x06
        && block.Header[1] == 0x08
        && block.Header[2] == 0x00
        && block.Header[3] == 0x00
        && block.Header[4] == 0x01
        && block.Header[5] == 0x00
        && block.Header[6] == 0x7A
        && block.Header[7] == 0x01;

    // 0xFF1C 写入协议：有线每次 56 字节发 7 包，无线（如 VGN98Pro Wireless）每次 24 字节发 16 包。
    private void ApplyNrfWrite(NrfWriteProfile profile, WebLedFrame frame)
    {
        var chunk = profile.ChunkSize;
        var count = profile.PacketCount;
        var rgb = new byte[Math.Max(chunk * count, 392)];
        foreach (var slot in profile.Slots)
        {
            var offset = slot.LedId * 3;
            if (offset + 2 >= rgb.Length) continue;
            var color = Sample(frame, slot);
            rgb[offset] = color.R;
            rgb[offset + 1] = color.G;
            rgb[offset + 2] = color.B;
        }

        for (var index = 0; index < count; index++)
        {
            var packet = new byte[64];
            var sum = 0;
            var start = index * chunk;
            for (var i = 0; i < chunk; i++)
            {
                var value = start + i < rgb.Length ? rgb[start + i] : (byte)0;
                packet[8 + i] = value;
                sum += value;
            }
            int total;
            byte lengthByte;
            if (chunk == 24)
            {
                total = sum + (index >= 11 ? (index - 11) * chunk + 0x33 : start + 0x2A);
                lengthByte = 0x18;
            }
            else
            {
                total = sum + (index >= 5 ? (index - 5) * chunk + 0x63 : start + 0x4A);
                lengthByte = (byte)(index == count - 1 ? 0x30 : 0x38);
            }
            packet[0] = 0x04;
            packet[1] = (byte)(total & 0xFF);
            packet[2] = (byte)((total >> 8) & 0xFF);
            packet[3] = 0x12;
            packet[4] = lengthByte;
            packet[5] = (byte)(start & 0xFF);
            packet[6] = (byte)((start >> 8) & 0xFF);
            WriteOutput(packet, 64);
            if (profile.DelayMs > 0) Thread.Sleep(profile.DelayMs);
        }

        if (profile.LedShow)
            WriteOutput([0x04, 0x93, 0x00, 0x12, 0x30, 0x50, 0x01], 64);
    }

    // 单包 Output 写入（如 Gai17Pad）。
    private void ApplySimpleWrite(SimpleWriteProfile profile, WebLedFrame frame)
    {
        var buffer = new byte[profile.ReportLength];
        Array.Copy(profile.Header, buffer, Math.Min(profile.Header.Length, buffer.Length));
        foreach (var slot in profile.Slots)
        {
            var offset = profile.Header.Length + slot.LedId * 3;
            if (offset + 2 >= buffer.Length) continue;
            var color = Sample(frame, slot);
            buffer[offset] = profile.Order == ColorOrder.Rgb ? color.R : color.G;
            buffer[offset + 1] = profile.Order == ColorOrder.Rgb ? color.G : color.R;
            buffer[offset + 2] = color.B;
        }
        WriteOutput(buffer, profile.ReportLength);
    }

    // 64 字节 Output Report 0x09 0x08 颜色分组实时流（如 AULA Hero 68 HE Air）：
    // 按 (R,G,B) 分组编码，超过 40 组时按曼哈顿距离 <= 15 合并相近色，末尾字节取 0xFF - (sum & 0xFF) 校验和。
    private void ApplyGroupedOutput(GroupedOutputProfile profile, WebLedFrame frame)
    {
        var groups = new List<(byte R, byte G, byte B, List<byte> Indexes)>();
        var indexByColor = new Dictionary<int, int>();

        foreach (var slot in profile.Slots)
        {
            if (!slot.HasColor) continue;
            var color = Sample(frame, slot);
            var key = (color.R << 16) | (color.G << 8) | color.B;
            if (indexByColor.TryGetValue(key, out var groupIndex))
            {
                groups[groupIndex].Indexes.Add((byte)slot.LedId);
            }
            else
            {
                indexByColor[key] = groups.Count;
                groups.Add((color.R, color.G, color.B, [(byte)slot.LedId]));
            }
        }

        var merged = groups;
        if (groups.Count > 40)
        {
            merged = new List<(byte R, byte G, byte B, List<byte> Indexes)>(40);
            var used = new bool[groups.Count];
            for (var i = 0; i < groups.Count; i++)
            {
                if (used[i]) continue;
                var main = groups[i];
                var combined = new List<byte>(main.Indexes);
                used[i] = true;
                for (var j = i + 1; j < groups.Count; j++)
                {
                    if (used[j]) continue;
                    var other = groups[j];
                    var distance = Math.Abs(main.R - other.R) + Math.Abs(main.G - other.G) + Math.Abs(main.B - other.B);
                    if (distance <= 15)
                    {
                        combined.AddRange(other.Indexes);
                        used[j] = true;
                    }
                }
                merged.Add((main.R, main.G, main.B, combined));
                if (merged.Count >= 40) break;
            }

            // 超出 40 组的剩余按键归并到色距最近的已有组，避免个别按键卡在上一帧旧颜色。
            for (var i = 0; i < groups.Count; i++)
            {
                if (used[i]) continue;
                var extra = groups[i];
                var bestIndex = 0;
                var bestDist = int.MaxValue;
                for (var m = 0; m < merged.Count; m++)
                {
                    var target = merged[m];
                    var dist = Math.Abs(target.R - extra.R) + Math.Abs(target.G - extra.G) + Math.Abs(target.B - extra.B);
                    if (dist < bestDist)
                    {
                        bestDist = dist;
                        bestIndex = m;
                    }
                }
                merged[bestIndex].Indexes.AddRange(extra.Indexes);
            }
        }

        var payload = new List<byte>(merged.Count * 6);
        foreach (var group in merged)
        {
            payload.Add(group.R);
            payload.Add(group.G);
            payload.Add(group.B);
            payload.Add((byte)group.Indexes.Count);
            payload.AddRange(group.Indexes);
        }

        const int chunkSize = 56;
        var totalPackets = (payload.Count + chunkSize - 1) / chunkSize;
        for (var packetIndex = 0; packetIndex < totalPackets; packetIndex++)
        {
            var offset = packetIndex * chunkSize;
            var chunkLen = Math.Min(chunkSize, payload.Count - offset);
            var packet = new byte[64];
            packet[0] = 0x09;
            packet[1] = 0x08;
            packet[2] = 0x01;
            packet[3] = 0x00;
            packet[4] = (byte)totalPackets;
            packet[5] = (byte)packetIndex;
            packet[6] = (byte)chunkLen;
            for (var i = 0; i < chunkLen; i++) packet[7 + i] = payload[offset + i];

            var sum = 0;
            for (var i = 0; i < 63; i++) sum += packet[i];
            packet[63] = (byte)(0xFF - (sum & 0xFF));

            WriteOutput(packet, 64);
            if (profile.DelayMs > 0) Thread.Sleep(profile.DelayMs);
        }
    }

    // QMK SignalRGB 协议（如 GG75）：命令 0x24 分包发 RGB，每包 9 颗灯，索引必须对应真实 LedId。
    private void ApplyQmkSignalRgb(QmkSignalRgbProfile profile, WebLedFrame frame)
    {
        var slots = profile.Slots;
        if (slots.Length == 0) return;

        var maxLedId = 0;
        foreach (var slot in slots)
        {
            if (slot.LedId <= 255 && slot.LedId > maxLedId)
                maxLedId = slot.LedId;
        }

        var colors = new LedColor[maxLedId + 1];
        foreach (var slot in slots)
        {
            if (slot.LedId < colors.Length)
                colors[slot.LedId] = Sample(frame, slot);
        }

        var ledsPerPacket = Math.Max(1, profile.LedsPerPacket);
        for (var start = 0; start < colors.Length; start += ledsPerPacket)
        {
            var count = Math.Min(ledsPerPacket, colors.Length - start);
            var packet = new byte[profile.ReportLength];
            packet[0] = 0x00;
            packet[1] = 0x24;
            packet[2] = (byte)start;
            packet[3] = (byte)count;
            for (var i = 0; i < count; i++)
            {
                var color = colors[start + i];
                var offset = 4 + i * 3;
                if (offset + 2 >= packet.Length) break;
                packet[offset] = color.R;
                packet[offset + 1] = color.G;
                packet[offset + 2] = color.B;
            }
            WriteOutput(packet, profile.ReportLength);
        }
    }

    // AULA Nova98 有线/2.4G：128 项 [keyId, R, G, B] 共 512 字节，先发 AA 24 分片再发最后 8 字节提交。
    private void ApplyAulaNova(AulaNovaProfile profile, WebLedFrame frame)
    {
        var table = new byte[512];
        for (var id = 0; id < 128; id++) table[id * 4] = (byte)id;
        foreach (var slot in profile.Slots)
        {
            var target = slot.LedId * 4;
            if (target + 3 >= table.Length) continue;
            var color = Sample(frame, slot);
            table[target + 1] = color.R;
            table[target + 2] = color.G;
            table[target + 3] = color.B;
        }

        for (var segment = 0; segment < profile.PacketCount; segment++)
        {
            var offset = segment * profile.ChunkSize;
            var packet = new byte[profile.ReportLength];
            packet[1] = 0xAA;
            packet[2] = 0x24;
            packet[3] = (byte)profile.ChunkSize;
            packet[4] = (byte)(offset & 0xFF);
            packet[5] = (byte)((offset >> 8) & 0xFF);
            Array.Copy(table, offset, packet, 9, Math.Min(profile.ChunkSize, table.Length - offset));
            WriteOutput(packet, profile.ReportLength);
            if (profile.DelayMs > 0) Thread.Sleep(profile.DelayMs);
        }

        var finalPacket = new byte[profile.ReportLength];
        finalPacket[1] = 0xAA;
        finalPacket[2] = 0x24;
        finalPacket[3] = 0x08;
        finalPacket[4] = 0xF8;
        finalPacket[5] = 0x01;
        finalPacket[7] = 0x01;
        Array.Copy(table, 504, finalPacket, 9, 8);
        WriteOutput(finalPacket, profile.ReportLength);
        if (profile.DelayMs > 0) Thread.Sleep(profile.DelayMs);
    }

    // Royal Kludge 流式特性报告（RK G68 / RK98）：0x0A 0x07 开头，vKeys 为 RGBData 字节偏移。
    private void ApplyRkStreamFeature(RkStreamFeatureProfile profile, WebLedFrame frame)
    {
        var data = new byte[425];
        foreach (var slot in profile.Slots)
        {
            var offset = slot.LedId;
            if (offset + 2 >= data.Length) continue;
            var color = Sample(frame, slot);
            data[offset] = color.R;
            data[offset + 1] = color.G;
            data[offset + 2] = color.B;
        }

        var first = new byte[65];
        first[0] = 0x0A;
        first[1] = 0x07;
        first[2] = 0x01;
        first[3] = 0x06;
        Array.Copy(data, 0, first, 4, 61);
        SendFeature(first, 65);

        var pos = 61;
        for (var zone = 2; zone <= profile.DataZones; zone++)
        {
            var packet = new byte[65];
            packet[0] = 0x0A;
            packet[1] = 0x07;
            packet[2] = (byte)zone;
            var len = Math.Min(62, data.Length - pos);
            if (len > 0) Array.Copy(data, pos, packet, 3, len);
            pos += 62;
            Thread.Sleep(1);
            SendFeature(packet, 65);
        }

        foreach (var zone in profile.FakeZones)
        {
            var fake = new byte[65];
            fake[0] = 0x0A;
            fake[1] = 0x07;
            fake[2] = zone;
            Thread.Sleep(1);
            SendFeature(fake, 65);
        }
    }

    private static LedColor Sample(WebLedFrame frame, KeySlot slot)
    {
        if (!slot.HasColor) return LedColor.Black;
        if (frame.Solid is { } solid) return solid;
        return frame.SampleNormalized(slot.U / 254.0, slot.V / 254.0);
    }

    private void WriteOutput(byte[] packet, int length)
    {
        if (_handle == IntPtr.Zero) return;
        var size = Math.Max(length, Math.Max(0, _interface.OutputReportLength));
        var buffer = new byte[size];
        Array.Copy(packet, buffer, Math.Min(packet.Length, Math.Min(length, size)));
        HidDeviceApi.Write(_handle, buffer, buffer.Length);
    }

    private void SendFeature(byte[] packet, int length)
    {
        if (_handle == IntPtr.Zero) return;
        var size = Math.Max(length, Math.Max(0, _interface.FeatureReportLength));
        var buffer = new byte[size];
        Array.Copy(packet, buffer, Math.Min(packet.Length, Math.Min(length, size)));
        HidDeviceApi.SetFeature(_handle, buffer, buffer.Length);
    }

    private byte[]? GetFeature(int length, byte reportId = 0)
    {
        if (_handle == IntPtr.Zero) return null;
        var size = Math.Max(length, Math.Max(0, _interface.FeatureReportLength));
        if (size <= 0) return null;
        var buffer = new byte[size];
        buffer[0] = reportId;
        return HidDeviceApi.GetFeature(_handle, buffer, buffer.Length) ? buffer : null;
    }

    private void ScheduleRetry(string message, Exception? exception = null)
    {
        lock (_gate)
        {
            _nextConnectAttemptAt = Environment.TickCount64 + RetryDelayMs;
            if (_loggedUnavailable) return;
            _loggedUnavailable = true;
        }

        if (exception is null) RadioLog.Info($"{LogTag}：{message}");
        else RadioLog.Warn($"{LogTag}：{message}，稍后自动重试", exception);
    }

    private void ReleaseDevice()
    {
        var handle = _handle;
        var profile = _profile;
        _handle = IntPtr.Zero;
        _profile = null;
        if (handle == IntPtr.Zero) return;
        if (profile is QmkSignalRgbProfile qmk)
        {
            try
            {
                var size = Math.Max(qmk.ReportLength, Math.Max(0, _interface.OutputReportLength));
                var disable = new byte[size];
                disable[1] = 0x26;
                HidDeviceApi.Write(handle, disable, disable.Length);
            }
            catch { }
        }
        try { HidDeviceApi.Close(handle); } catch { }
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
}