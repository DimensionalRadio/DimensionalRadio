using System.Diagnostics;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Shapes;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Plugins;

namespace DimensionalRadio.App.Views;

public enum UpdatePromptChoice
{
    Later,
    Download,
    IgnoreVersion
}

/// <summary>Markdown 文档弹窗：许可证、隐私政策、更新日志这类一整篇的，渲染成排版好的文档滚着看。</summary>
public partial class TextContentWindow : Window
{
    private bool _secondaryChosen;
    private AppUpdateResult? _mandatoryResult;
    private PluginMirror _mandatoryMirror;
    private CancellationTokenSource? _mandatoryDownloadCts;
    private bool _isDownloadingMandatory;
    private bool _isClosed;
    private bool _launchedInstaller;

    public TextContentWindow(string title, string content)
    {
        InitializeComponent();
        TitleText.Text = title;
        Viewer.Document = RenderMarkdown(content);
    }

    /// <summary>隐私政策更新后提示老用户阅读并重新确认：不同意则退出程序。</summary>
    public static bool ShowPrivacyUpdatePrompt(Window? owner, string content)
    {
        var window = new TextContentWindow("隐私政策已更新", content)
        {
            Width = 680,
            Height = 560
        };
        window.ConsentBar.Visibility = Visibility.Visible;
        window.ConsentHintText.Text = "隐私政策已更新，请阅读并同意后继续使用";
        window.SecondaryActionButton.Visibility = Visibility.Collapsed;
        window.CancelButton.Content = "不同意并退出";
        window.AcceptButton.Content = "同意并继续";
        if (owner is not null)
        {
            window.Owner = owner;
        }
        else
        {
            window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            window.ShowInTaskbar = true;
        }

        return window.ShowDialog() == true;
    }

    /// <summary>需要用户阅读并同意条款时使用：展示底部「取消 / 同意并安装」栏并返回确认结果。</summary>
    public static bool ShowConsent(Window? owner, string title, string content, string acceptText = "同意并安装")
    {
        var window = new TextContentWindow(title, content)
        {
            Width = 620,
            Height = 520
        };
        window.ConsentBar.Visibility = Visibility.Visible;
        window.AcceptButton.Content = acceptText;
        if (owner is not null) window.Owner = owner;

        return window.ShowDialog() == true;
    }

    /// <summary>发现新版本时使用：左下角「忽略此版本」，右下角「稍后再说 / 前往下载」。</summary>
    public static UpdatePromptChoice ShowUpdatePrompt(Window? owner, string title, string content)
    {
        var window = new TextContentWindow(title, content)
        {
            Width = 620,
            Height = 520
        };
        window.ConsentBar.Visibility = Visibility.Visible;
        window.ConsentHintText.Visibility = Visibility.Collapsed;
        window.SecondaryActionButton.Visibility = Visibility.Visible;
        window.CancelButton.Content = "稍后再说";
        window.AcceptButton.Content = "前往下载";
        if (owner is not null) window.Owner = owner;

        var accepted = window.ShowDialog() == true;
        if (window._secondaryChosen) return UpdatePromptChoice.IgnoreVersion;
        return accepted ? UpdatePromptChoice.Download : UpdatePromptChoice.Later;
    }

    /// <summary>强制更新模式：不更新无法继续使用，隐藏忽略与稍后，弹窗内直接完成下载并拉起安装。</summary>
    public static void ShowMandatoryUpdatePrompt(Window? owner, AppUpdateResult result, PluginMirror mirror)
    {
        var reasonBlock = string.IsNullOrWhiteSpace(result.MandatoryReason)
            ? string.Empty
            : $"> **需要更新**：{result.MandatoryReason.Trim()}\n\n";
        var markdown =
            $"{reasonBlock}# {result.Title}\n\n当前版本：`v{result.CurrentVersion}` → 最新版本：`v{result.LatestVersion}`\n\n{result.ReleaseNotes}";

        var window = new TextContentWindow($"需要更新至 v{result.LatestVersion}", markdown)
        {
            Width = 620,
            Height = 540,
            _mandatoryResult = result,
            _mandatoryMirror = mirror
        };
        window.ConsentBar.Visibility = Visibility.Visible;
        window.ConsentHintText.Visibility = Visibility.Collapsed;
        window.SecondaryActionButton.Visibility = Visibility.Collapsed;
        window.CancelButton.Content = "退出程序";
        window.AcceptButton.Content = "立即更新";
        if (owner is not null) window.Owner = owner;

        // 更新弹窗期间别让壁纸、演出和通知继续占用资源或挡在弹窗后面。
        UpdateQuietMode.Enter();
        try
        {
            window.ShowDialog();
        }
        finally
        {
            // 强制更新没有“关掉弹窗继续用”这条路，调用方紧接着就会退出程序。
            // 这里不回滚静默状态，免得壁纸和舞台在退出前又闪回来。
            UpdateQuietMode.Exit(restore: false);
        }
    }

