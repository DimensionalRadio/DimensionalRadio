using System.Windows;

namespace DimensionalRadio.App.Views;

public enum VideoSourceChoice
{
    None,
    Bili,
    WallpaperCenter
}

/// <summary>类似安卓「打开方式」的视频源二选一弹窗：B 站视频源 或 壁纸中心。</summary>
public partial class VideoSourceChoiceWindow : Window
{
    public VideoSourceChoice Choice { get; private set; } = VideoSourceChoice.None;

    public VideoSourceChoiceWindow(bool hasBiliPlugin)
    {
        InitializeComponent();
        if (!hasBiliPlugin)
        {
            BiliButton.IsEnabled = false;
            BiliSubText.Text = "未安装视频源插件";
        }
    }

    private void OnBiliClick(object sender, RoutedEventArgs e)
    {
        Choice = VideoSourceChoice.Bili;
        DialogResult = true;
        Close();
    }

    private void OnWallpaperCenterClick(object sender, RoutedEventArgs e)
    {
        Choice = VideoSourceChoice.WallpaperCenter;
        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        Choice = VideoSourceChoice.None;
        DialogResult = false;
        Close();
    }
}
