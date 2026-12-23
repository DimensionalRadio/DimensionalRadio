using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DimensionalRadio.App.ViewModels;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Models;
using DimensionalRadio.Core.Wallpaper;
using DimensionalRadio.Plugins;

namespace DimensionalRadio.App.Views;

/// <summary>从壁纸中心选场景素材：本地已有的直接列，仓库里没下过的也在列表里，选完先下载再用。</summary>
public partial class WallpaperPickerWindow : Window
{
    private readonly WallpaperCenterViewModel _center;
    private readonly List<VideoItemVm> _localItems;
    private readonly List<WallpaperPickerItem> _allItems = [];
    private readonly ObservableCollection<WallpaperPickerItem> _filtered = [];
    private readonly List<WallpaperPickerItem> _coverActive = [];
    private readonly VideoMetadataViewportLoader _metadataLoader;
    private CancellationTokenSource? _downloadCts;
    private bool _isDownloading;
    private bool _loadingOnline;
    private bool _rangeScheduled;
    private bool _closed;

    public string? SelectedPath { get; private set; }
    public SceneResourceType SelectedType { get; private set; } = SceneResourceType.Video;

    public WallpaperPickerWindow(RadioRuntime runtime, PluginHost host, WallpaperCenterViewModel center)
    {
        InitializeComponent();
        _center = center;
        _metadataLoader = new VideoMetadataViewportLoader(Dispatcher);
        _localItems = VideoDirectoryScanner.Scan(runtime, host.Loaded.OfType<IVideoPanelPlugin>().ToList(), includeWeb: true);
        foreach (var local in _localItems) _allItems.Add(new WallpaperPickerItem(local));
        ItemsList.ItemsSource = _filtered;

        Loaded += async (_, _) =>
        {
            ApplyFilter();
            await LoadOnlineAsync();
        };
        Closed += (_, _) =>
        {
            _closed = true;
            _downloadCts?.Cancel();
            _metadataLoader.Dispose();
            ReleaseCovers();
            foreach (var item in _allItems) item.Detach();
        };
    }

    /// <summary>把仓库里的在线壁纸并进列表：下过的对上本地文件合成一行，没下过的标成未下载。</summary>
    private async Task LoadOnlineAsync()
    {
        _loadingOnline = true;
        EmptyText.Visibility = Visibility.Collapsed;
        SetStatus("正在加载在线壁纸…");
        IReadOnlyList<WallpaperCard> cards;
        try
        {
            cards = await _center.GetOnlineCardsAsync();
        }
        catch (Exception exception)
        {
            RadioLog.Warn("选壁纸弹窗拉在线清单失败", exception);
            _loadingOnline = false;
            if (!_closed)
            {
                EmptyText.Visibility = _filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                SetStatus("在线壁纸加载失败，当前只显示本地壁纸");
            }
            return;
        }

        _loadingOnline = false;
        if (_closed) return;

        MergeOnlineCards(cards);
        SetStatus(_center.OnlineLoaded ? string.Empty : "在线壁纸加载失败，当前只显示本地壁纸");
    }

