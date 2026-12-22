using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DimensionalRadio.Core.Diagnostics;

/// <summary>
/// 本地崩溃转储：把未处理异常写成 minidump 和一份文字摘要，放在数据目录 dumps 下。
/// 托管异常由 App 主动调用；原生崩溃靠 kernel32 的未处理异常过滤器兜底。
/// </summary>
public static class CrashDumpWriter
{
    private const uint MiniDumpWithDataSegs = 0x00000001;
    private const uint MiniDumpWithThreadInfo = 0x00001000;
    private const uint DumpType = MiniDumpWithDataSegs | MiniDumpWithThreadInfo;
    private const int KeepDumps = 3;

    private static readonly object Gate = new();
    private static bool _initialized;
    private static bool _nativeFilterInstalled;
    private static readonly UnhandledExceptionFilterDelegate NativeFilter = OnNativeUnhandledException;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int UnhandledExceptionFilterDelegate(IntPtr exceptionPointers);

    [StructLayout(LayoutKind.Sequential)]
    private struct MinidumpExceptionInfo
    {
        public uint ThreadId;
        public IntPtr ExceptionPointers;
        [MarshalAs(UnmanagedType.Bool)]
        public bool ClientPointers;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr SetUnhandledExceptionFilter(UnhandledExceptionFilterDelegate filter);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentProcessId();

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("dbghelp.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MiniDumpWriteDump(
        IntPtr process, uint processId, SafeFileHandle file, uint dumpType,
        IntPtr exceptionParam, IntPtr userStreamParam, IntPtr callbackParam);

    /// <summary>挂上全局兜底。只调一次，重复调直接忽略。</summary>
    public static void Initialize()
    {
        if (_initialized) return;
        _initialized = true;

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            WriteDump(args.ExceptionObject as Exception, "未处理异常");

        if (!OperatingSystem.IsWindows()) return;

        try
        {
            SetUnhandledExceptionFilter(NativeFilter);
            _nativeFilterInstalled = true;
        }
        catch (Exception exception)
        {
            RadioLog.Warn("原生崩溃转储过滤器安装失败", exception);
        }
    }

    /// <summary>写一份当前进程的 minidump；成功返回 dmp 路径，失败返回 null。任何情况都不往外抛。</summary>
    public static string? WriteDump(Exception? exception, string reason)
    {
        if (!OperatingSystem.IsWindows()) return null;
        if (!Monitor.TryEnter(Gate, 2000)) return null;

        string? path = null;
        try
        {
            path = NewDumpPath();
            if (path is null) return null;

            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var ok = MiniDumpWriteDump(GetCurrentProcess(), GetCurrentProcessId(), stream.SafeFileHandle,
                    DumpType, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                if (!ok) RadioLog.Warn($"写崩溃转储失败（Win32 {Marshal.GetLastWin32Error()}）：{reason}");
            }

            WriteSummary(path, reason, exception);
            PruneOldDumps();
            RadioLog.Info($"已写入崩溃转储：{path}");
            return File.Exists(path) ? path : null;
        }
        catch (Exception writeError)
        {
            RadioLog.Warn($"写崩溃转储时出错：{reason}", writeError);
            return null;
        }
        finally
        {
            Monitor.Exit(Gate);
        }
    }

    /// <summary>
    /// 原生未处理异常过滤器。不能往外抛也不能分配太多东西，全包在 try 里，
    /// 返回 0（继续搜索）让系统按原流程收尾。
    /// </summary>
    private static int OnNativeUnhandledException(IntPtr exceptionPointers)
    {
        if (!_nativeFilterInstalled) return 0;
        if (!Monitor.TryEnter(Gate, 1500)) return 0;

        try
        {
            var path = NewDumpPath();
            if (path is not null)
            {
                using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    var info = new MinidumpExceptionInfo
                    {
                        ThreadId = GetCurrentThreadId(),
                        ExceptionPointers = exceptionPointers,
                        ClientPointers = false
                    };
                    var infoPtr = Marshal.AllocHGlobal(Marshal.SizeOf<MinidumpExceptionInfo>());
                    try
                    {
                        Marshal.StructureToPtr(info, infoPtr, false);
                        MiniDumpWriteDump(GetCurrentProcess(), GetCurrentProcessId(), stream.SafeFileHandle,
                            DumpType, infoPtr, IntPtr.Zero, IntPtr.Zero);
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(infoPtr);
                    }
                }

                var code = 0u;
                if (exceptionPointers != IntPtr.Zero)
                {
                    var record = Marshal.ReadIntPtr(exceptionPointers);
                    if (record != IntPtr.Zero) code = unchecked((uint)Marshal.ReadInt32(record));
                }

                WriteSummary(path, $"原生未处理异常 0x{code:X8}", null);
            }
        }
        catch
        {
            // 进程已经要死了，这里再抛只会换一种死法。
        }
        finally
        {
            Monitor.Exit(Gate);
        }

