using System.Diagnostics;

namespace DimensionalRadio.Core.Diagnostics;

public sealed record RuntimeHealth(
    long WorkingSetBytes,
    long PrivateBytes,
    long ManagedBytes,
    int Handles,
    int Threads,
    TimeSpan Uptime);

/// <summary>当前进程的资源占用快照，诊断包和长稳脚本用同一套口径。</summary>
public static class RuntimeHealthProbe
{
    public static RuntimeHealth Capture()
    {
        using var process = Process.GetCurrentProcess();
        process.Refresh();

        var start = DateTime.Now;
        try
        {
            start = process.StartTime;
        }
        catch
        {
            // 个别情况下拿不到启动时间，运行时长记 0 就行。
        }

        return new RuntimeHealth(
            Math.Max(0, process.WorkingSet64),
            Math.Max(0, process.PrivateMemorySize64),
            Math.Max(0, GC.GetTotalMemory(false)),
            process.HandleCount,
            process.Threads.Count,
            DateTime.Now > start ? DateTime.Now - start : TimeSpan.Zero);
    }

    public static string Describe()
    {
        var health = Capture();
        return $"工作集 {health.WorkingSetBytes / 1024d / 1024:0} MB | 私有 {health.PrivateBytes / 1024d / 1024:0} MB" +
               $" | 托管 {health.ManagedBytes / 1024d / 1024:0} MB | 句柄 {health.Handles} | 线程 {health.Threads}" +
               $" | 已运行 {health.Uptime:d\\.hh\\:mm\\:ss}";
    }
}