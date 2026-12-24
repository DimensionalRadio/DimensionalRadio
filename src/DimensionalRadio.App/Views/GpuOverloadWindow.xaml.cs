using System.Diagnostics;
using System.Windows;
using DimensionalRadio.Core;

namespace DimensionalRadio.App.Views;

public enum GpuOverloadChoice
{
    DisableQualityEnhancement,
    CloseWallpaper,
    CloseShow,
    IgnoreThisSession
}

/// <summary>GPU 持续异常占用保底弹窗。</summary>
public partial class GpuOverloadWindow : Window
{
    private const string IssuesUrl = "https://github.com/DimensionalRadio/DimensionalRadio/issues/new";
    private GpuOverloadChoice _choice = GpuOverloadChoice.IgnoreThisSession;

    private GpuOverloadWindow(
        double gpuPercent,
        int occurrences24h,
        bool hasQualityEnhancement,
        bool hasWallpaper,
        bool hasShow)
    {
        InitializeComponent();

        MetricBadgeText.Text = occurrences24h >= 2
            ? $"GPU {gpuPercent:0}% · 24h 第 {occurrences24h} 次"
            : $"GPU {gpuPercent:0}%";

        MessageText.Text = occurrences24h >= 2
            ? "已暂停壁纸播放和歌曲演出。请检查画质增强设置或当前视频规格，也可以反馈问题。"
            : "已暂停壁纸播放和歌曲演出。请检查画质增强设置或当前视频规格。";

        if (hasQualityEnhancement) DisableQualityButton.Visibility = Visibility.Visible;
        else SecondaryRow.Margin = new Thickness(0);

        if (hasWallpaper || hasShow)
        {
            SecondaryRow.Visibility = Visibility.Visible;
            if (hasWallpaper) CloseWallpaperButton.Visibility = Visibility.Visible;
            else WallpaperCol.Width = new GridLength(0);

            if (hasShow) CloseShowButton.Visibility = Visibility.Visible;
            else ShowCol.Width = new GridLength(0);

            if (!hasWallpaper || !hasShow) GapCol.Width = new GridLength(0);
        }

        if (occurrences24h >= 2) ReportButton.Visibility = Visibility.Visible;
    }

    public static GpuOverloadChoice ShowPrompt(
        Window? owner,
        double gpuPercent,
        int occurrences24h,
        bool hasQualityEnhancement,
        bool hasWallpaper,
        bool hasShow)
    {
        var window = new GpuOverloadWindow(
            gpuPercent,
            occurrences24h,
            hasQualityEnhancement,
            hasWallpaper,
            hasShow);

        if (owner is { IsVisible: true, WindowState: not WindowState.Minimized })
            window.Owner = owner;
        else
            window.WindowStartupLocation = WindowStartupLocation.CenterScreen;

        window.ShowDialog();
        return window._choice;
    }

    private void DisableQualityClicked(object sender, RoutedEventArgs e)
    {
        _choice = GpuOverloadChoice.DisableQualityEnhancement;
        Close();
    }

    private void CloseWallpaperClicked(object sender, RoutedEventArgs e)
    {
        _choice = GpuOverloadChoice.CloseWallpaper;
        Close();
    }

    private void CloseShowClicked(object sender, RoutedEventArgs e)
    {
        _choice = GpuOverloadChoice.CloseShow;
        Close();
    }

    private void IgnoreClicked(object sender, RoutedEventArgs e)
    {
        _choice = GpuOverloadChoice.IgnoreThisSession;
        Close();
    }

    private void ReportClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(IssuesUrl) { UseShellExecute = true });
            Process.Start(new ProcessStartInfo(AppPaths.LogDirectory) { UseShellExecute = true });
        }
        catch (Exception exception)
        {
            RadioLog.Warn("打开问题反馈或日志目录失败", exception);
        }
    }
}
