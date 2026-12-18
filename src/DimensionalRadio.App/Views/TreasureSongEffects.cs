using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 「一番の宝物」专属透明粒子层，Yui ver. 与 Original/karuta ver. 共用一套。
///
/// 常驻低密度柔光浮尘，四段推进：中心柔光涟漪 → 顶部晨曦光束 → 中下方灯火微晕 → 暖白浅金光粒升腾。
/// 不碰宿主背景与歌词 DOM，静态几何与瞬时笔刷全部冻结；只有常驻尘粒的色温笔刷可变，过渡结束即停写。
/// 没匹配到曲目时整层不订阅 Rendering，零开销。
/// </summary>
internal sealed class TreasureSongEffects : Canvas
{
    private const double StageWidth = 1600;
    private const double StageHeight = 900;
    private const double CenterX = StageWidth / 2;
    private const double CenterY = StageHeight / 2;
    private const int DustTarget = 28;
    private const int EmberCap = 72;

    /// <summary>四段推进的段号，命中过的段不再重放。</summary>
    private const int StageRipple = 0;
    private const int StageDawn = 1;
    private const int StageLamp = 2;
    private const int StageAscend = 3;

    private static readonly Color[] DustTints =
    [
        Color.FromRgb(0xFF, 0xF4, 0xE0),
        Color.FromRgb(0xFD, 0xE9, 0xC8),
        Color.FromRgb(0xF5, 0xF0, 0xE6)
    ];

    private static readonly Color[] GoldTints =
    [
        Color.FromRgb(0xFC, 0xD3, 0x4D),
        Color.FromRgb(0xFB, 0xBF, 0x24),
        Color.FromRgb(0xFD, 0xE6, 0x8A)
    ];

    private static readonly Color DawnTint = Color.FromRgb(0xFF, 0xF3, 0xD6);
    private static readonly Color LampTint = Color.FromRgb(0xFD, 0xBA, 0x74);

    private static readonly Geometry StarGeometry = FreezeGeometry(
        "M 0.5,0 Q 0.55,0.45 1,0.5 Q 0.55,0.55 0.5,1 Q 0.45,0.55 0,0.5 Q 0.45,0.45 0.5,0 Z");

