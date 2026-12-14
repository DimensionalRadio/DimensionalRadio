using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DimensionalRadio.App.Views;

/// <summary>致谢与版权弹窗：展示体验与测试鸣谢、按作者分组聚合的插件署名，以及底部主程序版权。</summary>
public partial class CreditsWindow : Window
{
    private static readonly HttpClient AvatarHttp = new() { Timeout = TimeSpan.FromSeconds(5) };
    private static readonly ConcurrentDictionary<string, ImageSource> AvatarCache = new(StringComparer.Ordinal);

    private sealed class TesterCreditItem(string name, string qq) : INotifyPropertyChanged
    {
        private ImageSource? _avatar;

        public string Name { get; } = name;
        public string Qq { get; } = qq;
        public string Initial { get; } = name.Length > 0 ? name[..1] : "?";

        public ImageSource? Avatar
        {
            get => _avatar;
            set
            {
                if (ReferenceEquals(_avatar, value)) return;
                _avatar = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Avatar)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private sealed record PluginCreditGroup(
        string AuthorTitle,
        string MetaText,
        string CountText,
        IReadOnlyList<PluginHost.PluginCreditEntry> Items)
    {
        public bool HasMeta => !string.IsNullOrWhiteSpace(MetaText);
    }

    public CreditsWindow(IReadOnlyList<PluginHost.PluginCreditEntry> pluginCredits)
    {
        InitializeComponent();

        var testers = new TesterCreditItem[]
        {
            new("一行琉璃", "3110056073"),
            new("柚旅时光机", "3038750689")
        };
        TesterList.ItemsSource = testers;
        _ = LoadTesterAvatarsAsync(testers);

        var groups = BuildPluginGroups(pluginCredits);
        if (groups.Count > 0)
            PluginGroupList.ItemsSource = groups;
        else
            PluginsSection.Visibility = Visibility.Collapsed;
    }

    private static IReadOnlyList<PluginCreditGroup> BuildPluginGroups(IReadOnlyList<PluginHost.PluginCreditEntry> credits)
    {
        return credits
            .GroupBy(c => (
                Author: c.Author.Trim(),
                Copyright: c.Copyright.Trim(),
                License: c.License.Trim()))
            .Select(g =>
            {
                var authorTitle = string.IsNullOrWhiteSpace(g.Key.Author) ? "未知作者" : g.Key.Author;
                var metaParts = new List<string>();
                if (!string.IsNullOrWhiteSpace(g.Key.Copyright)) metaParts.Add(g.Key.Copyright);
                if (!string.IsNullOrWhiteSpace(g.Key.License)) metaParts.Add(g.Key.License);
                var list = g.ToArray();
                return new PluginCreditGroup(
                    authorTitle,
                    string.Join(" · ", metaParts),
                    $"共 {list.Length} 项",
                    list);
            })
            .ToArray();
    }

    private async Task LoadTesterAvatarsAsync(IEnumerable<TesterCreditItem> testers)
    {
        foreach (var tester in testers)
        {
            if (AvatarCache.TryGetValue(tester.Qq, out var cached))
            {
                tester.Avatar = cached;
                continue;
            }

            try
            {
                var bytes = await AvatarHttp.GetByteArrayAsync($"https://q1.qlogo.cn/g?b=qq&nk={tester.Qq}&s=100")
                    .ConfigureAwait(false);
                if (bytes.Length == 0) continue;

                using var ms = new MemoryStream(bytes, writable: false);
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.DecodePixelWidth = 100;
                bmp.StreamSource = ms;
                bmp.EndInit();
                bmp.Freeze();

                AvatarCache[tester.Qq] = bmp;
                _ = Dispatcher.BeginInvoke(() => tester.Avatar = bmp);
            }
            catch
            {
                // 离线或拉取失败时保留首字占位，不打断展示
            }
        }
    }

    private void OpenPluginChipClicked(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string url } && !string.IsNullOrWhiteSpace(url))
            Shell.OpenUrl(url);
    }

    private void CloseClicked(object sender, RoutedEventArgs e) => Close();
}
