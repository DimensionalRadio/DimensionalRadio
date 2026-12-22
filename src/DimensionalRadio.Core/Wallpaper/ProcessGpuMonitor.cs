using System.Runtime.InteropServices;

namespace DimensionalRadio.Core.Wallpaper;

/// <summary>
/// 通过 Windows PDH 采集当前进程的 GPU 引擎占用率（口径与任务管理器单进程 GPU 列一致）。
/// 按 engtype_* 分组求和后取各引擎最大值，避免多引擎并发时相加超过 100%，也避免误报游戏等其他进程。
/// </summary>
public sealed class ProcessGpuMonitor : IDisposable
{
    private const uint PdhFmtDouble = 0x00000200;
    private const uint PdhMoreData = 0x800007D2;
    private const uint PdhCstatusValidData = 0x00000000;
    private const uint PdhCstatusNewData = 0x00000001;

    private readonly string _counterPath;
    private readonly int _ownPid;
    private IntPtr _query;
    private IntPtr _counter;
    private bool _hasBaseline;
    private bool _usingAllPids;
    private bool _disposed;

    public ProcessGpuMonitor(int? processId = null)
    {
        _ownPid = processId ?? Environment.ProcessId;
        _counterPath = $"\\GPU Engine(pid_{_ownPid}_*)\\Utilization Percentage";
    }

    /// <summary>
    /// 采集一次当前进程（及可选额外进程，如 WebView2 子进程树）的 GPU 占用率（0–100）。
    /// 首次调用仅建立采样基准并返回 0。
    /// </summary>
    public double SamplePercent(IReadOnlyCollection<int>? extraProcessIds = null)
    {
        if (_disposed) return 0;

        var wantAllPids = extraProcessIds is { Count: > 0 };
        if (wantAllPids != _usingAllPids)
        {
            ResetQuery();
            _usingAllPids = wantAllPids;
        }

        try
        {
            var path = _usingAllPids ? "\\GPU Engine(pid_*)\\Utilization Percentage" : _counterPath;
            if (!EnsureOpen(path)) return 0;

            if (PdhCollectQueryData(_query) != 0)
            {
                ResetQuery();
                return 0;
            }

            if (!_hasBaseline)
            {
                _hasBaseline = true;
                return 0;
            }

            HashSet<int>? allowedPids = null;
            if (_usingAllPids && extraProcessIds is not null)
            {
                allowedPids = new HashSet<int>(extraProcessIds.Count + 1) { _ownPid };
                foreach (var pid in extraProcessIds)
                    if (pid > 0) allowedPids.Add(pid);
            }

            uint bufferSize = 0;
            uint itemCount = 0;
            var status = PdhGetFormattedCounterArrayW(_counter, PdhFmtDouble, ref bufferSize, ref itemCount, IntPtr.Zero);
            if (status != PdhMoreData || bufferSize == 0)
                return 0;

            var buffer = Marshal.AllocHGlobal((int)bufferSize);
            try
            {
                status = PdhGetFormattedCounterArrayW(_counter, PdhFmtDouble, ref bufferSize, ref itemCount, buffer);
                if (status != 0 || itemCount == 0) return 0;

                var itemSize = Marshal.SizeOf<PdhFmtCounterValueItem>();
                var engineTotals = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

                for (var i = 0; i < itemCount; i++)
                {
                    var itemPtr = IntPtr.Add(buffer, i * itemSize);
                    var item = Marshal.PtrToStructure<PdhFmtCounterValueItem>(itemPtr);
                    if (item.FmtValue.CStatus is not (PdhCstatusValidData or PdhCstatusNewData))
                        continue;

                    var value = item.FmtValue.DoubleValue;
                    if (!double.IsFinite(value) || value <= 0) continue;

                    var instanceName = item.SzName != IntPtr.Zero
                        ? Marshal.PtrToStringUni(item.SzName) ?? string.Empty
                        : string.Empty;
                    if (allowedPids is not null && !allowedPids.Contains(ExtractPid(instanceName)))
                        continue;
                    var engine = ExtractEngineType(instanceName);
                    engineTotals[engine] = engineTotals.TryGetValue(engine, out var sum) ? sum + value : value;
                }

                if (engineTotals.Count == 0) return 0;

                var peak = 0d;
                foreach (var total in engineTotals.Values)
                {
                    if (total > peak) peak = total;
                }

                return Math.Clamp(peak, 0d, 100d);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch
        {
            ResetQuery();
            return 0;
        }
    }

    private bool EnsureOpen(string counterPath)
    {
        if (_query != IntPtr.Zero && _counter != IntPtr.Zero) return true;

        if (PdhOpenQueryW(null, IntPtr.Zero, out var query) != 0 || query == IntPtr.Zero)
            return false;

        if (PdhAddEnglishCounterW(query, counterPath, IntPtr.Zero, out var counter) != 0 || counter == IntPtr.Zero)
        {
            PdhCloseQuery(query);
            return false;
        }

        _query = query;
        _counter = counter;
        _hasBaseline = false;
        return true;
    }

    private static int ExtractPid(string instanceName)
    {
        if (!instanceName.StartsWith("pid_", StringComparison.OrdinalIgnoreCase)) return -1;
        var rest = instanceName.AsSpan(4);
        var sep = rest.IndexOf('_');
        if (sep <= 0) return -1;
        return int.TryParse(rest[..sep], out var pid) ? pid : -1;
    }

    private void ResetQuery()
    {
        if (_query != IntPtr.Zero)
        {
            PdhCloseQuery(_query);
            _query = IntPtr.Zero;
        }
        _counter = IntPtr.Zero;
        _hasBaseline = false;
    }

    private static string ExtractEngineType(string instanceName)
    {
        const string token = "engtype_";
        var idx = instanceName.IndexOf(token, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return instanceName;

        var start = idx + token.Length;
        var end = instanceName.IndexOf('_', start);
        return end > start ? instanceName[start..end] : instanceName[start..];
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ResetQuery();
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

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQueryW(string? szDataSource, IntPtr dwUserData, out IntPtr phQuery);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(IntPtr hQuery, string szFullCounterPath, IntPtr dwUserData, out IntPtr phCounter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr hQuery);

    [DllImport("pdh.dll")]
    private static extern uint PdhGetFormattedCounterArrayW(IntPtr hCounter, uint dwFormat, ref uint lpdwBufferSize, ref uint lpdwItemCount, IntPtr itemBuffer);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr hQuery);
}