    /// <summary>MD 转 FlowDocument，样式贴当前主题：正文跟界面字体同色，标题分层，链接用强调色。</summary>
    internal static FlowDocument RenderMarkdown(string content)
    {
        var text = (Brush)Application.Current.FindResource("TextBrush");
        var accent = (Brush)Application.Current.FindResource("AccentBrush");
        var border = (Brush)Application.Current.FindResource("BorderBrush");
        var font = (FontFamily)Application.Current.FindResource("UiFont");

        Style Heading(double size) => new(typeof(Paragraph))
        {
            Setters =
            {
                new Setter(TextElement.FontFamilyProperty, font),
                new Setter(TextElement.FontSizeProperty, size),
                new Setter(TextElement.FontWeightProperty, FontWeights.SemiBold),
                new Setter(TextElement.ForegroundProperty, text),
                new Setter(Block.MarginProperty, new Thickness(0, 14, 0, 6))
            }
        };

        var markdown = new Markdown.Xaml.Markdown
        {
            DocumentStyle = new(typeof(FlowDocument))
            {
                Setters =
                {
                    new Setter(FlowDocument.FontFamilyProperty, font),
                    new Setter(FlowDocument.FontSizeProperty, 12.5),
                    new Setter(FlowDocument.ForegroundProperty, text)
                }
            },
            Heading1Style = Heading(19),
            Heading2Style = Heading(16),
            Heading3Style = Heading(14),
            Heading4Style = Heading(13),
            SeparatorStyle = new(typeof(Line))
            {
                Setters =
                {
                    new Setter(Shape.StrokeProperty, border),
                    new Setter(Shape.StrokeThicknessProperty, 1.0),
                    new Setter(FrameworkElement.MarginProperty, new Thickness(0, 6, 0, 6))
                }
            },
            LinkStyle = new(typeof(Hyperlink))
            {
                Setters = { new Setter(TextElement.ForegroundProperty, accent) }
            }
        };

        var document = markdown.Transform(content);
        document.PagePadding = new Thickness(0);

        // 统一收紧普通段落、分隔线与首行上边距，避免 Markdown.Xaml 默认大留白把标题和正文拉得太远。
        foreach (var block in document.Blocks)
        {
            if (block is Paragraph paragraph)
            {
                paragraph.LineHeight = 20;
                if (paragraph.Style is null) paragraph.Margin = new Thickness(0, 0, 0, 8);
            }
            else if (block is BlockUIContainer container)
            {
                container.Margin = new Thickness(0, 6, 0, 6);
            }
            else if (block is List list)
            {
                list.Margin = new Thickness(0, 0, 0, 8);
                foreach (var item in list.ListItems)
                    foreach (var inner in item.Blocks.OfType<Paragraph>())
                        inner.LineHeight = 20;
            }
        }

        if (document.Blocks.FirstBlock is { } first)
        {
            var m = first.Margin;
            first.Margin = new Thickness(m.Left, 0, m.Right, m.Bottom);
        }

        return document;
    }

