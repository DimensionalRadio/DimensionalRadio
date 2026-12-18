using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 「Philosophyz」专属透明粒子层：常驻冷灰白星尘，五段推进——
/// 夜裂 → 碧火 → 改写 → 碎壁 → 赤血，常驻色温随段落平滑切换（冷灰 → 青蓝 → 绯红）。
///
/// 不碰宿主背景与歌词 DOM，瞬时几何与笔刷全部冻结；只有常驻星尘的色温笔刷可变，过渡结束即停写。
/// 没匹配到曲目时整层不订阅 Rendering，零开销。
/// </summary>
internal sealed class RewriteSongEffects : Canvas
{
    private const double StageWidth = 1600;
    private const double StageHeight = 900;
    private const double CenterX = StageWidth / 2;
    private const double CenterY = StageHeight / 2;
    private const int DustTarget = 34;
    private const int FlameCap = 40;

    // 段号 2（改写）不在这里：它允许随新句重放，赤血前后换配色
    private const int StageCrack = 0;
    private const int StageBlueFire = 1;
    private const int StageShatter = 3;
    private const int StageBlood = 4;

    private static readonly Color[] ColdTints =
    [
        Color.FromRgb(0xE5, 0xE7, 0xEB),
        Color.FromRgb(0xD1, 0xD5, 0xDB),
        Color.FromRgb(0xF3, 0xF4, 0xF6)
    ];

    private static readonly Color[] BlueTints =
    [
        Color.FromRgb(0x38, 0xBD, 0xF8),
        Color.FromRgb(0x2D, 0xD4, 0xBF)
    ];

    private static readonly Color[] BloodTints =
    [
        Color.FromRgb(0xF4, 0x3F, 0x5E),
        Color.FromRgb(0xFB, 0x71, 0x85)
    ];

    private static readonly Color ColdWhite = Color.FromRgb(0xE0, 0xF2, 0xFE);
    private static readonly Color RewriteBlue = Color.FromRgb(0x38, 0xBD, 0xF8);
    private static readonly Color RewriteRed = Color.FromRgb(0xF4, 0x3F, 0x5E);

    private static readonly Geometry DiamondGeometry = FreezeGeometry("M 0.5,0 L 1,0.5 L 0.5,1 L 0,0.5 Z");

    private static readonly Geometry[] ShardGeometries =
    [
        FreezeGeometry("M 0.15,0.05 L 0.95,0.25 L 0.42,0.96 Z"),
        FreezeGeometry("M 0.50,0.00 L 1.00,0.68 L 0.28,0.98 L 0.02,0.40 Z"),
        FreezeGeometry("M 0.08,0.22 L 0.92,0.04 L 0.72,0.94 Z")
    ];