    private void MergeOnlineCards(IReadOnlyList<WallpaperCard> cards)
    {
        var localByPath = new Dictionary<string, VideoItemVm>(StringComparer.OrdinalIgnoreCase);
        var localByWebRoot = new Dictionary<string, VideoItemVm>(StringComparer.OrdinalIgnoreCase);
        foreach (var local in _localItems)
        {
            try { localByPath[Path.GetFullPath(local.FullPath)] = local; }
            catch { /* 坏路径就当没扫到 */ }

            if (local.IsWeb && WeWebProject.TryLoad(local.FullPath) is { } project)
                localByWebRoot[project.RootDirectory] = local;
        }

        var selected = ItemsList.SelectedItem as WallpaperPickerItem;
        var selectedCard = selected?.Card;
        var selectedPath = selected?.FullPath;

        var claimed = new HashSet<VideoItemVm>();
        var merged = new List<WallpaperPickerItem>(cards.Count + _localItems.Count);
        foreach (var card in cards)
        {
            VideoItemVm? local = null;
            if (card.HasLocalFile && !string.IsNullOrWhiteSpace(card.LocalPath))
            {
                try
                {
                    var fullPath = Path.GetFullPath(card.LocalPath);
                    if (!localByPath.TryGetValue(fullPath, out local) && localByWebRoot.Count > 0)
                    {
                        var root = WeWebProject.TryLoad(fullPath)?.RootDirectory;
                        if (root is not null) localByWebRoot.TryGetValue(root, out local);
                    }
                }
                catch
                {
                    local = null;
                }
            }

            if (local is not null) claimed.Add(local);
            merged.Add(new WallpaperPickerItem(card, local));
        }

        foreach (var local in _localItems)
        {
            if (!claimed.Contains(local)) merged.Add(new WallpaperPickerItem(local));
        }

        foreach (var old in _allItems) old.Detach();
        _allItems.Clear();
        _allItems.AddRange(merged);
        ApplyFilter();

        var restore = selectedCard is not null
            ? _filtered.FirstOrDefault(item => ReferenceEquals(item.Card, selectedCard))
            : selectedPath is { Length: > 0 }
                ? _filtered.FirstOrDefault(item => string.Equals(item.FullPath, selectedPath, StringComparison.OrdinalIgnoreCase))
                : null;
        if (restore is not null) ItemsList.SelectedItem = restore;
    }

    private void ApplyFilter()
    {
        if (!IsLoaded) return;
        _metadataLoader.Reset();
        ReleaseCovers();
        _filtered.Clear();

        var keyword = SearchBox.Text.Trim();
        var kindFilter = FilterVideo.IsChecked == true ? SceneResourceType.Video
            : FilterWeb.IsChecked == true ? SceneResourceType.Web
            : FilterImage.IsChecked == true ? SceneResourceType.Image
            : (SceneResourceType?)null;

        foreach (var item in _allItems)
        {
            if (kindFilter is { } kind && item.ResourceType != kind) continue;
            if (keyword.Length > 0 &&
                !item.Title.Contains(keyword, StringComparison.OrdinalIgnoreCase) &&
                !item.SearchText.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            _filtered.Add(item);
        }

        EmptyText.Visibility = _filtered.Count == 0 && !_loadingOnline ? Visibility.Visible : Visibility.Collapsed;
        CountText.Text = $"共 {_filtered.Count} 项";
        UpdateConfirmState();
        ScheduleVisibleRangeUpdate();
    }

    private void UpdateConfirmState()
    {
        if (_isDownloading) return;
        var item = ItemsList.SelectedItem as WallpaperPickerItem;
        ConfirmButton.IsEnabled = item is not null;
        ConfirmButton.Content = item?.NeedDownload == true ? "下载并使用" : "选用此壁纸";
    }

    private void SetStatus(string text)
    {
        StatusText.Text = text;
        StatusText.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ScheduleVisibleRangeUpdate()
    {
        if (_rangeScheduled || _filtered.Count == 0) return;
        _rangeScheduled = true;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _rangeScheduled = false;
            if (_closed) return;
            var first = 0;
            var last = Math.Min(_filtered.Count - 1, 24);
            if (FindScrollViewer(ItemsList) is { } sv && sv.ViewportHeight > 0)
            {
                const double itemHeight = 102;
                first = Math.Max(0, (int)Math.Floor(sv.VerticalOffset / itemHeight) - 2);
                last = Math.Min(_filtered.Count - 1, (int)Math.Ceiling((sv.VerticalOffset + sv.ViewportHeight) / itemHeight) + 3);
            }
            UpdateVisibleItems(first, last);
        }), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void UpdateVisibleItems(int first, int last)
    {
        // 本地文件的缩略图和分辨率走视频元数据加载器，在线未下载的拉封面。
        var visibleLocal = new List<VideoItemVm>();
        var nextCovers = new List<WallpaperPickerItem>();
        for (var i = first; i <= last && i < _filtered.Count; i++)
        {
            if (i < 0) continue;
            var item = _filtered[i];
            if (item.Local is { } local) visibleLocal.Add(local);
            if (item.NeedDownload && item.Card is { } card)
            {
                nextCovers.Add(item);
                if (item.Thumbnail is null && !item.CoverLoading && !item.CoverAttempted)
                    StartCoverLoad(item, card);
            }
        }

        _metadataLoader.UpdateVisibleRange(visibleLocal, 0, visibleLocal.Count - 1);

        foreach (var item in _coverActive)
        {
            if (!nextCovers.Contains(item)) ReleaseCover(item);
        }
        _coverActive.Clear();
        _coverActive.AddRange(nextCovers);
    }

    private void StartCoverLoad(WallpaperPickerItem item, WallpaperCard card)
    {
        item.CoverGeneration++;
        var cts = new CancellationTokenSource();
        item.CoverCts = cts;
        item.CoverLoading = true;
        item.CoverAttempted = true;
        _ = LoadCoverAsync(item, card.Entry.Cover, item.CoverGeneration, cts);
    }

    private async Task LoadCoverAsync(WallpaperPickerItem item, string cover, int generation, CancellationTokenSource cts)
    {
        var token = cts.Token;
        try
        {
            var image = await WallpaperCoverLoader.LoadAsync(cover, token);
            if (image is null || token.IsCancellationRequested || item.CoverGeneration != generation) return;
            if (!Dispatcher.HasShutdownStarted) item.SetCover(image);
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            // 单张封面拉不到就空着
        }
        finally
        {
            if (ReferenceEquals(item.CoverCts, cts))
            {
                item.CoverCts = null;
                item.CoverLoading = false;
            }
            cts.Dispose();
        }
    }

    private void ReleaseCovers()
    {
        foreach (var item in _coverActive) ReleaseCover(item);
        _coverActive.Clear();
    }

    private static void ReleaseCover(WallpaperPickerItem item)
    {
        item.CoverGeneration++;
        var cts = item.CoverCts;
        item.CoverCts = null;
        item.CoverLoading = false;
        item.CoverAttempted = false;
        if (cts is not null)
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        item.SetCover(null);
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        if (root is ScrollViewer sv) return sv;
        var count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var found = FindScrollViewer(System.Windows.Media.VisualTreeHelper.GetChild(root, i));
            if (found is not null) return found;
        }
        return null;
    }