        return 0;
    }

    /// <summary>仅写文本异常摘要（不挂起进程生成 dmp），供可恢复的界面异常使用。</summary>
    public static void WriteTextSummary(Exception exception, string reason)
    {
        if (!OperatingSystem.IsWindows()) return;
        if (!Monitor.TryEnter(Gate, 200)) return;
        try
        {
            var path = NewDumpPath();
            if (path is null) return;
            WriteSummary(path, reason, exception);
        }
        catch
        {
            // 摘要写失败不影响主流程。
        }
        finally
        {
            Monitor.Exit(Gate);
        }
    }

    private static string? NewDumpPath()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.CrashDirectory);
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
            return Path.Combine(AppPaths.CrashDirectory, $"crash-{stamp}.dmp");
        }
        catch
        {
            return null;
        }
    }

    private static void WriteSummary(string dumpPath, string reason, Exception? exception)
    {
        try
        {
            var lines = new List<string>
            {
                $"时间：{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}",
                $"原因：{reason}",
                $"程序版本：{typeof(CrashDumpWriter).Assembly.GetName().Version?.ToString(3) ?? "未知"}",
                $"系统：{RuntimeInformation.OSDescription} ({RuntimeInformation.ProcessArchitecture})",
                $"进程：{Environment.ProcessId}",
                $"转储：{Path.GetFileName(dumpPath)}"
            };

            if (exception is not null)
            {
                var text = exception.ToString();
                if (text.Length > 20000) text = text[..20000] + "\n…";
                lines.Add(string.Empty);
                lines.Add(text);
            }

            File.WriteAllLines(Path.ChangeExtension(dumpPath, ".txt"), lines);
        }
        catch
        {
            // 摘要写不上不影响转储本身。
        }
    }

    private static void PruneOldDumps()
    {
        try
        {
            var dumps = Directory.GetFiles(AppPaths.CrashDirectory, "crash-*.dmp")
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .ToArray();

            foreach (var old in dumps.Skip(KeepDumps))
            {
                File.Delete(old);
                var summary = Path.ChangeExtension(old, ".txt");
                if (File.Exists(summary)) File.Delete(summary);
            }
        }
        catch
        {
            // 清理旧转储失败不影响这次转储。
        }
    }
}

/// <summary>
/// 异常退出检测：启动时写一个会话标记，正常退出删掉。
/// 下次启动要是标记还在，就说明上一轮没走到正常退出，这次进安全模式。
/// </summary>
public static class CrashSession
{
    /// <summary>开始一轮会话；返回 true 表示上次异常退出，这次该进安全模式。</summary>
    public static bool Begin()
    {
        var marker = AppPaths.SessionMarkerPath;
        var abnormal = File.Exists(marker);

        try
        {
            Directory.CreateDirectory(AppPaths.Root);
            File.WriteAllText(marker, $"{Environment.ProcessId}\n{DateTimeOffset.Now:O}");
        }
        catch (Exception exception)
        {
            RadioLog.Warn("写会话标记失败", exception);
        }

        return abnormal;
    }

    /// <summary>正常退出时调用：删掉会话标记，下次启动按正常流程加载扩展。</summary>
    public static void EndCleanly()
    {
        try
        {
            if (File.Exists(AppPaths.SessionMarkerPath)) File.Delete(AppPaths.SessionMarkerPath);
        }
        catch (Exception exception)
        {
            RadioLog.Warn("删会话标记失败", exception);
        }
    }
}