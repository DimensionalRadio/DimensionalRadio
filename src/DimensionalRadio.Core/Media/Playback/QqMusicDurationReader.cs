using System.Diagnostics;
using System.Globalization;

namespace DimensionalRadio.Core.Media.Playback;

/// <summary>
/// 只读取 QQ 音乐当前曲目的精确总时长（毫秒），供视频壁纸自动偏移对齐使用。
///
/// QQ 音乐通过 SMTC 上报的时长是整秒（例如 279s），实际歌曲可能长 279.5s，会导致尾部对齐偏差半秒左右。
/// 这里按 QQMusic.dll 版本偏移表读取当前歌曲结构里的毫秒时长字段，不改写播放快照（进度条 / 歌词仍用播放器上报值）。
/// 偏移表移植自 VTB-LINK/Metabox-Nexus-PlayerCap（MIT）的 player/qqmusic/mem.go。
/// 读取前会用 SMTC 上报的时长交叉校验，换歌、版本不匹配或读取失败时回退到原时长。
/// </summary>
internal sealed class QqMusicDurationReader : IDisposable
{
    internal sealed record Layout(uint StructOffset, uint DurationOffset, bool DurationInSeconds, string Version);

    // 已验证的 QQMusic.dll 版本偏移（Struct1 = 当前歌曲显示结构体相对 QQMusic.dll 基址的 RVA）。
    private static readonly Layout[] KnownLayouts =
    [
        new(0xB63ED0, 0x44, true, "20.05"),
        new(0xB75840, 0x68, false, "21.81"),
        new(0xC87C80, 0x68, false, "22.16"),
        new(0xC95EA0, 0xE8, false, "22.22"),
        new(0xC281E8, 0x10, false, "22.26"),
        new(0xC332D8, 0x10, false, "22.31"),
        new(0xC40548, 0x10, false, "22.41"),
        new(0xC58BD0, 0x10, false, "22.52"),
        new(0xC6DBA0, 0x10, false, "22.60"),
        new(0xC7BCF0, 0x10, false, "22.71"),
        new(0xC7DCF0, 0x10, false, "22.76"),
        new(0xCCB488, 0x10, false, "22.81"),
        new(0xCCB468, 0x10, false, "22.82"),
        new(0xCFEC60, 0x10, false, "22.91")
    ];

    private const string ProcessName = "QQMusic.exe";
    private const string ModuleName = "QQMusic.dll";
    private static readonly TimeSpan AttachRetryDelay = TimeSpan.FromSeconds(20);

    private readonly object _gate = new();
    private ProcessMemory? _memory;
    private nint _durationAddress;
    private bool _durationInSeconds;
    private DateTimeOffset _retryAfter = DateTimeOffset.MinValue;
    private bool _disposed;

    /// <summary>
    /// 尝试读取当前歌曲的精确时长（秒）。sourceId 必须是 QQ 音乐；读不到、版本不匹配或与 SMTC 时长差太多时返回 false。
    /// </summary>
    public bool TryRead(string sourceId, double smtcDurationSeconds, out double durationSeconds)
    {
        durationSeconds = 0;
        if (!sourceId.Contains("QQMusic", StringComparison.OrdinalIgnoreCase)) return false;

        lock (_gate)
        {
            if (_disposed) return false;

            if (_memory is null && !Attach()) return false;

            var memory = _memory;
            if (memory is null) return false;

            try
            {
                if (!memory.TryReadInt32(_durationAddress, out var raw)) return DetachAndFail();

                var milliseconds = _durationInSeconds ? (uint)raw * 1000d : (uint)raw;
                if (milliseconds is < 5_000 or > 3_600_000) return DetachAndFail();

                var seconds = milliseconds / 1000.0;

                // 换歌瞬间、读错版本偏移或其他进程抢占时先拒收，别把错时长拿去算壁纸偏移。
                // SMTC 在换歌后头几拍还可能挂着上一首的时长（差几秒很常见），校验窗口留宽一点；
                // 读错偏移得到的离谱值通常也过不了 5s~1h 的范围检查。
                if (smtcDurationSeconds is > 0 && Math.Abs(seconds - smtcDurationSeconds) > 8) return false;

                durationSeconds = seconds;
                return true;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                RadioLog.Warn($"QQ 音乐精确时长读取失败：{exception.Message}");
                return DetachAndFail();
            }
        }
    }

    private bool DetachAndFail()
    {
        Detach();
        _retryAfter = DateTimeOffset.Now + AttachRetryDelay;
        return false;
    }

