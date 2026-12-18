using System.Collections.Concurrent;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 演出彩蛋层。跟着歌名和当前歌词放特效：雪、气泡、雨、烟花、飞机云、白马等。
///
/// 只认 Title / LyricText / IsPlaying 三个属性，兼容 ShowViewModel 与 StageSnapshot。
/// 纯透明覆盖，不改宿主背景、不碰歌词 DOM；常驻层采用无缝平铺贴图，瞬时层全程轻量矢量与位图合成。
/// </summary>
internal sealed class ShowEffectLayer : Canvas
{
    private const double StageWidth = 1600;
    private const double StageHeight = 900;
    private const double BurstBox = 380;

    private static readonly Color[] SnowTints =
    [
        Color.FromArgb(0xEE, 0xFF, 0xFF, 0xFF),
        Color.FromArgb(0xD2, 0xE6, 0xF4, 0xFF),
        Color.FromArgb(0xBE, 0xCF, 0xE5, 0xFF)
    ];

    private static readonly Color[] BurstTints =
    [
        Color.FromArgb(0xFF, 0xFF, 0xE3, 0xA8),
        Color.FromArgb(0xFF, 0xFF, 0xB6, 0x80),
        Color.FromArgb(0xFF, 0xFF, 0x8E, 0x6E),
        Color.FromArgb(0xFF, 0xB6, 0xE2, 0xFF),
        Color.FromArgb(0xFF, 0xD9, 0xC2, 0xFF)
    ];

    private static readonly string[] BurstLyrics = ["パッと花火が", "パッと光って咲いた"];

    private static readonly Color[] PartyTints =
    [
        Color.FromArgb(0xFF, 0xFF, 0xD6, 0x6E),
        Color.FromArgb(0xFF, 0x7F, 0xD8, 0xFF),
        Color.FromArgb(0xFF, 0xFF, 0x9E, 0xC9),
        Color.FromArgb(0xFF, 0xA6, 0xF0, 0xB2),
        Color.FromArgb(0xFF, 0xFF, 0xB1, 0x7A),
        Color.FromArgb(0xFF, 0xD2, 0xB6, 0xFF)
    ];

    private static readonly ConcurrentDictionary<Color, ImageSource> StarCache = new();

    private static readonly Geometry LeftBirdWing = FreezeGeometry("M 18,12 C 13,2 4,1 0,8 C 5,7 12,10 18,14 Z");
    private static readonly Geometry RightBirdWing = FreezeGeometry("M 18,12 C 23,2 32,1 36,8 C 31,7 24,10 18,14 Z");
    private static readonly Geometry FeatherGeometry = FreezeGeometry(
        "M 0,10 C 8,2 22,1 34,5 C 24,9 14,12 2,13 C 10,12 20,10 30,6 C 18,8 9,10 0,10 Z");
    private static readonly Geometry SparkleGeometry = FreezeGeometry(
        "M 0.5,0 Q 0.55,0.45 1,0.5 Q 0.55,0.55 0.5,1 Q 0.45,0.55 0,0.5 Q 0.45,0.45 0.5,0 Z");
    private static readonly Geometry CrownGeometry = FreezeGeometry(
        "M 0.08,0.85 L 0.02,0.28 L 0.28,0.52 L 0.50,0.10 L 0.72,0.52 L 0.98,0.28 L 0.92,0.85 Z");

    private static readonly ImageSource GlobeBackdropSource = BuildGlobeBackdrop();
    private static readonly ImageSource HorseSource = BuildHorse();
    private static readonly Brush SoftWhiteCloudBrush = RadialGlow(Color.FromArgb(0x4A, 0xFF, 0xFF, 0xFF));

    private readonly Random _random = new();
    private readonly Canvas _snowLayer = NewInnerLayer();
    private readonly Canvas _bubbleLayer = NewInnerLayer();
    private readonly Canvas _rainLayer = NewInnerLayer();
    private readonly Canvas _trailLayer = NewInnerLayer();
    private readonly Canvas _globeLayer = NewInnerLayer();
    private readonly Canvas _flareLayer = NewInnerLayer();
    private readonly Canvas _birdLayer = NewInnerLayer();
    private readonly Canvas _partyLayer = NewInnerLayer();
    private readonly Canvas _glitchLayer = NewInnerLayer();
    private readonly Canvas _burstLayer = NewInnerLayer();
    private readonly Canvas[] _allLayers;

    private readonly List<(Canvas Owner, TranslateTransform Gust)> _gusts = [];
    private readonly List<DispatcherTimer> _timers = [];
    private INotifyPropertyChanged? _source;
    private bool _snowOn;
    private bool _bubblesOn;
    private bool _rainOn;
    private string _title = string.Empty;
    private string _lyric = string.Empty;
    private string _handledLyric = string.Empty;

    public ShowEffectLayer()
    {
        Width = StageWidth;
        Height = StageHeight;
        Background = null;
        IsHitTestVisible = false;
        ClipToBounds = true;

        _allLayers =
        [
            _snowLayer, _bubbleLayer, _rainLayer, _trailLayer, _globeLayer,
            _flareLayer, _birdLayer, _partyLayer, _glitchLayer, _burstLayer
        ];

        foreach (var layer in _allLayers)
            Children.Add(layer);

        DataContextChanged += OnContextChanged;
        Loaded += (_, _) =>
        {
            if (_source is null && DataContext is INotifyPropertyChanged npc)
            {
                _source = npc;
                _source.PropertyChanged += OnSourceChanged;
            }
            Refresh();
        };
        Unloaded += (_, _) => Teardown();
    }

    private void OnContextChanged(object? sender, DependencyPropertyChangedEventArgs e)
    {
        if (_source is not null) _source.PropertyChanged -= OnSourceChanged;
        _source = e.NewValue as INotifyPropertyChanged;
        if (_source is not null) _source.PropertyChanged += OnSourceChanged;

        ResetAllLayers();
        Refresh();
    }

    private void Teardown()
    {
        if (_source is not null)
        {
            _source.PropertyChanged -= OnSourceChanged;
            _source = null;
        }
        ResetAllLayers();
    }

    private void ResetAllLayers()
    {
        foreach (var timer in _timers) timer.Stop();
        _timers.Clear();

        foreach (var layer in _allLayers) layer.Children.Clear();
        _gusts.Clear();
        _snowOn = false;
        _bubblesOn = false;
        _rainOn = false;
        _handledLyric = string.Empty;
    }

