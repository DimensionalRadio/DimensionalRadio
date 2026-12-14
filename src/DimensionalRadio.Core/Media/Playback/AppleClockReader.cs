using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DimensionalRadio.Core.Media.Playback;

/// <summary>
/// 直接读 AMPLibraryAgent.exe 里那份 CMTimebase，拿 Apple Music 真正的播放时钟。
/// SMTC 报的 Position 是整秒跳的，还比实际出声晚，拿它对歌词总差一句；
/// CMTimebase 按 QPC 连续外推，毫秒级。
///
/// 扫堆很贵（两百多兆、四百毫秒），只在没有地址的时候后台扫一次，绝不在读取路径上等。
/// 地址拿到以后每帧只 ReadProcessMemory 0xD8 字节，顺手结构校验，塌了就作废重扫。
/// 扫不到就返回 null，调用方自然退回 SMTC，不让整个进度模块跟着罢工。
/// </summary>
internal sealed class AppleClockReader : IDisposable
{
    private const uint ProcessVmRead = 0x0010;
    private const uint ProcessQueryInformation = 0x0400;
    private const uint StillActive = 259;

    private const uint MemCommit = 0x1000;
    private const uint MemPrivate = 0x20000;
    private const uint PageReadWrite = 0x04;

    private const long CmTimeScaleQpc = 1_000_000_000;
    private const int ClockStructSize = 0xD8;

    // 结构里的固定偏移：主时钟指针、a0（CMTime）、rate（double）、c0（CMTime）。
    private const int OffsetMasterClock = 0x88;
    private const int OffsetA0 = 0xA0;
    private const int OffsetRate = 0xB8;
    private const int OffsetC0 = 0xC0;

    private const ulong ScanStart = 0x1_0000;
    private const ulong ScanEnd = 0x7FFF_FFFE_0000;
    private const ulong ScanBudget = 1UL << 30;
    private const ulong RegionLimit = 32UL << 20;

    private readonly object _gate = new();
    private readonly long _qpcFrequency;

    private nint _process;
    private ulong _clockAddress;
    private ulong _staleAddress;
    private DateTime _attachAfter = DateTime.MinValue;
    private DateTime _scanAfter = DateTime.MinValue;
    private bool _scanning;
    private bool _disposed;
    private int _scanMisses;
    private bool _degradeLogged;
    private int _scanGeneration;

    public AppleClockReader()
    {
        QueryPerformanceFrequency(out _qpcFrequency);
    }

    /// <summary>
    /// 取一次此刻的播放位置。拿不到返回 null，调用方退回 SMTC。
    /// 地址为空只会踢一次后台重扫，这一拍不等它。
    /// </summary>
    public double? ReadPosition(double smtcPosition, double duration, bool isPlaying)
    {
        lock (_gate)
        {
            if (_disposed) return null;
            if (!Attach()) { KickScan(smtcPosition, duration); return null; }

            if (_clockAddress == 0)
            {
                KickScan(smtcPosition, duration);
                return null;
            }

            if (!TryRead(_process, _clockAddress, duration, out var position, out var rate))
            {
                // 悬空、被别的对象复用、或者 Apple 改了布局，地址当场作废，下一拍重扫。
                _clockAddress = 0;
                KickScan(smtcPosition, duration);
                return null;
            }

            // 播放器在放，时钟 rate 却是 0：这是 Apple 重建时钟以后留下的旧壳，
            // 结构还全须全尾就是不动，继续信它进度会钉死在一个数上。
            if (isPlaying && rate == 0)
            {
                _clockAddress = 0;
                KickScan(smtcPosition, duration);
                return null;
            }

            return position;
        }
    }

    /// <summary>切歌了：旧时钟对象就算结构还合法，也是上一首的尾巴，立刻扔掉重扫。</summary>
    public void Invalidate()
    {
        lock (_gate)
        {
            if (_clockAddress != 0) _staleAddress = _clockAddress;
            _clockAddress = 0;
            _scanAfter = DateTime.MinValue;
            _scanning = false;
            _scanMisses = 0;
            _degradeLogged = false;

            // 还在跑的那次扫描扫的是上一首的地盘，作废掉。
            _scanGeneration++;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            ResetProcess();
        }
    }

    private bool Attach()
    {
        if (_process != 0)
        {
            if (GetExitCodeProcess(_process, out var exitCode) && exitCode == StillActive)
                return true;

            ResetProcess();
        }
        if (DateTime.UtcNow < _attachAfter) return false;

        _attachAfter = DateTime.UtcNow.AddSeconds(2);

        var processes = Process.GetProcessesByName("AMPLibraryAgent");
        try
        {
            var process = Array.Find(processes, item => item.Id > 0);
            if (process is null) return false;

            _process = OpenProcess(ProcessVmRead | ProcessQueryInformation, false, process.Id);
            return _process != 0;
        }
        finally
        {
            foreach (var p in processes) p.Dispose();
        }
    }

