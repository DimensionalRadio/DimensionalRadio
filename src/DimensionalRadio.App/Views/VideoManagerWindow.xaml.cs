using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using DimensionalRadio.App.ViewModels;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Models;
using DimensionalRadio.Core.Storage;
using DimensionalRadio.Core.Wallpaper;
using DimensionalRadio.Plugins;

namespace DimensionalRadio.App.Views;

public sealed partial class VideoItemVm : ObservableObject
{
    private CancellationTokenSource? _redownloadCts;

    /// <summary>视口加载器用：离屏或刷新时递增，旧任务的结果按代号丢弃。</summary>
    internal int MetadataGeneration;
    internal bool MetadataLoading;
    internal bool MetadataAttempted;

    public VideoItemVm(string fullPath, long bytes, DateTime modifiedLocal,
        IReadOnlyList<string> boundScenes, int? firstSceneId, bool canRedownload,
        string? displayName = null, SceneResourceType resourceType = SceneResourceType.Video,
        WeWebProject? webProject = null, bool canDelete = true, bool isInVideoDirectory = true,
        bool isWallpaperEngineCopy = false, DrVidPackageInfo? drVidInfo = null)
    {
        FullPath = fullPath;
        ResourceType = resourceType;
        FileName = !string.IsNullOrWhiteSpace(displayName)
            ? displayName
            : resourceType == SceneResourceType.Web && webProject is not null &&
              string.Equals(Path.GetFileName(fullPath), "project.json", StringComparison.OrdinalIgnoreCase)
                ? Path.GetFileName(webProject.RootDirectory)
                : Path.GetFileName(fullPath);
        _bytes = bytes;
        ModifiedLocal = modifiedLocal;
        BoundScenes = boundScenes;
        FirstSceneId = firstSceneId;
        CanRedownload = canRedownload;
        WebAuthor = webProject?.Author ?? drVidInfo?.Author ?? string.Empty;
        WebVersion = webProject?.Version ?? drVidInfo?.Version ?? string.Empty;
        WebWorkshopId = webProject?.WorkshopId ?? string.Empty;
        WebDescription = webProject?.Description ?? string.Empty;
        PreviewPath = webProject?.PreviewFullPath;
        HasWallpaperSettings = webProject?.HasEditableProperties == true;
        CanExportDrweb = resourceType == SceneResourceType.Web && webProject is not null;
        CanDelete = canDelete;
        IsInVideoDirectory = isInVideoDirectory;
        IsWallpaperEngineCopy = isWallpaperEngineCopy;
        IsExclusive = DrVidPackager.IsDrVidFile(fullPath);
        IsAiGenerated = drVidInfo?.AiGenerated == true;
        DrVidFpsText = drVidInfo is { Fps: > 0 } ? $"{drVidInfo.Fps:0.#} fps" : string.Empty;
        if (resourceType != SceneResourceType.Web)
            _recordedQuality = VideoQualityIndex.TryGet(fullPath, bytes) ?? string.Empty;
        if (drVidInfo is not null)
        {
            if (drVidInfo.Width > 0 && drVidInfo.Height > 0)
                _resolution = $"{drVidInfo.Width}×{drVidInfo.Height}";
            if (drVidInfo.DurationSeconds > 0)
            {
                var span = TimeSpan.FromSeconds(drVidInfo.DurationSeconds);
                _duration = span.TotalHours >= 1 ? span.ToString(@"h\:mm\:ss") : span.ToString(@"mm\:ss");
            }
        }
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
    public SceneResourceType ResourceType { get; }
    public bool IsWeb => ResourceType == SceneResourceType.Web;
    public bool CanPreview => true;
    public bool CanDelete { get; }
    public bool IsInVideoDirectory { get; }
    public bool IsWallpaperEngineCopy { get; }
    public bool IsExclusive { get; }
    public bool IsAiGenerated { get; }
    public string DrVidFpsText { get; }
    public bool ShowKindBadge => IsWeb;
    public string FileName { get; }
    public DateTime ModifiedLocal { get; }
    public IReadOnlyList<string> BoundScenes { get; }
    public int? FirstSceneId { get; }
    public bool CanRedownload { get; }
    public bool IsBound { get; }
    public string BindingText { get; }
    public Brush BadgeBackground { get; }
    public Brush BadgeForeground { get; }
    public string WebAuthor { get; }
    public string WebVersion { get; }
    public string WebWorkshopId { get; }
    public string WebDescription { get; }
    public string? PreviewPath { get; }
    public bool HasWallpaperSettings { get; }
    public bool CanExportDrweb { get; }
    public string KindText => IsWeb ? "网页" : ResourceType == SceneResourceType.Image ? "图片" : "视频";

    /// <summary>网页壁纸的副标题：有作者显示作者，没有作者就退到工坊编号。</summary>
    public string WebMetaText
    {
        get
        {
            if (!IsWeb) return string.Empty;
            var parts = new List<string>(2);
            if (!string.IsNullOrWhiteSpace(WebAuthor)) parts.Add(WebAuthor);
            else if (!string.IsNullOrWhiteSpace(WebWorkshopId)) parts.Add($"工坊 {WebWorkshopId}");
            if (!string.IsNullOrWhiteSpace(WebVersion))
            {
                var version = WebVersion.Trim();
                parts.Add(version.StartsWith('v') || version.StartsWith('V') ? version : $"v{version}");
            }
            return parts.Count == 0 ? "本地网页" : string.Join(" · ", parts);
        }
    }

    /// <summary>卡片左下角那一行：视频显示大小和分辨率，网页显示作者与版本。</summary>
    public string CardMetaText => IsWeb
        ? WebMetaText
        : string.IsNullOrEmpty(DisplayQuality) ? SizeText : $"{SizeText} · {DisplayQuality}";

    [ObservableProperty] private long _bytes;
    [ObservableProperty] private string _resolution = string.Empty;
    [ObservableProperty] private string _recordedQuality = string.Empty;
    [ObservableProperty] private string _streamSpecText = string.Empty;
    [ObservableProperty] private string _duration = string.Empty;
    [ObservableProperty] private ImageSource? _thumbnail;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private double _redownloadProgress;
    [ObservableProperty] private string _actionStatus = string.Empty;
    [ObservableProperty] private bool _isDesktop;

    public string DisplayQuality => !string.IsNullOrEmpty(RecordedQuality) ? RecordedQuality : Resolution;
    public string SizeText => StorageCategoryVm.FormatBytes(Bytes);
    public bool HasDuration => !string.IsNullOrWhiteSpace(Duration);
    public bool HasResolution => !string.IsNullOrWhiteSpace(DisplayQuality);
    public string MetaText
    {
        get
        {
            var parts = new List<string>(3);
            if (!string.IsNullOrEmpty(DisplayQuality)) parts.Add(DisplayQuality);
            if (!string.IsNullOrEmpty(StreamSpecText)) parts.Add(StreamSpecText);
            parts.Add($"{ModifiedLocal:yyyy-MM-dd HH:mm}");
            return $"· {string.Join(" · ", parts)}";
        }
    }
    public bool CanOperate => !IsBusy;
    public bool HasActionStatus => !string.IsNullOrWhiteSpace(ActionStatus);
    public string DesktopText => IsDesktop ? "退出桌面" : "设为桌面";

    partial void OnBytesChanged(long value)
    {
        OnPropertyChanged(nameof(SizeText));
        OnPropertyChanged(nameof(CardMetaText));
    }

    partial void OnResolutionChanged(string value)
    {
        OnPropertyChanged(nameof(DisplayQuality));
        OnPropertyChanged(nameof(HasResolution));
        OnPropertyChanged(nameof(MetaText));
        OnPropertyChanged(nameof(CardMetaText));
    }

    partial void OnRecordedQualityChanged(string value)
    {
        OnPropertyChanged(nameof(DisplayQuality));
        OnPropertyChanged(nameof(HasResolution));
        OnPropertyChanged(nameof(MetaText));
        OnPropertyChanged(nameof(CardMetaText));
    }

    partial void OnStreamSpecTextChanged(string value)
    {
        OnPropertyChanged(nameof(MetaText));
    }

    partial void OnDurationChanged(string value)
    {
        OnPropertyChanged(nameof(HasDuration));
    }
    partial void OnIsBusyChanged(bool value) => OnPropertyChanged(nameof(CanOperate));
    partial void OnActionStatusChanged(string value) => OnPropertyChanged(nameof(HasActionStatus));
    partial void OnIsDesktopChanged(bool value) => OnPropertyChanged(nameof(DesktopText));

    public CancellationTokenSource? ActiveRedownload => _redownloadCts;

    public void BeginRedownload(CancellationTokenSource cts, string quality)
    {
        _redownloadCts = cts;
        RedownloadProgress = 0;
        IsBusy = true;
        ActionStatus = $"正在获取 {quality} 视频流…";
    }

    public void ReportRedownloadProgress(double ratio, string quality)
    {
        var clamped = Math.Clamp(ratio, 0, 1);
        RedownloadProgress = clamped * 100;
        var pct = (int)Math.Round(clamped * 100);
        ActionStatus = pct >= 98 ? $"正在封装 {quality}…" : $"正在下载 {quality}… {pct}%";
    }

    public void CancelRedownload()
    {
        try { _redownloadCts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    public void EndRedownload(CancellationTokenSource cts)
    {
        if (!ReferenceEquals(_redownloadCts, cts)) return;
        _redownloadCts = null;
        cts.Dispose();
        RedownloadProgress = 0;
        IsBusy = false;
    }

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
    private readonly VideoMetadataViewportLoader _metadataLoader;
    private readonly CancellationTokenSource _cts = new();
    private readonly HashSet<CancellationTokenSource> _activeRedownloads = [];
    private readonly Dictionary<string, IReadOnlyList<string>> _qualityCache = new(StringComparer.OrdinalIgnoreCase);
    private bool _rangeScheduled;
    private ScrollViewer? _videoScroll;

    public bool HasChanges { get; private set; }

    public VideoManagerWindow(RadioRuntime runtime, PluginHost host)
    {
        _runtime = runtime;
        _host = host;
        InitializeComponent();
        _metadataLoader = new VideoMetadataViewportLoader(Dispatcher);
        VideoList.ItemsSource = _items;
        // 滚动事件从列表内部的 ScrollViewer 冒泡上来。
        VideoList.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnVideoScrollChanged));
        _items.CollectionChanged += (_, _) => ScheduleVisibleRange();
        Loaded += async (_, _) => await ReloadAsync();
        Closed += (_, _) =>
        {
            _cts.Cancel();
            _metadataLoader.Dispose();
            foreach (var cts in _activeRedownloads.ToArray())
            {
                try { cts.Cancel(); } catch (ObjectDisposedException) { }
            }
        };
    }

    private void OnVideoScrollChanged(object sender, ScrollChangedEventArgs e) => UpdateVisibleRange();

    private void OnVideoScrollSizeChanged(object sender, SizeChangedEventArgs e) => UpdateVisibleRange();

    // 列表集合变了先等布局量好高度，否则算出来的可见区间还是旧尺寸。
    private void ScheduleVisibleRange()
    {
        if (_rangeScheduled) return;
        _rangeScheduled = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            _rangeScheduled = false;
            UpdateVisibleRange();
        }));
    }

    private void UpdateVisibleRange()
    {
        _videoScroll ??= FindScrollViewer(VideoList);
        if (_items.Count == 0 || _videoScroll is null || _videoScroll.ViewportHeight <= 0)
        {
            _metadataLoader.UpdateVisibleRange(_items, 0, -1);
            return;
        }

        var contentHeight = _videoScroll.ExtentHeight;
        if (contentHeight <= 0)
        {
            _metadataLoader.UpdateVisibleRange(_items, 0, -1);
            return;
        }

        var (first, last) = ViewportRange.Compute(_videoScroll, contentHeight, _items.Count, 1, overscanRows: 2);
        _metadataLoader.UpdateVisibleRange(_items, first, last);
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer viewer) return viewer;
            if (FindScrollViewer(child) is { } nested) return nested;
        }

        return null;
    }

    private void CloseClicked(object sender, RoutedEventArgs e) => Close();

    private void CancelRedownloadClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: VideoItemVm item } || !item.IsBusy) return;
        item.CancelRedownload();
        item.ActionStatus = "正在取消…";
    }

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
        var unused = _items.Where(item => !item.IsBound && !item.IsBusy && item.IsInVideoDirectory).ToList();
        if (unused.Count == 0) return;

        var totalText = StorageCategoryVm.FormatBytes(unused.Sum(x => x.Bytes));
        var confirmed = ConfirmWindow.Show(this, "清理未绑定壁纸",
            $"确定删除 {unused.Count} 个未绑定场景的本地壁纸（共 {totalText}）？此操作不可撤销。",
            "确认清理");
        if (!confirmed) return;

        CleanUnusedButton.IsEnabled = false;
        var deleted = await Task.Run(() => StorageAnalyzer.CleanUnusedWallpapers(_runtime));

        if (deleted.Count > 0)
        {
            HasChanges = true;
            ShowBanner($"已清理 {deleted.Count} 个未绑定壁纸");
        }
        else
        {
            ShowBanner("没有可删除的未绑定壁纸（可能正被占用）");
        }

        await ReloadAsync();
    }

    private void PreviewClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: VideoItemVm item } || item.IsBusy) return;

        PreviewLauncher.ShowLocal(
            this,
            _runtime,
            item.FullPath,
            item.ResourceType,
            title: item.FileName,
            qualityLabel: item.Resolution,
            modal: !item.IsWeb,
            onError: ShowBanner);
    }

    private static readonly string[] DefaultQualityChoices =
        ["4K", "1080P60", "1080P+", "1080P", "720P", "480P", "360P"];

    private async void ChangeQualityClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: VideoItemVm item } button || item.IsBusy) return;

        var provider = _host.Loaded
            .OfType<IVideoPanelPlugin>()
            .FirstOrDefault(p => p.CanRedownload(item.FullPath));
        if (provider is null)
        {
            ShowBanner("未加载对应的视频源插件，请先在扩展中心安装哔哩哔哩视频源");
            return;
        }

        var menu = new ContextMenu
        {
            PlacementTarget = button,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom
        };

        if (_qualityCache.TryGetValue(item.FullPath, out var cached) && cached.Count > 0)
        {
            PopulateQualityMenu(menu, item, cached);
            menu.IsOpen = true;
            return;
        }

        menu.Items.Add(new MenuItem { Header = "正在查询源视频可用清晰度…", IsEnabled = false });

        using var queryCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        queryCts.CancelAfter(TimeSpan.FromSeconds(8));
        var closed = false;
        menu.Closed += (_, _) =>
        {
            closed = true;
            try { queryCts.Cancel(); } catch (ObjectDisposedException) { }
        };
        menu.IsOpen = true;

        try
        {
            var available = await provider.GetAvailableQualitiesAsync(item.FullPath, queryCts.Token);
            if (available is { Count: > 0 })
                _qualityCache[item.FullPath] = available;
            if (closed) return;

            var choices = available ?? ResolveQualityChoices(item.FullPath);
            menu.Items.Clear();
            if (choices.Count == 0)
            {
                menu.Items.Add(new MenuItem { Header = "未查询到可用清晰度", IsEnabled = false });
                return;
            }

            PopulateQualityMenu(menu, item, choices);
        }
        catch (OperationCanceledException)
        {
            if (closed) return;
            menu.Items.Clear();
            menu.Items.Add(new MenuItem { Header = "查询清晰度超时，请稍后重试", IsEnabled = false });
        }
        catch (Exception ex)
        {
            RadioLog.Warn($"查询源视频可用清晰度失败：{item.FileName}", ex);
            if (closed) return;
            menu.Items.Clear();
            menu.Items.Add(new MenuItem { Header = "查询清晰度失败，请稍后重试", IsEnabled = false });
        }
    }

    private IReadOnlyList<string> ResolveQualityChoices(string localPath)
    {
        var provider = _host.Loaded
            .OfType<IVideoPanelPlugin>()
            .FirstOrDefault(p => p.CanRedownload(localPath));
        var choices = provider?.Settings
            .FirstOrDefault(s => string.Equals(s.Key, "quality", StringComparison.OrdinalIgnoreCase))
            ?.Choices;
        return choices is { Count: > 0 }
            ? choices.Reverse().ToArray()
            : DefaultQualityChoices;
    }

    /// <summary>交由已加载的视频源插件（如 B 站）按目标清晰度重新下载并覆盖本地文件。</summary>
    private async Task RedownloadAsync(VideoItemVm item, string quality)
    {
        if (item.IsBusy) return;

        var providers = _host.Loaded.OfType<IVideoPanelPlugin>().ToList();
        if (providers.Count == 0)
        {
            ShowBanner("未加载视频源插件，请先在扩展中心安装哔哩哔哩视频源");
            return;
        }

        // 每次重下用独立 CTS，取消这一行不会影响仍在加载缩略图/元数据的共享 _cts。
        var cts = new CancellationTokenSource();
        _activeRedownloads.Add(cts);
        item.BeginRedownload(cts, quality);
        var originalBytes = item.Bytes;

        try
        {
            var progress = new Progress<double>(ratio =>
            {
                if (cts.IsCancellationRequested || !ReferenceEquals(item.ActiveRedownload, cts)) return;
                item.ReportRedownloadProgress(ratio, quality);
            });

            DownloadedVideo? result = null;
            foreach (var provider in providers)
            {
                cts.Token.ThrowIfCancellationRequested();
                result = await provider.RedownloadQualityAsync(item.FullPath, quality, progress, cts.Token);
                if (result is not null) break;
            }

            if (result is null)
            {
                item.ActionStatus = "仅支持从视频源（如 B 站）下载的视频重新选择清晰度";
                return;
            }

            VideoQualityIndex.Record(result.Path, result.Quality);
            var newBytes = File.Exists(item.FullPath) ? new FileInfo(item.FullPath).Length : originalBytes;
            item.Bytes = newBytes;
            item.RecordedQuality = VideoQualityIndex.TryGet(item.FullPath, newBytes) ?? result.Quality;
            var details = await RunOnStaAsync(() => ShellVideoInfo.TryGetMediaDetails(item.FullPath));
            if (!string.IsNullOrEmpty(details.Resolution)) item.Resolution = details.Resolution;
            if (!string.IsNullOrEmpty(details.Duration)) item.Duration = details.Duration;
            item.StreamSpecText = ShellVideoInfo.FormatStreamSpec(details.Fps, details.BitrateBps);
            HasChanges = true;
            item.ActionStatus = $"已切换为 {result.Quality}：{StorageCategoryVm.FormatBytes(originalBytes)} → {StorageCategoryVm.FormatBytes(newBytes)}";
            UpdateSummary();
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            item.ActionStatus = "已取消";
        }
        catch (PluginException exception)
        {
            item.ActionStatus = exception.Message;
        }
        catch (OperationCanceledException)
        {
            item.ActionStatus = "已取消";
        }
        catch (Exception exception)
        {
            RadioLog.Warn($"切换清晰度失败：{item.FileName}", exception);
            item.ActionStatus = $"重下失败：{exception.Message}";
        }
        finally
        {
            _activeRedownloads.Remove(cts);
            item.EndRedownload(cts);
        }
    }

    private void DeleteClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: VideoItemVm item } || item.IsBusy || !item.CanDelete) return;

        if (item.IsWeb)
        {
            var webMessage = item.IsBound
                ? $"「{item.FileName}」（{item.SizeText}）已绑定到：{string.Join("、", item.BoundScenes)}。\n删除后对应场景壁纸将失效，确定删除吗？"
                : $"确定删除「{item.FileName}」（{item.SizeText}）？";
            webMessage += item.IsWallpaperEngineCopy
                ? "\n仅删除次元电台里的本地副本，不影响 Wallpaper Engine 原文件。"
                : item.IsBound ? string.Empty : "此操作不可撤销。";
            if (!ConfirmWindow.Show(this, "删除壁纸", webMessage, "确认删除")) return;

            try
            {
                WallpaperEngineLibrary.DeleteLocalWebWallpaper(item.FullPath, _runtime.Settings.VideoDirectory);
                _runtime.ForgetWebWallpaperData(item.FullPath);
                _items.Remove(item);
                HasChanges = true;
                UpdateSummary();
                ShowBanner($"已删除「{item.FileName}」");
            }
            catch (Exception exception)
            {
                item.ActionStatus = $"删除失败：{exception.Message}";
            }
            return;
        }

        var message = item.IsBound
            ? $"「{item.FileName}」（{item.SizeText}）已绑定到：{string.Join("、", item.BoundScenes)}。\n删除后对应场景壁纸将失效，确定删除吗？"
            : $"确定删除「{item.FileName}」（{item.SizeText}）？此操作不可撤销。";

        if (!ConfirmWindow.Show(this, "删除视频", message, "确认删除")) return;

        try
        {
            File.Delete(item.FullPath);
            WallpaperEngineLibrary.ForgetImportedPath(item.FullPath);
            _runtime.Library.DeleteVideoMemories([item.FullPath]);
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
        _metadataLoader.Reset();
        _items.Clear();
        foreach (var item in list) _items.Add(item);

        UpdateSummary();
        ScheduleVisibleRange();
    }

    private List<VideoItemVm> ScanVideos() =>
        VideoDirectoryScanner.Scan(_runtime, _host.Loaded.OfType<IVideoPanelPlugin>().ToList(), includeWeb: true);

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
        var videoCount = _items.Count(x => !x.IsWeb);
        var webCount = _items.Count - videoCount;
        var unused = _items.Where(x => !x.IsBound && x.IsInVideoDirectory).ToList();
        var unusedBytes = unused.Sum(x => x.Bytes);

        var countText = webCount > 0
            ? $"共 {_items.Count} 项（视频 {videoCount} · 网页 {webCount}）"
            : $"共 {_items.Count} 个视频";
        SummaryText.Text = _items.Count == 0
            ? "本地壁纸目录为空"
            : unused.Count > 0
                ? $"{countText} · 总占用 {StorageCategoryVm.FormatBytes(total)} · 未绑定 {unused.Count} 个（{StorageCategoryVm.FormatBytes(unusedBytes)}）"
                : $"{countText} · 总占用 {StorageCategoryVm.FormatBytes(total)} · 均在使用中";

        CleanUnusedButton.IsEnabled = unused.Any(x => !x.IsBusy);
        EmptyHint.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowBanner(string text)
    {
        StatusBanner.Text = text;
        StatusBanner.Visibility = Visibility.Visible;
    }

    private void PopulateQualityMenu(ContextMenu menu, VideoItemVm item, IReadOnlyList<string> choices)
    {
        foreach (var quality in choices)
        {
            var target = quality;
            var isCurrent = !string.IsNullOrEmpty(item.RecordedQuality) &&
                            string.Equals(item.RecordedQuality, target, StringComparison.OrdinalIgnoreCase);
            if (isCurrent)
            {
                menu.Items.Add(new MenuItem { Header = $"{target}（当前）", IsEnabled = false });
            }
            else
            {
                menu.Items.Add(MakeMenuItem($"重下为 {target}", () => _ = RedownloadAsync(item, target)));
            }
        }
    }

    private static MenuItem MakeMenuItem(string header, Action click)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => click();
        return item;
    }
}