    private async Task ConfirmSelectionAsync()
    {
        if (_isDownloading || ItemsList.SelectedItem is not WallpaperPickerItem item) return;

        if (!item.NeedDownload)
        {
            if (!item.HasLocalFile || string.IsNullOrWhiteSpace(item.FullPath)) return;
            SelectedPath = item.FullPath;
            SelectedType = item.ResourceType;
            DialogResult = true;
            Close();
            return;
        }

        if (item.Card is { } card) await DownloadAndConfirmAsync(item, card);
    }

    private async Task DownloadAndConfirmAsync(WallpaperPickerItem item, WallpaperCard card)
    {
        _downloadCts?.Cancel();
        _downloadCts?.Dispose();
        _downloadCts = new CancellationTokenSource();
        var token = _downloadCts.Token;

        _isDownloading = true;
        ItemsList.IsEnabled = false;
        ConfirmButton.IsEnabled = false;
        ConfirmButton.Content = "准备中…";
        SetStatus($"正在下载「{item.Title}」…");

        var progress = new Progress<double>(value =>
        {
            if (_closed || !_isDownloading) return;
            ConfirmButton.Content = $"下载中 {value * 100:0}%";
        });

        var path = await _center.DownloadCardAsync(card, progress, token);
        if (_closed) return;

        _isDownloading = false;
        ItemsList.IsEnabled = true;

        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
        {
            SelectedPath = path;
            SelectedType = item.ResourceType;
            DialogResult = true;
            Close();
            return;
        }

        var reason = token.IsCancellationRequested ? "已取消" : _center.StatusText;
        SetStatus(string.IsNullOrWhiteSpace(reason) ? "下载失败" : reason);
        UpdateConfirmState();
    }

    private void OnHeaderDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    private void OnFilterChanged(object sender, RoutedEventArgs e) => ApplyFilter();

    private void OnListScrollChanged(object sender, ScrollChangedEventArgs e) => ScheduleVisibleRangeUpdate();

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateConfirmState();

    private async void OnItemDoubleClick(object sender, MouseButtonEventArgs e) => await ConfirmSelectionAsync();

    private async void OnConfirmClick(object sender, RoutedEventArgs e) => await ConfirmSelectionAsync();

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}