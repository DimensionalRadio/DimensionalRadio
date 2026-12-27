using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using DimensionalRadio.App.ViewModels;

namespace DimensionalRadio.App.Views;

public partial class DashboardView : UserControl
{
    private static readonly IEasingFunction EaseOut = CreateFrozenEaseOut();
    private static readonly IEasingFunction SineInOut = CreateFrozenSineInOut();
    private DashboardViewModel? _boundVm;
    private int _auroraVersion;
    private string? _lastCoverAnimTrackKey;

    private static IEasingFunction CreateFrozenEaseOut()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        ease.Freeze();
        return ease;
    }

    private static IEasingFunction CreateFrozenSineInOut()
    {
        var ease = new SineEase { EasingMode = EasingMode.EaseInOut };
        ease.Freeze();
        return ease;
    }

    public DashboardView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += (_, _) =>
        {
            if (_boundVm is null && DataContext is DashboardViewModel vm)
            {
                _boundVm = vm;
                _boundVm.PropertyChanged += OnVmPropertyChanged;
            }
            SyncAuroraMotion();
        };
        Unloaded += (_, _) => Unhook();
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        Unhook();
        _boundVm = e.NewValue as DashboardViewModel;
        if (_boundVm is not null)
            _boundVm.PropertyChanged += OnVmPropertyChanged;
        SyncAuroraMotion();
    }

    private void Unhook()
    {
        StopAurora();
        _lastCoverAnimTrackKey = null;
        if (_boundVm is null) return;
        _boundVm.PropertyChanged -= OnVmPropertyChanged;
        _boundVm = null;
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnVmPropertyChanged(sender, e));
            return;
        }
        if (!IsLoaded || _boundVm is null) return;

        switch (e.PropertyName)
        {
            case nameof(DashboardViewModel.ScenePreview) when _boundVm.ScenePreview is not null:
                AnimateHeroScene();
                break;
            case nameof(DashboardViewModel.Cover) when _boundVm.Cover is not null:
                AnimateHeroCover();
                break;
            case nameof(DashboardViewModel.TrackTitle):
                AnimateHeroTrackText();
                break;
            case nameof(DashboardViewModel.PlaybackText):
                SyncAuroraMotion();
                break;
            case nameof(DashboardViewModel.ShowWidgetsTab) when _boundVm.ShowWidgetsTab:
                AnimateTabLayer(WidgetsTabLayer, WidgetsTabSlide);
                break;
            case nameof(DashboardViewModel.ShowOverviewTab) when _boundVm.ShowOverviewTab:
                AnimateTabLayer(OverviewTabLayer, OverviewTabSlide);
                break;
        }
    }

    private void AnimateHeroCover()
    {
        if (_boundVm is null) return;
        // 同一首歌异步补齐高清封面时原地静默替换，不再重播淡入以免画面闪动。
        var trackKey = $"{_boundVm.TrackTitle}\u0001{_boundVm.TrackArtist}";
        if (string.Equals(trackKey, _lastCoverAnimTrackKey, StringComparison.Ordinal)) return;
        _lastCoverAnimTrackKey = trackKey;

        var blurDuration = TimeSpan.FromMilliseconds(420);
        HeroBlurCover.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0.18, 0.68, blurDuration) { EasingFunction = EaseOut, FillBehavior = FillBehavior.Stop });
        HeroBlurScale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(1.06, 1.0, blurDuration) { EasingFunction = EaseOut, FillBehavior = FillBehavior.Stop });
        HeroBlurScale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(1.06, 1.0, blurDuration) { EasingFunction = EaseOut, FillBehavior = FillBehavior.Stop });

        HeroTrackCover.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0.25, 1.0, TimeSpan.FromMilliseconds(260)) { EasingFunction = EaseOut, FillBehavior = FillBehavior.Stop });
    }

    private void AnimateHeroTrackText()
    {
        var duration = TimeSpan.FromMilliseconds(220);
        HeroTrackText.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, duration) { EasingFunction = EaseOut, FillBehavior = FillBehavior.Stop });
        HeroTrackTextSlide.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(6, 0, duration) { EasingFunction = EaseOut, FillBehavior = FillBehavior.Stop });
    }

    private void SyncAuroraMotion()
    {
        if (!IsLoaded || _boundVm?.PlaybackText != "播放中")
        {
            StopAurora();
            return;
        }

        var version = ++_auroraVersion;
        StepAurora(version, HeroAuroraA, HeroAuroraAShift, minX: -120, maxX: 40, minY: -20, maxY: 110, minOpacity: 0.10, maxOpacity: 0.22);
        StepAurora(version, HeroAuroraB, HeroAuroraBShift, minX: -20, maxX: 140, minY: -100, maxY: 20, minOpacity: 0.06, maxOpacity: 0.14);
    }

    private void StepAurora(
        int version,
        UIElement orb,
        TranslateTransform shift,
        double minX,
        double maxX,
        double minY,
        double maxY,
        double minOpacity,
        double maxOpacity)
    {
        if (version != _auroraVersion || !IsLoaded) return;

        var rng = Random.Shared;
        var duration = TimeSpan.FromSeconds(5.5 + rng.NextDouble() * 4.0);
        var targetX = minX + rng.NextDouble() * (maxX - minX);
        var targetY = minY + rng.NextDouble() * (maxY - minY);
        var targetOpacity = minOpacity + rng.NextDouble() * (maxOpacity - minOpacity);

        var animX = new DoubleAnimation(targetX, duration) { EasingFunction = SineInOut };
        animX.Completed += (_, _) => StepAurora(version, orb, shift, minX, maxX, minY, maxY, minOpacity, maxOpacity);

        shift.BeginAnimation(TranslateTransform.XProperty, animX);
        shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(targetY, duration) { EasingFunction = SineInOut });
        orb.BeginAnimation(OpacityProperty, new DoubleAnimation(targetOpacity, duration) { EasingFunction = SineInOut });
    }

    private void StopAurora()
    {
        _auroraVersion++;
        HeroAuroraAShift.BeginAnimation(TranslateTransform.XProperty, null);
        HeroAuroraAShift.BeginAnimation(TranslateTransform.YProperty, null);
        HeroAuroraA.BeginAnimation(OpacityProperty, null);
        HeroAuroraBShift.BeginAnimation(TranslateTransform.XProperty, null);
        HeroAuroraBShift.BeginAnimation(TranslateTransform.YProperty, null);
        HeroAuroraB.BeginAnimation(OpacityProperty, null);
    }

    private void AnimateHeroScene()
    {
        HeroSceneImage.BeginAnimation(OpacityProperty, null);
        HeroSceneScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        HeroSceneScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);

        var duration = TimeSpan.FromMilliseconds(280);
        HeroSceneImage.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0.2, 0.68, duration) { EasingFunction = EaseOut });
        HeroSceneScale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(1.035, 1.0, duration) { EasingFunction = EaseOut });
        HeroSceneScale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(1.035, 1.0, duration) { EasingFunction = EaseOut });
    }

    private void AnimateTabLayer(UIElement layer, TranslateTransform slide)
    {
        layer.BeginAnimation(OpacityProperty, null);
        slide.BeginAnimation(TranslateTransform.YProperty, null);
        layer.Opacity = 0;
        slide.Y = 8;

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            var duration = TimeSpan.FromMilliseconds(200);
            layer.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, duration) { EasingFunction = EaseOut });
            slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(8, 0, duration) { EasingFunction = EaseOut });
        });
    }
}
