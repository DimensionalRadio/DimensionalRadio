using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Storage;

namespace DimensionalRadio.App.Views;

/// <summary>问题反馈收集窗：支持自动附带脱敏环境摘要、打开日志目录、一键复制与预填 GitHub Issue。</summary>
public partial class IssueReportWindow : Window
{
    private const string IssueBaseUrl = "https://github.com/DimensionalRadio/DimensionalRadio/issues/new";
    private readonly int _pluginCount;

    public IssueReportWindow(int pluginCount)
    {
        _pluginCount = pluginCount;
        InitializeComponent();
    }

    private (string Label, string Display) SelectedKind()
    {
        if (KindCombo.SelectedItem is ComboBoxItem item)
            return (item.Tag as string ?? "bug", item.Content?.ToString() ?? "功能异常 / 崩溃");
        return ("bug", "功能异常 / 崩溃");
    }

    private void OpenLogsClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.LogDirectory);
            Process.Start(new ProcessStartInfo(AppPaths.LogDirectory) { UseShellExecute = true });
            SetStatus("已打开日志目录，提交 Issue 时可拖入最新日志协助排查", isError: false, isOk: true);
        }
        catch (Exception ex)
        {
            SetStatus($"无法打开日志目录：{FriendlyError.Format(ex)}", isError: true);
        }
    }

    private void CopyReportClicked(object sender, RoutedEventArgs e)
    {
        if (!ValidateRequired(out var title, out var detail)) return;

        var (label, display) = SelectedKind();
        var body = BuildReportBody(display, detail);
        var full = $"【次元电台反馈】[{display}] {title}\n\n{body}";
        _ = label;

        try
        {
            Clipboard.SetText(full);
            SetStatus("已复制到剪贴板，可直接发给开发者或贴到 Issue", isError: false, isOk: true);
        }
        catch (Exception ex)
        {
            SetStatus($"复制失败：{FriendlyError.Format(ex)}", isError: true);
        }
    }

    private void OpenGitHubIssueClicked(object sender, RoutedEventArgs e)
    {
        if (!ValidateRequired(out var title, out var detail)) return;

        var (label, display) = SelectedKind();
        var body = BuildReportBody(display, detail);
        var prefix = label switch
        {
            "performance" => "[性能]",
            "enhancement" => "[建议]",
            _ => "[反馈]"
        };

        var query = new Dictionary<string, string>
        {
            ["title"] = $"{prefix} {title}",
            ["labels"] = label,
            ["body"] = body
        };
        var qs = string.Join("&", query.Select(kv =>
            $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));

        Shell.OpenUrl($"{IssueBaseUrl}?{qs}");
        SetStatus("已打开浏览器预填 GitHub Issue 页面", isError: false, isOk: true);
    }

    private string BuildReportBody(string kindDisplay, string detail)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"### 问题类型");
        sb.AppendLine(kindDisplay);
        sb.AppendLine();
        sb.AppendLine($"### 现象与复现步骤");
        sb.AppendLine(detail);

        var extra = ExtraInput.Text.Trim();
        if (extra.Length > 0)
        {
            sb.AppendLine();
            sb.AppendLine("### 补充信息");
            sb.AppendLine(extra);
        }

        if (IncludeEnvCheck.IsChecked == true)
        {
            var version = typeof(IssueReportWindow).Assembly.GetName().Version?.ToString(3) ?? "未知";
            var memoryMb = Process.GetCurrentProcess().WorkingSet64 / (1024.0 * 1024.0);
            sb.AppendLine();
            sb.AppendLine("### 运行环境摘要");
            sb.AppendLine($"- 版本：v{version}");
            sb.AppendLine($"- 系统：{RuntimeInformation.OSDescription}");
            sb.AppendLine($"- 运行时：{RuntimeInformation.FrameworkDescription}");
            sb.AppendLine($"- 已加载插件：{_pluginCount} 个");
            sb.AppendLine($"- 当前内存：{memoryMb:0.0} MB（Working Set）");
        }

        return sb.ToString().TrimEnd();
    }

    private bool ValidateRequired(out string title, out string detail)
    {
        title = TitleInput.Text.Trim();
        detail = DetailInput.Text.Trim();

        if (string.IsNullOrWhiteSpace(title))
        {
            SetStatus("请填写问题标题", isError: true);
            TitleInput.Focus();
            return false;
        }

        if (string.IsNullOrWhiteSpace(detail))
        {
            SetStatus("请简单描述一下现象与复现步骤", isError: true);
            DetailInput.Focus();
            return false;
        }

        return true;
    }

    private void SetStatus(string text, bool isError, bool isOk = false)
    {
        StatusLabel.Text = text;
        if (isError && TryFindResource("DangerBrush") is Brush danger)
            StatusLabel.Foreground = danger;
        else if (isOk && TryFindResource("OkBrush") is Brush ok)
            StatusLabel.Foreground = ok;
        else if (TryFindResource("MutedBrush") is Brush muted)
            StatusLabel.Foreground = muted;
    }

    private void CloseClicked(object sender, RoutedEventArgs e) => Close();
}
