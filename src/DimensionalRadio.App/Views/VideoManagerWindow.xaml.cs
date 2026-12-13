using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using DimensionalRadio.App.ViewModels;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Storage;
using DimensionalRadio.Core.Wallpaper;
using DimensionalRadio.Plugins;

namespace DimensionalRadio.App.Views;

public sealed partial class VideoItemVm : ObservableObject
{
    public VideoItemVm(string fullPath, long bytes, DateTime modifiedLocal,
        IReadOnlyList<string> boundScenes, int? firstSceneId, bool canRedownload)
    {
        FullPath = fullPath;
        FileName = Path.GetFileName(fullPath);
        _bytes = bytes;
        ModifiedLocal = modifiedLocal;
        BoundScenes = boundScenes;
        FirstSceneId = firstSceneId;
        CanRedownload = canRedownload;
        IsBound = boundScenes.Count > 0;
        BindingText = IsBound ? $"已绑定：{string.Join("、", boundScenes)}" : "未绑定场景";
        BadgeBackground = IsBound
            ? FreezeBrush("#2638BDF8")
            : FreezeBrush("#1FFFFFFF");
        BadgeForeground = IsBound
            ? FreezeBrush("#7DD3FC")
            : FreezeBrush("#A1A1AA");
    }

    public string FullPath { get; }
    public string FileName { get; }
    public DateTime ModifiedLocal { get; }
    public IReadOnlyList<string> BoundScenes { get; }
    public int? FirstSceneId { get; }
    public bool CanRedownload { get; }
    public bool IsBound { get; }
    public string BindingText { get; }
    public Brush BadgeBackground { get; }
    public Brush BadgeForeground { get; }

    [ObservableProperty] private long _bytes;
    [ObservableProperty] private string _resolution = string.Empty;
    [ObservableProperty] private ImageSource? _thumbnail;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _actionStatus = string.Empty;
    [ObservableProperty] private bool _isDesktop;

    public string SizeText => StorageCategoryVm.FormatBytes(Bytes);
    public string MetaText => string.IsNullOrEmpty(Resolution)
        ? $"· {ModifiedLocal:yyyy-MM-dd HH:mm}"
        : $"· {Resolution} · {ModifiedLocal:yyyy-MM-dd HH:mm}";
    public bool CanOperate => !IsBusy;
    public bool HasActionStatus => !string.IsNullOrWhiteSpace(ActionStatus);
    public string DesktopText => IsDesktop ? "退出桌面" : "设为桌面";

    partial void OnBytesChanged(long value) => OnPropertyChanged(nameof(SizeText));
    partial void OnResolutionChanged(string value) => OnPropertyChanged(nameof(MetaText));
    partial void OnIsBusyChanged(bool value) => OnPropertyChanged(nameof(CanOperate));
    partial void OnActionStatusChanged(string value) => OnPropertyChanged(nameof(HasActionStatus));
    partial void OnIsDesktopChanged(bool value) => OnPropertyChanged(nameof(DesktopText));

    private static Brush FreezeBrush(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }
}

public partial class VideoManagerWindow : Window
{
    private readonly RadioRuntime _runtime;
    private readonly PluginHost _host;
    private readonly ObservableCollection<VideoItemVm> _items = [];
    private readonly CancellationTokenSource _cts = new();

    public bool HasChanges { get; private set; }

    public VideoManagerWindow(RadioRuntime runtime, PluginHost host)
    {
        _runtime = runtime;
        _host = host;
        InitializeComponent();
        VideoList.ItemsSource = _items;
        Loaded += async (_, _) => await ReloadAsync();
        Closed += (_, _) => _cts.Cancel();
    }

    private void CloseClicked(object sender, RoutedEventArgs e) => Close();

