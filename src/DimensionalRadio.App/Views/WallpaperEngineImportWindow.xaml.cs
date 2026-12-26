using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using DimensionalRadio.App.ViewModels;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Wallpaper;

namespace DimensionalRadio.App.Views;

/// <summary>导入窗里的一行；缩略图等列表项滚到可见时再解，别一口气把所有封面读进内存。</summary>
public sealed partial class WeImportItem : ObservableObject
{
    private readonly Dispatcher _dispatcher;
    private bool _thumbnailRequested;
    private ImageSource? _thumbnail;
    // 离屏释放后递增，解码途中被释放的结果按代号丢弃。
    private int _thumbnailGeneration;

    public WeImportItem(WeDownloadedWallpaper model, bool isImported, Dispatcher dispatcher)
    {
        Model = model;
        _dispatcher = dispatcher;
        _isImported = isImported;
    }

    public WeDownloadedWallpaper Model { get; }
    public string Title => Model.Title;
    public string KindText => Model.Kind == WeWallpaperKind.Web ? "网页" : "视频";
    public string KindBadgeBackground => Model.Kind == WeWallpaperKind.Web ? "#2638BDF8" : "#26F59E0B";
    public string KindBadgeForeground => Model.Kind == WeWallpaperKind.Web ? "#7DD3FC" : "#FCD34D";

    public string MetaText
    {
        get
        {
            var parts = new List<string>(4)
            {
                StorageCategoryVm.FormatBytes(Model.SizeBytes),
                $"工坊 {Model.WorkshopId}"
            };
            if (!string.IsNullOrWhiteSpace(Model.Author)) parts.Add(Model.Author);
            if (Model.Tags.Count > 0) parts.Add(string.Join(" / ", Model.Tags.Take(3)));
            return string.Join(" · ", parts);
        }
    }

    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private bool _isImported;

    partial void OnIsImportedChanged(bool value)
    {
        if (value) IsSelected = false;
        OnPropertyChanged(nameof(CanSelect));
        OnPropertyChanged(nameof(ImportedVisibility));
    }

    public bool CanSelect => !IsImported;
    public Visibility ImportedVisibility => IsImported ? Visibility.Visible : Visibility.Collapsed;

    public ImageSource? Thumbnail
    {
        get
        {
            if (!_thumbnailRequested && !string.IsNullOrWhiteSpace(Model.PreviewPath))
            {
                _thumbnailRequested = true;
                var path = Model.PreviewPath;
                var generation = _thumbnailGeneration;
                _ = Task.Run(() =>
                {
                    try
                    {
                        var image = new BitmapImage();
                        image.BeginInit();
                        image.CacheOption = BitmapCacheOption.OnLoad;
                        image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                        image.DecodePixelWidth = 224;
                        image.UriSource = new Uri(path, UriKind.Absolute);
                        image.EndInit();
                        image.Freeze();
                        _dispatcher.BeginInvoke(new Action(() =>
                        {
                            if (generation != _thumbnailGeneration) return;
                            _thumbnail = image;
                            OnPropertyChanged(nameof(Thumbnail));
                        }));
                    }
                    catch
                    {
                        // 封面坏掉就留占位图标，不影响导入。
                    }
                });
            }
            return _thumbnail;
        }
    }

    /// <summary>行滚出可见范围时调用：放掉缩略图，滚回来再重新解码。</summary>
    public void ReleaseThumbnail()
    {
        _thumbnailGeneration++;
        _thumbnailRequested = false;
        if (_thumbnail is null) return;

        _thumbnail = null;
        OnPropertyChanged(nameof(Thumbnail));
    }
}

public partial class WallpaperEngineImportWindow : Window
{
    private enum WallpaperEngineFilter
    {
        All,
        Video,
        Web
    }

    private readonly RadioRuntime _runtime;
    private readonly string _destinationFolder;
    private readonly ObservableCollection<WeImportItem> _items = [];
    private readonly ICollectionView _view;
    private readonly CancellationTokenSource _scanCts = new();
    private CancellationTokenSource? _importCts;
    private WallpaperEngineFilter _filter = WallpaperEngineFilter.All;
    private int _totalCount;
    private int _videoCount;
    private int _webCount;
    private int _skippedCount;
    private bool _importing;
    private bool _bulkUpdating;
    private bool _loaded;
    private bool _scanCompleted;

