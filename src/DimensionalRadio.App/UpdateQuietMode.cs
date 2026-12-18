using System.Windows;
using DimensionalRadio.App.ViewModels;

namespace DimensionalRadio.App;

/// <summary>
/// 强制更新弹窗期间统一静默：暂停壁纸、收起桌面演出、停掉切歌通知。
/// 只改临时状态，不写 settings.json；弹窗关闭后按进入前的暂停状态恢复。
/// </summary>
internal static class UpdateQuietMode
{
    private static bool _active;
    private static bool _wallpaperWasPaused;
    private static MainViewModel? _main;

    public static void Enter()
    {
        if (_active) return;
        _active = true;
        _main = Application.Current?.MainWindow?.DataContext as MainViewModel;

        _wallpaperWasPaused = App.Runtime?.IsWallpaperManuallyPaused ?? false;
        App.Runtime?.SetWallpaperPaused(true);
        _main?.Show.SetUpdateSuspended(true);
        _main?.SetNotificationsSuspended(true);
    }

    public static void Exit(bool restore = true)
    {
        if (!_active) return;
        _active = false;

        if (restore)
        {
            _main?.SetNotificationsSuspended(false);
            _main?.Show.SetUpdateSuspended(false);
            App.Runtime?.SetWallpaperPaused(_wallpaperWasPaused);
        }

        _main = null;
    }
}