    private async void AcceptClicked(object sender, RoutedEventArgs e)
    {
        if (_mandatoryResult is null)
        {
            DialogResult = true;
            Close();
            return;
        }

        if (_isDownloadingMandatory) return;

        if (!_mandatoryResult.HasDirectAsset)
        {
            if (!string.IsNullOrWhiteSpace(_mandatoryResult.DownloadUrl))
                Shell.OpenUrl(_mandatoryResult.DownloadUrl);
            DownloadProgressPanel.Visibility = Visibility.Visible;
            DownloadProgressBar.IsIndeterminate = false;
            DownloadProgressBar.Value = 0;
            DownloadStatusText.Text = "已打开下载页，安装新版本后重新启动";
            return;
        }

        _isDownloadingMandatory = true;
        var downloadCts = new CancellationTokenSource();
        _mandatoryDownloadCts = downloadCts;
        AcceptButton.IsEnabled = false;
        AcceptButton.Content = "正在下载…";
        CancelButton.IsEnabled = true;
        CancelButton.Content = "取消下载";
        DownloadProgressPanel.Visibility = Visibility.Visible;
        DownloadProgressBar.IsIndeterminate = false;
        DownloadProgressBar.Value = 0;
        DownloadStatusText.Text = "正在下载安装包…";

        try
        {
            var progress = new Progress<double>(p =>
            {
                if (_isClosed || downloadCts.IsCancellationRequested) return;
                DownloadProgressBar.Value = p;
                DownloadStatusText.Text = $"正在下载安装包… {p:P0}";
            });

            var savedPath = await AppUpdateChecker.DownloadUpdateAsync(
                _mandatoryResult.AssetDownloadUrl!,
                _mandatoryResult.AssetName!,
                _mandatoryMirror,
                progress,
                _mandatoryResult.ExpectedSha256,
                _mandatoryResult.ChecksumFileUrl,
                downloadCts.Token);
            downloadCts.Token.ThrowIfCancellationRequested();

            DownloadStatusText.Text = "校验通过，正在启动安装程序…";
            if (savedPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = savedPath,
                    UseShellExecute = true
                });
            }
            else
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{savedPath}\"",
                    UseShellExecute = true
                });
            }

            _launchedInstaller = true;
            Close();
            Application.Current?.Shutdown();
        }
        catch (OperationCanceledException) when (downloadCts.IsCancellationRequested)
        {
            if (!_isClosed)
            {
                DownloadStatusText.Text = "已取消";
                AcceptButton.IsEnabled = true;
                AcceptButton.Content = "重试下载";
                CancelButton.IsEnabled = true;
                CancelButton.Content = "退出程序";
            }
        }
        catch (Exception ex)
        {
            if (!_isClosed)
            {
                DownloadStatusText.Text = $"下载失败：{ex.Message}";
                AcceptButton.IsEnabled = true;
                AcceptButton.Content = "重试下载";
                CancelButton.IsEnabled = true;
                CancelButton.Content = "退出程序";
                if (!string.IsNullOrWhiteSpace(_mandatoryResult.DownloadUrl))
                {
                    SecondaryActionButton.Content = "浏览器下载";
                    SecondaryActionButton.Visibility = Visibility.Visible;
                }
            }
        }
        finally
        {
            _isDownloadingMandatory = false;
            if (ReferenceEquals(_mandatoryDownloadCts, downloadCts)) _mandatoryDownloadCts = null;
            downloadCts.Dispose();
        }
    }

    private void SecondaryActionClicked(object sender, RoutedEventArgs e)
    {
        if (_mandatoryResult is not null)
        {
            if (!string.IsNullOrWhiteSpace(_mandatoryResult.DownloadUrl))
                Shell.OpenUrl(_mandatoryResult.DownloadUrl);
            DownloadProgressPanel.Visibility = Visibility.Visible;
            DownloadStatusText.Text = "已打开下载页，安装新版本后重新启动";
            return;
        }

        _secondaryChosen = true;
        DialogResult = false;
        Close();
    }

    private void CancelClicked(object sender, RoutedEventArgs e)
    {
        if (_mandatoryResult is not null && _isDownloadingMandatory)
        {
            _mandatoryDownloadCts?.Cancel();
            CancelButton.IsEnabled = false;
            CancelButton.Content = "正在取消…";
            DownloadStatusText.Text = "正在取消下载…";
            return;
        }

        CloseClicked(sender, e);
    }

    private void CloseClicked(object sender, RoutedEventArgs e)
    {
        if (_mandatoryResult is not null && _launchedInstaller) return;
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosed = true;
        try { _mandatoryDownloadCts?.Cancel(); } catch (ObjectDisposedException) { }
        base.OnClosed(e);
    }
}
