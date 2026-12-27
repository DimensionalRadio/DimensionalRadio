using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Netdisk;
using Microsoft.Win32;

namespace DimensionalRadio.App.Views;

/// <summary>壁纸中心在线壁纸投稿窗：支持本地校验链接、计算文件 SHA-256 并预填 GitHub Issue 或一键复制。</summary>
public partial class WallpaperSubmitWindow : Window
{
    private const string IssueBaseUrl = "https://github.com/DimensionalRadio/Dimensional-Radio-wallpaper/issues/new";
    private static readonly HttpClient VerifyHttp = new() { Timeout = TimeSpan.FromSeconds(10) };

    public WallpaperSubmitWindow()
    {
        InitializeComponent();
    }

    private string SelectedKind =>
        (KindCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "video";

    private async void VerifyLinkClicked(object sender, RoutedEventArgs e)
    {
        var url = DownloadInput.Text.Trim();
        if (!IsHttpUrl(url))
        {
            SetStatus("请先填写合法的 HTTP / HTTPS 下载链接", isError: true);
            return;
        }

        VerifyLinkBtn.IsEnabled = false;
        SetStatus("正在校验链接…", isError: false);
        try
        {
            if (QqShareClient.IsSupported(url))
            {
                var share = await new QqShareClient().ParseAsync(url);
                var name = string.IsNullOrWhiteSpace(share.FileName) ? "已解析直链" : share.FileName;
                SetStatus($"链接有效：{name}", isError: false, isOk: true);
            }
            else
            {
                using var req = new HttpRequestMessage(HttpMethod.Head, url);
                using var res = await VerifyHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
                if (!res.IsSuccessStatusCode)
                {
                    SetStatus($"链接返回 HTTP {(int)res.StatusCode}", isError: true);
                    return;
                }

                var len = res.Content.Headers.ContentLength;
                if (len is > 0 && string.IsNullOrWhiteSpace(SizeInput.Text))
                    SizeInput.Text = len.Value.ToString();

                SetStatus(len is > 0 ? $"链接有效（{len.Value / 1048576.0:0.#} MB）" : "链接有效", isError: false, isOk: true);
            }
        }
        catch (Exception ex)
        {
            SetStatus($"校验失败：{ex.Message}", isError: true);
        }
        finally
        {
            VerifyLinkBtn.IsEnabled = true;
        }
    }

    private async void PickLocalFileClicked(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择壁纸文件计算 SHA-256 与大小",
            Filter = "媒体文件|*.mp4;*.webm;*.mkv;*.mov;*.jpg;*.jpeg;*.png;*.webp|所有文件|*.*"
        };
        if (dlg.ShowDialog() != true) return;

        PickFileHashBtn.IsEnabled = false;
        SetStatus("正在计算文件 SHA-256…", isError: false);
        try
        {
            var path = dlg.FileName;
            var (sha256, size) = await Task.Run(() =>
            {
                using var fs = File.OpenRead(path);
                var hash = Convert.ToHexStringLower(SHA256.HashData(fs));
                return (hash, fs.Length);
            });

            Sha256Input.Text = sha256;
            SizeInput.Text = size.ToString();
            if (string.IsNullOrWhiteSpace(TitleInput.Text))
                TitleInput.Text = Path.GetFileNameWithoutExtension(path);

            SetStatus($"已计算：{size / 1048576.0:0.#} MB · SHA-256 已回填", isError: false, isOk: true);
        }
        catch (Exception ex)
        {
            SetStatus($"计算失败：{FriendlyError.Format(ex)}", isError: true);
        }
        finally
        {
            PickFileHashBtn.IsEnabled = true;
        }
    }

    private void OpenGitHubIssueClicked(object sender, RoutedEventArgs e)
    {
        if (!ValidateRequired(out var title, out var download)) return;

        var query = new Dictionary<string, string?>
        {
            ["template"] = "submit-wallpaper.yml",
            ["title"] = $"[投稿] {title}",
            ["wallpaper_title"] = title,
            ["kind"] = SelectedKind,
            ["author"] = NullIfEmpty(AuthorInput.Text),
            ["resolution"] = NullIfEmpty(ResolutionInput.Text),
            ["tags"] = NullIfEmpty(TagsInput.Text),
            ["description"] = NullIfEmpty(DescriptionInput.Text),
            ["download"] = download,
            ["cover"] = NullIfEmpty(CoverInput.Text),
            ["sha256"] = NullIfEmpty(Sha256Input.Text),
            ["size"] = NullIfEmpty(SizeInput.Text)
        };

        var qs = string.Join("&", query
            .Where(kv => !string.IsNullOrEmpty(kv.Value))
            .Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value!)}"));

