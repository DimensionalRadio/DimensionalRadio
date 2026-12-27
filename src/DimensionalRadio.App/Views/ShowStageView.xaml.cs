using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using DimensionalRadio.App.ViewModels;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Show;
using DimensionalRadio.Plugins;
using DimensionalRadio.Plugins.Shared;

namespace DimensionalRadio.App.Views;

/// <summary>演出舞台的固定画布，预览和桌面窗口共用同一份。</summary>
public partial class ShowStageView : UserControl
{
    private const int BackdropWidth = 640;
    private const int BackdropHeight = 360;
    private const double BackdropBlurRadius = 37;

    // 全息那圈放射频谱：根数、内端半径、最长到哪，都在 600 的画布坐标系里
    private const int HoloSpectrumBars = 56;
    private const double HoloSpectrumInner = 212;
    private const double HoloSpectrumMax = 246;

    // 警戒线的二十格分段进度
    private const int CrimeProgressBlocks = 20;

    private INotifyPropertyChanged? _source;
    private ImageSource? _lastCover;
    private bool _marqueePending;
    private string _lyricMarqueeText = string.Empty;
    private string _romanizationMarqueeText = string.Empty;
    private string _subtitleMarqueeText = string.Empty;
    private double _lyricMarqueeWidth = -1;
    private double _romanizationMarqueeWidth = -1;
    private double _subtitleMarqueeWidth = -1;
    private ScrollRun? _lyricRun;
    private ScrollRun? _romanizationRun;
    private ScrollRun? _subtitleRun;
    private ILyricsShowPanel? _vinylLyrics;
    private IShowPanel? _vinylSpectrum;
    private IShowPanel? _crimeSpectrum;
    private string _lastTrackKey = string.Empty;
    private string _animatedCoverTrackKey = string.Empty;
    private string _lastAnimatedLyric = string.Empty;
    private bool _pendingTrackAnimation;
    private DispatcherTimer? _trackAnimFallbackTimer;
    private int _crimeCaseNumber;
    private bool _recordSpinning;
    private double _workAreaInset = -1;
    private string? _lastStarAccent = "\u0000";
    private string? _lastVinylAccent = "\u0000";
    private string? _lastVinylColor = "\u0000";
    private string? _lastPopAccent = "\u0000";
    private StageLayout _lastLayout = (StageLayout)(-1);
    private static readonly IEasingFunction LyricEase = CreateLyricEase();

