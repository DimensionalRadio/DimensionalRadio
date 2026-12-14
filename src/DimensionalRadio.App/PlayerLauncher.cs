using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using DimensionalRadio.Core;

namespace DimensionalRadio.App;

/// <summary>
/// 把正在放歌的播放器叫到前台。桌面程序枚举该进程的顶层窗口再抢前台，比 MainWindowHandle 靠谱；
/// 打包应用（商店里的 Apple Music 这类）先走系统激活接口，再用它报的进程号抢一次前台——
/// 激活成功并不等于窗口到前台。
/// </summary>
public static class PlayerLauncher
{
    private const int SwRestore = 9;
    private const int AppActivationSuppressErrorUi = 0x10;
    private const int GwlExStyle = -20;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;
    private const uint GwOwner = 4;

    /// <summary>AUMID → 进程名。激活一次就记住，之后连点不用再激活，直接按名字前置它的窗口。</summary>
    private static readonly ConcurrentDictionary<string, string> PackagedProcessNames = new(StringComparer.OrdinalIgnoreCase);

    public static bool TryActivate(string? sourceId)
    {
        if (string.IsNullOrWhiteSpace(sourceId))
        {
            RadioLog.Warn("[打开播放器] 当前没有播放器身份，跳过");
            return false;
        }

        var activated = sourceId.Contains('!')
            ? ActivatePackaged(sourceId)
            : ActivateDesktop(sourceId) || ActivatePackaged(sourceId);

        RadioLog.Info($"[打开播放器] {sourceId} -> {(activated ? "已激活" : "没找到窗口")}");
        return activated;
    }

