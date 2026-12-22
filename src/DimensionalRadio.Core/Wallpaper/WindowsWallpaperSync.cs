using System.Runtime.InteropServices;
using Windows.Storage;
using Windows.System.UserProfile;

namespace DimensionalRadio.Core.Wallpaper;

/// <summary>
/// 同步 Windows 系统静态桌面背景与锁屏背景图片。
/// </summary>
internal static class WindowsWallpaperSync
{
    private const uint SpiSetDeskWallpaper = 0x0014;
    private const uint SpifUpdateIniFile = 0x01;
    private const uint SpifSendChange = 0x02;

    public static void ApplyDesktopWallpaper(string imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath)) return;

        try
        {
            var fullPath = Path.GetFullPath(imagePath);
            if (!SystemParametersInfoW(SpiSetDeskWallpaper, 0, fullPath, SpifUpdateIniFile | SpifSendChange))
                RadioLog.Warn($"替换系统桌面图片失败（错误码 {Marshal.GetLastWin32Error()}）：{fullPath}");
            else
                RadioLog.Info($"系统同步：已替换桌面图片（{Path.GetFileName(fullPath)}）");
        }
        catch (Exception exception)
        {
            RadioLog.Warn("替换系统桌面图片异常", exception);
        }
    }

    public static async Task ApplyLockScreenAsync(string imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath)) return;

        try
        {
            var fullPath = Path.GetFullPath(imagePath);
            var file = await StorageFile.GetFileFromPathAsync(fullPath);
            await LockScreen.SetImageFileAsync(file);
            RadioLog.Info($"系统同步：已替换锁屏图片（{Path.GetFileName(fullPath)}）");
        }
        catch (Exception exception)
        {
            RadioLog.Warn("替换系统锁屏图片失败（可能受系统策略限制）", exception);
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, string pvParam, uint fWinIni);
}