    private void OpenDirectoryClicked(object sender, RoutedEventArgs e)
    {
        var dir = _runtime.Settings.VideoDirectory;
        try
        {
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch (Exception exception)
        {
            RadioLog.Warn($"打不开视频目录：{dir}", exception);
        }
    }

    private async void CleanUnusedClicked(object sender, RoutedEventArgs e)
    {
        var unused = _items.Where(item => !item.IsBound && !item.IsBusy).ToList();
        if (unused.Count == 0) return;

        var totalText = StorageCategoryVm.FormatBytes(unused.Sum(x => x.Bytes));
        var confirmed = ConfirmWindow.Show(this, "清理未绑定视频",
            $"确定删除 {unused.Count} 个未绑定场景的视频（共 {totalText}）？此操作不可撤销。",
            "确认清理");
        if (!confirmed) return;

        CleanUnusedButton.IsEnabled = false;
        var deleted = await Task.Run(() => DownloadSweeper.Clean(
            _runtime.Settings.VideoDirectory,
            _runtime.Library.BoundResourcePaths(),
            _runtime.Library.ReadResourceUsage(),
            TimeSpan.Zero,
            _runtime.Settings.DefaultScenePath));

        if (deleted > 0)
        {
            HasChanges = true;
            ShowBanner($"已清理 {deleted} 个未绑定视频");
        }
        else
        {
            ShowBanner("没有可删除的未绑定视频（可能正被占用）");
        }

        await ReloadAsync();
    }

    private void PreviewClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: VideoItemVm item } || item.IsBusy) return;

        if (!MpvLibrary.IsAvailable())
        {
            ShowBanner("视频引擎未安装，无法预览（请先在扩展中心安装 libmpv）");
            return;
        }

        if (!File.Exists(item.FullPath))
        {
            ShowBanner("视频文件不存在");
            return;
        }

        var preview = new VideoPreviewWindow(item.FullPath, item.Resolution, _runtime) { Owner = this };
        preview.ShowDialog();
    }

    private void CompressClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: VideoItemVm item } button || item.IsBusy) return;

        var menu = new ContextMenu();
        menu.Items.Add(MakeMenuItem("重下为 1080P", () => _ = RedownloadAsync(item, "1080P")));
        menu.Items.Add(MakeMenuItem("重下为 720P", () => _ = RedownloadAsync(item, "720P")));
        menu.Items.Add(MakeMenuItem("重下为 480P", () => _ = RedownloadAsync(item, "480P")));
        menu.Items.Add(MakeMenuItem("重下为 360P", () => _ = RedownloadAsync(item, "360P")));
        menu.PlacementTarget = button;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    /// <summary>交由已加载的视频源插件（如 B 站）按更低清晰度重新下载并覆盖本地文件。</summary>
    private async Task RedownloadAsync(VideoItemVm item, string quality)
    {
        var providers = _host.Loaded.OfType<IVideoPanelPlugin>().ToList();
        if (providers.Count == 0)
        {
            ShowBanner("未加载视频源插件，请先在扩展中心安装哔哩哔哩视频源");
            return;
        }

        item.IsBusy = true;
        item.ActionStatus = $"正在获取 {quality} 视频流…";
        var originalBytes = item.Bytes;

        try
        {
            var progress = new Progress<double>(ratio =>
            {
                var pct = (int)Math.Round(Math.Clamp(ratio, 0, 1) * 100);
                item.ActionStatus = $"正在下载 {quality}… {pct}%";
            });

            DownloadedVideo? result = null;
            foreach (var provider in providers)
            {
                result = await provider.RedownloadQualityAsync(item.FullPath, quality, progress, _cts.Token);
                if (result is not null) break;
            }

            if (result is null)
            {
                item.ActionStatus = "仅支持从视频源（如 B 站）下载的视频重新选择清晰度";
                return;
            }

            var newBytes = File.Exists(item.FullPath) ? new FileInfo(item.FullPath).Length : originalBytes;
            item.Bytes = newBytes;
            var newRes = await RunOnStaAsync(() => ShellVideoInfo.TryGetResolution(item.FullPath));
            if (!string.IsNullOrEmpty(newRes)) item.Resolution = newRes;
            HasChanges = true;
            item.ActionStatus = $"已切换为 {result.Quality}：{StorageCategoryVm.FormatBytes(originalBytes)} → {StorageCategoryVm.FormatBytes(newBytes)}";
            UpdateSummary();
        }
        catch (OperationCanceledException)
        {
            item.ActionStatus = "已取消";
        }
        catch (PluginException exception)
        {
            item.ActionStatus = exception.Message;
        }
        catch (Exception exception)
        {
            RadioLog.Warn($"重下低清晰度失败：{item.FileName}", exception);
            item.ActionStatus = $"重下失败：{exception.Message}";
        }
        finally
        {
            item.IsBusy = false;
        }
    }

    private void DeleteClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: VideoItemVm item } || item.IsBusy) return;

        var message = item.IsBound
            ? $"「{item.FileName}」（{item.SizeText}）已绑定到：{string.Join("、", item.BoundScenes)}。\n删除后对应场景壁纸将失效，确定删除吗？"
            : $"确定删除「{item.FileName}」（{item.SizeText}）？此操作不可撤销。";

        if (!ConfirmWindow.Show(this, "删除视频", message, "确认删除")) return;

        try
        {
            File.Delete(item.FullPath);
            _items.Remove(item);
            HasChanges = true;
            UpdateSummary();
            ShowBanner($"已删除「{item.FileName}」");
        }
        catch (Exception exception)
        {
            item.ActionStatus = $"删除失败：{exception.Message}";
        }
    }

    private async Task ReloadAsync()
    {
        var list = await Task.Run(ScanVideos);
        _items.Clear();
        foreach (var item in list) _items.Add(item);

        UpdateSummary();

        // 在后台 STA 线程逐条拉取 Windows 资源管理器原生缩略图与视频分辨率，不阻塞 UI。
        VideoDirectoryScanner.LoadMetadata(list, Dispatcher, _cts.Token);
    }

    private List<VideoItemVm> ScanVideos() =>
        VideoDirectoryScanner.Scan(_runtime, _host.Loaded.OfType<IVideoPanelPlugin>().ToList());

    private static Task<T> RunOnStaAsync<T>(Func<T> func)
    {
        var tcs = new TaskCompletionSource<T>();
        var thread = new Thread(() =>
        {
            try { tcs.SetResult(func()); }
            catch (Exception ex) { tcs.SetException(ex); }
        })
        {
            IsBackground = true
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }

    private void UpdateSummary()
    {
        var total = _items.Sum(x => x.Bytes);
        var unused = _items.Where(x => !x.IsBound).ToList();
        var unusedBytes = unused.Sum(x => x.Bytes);

        SummaryText.Text = _items.Count == 0
            ? "下载目录为空"
            : unused.Count > 0
                ? $"共 {_items.Count} 个视频 · 总占用 {StorageCategoryVm.FormatBytes(total)} · 未绑定 {unused.Count} 个（{StorageCategoryVm.FormatBytes(unusedBytes)}）"
                : $"共 {_items.Count} 个视频 · 总占用 {StorageCategoryVm.FormatBytes(total)} · 均已绑定场景";

        CleanUnusedButton.IsEnabled = unused.Count > 0;
        EmptyHint.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowBanner(string text)
    {
        StatusBanner.Text = text;
        StatusBanner.Visibility = Visibility.Visible;
    }

    private static MenuItem MakeMenuItem(string header, Action click)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => click();
        return item;
    }
}
