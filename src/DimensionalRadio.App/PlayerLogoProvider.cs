using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Media.Playback;

namespace DimensionalRadio.App;

/// <summary>
/// 播放器的应用图标。按 SMTC 报的音源身份找到它的映像，取一次图标就缓存住——
/// 切歌和半秒对账都不该再碰磁盘。取不到就返回 null，界面退回内置音符。
/// </summary>
public static class PlayerLogoProvider
{
    /// <summary>音源身份 → 图标。缓存里 null 表示"取过了但取不到"，不会再重取。</summary>
    private static readonly ConcurrentDictionary<string, ImageSource?> Cache = new(StringComparer.OrdinalIgnoreCase);

    private static readonly ConcurrentDictionary<string, byte> InFlight = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>图标在后台取好了喊一声，让正在显示的通知补上。</summary>
    public static event Action? LogoReady;

    /// <summary>已经取过的直接给结果；没取过返回 null（界面先走兜底图标）。</summary>
    public static ImageSource? Peek(string? sourceId) =>
        string.IsNullOrWhiteSpace(sourceId) || !Cache.TryGetValue(sourceId, out var logo) ? null : logo;

    /// <summary>后台取图标，不阻塞调用线程；同一个音源只排一次队。</summary>
    public static void RequestLoad(string? sourceId)
    {
        if (string.IsNullOrWhiteSpace(sourceId) || Cache.ContainsKey(sourceId)) return;
        if (!InFlight.TryAdd(sourceId, 0)) return;

        _ = Task.Run(() =>
        {
            ImageSource? logo = null;
            try
            {
                logo = Load(ResolveExecutablePath(sourceId));
            }
            catch (Exception exception)
            {
                RadioLog.Warn($"[播放器图标] 提取失败：{sourceId}", exception);
            }
            finally
            {
                InFlight.TryRemove(sourceId, out _);
            }

            Cache[sourceId] = logo;
            RadioLog.Info($"[播放器图标] {sourceId} → {(logo is null ? "取不到，界面用内置音符" : "已取到")}");
            if (logo is not null) LogoReady?.Invoke();
        });
    }

    /// <summary>
    /// 音源身份 → 映像路径。三种形态：直接就是路径；商店包的 AUMID（含 !）；只有个名字。
    /// AUMID 那条只能靠包名前缀去扫进程——商店包的图标文件本身是读不到的（实测 ACL 拒绝），
    /// 只有映像文件能拿到图标，所以必须先落到进程上。
    /// </summary>
    private static string? ResolveExecutablePath(string sourceId)
    {
        if (Path.IsPathRooted(sourceId) && File.Exists(sourceId)) return sourceId;

        var bang = sourceId.IndexOf('!');
        if (bang > 0) return ScanPackageProcess(sourceId[..bang]);

        foreach (var name in PlaybackSourceCatalog.Resolve(sourceId).ProcessNames)
        {
            foreach (var process in Process.GetProcessesByName(name))
            {
                using (process)
                {
                    var path = ReadablePath(process);
                    if (path is not null) return path;
                }
            }
        }

        return null;
    }

    /// <summary>AppleInc.AppleMusicWin_nzyj5cx40ttqa → 安装目录里带 AppleInc.AppleMusicWin 的那个进程。</summary>
    private static string? ScanPackageProcess(string familyName)
    {
        var lastUnderscore = familyName.LastIndexOf('_');
        var prefix = lastUnderscore > 0 ? familyName[..lastUnderscore] : familyName;
        if (prefix.Length < 4) return null;

        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                var path = ReadablePath(process);
                if (path is not null && path.Contains(prefix, StringComparison.OrdinalIgnoreCase)) return path;
            }
        }

        return null;
    }

    private static string? ReadablePath(Process process)
    {
        try
        {
            return process.MainModule?.FileName;
        }
        catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException or
            System.ComponentModel.Win32Exception or ArgumentException)
        {
            // 播放器可能以管理员权限运行导致 MainModule 被拒，退回有限查询句柄取映像路径
            return QueryImagePathLimited(process.Id);
        }
    }

    private static string? QueryImagePathLimited(int processId)
    {
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (handle == IntPtr.Zero) return null;

        try
        {
            var buffer = new char[1024];
            var size = buffer.Length;
            return QueryFullProcessImageName(handle, 0, buffer, ref size) && size > 0
                ? new string(buffer, 0, size)
                : null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private static ImageSource? Load(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath)) return null;

        var info = default(NativeShellFileInfo);
        if (SHGetFileInfo(executablePath, 0, ref info, (uint)Marshal.SizeOf<NativeShellFileInfo>(),
                ShgfiIcon | ShgfiLargeIcon) == 0 || info.hIcon == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var source = Imaging.CreateBitmapSourceFromHIcon(info.hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            return source;
        }
        finally
        {
            DestroyIcon(info.hIcon);
        }
    }

    private const uint ShgfiIcon = 0x000000100;
    private const uint ShgfiLargeIcon = 0x000000000;
    private const uint ProcessQueryLimitedInformation = 0x00001000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeShellFileInfo
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint SHGetFileInfo(string path, uint attributes, ref NativeShellFileInfo info, uint size, uint flags);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(IntPtr process, int flags, char[] exeName, ref int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
