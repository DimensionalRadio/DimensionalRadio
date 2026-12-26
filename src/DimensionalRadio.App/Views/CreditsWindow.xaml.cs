using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;

namespace DimensionalRadio.App.Views;

/// <summary>致谢与版权弹窗：展示体验与测试鸣谢、内容来源、按作者分组聚合的插件署名，以及底部主程序版权。</summary>
public partial class CreditsWindow : Window
{
    private static readonly HttpClient AvatarHttp = new() { Timeout = TimeSpan.FromSeconds(5) };
    private static readonly ConcurrentDictionary<string, ImageSource> AvatarCache = new(StringComparer.Ordinal);
    private static readonly IEasingFunction EaseOut = new CubicEase { EasingMode = EasingMode.EaseOut };

    internal static void ClearAvatarCache() => AvatarCache.Clear();

    private sealed class TesterCreditItem(string name, string qq, string note) : INotifyPropertyChanged
    {
        private ImageSource? _avatar;

        public string Name { get; } = name;
        public string Qq { get; } = qq;
        public string Note { get; } = note;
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
            new("一行琉璃", "3110056073", "きみと見た夢は 必ず持ってくよ"),
            new("柚旅时光机", "3038750689", "生活总是充满了遗憾"),
            new("Soukutty", "1661614281", "(˙꒫˙`)")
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

    private CancellationTokenSource? _toastCts;

    /// <summary>点测试员胶囊：弹一条他们各自的那句话，几秒后自己收走。</summary>
    private async void OnTesterClicked(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: TesterCreditItem tester } || string.IsNullOrWhiteSpace(tester.Note)) return;
        e.Handled = true;

        _toastCts?.Cancel();
        _toastCts?.Dispose();
        _toastCts = new CancellationTokenSource();
        var token = _toastCts.Token;

        ToastText.Text = tester.Note;
        Toast.Visibility = Visibility.Visible;
        Toast.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)) { EasingFunction = EaseOut });
        ToastSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(180)) { EasingFunction = EaseOut });

        try
        {
            await Task.Delay(2800, token);
            var fadeOut = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(220)) { EasingFunction = EaseOut };
            fadeOut.Completed += (_, _) =>
            {
                if (!token.IsCancellationRequested) Toast.Visibility = Visibility.Collapsed;
            };
            Toast.BeginAnimation(OpacityProperty, fadeOut);
            ToastSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, 8, TimeSpan.FromMilliseconds(220)) { EasingFunction = EaseOut });
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void OpenKeyMemorialClicked(object sender, RoutedEventArgs e) =>
        Shell.OpenUrl("https://key.richardliuda.top/wish");

    private void OpenPluginChipClicked(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string url } && !string.IsNullOrWhiteSpace(url))
            Shell.OpenUrl(url);
    }

    private void CloseClicked(object sender, RoutedEventArgs e) => Close();
}