    private static readonly Brush[] FlameBrushes =
    [
        Freeze(new RadialGradientBrush
        {
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0xF0, 0xE0, 0xF2, 0xFE), 0),
                new GradientStop(Color.FromArgb(0xB0, 0x38, 0xBD, 0xF8), 0.36),
                new GradientStop(Color.FromArgb(0x00, 0x2D, 0xD4, 0xBF), 1)
            }
        }),
        Freeze(new RadialGradientBrush
        {
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0xF0, 0xFF, 0xE4, 0xE6), 0),
                new GradientStop(Color.FromArgb(0xB0, 0xF4, 0x3F, 0x5E), 0.36),
                new GradientStop(Color.FromArgb(0x00, 0xFB, 0x71, 0x85), 1)
            }
        })
    ];

    private enum Kind { Dust, Flame }

    private sealed class Particle
    {
        public FrameworkElement Visual = null!;
        public TranslateTransform Move = new();
        public ScaleTransform Scale = new(1, 1);
        public Kind Kind;
        public double X;
        public double Y;
        public double Vx;
        public double Vy;
        public double Radius;
        public double Phase;
        public double Alpha;
        public double Born;
        public double Life;
        public Color Tint;
        public Color From;
        public Color To;
        public RadialGradientBrush? Glow;
    }

    private readonly Random _random = new();
    private readonly List<Particle> _particles = [];
    private readonly HashSet<int> _fired = [];
    private readonly Stopwatch _clock = new();
    private INotifyPropertyChanged? _source;

    private bool _mounted;
    private string _lastLyric = string.Empty;
    private double _lastTick;
    private double _nextDust;
    private double _surgeUntil;
    private double _tintStart;
    private double _tintEnd;
    private double _rewriteAt;
    private bool _bloodFired;

    public RewriteSongEffects()
    {
        Width = StageWidth;
        Height = StageHeight;
        Background = null;
        IsHitTestVisible = false;
        ClipToBounds = true;
        DataContextChanged += OnContextChanged;
        Loaded += (_, _) => Reconcile();
        Unloaded += (_, _) => Unmount();
    }

    private void OnContextChanged(object? sender, DependencyPropertyChangedEventArgs e)
    {
        if (_source is not null) _source.PropertyChanged -= OnSourceChanged;
        _source = e.NewValue as INotifyPropertyChanged;
        if (_source is not null) _source.PropertyChanged += OnSourceChanged;

        Unmount();
        Reconcile();
    }

    private void OnSourceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is "EffectTitle" or "IsPlaying" or "LyricText")
            Reconcile();
    }

    private (string Title, string Lyric, bool Playing) ReadState() => DataContext switch
    {
        ViewModels.ShowViewModel viewModel => (viewModel.EffectTitle, viewModel.LyricText, viewModel.IsPlaying),
        StageSnapshot snapshot => (snapshot.EffectTitle, snapshot.LyricText, snapshot.IsPlaying),
        _ => (string.Empty, string.Empty, false)
    };

    private void Reconcile()
    {
        var (title, lyric, playing) = ReadState();
        var wanted = playing && Normalize(title).Contains("philosophyz", StringComparison.Ordinal);

        if (wanted && !_mounted) Mount();
        else if (!wanted && _mounted) Unmount();

        if (!_mounted) return;

        if (!string.Equals(lyric, _lastLyric, StringComparison.Ordinal))
        {
            _lastLyric = lyric;
            var text = Normalize(lyric);
            if (text.Length > 0) Trigger(text);
        }
    }

    private void Mount()
    {
        if (_mounted) return;
        _mounted = true;
        _clock.Restart();
        _lastTick = 0;
        _nextDust = 0;
        _surgeUntil = -1;
        _tintStart = -1;
        _tintEnd = -1;
        _rewriteAt = -1;
        _bloodFired = false;
        _lastLyric = string.Empty;
        _fired.Clear();

        for (var i = 0; i < DustTarget; i++)
            AddDust(_random.NextDouble() * StageWidth, _random.NextDouble() * StageHeight);

        CompositionTarget.Rendering += OnRendering;
    }

    private void Unmount()
    {
        if (!_mounted)
        {
            Children.Clear();
            _particles.Clear();
            return;
        }

        _mounted = false;
        CompositionTarget.Rendering -= OnRendering;
        _clock.Stop();
        Children.Clear();
        _particles.Clear();
        _fired.Clear();
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        if (!_mounted || !IsVisible) return;

        var now = _clock.Elapsed.TotalSeconds;
        var dt = Math.Min(0.05, now - _lastTick);
        if (dt <= 0) return;
        _lastTick = now;

        SpawnAmbient(now);
        UpdateParticles(now, dt);
    }

    // ---------------------------------------------------------------- 常驻星尘

    private void SpawnAmbient(double now)
    {
        if (now < _nextDust) return;

        var dust = 0;
        foreach (var p in _particles)
            if (p.Kind == Kind.Dust) dust++;
        if (dust >= DustTarget) return;

        _nextDust = now + 0.18;
        AddDust(_random.NextDouble() * StageWidth, StageHeight + 18);
    }

    private void AddDust(double x, double y)
    {
        var palette = CurrentPalette();
        var tint = palette[_random.Next(palette.Length)];
        var big = _random.NextDouble() < 0.18;
        var radius = big ? 8 + _random.NextDouble() * 5 : 2 + _random.NextDouble() * 3.4;
        var glow = SoftGlow(tint, 0xC0);

        var particle = new Particle
        {
            Kind = Kind.Dust,
            X = x,
            Y = y,
            Vx = (_random.NextDouble() - 0.5) * 7,
            Vy = -(9 + _random.NextDouble() * 20),
            Radius = radius,
            Phase = _random.NextDouble() * Math.PI * 2,
            Alpha = big ? 0.30 + _random.NextDouble() * 0.24 : 0.26 + _random.NextDouble() * 0.3,
            Tint = tint,
            From = tint,
            To = tint,
            Glow = glow
        };

        var dot = new Ellipse
        {
            Width = radius * 2,
            Height = radius * 2,
            Fill = glow,
            IsHitTestVisible = false,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new TransformGroup { Children = { particle.Scale, particle.Move } }
        };

        particle.Visual = dot;
        Children.Add(dot);
        _particles.Add(particle);
    }

    private Color[] CurrentPalette() => _bloodFired ? BloodTints : (_fired.Contains(StageBlueFire) ? BlueTints : ColdTints);

    /// <summary>色温平滑过渡：逐粒把当前色记成起点，窗口外不写笔刷。</summary>
    private void MorphTint(Color[] palette, double seconds)
    {
        var now = _clock.Elapsed.TotalSeconds;
        _tintStart = now;
        _tintEnd = now + seconds;

        foreach (var p in _particles)
        {
            if (p.Kind != Kind.Dust) continue;
            p.From = p.Tint;
            p.To = palette[_random.Next(palette.Length)];
        }
    }

    // ---------------------------------------------------------------- 歌词分段

    private void Trigger(string lyric)
    {
        var now = _clock.Elapsed.TotalSeconds;

        if (lyric.Contains("ひび割れた夜", StringComparison.Ordinal))
            Fire(StageCrack, NightCracks);

        if (lyric.Contains("碧い火", StringComparison.Ordinal))
            Fire(StageBlueFire, () =>
            {
                MorphTint(BlueTints, 1.2);
                BlueFireSurge();
            });

        // 改写段允许随新句重放：赤血之前走青蓝，之后红蓝交错
        if (lyric.Contains("書き換える", StringComparison.Ordinal) && now >= _rewriteAt)
        {
            _rewriteAt = now + 0.8;
            RewriteSweep();
        }

        if (lyric.Contains("嘆きの壁を砕き", StringComparison.Ordinal))
            Fire(StageShatter, ShatterWall);

        if (lyric.Contains("赤い血", StringComparison.Ordinal))
            Fire(StageBlood, () =>
            {
                _bloodFired = true;
                MorphTint(BloodTints, 1.6);
                _surgeUntil = now + 2.8;
                BloodFireSurge();
            });
    }

    private void Fire(int stage, Action play)
    {
        if (_fired.Contains(stage)) return;
        _fired.Add(stage);
        play();
    }

    /// <summary>a 段：边缘 3~4 组带分叉支裂的极细冷白折线裂纹，双闪后淡出，不进中心歌词区。</summary>
    private void NightCracks()
    {
        var count = 3 + _random.Next(2);
        var glowBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x3C, ColdWhite.R, ColdWhite.G, ColdWhite.B)));
        var coreBrush = Freeze(new SolidColorBrush(Color.FromArgb(0xEE, 0xFF, 0xFF, 0xFF)));

        for (var i = 0; i < count; i++)
        {
            var (main, branches) = BuildEdgeCrack();
            var group = new Canvas { Width = StageWidth, Height = StageHeight, Opacity = 0, IsHitTestVisible = false };

            void AddPolyline(PointCollection pts, double glowW, double coreW)
            {
                group.Children.Add(new Polyline
                {
                    Points = pts,
                    Stroke = glowBrush,
                    StrokeThickness = glowW,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    StrokeLineJoin = PenLineJoin.Round,
                    IsHitTestVisible = false
                });
                group.Children.Add(new Polyline
                {
                    Points = pts,
                    Stroke = coreBrush,
                    StrokeThickness = coreW,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    StrokeLineJoin = PenLineJoin.Round,
                    IsHitTestVisible = false
                });
            }

            AddPolyline(main, 4.2, 0.9);
            foreach (var branch in branches) AddPolyline(branch, 2.6, 0.55);
            Children.Add(group);

            var delay = i * 0.085;
            var fade = Keys(0.68, delay, f =>
            {
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.94, KeyTime.FromPercent(0.1)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.22, KeyTime.FromPercent(0.34)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.74, KeyTime.FromPercent(0.5)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
            });
            fade.Completed += (_, _) => Children.Remove(group);
            group.BeginAnimation(OpacityProperty, fade);
        }
    }

    /// <summary>从四条边之一往画面内裂进 4~6 折并带 1~2 条细微支裂，最远只到边内 260px，中心留给歌词。</summary>
    private (PointCollection Main, List<PointCollection> Branches) BuildEdgeCrack()
    {
        var edge = _random.Next(4);
        double x, y, dx, dy;
        switch (edge)
        {
            case 0:
                x = 140 + _random.NextDouble() * (StageWidth - 280);
                y = 0;
                dx = (_random.NextDouble() - 0.5) * 44;
                dy = 32 + _random.NextDouble() * 24;
                break;
            case 1:
                x = 140 + _random.NextDouble() * (StageWidth - 280);
                y = StageHeight;
                dx = (_random.NextDouble() - 0.5) * 44;
                dy = -(32 + _random.NextDouble() * 24);
                break;
            case 2:
                x = 0;
                y = 110 + _random.NextDouble() * (StageHeight - 220);
                dx = 32 + _random.NextDouble() * 24;
                dy = (_random.NextDouble() - 0.5) * 44;
                break;
            default:
                x = StageWidth;
                y = 110 + _random.NextDouble() * (StageHeight - 220);
                dx = -(32 + _random.NextDouble() * 24);
                dy = (_random.NextDouble() - 0.5) * 44;
                break;
        }

        var points = new PointCollection { new(x, y) };
        var branches = new List<PointCollection>();
        var segments = 4 + _random.Next(3);
        for (var i = 0; i < segments; i++)
        {
            x = Math.Clamp(x + dx + (_random.NextDouble() - 0.5) * 32, 0, StageWidth);
            y = Math.Clamp(y + dy + (_random.NextDouble() - 0.5) * 32, 0, StageHeight);
            points.Add(new Point(x, y));

            if (i is 1 or 3 && branches.Count < 2)
            {
                var bx = x;
                var by = y;
                var sign = _random.Next(2) == 0 ? 1 : -1;
                var bPts = new PointCollection { new(bx, by) };
                for (var b = 0; b < 2; b++)
                {
                    bx = Math.Clamp(bx + (dx * 0.55 - dy * 0.45 * sign) + (_random.NextDouble() - 0.5) * 18, 0, StageWidth);
                    by = Math.Clamp(by + (dy * 0.55 + dx * 0.45 * sign) + (_random.NextDouble() - 0.5) * 18, 0, StageHeight);
                    bPts.Add(new Point(bx, by));
                }
                bPts.Freeze();
                branches.Add(bPts);
            }
        }
        points.Freeze();
        return (points, branches);
    }

    /// <summary>b 段：底部双层青蓝/碧绿柔光火浪上涌，外加 20 颗摇曳碧火余烬。</summary>
    private void BlueFireSurge()
    {
        BottomFireWave(Color.FromRgb(0x2D, 0xD4, 0xBF), Color.FromRgb(0x38, 0xBD, 0xF8), 0.22);
        SpawnFlames(20, blood: false);
    }

    /// <summary>e 段：底部深绯红双层柔光火浪上涌，外加 18 颗炽热绯红上升余烬。</summary>
    private void BloodFireSurge()
    {
        BottomFireWave(Color.FromRgb(0xF4, 0x3F, 0x5E), Color.FromRgb(0xFB, 0x71, 0x85), 0.20);
        SpawnFlames(18, blood: true);
    }

    private void BottomFireWave(Color primary, Color secondary, double peakOpacity)
    {
        var specs = new (double Width, double Height, Color Tint, double Peak, double Delay)[]
        {
            (1080, 350, primary, peakOpacity, 0),
            (760, 260, secondary, peakOpacity * 0.78, 0.14)
        };

        foreach (var spec in specs)
        {
            var glow = new Ellipse
            {
                Width = spec.Width,
                Height = spec.Height,
                Opacity = 0,
                IsHitTestVisible = false,
                Fill = Freeze(SoftGlow(spec.Tint, 0xE2))
            };
            Canvas.SetLeft(glow, CenterX - spec.Width / 2);
            Canvas.SetTop(glow, StageHeight - spec.Height * 0.44);
            var move = new TranslateTransform();
            glow.RenderTransform = move;
            Children.Insert(0, glow);

            move.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(0, -340, TimeSpan.FromSeconds(2.0))
                { BeginTime = TimeSpan.FromSeconds(spec.Delay), EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } });

            var fade = Keys(2.0, spec.Delay, f =>
            {
                f.KeyFrames.Add(new LinearDoubleKeyFrame(spec.Peak, KeyTime.FromPercent(0.24)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(spec.Peak * 0.55, KeyTime.FromPercent(0.66)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
            });
            fade.Completed += (_, _) => Children.Remove(glow);
            glow.BeginAnimation(OpacityProperty, fade);
        }
    }

    private void SpawnFlames(int count, bool blood)
    {
        var brush = FlameBrushes[blood ? 1 : 0];
        var now = _clock.Elapsed.TotalSeconds;

        for (var i = 0; i < count; i++)
        {
            if (_particles.Count >= DustTarget + FlameCap) break;

            var radius = 4 + _random.NextDouble() * 7;
            var particle = new Particle
            {
                Kind = Kind.Flame,
                X = CenterX + (_random.NextDouble() - 0.5) * 860,
                Y = StageHeight - 20 + _random.NextDouble() * 60,
                Vx = (_random.NextDouble() - 0.5) * 26,
                Vy = -(120 + _random.NextDouble() * 150),
                Radius = radius,
                Phase = _random.NextDouble() * Math.PI * 2,
                Alpha = 0.4 + _random.NextDouble() * 0.35,
                Born = now + i * 0.045,
                Life = 1.5 + _random.NextDouble() * 1.0
            };

            var dot = new Ellipse
            {
                Width = radius * 2,
                Height = radius * 2,
                Fill = brush,
                Opacity = 0,
                IsHitTestVisible = false,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = new TransformGroup { Children = { particle.Scale, particle.Move } }
            };

            particle.Visual = dot;
            Children.Add(dot);
            _particles.Add(particle);
        }
    }

    /// <summary>c 段：2~3 组双线（主光丝 + 平行极细副线）扫过 + 9 片空心/实心交错菱形光片，赤血之后红蓝交错。</summary>
    private void RewriteSweep()
    {
        var lines = 2 + _random.Next(2);
        for (var i = 0; i < lines; i++)
        {
            var tint = _bloodFired
                ? (i % 2 == 0 ? RewriteRed : RewriteBlue)
                : (i % 2 == 0 ? RewriteBlue : Color.FromRgb(0x2D, 0xD4, 0xBF));
            var y = 140 + _random.NextDouble() * (StageHeight - 280);
            var width = 640 + _random.NextDouble() * 540;
            var leftToRight = i % 2 == 0;

            var band = new Grid { Width = width, Height = 10, Opacity = 0, IsHitTestVisible = false };
            var grad = Freeze(new LinearGradientBrush
            {
                StartPoint = new Point(0, 0.5),
                EndPoint = new Point(1, 0.5),
                GradientStops =
                {
                    new GradientStop(Color.FromArgb(0x00, tint.R, tint.G, tint.B), 0),
                    new GradientStop(Color.FromArgb(0xFF, tint.R, tint.G, tint.B), 0.42),
                    new GradientStop(Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF), 0.5),
                    new GradientStop(Color.FromArgb(0xFF, tint.R, tint.G, tint.B), 0.58),
                    new GradientStop(Color.FromArgb(0x00, tint.R, tint.G, tint.B), 1)
                }
            });
            band.Children.Add(new Rectangle
            {
                Width = width,
                Height = 1.4,
                VerticalAlignment = VerticalAlignment.Top,
                Fill = grad,
                IsHitTestVisible = false
            });
            band.Children.Add(new Rectangle
            {
                Width = width * 0.72,
                Height = 0.7,
                Opacity = 0.6,
                HorizontalAlignment = leftToRight ? HorizontalAlignment.Right : HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Bottom,
                Fill = grad,
                IsHitTestVisible = false
            });

            Canvas.SetLeft(band, leftToRight ? -width : StageWidth);
            Canvas.SetTop(band, y);
            var move = new TranslateTransform();
            band.RenderTransform = move;
            Children.Add(band);

            var life = 0.72 + _random.NextDouble() * 0.2;
            var delay = i * 0.1;
            move.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(0, leftToRight ? StageWidth + width : -(StageWidth + width),
                    TimeSpan.FromSeconds(life))
                { BeginTime = TimeSpan.FromSeconds(delay), EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseInOut } });

            var fade = Keys(life, delay, f =>
            {
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.76, KeyTime.FromPercent(0.16)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.52, KeyTime.FromPercent(0.7)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
            });
            fade.Completed += (_, _) => Children.Remove(band);
            band.BeginAnimation(OpacityProperty, fade);
        }

        for (var i = 0; i < 9; i++)
        {
            var tint = _bloodFired
                ? (i % 2 == 0 ? RewriteRed : RewriteBlue)
                : (i % 2 == 0 ? RewriteBlue : Color.FromRgb(0x2D, 0xD4, 0xBF));
            var hollow = i % 3 == 0;
            var size = 7 + _random.NextDouble() * 10;
            var flake = new Path
            {
                Width = size,
                Height = size * 1.25,
                Data = DiamondGeometry,
                Stretch = Stretch.Fill,
                Fill = hollow ? null : Freeze(new SolidColorBrush(Color.FromArgb(0x94, tint.R, tint.G, tint.B))),
                Stroke = Freeze(new SolidColorBrush(Color.FromArgb(0xE0, hollow ? tint.R : (byte)0xFF, hollow ? tint.G : (byte)0xFF, hollow ? tint.B : (byte)0xFF))),
                StrokeThickness = hollow ? 1.1 : 0.7,
                Opacity = 0,
                IsHitTestVisible = false,
                RenderTransformOrigin = new Point(0.5, 0.5)
            };

            var x = 180 + _random.NextDouble() * (StageWidth - 360);
            var y = 150 + _random.NextDouble() * (StageHeight - 300);
            Canvas.SetLeft(flake, x - size / 2);
            Canvas.SetTop(flake, y - size * 0.62);
            var move = new TranslateTransform();
            var spin = new RotateTransform(_random.NextDouble() * 360);
            var scale = new ScaleTransform(0.4, 0.4);
            flake.RenderTransform = new TransformGroup { Children = { scale, spin, move } };
            Children.Add(flake);

            var life = 1.0 + _random.NextDouble() * 0.5;
            var delay = i * 0.048;
            move.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(0, (_random.NextDouble() - 0.5) * 200, TimeSpan.FromSeconds(life))
                { BeginTime = TimeSpan.FromSeconds(delay) });
            move.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(0, -(35 + _random.NextDouble() * 95), TimeSpan.FromSeconds(life))
                { BeginTime = TimeSpan.FromSeconds(delay), EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } });
            spin.BeginAnimation(RotateTransform.AngleProperty,
                new DoubleAnimation(spin.Angle, spin.Angle + (_random.NextDouble() - 0.5) * 320, TimeSpan.FromSeconds(life))
                { BeginTime = TimeSpan.FromSeconds(delay) });
            scale.BeginAnimation(ScaleTransform.ScaleXProperty,
                new DoubleAnimation(0.4, 1.0, TimeSpan.FromSeconds(life * 0.4))
                { BeginTime = TimeSpan.FromSeconds(delay), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            scale.BeginAnimation(ScaleTransform.ScaleYProperty,
                new DoubleAnimation(0.4, 1.0, TimeSpan.FromSeconds(life * 0.4))
                { BeginTime = TimeSpan.FromSeconds(delay), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });

            var fade = Keys(life, delay, f =>
            {
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.8, KeyTime.FromPercent(0.2)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
            });
            fade.Completed += (_, _) => Children.Remove(flake);
            flake.BeginAnimation(OpacityProperty, fade);
        }
    }

    /// <summary>d 段：14~16 片带高光棱边与内部折面线的几何碎片从外环快速爆散淡出，避开中心歌词。</summary>
    private void ShatterWall()
    {
        var count = 14 + _random.Next(3);
        for (var i = 0; i < count; i++)
        {
            var w = 14 + _random.NextDouble() * 20;
            var h = 14 + _random.NextDouble() * 22;
            var tint = i % 3 == 0 ? ColdWhite : (_bloodFired ? RewriteRed : RewriteBlue);
            var shard = new Grid
            {
                Width = w,
                Height = h,
                Opacity = 0,
                IsHitTestVisible = false,
                RenderTransformOrigin = new Point(0.5, 0.5)
            };
            shard.Children.Add(new Path
            {
                Width = w,
                Height = h,
                Data = ShardGeometries[i % ShardGeometries.Length],
                Stretch = Stretch.Fill,
                Fill = Freeze(new LinearGradientBrush
                {
                    StartPoint = new Point(0, 0),
                    EndPoint = new Point(1, 1),
                    GradientStops =
                    {
                        new GradientStop(Color.FromArgb(0x46, 0xFF, 0xFF, 0xFF), 0),
                        new GradientStop(Color.FromArgb(0x28, tint.R, tint.G, tint.B), 1)
                    }
                }),
                Stroke = Freeze(new SolidColorBrush(Color.FromArgb(0xA8, tint.R, tint.G, tint.B))),
                StrokeThickness = 1.0,
                IsHitTestVisible = false
            });
            shard.Children.Add(new Line
            {
                X1 = w * 0.25,
                Y1 = h * 0.2,
                X2 = w * 0.72,
                Y2 = h * 0.78,
                Stroke = Freeze(new SolidColorBrush(Color.FromArgb(0x70, 0xFF, 0xFF, 0xFF))),
                StrokeThickness = 0.65,
                IsHitTestVisible = false
            });

            var angle = Math.PI * 2 * i / count + (_random.NextDouble() - 0.5) * 0.22;
            var radius = 255 + _random.NextDouble() * 80;
            var x = CenterX + Math.Cos(angle) * radius;
            var y = CenterY + Math.Sin(angle) * radius * 0.62;
            Canvas.SetLeft(shard, x - w / 2);
            Canvas.SetTop(shard, y - h / 2);

            var move = new TranslateTransform();
            var spin = new RotateTransform(_random.NextDouble() * 360);
            var scale = new ScaleTransform(1, 1);
            shard.RenderTransform = new TransformGroup { Children = { scale, spin, move } };
            Children.Add(shard);

            var speed = 340 + _random.NextDouble() * 270;
            var life = 0.8 + _random.NextDouble() * 0.35;
            var delay = i * 0.016;
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            move.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(0, Math.Cos(angle) * speed * life, TimeSpan.FromSeconds(life))
                { BeginTime = TimeSpan.FromSeconds(delay), EasingFunction = ease });
            move.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(0, Math.Sin(angle) * speed * life * 0.62, TimeSpan.FromSeconds(life))
                { BeginTime = TimeSpan.FromSeconds(delay), EasingFunction = ease });
            spin.BeginAnimation(RotateTransform.AngleProperty,
                new DoubleAnimation(spin.Angle, spin.Angle + (_random.NextDouble() - 0.5) * 440, TimeSpan.FromSeconds(life))
                { BeginTime = TimeSpan.FromSeconds(delay) });
            scale.BeginAnimation(ScaleTransform.ScaleXProperty,
                new DoubleAnimation(1, 0.32, TimeSpan.FromSeconds(life))
                { BeginTime = TimeSpan.FromSeconds(delay) });
            scale.BeginAnimation(ScaleTransform.ScaleYProperty,
                new DoubleAnimation(1, 0.32, TimeSpan.FromSeconds(life))
                { BeginTime = TimeSpan.FromSeconds(delay) });

            var fade = Keys(life, delay, f =>
            {
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.88, KeyTime.FromPercent(0.12)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.42, KeyTime.FromPercent(0.55)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
            });
            fade.Completed += (_, _) => Children.Remove(shard);
            shard.BeginAnimation(OpacityProperty, fade);
        }
    }

    // ---------------------------------------------------------------- 逐帧推进

    private void UpdateParticles(double now, double dt)
    {
        var surge = now < _surgeUntil ? Math.Pow(Math.Max(0, (_surgeUntil - now) / 2.6), 1.2) : 0;
        var morph = _tintEnd > _tintStart && now < _tintEnd
            ? EaseOutCubic(Math.Clamp((now - _tintStart) / (_tintEnd - _tintStart), 0, 1))
            : -1;

        for (var i = _particles.Count - 1; i >= 0; i--)
        {
            var p = _particles[i];
            var dead = false;

            switch (p.Kind)
            {
                case Kind.Dust:
                    p.X += (p.Vx + Math.Sin(now * 0.5 + p.Phase) * 9) * dt;
                    p.Y += (p.Vy - 62 * surge) * dt;
                    if (p.Y < -26)
                    {
                        p.Y = StageHeight + 18;
                        p.X = _random.NextDouble() * StageWidth;
                    }
                    if (p.X < -26) p.X = StageWidth + 18;
                    else if (p.X > StageWidth + 26) p.X = -18;

                    if (morph >= 0 && p.Glow is not null)
                    {
                        p.Tint = LerpColor(p.From, p.To, morph);
                        WriteGlow(p.Glow, p.Tint);
                    }

                    var twinkle = 0.5 + 0.5 * Math.Sin(now * (1.1 + p.Radius * 0.06) + p.Phase);
                    p.Visual.Opacity = p.Alpha * (0.5 + 0.5 * twinkle) * (1 + surge * 0.5);
                    var s = 0.92 + 0.12 * twinkle + surge * 0.16;
                    p.Scale.ScaleX = s;
                    p.Scale.ScaleY = s;
                    break;

                case Kind.Flame:
                    if (now < p.Born)
                    {
                        p.Visual.Opacity = 0;
                        break;
                    }

                    var age = (now - p.Born) / p.Life;
                    p.X += (p.Vx + Math.Sin(now * 2.1 + p.Phase) * 22) * dt;
                    p.Y += p.Vy * dt;
                    p.Vy *= 1 - 0.5 * dt;
                    p.Visual.Opacity = p.Alpha * Math.Sin(Math.Clamp(age, 0, 1) * Math.PI);
                    var stretch = 1 + 0.5 * Math.Sin(Math.Clamp(age, 0, 1) * Math.PI);
                    p.Scale.ScaleX = 1 / stretch;
                    p.Scale.ScaleY = stretch;
                    if (age >= 1 || p.Y < -50) dead = true;
                    break;
            }

            p.Move.X = p.X - p.Radius;
            p.Move.Y = p.Y - p.Radius;

            if (dead)
            {
                Children.Remove(p.Visual);
                _particles.RemoveAt(i);
            }
        }

        // 过渡窗口收尾时把最终色写死一次，之后不再逐帧碰笔刷
        if (morph >= 0 && now + dt >= _tintEnd)
        {
            foreach (var p in _particles)
            {
                if (p.Kind != Kind.Dust || p.Glow is null) continue;
                p.Tint = p.To;
                WriteGlow(p.Glow, p.To);
            }
            _tintStart = -1;
            _tintEnd = -1;
        }
    }

    // ---------------------------------------------------------------- 静态绘制资源

    private static void WriteGlow(RadialGradientBrush brush, Color tint)
    {
        brush.GradientStops[0].Color = Color.FromArgb(0xC0, tint.R, tint.G, tint.B);
        brush.GradientStops[1].Color = Color.FromArgb(0x50, tint.R, tint.G, tint.B);
        brush.GradientStops[2].Color = Color.FromArgb(0x00, tint.R, tint.G, tint.B);
    }

    private static RadialGradientBrush SoftGlow(Color tint, byte peak) => new()
    {
        GradientStops =
        {
            new GradientStop(Color.FromArgb(peak, tint.R, tint.G, tint.B), 0),
            new GradientStop(Color.FromArgb((byte)(peak * 0.42), tint.R, tint.G, tint.B), 0.45),
            new GradientStop(Color.FromArgb(0, tint.R, tint.G, tint.B), 1)
        }
    };

    private static DoubleAnimationUsingKeyFrames Keys(double seconds, double delay,
        Action<DoubleAnimationUsingKeyFrames> fill)
    {
        var anim = new DoubleAnimationUsingKeyFrames
        {
            Duration = TimeSpan.FromSeconds(seconds),
            BeginTime = TimeSpan.FromSeconds(delay)
        };
        fill(anim);
        return anim;
    }

    private static Geometry FreezeGeometry(string data)
    {
        var geo = Geometry.Parse(data);
        geo.Freeze();
        return geo;
    }

    private static T Freeze<T>(T obj) where T : Freezable
    {
        obj.Freeze();
        return obj;
    }

    private static double EaseOutCubic(double t) => 1 - Math.Pow(1 - t, 3);

    private static Color LerpColor(Color from, Color to, double t) => Color.FromArgb(
        (byte)(from.A + (to.A - from.A) * t),
        (byte)(from.R + (to.R - from.R) * t),
        (byte)(from.G + (to.G - from.G) * t),
        (byte)(from.B + (to.B - from.B) * t));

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