    private void ResetProcess()
    {
        if (_process != 0)
        {
            CloseHandle(_process);
            _process = 0;
        }

        _clockAddress = 0;
    }

    /// <summary>
    /// 扫堆放到后台线程，自己开一个句柄，跟读取用的那个互不干扰。
    /// 扫描期间读取路径一直拿 null，调用方用插值顶着，接上就自动切回。
    /// </summary>
    private void KickScan(double smtcPosition, double duration)
    {
        if (_scanning) return;
        if (DateTime.UtcNow < _scanAfter) return;

        _scanning = true;
        _scanAfter = DateTime.UtcNow.AddSeconds(3);

        var generation = ++_scanGeneration;
        var smtc = smtcPosition;
        var dur = duration;
        var stale = _staleAddress;

        Task.Run(() =>
        {
            try
            {
                var hit = Scan(smtc, dur, stale);

                lock (_gate)
                {
                    if (_disposed || generation != _scanGeneration) return;

                    if (hit != 0)
                    {
                        _clockAddress = hit;
                        _scanMisses = 0;
                        RadioLog.Info($"[进度] Apple 时钟认领：0x{hit:X}");
                    }
                    else
                    {
                        _scanMisses++;
                        if (_scanMisses >= 3 && !_degradeLogged)
                        {
                            _degradeLogged = true;
                            RadioLog.Info("[进度] Apple 时钟暂时没就绪，先用 SMTC 顶着");
                        }
                    }
                }
            }
            finally
            {
                lock (_gate)
                {
                    _scanning = false;
                }
            }
        });
    }

