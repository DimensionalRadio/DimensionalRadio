using System.Runtime.InteropServices;

namespace DimensionalRadio.Core.Telemetry;

/// <summary>整机负载快照。GPU 是 3D 引擎的总占用，和任务管理器同源。</summary>
public readonly record struct SystemLoadSnapshot(
    double CpuPercent,
    double GpuPercent,
    double RamPercent,
    double RamUsedGb,
    double RamTotalGb)
{
    public static SystemLoadSnapshot Empty => new(0, 0, 0, 0, 0);
}

/// <summary>
/// 免管理员权限的整机负载采样：
/// CPU 走 GetSystemTimes 的差分，GPU 走 PDH 的 3D 引擎总占用，内存走 GlobalMemoryStatusEx。
/// 第一次采样只建立 CPU/PDH 基准，返回 0；之后每隔几秒采一次才能得到当前值。
/// </summary>
public sealed class SystemLoadSampler : IDisposable
{
    private const uint PdhFmtDouble = 0x00000200;
    private const uint PdhMoreData = 0x800007D2;

    private ulong _prevIdle;
    private ulong _prevKernel;
    private ulong _prevUser;
    private bool _hasCpuBaseline;

    private IntPtr _query;
    private IntPtr _counter;
    private bool _gpuAvailable;
    private bool _disposed;

    public SystemLoadSampler()
    {
        TryOpenGpuCounter();
    }

    public SystemLoadSnapshot Sample()
    {
        if (_disposed) return SystemLoadSnapshot.Empty;

        var cpu = SampleCpuPercent();
        var gpu = SampleGpuPercent();
        var (ramPercent, ramUsed, ramTotal) = SampleMemory();
        return new SystemLoadSnapshot(cpu, gpu, ramPercent, ramUsed, ramTotal);
    }

    private double SampleCpuPercent()
    {
        if (!GetSystemTimes(out var idleFt, out var kernelFt, out var userFt))
            return 0;

        var idle = ToUInt64(idleFt);
        var kernel = ToUInt64(kernelFt);
        var user = ToUInt64(userFt);

        if (!_hasCpuBaseline)
        {
            _prevIdle = idle;
            _prevKernel = kernel;
            _prevUser = user;
            _hasCpuBaseline = true;
            return 0;
        }

        var dIdle = idle - _prevIdle;
        var dKernel = kernel - _prevKernel;
        var dUser = user - _prevUser;
        _prevIdle = idle;
        _prevKernel = kernel;
        _prevUser = user;

        var total = dKernel + dUser;
        if (total == 0) return 0;
        var busy = total > dIdle ? total - dIdle : 0;
        return Math.Clamp(busy * 100.0 / total, 0, 100);
    }

    private bool TryOpenGpuCounter()
    {
        if (PdhOpenQueryW(null, IntPtr.Zero, out var query) != 0 || query == IntPtr.Zero)
            return false;

        // 所有进程的 3D 引擎加在一起，反映整卡 3D 负载；按引擎类型过滤，避免视频解码引擎把数值抬高。
        if (PdhAddEnglishCounterW(query, @"\GPU Engine(*engtype_3D)\Utilization Percentage",
                IntPtr.Zero, out var counter) != 0 || counter == IntPtr.Zero)
        {
            PdhCloseQuery(query);
            return false;
        }

        _query = query;
        _counter = counter;
        _gpuAvailable = true;

        // PDH 需要两次采样才能算出速率。
        PdhCollectQueryData(_query);
        return true;
    }

    private double SampleGpuPercent()
    {
        if (!_gpuAvailable || _query == IntPtr.Zero) return 0;
        if (PdhCollectQueryData(_query) != 0) return 0;

        uint bufferSize = 0;
        uint itemCount = 0;
        var status = PdhGetFormattedCounterArrayW(
            _counter, PdhFmtDouble, ref bufferSize, ref itemCount, IntPtr.Zero);
        if (status != PdhMoreData || bufferSize == 0 || itemCount == 0)
            return 0;

        var buffer = Marshal.AllocHGlobal((int)bufferSize);
        try
        {
            if (PdhGetFormattedCounterArrayW(
                    _counter, PdhFmtDouble, ref bufferSize, ref itemCount, buffer) != 0)
                return 0;

            var stride = Marshal.SizeOf<PdhFmtCounterValueItem>();
            double total = 0;
            for (var i = 0; i < itemCount; i++)
            {
                var item = Marshal.PtrToStructure<PdhFmtCounterValueItem>(
                    IntPtr.Add(buffer, i * stride));
                if (item.FmtValue.CStatus != 0 || !double.IsFinite(item.FmtValue.DoubleValue))
                    continue;

                total += item.FmtValue.DoubleValue;
            }

            return Math.Clamp(total, 0, 100);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static (double Percent, double UsedGb, double TotalGb) SampleMemory()
    {
        var status = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        if (!GlobalMemoryStatusEx(ref status) || status.ullTotalPhys == 0)
            return (0, 0, 0);

        const double gb = 1024.0 * 1024.0 * 1024.0;
        var total = status.ullTotalPhys / gb;
        var used = (status.ullTotalPhys - status.ullAvailPhys) / gb;
        var percent = (status.ullTotalPhys - status.ullAvailPhys) * 100.0 / status.ullTotalPhys;
        return (percent, used, total);
    }

    private static ulong ToUInt64(FileTime time) =>
        ((ulong)time.dwHighDateTime << 32) | time.dwLowDateTime;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_query != IntPtr.Zero)
        {
            PdhCloseQuery(_query);
            _query = IntPtr.Zero;
            _counter = IntPtr.Zero;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PdhFmtCounterValue
    {
        public uint CStatus;
        public double DoubleValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PdhFmtCounterValueItem
    {
        public IntPtr SzName;
        public PdhFmtCounterValue FmtValue;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemTimes(out FileTime idleTime, out FileTime kernelTime, out FileTime userTime);

    [DllImport("kernel32.dll")]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQueryW(string? szDataSource, IntPtr dwUserData, out IntPtr phQuery);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(IntPtr hQuery, string szFullCounterPath,
        IntPtr dwUserData, out IntPtr phCounter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr hQuery);

    [DllImport("pdh.dll")]
    private static extern uint PdhGetFormattedCounterArrayW(IntPtr hCounter, uint dwFormat,
        ref uint lpdwBufferSize, ref uint lpdwItemCount, IntPtr itemBuffer);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr hQuery);
}