    public WallpaperEngineImportWindow(RadioRuntime runtime, string destinationFolder)
    {
        InitializeComponent();
        _runtime = runtime;
        _destinationFolder = destinationFolder;
        _view = CollectionViewSource.GetDefaultView(_items);
        _view.Filter = MatchesFilter;
        ItemList.ItemsSource = _view;
        DestinationText.Text = $"复制到：{destinationFolder}";
        ItemList.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, _) => ScheduleThumbnailRelease()));
        ItemList.SizeChanged += (_, _) => ScheduleThumbnailRelease();
        Loaded += OnLoaded;
    }

    public int ImportedCount { get; private set; }
    public int FailedCount { get; private set; }
    public bool HasChanges => ImportedCount > 0;

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        _loaded = true;
        ShowCompatibilityNoticeOnce();
        await ScanAsync();
    }

    /// <summary>只在第一次打开导入窗时说明兼容范围，看完记下来不再打扰。</summary>
    private void ShowCompatibilityNoticeOnce()
    {
        if (_runtime.Settings.WeImportCompatibilityNoticeSeen) return;

        ConfirmWindow.Alert(this, "Wallpaper Engine 兼容性说明",
            "次元电台完全兼容 Wallpaper Engine 的视频壁纸，网页壁纸（通常带有时钟、鼠标交互等动态元素）为尽力兼容，暂不支持场景壁纸，部分交互或特效可能无法正常触发。如遇异常，欢迎到 GitHub 仓库反馈。",
            "我知道了");

        var updated = _runtime.Settings.Clone();
        updated.WeImportCompatibilityNoticeSeen = true;
        _runtime.UpdateSettings(updated);
    }

    private async Task ScanAsync()
    {
        SummaryText.Text = "正在查找 Wallpaper Engine 已下载壁纸…";
        try
        {
            var result = await Task.Run(() => WallpaperEngineLibrary.Discover(_scanCts.Token), _scanCts.Token);
            var importedIndex = WallpaperEngineLibrary.LoadImportIndex();

            foreach (var model in result.Items)
            {
                var item = new WeImportItem(model, importedIndex.ContainsKey(model.WorkshopId), Dispatcher);
                item.PropertyChanged += OnItemPropertyChanged;
                _items.Add(item);
            }

            _totalCount = result.Items.Count;
            _videoCount = result.Items.Count(item => item.Kind == WeWallpaperKind.Video);
            _webCount = _totalCount - _videoCount;
            _skippedCount = result.SkippedCount;

            if (_totalCount == 0)
            {
                FooterStatus.Text = "请确认 Wallpaper Engine 工坊壁纸已下载到本机 Steam 库";
            }

            _scanCompleted = true;
            UpdateUi();
            ScheduleThumbnailRelease();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            RadioLog.Warn("扫描 Wallpaper Engine 壁纸失败", exception);
            SummaryText.Text = $"扫描失败：{exception.Message}";
            FooterStatus.Text = "无法读取本机 Wallpaper Engine 壁纸";
        }
    }

    private bool MatchesFilter(object obj)
    {
        if (obj is not WeImportItem item) return false;

        var inCategory = _filter switch
        {
            WallpaperEngineFilter.Video => item.Model.Kind == WeWallpaperKind.Video,
            WallpaperEngineFilter.Web => item.Model.Kind == WeWallpaperKind.Web,
            _ => true
        };
        if (!inCategory) return false;

        var keyword = KeywordBox.Text.Trim();
        return keyword.Length == 0 ||
               item.Model.SearchText.Contains(keyword, StringComparison.OrdinalIgnoreCase);
    }

    private void OnKeywordChanged(object sender, TextChangedEventArgs e)
    {
        if (!_loaded) return;
        _view.Refresh();
        UpdateUi();
        ScheduleThumbnailRelease();
    }

    private void OnFilterChanged(object sender, RoutedEventArgs e)
    {
        if (!_loaded) return;
        _filter = FilterWeb.IsChecked == true
            ? WallpaperEngineFilter.Web
            : FilterVideo.IsChecked == true
                ? WallpaperEngineFilter.Video
                : WallpaperEngineFilter.All;
        _view.Refresh();
        UpdateUi();
        ScheduleThumbnailRelease();
    }

    private bool _thumbnailReleaseScheduled;

    // 等这一拍布局结束，容器回收完了再看哪些行还在屏幕上。
    private void ScheduleThumbnailRelease()
    {
        if (_thumbnailReleaseScheduled) return;
        _thumbnailReleaseScheduled = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            _thumbnailReleaseScheduled = false;
            ReleaseOffscreenThumbnails();
        }));
    }

    /// <summary>
    /// 列表本身是虚拟化的，只有可见行和缓存页里的行才有容器。
    /// 没有容器的行已经滚远了，放掉缩略图；还挂着容器就释放的话，绑定会立刻又把它读回来。
    /// </summary>
    private void ReleaseOffscreenThumbnails()
    {
        var generator = ItemList.ItemContainerGenerator;
        foreach (var item in _items)
        {
            if (generator.ContainerFromItem(item) is null) item.ReleaseThumbnail();
        }
    }

    private void OnItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_bulkUpdating) return;
        if (e.PropertyName is nameof(WeImportItem.IsSelected) or nameof(WeImportItem.IsImported))
            UpdateUi();
    }

    private string BuildSummary()
    {
        if (_totalCount == 0) return "没有找到可导入的 Wallpaper Engine 已下载壁纸";

        var importedCount = _items.Count(item => item.IsImported);
        var parts = new List<string>(4)
        {
            $"找到 {_totalCount} 个可导入壁纸（视频 {_videoCount} · 网页 {_webCount}）"
        };
        if (importedCount > 0) parts.Add($"已导入 {importedCount} 个");
        if (_skippedCount > 0) parts.Add($"跳过 {_skippedCount} 个不支持的项目");
        return string.Join(" · ", parts);
    }

    private void UpdateUi()
    {
        if (!_loaded || !_scanCompleted) return;

        var visible = _view.Cast<WeImportItem>().ToList();
        var summary = BuildSummary();
        SummaryText.Text = visible.Count == _items.Count
            ? summary
            : $"{summary} · 当前显示 {visible.Count} 个";

        var selectable = visible.Where(item => item.CanSelect).ToList();
        var allSelected = selectable.Count > 0 && selectable.All(item => item.IsSelected);
        SelectAllButton.Content = allSelected ? "取消全选当前" : "全选当前";
        SelectAllButton.IsEnabled = !_importing && selectable.Count > 0;

        var selected = _items.Where(item => item.IsSelected && item.CanSelect).ToList();
        var selectedBytes = selected.Sum(item => item.Model.SizeBytes);

        ImportButton.Content = selected.Count > 0 ? $"导入所选 ({selected.Count})" : "导入所选";
        ImportButton.IsEnabled = !_importing && selected.Count > 0;
        ImportButton.ToolTip = selected.Count > 0
            ? $"复制 {StorageCategoryVm.FormatBytes(selectedBytes)} 到本地壁纸目录"
            : null;

        if (!_importing)
        {
            FooterStatus.Text = _items.Count == 0
                ? "请确认 Wallpaper Engine 工坊壁纸已下载到本机 Steam 库"
                : selected.Count > 0
                    ? $"已选 {selected.Count} 个 · {StorageCategoryVm.FormatBytes(selectedBytes)}"
                    : "选择要导入的壁纸";
        }
    }

    private void OnSelectAllClick(object sender, RoutedEventArgs e)
    {
        if (_importing) return;

        var selectable = _view.Cast<WeImportItem>().Where(item => item.CanSelect).ToList();
        if (selectable.Count == 0) return;

        var selectAll = !selectable.All(item => item.IsSelected);
        _bulkUpdating = true;
        try
        {
            foreach (var item in selectable) item.IsSelected = selectAll;
        }
        finally
        {
            _bulkUpdating = false;
        }
        UpdateUi();
    }

    private async void OnImportClick(object sender, RoutedEventArgs e)
    {
        if (_importing) return;

        var selected = _items.Where(item => item.IsSelected && item.CanSelect).ToList();
        if (selected.Count == 0) return;

        _importing = true;
        ImportedCount = 0;
        FailedCount = 0;
        _importCts = new CancellationTokenSource();
        var token = _importCts.Token;
        var errors = new List<string>();
        SetBusy(true);

        var cancelled = false;
        try
        {
            for (var index = 0; index < selected.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                var item = selected[index];
                FooterStatus.Text = $"正在导入 {index + 1}/{selected.Count}：{item.Title}";
                try
                {
                    await Task.Run(
                        () => WallpaperEngineLibrary.ImportAsync(item.Model, _destinationFolder, token),
                        token);
                    item.IsImported = true;
                    ImportedCount++;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    FailedCount++;
                    errors.Add($"{item.Title}：{exception.Message}");
                    RadioLog.Warn($"导入 Wallpaper Engine 壁纸失败：{item.Title}", exception);
                }
                UpdateUi();
            }
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        finally
        {
            _importing = false;
            _importCts?.Dispose();
            _importCts = null;
            SetBusy(false);
        }

        if (cancelled)
        {
            UpdateUi();
            FooterStatus.Text = ImportedCount > 0
                ? $"已取消，已完成 {ImportedCount} 个{(FailedCount > 0 ? $"，失败 {FailedCount} 个" : string.Empty)}"
                : "已取消导入";
            return;
        }

        if (ImportedCount > 0 && FailedCount == 0)
        {
            DialogResult = true;
            return;
        }

        UpdateUi();
        if (errors.Count > 0)
            FooterStatus.Text = ImportedCount > 0
                ? $"已导入 {ImportedCount} 个，失败 {FailedCount} 个：{errors[0]}"
                : $"导入失败：{errors[0]}";
    }

    private void SetBusy(bool busy)
    {
        KeywordBox.IsEnabled = !busy;
        CloseButton.IsEnabled = !busy;
        CancelButton.IsEnabled = true;
        CancelButton.Content = busy ? "取消导入" : "取消";
        FilterAll.IsEnabled = !busy;
        FilterVideo.IsEnabled = !busy;
        FilterWeb.IsEnabled = !busy;
        ItemList.IsHitTestVisible = !busy;
        ItemList.Opacity = busy ? 0.72 : 1;
        UpdateUi();
    }

    private void CancelClicked(object sender, RoutedEventArgs e)
    {
        if (_importing)
        {
            CancelButton.IsEnabled = false;
            CancelButton.Content = "正在取消…";
            _importCts?.Cancel();
            return;
        }
        Close();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (_importing)
                _importCts?.Cancel();
            else
                Close();
        }
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_importing)
        {
            _importCts?.Cancel();
            e.Cancel = true;
            FooterStatus.Text = "正在取消当前导入…";
            return;
        }
        _scanCts.Cancel();
        foreach (var item in _items) item.ReleaseThumbnail();
    }
}