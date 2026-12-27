using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using DimensionalRadio.App.ViewModels;

namespace DimensionalRadio.App.Views;

public partial class LibraryView : UserControl
{
    private static readonly IEasingFunction EaseOut = new CubicEase { EasingMode = EasingMode.EaseOut };
    private static readonly IEasingFunction EaseInOut = new CubicEase { EasingMode = EasingMode.EaseInOut };
    private LibraryViewModel? _boundVm;
    private ScenePackPlazaViewModel? _packsVm;

    public LibraryView()
    {
        InitializeComponent();
        _ = new ListWaterfallReveal(WorkList);
        DataContextChanged += OnDataContextChanged;
        // 缩略图只给有容器的行（可见行加缓存页）解码，其余行放掉。
        WorkList.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, _) => ScheduleThumbnails()));
        WorkList.ItemContainerGenerator.ItemsChanged += (_, _) => ScheduleThumbnails();
        Loaded += (_, _) =>
        {
            if (_boundVm is null && DataContext is LibraryViewModel vm)
            {
                _boundVm = vm;
                _boundVm.PropertyChanged += OnVmPropertyChanged;
            }
            if (_packsVm is null && _boundVm is not null)
            {
                _packsVm = _boundVm.OnlinePacks;
                _packsVm.PropertyChanged += OnPacksPropertyChanged;
            }
            SetPackDrawerOpen(_packsVm?.IsDrawerOpen == true, animate: false);
            ScheduleThumbnails();
        };
        Unloaded += (_, _) =>
        {
            Unhook();
            ReleaseAllThumbnails();
        };
    }

    private bool _thumbnailsScheduled;

    private void ScheduleThumbnails()
    {
        if (_thumbnailsScheduled) return;
        _thumbnailsScheduled = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            _thumbnailsScheduled = false;
            SyncThumbnails();
        });
    }

    private void SyncThumbnails()
    {
        if (!IsLoaded) return;

        var generator = WorkList.ItemContainerGenerator;
        foreach (var entry in WorkList.Items)
        {
            if (entry is not WorkListItem item) continue;

            if (generator.ContainerFromItem(item) is null)
            {
                item.Thumbnail = null;
            }
            else if (item.Thumbnail is null && item.ThumbnailPath is { } path)
            {
                item.Thumbnail = LibraryViewModel.LoadWorkThumbnail(path);
            }
        }
    }

    private void ReleaseAllThumbnails()
    {
        foreach (var entry in WorkList.Items)
            if (entry is WorkListItem item) item.Thumbnail = null;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        Unhook();
        _boundVm = e.NewValue as LibraryViewModel;
        if (_boundVm is not null)
        {
            _boundVm.PropertyChanged += OnVmPropertyChanged;
            _packsVm = _boundVm.OnlinePacks;
            _packsVm.PropertyChanged += OnPacksPropertyChanged;
        }
    }

    private void Unhook()
    {
        if (_packsVm is not null)
        {
            _packsVm.PropertyChanged -= OnPacksPropertyChanged;
            _packsVm = null;
        }
        if (_boundVm is null) return;
        _boundVm.PropertyChanged -= OnVmPropertyChanged;
        _boundVm = null;
    }

    private void OnPacksPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ScenePackPlazaViewModel.IsDrawerOpen))
            SetPackDrawerOpen(_packsVm?.IsDrawerOpen == true, animate: true);
    }

    private void OnPackCardMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_packsVm is null || sender is not FrameworkElement { DataContext: ScenePackCard card }) return;
        if (IsInsideButton(e.OriginalSource as DependencyObject, sender)) return;
        _packsVm.OpenDrawerCommand.Execute(card);
    }

    private void OnPackDrawerBackdropClick(object sender, MouseButtonEventArgs e) =>
        _packsVm?.CloseDrawerCommand.Execute(null);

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

    private void SetPackDrawerOpen(bool open, bool animate)
    {
        if (PackDrawerOverlay is null || PackDrawerBackdrop is null || PackDrawerSlide is null) return;

        var duration = TimeSpan.FromMilliseconds(220);
        if (!animate)
        {
            PackDrawerOverlay.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            PackDrawerBackdrop.Opacity = open ? 1 : 0;
            PackDrawerSlide.X = open ? 0 : 460;
            return;
        }

        if (open)
        {
            PackDrawerOverlay.Visibility = Visibility.Visible;
            PackDrawerBackdrop.BeginAnimation(OpacityProperty, new DoubleAnimation(PackDrawerBackdrop.Opacity, 1, duration) { EasingFunction = EaseOut });
            PackDrawerSlide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(460, 0, duration) { EasingFunction = EaseOut });
        }
        else
        {
            var slideOut = new DoubleAnimation(PackDrawerSlide.X, 460, TimeSpan.FromMilliseconds(180)) { EasingFunction = EaseInOut };
            slideOut.Completed += (_, _) =>
            {
                if (_packsVm is not { IsDrawerOpen: true })
                    PackDrawerOverlay.Visibility = Visibility.Collapsed;
            };
            PackDrawerBackdrop.BeginAnimation(OpacityProperty, new DoubleAnimation(PackDrawerBackdrop.Opacity, 0, TimeSpan.FromMilliseconds(180)) { EasingFunction = EaseOut });
            PackDrawerSlide.BeginAnimation(TranslateTransform.XProperty, slideOut);
        }
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_boundVm is null) return;

        switch (e.PropertyName)
        {
            case nameof(LibraryViewModel.SelectedWork) when _boundVm.SelectedWork is not null:
                SlideInFromRight(WorkDetailRoot, WorkDetailSlide);
                break;
            case nameof(LibraryViewModel.ShowDefaultScenePanel) when _boundVm.ShowDefaultScenePanel:
                SlideInFromRight(DefaultSceneRoot, DefaultSceneSlide);
                break;
            case nameof(LibraryViewModel.ShowScenesTab) when _boundVm.ShowScenesTab:
                FadeSlideUp(ScenesTabRoot, ScenesTabSlide);
                break;
            case nameof(LibraryViewModel.ShowWorkTab) when _boundVm.ShowWorkTab:
                FadeSlideUp(WorkTabRoot, WorkTabSlide);
                break;
        }
    }

    private void SlideInFromRight(UIElement target, TranslateTransform transform)
    {
        target.BeginAnimation(OpacityProperty, null);
        transform.BeginAnimation(TranslateTransform.XProperty, null);
        target.Opacity = 0;
        transform.X = 28;

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            var duration = TimeSpan.FromMilliseconds(240);
            target.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, duration) { EasingFunction = EaseOut });
            transform.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(28, 0, duration) { EasingFunction = EaseOut });
        });
    }

    private void FadeSlideUp(UIElement target, TranslateTransform transform)
    {
        target.BeginAnimation(OpacityProperty, null);
        transform.BeginAnimation(TranslateTransform.YProperty, null);
        target.Opacity = 0;
        transform.Y = 14;

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            var duration = TimeSpan.FromMilliseconds(240);
            target.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, duration) { EasingFunction = EaseOut });
            transform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(14, 0, duration) { EasingFunction = EaseOut });
        });
    }

    /// <summary>我的场景 / 在线场景切换：新页淡入并按切换方向轻滑入。</summary>
    private void OnTabPanelVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not Grid panel || e.NewValue is not true || !IsLoaded) return;
        if (panel.RenderTransform is not TranslateTransform slide) return;

        var direction = double.TryParse(panel.Tag?.ToString(), out var d) ? d : 1;
        slide.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(direction * 28, 0, TimeSpan.FromMilliseconds(280)) { EasingFunction = EaseOut, FillBehavior = FillBehavior.Stop });
        panel.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)) { FillBehavior = FillBehavior.Stop });

        if (WorkList.IsVisible) ScheduleThumbnails();
    }

    private void OnViewPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is not LibraryViewModel vm || !vm.IsOnlinePacksTab) return;

        if (e.Key == Key.F && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            PackSearchBox.Focus();
            PackSearchBox.SelectAll();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape)
        {
            if (vm.OnlinePacks.IsDrawerOpen)
            {
                vm.OnlinePacks.CloseDrawerCommand.Execute(null);
                e.Handled = true;
            }
            else if (PackSearchBox.IsFocused)
            {
                if (vm.OnlinePacks.HasSearchQuery)
                    vm.OnlinePacks.ClearSearchCommand.Execute(null);
                else
                    Keyboard.ClearFocus();
                e.Handled = true;
            }
        }
    }
}