    private static bool ActivateDesktop(string sourceId)
    {
        foreach (var name in CandidateProcessNames(sourceId))
        {
            foreach (var process in Process.GetProcessesByName(name))
            {
                using (process)
                {
                    var window = FindTopWindow(process.Id);
                    if (window == IntPtr.Zero) continue;

                    ForceForeground(window);
                    RadioLog.Info($"[打开播放器] 进程 {name}({process.Id}) 窗口 0x{window:X} 已前置");
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// AUMID 和进程名经常对不上：QQ 音乐报的是 Tencent.QQMusic，进程叫 QQMusic.exe。
    /// 先按原名试，再按最后一段、每段拆开试，总能碰上一个。
    /// </summary>
    internal static IEnumerable<string> CandidateProcessNames(string sourceId)
    {
        var name = Path.GetFileName(sourceId.Trim());
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        if (name.Length == 0) yield break;

        yield return name;

        var lastDot = name.LastIndexOf('.');
        if (lastDot > 0 && lastDot < name.Length - 1)
            yield return name[(lastDot + 1)..];

        foreach (var part in name.Split('.', StringSplitOptions.RemoveEmptyEntries))
            if (part.Length > 2) yield return part;
    }

    /// <summary>同一进程可能有一堆隐藏窗、工具窗和弹层，挑面积最大的那个可见顶层窗。</summary>
    private static IntPtr FindTopWindow(int processId)
    {
        var best = IntPtr.Zero;
        long bestArea = 0;

        EnumWindows((window, _) =>
        {
            GetWindowThreadProcessId(window, out var owner);
            if (owner != processId) return true;
            if (!IsWindowVisible(window)) return true;
            if (GetWindow(window, GwOwner) != IntPtr.Zero) return true;

            var style = GetWindowLongPtr(window, GwlExStyle).ToInt64();
            if ((style & (WsExToolWindow | WsExNoActivate)) != 0) return true;

            var area = MeasureWindowArea(window);
            if (area <= bestArea) return true;

            bestArea = area;
            best = window;
            return true;
        }, IntPtr.Zero);

        return best;
    }

    private static long MeasureWindowArea(IntPtr window)
    {
        if (IsIconic(window))
        {
            var placement = new WindowPlacement { Length = Marshal.SizeOf<WindowPlacement>() };
            if (GetWindowPlacement(window, ref placement))
            {
                var normal = placement.RcNormalPosition;
                var normalArea = (long)(normal.Right - normal.Left) * (normal.Bottom - normal.Top);
                if (normalArea > 0) return normalArea;
            }
        }

        return GetWindowRect(window, out var rect)
            ? (long)(rect.Right - rect.Left) * (rect.Bottom - rect.Top)
            : 0;
    }

    private static void ForceForeground(IntPtr window)
    {
        if (IsIconic(window)) ShowWindow(window, SwRestore);
        if (SetForegroundWindow(window)) return;

        // 系统会把前台权判给当前活动线程，先接上目标线程的输入队列再抢一次
        var foreground = GetForegroundWindow();
        var targetThread = GetWindowThreadProcessId(window, out _);
        var foregroundThread = GetWindowThreadProcessId(foreground, out _);
        if (targetThread == 0 || foregroundThread == 0 || targetThread == foregroundThread) return;

        AttachThreadInput(foregroundThread, targetThread, true);
        BringWindowToTop(window);
        SetForegroundWindow(window);
        AttachThreadInput(foregroundThread, targetThread, false);
    }

    private static bool ActivatePackaged(string aumid)
    {
        // 已经知道这个包跑在哪个进程名上，就先看它在不在：在就直接前置，别再激活一次。
        // 连着点通知会每次都激活一遍，商店应用会堆出一串"转发完就退出"的临时进程。
        if (PackagedProcessNames.TryGetValue(aumid, out var knownName) && RaiseByName(knownName, aumid)) return true;

        var processId = ActivateViaShell(aumid);
        if (processId <= 0) return LaunchViaExplorer(aumid);

        _ = Task.Run(() => RaiseFromActivation(processId, aumid));
        return true;
    }

    /// <summary>
    /// 激活返回的进程号可能只是转发用的临时进程，真实例在别的进程上，
    /// 所以趁它还活着把进程名记下来，之后按进程名在所有实例里找可见窗口。
    /// </summary>
    private static void RaiseFromActivation(int processId, string aumid)
    {
        var name = ProcessNameOf(processId);
        if (!string.IsNullOrWhiteSpace(name)) PackagedProcessNames[aumid] = name;

        for (var attempt = 0; attempt < 20; attempt++)
        {
            // 冷启动的商店应用（Apple Music）建窗要一两秒
            if (!string.IsNullOrWhiteSpace(name) && RaiseByName(name, aumid)) return;
            if (RaiseByProcessId(processId, aumid)) return;

            Thread.Sleep(150);
            name = ProcessNameOf(processId) ?? name;
        }

        RadioLog.Warn($"[打开播放器] 打包应用 {aumid} 等不到窗口（激活报的进程 {processId}）");
    }

    private static bool RaiseByName(string processName, string aumid)
    {
        var best = IntPtr.Zero;
        var bestPid = 0;
        long bestArea = 0;

        foreach (var process in Process.GetProcessesByName(processName))
        {
            using (process)
            {
                var window = FindTopWindow(process.Id);
                if (window == IntPtr.Zero) continue;

                GetWindowRect(window, out var rect);
                var area = (long)(rect.Right - rect.Left) * (rect.Bottom - rect.Top);
                if (area <= bestArea) continue;

                bestArea = area;
                best = window;
                bestPid = process.Id;
            }
        }

        if (best == IntPtr.Zero) return false;

        ForceForeground(best);
        RadioLog.Info($"[打开播放器] 打包应用 {aumid} → {processName}({bestPid}) 窗口 0x{best:X} 已前置，前台到位={GetForegroundWindow() == best}");
        return true;
    }

    private static bool RaiseByProcessId(int processId, string aumid)
    {
        var window = FindTopWindow(processId);
        if (window == IntPtr.Zero) return false;

        ForceForeground(window);
        RadioLog.Info($"[打开播放器] 打包应用 {aumid} → 进程 {processId} 窗口 0x{window:X} 已前置，前台到位={GetForegroundWindow() == window}");
        return true;
    }

    /// <summary>进程可能已经退了（转发完就退出那种），读不到就返回 null。</summary>
    private static string? ProcessNameOf(int processId)
    {
        if (processId <= 0) return null;

        try
        {
            using var process = Process.GetProcessById(processId);
            return process.ProcessName;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// ActivateApplication 返回 S_OK 只代表系统受理了这次激活，实测并不会因此走到前台，
    /// 所以还要自己找窗口抢。它报的进程号有时是真实例、有时只是转发完就退出的临时进程，
    /// 两种情况都由调用方按"进程名 + 可见窗口"再判一次。
    /// </summary>
    private static int ActivateViaShell(string aumid)
    {
        try
        {
            var manager = (IApplicationActivationManager)new ApplicationActivationManager();
            var hr = manager.ActivateApplication(aumid, null, AppActivationSuppressErrorUi, out var processId);
            if (hr < 0) hr = manager.ActivateApplication(aumid, null, 0, out processId);
            return hr >= 0 ? (int)processId : 0;
        }
        catch (Exception exception)
        {
            RadioLog.Warn($"[打开播放器] 激活打包应用失败：{aumid}", exception);
            return 0;
        }
    }

    private static bool LaunchViaExplorer(string aumid)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $@"shell:AppsFolder\{aumid}")
            {
                UseShellExecute = true
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPlacement
    {
        public int Length;
        public int Flags;
        public int ShowCmd;
        public Point PtMinPosition;
        public Point PtMaxPosition;
        public Rect RcNormalPosition;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [ComImport]
    [Guid("2e941141-7f97-4756-ba1d-9decde894a3d")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IApplicationActivationManager
    {
        [PreserveSig]
        int ActivateApplication(
            [MarshalAs(UnmanagedType.LPWStr)] string appUserModelId,
            [MarshalAs(UnmanagedType.LPWStr)] string? arguments,
            int options,
            out uint processId);
    }

    [ComImport]
    [Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C")]
    private class ApplicationActivationManager
    {
    }

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out int processId);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint command);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out Rect rect);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint attach, uint attachTo, bool doAttach);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowPlacement(IntPtr hWnd, ref WindowPlacement placement);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int index);
}