    private static IEasingFunction CreateLyricEase()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        ease.Freeze();
        return ease;
    }

    private readonly float[] _spectrumBuffer = new float[16];
    private readonly Rectangle[] _holoBars = new Rectangle[HoloSpectrumBars];
    private readonly ScaleTransform[] _holoBarScales = new ScaleTransform[HoloSpectrumBars];
    private DispatcherTimer? _spectrumTimer;
    private string? _lastHoloAccent = "\u0000";
    private Color _holoAccent = Color.FromRgb(0x8B, 0x7B, 0xFF);

    private readonly Rectangle[] _crimeProgressBlocks = new Rectangle[CrimeProgressBlocks];
    private double _crimeBandShiftX;
    private double _crimeBandPeriod = 700;
    private int _crimeProgressFilled = -1;
    private DispatcherTimer? _crimeTimer;

    private static readonly Brush CrimeProgressOnBrush = Frozen(new SolidColorBrush(Color.FromRgb(0xF5, 0xC8, 0x00)));
    private static readonly Brush CrimeProgressOffBrush = Frozen(new SolidColorBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF)));

    private static Brush Frozen(Brush brush)
    {
        brush.Freeze();
        return brush;
    }

    private sealed class ScrollRun
    {
        public DispatcherTimer Timer = null!;
        public DateTime StartedAt;
        public TimeSpan Duration;
        public double MaxOffset;
    }

    /// <summary>预览页只要静态构图，不在主线程重复跑封面呼吸动画。</summary>
    public bool IsPreview { get; set; }

    public ShowStageView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Bind();
        LyricMarquee.SizeChanged += (_, _) => ScheduleMarquees();
        RomanizationMarquee.SizeChanged += (_, _) => ScheduleMarquees();
        SubtitleMarquee.SizeChanged += (_, _) => ScheduleMarquees();
        Loaded += (_, _) =>
        {
            if (_source is null && DataContext is not null) Bind();
            ScheduleMarquees();
            BuildVinylGrooves();
            BuildHoloSpectrum();
            BuildCrimeBand();
            BuildCrimeProgress();
            BuildMeteors();
            ApplyWorkAreaInset();
            UpdatePresetLayout();
            UpdateRecordRotation();
            SyncHoloArcs();
            SyncHoloSpectrumTimer();
            SyncCrimeTimer();
            SyncStagePulse();
            CacheShadowedElements(this);
        };
        Unloaded += (_, _) =>
        {
            DetachSource();
            StopMarquees();
            _trackAnimFallbackTimer?.Stop();
            _trackAnimFallbackTimer = null;
            _pendingTrackAnimation = false;
            _animatedCoverTrackKey = string.Empty;
            _spectrumTimer?.Stop();
            _spectrumTimer = null;
            _crimeTimer?.Stop();
            _crimeTimer = null;
            ((Storyboard)Resources["StagePulse"]).Stop(this);
            HoloArcOuter.BeginAnimation(RotateTransform.AngleProperty, null);
            HoloArcInner.BeginAnimation(RotateTransform.AngleProperty, null);
            VinylRecordRotation.BeginAnimation(RotateTransform.AngleProperty, null);
            HoloCoverScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            HoloCoverScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            HoloCoverHost.BeginAnimation(OpacityProperty, null);
            CrimeCover.BeginAnimation(OpacityProperty, null);
            PopCoverScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            PopCoverScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            PopCoverGroup.BeginAnimation(OpacityProperty, null);
            HoloLyricText.BeginAnimation(OpacityProperty, null);
            HoloLyricSlide.BeginAnimation(TranslateTransform.YProperty, null);
            CrimeLyricText.BeginAnimation(OpacityProperty, null);
            CrimeLyricSlide.BeginAnimation(TranslateTransform.YProperty, null);
            PopLyricText.BeginAnimation(OpacityProperty, null);
            PopLyricSlide.BeginAnimation(TranslateTransform.YProperty, null);
            _recordSpinning = false;
            MeteorLayer.Children.Clear();
            DisposePluginPanels();
        };
    }

    /// <summary>退订舞台数据源，宿主丢引用前调用，避免事件把已经不需要的视图一直留住。</summary>
    public void DetachSource()
    {
        if (_source is not null)
        {
            _source.PropertyChanged -= OnSourcePropertyChanged;
            _source = null;
        }
        CustomScene.Source = null;
        PanelSource = null;
    }

    /// <summary>桌面舞台的 DataContext 是快照，这里放快照背后的 ShowViewModel，用来听插件装卸。</summary>
    public object? PanelSource
    {
        get => _panelSource;
        set
        {
            if (_panelSource is INotifyPropertyChanged old) old.PropertyChanged -= OnPanelSourcePropertyChanged;
            _panelSource = value;
            if (_panelSource is INotifyPropertyChanged added) added.PropertyChanged += OnPanelSourcePropertyChanged;
            CustomScene.PanelSource = value;
        }
    }

    private object? _panelSource;

    private void OnPanelSourcePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShowViewModel.ShowPanelsRevision)) RefreshPluginPanels();
    }

    private void RefreshPluginPanels()
    {
        var wantsPanels = IsVinyl || CurrentLayout == StageLayout.Crime;
        if (!wantsPanels || !IsLoaded) return;

        DisposePluginPanels();
        InitializePluginPanels();
    }

    private void Bind()
    {
        if (_source is not null)
            _source.PropertyChanged -= OnSourcePropertyChanged;

        _source = DataContext as INotifyPropertyChanged;
        if (_source is not null)
            _source.PropertyChanged += OnSourcePropertyChanged;

        // 自定义版式渲染器也要接同一份数据源，否则桌面舞台拿不到封面、歌名和歌词，只画出空壳。
        CustomScene.Source = _source;
        CustomScene.PanelSource = _panelSource;

        ScheduleMarquees();
        UpdateBackdrop();
        UpdateStarTint();
        UpdateVinylTint();
        UpdateHoloTint();
        UpdatePopTint();
        UpdatePresetLayout();
        SyncCrimeTimer();
        AnimateTrackChange();
    }

    private void OnSourcePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == "Cover")
        {
            UpdateBackdrop();
            UpdateStarTint();
            UpdateVinylTint();
            UpdatePopTint();
            (_vinylSpectrum as IShowPanelRefresh)?.Refresh();

            if (_pendingTrackAnimation && HasCurrentCover)
            {
                _pendingTrackAnimation = false;
                _trackAnimFallbackTimer?.Stop();
                _animatedCoverTrackKey = CurrentTitle;
                PlayTrackChangeAnimation();
            }
            else if (!IsPreview && HasCurrentCover &&
                     !string.Equals(_animatedCoverTrackKey, CurrentTitle, StringComparison.Ordinal))
            {
                _animatedCoverTrackKey = CurrentTitle;
                PlayCoverFadeIn();
            }
        }

        // 主色在封面上报之后才落值，单独听一次，别等下次切歌。
        if (e.PropertyName == "CoverAccentHex")
        {
            UpdateStarTint();
            UpdateVinylTint();
            UpdateHoloTint();
            UpdatePopTint();
        }

        if (e.PropertyName == "VinylColor")
            UpdateVinylTint();

        if (e.PropertyName == "SpectrumStyle")
            ApplySpectrumStyle();

        if (e.PropertyName is "ShowName" or "IsVinyl" or "Layout")
        {
            UpdatePresetLayout();
            SyncHoloArcs();
            SyncCrimeTimer();
            SyncStagePulse();
        }

        if (e.PropertyName == "Scene" && CurrentLayout == StageLayout.Custom)
            UpdatePresetLayout();

        // 插件装卸后重挂唱片、警戒线的面板；装回来了提示就消失，卸掉了提示就出来。
        if (e.PropertyName == nameof(ShowViewModel.ShowPanelsRevision))
            RefreshPluginPanels();

        if (e.PropertyName == "Title")
            AnimateTrackChange();

        if (e.PropertyName == "BeatPulse")
        {
            _crimeLastBeatTick = Environment.TickCount64;
            if (!IsVinyl && CurrentLayout == StageLayout.Classic) UpdateStarGlowPulse();
            if (!IsVinyl && CurrentLayout == StageLayout.Crime) UpdateCrimeCoverPulse();
            if (!IsVinyl && CurrentLayout == StageLayout.Holo) UpdateHoloRingPulse();
            if (!IsVinyl && CurrentLayout == StageLayout.Pop) UpdatePopPulse();
        }

        // 桌面舞台每 33ms 推一份新频谱；警戒线由舞台线程自己的定时器按它连续呼吸，这里只记新鲜度
        if (e.PropertyName == "Spectrum" && !IsVinyl && CurrentLayout == StageLayout.Crime)
            _crimeLastSpectrumTick = Environment.TickCount64;

        if (e.PropertyName == "IsPlaying")
        {
            UpdateRecordRotation();
            SyncHoloArcs();
            SyncHoloSpectrumTimer();
            SyncCrimeTimer();
            SyncStagePulse();
        }

        if (e.PropertyName == "LyricsPanel")
            RenderVinylLyrics();

        if (e.PropertyName == "LyricText")
            AnimateLyricChange();

        if (e.PropertyName is "LyricText" or "LyricRomanization" or "LyricTranslation" or "IsLyricVisible" or "IsRomanizationVisible" or "IsTranslationVisible" or "ContentScale")
            ScheduleMarquees();
    }

    private bool IsVinyl => _source switch
    {
        ShowViewModel viewModel => viewModel.IsVinyl,
        StageSnapshot snapshot => snapshot.IsVinyl,
        _ => false
    };

    private ShowScene? CurrentScene => _source switch
    {
        ShowViewModel viewModel => viewModel.Scene,
        StageSnapshot snapshot => snapshot.Scene,
        _ => null
    };

    private void UpdateCustomScene()
    {
        var scene = CurrentScene?.Clone();
        scene?.SplitCombinedHeaders();
        CustomScene.Scene = scene;
        CustomScene.UseSampleText = false;
    }

    private string CurrentTitle => _source switch
    {
        ShowViewModel viewModel => viewModel.Title,
        StageSnapshot snapshot => snapshot.Title,
        _ => string.Empty
    };

    private string CurrentLyricText => _source switch
    {
        ShowViewModel viewModel => viewModel.LyricText,
        StageSnapshot snapshot => snapshot.LyricText,
        _ => string.Empty
    };

    private LyricsPanelFrame? CurrentLyricsPanel => _source switch
    {
        ShowViewModel viewModel => viewModel.LyricsPanel,
        StageSnapshot snapshot => snapshot.LyricsPanel,
        _ => null
    };

    private bool HasCurrentCover => _source switch
    {
        ShowViewModel viewModel => viewModel.Cover is not null,
        StageSnapshot snapshot => snapshot.Cover is not null,
        _ => false
    };

    private bool CurrentPlaying => _source switch
    {
        ShowViewModel viewModel => viewModel.IsPlaying,
        StageSnapshot snapshot => snapshot.IsPlaying,
        _ => false
    };

    private string CurrentSpectrumStyle => _source switch
    {
        ShowViewModel viewModel => viewModel.SpectrumStyle,
        StageSnapshot snapshot => snapshot.SpectrumStyle,
        _ => SpectrumStyleCatalog.DefaultShowStyleName
    };

    private void ApplySpectrumStyle()
    {
        if (_vinylSpectrum is IShowPanelStyle vinyl) vinyl.SetStyle(CurrentSpectrumStyle);
        if (_crimeSpectrum is IShowPanelStyle crime) crime.SetStyle(CurrentSpectrumStyle);

        // 警戒线的频谱染成主题黄，跟进度条和标尺一套色
        if (_crimeSpectrum is IShowPanelAccent accent) accent.SetAccent("#F5C800");
    }

    /// <summary>
    /// 把任务栏让出来：画布还是铺满整屏，但内容按工作区高度往上收，
    /// 底部频谱压不到任务栏底下。预览是 16:9 的，不收。
    /// </summary>
    private void ApplyWorkAreaInset()
    {
        if (IsPreview) return;

        var screenHeight = SystemParameters.PrimaryScreenHeight;
        var workHeight = SystemParameters.WorkArea.Height;
        if (screenHeight <= 0 || workHeight <= 0)
            return;

        var inset = Math.Max(0, screenHeight - workHeight) * 900 / screenHeight;
        if (Math.Abs(inset - _workAreaInset) < 0.5) return;
        _workAreaInset = inset;

        VinylSpectrumLayer.Margin = new Thickness(0, 0, 0, inset);
        VinylContent.Margin = new Thickness(86, 48, 86, 132 + inset);
        StarContent.Margin = new Thickness(86, 60, 86, 72 + inset);
        HoloContent.Margin = new Thickness(86, 60, 86, 72 + inset);
        CrimeContent.Margin = new Thickness(86, 60, 86, 72 + inset);
        PopContent.Margin = new Thickness(86, 60, 86, 72 + inset);
    }

    private StageLayout CurrentLayout => _source switch
    {
        ShowViewModel viewModel => viewModel.Layout,
        StageSnapshot snapshot => snapshot.Layout,
        _ => StageLayout.Classic
    };

    private void UpdatePresetLayout()
    {
        var vinyl = IsVinyl;
        var layout = CurrentLayout;

        if (layout != _lastLayout)
        {
            _lastLayout = layout;
            RadioLog.Info($"舞台版式：{(vinyl ? "唱片" : layout.ToString())}");
        }

        StarOrbit.Visibility = !vinyl && layout == StageLayout.Classic ? Visibility.Visible : Visibility.Collapsed;
        StarContent.Visibility = !vinyl && layout == StageLayout.Classic ? Visibility.Visible : Visibility.Collapsed;

        HoloContent.Visibility = !vinyl && layout == StageLayout.Holo ? Visibility.Visible : Visibility.Collapsed;
        CrimeContent.Visibility = !vinyl && layout == StageLayout.Crime ? Visibility.Visible : Visibility.Collapsed;
        CrimeBackdrop.Visibility = CrimeContent.Visibility;
        PopContent.Visibility = !vinyl && layout == StageLayout.Pop ? Visibility.Visible : Visibility.Collapsed;
        VinylContent.Visibility = vinyl ? Visibility.Visible : Visibility.Collapsed;

        var custom = !vinyl && layout == StageLayout.Custom && CurrentScene is not null;
        CustomContent.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
        if (custom) UpdateCustomScene();
        else CustomScene.Scene = null;

        // 天气和曲目彩蛋是内置套装自带的，自定义版式不掺这些东西，免得和用户摆的元素打架。
        var fxVisibility = custom ? Visibility.Collapsed : Visibility.Visible;
        ShowEffectsLayer.Visibility = fxVisibility;
        SongEmblemFxLayer.Visibility = fxVisibility;
        ClockFxLayer.Visibility = fxVisibility;
        TreasureFxLayer.Visibility = fxVisibility;
        RewriteFxLayer.Visibility = fxVisibility;

        // 唱片嵌歌词和频谱，警戒线只嵌频谱，别的版式把插件面板收掉
        var wantsPanels = vinyl || layout == StageLayout.Crime;
        if (wantsPanels && IsLoaded) InitializePluginPanels();
        if (!wantsPanels) DisposePluginPanels();

        SyncHoloSpectrumTimer();
        UpdateRecordRotation();
        UpdateVinylTint();
    }

    /// <summary>星轨上斜着滑下来的流星，十来条，角度长度速度各自随机，别排成队。</summary>
    private void BuildMeteors()
    {
        MeteorLayer.Children.Clear();

        var random = new Random();

        for (var index = 0; index < 8; index++)
        {
            // 跟水平线的夹角，越陡掉得越直
            var angle = 32 + random.NextDouble() * 10;
            var radians = angle * Math.PI / 180;
            var fall = Math.Sin(radians);
            var slide = Math.Cos(radians);

            var thickness = 2.0 + random.NextDouble() * 1.2;
            var length = 110 + random.NextDouble() * 130;
            var startX = -600 + random.NextDouble() * 2000;
            var startY = -640 + random.NextDouble() * 580;

            // 落到画面下沿外面为止，走多远由起点高度和角度倒推
            var distance = (1180 - startY) / fall;
            var duration = TimeSpan.FromSeconds(4.2 + random.NextDouble() * 2.6);
            var delay = TimeSpan.FromSeconds(random.NextDouble() * 13);
            var peak = 0.45 + random.NextDouble() * 0.4;

            var beam = new Grid { Width = length, Height = thickness, Opacity = 0 };
            beam.Children.Add(new Rectangle
            {
                RadiusX = thickness * 0.5,
                RadiusY = thickness * 0.5,
                Fill = Frozen(new LinearGradientBrush
                {
                    StartPoint = new Point(0, 0.5),
                    EndPoint = new Point(1, 0.5),
                    GradientStops =
                    {
                        new GradientStop(Color.FromArgb(0x00, 0xCF, 0xE5, 0xFF), 0),
                        new GradientStop(Color.FromArgb(0x5C, 0xCF, 0xE5, 0xFF), 0.62),
                        new GradientStop(Color.FromArgb(0xE6, 0xF2, 0xF9, 0xFF), 1)
                    }
                })
            });
            beam.Children.Add(new Ellipse
            {
                Width = thickness + 2,
                Height = thickness + 2,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Fill = Frozen(new SolidColorBrush(Color.FromRgb(0xF2, 0xF9, 0xFF)))
            });

            // 绕线的左端转，亮头正好指在落下去的方向
            var flight = new TranslateTransform();
            beam.RenderTransform = new TransformGroup
            {
                Children = { new RotateTransform(angle), flight }
            };
            beam.RenderTransformOrigin = new Point(0, 0.5);
            Canvas.SetLeft(beam, startX);
            Canvas.SetTop(beam, startY);
            MeteorLayer.Children.Add(beam);

            flight.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, slide * distance, duration)
            {
                BeginTime = delay,
                RepeatBehavior = RepeatBehavior.Forever
            });
            flight.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, fall * distance, duration)
            {
                BeginTime = delay,
                RepeatBehavior = RepeatBehavior.Forever
            });

            var fade = new DoubleAnimationUsingKeyFrames
            {
                BeginTime = delay,
                Duration = duration,
                RepeatBehavior = RepeatBehavior.Forever
            };
            fade.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(0)));
            fade.KeyFrames.Add(new LinearDoubleKeyFrame(peak, KeyTime.FromPercent(0.12)));
            fade.KeyFrames.Add(new LinearDoubleKeyFrame(peak, KeyTime.FromPercent(0.72)));
            fade.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
            beam.BeginAnimation(OpacityProperty, fade);
        }
    }

    private long _crimeFrameTick;
    private long _crimeLastBeatTick;
    private long _crimeLastSpectrumTick;
    private double _crimeEnergy;
    private double _crimePulse;

    /// <summary>警戒线用舞台线程自己的 60fps 定时器驱动，主线程忙（点插件/切面板）时不跟着卡顿。</summary>
    private void SyncCrimeTimer()
    {
        var active = !IsPreview && IsLoaded && !IsVinyl && CurrentLayout == StageLayout.Crime && CurrentPlaying;
        if (!active)
        {
            _crimeTimer?.Stop();
            _crimeFrameTick = 0;
            return;
        }

        if (_crimeTimer is null)
        {
            _crimeTimer = new DispatcherTimer(DispatcherPriority.Render)
            {
                Interval = TimeSpan.FromMilliseconds(16)
            };
            _crimeTimer.Tick += (_, _) => UpdateCrimeCoverPulse();
        }

        if (!_crimeTimer.IsEnabled) _crimeTimer.Start();
    }

    /// <summary>
    /// 警戒线的封面和警戒带跟着音频动：鼓点给瞬时脉冲，整段混音能量给连续呼吸。
    /// 脉冲与能量在这里本地平滑衰减，外部推送短暂中断（切界面、点其他插件）也不会突然僵住。
    /// </summary>
    private void UpdateCrimeCoverPulse()
    {
        var now = Environment.TickCount64;
        var seconds = _crimeFrameTick == 0
            ? 0.016
            : Math.Clamp((now - _crimeFrameTick) / 1000.0, 0.004, 0.1);
        _crimeFrameTick = now;

        if (CurrentPlaying)
        {
            // 鼓点新鲜时取外部脉冲；推送断了就按原来的速度自己衰减
            if (now - _crimeLastBeatTick <= 110)
            {
                var incoming = CurrentBeatPulse;
                if (incoming > _crimePulse) _crimePulse = incoming;
            }
            _crimePulse = Math.Max(0, _crimePulse - 0.075 * (seconds / 0.016));

            // 频谱每 33ms 推一份（静音推空数组）；只有主线程被点击/切面板卡住超过 400ms 没更新时，
            // 才按慢衰减兜底，别让短暂停顿把能量直接抽空，看起来就像慢了一下
            if (now - _crimeLastSpectrumTick <= 400)
            {
                var rawEnergy = CurrentSpectrumEnergy();
                var blend = 1 - Math.Exp(-seconds / 0.14);
                _crimeEnergy += (rawEnergy - _crimeEnergy) * blend;
            }
            else
            {
                _crimeEnergy *= Math.Exp(-seconds / 0.6);
            }
        }
        else
        {
            _crimePulse = 0;
            _crimeEnergy = 0;
        }

        var scale = 1 + Math.Min(0.07, _crimePulse * 0.045 + _crimeEnergy * 0.03);
        CrimeCoverScale.ScaleX = scale;
        CrimeCoverScale.ScaleY = scale;

        // 高能段闪一个 ALERT，像现场设备在报警
        var glow = Math.Max(_crimePulse, _crimeEnergy * 0.85);
        CrimeAlert.Opacity = glow > 0.55 ? Math.Min(1.0, (glow - 0.55) * 3.5) : 0.0;

        // 警戒带匀速滚，鼓点 / 能量轻轻推一截；速度收着点，别显得慌
        _crimeBandShiftX -= (42 + _crimePulse * 85 + _crimeEnergy * 45) * seconds;
        if (_crimeBandShiftX <= -_crimeBandPeriod) _crimeBandShiftX += _crimeBandPeriod;
        CrimeBandShift.X = _crimeBandShiftX;

        UpdateCrimeProgress();
    }

    /// <summary>把当前 16 段频谱电平压成 0-1 的连续能量；没有频谱源（如预览）就按 0 算。</summary>
    private double CurrentSpectrumEnergy()
    {
        if (_source is not StageSnapshot snapshot || snapshot.Spectrum is not { Length: > 0 } spectrum) return 0;

        double sum = 0;
        for (var i = 0; i < spectrum.Length; i++)
            sum += Math.Clamp(spectrum[i], 0f, 1f);

        var average = sum / spectrum.Length;
        return Math.Clamp((average - 0.05) / 0.5, 0, 1);
    }

    /// <summary>量一下滚动文字一圈多长，循环位移就按这个走。</summary>
    private void BuildCrimeBand()
    {
        CrimeBandText.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        _crimeBandPeriod = Math.Max(1, CrimeBandText.DesiredSize.Width / 4);
    }

    /// <summary>二十格分段进度，按比例点亮。</summary>
    private void BuildCrimeProgress()
    {
        if (CrimeProgress.Children.Count > 0) return;

        for (var index = 0; index < CrimeProgressBlocks; index++)
        {
            var block = new Rectangle
            {
                Height = 8,
                Fill = CrimeProgressOffBrush,
                IsHitTestVisible = false
            };

            Canvas.SetTop(block, 3);
            CrimeProgress.Children.Add(block);
            _crimeProgressBlocks[index] = block;
        }

        CrimeProgress.SizeChanged += (_, _) => LayoutCrimeProgress();
        LayoutCrimeProgress();
    }

    /// <summary>格子宽度跟着容器走，不然定宽会溢到总时长那边压字。</summary>
    private void LayoutCrimeProgress()
    {
        var width = CrimeProgress.ActualWidth;
        if (width <= 1) return;

        var step = width / CrimeProgressBlocks;
        for (var index = 0; index < CrimeProgressBlocks; index++)
        {
            _crimeProgressBlocks[index].Width = Math.Max(2, step - 4);
            Canvas.SetLeft(_crimeProgressBlocks[index], index * step);
        }
    }

    private void UpdateCrimeProgress()
    {
        if (_crimeProgressBlocks[0] is null) return;

        var fraction = _source switch
        {
            ShowViewModel viewModel => viewModel.Progress.Fraction,
            StageSnapshot snapshot => snapshot.Progress.Fraction,
            _ => 0.0
        };

        // 往上取整再兜一格：只要播起来就点亮第一格，别等到百分之几才有反应
        var filled = fraction <= 0 ? 0 : Math.Clamp((int)Math.Ceiling(fraction * CrimeProgressBlocks), 1, CrimeProgressBlocks);
        if (filled == _crimeProgressFilled) return;

        _crimeProgressFilled = filled;
        for (var index = 0; index < CrimeProgressBlocks; index++)
            _crimeProgressBlocks[index].Fill = index < filled ? CrimeProgressOnBrush : CrimeProgressOffBrush;
    }

    /// <summary>星轨封面背后那圈光晕随鼓点轻呼吸，幅度压克制，不破坏安静气质。</summary>
    private void UpdateStarGlowPulse()
    {
        var scale = 1 + CurrentBeatPulse * 0.04;
        StarGlowScale.ScaleX = scale;
        StarGlowScale.ScaleY = scale;
    }

    /// <summary>全息主环跟鼓点一起胀缩，幅度比封面大一点，看起来更像仪表在扫。</summary>
    private void UpdateHoloRingPulse()
    {
        var pulse = CurrentBeatPulse;
        var scale = 1 + pulse * 0.05;
        HoloRingScale.ScaleX = scale;
        HoloRingScale.ScaleY = scale;
    }

    /// <summary>波普封面背后两块错位色块跟着鼓点向反方向弹开，封面轻微推近。</summary>
    private void UpdatePopPulse()
    {
        var pulse = CurrentBeatPulse;
        PopBlockPrimaryShift.X = pulse * 10;
        PopBlockPrimaryShift.Y = pulse * 10;
        PopBlockSecondaryShift.X = -pulse * 10;
        PopBlockSecondaryShift.Y = -pulse * 10;

        var scale = 1 + pulse * 0.035;
        PopCoverScale.ScaleX = scale;
        PopCoverScale.ScaleY = scale;
    }

    private double CurrentBeatPulse => _source switch
    {
        ViewModels.ShowViewModel viewModel => viewModel.BeatPulse,
        StageSnapshot snapshot => snapshot.BeatPulse,
        _ => 0.0
    };

    private string? CurrentCoverAccentHex => _source switch
    {
        ShowViewModel viewModel => viewModel.CoverAccentHex,
        StageSnapshot snapshot => snapshot.CoverAccentHex,
        _ => null
    };

    private string CurrentVinylColor => _source switch
    {
        ShowViewModel viewModel => viewModel.VinylColor,
        StageSnapshot snapshot => snapshot.VinylColor,
        _ => ShowVinylColors.Default
    };

    /// <summary>星轨封面光晕跟随封面主色，无主色时退回默认冰蓝。</summary>
    private void UpdateStarTint()
    {
        var hex = CurrentCoverAccentHex;
        if (string.Equals(hex, _lastStarAccent, StringComparison.OrdinalIgnoreCase)) return;

        _lastStarAccent = hex;
        var accent = ParseHex(hex) ?? Color.FromRgb(0x8E, 0xC8, 0xFF);

        var glow = new RadialGradientBrush();
        glow.GradientStops.Add(new GradientStop(WithAlpha(accent, 0x66), 0));
        glow.GradientStops.Add(new GradientStop(WithAlpha(accent, 0x22), 0.55));
        glow.GradientStops.Add(new GradientStop(WithAlpha(accent, 0x00), 1));
        glow.Freeze();
        CoverGlow.Fill = glow;
    }

    /// <summary>
    /// 默认白胶仍跟封面主色走，旧演出看起来不变。
    /// 用户改过盘面颜色后，按所选颜色画盘，沟槽跟着深浅盘换对比色。
    /// </summary>
    private void UpdateVinylTint()
    {
        var vinylHex = ShowVinylColors.Normalize(CurrentVinylColor);
        var accentHex = CurrentCoverAccentHex;
        if (string.Equals(vinylHex, _lastVinylColor, StringComparison.OrdinalIgnoreCase)
            && string.Equals(accentHex, _lastVinylAccent, StringComparison.OrdinalIgnoreCase))
            return;

        _lastVinylColor = vinylHex;
        _lastVinylAccent = accentHex;

        var brush = new RadialGradientBrush { Center = new Point(0.32, 0.26), RadiusX = 0.86, RadiusY = 0.86 };
        Color discColor;
        if (ShowVinylColors.IsDefault(vinylHex))
        {
            var accent = ParseHex(accentHex);
            AddVinylStop(brush, 0, 0xFC, 0xFA, 0xFE, accent, 0.14);
            AddVinylStop(brush, 0.46, 0xF1, 0xED, 0xF6, accent, 0.26);
            AddVinylStop(brush, 0.82, 0xDC, 0xD7, 0xE4, accent, 0.38);
            AddVinylStop(brush, 0.97, 0xC3, 0xBC, 0xD0, accent, 0.50);
            AddVinylStop(brush, 1, 0xAD, 0xA5, 0xBE, accent, 0.58);
            discColor = Color.FromRgb(0xF1, 0xED, 0xF6);
        }
        else
        {
            discColor = ParseHex(vinylHex) ?? Color.FromRgb(0xF1, 0xED, 0xF6);
            brush.GradientStops.Add(new GradientStop(MixVinyl(discColor, Colors.White, 0.28), 0));
            brush.GradientStops.Add(new GradientStop(discColor, 0.46));
            brush.GradientStops.Add(new GradientStop(MixVinyl(discColor, Colors.Black, 0.18), 0.82));
            brush.GradientStops.Add(new GradientStop(MixVinyl(discColor, Colors.Black, 0.32), 0.97));
            brush.GradientStops.Add(new GradientStop(MixVinyl(discColor, Colors.Black, 0.46), 1));
        }

        brush.Freeze();
        VinylDiscFace.Fill = brush;
        UpdateVinylGrooves(discColor);
    }

    private static Color MixVinyl(Color from, Color to, double amount)
    {
        amount = Math.Clamp(amount, 0, 1);
        return Color.FromRgb(
            (byte)Math.Round(from.R + (to.R - from.R) * amount),
            (byte)Math.Round(from.G + (to.G - from.G) * amount),
            (byte)Math.Round(from.B + (to.B - from.B) * amount));
    }

    private static double VinylLuminance(Color color) => 0.299 * color.R + 0.587 * color.G + 0.114 * color.B;

    /// <summary>环、光晕、频谱、HUD 弧全跟封面主色走，切歌时整套换色。没有主色就退回原来那套紫。</summary>
    private void UpdateHoloTint()
    {
        var hex = CurrentCoverAccentHex;
        if (string.Equals(hex, _lastHoloAccent, StringComparison.OrdinalIgnoreCase)) return;

        _lastHoloAccent = hex;
        _holoAccent = ParseHex(hex) ?? Color.FromRgb(0x8B, 0x7B, 0xFF);

        var accent = _holoAccent;
        var bright = Lighten(accent, 0.45);

        HoloRingLine.Stroke = new SolidColorBrush(bright);
        HoloRingInner.Stroke = new SolidColorBrush(WithAlpha(bright, 0x86));

        var glow = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
        glow.GradientStops.Add(new GradientStop(bright, 0));
        glow.GradientStops.Add(new GradientStop(accent, 0.55));
        glow.GradientStops.Add(new GradientStop(bright, 1));
        glow.Freeze();
        HoloRingGlow.Stroke = glow;

        HoloArcOuterRing.Stroke = new SolidColorBrush(WithAlpha(bright, 0x66));
        HoloArcInnerRing.Stroke = new SolidColorBrush(WithAlpha(bright, 0x3D));

        var halo = new RadialGradientBrush();
        halo.GradientStops.Add(new GradientStop(WithAlpha(accent, 0x3A), 0));
        halo.GradientStops.Add(new GradientStop(WithAlpha(accent, 0x18), 0.62));
        halo.GradientStops.Add(new GradientStop(WithAlpha(accent, 0x00), 1));
        halo.Freeze();
        HoloHalo.Fill = halo;

        var spectrum = BuildSpectrumBrush(accent);
        foreach (var bar in _holoBars)
            if (bar is not null) bar.Fill = spectrum;
    }

    /// <summary>波普的主色块、状态点与进度条跟封面主色联动，无主色时退回默认蓝。</summary>
    private void UpdatePopTint()
    {
        var hex = CurrentCoverAccentHex;
        if (string.Equals(hex, _lastPopAccent, StringComparison.OrdinalIgnoreCase)) return;

        _lastPopAccent = hex;
        var accent = ParseHex(hex) ?? Color.FromRgb(0x25, 0x63, 0xEB);
        var bright = Lighten(accent, 0.35);

        var primaryBrush = Frozen(new SolidColorBrush(accent));
        PopBlockPrimary.Background = primaryBrush;
        PopStatusDot.Fill = primaryBrush;

        var progressBrush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0) };
        progressBrush.GradientStops.Add(new GradientStop(accent, 0));
        progressBrush.GradientStops.Add(new GradientStop(bright, 1));
        progressBrush.Freeze();
        PopProgressFill.Fill = progressBrush;
    }

    private static LinearGradientBrush BuildSpectrumBrush(Color accent)
    {
        var bright = Lighten(accent, 0.45);

        var brush = new LinearGradientBrush { StartPoint = new Point(0, 1), EndPoint = new Point(0, 0) };
        brush.GradientStops.Add(new GradientStop(WithAlpha(bright, 0xD8), 0));
        brush.GradientStops.Add(new GradientStop(WithAlpha(bright, 0x36), 0.52));
        brush.GradientStops.Add(new GradientStop(WithAlpha(bright, 0x00), 1));
        brush.Freeze();
        return brush;
    }

    private static Color Lighten(Color color, double amount) => Color.FromRgb(
        (byte)Math.Round(color.R + (255 - color.R) * amount),
        (byte)Math.Round(color.G + (255 - color.G) * amount),
        (byte)Math.Round(color.B + (255 - color.B) * amount));

    private static Color WithAlpha(Color color, byte alpha) =>
        Color.FromArgb(alpha, color.R, color.G, color.B);

    private static void AddVinylStop(RadialGradientBrush brush, double offset, byte r, byte g, byte b,
        Color? accent, double amount)
    {
        var baseColor = Color.FromRgb(r, g, b);
        var color = accent is { } a
            ? Color.FromRgb(
                (byte)Math.Round(baseColor.R + (a.R - baseColor.R) * amount),
                (byte)Math.Round(baseColor.G + (a.G - baseColor.G) * amount),
                (byte)Math.Round(baseColor.B + (a.B - baseColor.B) * amount))
            : baseColor;

        brush.GradientStops.Add(new GradientStop(color, offset));
    }

    private static Color? ParseHex(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return null;

        try
        {
            return ColorConverter.ConvertFromString(hex) is Color color ? color : null;
        }
        catch
        {
            return null;
        }
    }

    private void InitializePluginPanels()
    {
        var createPanel = DataContext switch
        {
            ShowViewModel viewModel => viewModel.CreateShowPanel,
            StageSnapshot snapshot => snapshot.PanelFactory,
            _ => null
        };
        if (createPanel is null) return;

        var vinyl = IsVinyl;
        var crime = !vinyl && CurrentLayout == StageLayout.Crime;

        // 歌词与底部频谱只有唱片用得上；切到警戒线时顺手把唱片面板释放掉
        if (vinyl)
        {
            if (_vinylLyrics is null)
            {
                _vinylLyrics = createPanel("lyrics-panel") as ILyricsShowPanel;
                if (_vinylLyrics?.Content is UIElement content)
                    VinylLyricsHost.Child = content;
                VinylLyricsMissing.Visibility = _vinylLyrics is null ? Visibility.Visible : Visibility.Collapsed;
                RenderVinylLyrics();
            }

            if (_vinylSpectrum is null)
            {
                _vinylSpectrum = createPanel("spectrum");
                if (_vinylSpectrum?.Content is UIElement spectrumContent)
                    VinylSpectrumHost.Child = spectrumContent;
                VinylSpectrumMissing.Visibility = _vinylSpectrum is null ? Visibility.Visible : Visibility.Collapsed;
                ApplySpectrumStyle();
            }
        }
        else
        {
            VinylLyricsHost.Child = null;
            VinylSpectrumHost.Child = null;
            _vinylLyrics?.Dispose();
            _vinylSpectrum?.Dispose();
            _vinylLyrics = null;
            _vinylSpectrum = null;
        }

        // 警戒线底部的频谱直接借插件那套，跟唱片用的是同一个面板工厂、不同实例
        if (crime)
        {
            if (_crimeSpectrum is null)
            {
                _crimeSpectrum = createPanel("spectrum");
                if (_crimeSpectrum?.Content is UIElement crimeSpectrumContent)
                    CrimeSpectrumHost.Child = crimeSpectrumContent;
                CrimeSpectrumHost.Visibility = _crimeSpectrum is null ? Visibility.Collapsed : Visibility.Visible;
                CrimeSpectrumMissing.Visibility = _crimeSpectrum is null ? Visibility.Visible : Visibility.Collapsed;
                ApplySpectrumStyle();
            }
        }
        else
        {
            CrimeSpectrumHost.Child = null;
            CrimeSpectrumHost.Visibility = Visibility.Collapsed;
            _crimeSpectrum?.Dispose();
            _crimeSpectrum = null;
        }
    }

    private void RenderVinylLyrics()
    {
        if (CurrentLyricsPanel is { } frame)
            _vinylLyrics?.Render(frame);
    }

    private void DisposePluginPanels()
    {
        VinylLyricsHost.Child = null;
        VinylSpectrumHost.Child = null;
        CrimeSpectrumHost.Child = null;
        VinylSpectrumMissing.Visibility = Visibility.Collapsed;
        CrimeSpectrumMissing.Visibility = Visibility.Collapsed;
        _vinylLyrics?.Dispose();
        _vinylSpectrum?.Dispose();
        _crimeSpectrum?.Dispose();
        _vinylLyrics = null;
        _vinylSpectrum = null;
        _crimeSpectrum = null;
    }

    private void AnimateTrackChange()
    {
        var title = CurrentTitle;
        if (title.Length == 0 || title == _lastTrackKey) return;
        _lastTrackKey = title;

        _crimeCaseNumber = Math.Max(1, _crimeCaseNumber + 1);
        CrimeCaseLabel.Text = $"CASE FILE {_crimeCaseNumber:D3}";

        if (IsPreview)
        {
            ResetCoverTransforms();
            return;
        }

        // 切歌首帧通常先报歌名、新封面晚 100~400ms 到：先等新封面到齐再播滑入/弹出动画（450ms 兜底）
        _pendingTrackAnimation = true;
        if (_trackAnimFallbackTimer is null)
        {
            _trackAnimFallbackTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
            _trackAnimFallbackTimer.Tick += (_, _) =>
            {
                _trackAnimFallbackTimer.Stop();
                if (!_pendingTrackAnimation) return;
                _pendingTrackAnimation = false;
                PlayTrackChangeAnimation();
            };
        }
        else
        {
            _trackAnimFallbackTimer.Stop();
        }
        _trackAnimFallbackTimer.Start();
    }

    private void ResetCoverTransforms()
    {
        VinylCoverSlide.BeginAnimation(TranslateTransform.XProperty, null);
        VinylCoverArt.BeginAnimation(OpacityProperty, null);
        ClassicCoverImage.BeginAnimation(OpacityProperty, null);
        HoloCoverScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        HoloCoverScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        HoloCoverHost.BeginAnimation(OpacityProperty, null);
        CrimeCover.BeginAnimation(OpacityProperty, null);
        PopCoverScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        PopCoverScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        PopCoverGroup.BeginAnimation(OpacityProperty, null);

        VinylCoverSlide.X = 0;
        VinylCoverArt.Opacity = 1;
        ClassicCoverImage.Opacity = 1;
        HoloCoverScale.ScaleX = 1;
        HoloCoverScale.ScaleY = 1;
        HoloCoverHost.Opacity = 1;
        CrimeCover.Opacity = 1;
        PopCoverScale.ScaleX = 1;
        PopCoverScale.ScaleY = 1;
        PopCoverGroup.Opacity = 1;
    }

    private void PlayTrackChangeAnimation()
    {
        ResetCoverTransforms();

        if (IsVinyl)
        {
            VinylCoverSlide.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(300, 0, TimeSpan.FromMilliseconds(680))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                });
            VinylCoverArt.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0.25, 1, TimeSpan.FromMilliseconds(360)));
            return;
        }

        switch (CurrentLayout)
        {
            case StageLayout.Classic:
                ClassicCoverImage.BeginAnimation(OpacityProperty,
                    new DoubleAnimation(0.28, 1, TimeSpan.FromMilliseconds(260)) { EasingFunction = LyricEase });
                break;
            case StageLayout.Holo:
            {
                var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
                var scale = new DoubleAnimation(0.92, 1, TimeSpan.FromMilliseconds(320)) { EasingFunction = ease };
                HoloCoverScale.BeginAnimation(ScaleTransform.ScaleXProperty, scale);
                HoloCoverScale.BeginAnimation(ScaleTransform.ScaleYProperty, scale);
                HoloCoverHost.BeginAnimation(OpacityProperty,
                    new DoubleAnimation(0.4, 1, TimeSpan.FromMilliseconds(260)));
                break;
            }
            case StageLayout.Crime:
                CrimeCover.BeginAnimation(OpacityProperty,
                    new DoubleAnimation(0.45, 1, TimeSpan.FromMilliseconds(280)));
                break;
            case StageLayout.Pop:
            {
                var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
                var scale = new DoubleAnimation(0.93, 1, TimeSpan.FromMilliseconds(280)) { EasingFunction = ease };
                PopCoverScale.BeginAnimation(ScaleTransform.ScaleXProperty, scale);
                PopCoverScale.BeginAnimation(ScaleTransform.ScaleYProperty, scale);
                PopCoverGroup.BeginAnimation(OpacityProperty,
                    new DoubleAnimation(0.45, 1, TimeSpan.FromMilliseconds(240)));
                break;
            }
        }
    }

    /// <summary>晚到的封面或高清增强封面就位时，只做柔和淡入，不再重复滑入。</summary>
    private void PlayCoverFadeIn()
    {
        var fade = new DoubleAnimation(0.28, 1, TimeSpan.FromMilliseconds(260)) { EasingFunction = LyricEase };
        if (IsVinyl)
        {
            VinylCoverArt.BeginAnimation(OpacityProperty, fade);
            return;
        }

        FrameworkElement? target = CurrentLayout switch
        {
            StageLayout.Classic => ClassicCoverImage,
            StageLayout.Holo => HoloCoverHost,
            StageLayout.Crime => CrimeCover,
            StageLayout.Pop => PopCoverGroup,
            _ => null
        };
        target?.BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>全息、警戒线、波普换句歌词时给一次轻柔淡入上滑，预览模式保持静态。</summary>
    private void AnimateLyricChange()
    {
        if (IsPreview || IsVinyl) return;

        var lyric = CurrentLyricText;
        if (string.IsNullOrWhiteSpace(lyric) || string.Equals(lyric, _lastAnimatedLyric, StringComparison.Ordinal))
            return;
        _lastAnimatedLyric = lyric;

        var (block, slide) = CurrentLayout switch
        {
            StageLayout.Holo => (HoloLyricText, HoloLyricSlide),
            StageLayout.Crime => (CrimeLyricText, CrimeLyricSlide),
            StageLayout.Pop => (PopLyricText, PopLyricSlide),
            _ => ((TextBlock?)null, (TranslateTransform?)null)
        };
        if (block is null || slide is null) return;

        var duration = TimeSpan.FromMilliseconds(180);
        block.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0.25, 1, duration) { EasingFunction = LyricEase });
        slide.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(6, 0, duration) { EasingFunction = LyricEase });
    }

    private void UpdateRecordRotation()
    {
        var playing = CurrentPlaying && IsVinyl && !IsPreview;
        if (playing == _recordSpinning) return;
        _recordSpinning = playing;

        var angle = VinylRecordRotation.Angle;
        VinylRecordRotation.BeginAnimation(RotateTransform.AngleProperty, null);
        VinylRecordRotation.Angle = angle;
        if (!playing) return;

        VinylRecordRotation.BeginAnimation(RotateTransform.AngleProperty,
            new DoubleAnimation(angle, angle + 360, TimeSpan.FromSeconds(18))
            {
                RepeatBehavior = RepeatBehavior.Forever
            });
    }

    /// <summary>白胶沟槽：按 3px 间距铺细纹，深浅交替，每 12 道加一条分轨。</summary>
    private void BuildVinylGrooves()
    {
        if (VinylGrooves.Children.Count > 0) return;

        var index = 0;
        for (var diameter = 190.0; diameter <= 332; diameter += 3, index++)
        {
            var ring = new Ellipse
            {
                Width = diameter,
                Height = diameter,
                StrokeThickness = index % 12 == 0 ? 1.3 : 0.8,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(ring, (340 - diameter) / 2);
            Canvas.SetTop(ring, (340 - diameter) / 2);
            VinylGrooves.Children.Add(ring);
        }

        UpdateVinylGrooves(Color.FromRgb(0xF1, 0xED, 0xF6));
    }

    /// <summary>浅盘用深沟槽，深盘用浅沟槽，黑胶不会糊成一块。</summary>
    private void UpdateVinylGrooves(Color discColor)
    {
        if (VinylGrooves.Children.Count == 0) return;

        var darkDisc = VinylLuminance(discColor) < 140;
        var groove = FreezeBrush(darkDisc
            ? Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(0x0B, 0x00, 0x00, 0x00));
        var sheen = FreezeBrush(darkDisc
            ? Color.FromArgb(0x10, 0x00, 0x00, 0x00)
            : Color.FromArgb(0x0F, 0xFF, 0xFF, 0xFF));
        var track = FreezeBrush(darkDisc
            ? Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(0x17, 0x00, 0x00, 0x00));

        var index = 0;
        foreach (var child in VinylGrooves.Children)
        {
            if (child is not Ellipse ring) continue;
            ring.Stroke = index % 12 == 0 ? track : index % 2 == 0 ? groove : sheen;
            index++;
        }
    }

    private static SolidColorBrush FreezeBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    /// <summary>放射频谱：56 根细条绕一圈，上下左右都对称，底部不会空着。</summary>
    private void BuildHoloSpectrum()
    {
        if (HoloSpectrum.Children.Count > 0) return;

        // 内端亮、外端透。条都是竖着再转角度，所以整圈共用一把刷子
        var brush = BuildSpectrumBrush(_holoAccent);

        var length = HoloSpectrumMax - HoloSpectrumInner;

        for (var index = 0; index < HoloSpectrumBars; index++)
        {
            var scale = new ScaleTransform(1, 0.14);
            var bar = new Rectangle
            {
                Width = 2.2,
                Height = length,
                Fill = brush,
                IsHitTestVisible = false,
                RenderTransformOrigin = new Point(0.5, 1),
                RenderTransform = new TransformGroup
                {
                    Children = { scale, new RotateTransform(index * 360.0 / HoloSpectrumBars) }
                }
            };

            Canvas.SetLeft(bar, 300 - bar.Width / 2);
            Canvas.SetTop(bar, 300 - length);

            HoloSpectrum.Children.Add(bar);
            _holoBars[index] = bar;
            _holoBarScales[index] = scale;
        }
    }

    private void SyncHoloSpectrumTimer()
    {
        var active = !IsPreview && IsLoaded && !IsVinyl && CurrentLayout == StageLayout.Holo && CurrentPlaying;
        if (!active)
        {
            _spectrumTimer?.Stop();
            if (_holoBarScales[0] is not null)
            {
                for (var index = 0; index < HoloSpectrumBars; index++)
                    _holoBarScales[index].ScaleY = 0.14;
            }
            return;
        }

        if (_spectrumTimer is null)
        {
            _spectrumTimer = new DispatcherTimer(DispatcherPriority.Render)
            {
                Interval = TimeSpan.FromMilliseconds(33)
            };
            _spectrumTimer.Tick += (_, _) => UpdateHoloSpectrum();
        }

        if (!_spectrumTimer.IsEnabled) _spectrumTimer.Start();
    }

    private void UpdateHoloSpectrum()
    {
        if (!ReadSpectrum()) return;

        UpdateHoloBars();
    }

    /// <summary>页面里直接读音频服务，桌面舞台走宿主推来的快照。</summary>
    private bool ReadSpectrum()
    {
        switch (_source)
        {
            case ShowViewModel viewModel:
                return viewModel.ReadSpectrum(_spectrumBuffer);

            case StageSnapshot snapshot:
                var spectrum = snapshot.Spectrum;
                Array.Copy(spectrum, _spectrumBuffer, Math.Min(spectrum.Length, _spectrumBuffer.Length));
                return true;

            default:
                return false;
        }
    }

    private void UpdateHoloBars()
    {
        if (_holoBarScales[0] is null) return;

        for (var index = 0; index < HoloSpectrumBars; index++)
        {
            // 按离竖直中线的距离取频段：中线两侧同一根条，上下同一根，所以四个方向镜像
            var angle = index * Math.Tau / HoloSpectrumBars;
            var slot = Math.Clamp((int)Math.Round(Math.Abs(Math.Cos(angle)) * 15), 0, 15);
            var level = MathF.Pow(Math.Clamp(_spectrumBuffer[slot], 0f, 1f), 0.7f);

            _holoBarScales[index].ScaleY = 0.14 + level * 0.86;
        }
    }

    private bool _holoArcsRunning;

    /// <summary>两圈断续弧反向慢转，只在上半圈露面；仅全息版式播放时运行。</summary>
    private void SyncHoloArcs()
    {
        var active = !IsPreview && IsLoaded && !IsVinyl && CurrentLayout == StageLayout.Holo && CurrentPlaying;
        if (active == _holoArcsRunning) return;
        _holoArcsRunning = active;

        if (!active)
        {
            HoloArcOuter.BeginAnimation(RotateTransform.AngleProperty, null);
            HoloArcInner.BeginAnimation(RotateTransform.AngleProperty, null);
            return;
        }

        var outer = new DoubleAnimation(0, 360, TimeSpan.FromSeconds(96))
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        Timeline.SetDesiredFrameRate(outer, 20);
        HoloArcOuter.BeginAnimation(RotateTransform.AngleProperty, outer);

        var inner = new DoubleAnimation(360, 0, TimeSpan.FromSeconds(74))
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        Timeline.SetDesiredFrameRate(inner, 20);
        HoloArcInner.BeginAnimation(RotateTransform.AngleProperty, inner);
    }

    private bool _stagePulseRunning;

    private void SyncStagePulse()
    {
        var active = !IsPreview && IsLoaded && !IsVinyl && CurrentLayout == StageLayout.Classic && CurrentPlaying;
        if (active == _stagePulseRunning) return;
        _stagePulseRunning = active;

        var sb = (Storyboard)Resources["StagePulse"];
        if (active) sb.Begin(this, true);
        else sb.Stop(this);
    }

    private void ScheduleMarquees()
    {
        if (_marqueePending) return;
        _marqueePending = true;
        Dispatcher.BeginInvoke(() =>
        {
            _marqueePending = false;
            UpdateMarquees();
        }, DispatcherPriority.Loaded);
    }

    /// <summary>固定行里放不下时，让整行文字自己横向走一遍，和媒体卡片一样不截断。</summary>
    private void UpdateMarquees()
    {
        if (LyricViewport.Visibility == Visibility.Visible)
            UpdateMarquee(LyricViewport, LyricMarquee,
                ref _lyricMarqueeText, ref _lyricMarqueeWidth, ref _lyricRun);

        if (RomanizationViewport.Visibility == Visibility.Visible)
            UpdateMarquee(RomanizationViewport, RomanizationMarquee,
                ref _romanizationMarqueeText, ref _romanizationMarqueeWidth, ref _romanizationRun);

        if (SubtitleViewport.Visibility == Visibility.Visible)
            UpdateMarquee(SubtitleViewport, SubtitleMarquee,
                ref _subtitleMarqueeText, ref _subtitleMarqueeWidth, ref _subtitleRun);
    }

    private void UpdateMarquee(ScrollViewer viewport, TextBlock block,
        ref string lastText, ref double lastWidth, ref ScrollRun? run)
    {
        // 920 只是设计宽度。内容缩放后右栏会被 1600 舞台裁掉一截，
        // 视口必须按舞台里真正能看到的宽度算，否则 ScrollViewer 自己会认为没得滚。
        var effective = VisibleViewportWidth(viewport);
        if (effective <= 1) return;

        if (Math.Abs(viewport.Width - effective) > 0.5)
            viewport.Width = effective;

        if (viewport.ActualWidth <= 1) return;

        // TextBlock 的左右 Margin 会算进 ScrollViewer 的可滚距离，尾部留 96 就是终点余量。
        block.Width = double.NaN;
        block.UpdateLayout();
        viewport.UpdateLayout();

        var maxOffset = viewport.ScrollableWidth;

        if (string.Equals(block.Text, lastText, StringComparison.Ordinal) &&
            Math.Abs(maxOffset - lastWidth) < 0.5)
            return;

        lastText = block.Text;
        lastWidth = maxOffset;
        StopScroll(ref run);
        viewport.ScrollToHorizontalOffset(0);
        if (maxOffset <= 1) return;

        var duration = TimeSpan.FromSeconds(Math.Clamp(maxOffset / 70.0, 2.8, 6.0));
        var timer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(16)
        };

        var current = new ScrollRun
        {
            Timer = timer,
            StartedAt = DateTime.UtcNow,
            Duration = duration,
            MaxOffset = maxOffset
        };

        timer.Tick += (_, _) =>
        {
            var elapsed = (DateTime.UtcNow - current.StartedAt).TotalMilliseconds / 1000.0;
            var progress = Math.Min(1.0, elapsed / duration.TotalSeconds);
            viewport.ScrollToHorizontalOffset(maxOffset * progress);

            if (progress < 1) return;
            timer.Stop();
            viewport.ScrollToHorizontalOffset(maxOffset);
        };

        run = current;
        timer.Start();
    }

    /// <summary>视口在 1600 舞台里实际露出的宽度，换算回视口自己的逻辑坐标。</summary>
    private double VisibleViewportWidth(ScrollViewer viewport)
    {
        var root = Content as FrameworkElement;
        if (root is null || root.ActualWidth <= 0 || viewport.ActualWidth <= 0)
            return viewport.ActualWidth;

        var bounds = viewport.TransformToAncestor(root)
            .TransformBounds(new Rect(0, 0, viewport.ActualWidth, viewport.ActualHeight));
        var visible = Rect.Intersect(bounds, new Rect(0, 0, root.ActualWidth, root.ActualHeight));
        if (visible.Width <= 0) return viewport.ActualWidth;

        return Math.Min(viewport.ActualWidth, visible.Width / Math.Max(ContentScale, 0.01));
    }

    private double ContentScale => _source switch
    {
        ShowViewModel viewModel => viewModel.ContentScale,
        StageSnapshot snapshot => snapshot.ContentScale,
        _ => 1
    };

    private static void StopScroll(ref ScrollRun? run)
    {
        if (run is null) return;
        run.Timer.Stop();
        run = null;
    }

    private void StopMarquees()
    {
        StopScroll(ref _lyricRun);
        StopScroll(ref _romanizationRun);
        StopScroll(ref _subtitleRun);
        LyricViewport.ScrollToHorizontalOffset(0);
        RomanizationViewport.ScrollToHorizontalOffset(0);
        SubtitleViewport.ScrollToHorizontalOffset(0);
        _lyricMarqueeText = string.Empty;
        _romanizationMarqueeText = string.Empty;
        _subtitleMarqueeText = string.Empty;
        _lyricMarqueeWidth = -1;
        _romanizationMarqueeWidth = -1;
        _subtitleMarqueeWidth = -1;
    }

    private void UpdateBackdrop()
    {
        var cover = _source is ShowViewModel viewModel
            ? viewModel.Cover
            : _source is StageSnapshot snapshot
                ? snapshot.Cover
                : null;

        if (ReferenceEquals(cover, _lastCover)) return;

        _lastCover = cover;

        BackdropImage.Effect = null;
        BackdropImage.Source = cover is null ? null : GetBlurredBackdrop(cover);
    }

    /// <summary>
    /// DropShadowEffect 走软件渲染，歌词跑马灯每滚一帧都要把整块文字重新模糊一遍。
    /// 给带阴影的元素套一层位图缓存，文字和阴影只在内容变化时重画，滚动和位移只挪缓存。
    /// </summary>
    private static void CacheShadowedElements(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is UIElement { Effect: DropShadowEffect, CacheMode: null } element)
            {
                element.CacheMode = new BitmapCache
                {
                    // 舞台按 1600×900 排版再整体缩放，缓存按 2 倍精度存，放大到 4K 也不糊。
                    RenderAtScale = 2,
                    EnableClearType = false
                };
            }

            CacheShadowedElements(child);
        }
    }

    private static readonly object BackdropSync = new();
    private static WeakReference<ImageSource>? _backdropSource;
    private static ImageSource? _blurredBackdrop;

    /// <summary>同一张封面只模糊一次，预览和桌面拿同一份冻结位图。</summary>
    private static ImageSource GetBlurredBackdrop(ImageSource source)
    {
        lock (BackdropSync)
        {
            if (_blurredBackdrop is not null && _backdropSource?.TryGetTarget(out var cached) == true &&
                ReferenceEquals(cached, source))
                return _blurredBackdrop;

            var image = new Image
            {
                Source = source,
                Stretch = Stretch.UniformToFill,
                Width = BackdropWidth,
                Height = BackdropHeight,
                Effect = new BlurEffect
                {
                    Radius = BackdropBlurRadius,
                    KernelType = KernelType.Gaussian
                }
            };

            image.Measure(new Size(BackdropWidth, BackdropHeight));
            image.Arrange(new Rect(0, 0, BackdropWidth, BackdropHeight));
            image.UpdateLayout();

            var bitmap = new RenderTargetBitmap(BackdropWidth, BackdropHeight, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(image);
            bitmap.Freeze();

            _backdropSource = new WeakReference<ImageSource>(source);
            _blurredBackdrop = bitmap;
            return bitmap;
        }
    }
}
