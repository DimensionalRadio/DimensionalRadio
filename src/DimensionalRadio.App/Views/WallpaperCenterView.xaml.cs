using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using DimensionalRadio.App.ViewModels;

namespace DimensionalRadio.App.Views;

public partial class WallpaperCenterView : UserControl
{
    private static readonly IEasingFunction EaseOut = new CubicEase { EasingMode = EasingMode.EaseOut };
    private static readonly IEasingFunction EaseInOut = new CubicEase { EasingMode = EasingMode.EaseInOut };

    private VirtualizingUniformGrid? _cardsGrid;
    private VirtualizingUniformGrid? _localCardsGrid;
    private ScrollViewer? _onlineScroll;
    private ScrollViewer? _localScroll;
    private WallpaperCenterViewModel? _viewModel;
    private bool _loaded;
    private bool _onlineRangeScheduled;
    private bool _localRangeScheduled;

    public WallpaperCenterView()
    {
        InitializeComponent();
        // 滚动事件从列表内部的 ScrollViewer 冒泡上来，列表本身没有这个事件。
        OnlineList.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnOnlineScrollChanged));
        LocalList.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnLocalScrollChanged));
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        DataContextChanged += OnDataContextChanged;
        PreviewKeyDown += OnViewPreviewKeyDown;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _loaded = true;
        Subscribe(DataContext as WallpaperCenterViewModel);
        UpdateColumns(_cardsGrid, OnlineList.ActualWidth);
        UpdateColumns(_localCardsGrid, LocalList.ActualWidth);
        SetDrawerOpen(_viewModel?.IsDrawerOpen == true, animate: false);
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
        vm.PropertyChanged += OnViewModelPropertyChanged;
    }

    private void Unsubscribe()
    {
        if (_viewModel is null) return;

        _viewModel.Wallpapers.CollectionChanged -= OnWallpapersChanged;
        _viewModel.LocalVideos.CollectionChanged -= OnLocalVideosChanged;
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        // 离开页面时把缩略图还掉，别让它们跟着常驻的 ViewModel 留在内存里。
        _viewModel.UpdateOnlineVisibleRange(0, -1);
        _viewModel.UpdateLocalVisibleRange(0, -1);
        _viewModel = null;
    }

    private void OnWallpapersChanged(object? sender, NotifyCollectionChangedEventArgs e) => ScheduleOnlineRange();

    private void OnLocalVideosChanged(object? sender, NotifyCollectionChangedEventArgs e) => ScheduleLocalRange();

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(WallpaperCenterViewModel.IsDrawerOpen))
            SetDrawerOpen(_viewModel?.IsDrawerOpen == true, animate: true);
    }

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

        _onlineScroll ??= FindScrollViewer(OnlineList);
        if (!_loaded || !_viewModel.IsOnlineTab || !OnlineList.IsVisible || _onlineScroll is null)
        {
            _viewModel.UpdateOnlineVisibleRange(0, -1);
            return;
        }

        var columns = _cardsGrid?.Columns ?? 3;
        var (first, last) = ViewportRange.Compute(
            Math.Max(0, _onlineScroll.VerticalOffset - 58),
            _onlineScroll.ViewportHeight,
            Math.Max(0, _onlineScroll.ExtentHeight - 74),
            _viewModel.Wallpapers.Count,
            columns,
            overscanRows: 2);
        _viewModel.UpdateOnlineVisibleRange(first, last);
    }

    private void UpdateLocalRange()
    {
        if (_viewModel is null) return;

        _localScroll ??= FindScrollViewer(LocalList);
        if (!_loaded || !_viewModel.IsLocalTab || !LocalList.IsVisible || _localScroll is null)
        {
            _viewModel.UpdateLocalVisibleRange(0, -1);
            return;
        }

        var columns = _localCardsGrid?.Columns ?? 3;
        var (first, last) = ViewportRange.Compute(
            Math.Max(0, _localScroll.VerticalOffset - 58),
            _localScroll.ViewportHeight,
            Math.Max(0, _localScroll.ExtentHeight - 74),
            _viewModel.LocalVideos.Count,
            columns,
            overscanRows: 2);
        _viewModel.UpdateLocalVisibleRange(first, last);
    }

    private void OnOnlineScrollChanged(object sender, ScrollChangedEventArgs e) => UpdateOnlineRange();

    private void OnLocalScrollChanged(object sender, ScrollChangedEventArgs e) => UpdateLocalRange();

    /// <summary>在线 / 本地两页切换：新页淡入并从切换方向轻轻滑入，不再硬切。</summary>
    private void OnTabPanelVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not Grid panel || e.NewValue is not true || !IsLoaded) return;
        if (panel.RenderTransform is not TranslateTransform slide) return;

        var direction = double.TryParse(panel.Tag?.ToString(), out var d) ? d : 1;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(280);

        slide.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(direction * 28, 0, duration) { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
        panel.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)) { FillBehavior = FillBehavior.Stop });
    }

    private void OnOnlineScrollVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (OnlineList.IsVisible) ScheduleOnlineRange();
        else UpdateOnlineRange();
    }

    private void OnLocalScrollVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (LocalList.IsVisible) ScheduleLocalRange();
        else UpdateLocalRange();
    }

    private void OnOnlineCardsGridLoaded(object sender, RoutedEventArgs e)
    {
        _cardsGrid = sender as VirtualizingUniformGrid;
        UpdateColumns(_cardsGrid, OnlineList.ActualWidth);
        ScheduleOnlineRange();
    }

    private void OnOnlineScrollSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateColumns(_cardsGrid, OnlineList.ActualWidth);
        if (OnlineList.IsVisible) ScheduleOnlineRange();
        else UpdateOnlineRange();
    }

    private void OnLocalCardsGridLoaded(object sender, RoutedEventArgs e)
    {
        _localCardsGrid = sender as VirtualizingUniformGrid;
        UpdateColumns(_localCardsGrid, LocalList.ActualWidth);
        ScheduleLocalRange();
    }

    private void OnLocalScrollSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateColumns(_localCardsGrid, LocalList.ActualWidth);
        if (LocalList.IsVisible) ScheduleLocalRange();
        else UpdateLocalRange();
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

    private static void UpdateColumns(VirtualizingUniformGrid? grid, double width)
    {
        if (grid is null || width <= 0) return;

        // 每列目标最小约 290px：默认窗口宽度下稳稳排满 3 列，拉宽或最大化时自动扩到 4~5 列
        var usableWidth = Math.Max(0, width - 16);
        var columns = Math.Clamp((int)((usableWidth + 14) / 290), 2, 5);
        if (grid.Columns != columns) grid.Columns = columns;
    }

    private void OnLocalWallpaperSettingsClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: VideoItemVm item } ||
            DataContext is not WallpaperCenterViewModel vm)
            return;

        vm.OpenLocalWallpaperSettingsCommand.Execute(item);
    }

    private void OnOnlineWallpaperSettingsClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: WallpaperCard card } ||
            DataContext is not WallpaperCenterViewModel vm)
            return;

        vm.OpenOnlineWallpaperSettingsCommand.Execute(card);
    }

    private void OnBindLocalSceneClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: VideoItemVm item } button ||
            DataContext is not WallpaperCenterViewModel vm)
            return;

        ShowBindSceneMenu(button, item, vm);
    }

    private void ShowBindSceneMenu(Button button, VideoItemVm item, WallpaperCenterViewModel vm)
    {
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

    private void OnDrawerBindClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button ||
            DataContext is not WallpaperCenterViewModel vm ||
            vm.SelectedWallpaper?.Local is not { } item)
            return;

        ShowBindSceneMenu(button, item, vm);
    }

    private void OnOnlineCardMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: WallpaperCard card } || _viewModel is null) return;
        if (IsInsideButton(e.OriginalSource as DependencyObject, sender)) return;
        _viewModel.OpenOnlineDrawerCommand.Execute(card);
    }

    private void OnLocalCardMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: VideoItemVm item } || _viewModel is null) return;
        if (IsInsideButton(e.OriginalSource as DependencyObject, sender)) return;
        _viewModel.OpenLocalDrawerCommand.Execute(item);
    }

    private static bool IsInsideButton(DependencyObject? source, object stopAt)
    {
        for (var current = source; current is not null && !ReferenceEquals(current, stopAt);
             current = current is Visual or System.Windows.Media.Media3D.Visual3D
                 ? VisualTreeHelper.GetParent(current)
                 : LogicalTreeHelper.GetParent(current))
        {
            if (current is Button) return true;
        }
        return false;
    }

    private void OnDrawerBackdropClick(object sender, MouseButtonEventArgs e) =>
        _viewModel?.CloseDrawerCommand.Execute(null);

    private void OnViewPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            var box = _viewModel?.IsLocalTab == true ? LocalSearchBox : OnlineSearchBox;
            box.Focus();
            box.SelectAll();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape)
        {
            if (_viewModel is { IsDrawerOpen: true })
            {
                _viewModel.CloseDrawerCommand.Execute(null);
                e.Handled = true;
            }
            else if (OnlineSearchBox.IsKeyboardFocusWithin || LocalSearchBox.IsKeyboardFocusWithin)
            {
                if (_viewModel is { HasSearchQuery: true })
                    _viewModel.ClearSearchCommand.Execute(null);
                else
                    Keyboard.ClearFocus();
                e.Handled = true;
            }
        }
    }

    private void SetDrawerOpen(bool open, bool animate)
    {
        if (DrawerOverlay is null || DrawerBackdrop is null || DrawerSlide is null) return;

        var duration = TimeSpan.FromMilliseconds(220);
        if (!animate)
        {
            DrawerOverlay.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            DrawerBackdrop.Opacity = open ? 1 : 0;
            DrawerSlide.X = open ? 0 : 460;
            return;
        }

        if (open)
        {
            DrawerOverlay.Visibility = Visibility.Visible;
            DrawerBackdrop.BeginAnimation(OpacityProperty, new DoubleAnimation(DrawerBackdrop.Opacity, 1, duration) { EasingFunction = EaseOut });
            DrawerSlide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(460, 0, duration) { EasingFunction = EaseOut });
        }
        else
        {
            var slideOut = new DoubleAnimation(DrawerSlide.X, 460, TimeSpan.FromMilliseconds(180)) { EasingFunction = EaseInOut };
            slideOut.Completed += (_, _) =>
            {
                if (_viewModel is not { IsDrawerOpen: true })
                    DrawerOverlay.Visibility = Visibility.Collapsed;
            };
            DrawerBackdrop.BeginAnimation(OpacityProperty, new DoubleAnimation(DrawerBackdrop.Opacity, 0, TimeSpan.FromMilliseconds(180)) { EasingFunction = EaseOut });
            DrawerSlide.BeginAnimation(TranslateTransform.XProperty, slideOut);
        }
    }
}