    private bool Attach()
    {
        if (DateTimeOffset.Now < _retryAfter) return false;

        foreach (var candidate in ProcessIdentity.Find(ProcessName))
        {
            ProcessMemory? memory = null;
            try
            {
                var playerVersion = ReadVersion(candidate.ExecutablePath);
                if (!TryResolveLayout(playerVersion, out var layout, out var exact)) continue;

                using var process = Process.GetProcessById(candidate.ProcessId);
                var module = process.Modules.OfType<ProcessModule>().FirstOrDefault(item =>
                    string.Equals(item.ModuleName, ModuleName, StringComparison.OrdinalIgnoreCase));
                if (module is null) continue;

                memory = ProcessMemory.TryOpen(candidate.ProcessId, out var openError);
                if (memory is null)
                {
                    MediaReadDiagnostics.Report("qqmusic", "attach", $"OpenProcess 失败 error={openError}",
                        candidate.ProcessId, ProcessName);
                    continue;
                }

                var address = module.BaseAddress + (nint)layout.StructOffset + (nint)layout.DurationOffset;
                if (!memory.TryReadInt32(address, out var raw))
                {
                    memory.Dispose();
                    continue;
                }

                var milliseconds = layout.DurationInSeconds ? (uint)raw * 1000d : (uint)raw;
                if (milliseconds is < 5_000 or > 3_600_000)
                {
                    memory.Dispose();
                    continue;
                }

                _memory = memory;
                _durationAddress = address;
                _durationInSeconds = layout.DurationInSeconds;

                // memory 已交给本读取器，别再走 finally 的释放分支。
                memory = null;

                MediaReadDiagnostics.Info("qqmusic",
                    $"已附加 pid={candidate.ProcessId} version={playerVersion} layout={layout.Version}" +
                    (exact ? string.Empty : "（未登记版本，按最近版本偏移尝试）"));
                RadioLog.Info($"QQ 音乐精确时长：已接入 {playerVersion}" +
                    (exact ? string.Empty : $"（按 {layout.Version} 偏移表）") + "，仅用于壁纸时长对齐");
                return true;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                memory?.Dispose();
            }
            finally
            {
                memory?.Dispose();
            }
        }

        _retryAfter = DateTimeOffset.Now + AttachRetryDelay;
        return false;
    }

    private void Detach()
    {
        _memory?.Dispose();
        _memory = null;
        _durationAddress = nint.Zero;
        _durationInSeconds = false;
    }

    private static string ReadVersion(string executablePath)
    {
        var text = FileVersionInfo.GetVersionInfo(executablePath).FileVersion ?? string.Empty;
        return ParseMajorMinor(text);
    }

    /// <summary>把 "22.92.12.03" / "22.92" 规整成 "22.92"；解析不出来返回空串。</summary>
    internal static string ParseMajorMinor(string text)
    {
        var parts = text.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 2 ||
            !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var major) ||
            !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var minor))
            return string.Empty;

        return string.Create(CultureInfo.InvariantCulture, $"{major}.{minor:00}");
    }

    internal static bool TryResolveLayout(string playerVersion, out Layout layout, out bool exact)
    {
        layout = null!;
        exact = false;
        if (!TryParseVersion(playerVersion, out var major, out var minor)) return false;

        Layout? best = null;
        var bestDistance = int.MaxValue;

        foreach (var candidate in KnownLayouts)
        {
            if (!TryParseVersion(candidate.Version, out var candidateMajor, out var candidateMinor)) continue;

            if (candidateMajor == major && candidateMinor == minor)
            {
                layout = candidate;
                exact = true;
                return true;
            }

            // 大版本不同的偏移表基本全变了，不跨大版本借用。
            if (candidateMajor != major) continue;
            var distance = Math.Abs(candidateMinor - minor);
            if (distance < bestDistance)
            {
                best = candidate;
                bestDistance = distance;
            }
        }

        // 同一大版本内相邻小版本结构偶尔不变（如 22.92 沿用 22.91）；差得太远就宁可不读，避免瞎猜。
        if (best is null || bestDistance > 2) return false;

        layout = best;
        exact = false;
        return true;
    }

    private static bool TryParseVersion(string text, out int major, out int minor)
    {
        major = 0;
        minor = 0;
        var parts = text.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length >= 2 &&
               int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out major) &&
               int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out minor);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            Detach();
        }
    }
}