        Shell.OpenUrl($"{IssueBaseUrl}?{qs}");
        SetStatus("已打开浏览器预填 GitHub Issue 页面", isError: false, isOk: true);
    }

    private void CopySubmissionClicked(object sender, RoutedEventArgs e)
    {
        if (!ValidateRequired(out var title, out var download)) return;

        var tags = TagsInput.Text
            .Split([',', '，', ';', '；'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        long.TryParse(SizeInput.Text.Trim(), out var sizeBytes);
        var entry = new
        {
            id = string.Empty,
            title,
            description = DescriptionInput.Text.Trim(),
            author = AuthorInput.Text.Trim(),
            date = DateTime.Now.ToString("yyyy-MM-dd"),
            cover = CoverInput.Text.Trim(),
            preview = string.Empty,
            download,
            resolution = ResolutionInput.Text.Trim(),
            size = sizeBytes,
            sha256 = Sha256Input.Text.Trim().ToLowerInvariant(),
            kind = SelectedKind,
            tags
        };

        var sb = new StringBuilder();
        sb.AppendLine($"【次元电台壁纸投稿】{title}");
        sb.AppendLine($"类型：{SelectedKind}");
        if (!string.IsNullOrWhiteSpace(AuthorInput.Text)) sb.AppendLine($"署名：{AuthorInput.Text.Trim()}");
        if (!string.IsNullOrWhiteSpace(ResolutionInput.Text)) sb.AppendLine($"分辨率：{ResolutionInput.Text.Trim()}");
        if (tags.Length > 0) sb.AppendLine($"标签：{string.Join(", ", tags)}");
        if (!string.IsNullOrWhiteSpace(DescriptionInput.Text)) sb.AppendLine($"简介：{DescriptionInput.Text.Trim()}");
        sb.AppendLine($"下载：{download}");
        if (!string.IsNullOrWhiteSpace(CoverInput.Text)) sb.AppendLine($"封面：{CoverInput.Text.Trim()}");
        if (!string.IsNullOrWhiteSpace(Sha256Input.Text)) sb.AppendLine($"SHA-256：{Sha256Input.Text.Trim().ToLowerInvariant()}");
        if (sizeBytes > 0) sb.AppendLine($"大小：{sizeBytes} 字节");
        sb.AppendLine();
        sb.AppendLine("```json");
        sb.AppendLine(JsonSerializer.Serialize(entry, new JsonSerializerOptions { WriteIndented = true }));
        sb.AppendLine("```");

        try
        {
            Clipboard.SetText(sb.ToString());
            SetStatus("已复制到剪贴板，可直接发送至社区或群内投稿", isError: false, isOk: true);
        }
        catch (Exception ex)
        {
            SetStatus($"复制失败：{ex.Message}", isError: true);
        }
    }

    private bool ValidateRequired(out string title, out string download)
    {
        title = TitleInput.Text.Trim();
        download = DownloadInput.Text.Trim();

        if (string.IsNullOrWhiteSpace(title))
        {
            SetStatus("请填写壁纸名称", isError: true);
            TitleInput.Focus();
            return false;
        }

        if (!IsHttpUrl(download))
        {
            SetStatus("请填写合法的 HTTP / HTTPS 下载链接", isError: true);
            DownloadInput.Focus();
            return false;
        }

        return true;
    }

    private void SetStatus(string text, bool isError, bool isOk = false)
    {
        StatusLabel.Text = text;
        if (isError)
            StatusLabel.Foreground = new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71));
        else if (isOk)
            StatusLabel.Foreground = new SolidColorBrush(Color.FromRgb(0x4A, 0xDE, 0x80));
        else
            StatusLabel.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
    }

    private static bool IsHttpUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private static string? NullIfEmpty(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    private void CloseClicked(object sender, RoutedEventArgs e) => Close();
}
