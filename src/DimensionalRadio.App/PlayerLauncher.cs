using Microsoft.Win32;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Media.Playback;

namespace DimensionalRadio.App;

/// <summary>
/// 把正在放歌的播放器叫到前台。桌面程序枚举该进程的顶层窗口再抢前台，比 MainWindowHandle 靠谱；
/// 打包应用（商店里的 Apple Music 这类）先走系统激活接口，再用它报的进程号抢一次前台——
/// 激活成功并不等于窗口到前台。
/// </summary>
public static class PlayerLauncher
{
    private const int SwRestore = 9;
    private const int SwShow = 5;
    private const int AppActivationSuppressErrorUi = 0x10;
    private const int GwlExStyle = -20;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;
    private const uint GwOwner = 4;

    /// <summary>AUMID → 进程名。激活一次就记住，之后连点不用再激活，直接按名字前置它的窗口。</summary>
    private static readonly ConcurrentDictionary<string, string> PackagedProcessNames = new(StringComparer.OrdinalIgnoreCase);

    public static async Task<bool> TryActivateAsync(string? sourceId)
    {
        if (string.IsNullOrWhiteSpace(sourceId))
        {
            RadioLog.Warn("[打开播放器] 当前没有播放器身份，跳过");
            return false;
        }

        var profile = PlaybackSourceCatalog.Resolve(sourceId);
        bool activated;
        string failure;
        if (profile.Packaged)
        {
            activated = ActivatePackaged(sourceId);
            failure = "没找到窗口";
        }
        else
        {
            activated = ActivateDesktop(profile, out var window, out var processId);
            if (!activated && window == IntPtr.Zero)
            {
                // 桌面播放器的 SourceId 不是 UWP AUMID，不能丢给 shell:AppsFolder——
                // 不存在的入口会被 explorer 当成普通导航，直接打开文档文件夹。
                activated = LaunchDesktopExecutable(profile);
                if (!activated)
                {
                    var shellProcessId = ActivateViaShell(sourceId);
                    if (shellProcessId > 0)
                    {
                        _ = Task.Run(() => RaiseFromActivation(shellProcessId, sourceId));
                        activated = true;
                    }
                }
                failure = "没找到窗口";
            }
            else if (!activated)
            {
                // 窗口明明在却拉不到前台，多半是播放器跑在管理员权限下被 UIPI 拦了。
                // 目标确实提权时才走助手，普通焦点未授权不弹 UAC。
                activated = await ElevatedActivationHelper.TryActivateAsync(window, processId);
                failure = "窗口在但没拉到前台（可能以管理员权限运行）";
            }
            else
            {
                failure = string.Empty;
            }
        }

        RadioLog.Info($"[打开播放器] {sourceId} -> {(activated ? "已激活" : failure)}");
        return activated;
    }

    private static bool ActivateDesktop(PlaybackSourceProfile profile, out IntPtr window, out int processId)
    {
        window = IntPtr.Zero;
        processId = 0;

        foreach (var name in profile.ProcessNames)
        {
            foreach (var process in Process.GetProcessesByName(name))
            {
                using (process)
                {
                    var candidate = FindTopWindow(process.Id);
                    if (candidate == IntPtr.Zero) continue;

                    window = candidate;
                    processId = process.Id;
                    var raised = ForceForeground(candidate);
                    RadioLog.Info($"[打开播放器] 进程 {name}({process.Id}) 窗口 0x{candidate:X} {(raised ? "已前置" : "没能拉到前台")}");
                    return raised;
                }
            }
        }

        return false;
    }

