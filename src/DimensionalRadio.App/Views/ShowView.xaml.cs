using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using DimensionalRadio.App.ViewModels;
using DimensionalRadio.Core.Show;

namespace DimensionalRadio.App.Views;

public partial class ShowView : UserControl
{
    private static readonly IEasingFunction EaseOut = new CubicEase { EasingMode = EasingMode.EaseOut };
    private static readonly IEasingFunction EaseInOut = new CubicEase { EasingMode = EasingMode.EaseInOut };
    private ShowPlazaViewModel? _plazaVm;

    public ShowView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        AttachPlaza((DataContext as ShowViewModel)?.Plaza);
        SetPlazaDrawerOpen(_plazaVm?.IsDrawerOpen == true, animate: false);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) => DetachPlaza();

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        DetachPlaza();
        if (IsLoaded) AttachPlaza((e.NewValue as ShowViewModel)?.Plaza);
    }

    private void AttachPlaza(ShowPlazaViewModel? plaza)
    {
        if (plaza is null || ReferenceEquals(_plazaVm, plaza)) return;
        _plazaVm = plaza;
        _plazaVm.PropertyChanged += OnPlazaPropertyChanged;
    }

    private void DetachPlaza()
    {
        if (_plazaVm is null) return;
        _plazaVm.PropertyChanged -= OnPlazaPropertyChanged;
        _plazaVm = null;
    }

    private void OnPlazaPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShowPlazaViewModel.IsDrawerOpen))
            SetPlazaDrawerOpen(_plazaVm?.IsDrawerOpen == true, animate: true);
    }

    private void OnPlazaCardMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_plazaVm is null || sender is not FrameworkElement { DataContext: ShowPlazaCard card }) return;
        if (IsInsideButton(e.OriginalSource as DependencyObject, sender)) return;
        _plazaVm.OpenDrawerCommand.Execute(card);
    }

    private void OnPlazaDrawerBackdropClick(object sender, MouseButtonEventArgs e) =>
        _plazaVm?.CloseDrawerCommand.Execute(null);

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

    private void SetPlazaDrawerOpen(bool open, bool animate)
    {
        if (PlazaDrawerOverlay is null || PlazaDrawerBackdrop is null || PlazaDrawerSlide is null) return;

        var duration = TimeSpan.FromMilliseconds(220);
        if (!animate)
        {
            PlazaDrawerOverlay.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            PlazaDrawerBackdrop.Opacity = open ? 1 : 0;
            PlazaDrawerSlide.X = open ? 0 : 460;
            return;
        }

        if (open)
        {
            PlazaDrawerOverlay.Visibility = Visibility.Visible;
            PlazaDrawerBackdrop.BeginAnimation(OpacityProperty, new DoubleAnimation(PlazaDrawerBackdrop.Opacity, 1, duration) { EasingFunction = EaseOut });
            PlazaDrawerSlide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(460, 0, duration) { EasingFunction = EaseOut });
        }
        else
        {
            var slideOut = new DoubleAnimation(PlazaDrawerSlide.X, 460, TimeSpan.FromMilliseconds(180)) { EasingFunction = EaseInOut };
            slideOut.Completed += (_, _) =>
            {
                if (_plazaVm is not { IsDrawerOpen: true })
                    PlazaDrawerOverlay.Visibility = Visibility.Collapsed;
            };
            PlazaDrawerBackdrop.BeginAnimation(OpacityProperty, new DoubleAnimation(PlazaDrawerBackdrop.Opacity, 0, TimeSpan.FromMilliseconds(180)) { EasingFunction = EaseOut });
            PlazaDrawerSlide.BeginAnimation(TranslateTransform.XProperty, slideOut);
        }
    }

    private void OnPreviewFrameSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged && e.NewSize.Width > 0)
            PreviewFrame.Height = e.NewSize.Width * 9 / 16;
    }

    private void OnPickVinylColor(object sender, RoutedEventArgs e)
    {
        if (DataContext is not ShowViewModel vm) return;
        if (Window.GetWindow(this) is not { } owner) return;

        var picker = new ColorPickerWindow(vm.VinylColor) { Owner = owner };
        if (picker.ShowDialog() != true) return;
        vm.SetVinylColorCommand.Execute(ShowVinylColors.Normalize(picker.SelectedHex));
    }

    /// <summary>我的演出 / 演出广场切换：新页淡入并按切换方向轻滑入。</summary>
    private void OnTabPanelVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not Grid panel || e.NewValue is not true || !IsLoaded) return;
        if (panel.RenderTransform is not TranslateTransform slide) return;

        var direction = double.TryParse(panel.Tag?.ToString(), out var d) ? d : 1;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        slide.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(direction * 28, 0, TimeSpan.FromMilliseconds(280)) { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
        panel.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)) { FillBehavior = FillBehavior.Stop });
    }

    private void OnViewPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is not ShowViewModel vm || !vm.IsPlazaTab) return;

        if (e.Key == Key.F && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            PlazaSearchBox.Focus();
            PlazaSearchBox.SelectAll();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape)
        {
            if (vm.Plaza.IsDrawerOpen)
            {
                vm.Plaza.CloseDrawerCommand.Execute(null);
                e.Handled = true;
            }
            else if (PlazaSearchBox.IsFocused)
            {
                if (vm.Plaza.HasSearchQuery)
                    vm.Plaza.ClearSearchCommand.Execute(null);
                else
                    Keyboard.ClearFocus();
                e.Handled = true;
            }
        }
    }
}