    private void OnSourceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is "EffectTitle" or "LyricText" or "IsPlaying")
            Refresh();
    }

    private void Refresh()
    {
        var (title, lyric, playing) = ReadState();
        var lyricChanged = !string.Equals(lyric, _lyric, StringComparison.Ordinal);

        _title = title;
        _lyric = lyric;

        SyncSnow(playing);
        SyncBubbles(playing);
        SyncRain(playing);
        if (lyricChanged) HandleLyric(lyric, playing);
    }

    private (string Title, string Lyric, bool Playing) ReadState() => DataContext switch
    {
        ViewModels.ShowViewModel viewModel => (viewModel.EffectTitle, viewModel.LyricText, viewModel.IsPlaying),
        StageSnapshot snapshot => (snapshot.EffectTitle, snapshot.LyricText, snapshot.IsPlaying),
        _ => (string.Empty, string.Empty, false)
    };

    // ---------------------------------------------------------------- 常驻平铺层（无缝四向环绕）

    private void SyncSnow(bool playing)
    {
        var want = playing && Match(_title, "snowhalation");
        if (want == _snowOn) return;

        _snowOn = want;
        ClearLayer(_snowLayer);
        if (want) StartSnow();
    }

    /// <summary>两层柔光雪：远景细雪慢飘、近景大雪微摆，全图无缝平铺。</summary>
    private void StartSnow()
    {
        _snowLayer.Children.Add(CreateSnowField(115, 1.6, 3.2, 0.55, 14.0, 0.0, swayAmp: 22, swaySec: 5.5));
        _snowLayer.Children.Add(CreateSnowField(42, 3.6, 6.2, 0.88, 8.6, 0.4, swayAmp: 36, swaySec: 4.2));
    }

    private Rectangle CreateSnowField(int count, double minRadius, double maxRadius,
        double opacity, double seconds, double delay, double swayAmp, double swaySec)
    {
        var drawing = new DrawingGroup();
        using (var dc = drawing.Open())
        {
            DrawBoundsLock(dc);
            for (var i = 0; i < count; i++)
            {
                var tint = SnowTints[_random.Next(SnowTints.Length)];
                var radius = minRadius + _random.NextDouble() * (maxRadius - minRadius);
                var alpha = (byte)(120 + _random.Next(125));
                var brush = RadialGlow(Color.FromArgb(alpha, tint.R, tint.G, tint.B));
                var x = _random.NextDouble() * StageWidth;
                var y = _random.NextDouble() * StageHeight;

                DrawWrapped(x, y, radius + 2, (wx, wy) =>
                    dc.DrawEllipse(brush, null, new Point(wx, wy), radius, radius));
            }
        }

        drawing.Freeze();
        return CreateField(CreateTiling(_snowLayer, drawing, seconds, delay, upward: false, swayAmp: swayAmp, swaySec: swaySec), opacity);
    }

    private void SyncBubbles(bool playing)
    {
        var want = playing && Match(_title, "深海少女");
        if (want == _bubblesOn) return;

        _bubblesOn = want;
        ClearLayer(_bubbleLayer);
        if (want) StartBubbles();
    }

    /// <summary>深海少女：带柔和透光边缘与高光月牙的深海气泡，两层错速上浮。</summary>
    private void StartBubbles()
    {
        _bubbleLayer.Children.Add(CreateBubbleField(86, 4.5, 11, 0.58, 12.5, 0, swayAmp: 18, swaySec: 4.8));
        _bubbleLayer.Children.Add(CreateBubbleField(38, 10, 24, 0.82, 8.2, 1.5, swayAmp: 28, swaySec: 3.9));
    }

    private Rectangle CreateBubbleField(int count, double minRadius, double maxRadius,
        double opacity, double seconds, double delay, double swayAmp, double swaySec)
    {
        var drawing = new DrawingGroup();
        using (var dc = drawing.Open())
        {
            DrawBoundsLock(dc);
            for (var i = 0; i < count; i++)
            {
                var radius = minRadius + _random.NextDouble() * (maxRadius - minRadius);
                var x = _random.NextDouble() * StageWidth;
                var y = _random.NextDouble() * StageHeight;

                var fill = new RadialGradientBrush
                {
                    GradientOrigin = new Point(0.32, 0.28),
                    GradientStops =
                    {
                        new GradientStop(Color.FromArgb(0x06, 0xFF, 0xFF, 0xFF), 0),
                        new GradientStop(Color.FromArgb(0x10, 0xBA, 0xE6, 0xFD), 0.72),
                        new GradientStop(Color.FromArgb(0x42, 0xE0, 0xF2, 0xFE), 0.94),
                        new GradientStop(Color.FromArgb(0x00, 0xE0, 0xF2, 0xFE), 1)
                    }
                };
                fill.Freeze();

                var ring = new Pen(FrozenBrush(Color.FromArgb((byte)(85 + _random.Next(95)), 0xD8, 0xF2, 0xFF)),
                    0.85 + _random.NextDouble() * 0.95);
                ring.Freeze();

                var highlight = FrozenBrush(Color.FromArgb((byte)(170 + _random.Next(80)), 0xFF, 0xFF, 0xFF));

                DrawWrapped(x, y, radius + 3, (wx, wy) =>
                {
                    var center = new Point(wx, wy);
                    dc.DrawEllipse(fill, ring, center, radius, radius);
                    dc.DrawEllipse(highlight, null,
                        new Point(wx - radius * 0.34, wy - radius * 0.36),
                        radius * 0.19 + 0.5, radius * 0.13 + 0.4);
                    dc.DrawEllipse(highlight, null,
                        new Point(wx + radius * 0.32, wy + radius * 0.36),
                        radius * 0.08 + 0.3, radius * 0.08 + 0.3);
                });
            }
        }

        drawing.Freeze();
        return CreateField(CreateTiling(_bubbleLayer, drawing, seconds, delay, upward: true, swayAmp: swayAmp, swaySec: swaySec), opacity);
    }

    private void SyncRain(bool playing)
    {
        var want = playing && Match(_title, "雨");
        if (want == _rainOn) return;

        _rainOn = want;
        ClearLayer(_rainLayer);
        if (want) StartRain();
    }

    /// <summary>两层渐隐斜雨：头部亮、尾部虚化，无缝循环下落。</summary>
    private void StartRain()
    {
        _rainLayer.Children.Add(CreateRainField(165, 22, 46, 0.88, 0.58));
        _rainLayer.Children.Add(CreateRainField(68, 36, 72, 1.35, 0.36));
    }

    private Rectangle CreateRainField(int count, double minLength, double maxLength, double seconds, double opacity)
    {
        var drawing = new DrawingGroup();
        using (var dc = drawing.Open())
        {
            DrawBoundsLock(dc);
            for (var i = 0; i < count; i++)
            {
                var x = _random.NextDouble() * StageWidth;
                var y = _random.NextDouble() * StageHeight;
                var length = minLength + _random.NextDouble() * (maxLength - minLength);
                var dx = length * 0.14;
                var alpha = (byte)(75 + _random.Next(120));

                var streakBrush = new LinearGradientBrush(
                    Color.FromArgb(0x00, 0xD6, 0xEC, 0xFF),
                    Color.FromArgb(alpha, 0xE6, 0xF5, 0xFF),
                    new Point(0, 0),
                    new Point(1, 1));
                streakBrush.Freeze();

                var pen = new Pen(streakBrush, 0.85 + _random.NextDouble() * 0.95)
                {
                    StartLineCap = PenLineCap.Round,
                    EndLineCap = PenLineCap.Round
                };
                pen.Freeze();

                DrawWrapped(x, y, length + 4, (wx, wy) =>
                    dc.DrawLine(pen, new Point(wx, wy), new Point(wx + dx, wy + length)));
            }
        }

        drawing.Freeze();
        return CreateField(CreateTiling(_rainLayer, drawing, seconds, 0, upward: false, swayAmp: 0, swaySec: 0), opacity);
    }

    private ImageBrush CreateTiling(Canvas owner, Drawing drawing, double seconds, double delay,
        bool upward, double swayAmp, double swaySec)
    {
        var fall = new TranslateTransform();
        var sway = new TranslateTransform();
        var gust = new TranslateTransform();
        var layout = new TransformGroup();
        layout.Children.Add(fall);
        layout.Children.Add(sway);
        layout.Children.Add(gust);

        var tiling = new ImageBrush(BakeToBitmap(drawing))
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(0, 0, StageWidth, StageHeight),
            ViewportUnits = BrushMappingMode.Absolute,
            Viewbox = new Rect(0, 0, StageWidth, StageHeight),
            ViewboxUnits = BrushMappingMode.Absolute,
            Stretch = Stretch.None,
            Transform = layout
        };
        RenderOptions.SetBitmapScalingMode(tiling, BitmapScalingMode.LowQuality);

        var fallAnim = new DoubleAnimation
        {
            From = 0,
            To = upward ? -StageHeight : StageHeight,
            Duration = TimeSpan.FromSeconds(seconds),
            BeginTime = TimeSpan.FromSeconds(delay),
            RepeatBehavior = RepeatBehavior.Forever
        };
        Timeline.SetDesiredFrameRate(fallAnim, 24);
        fall.BeginAnimation(TranslateTransform.YProperty, fallAnim);

        if (swayAmp > 0 && swaySec > 0)
        {
            var swayAnim = new DoubleAnimation
            {
                From = -swayAmp,
                To = swayAmp,
                Duration = TimeSpan.FromSeconds(swaySec),
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
            };
            Timeline.SetDesiredFrameRate(swayAnim, 24);
            sway.BeginAnimation(TranslateTransform.XProperty, swayAnim);
        }

        _gusts.Add((owner, gust));
        return tiling;
    }

    /// <summary>把整张矢量平铺图一次性烘焙成位图，避免透明窗口每帧重光栅化几百个渐变椭圆。</summary>
    private static BitmapSource BakeToBitmap(Drawing drawing)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
            dc.DrawDrawing(drawing);

        var bitmap = new RenderTargetBitmap((int)StageWidth, (int)StageHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    private static void DrawWrapped(double x, double y, double margin, Action<double, double> draw)
    {
        draw(x, y);
        var wrapLeft = x < margin;
        var wrapRight = x > StageWidth - margin;
        var wrapTop = y < margin;
        var wrapBottom = y > StageHeight - margin;

        if (wrapLeft) draw(x + StageWidth, y);
        if (wrapRight) draw(x - StageWidth, y);
        if (wrapTop) draw(x, y + StageHeight);
        if (wrapBottom) draw(x, y - StageHeight);
        if (wrapLeft && wrapTop) draw(x + StageWidth, y + StageHeight);
        if (wrapRight && wrapTop) draw(x - StageWidth, y + StageHeight);
        if (wrapLeft && wrapBottom) draw(x + StageWidth, y - StageHeight);
        if (wrapRight && wrapBottom) draw(x - StageWidth, y - StageHeight);
    }

    private static void DrawBoundsLock(DrawingContext dc)
        => dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, StageWidth, StageHeight));

    private static Rectangle CreateField(Brush fill, double opacity) => new()
    {
        Width = StageWidth,
        Height = StageHeight,
        Fill = fill,
        IsHitTestVisible = false,
        Opacity = opacity
    };

    private void ClearLayer(Canvas layer)
    {
        layer.Children.Clear();
        _gusts.RemoveAll(item => item.Owner == layer);
    }

    // ---------------------------------------------------------------- 歌词触发

    private void HandleLyric(string lyric, bool playing)
    {
        if (!playing) return;

        var normalized = Normalize(lyric);
        if (normalized.Length == 0 || string.Equals(normalized, _handledLyric, StringComparison.Ordinal)) return;
        _handledLyric = normalized;

        if (Matches(normalized, BurstLyrics))
        {
            LaunchBurst(0);
            LaunchBurst(0.24);
            LaunchBurst(0.58);
        }

        if (normalized.Contains("消える飛行機雲", StringComparison.Ordinal)) LaunchContrail();
        if (normalized.Contains("眩しくて逃げた", StringComparison.Ordinal)) LaunchFlare();
        if (normalized.Contains("あの鳥はまだ", StringComparison.Ordinal))
        {
            LaunchBirds();
            GustFields();
        }

        if (normalized.Contains("地球儀を解き明かしたら", StringComparison.Ordinal)) LaunchGlobe();
        if (normalized.Contains("ワープでループなこの想いは", StringComparison.Ordinal)) LaunchWarp();
        if (normalized.Contains("魔法以上のユカイが", StringComparison.Ordinal)) LaunchParty();

        if (normalized.Contains("その一", StringComparison.Ordinal) || normalized.Contains("その1", StringComparison.Ordinal))
            LaunchStamp(1, 0);
        if (normalized.Contains("その二", StringComparison.Ordinal) || normalized.Contains("その2", StringComparison.Ordinal))
            LaunchStamp(2, 0.1);
        if (normalized.Contains("その三", StringComparison.Ordinal) || normalized.Contains("その3", StringComparison.Ordinal))
            LaunchStamp(3, 0.2);
        if (normalized.Contains("白いおうまさん", StringComparison.Ordinal)) LaunchHorse();
    }

    private static bool Matches(string normalized, string[] keys)
    {
        foreach (var key in keys)
        {
            if (normalized.Contains(key, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    // ---------------------------------------------------------------- 瞬时特效

    /// <summary>打上花火：双层菊花烟花绽放，带微小重力坠落与渐隐。</summary>
    private void LaunchBurst(double delaySeconds)
    {
        var delay = TimeSpan.FromSeconds(delaySeconds);
        var tint = BurstTints[_random.Next(BurstTints.Length)];
        var centerX = 260 + _random.NextDouble() * (StageWidth - 520);
        var centerY = 150 + _random.NextDouble() * 290;

        var scale = new ScaleTransform(0.14, 0.14);
        var drop = new TranslateTransform();
        var layout = new TransformGroup();
        layout.Children.Add(scale);
        layout.Children.Add(new RotateTransform(_random.NextDouble() * 360));
        layout.Children.Add(drop);

        var star = new Image
        {
            Source = GetStar(tint),
            Width = BurstBox,
            Height = BurstBox,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = layout,
            CacheMode = new BitmapCache(),
            Opacity = 0,
            IsHitTestVisible = false
        };

        Canvas.SetLeft(star, centerX - BurstBox / 2);
        Canvas.SetTop(star, centerY - BurstBox / 2);

        var duration = TimeSpan.FromSeconds(1.25 + _random.NextDouble() * 0.35);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.14, 1.05, duration)
        { BeginTime = delay, EasingFunction = ease });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.14, 1.05, duration)
        { BeginTime = delay, EasingFunction = ease });
        drop.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, 44, duration)
        { BeginTime = delay, EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn } });

        star.BeginAnimation(OpacityProperty, new DoubleAnimationUsingKeyFrames
        {
            BeginTime = delay,
            Duration = duration,
            KeyFrames =
            [
                new LinearDoubleKeyFrame(0, KeyTime.FromPercent(0)),
                new LinearDoubleKeyFrame(1, KeyTime.FromPercent(0.08)),
                new LinearDoubleKeyFrame(0.95, KeyTime.FromPercent(0.54)),
                new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1))
            ]
        });

        _burstLayer.Children.Add(star);
        ScheduleClear(_burstLayer, star, delaySeconds + duration.TotalSeconds + 0.25);
    }

    private static ImageSource GetStar(Color tint) => StarCache.GetOrAdd(tint, BuildStar);

    /// <summary>鸟之诗·飞机云：斜向实时划出羽化航迹，机头微光掠过，后段云雾吹散淡隐。</summary>
    private void LaunchContrail()
    {
        var container = NewEffectCanvas();
        const double angleDeg = -18;
        const double angleRad = angleDeg * Math.PI / 180;
        const double startX = 160;
        const double startY = 580;
        const double length = 1280;
        const double sweepSec = 1.65;
        const double totalSec = 6.2;

        // 航迹本体（纯柔光渐变，无需 BlurEffect）
        var scaleX = new ScaleTransform(0.01, 1, 0, 26);
        var drift = new TranslateTransform();
        var track = new Grid
        {
            Width = length,
            Height = 52,
            RenderTransform = new TransformGroup
            {
                Children = { scaleX, new RotateTransform(angleDeg, 0, 26), drift }
            },
            Opacity = 0,
            IsHitTestVisible = false
        };

        track.Children.Add(new Rectangle { Height = 44, Fill = SoftRibbonBrush(Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF)) });
        track.Children.Add(new Rectangle { Height = 16, Fill = SoftRibbonBrush(Color.FromArgb(0x6E, 0xFF, 0xFF, 0xFF)) });
        track.Children.Add(new Rectangle { Height = 4.5, Fill = SoftRibbonBrush(Color.FromArgb(0xDD, 0xFF, 0xFF, 0xFF)) });

        Canvas.SetLeft(track, startX);
        Canvas.SetTop(track, startY - 26);
        container.Children.Add(track);

        scaleX.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.01, 1, TimeSpan.FromSeconds(sweepSec))
        { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        drift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, 48, TimeSpan.FromSeconds(totalSec))
        { EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } });
        drift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, -14, TimeSpan.FromSeconds(totalSec))
        { EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } });

        track.BeginAnimation(OpacityProperty, new DoubleAnimationUsingKeyFrames
        {
            Duration = TimeSpan.FromSeconds(totalSec),
            KeyFrames =
            [
                new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)),
                new LinearDoubleKeyFrame(0.95, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.28))),
                new LinearDoubleKeyFrame(0.88, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(2.5))),
                new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(totalSec)))
            ]
        });

        // 划过天际的机头高光
        var glintMove = new TranslateTransform();
        var glint = new Path
        {
            Data = SparkleGeometry,
            Width = 24,
            Height = 24,
            Stretch = Stretch.Fill,
            Fill = Brushes.White,
            Opacity = 0,
            RenderTransform = glintMove,
            IsHitTestVisible = false
        };
        Canvas.SetLeft(glint, startX - 12);
        Canvas.SetTop(glint, startY - 12);
        container.Children.Add(glint);

        glintMove.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(0, Math.Cos(angleRad) * length, TimeSpan.FromSeconds(sweepSec))
            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        glintMove.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(0, Math.Sin(angleRad) * length, TimeSpan.FromSeconds(sweepSec))
            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        glint.BeginAnimation(OpacityProperty, new DoubleAnimationUsingKeyFrames
        {
            Duration = TimeSpan.FromSeconds(sweepSec + 0.25),
            KeyFrames =
            [
                new LinearDoubleKeyFrame(0, KeyTime.FromPercent(0)),
                new LinearDoubleKeyFrame(1, KeyTime.FromPercent(0.12)),
                new LinearDoubleKeyFrame(0.9, KeyTime.FromPercent(0.82)),
                new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1))
            ]
        });

        // 沿线吹散的蓬松云团
        for (var i = 0; i < 16; i++)
        {
            var ratio = 0.08 + i * (0.84 / 15.0);
            var px = startX + Math.Cos(angleRad) * length * ratio + (_random.NextDouble() - 0.5) * 18;
            var py = startY + Math.Sin(angleRad) * length * ratio + (_random.NextDouble() - 0.5) * 18;
            var size = 34 + _random.NextDouble() * 44;

            var pScale = new ScaleTransform(0.55, 0.55);
            var pMove = new TranslateTransform();
            var puff = new Ellipse
            {
                Width = size,
                Height = size * 0.72,
                Fill = SoftWhiteCloudBrush,
                Opacity = 0,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = new TransformGroup { Children = { pScale, pMove } },
                IsHitTestVisible = false
            };
            Canvas.SetLeft(puff, px - size / 2);
            Canvas.SetTop(puff, py - size * 0.36);
            container.Children.Add(puff);

            var delay = TimeSpan.FromSeconds(sweepSec * Math.Pow(ratio, 0.75) + 0.15);
            var life = TimeSpan.FromSeconds(4.2);

            pScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.55, 1.85, life) { BeginTime = delay });
            pScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.55, 1.75, life) { BeginTime = delay });
            pMove.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(0, 32 + _random.NextDouble() * 42, life) { BeginTime = delay });
            pMove.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(0, -18 - _random.NextDouble() * 26, life) { BeginTime = delay });
            puff.BeginAnimation(OpacityProperty, new DoubleAnimationUsingKeyFrames
            {
                BeginTime = delay,
                Duration = life,
                KeyFrames =
                [
                    new LinearDoubleKeyFrame(0, KeyTime.FromPercent(0)),
                    new LinearDoubleKeyFrame(0.62, KeyTime.FromPercent(0.28)),
                    new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1))
                ]
            });
        }

        _trailLayer.Children.Add(container);
        ScheduleClear(_trailLayer, container, totalSec + 0.4);
    }

    /// <summary>鸟之诗·盛夏逆光：右上角暖阳晕光 + 镜头光束 + 沿光轴漂移的六边形/环形光斑（不覆盖全屏底色）。</summary>
    private void LaunchFlare()
    {
        var container = NewEffectCanvas();

        // 右上角主光晕
        var glide = new TranslateTransform();
        var glow = new Ellipse
        {
            Width = 980,
            Height = 980,
            Fill = RadialGlow(Color.FromArgb(0xC8, 0xFF, 0xF0, 0xCC)),
            RenderTransform = glide,
            Opacity = 0,
            IsHitTestVisible = false
        };
        Canvas.SetLeft(glow, 1080);
        Canvas.SetTop(glow, -560);
        container.Children.Add(glow);

        glide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(240, 0, TimeSpan.FromSeconds(2.4))
        { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        glow.BeginAnimation(OpacityProperty, new DoubleAnimationUsingKeyFrames
        {
            Duration = TimeSpan.FromSeconds(3.2),
            KeyFrames =
            [
                new LinearDoubleKeyFrame(0, KeyTime.FromPercent(0)),
                new LinearDoubleKeyFrame(0.85, KeyTime.FromPercent(0.18)),
                new LinearDoubleKeyFrame(0.55, KeyTime.FromPercent(0.55)),
                new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1))
            ]
        });

        // 2 道极柔的对角阳光光束
        foreach (var (angle, width, height, alpha) in new[]
                 {
                     (142.0, 1150.0, 74.0, (byte)0x26),
                     (133.0, 960.0, 38.0, (byte)0x30)
                 })
        {
            var shaft = new Rectangle
            {
                Width = width,
                Height = height,
                Fill = SoftRibbonBrush(Color.FromArgb(alpha, 0xFF, 0xF6, 0xDF)),
                RenderTransform = new RotateTransform(angle, 0, height / 2),
                Opacity = 0,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(shaft, 1580);
            Canvas.SetTop(shaft, -20);
            container.Children.Add(shaft);

            shaft.BeginAnimation(OpacityProperty, new DoubleAnimationUsingKeyFrames
            {
                Duration = TimeSpan.FromSeconds(3.0),
                KeyFrames =
                [
                    new LinearDoubleKeyFrame(0, KeyTime.FromPercent(0)),
                    new LinearDoubleKeyFrame(0.9, KeyTime.FromPercent(0.22)),
                    new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1))
                ]
            });
        }

        // 光轴鬼影：暖金/浅粉/淡青六边形与空心光环
        var ghostTints = new[]
        {
            Color.FromArgb(0x78, 0xFF, 0xEF, 0xC2),
            Color.FromArgb(0x55, 0xBA, 0xE6, 0xFD),
            Color.FromArgb(0x68, 0xFD, 0xE6, 0x8A),
            Color.FromArgb(0x58, 0xFB, 0xCF, 0xE8),
            Color.FromArgb(0x64, 0xFF, 0xED, 0xD5),
            Color.FromArgb(0x4E, 0xA5, 0xF3, 0xFC)
        };

        for (var i = 0; i < ghostTints.Length; i++)
        {
            var t = (i + 1) / (double)(ghostTints.Length + 1);
            var size = 22 + (i % 3) * 22 + _random.NextDouble() * 14;
            var gx = 1520 - t * 1160 + (_random.NextDouble() - 0.5) * 30;
            var gy = 40 + t * 660 + (_random.NextDouble() - 0.5) * 24;

            var move = new TranslateTransform();
            UIElement ghost = i % 3 == 1
                ? new Ellipse
                {
                    Width = size * 1.4,
                    Height = size * 1.4,
                    Stroke = FrozenBrush(ghostTints[i]),
                    StrokeThickness = 1.6,
                    Fill = RadialGlow(Color.FromArgb(0x1E, ghostTints[i].R, ghostTints[i].G, ghostTints[i].B)),
                    RenderTransform = move,
                    Opacity = 0,
                    IsHitTestVisible = false
                }
                : new Polygon
                {
                    Points = HexagonPoints(size),
                    Fill = RadialGlow(ghostTints[i]),
                    Stroke = FrozenBrush(Color.FromArgb(0x44, 0xFF, 0xFF, 0xFF)),
                    StrokeThickness = 0.8,
                    RenderTransformOrigin = new Point(0.5, 0.5),
                    RenderTransform = new TransformGroup { Children = { new RotateTransform(_random.NextDouble() * 60), move } },
                    Opacity = 0,
                    IsHitTestVisible = false
                };

            Canvas.SetLeft(ghost, gx - size / 2);
            Canvas.SetTop(ghost, gy - size / 2);
            container.Children.Add(ghost);

            var delay = TimeSpan.FromSeconds(0.18 + i * 0.08);
            move.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(24, -36, TimeSpan.FromSeconds(2.5))
            { BeginTime = delay, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } });
            move.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-14, 22, TimeSpan.FromSeconds(2.5))
            { BeginTime = delay, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } });

            ghost.BeginAnimation(OpacityProperty, new DoubleAnimationUsingKeyFrames
            {
                BeginTime = delay,
                Duration = TimeSpan.FromSeconds(2.5),
                KeyFrames =
                [
                    new LinearDoubleKeyFrame(0, KeyTime.FromPercent(0)),
                    new LinearDoubleKeyFrame(0.75, KeyTime.FromPercent(0.24)),
                    new LinearDoubleKeyFrame(0.45, KeyTime.FromPercent(0.62)),
                    new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1))
                ]
            });
        }

        _flareLayer.Children.Add(container);
        ScheduleClear(_flareLayer, container, 3.5);
    }

    /// <summary>鸟之诗·飞鸟与白羽：双翅振飞的剪影掠空，弯曲白羽随风 3D 翻卷斜升。</summary>
    private void LaunchBirds()
    {
        var container = NewEffectCanvas();
        var birdBrush = FrozenBrush(Color.FromArgb(0xDF, 0xFF, 0xFF, 0xFF));

        for (var i = 0; i < 5; i++)
        {
            var bird = new Canvas { Width = 36, Height = 20, Opacity = 0, IsHitTestVisible = false };
            var leftFlap = new RotateTransform(-16, 18, 12);
            var rightFlap = new RotateTransform(16, 18, 12);

            bird.Children.Add(new Path { Data = LeftBirdWing, Fill = birdBrush, RenderTransform = leftFlap });
            bird.Children.Add(new Path { Data = RightBirdWing, Fill = birdBrush, RenderTransform = rightFlap });

            var scale = 0.8 + _random.NextDouble() * 0.45;
            var shift = new TranslateTransform();
            bird.RenderTransform = new TransformGroup
            {
                Children = { new ScaleTransform(scale, scale, 18, 10), new RotateTransform(-14, 18, 10), shift }
            };

            var startX = -80 - i * 48 - _random.NextDouble() * 70;
            var startY = 580 + _random.NextDouble() * 190;
            Canvas.SetLeft(bird, startX);
            Canvas.SetTop(bird, startY);
            container.Children.Add(bird);

            var duration = TimeSpan.FromSeconds(4.3 + _random.NextDouble() * 1.4);
            var begin = TimeSpan.FromSeconds(0.16 * i + _random.NextDouble() * 0.25);
            var flapDur = TimeSpan.FromSeconds(0.28 + _random.NextDouble() * 0.08);

            leftFlap.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(-24, 18, flapDur)
            { BeginTime = begin, AutoReverse = true, RepeatBehavior = new RepeatBehavior(duration), EasingFunction = new SineEase() });
            rightFlap.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(24, -18, flapDur)
            { BeginTime = begin, AutoReverse = true, RepeatBehavior = new RepeatBehavior(duration), EasingFunction = new SineEase() });

            shift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, 1780 + _random.NextDouble() * 240, duration)
            { BeginTime = begin });
            shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, -(startY - (80 + _random.NextDouble() * 170)), duration)
            { BeginTime = begin, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } });

            bird.BeginAnimation(OpacityProperty, new DoubleAnimationUsingKeyFrames
            {
                BeginTime = begin,
                Duration = duration,
                KeyFrames =
                [
                    new LinearDoubleKeyFrame(0, KeyTime.FromPercent(0)),
                    new LinearDoubleKeyFrame(0.86, KeyTime.FromPercent(0.12)),
                    new LinearDoubleKeyFrame(0.82, KeyTime.FromPercent(0.84)),
                    new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1))
                ]
            });
        }

        // 弯曲白羽：风场托起 + 翻滚
        var featherBrush = new LinearGradientBrush(
            Color.FromArgb(0xD8, 0xFF, 0xFF, 0xFF),
            Color.FromArgb(0x70, 0xE0, 0xF2, 0xFE),
            new Point(0, 0), new Point(1, 1));
        featherBrush.Freeze();

        for (var i = 0; i < 32; i++)
        {
            var scaleVal = 0.72 + _random.NextDouble() * 0.65;
            var flip = new ScaleTransform(scaleVal, scaleVal, 17, 7);
            var rot = new RotateTransform(-38 + _random.NextDouble() * 32, 17, 7);
            var shift = new TranslateTransform();

            var feather = new Path
            {
                Data = FeatherGeometry,
                Fill = featherBrush,
                Opacity = 0,
                RenderTransform = new TransformGroup { Children = { flip, rot, shift } },
                IsHitTestVisible = false
            };

            var startX = _random.NextDouble() * 980;
            var startY = 660 + _random.NextDouble() * 210;
            Canvas.SetLeft(feather, startX);
            Canvas.SetTop(feather, startY);
            container.Children.Add(feather);

            var duration = TimeSpan.FromSeconds(2.6 + _random.NextDouble() * 1.4);
            var begin = TimeSpan.FromSeconds(0.12 + _random.NextDouble() * 1.0);

            shift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, 620 + _random.NextDouble() * 640, duration)
            { BeginTime = begin, EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn } });
            shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, -(500 + _random.NextDouble() * 380), duration)
            { BeginTime = begin, EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn } });
            rot.BeginAnimation(RotateTransform.AngleProperty,
                new DoubleAnimation(rot.Angle, rot.Angle + (_random.NextDouble() - 0.5) * 200, duration) { BeginTime = begin });
            flip.BeginAnimation(ScaleTransform.ScaleYProperty,
                new DoubleAnimation(scaleVal, -scaleVal * 0.85, TimeSpan.FromSeconds(0.42 + _random.NextDouble() * 0.2))
                { BeginTime = begin, AutoReverse = true, RepeatBehavior = new RepeatBehavior(duration) });

            feather.BeginAnimation(OpacityProperty, new DoubleAnimationUsingKeyFrames
            {
                BeginTime = begin,
                Duration = duration,
                KeyFrames =
                [
                    new LinearDoubleKeyFrame(0, KeyTime.FromPercent(0)),
                    new LinearDoubleKeyFrame(0.78, KeyTime.FromPercent(0.18)),
                    new LinearDoubleKeyFrame(0.58, KeyTime.FromPercent(0.72)),
                    new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1))
                ]
            });
        }

        _birdLayer.Children.Add(container);
        ScheduleClear(_birdLayer, container, 6.2);
    }

    /// <summary>ハレ晴レユカイ·线框地球仪：倾斜地轴 + 错峰经线真 3D 旋转 + 波普问号弹出。</summary>
    private void LaunchGlobe()
    {
        var container = NewEffectCanvas();
        const double size = 500;
        const double diameter = 468;
        const double pad = (size - diameter) / 2;
        var left = (StageWidth - size) / 2;
        var top = (StageHeight - size) / 2 - 20;

        var globeBox = new Canvas
        {
            Width = size,
            Height = size,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new RotateTransform(-18),
            Opacity = 0,
            IsHitTestVisible = false
        };
        Canvas.SetLeft(globeBox, left);
        Canvas.SetTop(globeBox, top);

        globeBox.Children.Add(new Image
        {
            Source = GlobeBackdropSource,
            Width = size,
            Height = size,
            CacheMode = new BitmapCache()
        });

        // 3 条错峰相位经线，用 SineEase 模拟正交投影 cos(ωt) 球面自转
        var meridianStroke = FrozenBrush(Color.FromArgb(0x78, 0xD4, 0xEC, 0xFF));
        const double halfCycle = 1.35;
        for (var i = 0; i < 3; i++)
        {
            var scaleX = new ScaleTransform(1, 1);
            var meridian = new Ellipse
            {
                Width = diameter,
                Height = diameter,
                Stroke = meridianStroke,
                StrokeThickness = 1.25,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = scaleX
            };
            Canvas.SetLeft(meridian, pad);
            Canvas.SetTop(meridian, pad);
            globeBox.Children.Add(meridian);

            scaleX.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation
            {
                From = 1,
                To = -1,
                Duration = TimeSpan.FromSeconds(halfCycle),
                BeginTime = TimeSpan.FromSeconds(-i * (halfCycle / 3.0)),
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
            });
        }

        var life = TimeSpan.FromSeconds(3.6);
        globeBox.BeginAnimation(OpacityProperty, new DoubleAnimationUsingKeyFrames
        {
            Duration = life,
            KeyFrames =
            [
                new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)),
                new LinearDoubleKeyFrame(0.88, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.45))),
                new LinearDoubleKeyFrame(0.86, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(2.6))),
                new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(life))
            ]
        });
        container.Children.Add(globeBox);

        // 环绕弹出的彩色波普问号
        for (var i = 0; i < 6; i++)
        {
            var angle = -Math.PI / 2 + i * Math.PI / 3 + (_random.NextDouble() - 0.5) * 0.25;
            var distance = 285 + _random.NextDouble() * 40;
            var delay = TimeSpan.FromSeconds(0.45 + i * 0.08);
            var tint = PartyTints[i % PartyTints.Length];

            var pop = new ScaleTransform(0.15, 0.15);
            var drift = new TranslateTransform();
            var mark = new TextBlock
            {
                Text = "?",
                FontFamily = new FontFamily("Comic Sans MS, Segoe UI"),
                FontSize = 46,
                FontWeight = FontWeights.ExtraBold,
                Foreground = FrozenBrush(tint),
                Opacity = 0,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = new TransformGroup { Children = { pop, new RotateTransform((_random.NextDouble() - 0.5) * 28), drift } },
                IsHitTestVisible = false
            };

            Canvas.SetLeft(mark, left + size / 2 + Math.Cos(angle) * distance - 16);
            Canvas.SetTop(mark, top + size / 2 + Math.Sin(angle) * distance - 30);

            var popAnim = new DoubleAnimation(0.15, 1, TimeSpan.FromSeconds(0.38))
            { BeginTime = delay, EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.7 } };
            pop.BeginAnimation(ScaleTransform.ScaleXProperty, popAnim);
            pop.BeginAnimation(ScaleTransform.ScaleYProperty, popAnim.Clone());

            mark.BeginAnimation(OpacityProperty, new DoubleAnimationUsingKeyFrames
            {
                BeginTime = delay,
                Duration = TimeSpan.FromSeconds(1.85),
                KeyFrames =
                [
                    new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)),
                    new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.08))),
                    new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.85))),
                    new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(1.85)))
                ]
            });

            var burstDistance = 120 + _random.NextDouble() * 70;
            drift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, Math.Cos(angle) * burstDistance, TimeSpan.FromSeconds(1.05))
            { BeginTime = delay + TimeSpan.FromSeconds(0.82), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            drift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, Math.Sin(angle) * burstDistance, TimeSpan.FromSeconds(1.05))
            { BeginTime = delay + TimeSpan.FromSeconds(0.82), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });

            container.Children.Add(mark);
        }

        _globeLayer.Children.Add(container);
        ScheduleClear(_globeLayer, container, 3.8);
    }

    /// <summary>ハレ晴レユカイ·ワープ：中心时空跃迁环 + 角落 RGB 色差故障快闪 "15,532"。</summary>
    private void LaunchWarp()
    {
        var container = NewEffectCanvas();

        // 中心 2 圈快速扩张的跃迁细环
        for (var i = 0; i < 2; i++)
        {
            const double rSize = 180;
            var rScale = new ScaleTransform(0.3, 0.3);
            var ring = new Ellipse
            {
                Width = rSize,
                Height = rSize,
                Stroke = FrozenBrush(i == 0 ? Color.FromArgb(0xA0, 0x7F, 0xD8, 0xFF) : Color.FromArgb(0x90, 0xFF, 0x9E, 0xC9)),
                StrokeThickness = 2.0,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = rScale,
                Opacity = 0,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(ring, StageWidth / 2 - rSize / 2);
            Canvas.SetTop(ring, StageHeight / 2 - rSize / 2);
            container.Children.Add(ring);

            var delay = TimeSpan.FromSeconds(i * 0.12);
            var grow = new DoubleAnimation(0.3, 6.2, TimeSpan.FromSeconds(0.68))
            { BeginTime = delay, EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
            rScale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
            rScale.BeginAnimation(ScaleTransform.ScaleYProperty, grow.Clone());
            ring.BeginAnimation(OpacityProperty, new DoubleAnimationUsingKeyFrames
            {
                BeginTime = delay,
                Duration = TimeSpan.FromSeconds(0.68),
                KeyFrames =
                [
                    new LinearDoubleKeyFrame(0, KeyTime.FromPercent(0)),
                    new LinearDoubleKeyFrame(0.8, KeyTime.FromPercent(0.14)),
                    new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1))
                ]
            });
        }

        // 角落 15,532 故障终端框（含青/红错位残影）
        const double width = 246;
        const double height = 106;
        var corners = new[]
        {
            new Point(90, 110),
            new Point(StageWidth - width - 90, 110),
            new Point(90, StageHeight - height - 110),
            new Point(StageWidth - width - 90, StageHeight - height - 110)
        };
        var corner = corners[_random.Next(corners.Length)];

        var textStack = new Grid();
        textStack.Children.Add(CreateGlitchDigits(Color.FromArgb(0xA8, 0x38, 0xBD, 0xF8), -3.5, 0));
        textStack.Children.Add(CreateGlitchDigits(Color.FromArgb(0xA8, 0xFB, 0x71, 0x85), 3.5, 0));
        textStack.Children.Add(CreateGlitchDigits(Colors.White, 0, 0));

        var scale = new ScaleTransform(0.92, 0.92);
        var frame = new Border
        {
            Width = width,
            Height = height,
            Background = FrozenBrush(Color.FromArgb(0xC4, 0x06, 0x0A, 0x14)),
            BorderBrush = FrozenBrush(Color.FromArgb(0xA8, 0xA5, 0xF3, 0xFC)),
            BorderThickness = new Thickness(1.2),
            CornerRadius = new CornerRadius(5),
            Child = textStack,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = scale,
            Opacity = 0,
            IsHitTestVisible = false
        };
        Canvas.SetLeft(frame, corner.X);
        Canvas.SetTop(frame, corner.Y);

        frame.BeginAnimation(OpacityProperty, new DoubleAnimationUsingKeyFrames
        {
            Duration = TimeSpan.FromSeconds(0.68),
            KeyFrames =
            [
                new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)),
                new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.06))),
                new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.14))),
                new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.20))),
                new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.38))),
                new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.50))),
                new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.68)))
            ]
        });

        var overshoot = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromSeconds(0.68) };
        overshoot.KeyFrames.Add(new EasingDoubleKeyFrame(0.92, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        overshoot.KeyFrames.Add(new EasingDoubleKeyFrame(1.07, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.16)),
            new CubicEase { EasingMode = EasingMode.EaseOut }));
        overshoot.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.34))));
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, overshoot);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, overshoot.Clone());

        container.Children.Add(frame);
        _glitchLayer.Children.Add(container);
        ScheduleClear(_glitchLayer, container, 0.95);
    }

    private static TextBlock CreateGlitchDigits(Color color, double dx, double dy) => new()
    {
        Text = "15,532",
        FontFamily = new FontFamily("Consolas"),
        FontSize = 32,
        FontWeight = FontWeights.Bold,
        Foreground = FrozenBrush(color),
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        RenderTransform = new TranslateTransform(dx, dy)
    };

    /// <summary>ハレ晴レユカイ·魔法ユカイ：两侧喷射带 3D 翻滚的彩带纸屑与爆裂星芒。</summary>
    private void LaunchParty()
    {
        var container = NewEffectCanvas();

        for (var i = 0; i < 60; i++)
        {
            var leftSide = i % 2 == 0;
            var pieceWidth = 5 + _random.NextDouble() * 5;
            var pieceHeight = 10 + _random.NextDouble() * 9;
            var tint = PartyTints[_random.Next(PartyTints.Length)];

            var flip = new ScaleTransform(1, 1);
            var rotate = new RotateTransform(_random.NextDouble() * 360);
            var shift = new TranslateTransform();
            var piece = new Rectangle
            {
                Width = pieceWidth,
                Height = pieceHeight,
                RadiusX = 1.2,
                RadiusY = 1.2,
                Fill = FrozenBrush(tint),
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = new TransformGroup { Children = { flip, rotate, shift } },
                Opacity = 0,
                IsHitTestVisible = false
            };

            var startX = leftSide ? 50 + _random.NextDouble() * 180 : StageWidth - 50 - _random.NextDouble() * 180;
            var startY = 340 + _random.NextDouble() * 320;
            Canvas.SetLeft(piece, startX - pieceWidth / 2);
            Canvas.SetTop(piece, startY - pieceHeight / 2);

            var duration = TimeSpan.FromSeconds(2.2 + _random.NextDouble() * 0.6);
            var direction = leftSide ? 1 : -1;

            shift.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(0, direction * (420 + _random.NextDouble() * 380), duration)
                { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } });

            shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimationUsingKeyFrames
            {
                Duration = duration,
                KeyFrames =
                [
                    new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)),
                    new EasingDoubleKeyFrame(-(160 + _random.NextDouble() * 160),
                        KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.52)),
                        new CubicEase { EasingMode = EasingMode.EaseOut }),
                    new EasingDoubleKeyFrame(420 + _random.NextDouble() * 260,
                        KeyTime.FromTimeSpan(duration),
                        new CubicEase { EasingMode = EasingMode.EaseIn })
                ]
            });

            rotate.BeginAnimation(RotateTransform.AngleProperty,
                new DoubleAnimation(rotate.Angle, rotate.Angle + direction * (520 + _random.NextDouble() * 420), duration));
            flip.BeginAnimation(ScaleTransform.ScaleXProperty,
                new DoubleAnimation(1, -1, TimeSpan.FromSeconds(0.22 + _random.NextDouble() * 0.14))
                { AutoReverse = true, RepeatBehavior = new RepeatBehavior(duration) });

            piece.BeginAnimation(OpacityProperty, new DoubleAnimationUsingKeyFrames
            {
                Duration = duration,
                KeyFrames =
                [
                    new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)),
                    new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.1))),
                    new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(duration - TimeSpan.FromSeconds(0.45))),
                    new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(duration))
                ]
            });

            container.Children.Add(piece);
        }

        for (var i = 0; i < 16; i++)
        {
            var leftSide = i % 2 == 0;
            var starSize = 24 + _random.NextDouble() * 34;
            var tint = PartyTints[_random.Next(PartyTints.Length)];

            var scale = new ScaleTransform(0.1, 0.1);
            var rotate = new RotateTransform(_random.NextDouble() * 90);
            var star = new Path
            {
                Data = SparkleGeometry,
                Width = starSize,
                Height = starSize,
                Stretch = Stretch.Fill,
                Fill = FrozenBrush(tint),
                Opacity = 0,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = new TransformGroup { Children = { rotate, scale } },
                IsHitTestVisible = false
            };

            var x = leftSide ? 210 + _random.NextDouble() * 320 : StageWidth - 210 - _random.NextDouble() * 320;
            var y = 260 + _random.NextDouble() * 380;
            Canvas.SetLeft(star, x - starSize / 2);
            Canvas.SetTop(star, y - starSize / 2);

            var delay = TimeSpan.FromSeconds(_random.NextDouble() * 0.45);
            var pop = new DoubleAnimation(0.1, 1.05, TimeSpan.FromSeconds(0.65))
            { BeginTime = delay, EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.55 } };
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, pop.Clone());

            star.BeginAnimation(OpacityProperty, new DoubleAnimationUsingKeyFrames
            {
                BeginTime = delay,
                Duration = TimeSpan.FromSeconds(1.85),
                KeyFrames =
                [
                    new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)),
                    new LinearDoubleKeyFrame(0.92, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.12))),
                    new LinearDoubleKeyFrame(0.55, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(1.0))),
                    new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(1.85)))
                ]
            });

            container.Children.Add(star);
        }

        _partyLayer.Children.Add(container);
        ScheduleClear(_partyLayer, container, 3.0);
    }

    /// <summary>World is Mine·その一/二/三：带皇冠剪影、双层边框与冲击刻线的波普印章，错位盖下。</summary>
    private void LaunchStamp(int number, double delaySeconds)
    {
        var delay = TimeSpan.FromSeconds(delaySeconds);
        var tint = number switch
        {
            1 => Color.FromRgb(0xFF, 0x2E, 0x6A),
            2 => Color.FromRgb(0x39, 0xC5, 0xBB),
            _ => Color.FromRgb(0xFF, 0xB2, 0x00)
        };

        const double size = 124;
        var left = 840 + (number - 1) * 58 + (_random.NextDouble() - 0.5) * 18;
        var top = 460 + (number - 2) * 34 + (_random.NextDouble() - 0.5) * 18;

        var scale = new ScaleTransform(2.3, 2.3);
        var rotate = new RotateTransform(-20);
        var layout = new TransformGroup { Children = { scale, rotate } };

        var innerContent = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        innerContent.Children.Add(new Path
        {
            Data = CrownGeometry,
            Width = 30,
            Height = 18,
            Stretch = Stretch.Fill,
            Fill = FrozenBrush(Color.FromArgb(0xF0, 0xFF, 0xF5, 0xCC)),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 2)
        });
        innerContent.Children.Add(new TextBlock
        {
            Text = number.ToString("D2"),
            FontFamily = new FontFamily("Segoe UI, Consolas"),
            FontSize = 48,
            FontWeight = FontWeights.Black,
            Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            LineHeight = 48,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight
        });

        var innerBorder = new Border
        {
            BorderBrush = FrozenBrush(Color.FromArgb(0xAA, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1.2),
            CornerRadius = new CornerRadius(7),
            Margin = new Thickness(5),
            Child = innerContent
        };

        var plate = new Border
        {
            Width = size,
            Height = size,
            Background = FrozenBrush(Color.FromArgb(0xEA, tint.R, tint.G, tint.B)),
            BorderBrush = FrozenBrush(Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(2.4),
            CornerRadius = new CornerRadius(12),
            Child = innerBorder,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = layout,
            Opacity = 0,
            IsHitTestVisible = false
        };

        Canvas.SetLeft(plate, left);
        Canvas.SetTop(plate, top);

        DoubleAnimationUsingKeyFrames ScalePop() => new()
        {
            BeginTime = delay,
            Duration = TimeSpan.FromSeconds(0.58),
            KeyFrames =
            [
                new LinearDoubleKeyFrame(2.3, KeyTime.FromTimeSpan(TimeSpan.Zero)),
                new EasingDoubleKeyFrame(0.88, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.1)),
                    new CubicEase { EasingMode = EasingMode.EaseOut }),
                new EasingDoubleKeyFrame(1.08, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.24)),
                    new SineEase { EasingMode = EasingMode.EaseInOut }),
                new EasingDoubleKeyFrame(0.98, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.38)),
                    new SineEase { EasingMode = EasingMode.EaseInOut }),
                new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.54)))
            ]
        };

        scale.BeginAnimation(ScaleTransform.ScaleXProperty, ScalePop());
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, ScalePop());

        var baseAngle = number switch { 1 => -10.0, 2 => 6.0, _ => -6.0 };
        rotate.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimationUsingKeyFrames
        {
            BeginTime = delay,
            Duration = TimeSpan.FromSeconds(0.58),
            KeyFrames =
            [
                new LinearDoubleKeyFrame(baseAngle - 12, KeyTime.FromTimeSpan(TimeSpan.Zero)),
                new EasingDoubleKeyFrame(baseAngle + 4, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.1)),
                    new CubicEase { EasingMode = EasingMode.EaseOut }),
                new EasingDoubleKeyFrame(baseAngle - 2, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.3))),
                new EasingDoubleKeyFrame(baseAngle, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.58)))
            ]
        });

        plate.BeginAnimation(OpacityProperty, new DoubleAnimationUsingKeyFrames
        {
            BeginTime = delay,
            Duration = TimeSpan.FromSeconds(1.75),
            KeyFrames =
            [
                new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)),
                new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.06))),
                new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(1.15))),
                new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(1.75)))
            ]
        });

        // 冲击光环 + 8 条放射刻线
        var cx = left + size / 2;
        var cy = top + size / 2;
        var impactScale = new ScaleTransform(0.65, 0.65, cx, cy);
        var impact = new Canvas { Width = StageWidth, Height = StageHeight, RenderTransform = impactScale, Opacity = 0, IsHitTestVisible = false };
        var ring = new Ellipse
        {
            Width = 152,
            Height = 152,
            Stroke = Brushes.White,
            StrokeThickness = 2.0
        };
        Canvas.SetLeft(ring, cx - 76);
        Canvas.SetTop(ring, cy - 76);
        impact.Children.Add(ring);

        for (var k = 0; k < 8; k++)
        {
            var a = k * Math.PI / 4 + Math.PI / 8;
            impact.Children.Add(new Line
            {
                X1 = cx + Math.Cos(a) * 80,
                Y1 = cy + Math.Sin(a) * 80,
                X2 = cx + Math.Cos(a) * 104,
                Y2 = cy + Math.Sin(a) * 104,
                Stroke = FrozenBrush(tint),
                StrokeThickness = 2.4,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            });
        }

        var impactGrow = new DoubleAnimation(0.65, 1.55, TimeSpan.FromSeconds(0.38))
        { BeginTime = delay + TimeSpan.FromSeconds(0.04), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        impactScale.BeginAnimation(ScaleTransform.ScaleXProperty, impactGrow);
        impactScale.BeginAnimation(ScaleTransform.ScaleYProperty, impactGrow.Clone());
        impact.BeginAnimation(OpacityProperty, new DoubleAnimationUsingKeyFrames
        {
            BeginTime = delay + TimeSpan.FromSeconds(0.04),
            Duration = TimeSpan.FromSeconds(0.38),
            KeyFrames =
            [
                new LinearDoubleKeyFrame(0, KeyTime.FromPercent(0)),
                new LinearDoubleKeyFrame(0.9, KeyTime.FromPercent(0.16)),
                new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1))
            ]
        });

        var container = NewEffectCanvas();
        container.Children.Add(impact);
        container.Children.Add(plate);
        _glitchLayer.Children.Add(container);
        ScheduleClear(_glitchLayer, container, delaySeconds + 1.95);
    }

    /// <summary>World is Mine·白いおうまさん：流畅奔腾的白马柔光剪影掠过，沿途洒下金色星芒与星尘。</summary>
    private void LaunchHorse()
    {
        var container = NewEffectCanvas();
        const double width = 520;
        const double height = 316;
        const double durationSeconds = 4.6;

        var move = new TranslateTransform();
        var horse = new Image
        {
            Source = HorseSource,
            Width = width,
            Height = height,
            CacheMode = new BitmapCache(),
            Opacity = 0,
            RenderTransform = move,
            IsHitTestVisible = false
        };
        Canvas.SetLeft(horse, -width - 40);
        Canvas.SetTop(horse, 520);

        move.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(0, StageWidth + width + 100, TimeSpan.FromSeconds(durationSeconds))
            { EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } });

        // 奔跑时的轻微上下起伏律动
        move.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, -14, TimeSpan.FromSeconds(0.34))
        {
            AutoReverse = true,
            RepeatBehavior = new RepeatBehavior(TimeSpan.FromSeconds(durationSeconds)),
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        });

        horse.BeginAnimation(OpacityProperty, new DoubleAnimationUsingKeyFrames
        {
            Duration = TimeSpan.FromSeconds(durationSeconds),
            KeyFrames =
            [
                new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)),
                new LinearDoubleKeyFrame(0.24, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.55))),
                new LinearDoubleKeyFrame(0.22, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(3.8))),
                new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(durationSeconds)))
            ]
        });

        container.Children.Add(horse);

        // 沿奔跑轨迹撒落淡金星尘与四角微星
        var dustGold = FrozenBrush(Color.FromArgb(0xDC, 0xFF, 0xE4, 0x9E));
        var dustWhite = FrozenBrush(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF));

        for (var i = 0; i < 38; i++)
        {
            var isStar = i % 3 == 0;
            var dotSize = isStar ? 8 + _random.NextDouble() * 8 : 2.2 + _random.NextDouble() * 3.0;
            var shift = new TranslateTransform();

            FrameworkElement dust = isStar
                ? new Path
                {
                    Data = SparkleGeometry,
                    Width = dotSize,
                    Height = dotSize,
                    Stretch = Stretch.Fill,
                    Fill = dustGold,
                    Opacity = 0,
                    RenderTransform = shift,
                    IsHitTestVisible = false
                }
                : new Ellipse
                {
                    Width = dotSize,
                    Height = dotSize,
                    Fill = i % 2 == 0 ? dustGold : dustWhite,
                    Opacity = 0,
                    RenderTransform = shift,
                    IsHitTestVisible = false
                };

            var progress = (i + 0.5) / 38.0;
            var x = 20 + progress * (StageWidth - 40) + (_random.NextDouble() - 0.5) * 32;
            var y = 610 + _random.NextDouble() * 140;
            Canvas.SetLeft(dust, x);
            Canvas.SetTop(dust, y);

            var begin = TimeSpan.FromSeconds(durationSeconds * (0.12 + progress * 0.74));
            var dustLife = TimeSpan.FromSeconds(1.25);

            shift.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(0, -24 - _random.NextDouble() * 48, dustLife)
                { BeginTime = begin, EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            shift.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(0, -28 - _random.NextDouble() * 52, dustLife)
                { BeginTime = begin, EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });

            dust.BeginAnimation(OpacityProperty, new DoubleAnimationUsingKeyFrames
            {
                BeginTime = begin,
                Duration = dustLife,
                KeyFrames =
                [
                    new LinearDoubleKeyFrame(0, KeyTime.FromPercent(0)),
                    new LinearDoubleKeyFrame(0.85, KeyTime.FromPercent(0.2)),
                    new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1))
                ]
            });

            container.Children.Add(dust);
        }

        _trailLayer.Children.Add(container);
        ScheduleClear(_trailLayer, container, durationSeconds + 0.9);
    }

    /// <summary>给正在下的雪、雨、气泡挂一阵斜上的风，飘一把再柔和回位。</summary>
    private void GustFields()
    {
        var duration = TimeSpan.FromSeconds(2.6);
        foreach (var (_, gust) in _gusts)
        {
            gust.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimationUsingKeyFrames
            {
                Duration = duration,
                KeyFrames =
                [
                    new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)),
                    new EasingDoubleKeyFrame(115, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.95)),
                        new CubicEase { EasingMode = EasingMode.EaseOut }),
                    new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(duration),
                        new CubicEase { EasingMode = EasingMode.EaseIn })
                ]
            });

            gust.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimationUsingKeyFrames
            {
                Duration = duration,
                KeyFrames =
                [
                    new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)),
                    new EasingDoubleKeyFrame(-220, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.95)),
                        new CubicEase { EasingMode = EasingMode.EaseOut }),
                    new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(duration),
                        new CubicEase { EasingMode = EasingMode.EaseIn })
                ]
            });
        }
    }

    // ---------------------------------------------------------------- 冻结矢量资产与通用工具

    private void ScheduleClear(Canvas layer, UIElement element, double seconds)
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(seconds) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            _timers.Remove(timer);
            layer.Children.Remove(element);
        };
        _timers.Add(timer);
        timer.Start();
    }

    private static Canvas NewEffectCanvas() => new()
    {
        Width = StageWidth,
        Height = StageHeight,
        IsHitTestVisible = false,
        ClipToBounds = false
    };

    private static Canvas NewInnerLayer() => new()
    {
        Width = StageWidth,
        Height = StageHeight,
        IsHitTestVisible = false,
        ClipToBounds = false
    };

    private static SolidColorBrush FrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Geometry FreezeGeometry(string pathData)
    {
        var geo = Geometry.Parse(pathData);
        if (geo.CanFreeze) geo.Freeze();
        return geo;
    }

    /// <summary>双向羽化丝带画刷（纵向柔边，横向两端渐隐，零 Shader 模糊成本）。</summary>
    private static Brush SoftRibbonBrush(Color color)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0.5),
            EndPoint = new Point(1, 0.5),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0, color.R, color.G, color.B), 0),
                new GradientStop(color, 0.14),
                new GradientStop(color, 0.86),
                new GradientStop(Color.FromArgb(0, color.R, color.G, color.B), 1)
            }
        };
        brush.Freeze();
        return brush;
    }

    private static RadialGradientBrush RadialGlow(Color color)
    {
        var brush = new RadialGradientBrush
        {
            GradientStops =
            {
                new GradientStop(color, 0),
                new GradientStop(Color.FromArgb((byte)(color.A * 0.45), color.R, color.G, color.B), 0.48),
                new GradientStop(Color.FromArgb(0, color.R, color.G, color.B), 1)
            }
        };
        brush.Freeze();
        return brush;
    }

    private static PointCollection HexagonPoints(double size)
    {
        var radius = size / 2;
        var points = new PointCollection(6);
        for (var i = 0; i < 6; i++)
        {
            var angle = Math.PI / 3 * i - Math.PI / 2;
            points.Add(new Point(radius + radius * Math.Cos(angle), radius + radius * Math.Sin(angle)));
        }
        points.Freeze();
        return points;
    }

    /// <summary>双层菊花烟花位图：中心强光 + 外圈微垂射线亮珠 + 内圈白金花蕊。</summary>
    private static ImageSource BuildStar(Color tint)
    {
        const double box = BurstBox;
        const double center = box / 2;
        const double maxRadius = box / 2 - 10;
        var random = new Random(97 ^ tint.GetHashCode());

        var group = new DrawingGroup();
        using (var dc = group.Open())
        {
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, box, box));

            // 中心光晕
            var glow = new RadialGradientBrush
            {
                GradientStops =
                {
                    new GradientStop(Color.FromArgb(0xF0, 0xFF, 0xFF, 0xFF), 0),
                    new GradientStop(Color.FromArgb(0x98, tint.R, tint.G, tint.B), 0.35),
                    new GradientStop(Color.FromArgb(0x00, tint.R, tint.G, tint.B), 1)
                }
            };
            glow.Freeze();
            dc.DrawEllipse(glow, null, new Point(center, center), 56, 56);

            // 外圈 42 条带轻微重力弧度的烟花射线与亮珠
            for (var i = 0; i < 42; i++)
            {
                var angle = i / 42.0 * Math.PI * 2 + (random.NextDouble() - 0.5) * 0.06;
                var length = maxRadius * (0.64 + random.NextDouble() * 0.34);
                var start = new Point(center + Math.Cos(angle) * 18, center + Math.Sin(angle) * 18);
                var mid = new Point(center + Math.Cos(angle) * (length * 0.62), center + Math.Sin(angle) * (length * 0.62) + 4);
                var end = new Point(center + Math.Cos(angle) * length, center + Math.Sin(angle) * length + 12);

                var rayBrush = new LinearGradientBrush(
                    Color.FromArgb(0x18, tint.R, tint.G, tint.B),
                    Color.FromArgb((byte)(0xA8 + random.Next(0x50)), tint.R, tint.G, tint.B),
                    start, end)
                { MappingMode = BrushMappingMode.Absolute };
                rayBrush.Freeze();

                var pen = new Pen(rayBrush, 1.2 + random.NextDouble() * 1.4)
                { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
                pen.Freeze();

                var arc = new StreamGeometry();
                using (var ctx = arc.Open())
                {
                    ctx.BeginFigure(start, false, false);
                    ctx.QuadraticBezierTo(mid, end, true, true);
                }
                arc.Freeze();
                dc.DrawGeometry(null, pen, arc);

                var tipHalo = RadialGlow(Color.FromArgb(0xB0, tint.R, tint.G, tint.B));
                dc.DrawEllipse(tipHalo, null, end, 6.2, 6.2);
                dc.DrawEllipse(Brushes.White, null, end, 2.0, 2.0);
            }

            // 内圈 22 条白金花蕊
            for (var i = 0; i < 22; i++)
            {
                var angle = i / 22.0 * Math.PI * 2 + 0.14;
                var length = maxRadius * (0.32 + random.NextDouble() * 0.22);
                var start = new Point(center + Math.Cos(angle) * 10, center + Math.Sin(angle) * 10);
                var end = new Point(center + Math.Cos(angle) * length, center + Math.Sin(angle) * length + 4);
                var pen = new Pen(FrozenBrush(Color.FromArgb(0xCC, 0xFF, 0xFA, 0xE6)), 1.3)
                { EndLineCap = PenLineCap.Round };
                pen.Freeze();
                dc.DrawLine(pen, start, end);
                dc.DrawEllipse(Brushes.White, null, end, 1.5, 1.5);
            }
        }

        group.Freeze();
        var image = new DrawingImage(group);
        image.Freeze();
        return image;
    }

    /// <summary>流畅奔腾的白马柔光剪影：连续三次贝塞尔躯干四肢 + 飞扬鬃毛 + 多股流尾。</summary>
    private static ImageSource BuildHorse()
    {
        var group = new DrawingGroup();
        using (var dc = group.Open())
        {
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, 560, 340));

            // 骏马主体轮廓（朝右飞奔）
            var body = new StreamGeometry();
            using (var ctx = body.Open())
            {
                ctx.BeginFigure(new Point(405, 52), true, true);
                // 双耳
                ctx.LineTo(new Point(412, 30), true, false);
                ctx.LineTo(new Point(422, 48), true, false);
                ctx.LineTo(new Point(432, 32), true, false);
                ctx.LineTo(new Point(434, 52), true, false);
                // 额头、鼻梁与口吻
                ctx.BezierTo(new Point(450, 58), new Point(468, 72), new Point(484, 92), true, true);
                ctx.BezierTo(new Point(488, 100), new Point(482, 110), new Point(470, 110), true, true);
                ctx.BezierTo(new Point(454, 108), new Point(442, 102), new Point(426, 102), true, true);
                // 颈下至饱满前胸
                ctx.BezierTo(new Point(412, 116), new Point(402, 140), new Point(392, 166), true, true);
                ctx.BezierTo(new Point(388, 182), new Point(378, 194), new Point(366, 200), true, true);
                // 前探前腿
                ctx.BezierTo(new Point(384, 212), new Point(406, 220), new Point(424, 226), true, true);
                ctx.BezierTo(new Point(440, 238), new Point(456, 256), new Point(468, 272), true, true);
                ctx.LineTo(new Point(458, 279), true, false);
                ctx.BezierTo(new Point(444, 264), new Point(428, 248), new Point(414, 240), true, true);
                ctx.BezierTo(new Point(392, 234), new Point(372, 224), new Point(352, 214), true, true);
                // 内收前腿
                ctx.BezierTo(new Point(356, 234), new Point(362, 252), new Point(354, 266), true, true);
                ctx.BezierTo(new Point(342, 282), new Point(326, 294), new Point(312, 298), true, true);
                ctx.LineTo(new Point(306, 290), true, false);
                ctx.BezierTo(new Point(320, 282), new Point(332, 268), new Point(338, 256), true, true);
                ctx.BezierTo(new Point(338, 242), new Point(330, 228), new Point(322, 220), true, true);
                // 腹部流线
                ctx.BezierTo(new Point(290, 226), new Point(254, 224), new Point(222, 212), true, true);
                // 前迈后腿
                ctx.BezierTo(new Point(228, 234), new Point(232, 252), new Point(222, 268), true, true);
                ctx.BezierTo(new Point(234, 286), new Point(244, 300), new Point(248, 314), true, true);
                ctx.LineTo(new Point(236, 316), true, false);
                ctx.BezierTo(new Point(228, 300), new Point(216, 282), new Point(206, 266), true, true);
                ctx.BezierTo(new Point(208, 248), new Point(204, 232), new Point(194, 218), true, true);
                // 后蹬后腿
                ctx.BezierTo(new Point(180, 236), new Point(160, 258), new Point(138, 274), true, true);
                ctx.BezierTo(new Point(118, 290), new Point(96, 302), new Point(76, 308), true, true);
                ctx.LineTo(new Point(72, 298), true, false);
                ctx.BezierTo(new Point(94, 288), new Point(118, 272), new Point(136, 252), true, true);
                // 臀部、腰背与弓颈
                ctx.BezierTo(new Point(156, 230), new Point(168, 202), new Point(170, 174), true, true);
                ctx.BezierTo(new Point(172, 146), new Point(192, 128), new Point(224, 128), true, true);
                ctx.BezierTo(new Point(260, 128), new Point(296, 134), new Point(326, 124), true, true);
                ctx.BezierTo(new Point(352, 108), new Point(376, 76), new Point(405, 52), true, true);
            }
            body.Freeze();

            // 飘扬鬃毛
            var mane = new StreamGeometry();
            using (var ctx = mane.Open())
            {
                ctx.BeginFigure(new Point(402, 54), true, true);
                ctx.BezierTo(new Point(378, 52), new Point(354, 62), new Point(332, 76), true, true);
                ctx.BezierTo(new Point(354, 72), new Point(368, 70), new Point(376, 74), true, true);
                ctx.BezierTo(new Point(348, 80), new Point(320, 92), new Point(298, 108), true, true);
                ctx.BezierTo(new Point(326, 104), new Point(342, 104), new Point(350, 110), true, true);
                ctx.BezierTo(new Point(368, 92), new Point(386, 72), new Point(402, 54), true, true);
            }
            mane.Freeze();

            // 多股飘逸马尾
            var tail = new StreamGeometry();
            using (var ctx = tail.Open())
            {
                ctx.BeginFigure(new Point(176, 148), true, true);
                ctx.BezierTo(new Point(132, 128), new Point(78, 144), new Point(36, 184), true, true);
                ctx.BezierTo(new Point(74, 166), new Point(108, 166), new Point(122, 174), true, true);
                ctx.BezierTo(new Point(82, 184), new Point(46, 206), new Point(24, 232), true, true);
                ctx.BezierTo(new Point(68, 212), new Point(116, 198), new Point(146, 184), true, true);
                ctx.BezierTo(new Point(160, 176), new Point(170, 164), new Point(176, 148), true, true);
            }
            tail.Freeze();

            var bodyFill = new LinearGradientBrush(
                Color.FromArgb(0xC8, 0xFF, 0xFF, 0xFF),
                Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF),
                new Point(0, 0.5), new Point(1, 0.5));
            bodyFill.Freeze();

            var outerAura = new Pen(FrozenBrush(Color.FromArgb(0x36, 0xFF, 0xFA, 0xE6)), 10)
            { LineJoin = PenLineJoin.Round };
            outerAura.Freeze();

            var innerGlow = new Pen(FrozenBrush(Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF)), 3.5)
            { LineJoin = PenLineJoin.Round };
            innerGlow.Freeze();

            dc.DrawGeometry(null, outerAura, tail);
            dc.DrawGeometry(null, outerAura, mane);
            dc.DrawGeometry(null, outerAura, body);

            dc.DrawGeometry(FrozenBrush(Color.FromArgb(0xD4, 0xFF, 0xFF, 0xFF)), null, tail);
            dc.DrawGeometry(FrozenBrush(Color.FromArgb(0xE0, 0xFF, 0xFF, 0xFF)), null, mane);
            dc.DrawGeometry(bodyFill, innerGlow, body);
        }

        group.Freeze();
        var image = new DrawingImage(group);
        image.Freeze();
        return image;
    }

    /// <summary>线框地球仪静态球壳 + 纬线 + 极轴，配合动态经线完成真 3D 旋转。</summary>
    private static ImageSource BuildGlobeBackdrop()
    {
        const double size = 500;
        const double center = size / 2;
        const double radius = 234;

        var group = new DrawingGroup();
        using (var dc = group.Open())
        {
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, size, size));

            var auraPen = new Pen(FrozenBrush(Color.FromArgb(0x36, 0x7D, 0xD3, 0xFC)), 6.5);
            auraPen.Freeze();
            var outlinePen = new Pen(FrozenBrush(Color.FromArgb(0xD8, 0xE2, 0xF4, 0xFF)), 1.8);
            outlinePen.Freeze();
            var latPen = new Pen(FrozenBrush(Color.FromArgb(0x64, 0xD4, 0xEC, 0xFF)), 1.15);
            latPen.Freeze();
            var eqPen = new Pen(FrozenBrush(Color.FromArgb(0x9A, 0xBA, 0xE6, 0xFD)), 1.45);
            eqPen.Freeze();

            // 地轴两端微伸出的细针
            dc.DrawLine(latPen, new Point(center, center - radius - 14), new Point(center, center + radius + 14));

            // 球面外廓与柔光环
            dc.DrawEllipse(null, auraPen, new Point(center, center), radius, radius);
            dc.DrawEllipse(null, outlinePen, new Point(center, center), radius, radius);

            // 纬线（中线赤道略亮）
            foreach (var offset in new[] { -0.72, -0.40, 0.0, 0.40, 0.72 })
            {
                var rx = radius * Math.Sqrt(Math.Max(0.05, 1 - offset * offset));
                dc.DrawEllipse(null, offset == 0 ? eqPen : latPen,
                    new Point(center, center + radius * offset), rx, radius * 0.13);
            }
        }

        group.Freeze();
        var image = new DrawingImage(group);
        image.Freeze();
        return image;
    }

    private static bool Match(string text, string key) => Normalize(text).Contains(key, StringComparison.Ordinal);

    private static string Normalize(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;

        var buffer = new char[text.Length];
        var length = 0;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c)) continue;
            if (c is '.' or ',' or '!' or '?' or '(' or ')' or '（' or '）' or '、' or '。' or '，' or '！' or '？'
                or '「' or '」' or '『' or '』' or '【' or '】' or '-' or '_' or '~' or '～' or ':' or '：' or '・')
                continue;

            buffer[length++] = char.ToLowerInvariant(c);
        }

        return new string(buffer, 0, length);
    }
}