    /// <summary>同一进程可能有一堆隐藏窗、工具窗和弹层，挑面积最大的那个可见顶层窗；没有可见窗时退回隐藏的主窗口（例如网易云最小化到托盘）。</summary>
    private static IntPtr FindTopWindow(int processId)
    {
        var visible = IntPtr.Zero;
        var hidden = IntPtr.Zero;
        long visibleArea = 0;
        long hiddenArea = 0;

        EnumWindows((window, _) =>
        {
            GetWindowThreadProcessId(window, out var owner);
            if (owner != processId) return true;
            if (GetWindow(window, GwOwner) != IntPtr.Zero) return true;

            var style = GetWindowLongPtr(window, GwlExStyle).ToInt64();
            if ((style & (WsExToolWindow | WsExNoActivate)) != 0) return true;

            var area = MeasureWindowArea(window);
            if (IsWindowVisible(window))
            {
                if (area <= visibleArea) return true;
                visibleArea = area;
                visible = window;
                return true;
            }

            // 隐藏窗里混着不少 0×0 的消息窗和无名辅助窗，只认有标题、有正常尺寸的那个。
            if (area < 200 * 120 || GetWindowTextLength(window) == 0 || area <= hiddenArea) return true;
            hiddenArea = area;
            hidden = window;
            return true;
        }, IntPtr.Zero);

        return visible != IntPtr.Zero ? visible : hidden;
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

    /// <summary>
    /// 抢前台。跨完整性级别时 ShowWindow / SetForegroundWindow / AttachThreadInput 会被 UIPI
    /// 拦下返回 ACCESS_DENIED，所以不看它们的返回值，最后直接对一下前台窗口是不是它。
    /// </summary>
    private static bool ForceForeground(IntPtr window)
    {
        var wasHidden = !IsWindowVisible(window);
        if (IsIconic(window)) ShowWindow(window, SwRestore);
        else if (wasHidden) ShowWindow(window, SwShow);
        if (SetForegroundWindow(window)) return true;

        // 系统会把前台权判给当前活动线程，先接上目标线程的输入队列再抢一次
        var foreground = GetForegroundWindow();
        var targetThread = GetWindowThreadProcessId(window, out _);
        var foregroundThread = GetWindowThreadProcessId(foreground, out _);
        if (targetThread != 0 && foregroundThread != 0 && targetThread != foregroundThread)
        {
            AttachThreadInput(foregroundThread, targetThread, true);
            BringWindowToTop(window);
            SetForegroundWindow(window);
            AttachThreadInput(foregroundThread, targetThread, false);
        }

        return GetForegroundWindow() == window;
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

        var raised = ForceForeground(best);
        RadioLog.Info($"[打开播放器] 打包应用 {aumid} → {processName}({bestPid}) 窗口 0x{best:X} {(raised ? "已前置" : "没能拉到前台")}");
        return raised;
    }

    private static bool RaiseByProcessId(int processId, string aumid)
    {
        var window = FindTopWindow(processId);
        if (window == IntPtr.Zero) return false;

        var raised = ForceForeground(window);
        RadioLog.Info($"[打开播放器] 打包应用 {aumid} → 进程 {processId} 窗口 0x{window:X} {(raised ? "已前置" : "没能拉到前台")}");
        return raised;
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

    /// <summary>桌面播放器没在跑时按 App Paths 找 exe 直接启动，不借 explorer 跳 AppsFolder。</summary>
    private static bool LaunchDesktopExecutable(PlaybackSourceProfile profile)
    {
        foreach (var exe in profile.ExecutableNames)
        {
            var path = FindAppPath(exe);
            if (path is null) continue;

            try
            {
                Process.Start(new ProcessStartInfo(path)
                {
                    UseShellExecute = true,
                    WorkingDirectory = Path.GetDirectoryName(path) ?? string.Empty
                });
                RadioLog.Info($"[打开播放器] 未找到窗口，按 App Paths 启动 {path}");
                return true;
            }
            catch (Exception exception)
            {
                RadioLog.Warn($"[打开播放器] 启动 {path} 失败", exception);
            }
        }

        return false;
    }

    private static string? FindAppPath(string exeName)
    {
        string[] subKeys =
        [
            $@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{exeName}",
            $@"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\App Paths\{exeName}"
        ];

        foreach (var root in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            foreach (var subKey in subKeys)
            {
                try
                {
                    using var key = root.OpenSubKey(subKey);
                    if (key?.GetValue(null) is not string value) continue;
                    var path = value.Trim().Trim('"');
                    if (File.Exists(path)) return path;
                }
                catch (Exception)
                {
                    // 注册表项坏了就跳过，继续试下一个候选名。
                }
            }
        }

        return null;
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
    private static extern int GetWindowTextLength(IntPtr hWnd);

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
