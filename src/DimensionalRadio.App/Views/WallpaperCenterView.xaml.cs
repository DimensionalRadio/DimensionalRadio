using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using DimensionalRadio.App.ViewModels;

namespace DimensionalRadio.App.Views;

public partial class WallpaperCenterView : UserControl
{
    private UniformGrid? _cardsGrid;
    private UniformGrid? _localCardsGrid;
    private WallpaperCenterViewModel? _viewModel;
    private bool _loaded;
    private bool _onlineRangeScheduled;
    private bool _localRangeScheduled;

    public WallpaperCenterView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        DataContextChanged += OnDataContextChanged;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _loaded = true;
        Subscribe(DataContext as WallpaperCenterViewModel);
        UpdateColumns(_cardsGrid, OnlineScroll.ActualWidth);
        UpdateColumns(_localCardsGrid, LocalScroll.ActualWidth);
        ScheduleRangeUpdates();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _loaded = false;
        Unsubscribe();
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!_loaded) return;

        Unsubscribe();
        Subscribe(e.NewValue as WallpaperCenterViewModel);
        ScheduleRangeUpdates();
    }

    private void Subscribe(WallpaperCenterViewModel? vm)
    {
        if (vm is null || ReferenceEquals(_viewModel, vm)) return;

        _viewModel = vm;
        vm.Wallpapers.CollectionChanged += OnWallpapersChanged;
        vm.LocalVideos.CollectionChanged += OnLocalVideosChanged;
    }

    private void Unsubscribe()
    {
        if (_viewModel is null) return;

        _viewModel.Wallpapers.CollectionChanged -= OnWallpapersChanged;
        _viewModel.LocalVideos.CollectionChanged -= OnLocalVideosChanged;
        // 离开页面时把缩略图还掉，别让它们跟着常驻的 ViewModel 留在内存里。
        _viewModel.UpdateOnlineVisibleRange(0, -1);
        _viewModel.UpdateLocalVisibleRange(0, -1);
        _viewModel = null;
    }

    private void OnWallpapersChanged(object? sender, NotifyCollectionChangedEventArgs e) => ScheduleOnlineRange();

    private void OnLocalVideosChanged(object? sender, NotifyCollectionChangedEventArgs e) => ScheduleLocalRange();

    private void ScheduleRangeUpdates()
    {
        ScheduleOnlineRange();
        ScheduleLocalRange();
    }

    // 集合变化后等这一拍布局完成再量高度，否则拿到的还是旧尺寸。
    private void ScheduleOnlineRange()
    {
        if (!_loaded || _onlineRangeScheduled) return;
        _onlineRangeScheduled = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            _onlineRangeScheduled = false;
            UpdateOnlineRange();
        }));
    }

    private void ScheduleLocalRange()
    {
        if (!_loaded || _localRangeScheduled) return;
        _localRangeScheduled = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            _localRangeScheduled = false;
            UpdateLocalRange();
        }));
    }

    private void UpdateOnlineRange()
    {
        if (_viewModel is null) return;

        if (!_loaded || !_viewModel.IsOnlineTab || !OnlineScroll.IsVisible)
        {
            _viewModel.UpdateOnlineVisibleRange(0, -1);
            return;
        }

        var columns = _cardsGrid?.Columns ?? 3;
        var (first, last) = ViewportRange.Compute(OnlineScroll, _cardsGrid?.ActualHeight ?? 0,
            _viewModel.Wallpapers.Count, columns, overscanRows: 2);
        _viewModel.UpdateOnlineVisibleRange(first, last);
    }

    private void UpdateLocalRange()
    {
        if (_viewModel is null) return;

        if (!_loaded || !_viewModel.IsLocalTab || !LocalScroll.IsVisible)
        {
            _viewModel.UpdateLocalVisibleRange(0, -1);
            return;
        }

        var columns = _localCardsGrid?.Columns ?? 3;
        var (first, last) = ViewportRange.Compute(LocalScroll, _localCardsGrid?.ActualHeight ?? 0,
            _viewModel.LocalVideos.Count, columns, overscanRows: 2);
        _viewModel.UpdateLocalVisibleRange(first, last);
    }

    private void OnOnlineScrollChanged(object sender, ScrollChangedEventArgs e) => UpdateOnlineRange();

    private void OnLocalScrollChanged(object sender, ScrollChangedEventArgs e) => UpdateLocalRange();

    private void OnOnlineScrollVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (OnlineScroll.IsVisible) ScheduleOnlineRange();
        else UpdateOnlineRange();
    }

    private void OnLocalScrollVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (LocalScroll.IsVisible) ScheduleLocalRange();
        else UpdateLocalRange();
    }

    private void OnOnlineCardsGridLoaded(object sender, RoutedEventArgs e)
    {
        _cardsGrid = sender as UniformGrid;
        UpdateColumns(_cardsGrid, OnlineScroll.ActualWidth);
        ScheduleOnlineRange();
    }

    private void OnOnlineScrollSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateColumns(_cardsGrid, OnlineScroll.ActualWidth);
        if (OnlineScroll.IsVisible) ScheduleOnlineRange();
        else UpdateOnlineRange();
    }

    private void OnLocalCardsGridLoaded(object sender, RoutedEventArgs e)
    {
        _localCardsGrid = sender as UniformGrid;
        UpdateColumns(_localCardsGrid, LocalScroll.ActualWidth);
        ScheduleLocalRange();
    }

    private void OnLocalScrollSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateColumns(_localCardsGrid, LocalScroll.ActualWidth);
        if (LocalScroll.IsVisible) ScheduleLocalRange();
        else UpdateLocalRange();
    }

    private static void UpdateColumns(UniformGrid? grid, double width)
    {
        if (grid is null || width <= 0) return;

        // 每列目标最小约 290px：默认窗口宽度下稳稳排满 3 列，拉宽或最大化时自动扩到 4~5 列
        var columns = Math.Clamp((int)((width + 14) / 290), 2, 5);
        if (grid.Columns != columns) grid.Columns = columns;
    }

    private void OnBindLocalSceneClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: VideoItemVm item } button ||
            DataContext is not WallpaperCenterViewModel vm)
            return;

        var menu = new ContextMenu
        {
            PlacementTarget = button,
            Placement = PlacementMode.Bottom
        };

        var currentTitle = vm.CurrentPlayingTitle;
        if (!string.IsNullOrWhiteSpace(currentTitle))
        {
            var currentItem = new MenuItem { Header = $"绑定到当前歌曲「{currentTitle}」" };
            currentItem.Click += (_, _) => _ = vm.BindLocalToCurrentTrackAsync(item);
            menu.Items.Add(currentItem);
        }

        var scenes = vm.GetAvailableScenes();
        if (scenes.Count > 0)
        {
            if (menu.Items.Count > 0) menu.Items.Add(new Separator());
            foreach (var scene in scenes)
            {
                var target = scene;
                var sceneItem = new MenuItem { Header = $"{scene.WorkName} · {scene.Name}" };
                sceneItem.Click += (_, _) => _ = vm.BindLocalToSceneAsync(item, target);
                menu.Items.Add(sceneItem);
            }
        }

        if (menu.Items.Count == 0)
            menu.Items.Add(new MenuItem { Header = "暂无可绑定场景（先播歌或在场景库新建）", IsEnabled = false });

        menu.IsOpen = true;
    }
}
