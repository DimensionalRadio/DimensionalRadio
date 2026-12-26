using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using DimensionalRadio.App.ViewModels;

namespace DimensionalRadio.App.Views;

public partial class PluginCenterView : UserControl
{
    private const double RejectedDetailsMaxHeight = 132;
    private static readonly IEasingFunction EaseOut = new CubicEase { EasingMode = EasingMode.EaseOut };
    private static readonly IEasingFunction EaseInOut = new CubicEase { EasingMode = EasingMode.EaseInOut };

    private readonly Dictionary<FrameworkElement, int> _revealVersions = new();
    private PluginCenterViewModel? _vm;

    public PluginCenterView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += OnLoaded;
        PreviewKeyDown += OnViewPreviewKeyDown;
        Unloaded += OnUnloaded;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        DetachViewModel();
        AttachViewModel(e.NewValue as PluginCenterViewModel);
        if (IsLoaded) SyncBanners(animate: true);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        AttachViewModel(DataContext as PluginCenterViewModel);
        if (_vm is null) return;

        // 首次进页时先保持横幅折叠，等首帧布局就绪后轻柔展开，避免闪一下再重播。
        SetBannerState(HighlightBanner, HighlightSlide, false, double.PositiveInfinity, -6, animate: false);
        SetBannerState(RejectedBanner, RejectedSlide, false, double.PositiveInfinity, 8, animate: false);
        SetBannerState(RejectedDetails, RejectedDetailsSlide, _vm.RejectedExpanded, RejectedDetailsMaxHeight, -4, animate: false);
        SetBannerState(DeveloperBanner, DeveloperSlide, false, double.PositiveInfinity, 8, animate: false);

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (_vm is null || !IsLoaded) return;
            if (_vm.ShowHighlightBanner) AnimateBanner(HighlightBanner, HighlightSlide, true, double.PositiveInfinity, -6);
            if (_vm.ShowRejectedBanner) AnimateBanner(RejectedBanner, RejectedSlide, true, double.PositiveInfinity, 8);
            if (_vm.DeveloperMode) AnimateBanner(DeveloperBanner, DeveloperSlide, true, double.PositiveInfinity, 8);
            if (_vm.IsDrawerOpen) SetDrawerOpen(true, animate: true);
        });
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) => DetachViewModel();

    private void AttachViewModel(PluginCenterViewModel? vm)
    {
        if (vm is null || ReferenceEquals(_vm, vm)) return;
        _vm = vm;
        _vm.PropertyChanged += OnViewModelPropertyChanged;
    }

    private void DetachViewModel()
    {
        if (_vm is null) return;
        _vm.PropertyChanged -= OnViewModelPropertyChanged;
        _vm = null;
    }

    private void SyncBanners(bool animate)
    {
        if (_vm is null) return;

        SetBannerState(HighlightBanner, HighlightSlide, _vm.ShowHighlightBanner, double.PositiveInfinity, -6, animate);
        SetBannerState(RejectedBanner, RejectedSlide, _vm.ShowRejectedBanner, double.PositiveInfinity, 8, animate);
        SetBannerState(RejectedDetails, RejectedDetailsSlide, _vm.RejectedExpanded, RejectedDetailsMaxHeight, -4, animate);
        SetBannerState(DeveloperBanner, DeveloperSlide, _vm.DeveloperMode, double.PositiveInfinity, 8, animate);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_vm is null) return;

        switch (e.PropertyName)
        {
            case nameof(PluginCenterViewModel.ShowHighlightBanner):
                SetBannerState(HighlightBanner, HighlightSlide, _vm.ShowHighlightBanner, double.PositiveInfinity, -6, animate: true);
                break;

            case nameof(PluginCenterViewModel.ShowRejectedBanner):
                SetBannerState(RejectedBanner, RejectedSlide, _vm.ShowRejectedBanner, double.PositiveInfinity, 8, animate: true);
                break;

            case nameof(PluginCenterViewModel.RejectedExpanded):
                SetBannerState(RejectedDetails, RejectedDetailsSlide, _vm.RejectedExpanded, RejectedDetailsMaxHeight, -4, animate: true);
                break;

            case nameof(PluginCenterViewModel.DeveloperMode):
                SetBannerState(DeveloperBanner, DeveloperSlide, _vm.DeveloperMode, double.PositiveInfinity, 8, animate: true);
                break;

            case nameof(PluginCenterViewModel.IsDrawerOpen):
                SetDrawerOpen(_vm.IsDrawerOpen, animate: true);
                break;
        }
    }

    private void SetBannerState(
        FrameworkElement element,
        TranslateTransform slide,
        bool visible,
        double naturalMaxHeight,
        double slideOffsetY,
        bool animate)
    {
        if (!animate)
        {
            NextVersion(element);
            element.BeginAnimation(MaxHeightProperty, null);
            element.BeginAnimation(OpacityProperty, null);
            slide.BeginAnimation(TranslateTransform.YProperty, null);
            element.MaxHeight = naturalMaxHeight;
            element.Opacity = visible ? 1 : 0;
            slide.Y = 0;
            element.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        AnimateBanner(element, slide, visible, naturalMaxHeight, slideOffsetY);
    }

    /// <summary>
    /// 统一手风琴 + 淡入淡出 + 轻位移过渡：通过 MaxHeight 裁切展开/收起，文字与边框零压扁变形。
    /// </summary>
    private void AnimateBanner(
        FrameworkElement element,
        TranslateTransform slide,
        bool show,
        double naturalMaxHeight,
        double slideOffsetY)
    {
        var version = NextVersion(element);

        if (show)
        {
            element.BeginAnimation(MaxHeightProperty, null);
            element.BeginAnimation(OpacityProperty, null);
            slide.BeginAnimation(TranslateTransform.YProperty, null);

            element.Visibility = Visibility.Visible;
            element.MaxHeight = naturalMaxHeight;

            var measureWidth = ResolveMeasureWidth(element);
            var measureCap = double.IsInfinity(naturalMaxHeight) ? 1200 : naturalMaxHeight;
            element.Measure(new Size(measureWidth, measureCap));
            var targetHeight = Math.Min(element.DesiredSize.Height, measureCap);
            if (targetHeight < 1) targetHeight = 44;

            element.MaxHeight = 0;
            element.Opacity = 0;
            slide.Y = slideOffsetY;

            var duration = TimeSpan.FromMilliseconds(240);
            var heightAnim = new DoubleAnimation(0, targetHeight, duration) { EasingFunction = EaseOut };
            heightAnim.Completed += (_, _) =>
            {
                if (!IsCurrentVersion(element, version)) return;
                element.BeginAnimation(MaxHeightProperty, null);
                element.MaxHeight = naturalMaxHeight;
            };

            element.BeginAnimation(MaxHeightProperty, heightAnim);
            element.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(210)) { EasingFunction = EaseOut });
            slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(slideOffsetY, 0, duration) { EasingFunction = EaseOut });
        }
        else
        {
            if (element.Visibility != Visibility.Visible) return;

            var currentHeight = element.ActualHeight > 0 ? element.ActualHeight : element.DesiredSize.Height;
            if (currentHeight < 1)
            {
                element.Visibility = Visibility.Collapsed;
                return;
            }

            element.BeginAnimation(MaxHeightProperty, null);
            element.BeginAnimation(OpacityProperty, null);
            slide.BeginAnimation(TranslateTransform.YProperty, null);

            element.MaxHeight = currentHeight;

            var duration = TimeSpan.FromMilliseconds(190);
            var heightAnim = new DoubleAnimation(currentHeight, 0, duration) { EasingFunction = EaseInOut };
            heightAnim.Completed += (_, _) =>
            {
                if (!IsCurrentVersion(element, version)) return;
                element.BeginAnimation(MaxHeightProperty, null);
                element.BeginAnimation(OpacityProperty, null);
                slide.BeginAnimation(TranslateTransform.YProperty, null);
                element.Visibility = Visibility.Collapsed;
                element.MaxHeight = naturalMaxHeight;
                element.Opacity = 1;
                slide.Y = 0;
            };

            element.BeginAnimation(MaxHeightProperty, heightAnim);
            element.BeginAnimation(OpacityProperty, new DoubleAnimation(element.Opacity, 0, TimeSpan.FromMilliseconds(160)) { EasingFunction = EaseOut });
            slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(slide.Y, slideOffsetY, duration) { EasingFunction = EaseInOut });
        }
    }

    private double ResolveMeasureWidth(FrameworkElement element)
    {
        if (element.ActualWidth > 0) return element.ActualWidth;
        if (element.Parent is FrameworkElement parent && parent.ActualWidth > 0)
        {
            return Math.Max(120, parent.ActualWidth - element.Margin.Left - element.Margin.Right);
        }

        return Math.Max(200, ActualWidth > 0 ? ActualWidth - 64 : 720);
    }

    private int NextVersion(FrameworkElement element)
    {
        var next = _revealVersions.TryGetValue(element, out var current) ? current + 1 : 1;
        _revealVersions[element] = next;
        return next;
    }

    private bool IsCurrentVersion(FrameworkElement element, int version) =>
        _revealVersions.TryGetValue(element, out var current) && current == version;

    private void OnCardMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: PluginItemVm item } || _vm is null) return;

        // 点卡片右下角的安装/更新按钮时不抢占事件去打开抽屉。
        for (var current = e.OriginalSource as DependencyObject; current is not null && !ReferenceEquals(current, sender); current = VisualTreeHelper.GetParent(current))
        {
            if (current is Button) return;
        }

        _vm.OpenDrawerCommand.Execute(item);
    }

    private void OnDrawerBackdropClick(object sender, MouseButtonEventArgs e) =>
        _vm?.CloseDrawerCommand.Execute(null);

    private void OnViewPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            PluginSearchBox.Focus();
            PluginSearchBox.SelectAll();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape)
        {
            if (_vm is { IsDrawerOpen: true })
            {
                _vm.CloseDrawerCommand.Execute(null);
                e.Handled = true;
            }
            else if (PluginSearchBox.IsKeyboardFocusWithin)
            {
                if (_vm is { HasSearchText: true })
                    _vm.ClearSearchCommand.Execute(null);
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
                if (_vm is not { IsDrawerOpen: true })
                    DrawerOverlay.Visibility = Visibility.Collapsed;
            };
            DrawerBackdrop.BeginAnimation(OpacityProperty, new DoubleAnimation(DrawerBackdrop.Opacity, 0, TimeSpan.FromMilliseconds(180)) { EasingFunction = EaseOut });
            DrawerSlide.BeginAnimation(TranslateTransform.XProperty, slideOut);
        }
    }

    private void OnPickPluginColor(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: PluginSettingVm item }) return;
        if (Window.GetWindow(this) is not { } owner) return;

        var picker = new ColorPickerWindow(item.Text) { Owner = owner };
        if (picker.ShowDialog() == true) item.Text = picker.SelectedHex;
    }

    private void OnAddPluginFolder(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: PluginSettingVm item }) return;

        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = $"选择{item.Label}"
        };
        if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
            item.AddFolder(dialog.FolderName);
    }

    private void OnProbeLyricFolders(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: PluginSettingVm item }) return;

        var found = LyricsFolderProbe.Find();
        if (found.Count == 0)
        {
            ConfirmWindow.Alert(Window.GetWindow(this), "探测目录", "没找到 QQ 音乐或酷狗的歌词目录。");
            return;
        }

        var added = found.Count(path => item.AddFolder(path));
        if (added == 0)
            if (Window.GetWindow(this) is MainWindow main)
                main.ShowToast("歌词目录已经在列表里了");
            else
                ConfirmWindow.Alert(Window.GetWindow(this), "探测目录", "目录已经在列表里了。");
    }

    private void OnRemovePluginFolder(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string folder } button) return;

        for (var current = button as DependencyObject; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is FrameworkElement { DataContext: PluginSettingVm item })
            {
                item.RemoveFolder(folder);
                return;
            }
        }
    }
}
