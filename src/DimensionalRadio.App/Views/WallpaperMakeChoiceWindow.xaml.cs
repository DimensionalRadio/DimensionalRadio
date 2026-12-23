using System.Windows;

namespace DimensionalRadio.App.Views;

public enum WallpaperMakeChoice
{
    None,
    Video,
    Web
}

/// <summary>制作壁纸前先问清楚：视频壁纸看 AI 视频做法，网页壁纸打开 SDK。</summary>
public partial class WallpaperMakeChoiceWindow : Window
{
    public WallpaperMakeChoice Choice { get; private set; } = WallpaperMakeChoice.None;

    public WallpaperMakeChoiceWindow()
    {
        InitializeComponent();
    }

    public static WallpaperMakeChoice Show(Window? owner)
    {
        var window = new WallpaperMakeChoiceWindow { Owner = owner };
        return window.ShowDialog() == true ? window.Choice : WallpaperMakeChoice.None;
    }

    public static void ShowVideoGuide(Window? owner)
    {
        var window = new TextContentWindow("制作视频壁纸", VideoGuideMarkdown)
        {
            Owner = owner,
            Width = 640,
            Height = 560
        };
        window.ShowDialog();
    }

    private const string VideoGuideMarkdown =
        """
        # 制作视频壁纸

        视频壁纸就是一段会循环播放的短视频。画面可以用常见的 AI 视频模型来做，再导出成 mp4。

        ## 建议

        - 横屏，至少 1920×1080；能到 2560×1440 或 3840×2160 更好
        - 时长几秒到十几秒，开头和结尾尽量能接上，循环时不容易跳一下
        - 画面里少放文字，桌面上会一直重复播放
        - 导出 H.264 的 mp4

        ## 做好之后

        把文件放进壁纸下载目录，或者直接拖进次元电台主窗口，就能设成桌面壁纸。也可以在壁纸中心投稿。
        """;

    private void OnVideoClick(object sender, RoutedEventArgs e)
    {
        Choice = WallpaperMakeChoice.Video;
        DialogResult = true;
        Close();
    }

    private void OnWebClick(object sender, RoutedEventArgs e)
    {
        Choice = WallpaperMakeChoice.Web;
        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        Choice = WallpaperMakeChoice.None;
        DialogResult = false;
        Close();
    }
}