    private ulong Scan(double smtcPosition, double duration, ulong stale)
    {
        nint handle = 0;
        var processes = Process.GetProcessesByName("AMPLibraryAgent");
        try
        {
            var process = Array.Find(processes, item => item.Id > 0);
            if (process is null) return 0;

            handle = OpenProcess(ProcessVmRead | ProcessQueryInformation, false, process.Id);
        }
        finally
        {
            foreach (var p in processes) p.Dispose();
        }
        if (handle == 0) return 0;

        try
        {
            var address = ScanStart;
            var informationSize = (nuint)Marshal.SizeOf<MemoryBasicInformation>();
            ulong scanned = 0;
            var candidates = new List<(ulong Address, double Position)>();

            while (address < ScanEnd)
            {
                if (VirtualQueryEx(handle, (nint)address, out var information, informationSize) == 0) break;

                var regionSize = (ulong)information.RegionSize;
                var next = (ulong)information.BaseAddress + regionSize;
                if (next <= address) break;

                if (information.State == MemCommit &&
                    information.Type == MemPrivate &&
                    information.Protect == PageReadWrite &&
                    regionSize is > 0 and <= RegionLimit &&
                    scanned < ScanBudget)
                {
                    var buffer = new byte[(int)regionSize];
                    if (ReadProcessMemory(handle, information.BaseAddress, buffer, (nuint)buffer.Length, out var read) &&
                        read > 0)
                    {
                        scanned += (ulong)read;

                        CollectClocks(
                            buffer, (int)read, (ulong)information.BaseAddress,
                            smtcPosition, duration, candidates);
                    }
                }

                address = next;
            }

            return ChooseClock(candidates, stale);
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    /// <summary>
    /// 收一块内存里的时钟候选。窗口只认跟 SMTC 差 -0.5 到 +2.5 秒的：
    /// 进程里还有 UI 同步用的时钟，能差出十来秒，放进来就选错了。
    /// </summary>
    private static void CollectClocks(
        byte[] buffer, int length, ulong baseAddress, double smtcPosition, double duration,
        List<(ulong Address, double Position)> into)
    {
        var qpc = QpcSecondsStatic();

        for (var offset = 0; offset + ClockStructSize <= length; offset += 8)
        {
            if (!TryDecode(buffer, offset, qpc, duration, out var position, out _)) continue;

            // SMTC 报的是整秒截断值，最多自带 1 秒误差，加上时钟本身超前两秒，
            // 窗口给到 +3.5 才够；UI 时钟差六到十秒，照样在外面。
            var delta = position - smtcPosition;
            if (delta < -0.5 || delta > 3.5) continue;

            into.Add((baseAddress + (ulong)offset, position));
        }
    }

    /// <summary>
    /// 候选之间对不上就不锁：开了交叉渐入渐出时上一首和下一首的时钟会短暂共存，
    /// 两个读数差得远说明还没稳定，等下一拍再认。极差 0.05 秒以内当同一个。
    /// </summary>
    private static ulong ChooseClock(List<(ulong Address, double Position)> candidates, ulong stale)
    {
        if (candidates.Count == 0) return 0;
        if (candidates.Count == 1) return candidates[0].Address;

        var min = candidates[0].Position;
        var max = min;

        foreach (var candidate in candidates)
        {
            if (candidate.Position < min) min = candidate.Position;
            if (candidate.Position > max) max = candidate.Position;
        }

        if (max - min > 0.05) return 0;

        // 切歌后旧地址可能还没释放，优先挑不是上次那个。
        foreach (var candidate in candidates)
        {
            if (candidate.Address != stale) return candidate.Address;
        }

        return candidates[0].Address;
    }

    private bool TryRead(nint process, ulong address, double duration, out double position, out double rate)
    {
        position = 0;
        rate = 0;

        var buffer = new byte[ClockStructSize];
        if (!ReadProcessMemory(process, (nint)address, buffer, (nuint)buffer.Length, out var read) ||
            read != ClockStructSize)
        {
            return false;
        }

        return TryDecode(buffer, 0, QpcSeconds(), duration, out position, out rate);
    }

    /// <summary>
    /// 按结构特征认一个 CMTimebase。挂着主时钟的那层会转去读别的对象，不是我们要的，直接排除。
    /// rate 允许 0：暂停时它就是 0，c0 冻结，位置自然停住。
    /// </summary>
    private static bool TryDecode(
        byte[] buffer, int offset, double qpc, double duration, out double position, out double rate)
    {
        position = 0;
        rate = 0;

        if (BitConverter.ToUInt64(buffer, offset + OffsetMasterClock) != 0) return false;
        if (BitConverter.ToInt32(buffer, offset + OffsetA0 + 8) != CmTimeScaleQpc) return false;

        // 锚点必须是正数：归零的锚点说明这个时钟还没起或者已经停了。
        if (BitConverter.ToInt64(buffer, offset + OffsetA0) <= 0) return false;

        if (!TryReadTime(buffer, offset + OffsetA0, out var anchor)) return false;
        if (!TryReadTime(buffer, offset + OffsetC0, out var origin)) return false;

        var value = BitConverter.ToDouble(buffer, offset + OffsetRate);
        if (double.IsNaN(value) || double.IsInfinity(value) || value is < 0 or > 4) return false;

        // c0 是这首歌的起点，理论上不小于 0，但实际会吐 -0.02 这种浮点误差，别一刀切掉。
        if (origin < -0.5 || origin > duration + 2) return false;

        var computed = origin + (qpc - anchor) * value;
        if (double.IsNaN(computed) || double.IsInfinity(computed)) return false;
        if (computed < -0.5 || computed > duration + 2) return false;

        position = computed;
        rate = value;
        return true;
    }

    /// <summary>读一个 CMTime：value / timescale 换成秒。flags 里 Valid 必须置位，特殊值那三位必须为零。</summary>
    private static bool TryReadTime(byte[] buffer, int offset, out double seconds)
    {
        seconds = 0;

        var value = BitConverter.ToInt64(buffer, offset);
        var timescale = BitConverter.ToInt32(buffer, offset + 8);
        var flags = BitConverter.ToUInt32(buffer, offset + 12);

        if ((flags & 1) == 0 || (flags & 0x1C) != 0) return false;
        if (timescale <= 0) return false;

        seconds = (double)value / timescale;
        return !double.IsNaN(seconds) && !double.IsInfinity(seconds);
    }

    private double QpcSeconds()
    {
        QueryPerformanceCounter(out var counter);
        return (double)counter / _qpcFrequency;
    }

    private static double QpcSecondsStatic()
    {
        QueryPerformanceCounter(out var counter);
        QueryPerformanceFrequency(out var frequency);
        return frequency == 0 ? 0 : (double)counter / frequency;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
    {
        public nint BaseAddress;
        public nint AllocationBase;
        public uint AllocationProtect;
        public ushort PartitionId;
        public nuint RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint access, bool inherit, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(nint hProcess, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(
        nint process, nint address, byte[] buffer, nuint size, out nuint read);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nuint VirtualQueryEx(
        nint process, nint address, out MemoryBasicInformation information, nuint length);

    [DllImport("kernel32.dll")]
    private static extern bool QueryPerformanceCounter(out long value);

    [DllImport("kernel32.dll")]
    private static extern bool QueryPerformanceFrequency(out long value);
}