    private static readonly Brush[] EmberBrushes =
    [
        Freeze(new RadialGradientBrush
        {
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0xFF, 0xFF, 0xFB, 0xEB), 0),
                new GradientStop(Color.FromArgb(0xD8, 0xFF, 0xF4, 0xE0), 0.34),
                new GradientStop(Color.FromArgb(0x00, 0xFF, 0xF4, 0xE0), 1)
            }
        }),
        Freeze(new RadialGradientBrush
        {
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF), 0),
                new GradientStop(Color.FromArgb(0xE0, 0xFD, 0xE6, 0x8A), 0.34),
                new GradientStop(Color.FromArgb(0x00, 0xFB, 0xBF, 0x24), 1)
            }
        }),
        Freeze(new RadialGradientBrush
        {
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0xFF, 0xFF, 0xF7, 0xDC), 0),
                new GradientStop(Color.FromArgb(0xDC, 0xFC, 0xD3, 0x4D), 0.36),
                new GradientStop(Color.FromArgb(0x00, 0xF5, 0x9E, 0x0B), 1)
            }
        })
    ];

    private static readonly Brush StarBrush = Freeze(new RadialGradientBrush
    {
        GradientStops =
        {
            new GradientStop(Color.FromArgb(0xF2, 0xFF, 0xF7, 0xD6), 0),
            new GradientStop(Color.FromArgb(0x66, 0xFD, 0xE6, 0x8A), 0.5),
            new GradientStop(Color.FromArgb(0x00, 0xFD, 0xE6, 0x8A), 1)
        }
    });

    private enum Kind { Dust, Ember }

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

    private sealed class Ticker
    {
        public double Until;
        public Action<double, double> Step = null!;
        public Action? Done;
    }

    private readonly Random _random = new();
    private readonly List<Particle> _particles = [];
    private readonly List<Ticker> _tickers = [];
    private readonly HashSet<int> _fired = [];
    private readonly Stopwatch _clock = new();
    private INotifyPropertyChanged? _source;

    private bool _mounted;
    private string _lastLyric = string.Empty;
    private double _lastTick;
    private double _nextDust;
    private double _calmUntil;
    private double _riseUntil;
    private double _nextRise;
    private double _tintStart;
    private double _tintEnd;

    public TreasureSongEffects()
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
        var wanted = playing && Matches(title);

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

    /// <summary>标题口径。D3D 预设让位表也走这一份，别在第二处另写关键词。</summary>
    internal static bool Matches(string title)
    {
        var text = Normalize(title);
        return text.Contains("一番の宝物", StringComparison.Ordinal)
            || text.Contains("ichibannotakaramono", StringComparison.Ordinal);
    }

    private void Mount()
    {
        if (_mounted) return;
        _mounted = true;
        _clock.Restart();
        _lastTick = 0;
        _nextDust = 0;
        _calmUntil = -1;
        _riseUntil = -1;
        _nextRise = -1;
        _tintStart = -1;
        _tintEnd = -1;
        _lastLyric = string.Empty;
        _tickers.Clear();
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
            _tickers.Clear();
            return;
        }

        _mounted = false;
        CompositionTarget.Rendering -= OnRendering;
        _clock.Stop();
        Children.Clear();
        _particles.Clear();
        _tickers.Clear();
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
        SpawnAscend(now);
        UpdateParticles(now, dt);
    }

    // ---------------------------------------------------------------- 常驻浮尘

    private void SpawnAmbient(double now)
    {
        if (_particles.Count >= DustTarget + EmberCap || now < _nextDust) return;

        var dust = 0;
        foreach (var p in _particles)
            if (p.Kind == Kind.Dust) dust++;
        if (dust >= DustTarget) return;

        _nextDust = now + 0.22;
        AddDust(_random.NextDouble() * StageWidth, StageHeight + 20);
    }

    private void AddDust(double x, double y)
    {
        var tint = DustTints[_random.Next(DustTints.Length)];
        var bokeh = _random.NextDouble() < 0.25;
        var radius = bokeh ? 14 + _random.NextDouble() * 10 : 4 + _random.NextDouble() * 7;
        var glow = SoftGlow(tint, bokeh ? (byte)0x5C : (byte)0xA4);

        var particle = new Particle
        {
            Kind = Kind.Dust,
            X = x,
            Y = y,
            Vx = (_random.NextDouble() - 0.5) * 5,
            Vy = -(bokeh ? 3.5 + _random.NextDouble() * 6 : 5.5 + _random.NextDouble() * 11),
            Radius = radius,
            Phase = _random.NextDouble() * Math.PI * 2,
            Alpha = bokeh ? 0.11 + _random.NextDouble() * 0.08 : 0.22 + _random.NextDouble() * 0.26,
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

    /// <summary>色温平滑过渡：逐粒把当前色记成起点，目标色按段给，过渡窗口外不写笔刷。</summary>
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

        if (lyric.Contains("教えてくれたんだ", StringComparison.Ordinal))
            Fire(StageRipple, () => { SoftRipple(); MorphTint(GoldTints, 1.5); });

        if (lyric.Contains("目覚めた朝", StringComparison.Ordinal))
            Fire(StageDawn, () => { DawnBeams(); _calmUntil = now + 7.0; });

        if (lyric.Contains("心の奥には", StringComparison.Ordinal))
            Fire(StageLamp, LampGlow);

        if (lyric.Contains("時は移ろいだ", StringComparison.Ordinal) ||
            lyric.Contains("一番の宝物", StringComparison.Ordinal))
            Fire(StageAscend, () =>
            {
                _riseUntil = now + 4.6;
                _nextRise = now;
                _calmUntil = now + 5.0;
                MorphTint(DustTints, 2.6);
            });
    }

    /// <summary>同阶段不重复触发；允许各段按歌词独立命中。</summary>
    private void Fire(int stage, Action play)
    {
        if (_fired.Contains(stage)) return;
        _fired.Add(stage);
        play();
    }

    /// <summary>a 段：中心三层柔边光晕涟漪 + 极淡暖金光心散开，不糊歌词。</summary>
    private void SoftRipple()
    {
        var core = new Ellipse
        {
            Width = 240,
            Height = 240,
            Opacity = 0,
            IsHitTestVisible = false,
            Fill = Freeze(SoftGlow(GoldTints[0], 0x90)),
            RenderTransformOrigin = new Point(0.5, 0.5)
        };
        Canvas.SetLeft(core, CenterX - 120);
        Canvas.SetTop(core, CenterY - 120);
        var coreScale = new ScaleTransform(0.35, 0.35);
        core.RenderTransform = coreScale;
        Children.Insert(0, core);

        coreScale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(0.35, 2.6, TimeSpan.FromSeconds(2.1)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        coreScale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(0.35, 2.6, TimeSpan.FromSeconds(2.1)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        var coreFade = Keys(2.1, 0, f =>
        {
            f.KeyFrames.Add(new LinearDoubleKeyFrame(0.24, KeyTime.FromPercent(0.16)));
            f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
        });
        coreFade.Completed += (_, _) => Children.Remove(core);
        core.BeginAnimation(OpacityProperty, coreFade);

        for (var i = 0; i < 3; i++)
        {
            const double size = 300;
            var tint = GoldTints[i % GoldTints.Length];
            var ring = new Canvas { Width = size, Height = size, Opacity = 0, IsHitTestVisible = false };
            ring.Children.Add(new Ellipse
            {
                Width = size,
                Height = size,
                Stroke = Freeze(new SolidColorBrush(Color.FromArgb(0x28, tint.R, tint.G, tint.B))),
                StrokeThickness = 26
            });
            ring.Children.Add(new Ellipse
            {
                Width = size,
                Height = size,
                Stroke = Freeze(new SolidColorBrush(Color.FromArgb(0x64, tint.R, tint.G, tint.B))),
                StrokeThickness = 6
            });
            ring.Children.Add(new Ellipse
            {
                Width = size,
                Height = size,
                Stroke = Freeze(new SolidColorBrush(Color.FromArgb(0xB8, 0xFF, 0xF7, 0xD6))),
                StrokeThickness = 1.2
            });

            Canvas.SetLeft(ring, CenterX - size / 2);
            Canvas.SetTop(ring, CenterY - size / 2);
            var scale = new ScaleTransform(0.18, 0.18);
            ring.RenderTransformOrigin = new Point(0.5, 0.5);
            ring.RenderTransform = scale;
            Children.Insert(0, ring);

            var delay = i * 0.24;
            const double life = 2.2;
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            scale.BeginAnimation(ScaleTransform.ScaleXProperty,
                new DoubleAnimation(0.18, 3.6, TimeSpan.FromSeconds(life))
                { BeginTime = TimeSpan.FromSeconds(delay), EasingFunction = ease });
            scale.BeginAnimation(ScaleTransform.ScaleYProperty,
                new DoubleAnimation(0.18, 3.6, TimeSpan.FromSeconds(life))
                { BeginTime = TimeSpan.FromSeconds(delay), EasingFunction = ease });

            var fade = Keys(life, delay, f =>
            {
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.30, KeyTime.FromPercent(0.14)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.15, KeyTime.FromPercent(0.52)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
            });
            fade.Completed += (_, _) => Children.Remove(ring);
            ring.BeginAnimation(OpacityProperty, fade);
        }
    }

    /// <summary>b 段：5 道双重羽化丁达尔晨曦光束，告别硬边，峰值透明度 0.15。</summary>
    private void DawnBeams()
    {
        var verticalMask = Freeze(new LinearGradientBrush
        {
            StartPoint = new Point(0.5, 0),
            EndPoint = new Point(0.5, 1),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0x00, 0, 0, 0), 0),
                new GradientStop(Color.FromArgb(0xFF, 0, 0, 0), 0.18),
                new GradientStop(Color.FromArgb(0xAA, 0, 0, 0), 0.62),
                new GradientStop(Color.FromArgb(0x00, 0, 0, 0), 1)
            }
        });

        for (var i = 0; i < 5; i++)
        {
            var width = 120 + _random.NextDouble() * 140;
            const double height = 1240;
            var angle = 13 + _random.NextDouble() * 9;
            var x = 90 + i * 310 + (_random.NextDouble() - 0.5) * 110;

            var beam = new Rectangle
            {
                Width = width,
                Height = height,
                Opacity = 0,
                IsHitTestVisible = false,
                OpacityMask = verticalMask,
                Fill = Freeze(new LinearGradientBrush
                {
                    StartPoint = new Point(0, 0.5),
                    EndPoint = new Point(1, 0.5),
                    GradientStops =
                    {
                        new GradientStop(Color.FromArgb(0x00, DawnTint.R, DawnTint.G, DawnTint.B), 0),
                        new GradientStop(Color.FromArgb(0x60, DawnTint.R, DawnTint.G, DawnTint.B), 0.25),
                        new GradientStop(Color.FromArgb(0xFF, 0xFF, 0xFA, 0xEC), 0.5),
                        new GradientStop(Color.FromArgb(0x60, DawnTint.R, DawnTint.G, DawnTint.B), 0.75),
                        new GradientStop(Color.FromArgb(0x00, DawnTint.R, DawnTint.G, DawnTint.B), 1)
                    }
                })
            };

            Canvas.SetLeft(beam, x);
            Canvas.SetTop(beam, -230);
            var drift = new TranslateTransform();
            beam.RenderTransformOrigin = new Point(0.5, 0);
            beam.RenderTransform = new TransformGroup
            {
                Children = { new RotateTransform(angle), drift }
            };
            Children.Insert(0, beam);

            const double life = 7.4;
            var delay = i * 0.26;
            drift.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(0, 50 + _random.NextDouble() * 44, TimeSpan.FromSeconds(life))
                { BeginTime = TimeSpan.FromSeconds(delay) });

            var peak = 0.10 + (i % 2 == 0 ? 0.05 : 0.02);
            var fade = Keys(life, delay, f =>
            {
                f.KeyFrames.Add(new LinearDoubleKeyFrame(peak, KeyTime.FromPercent(0.22)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(peak * 0.7, KeyTime.FromPercent(0.68)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
            });
            fade.Completed += (_, _) => Children.Remove(beam);
            beam.BeginAnimation(OpacityProperty, fade);
        }
    }

    /// <summary>c 段：中下方三团内外双层呼吸暖光灯火微晕，外加 12 颗柔晕上升微星。</summary>
    private void LampGlow()
    {
        for (var i = 0; i < 3; i++)
        {
            var size = 340 + _random.NextDouble() * 140;
            var x = 320 + i * 440 + (_random.NextDouble() - 0.5) * 90;
            var y = 620 + _random.NextDouble() * 85;
            var tint = i == 1 ? GoldTints[0] : LampTint;

            var lamp = new Grid
            {
                Width = size,
                Height = size * 0.72,
                Opacity = 0,
                IsHitTestVisible = false,
                RenderTransformOrigin = new Point(0.5, 0.5)
            };
            lamp.Children.Add(new Ellipse
            {
                Width = size,
                Height = size * 0.72,
                Fill = Freeze(SoftGlow(tint, 0xB8)),
                IsHitTestVisible = false
            });
            lamp.Children.Add(new Ellipse
            {
                Width = size * 0.42,
                Height = size * 0.30,
                Fill = Freeze(SoftGlow(Color.FromRgb(0xFF, 0xF7, 0xD6), 0xCE)),
                IsHitTestVisible = false
            });
            Canvas.SetLeft(lamp, x - size / 2);
            Canvas.SetTop(lamp, y - size * 0.36);
            var scale = new ScaleTransform(1, 1);
            lamp.RenderTransform = scale;
            Children.Insert(0, lamp);

            const double life = 7.6;
            var delay = i * 0.26;
            var phase = _random.NextDouble() * Math.PI * 2;
            var start = _clock.Elapsed.TotalSeconds;
            var breath = new Ticker();
            breath.Step = (now, _) =>
            {
                var t = now - start - delay;
                if (t < 0) return;
                var s = 1 + 0.07 * Math.Sin(t * 1.1 + phase);
                scale.ScaleX = s;
                scale.ScaleY = s;
            };
            breath.Until = start + delay + life;
            breath.Done = () => Children.Remove(lamp);
            _tickers.Add(breath);

            var fade = Keys(life, delay, f =>
            {
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.22, KeyTime.FromPercent(0.2)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.16, KeyTime.FromPercent(0.72)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
            });
            lamp.BeginAnimation(OpacityProperty, fade);
        }

        for (var i = 0; i < 12; i++)
        {
            var size = 9 + _random.NextDouble() * 8;
            var unit = new Grid { Width = size * 2.2, Height = size * 2.2, Opacity = 0, IsHitTestVisible = false };
            unit.Children.Add(new Ellipse
            {
                Width = size * 2.2,
                Height = size * 2.2,
                Fill = Freeze(SoftGlow(GoldTints[0], 0x58)),
                IsHitTestVisible = false
            });
            unit.Children.Add(new Path
            {
                Width = size,
                Height = size,
                Data = StarGeometry,
                Stretch = Stretch.Fill,
                Fill = StarBrush,
                IsHitTestVisible = false
            });

            var x = 250 + _random.NextDouble() * (StageWidth - 500);
            var y = 635 + _random.NextDouble() * 185;
            Canvas.SetLeft(unit, x - size * 1.1);
            Canvas.SetTop(unit, y - size * 1.1);
            var move = new TranslateTransform();
            var spin = new RotateTransform(_random.NextDouble() * 360);
            unit.RenderTransformOrigin = new Point(0.5, 0.5);
            unit.RenderTransform = new TransformGroup { Children = { spin, move } };
            Children.Add(unit);

            var life = 4.4 + _random.NextDouble() * 2.2;
            var delay = i * 0.24;
            move.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(0, -(210 + _random.NextDouble() * 230), TimeSpan.FromSeconds(life))
                { BeginTime = TimeSpan.FromSeconds(delay), EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } });
            move.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(0, (_random.NextDouble() - 0.5) * 80, TimeSpan.FromSeconds(life))
                { BeginTime = TimeSpan.FromSeconds(delay) });
            spin.BeginAnimation(RotateTransform.AngleProperty,
                new DoubleAnimation(spin.Angle, spin.Angle + 150, TimeSpan.FromSeconds(life))
                { BeginTime = TimeSpan.FromSeconds(delay) });

            var fade = Keys(life, delay, f =>
            {
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.68, KeyTime.FromPercent(0.18)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.42, KeyTime.FromPercent(0.6)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
            });
            fade.Completed += (_, _) => Children.Remove(unit);
            unit.BeginAnimation(OpacityProperty, fade);
        }
    }

    /// <summary>d 段：暖白、香槟金、浅金三色柔光光粒与微小星芒自下而上缓缓升腾，4.6 秒后停发。</summary>
    private void SpawnAscend(double now)
    {
        if (now >= _riseUntil || now < _nextRise) return;

        var embers = 0;
        foreach (var p in _particles)
            if (p.Kind != Kind.Dust) embers++;
        if (embers >= EmberCap) return;

        _nextRise = now + 0.065;
        var isStar = _random.NextDouble() < 0.16;
        var radius = isStar ? 4.5 + _random.NextDouble() * 3.5 : 2.5 + _random.NextDouble() * 4.2;
        var brush = EmberBrushes[_random.Next(EmberBrushes.Length)];
        var particle = new Particle
        {
            Kind = Kind.Ember,
            X = _random.NextDouble() * StageWidth,
            Y = StageHeight + 12 + _random.NextDouble() * 40,
            Vx = (_random.NextDouble() - 0.5) * 14,
            Vy = -(38 + _random.NextDouble() * 64),
            Radius = radius,
            Phase = _random.NextDouble() * Math.PI * 2,
            Alpha = 0.46 + _random.NextDouble() * 0.36,
            Born = now,
            Life = 3.5 + _random.NextDouble() * 1.6
        };

        FrameworkElement visual = isStar
            ? new Path
            {
                Width = radius * 2,
                Height = radius * 2,
                Data = StarGeometry,
                Stretch = Stretch.Fill,
                Fill = StarBrush,
                IsHitTestVisible = false,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = new TransformGroup { Children = { particle.Scale, particle.Move } }
            }
            : new Ellipse
            {
                Width = radius * 2,
                Height = radius * 2,
                Fill = brush,
                IsHitTestVisible = false,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = new TransformGroup { Children = { particle.Scale, particle.Move } }
            };

        particle.Visual = visual;
        Children.Add(visual);
        _particles.Add(particle);
    }

    // ---------------------------------------------------------------- 逐帧推进

    private void UpdateParticles(double now, double dt)
    {
        var calm = now < _calmUntil ? 0.45 : 1.0;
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
                    p.X += (p.Vx * calm + Math.Sin(now * 0.42 + p.Phase) * 7) * dt;
                    p.Y += p.Vy * calm * dt;
                    if (p.Y < -30)
                    {
                        p.Y = StageHeight + 20;
                        p.X = _random.NextDouble() * StageWidth;
                    }
                    if (p.X < -30) p.X = StageWidth + 20;
                    else if (p.X > StageWidth + 30) p.X = -20;

                    if (morph >= 0 && p.Glow is not null)
                    {
                        p.Tint = LerpColor(p.From, p.To, morph);
                        p.Glow.GradientStops[0].Color = Color.FromArgb(0x9A, p.Tint.R, p.Tint.G, p.Tint.B);
                        p.Glow.GradientStops[1].Color = Color.FromArgb(0x44, p.Tint.R, p.Tint.G, p.Tint.B);
                        p.Glow.GradientStops[2].Color = Color.FromArgb(0x00, p.Tint.R, p.Tint.G, p.Tint.B);
                    }

                    var breath = 0.55 + 0.45 * Math.Sin(now * 0.75 + p.Phase);
                    p.Visual.Opacity = p.Alpha * breath;
                    var s = 0.9 + 0.14 * Math.Sin(now * 0.6 + p.Phase);
                    p.Scale.ScaleX = s;
                    p.Scale.ScaleY = s;
                    break;

                case Kind.Ember:
                    var age = (now - p.Born) / p.Life;
                    p.X += (p.Vx + Math.Sin(now * 1.1 + p.Phase) * 16) * dt;
                    p.Y += p.Vy * dt;
                    p.Vy *= 1 - 0.12 * dt;
                    p.Visual.Opacity = p.Alpha * Math.Sin(Math.Clamp(age, 0, 1) * Math.PI);
                    var shrink = 1 - 0.35 * Math.Clamp(age, 0, 1);
                    p.Scale.ScaleX = shrink;
                    p.Scale.ScaleY = shrink;
                    if (age >= 1 || p.Y < -40) dead = true;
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
                p.Glow.GradientStops[0].Color = Color.FromArgb(0x9A, p.To.R, p.To.G, p.To.B);
                p.Glow.GradientStops[1].Color = Color.FromArgb(0x44, p.To.R, p.To.G, p.To.B);
                p.Glow.GradientStops[2].Color = Color.FromArgb(0x00, p.To.R, p.To.G, p.To.B);
            }
            _tintStart = -1;
            _tintEnd = -1;
        }

        RunTickers(now, dt);
    }

    private void RunTickers(double now, double dt)
    {
        for (var i = _tickers.Count - 1; i >= 0; i--)
        {
            var ticker = _tickers[i];
            ticker.Step(now, dt);
            if (now < ticker.Until) continue;
            ticker.Done?.Invoke();
            _tickers.RemoveAt(i);
        }
    }

    // ---------------------------------------------------------------- 静态绘制资源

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