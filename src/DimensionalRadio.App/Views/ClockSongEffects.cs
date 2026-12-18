using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 「時を刻む唄」专属透明粒子层：常驻光玉，外加细线沙漏、微风拖尾、刻度时环、春雪与樱吹雪。
/// 不碰宿主背景与歌词 DOM，所有画刷/几何静态冻结，逐帧只更新变换与透明度。
/// </summary>
internal sealed class ClockSongEffects : Canvas
{
    private const double StageWidth = 1600;
    private const double StageHeight = 900;
    private const double CenterX = StageWidth / 2;
    private const double CenterY = StageHeight / 2;
    private const int OrbTarget = 36;

    private static readonly Color[] OrbTints =
    [
        Color.FromRgb(0xFC, 0xD3, 0x4D),
        Color.FromRgb(0xF9, 0xA8, 0xD4),
        Color.FromRgb(0x93, 0xC5, 0xFD)
    ];

    private static readonly Brush[] OrbBrushes = BuildOrbBrushes();
    private static readonly Brush[] SakuraBrushes = BuildSakuraBrushes();
    private static readonly Brush SnowBrush = Freeze(new RadialGradientBrush(
        Color.FromArgb(0xEE, 0xF0, 0xF9, 0xFF),
        Color.FromArgb(0x00, 0xE0, 0xF2, 0xFE)));
    private static readonly Brush SandBrush = Freeze(new RadialGradientBrush(
        Color.FromArgb(0xFF, 0xFF, 0xF7, 0xD6),
        Color.FromArgb(0x00, 0xFD, 0xE6, 0x8A)));

    private static readonly Geometry SakuraPetalGeometry = BuildSakuraGeometry();
    private static readonly ImageSource HourglassImage = BuildHourglassImage();
    private static readonly ImageSource ClockRingImage = BuildClockRingImage();

    private enum Kind { Orb, Sand, Snow, Sakura }

    private sealed class Particle
    {
        public FrameworkElement Visual = null!;
        public Rectangle? Trail;
        public TranslateTransform Move = new();
        public RotateTransform Spin = new();
        public ScaleTransform Scale = new(1, 1);
        public Kind Kind;
        public double X;
        public double Y;
        public double Vx;
        public double Vy;
        public double Ay;
        public double BaseRadius;
        public double CurrentScale = 1;
        public double TargetScale = 1;
        public double Phase;
        public double Alpha;
        public double SpinSpeed;
        public int TintIndex;
        public bool MorphInitialized;
    }

    private readonly Random _random = new();
    private readonly List<Particle> _particles = [];
    private readonly Stopwatch _clock = new();
    private INotifyPropertyChanged? _source;

    private Image? _hourglass;
    private RotateTransform? _hourglassSpin;

    private bool _mounted;
    private string _lastLyric = string.Empty;
    private double _lastTick;
    private double _nextSpawn;
    private double _nextSand;
    private double _sandUntil;
    private double _snowUntil;
    private double _windEnd;
    private double _pulseEnd;
    private double _pulseStart;
    private double _chargeFireAt;
    private double _orbPauseUntil;
    private double _morphAt;

    public ClockSongEffects()
    {
        Width = StageWidth;
        Height = StageHeight;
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
        var wanted = playing && Match(title, "時を刻む唄");

        if (wanted && !_mounted) Mount();
        else if (!wanted && _mounted) Unmount();

        if (!_mounted) return;

        if (!string.Equals(lyric, _lastLyric, StringComparison.Ordinal))
        {
            _lastLyric = lyric;
            var normalized = Normalize(lyric);
            if (normalized.Length > 0) Trigger(normalized);
        }
    }

    private void Mount()
    {
        if (_mounted) return;
        _mounted = true;
        _clock.Restart();
        _lastTick = 0;
        _nextSpawn = 0;
        _nextSand = 0;
        _sandUntil = -1;
        _snowUntil = -1;
        _windEnd = -1;
        _pulseEnd = -1;
        _chargeFireAt = -1;
        _orbPauseUntil = -1;
        _morphAt = -1;
        _lastLyric = string.Empty;

        for (var i = 0; i < 20; i++)
            AddAmbient(Kind.Orb, _random.NextDouble() * StageWidth, _random.NextDouble() * StageHeight);

        CompositionTarget.Rendering += OnRendering;
    }

    private void Unmount()
    {
        if (!_mounted)
        {
            ClearAll();
            return;
        }

        _mounted = false;
        CompositionTarget.Rendering -= OnRendering;
        _clock.Stop();
        ClearAll();
    }

    private void ClearAll()
    {
        Children.Clear();
        _particles.Clear();
        _hourglass = null;
        _hourglassSpin = null;
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        if (!_mounted || !IsVisible) return;

        var now = _clock.Elapsed.TotalSeconds;
        var dt = Math.Min(0.05, now - _lastTick);
        if (dt <= 0) return;
        _lastTick = now;

        Step(now, dt);
    }

    private void Step(double now, double dt)
    {
        if (_chargeFireAt > 0)
        {
            if (now < _chargeFireAt) PullToCenter(dt);
            else
            {
                ExplodeSakura(now);
                _chargeFireAt = -1;
            }
        }

        SpawnSandIfNeeded(now);
        SpawnAmbient(now);
        UpdateParticles(now, dt);
        UpdateTrails(now);
    }

    private void SpawnSandIfNeeded(double now)
    {
        if (now >= _sandUntil || now < _nextSand) return;

        var sandCount = 0;
        foreach (var p in _particles)
            if (p.Kind == Kind.Sand) sandCount++;
        if (sandCount >= 46) return;

        _nextSand = now + 0.065;
        SpawnSand();
    }

    private void SpawnAmbient(double now)
    {
        if (now < _orbPauseUntil || _particles.Count >= OrbTarget || now < _nextSpawn) return;

        var spawnSnow = now < _snowUntil;
        _nextSpawn = now + (spawnSnow ? 0.18 : 0.14);
        AddAmbient(spawnSnow ? Kind.Snow : Kind.Orb, _random.NextDouble() * StageWidth, StageHeight + 24);
    }

    private Particle AddAmbient(Kind kind, double x, double y)
    {
        var tintIndex = _random.Next(OrbTints.Length);
        var radius = kind == Kind.Snow
            ? 2.6 + _random.NextDouble() * 3.0
            : 10 + _random.NextDouble() * 24;

        var particle = new Particle
        {
            Kind = kind,
            X = x,
            Y = kind == Kind.Snow ? -20 : y,
            Vy = kind == Kind.Snow ? 24 + _random.NextDouble() * 32 : -(14 + _random.NextDouble() * 28),
            BaseRadius = radius,
            Phase = _random.NextDouble() * Math.PI * 2,
            Alpha = kind == Kind.Snow ? 0.5 + _random.NextDouble() * 0.35 : 0.45 + _random.NextDouble() * 0.42,
            TintIndex = tintIndex
        };

        var dot = new Ellipse
        {
            IsHitTestVisible = false,
            Width = radius * 2,
            Height = radius * 2,
            Fill = kind == Kind.Orb ? OrbBrushes[tintIndex] : SnowBrush,
            RenderTransformOrigin = new Point(0.5, 0.5)
        };

        var group = new TransformGroup();
        group.Children.Add(particle.Scale);
        group.Children.Add(particle.Spin);
        group.Children.Add(particle.Move);
        dot.RenderTransform = group;

        particle.Visual = dot;
        Children.Add(dot);
        _particles.Add(particle);
        return particle;
    }

    private void SpawnSand()
    {
        // 从沙漏窄口附近细细流下
        var radius = 2.0 + _random.NextDouble() * 1.8;
        var particle = new Particle
        {
            Kind = Kind.Sand,
            X = CenterX + (_random.NextDouble() - 0.5) * 9,
            Y = CenterY + 2 + _random.NextDouble() * 10,
            Vx = (_random.NextDouble() - 0.5) * 14,
            Vy = 75 + _random.NextDouble() * 65,
            Ay = 68,
            BaseRadius = radius,
            Phase = _random.NextDouble() * Math.PI * 2,
            Alpha = 0.65 + _random.NextDouble() * 0.3,
            TintIndex = _random.Next(OrbTints.Length)
        };

        var dot = new Ellipse
        {
            Width = radius * 2,
            Height = radius * 2,
            Fill = SandBrush,
            IsHitTestVisible = false,
            RenderTransformOrigin = new Point(0.5, 0.5)
        };

        var group = new TransformGroup();
        group.Children.Add(particle.Scale);
        group.Children.Add(particle.Move);
        dot.RenderTransform = group;

        particle.Visual = dot;
        Children.Add(dot);
        _particles.Add(particle);
    }

    private void UpdateParticles(double now, double dt)
    {
        var gust = now < _windEnd ? Math.Pow(Math.Max(0, (_windEnd - now) / 2.5), 1.5) : 0;

        var pulse = 0.0;
        if (now < _pulseEnd)
        {
            var span = _pulseEnd - _pulseStart;
            pulse = span > 0 ? Math.Sin(Math.Clamp((_pulseEnd - now) / span, 0, 1) * Math.PI) : 0;
        }

        for (var i = _particles.Count - 1; i >= 0; i--)
        {
            var p = _particles[i];
            var dead = false;

            switch (p.Kind)
            {
                case Kind.Orb:
                    p.Y += p.Vy * dt;
                    if (gust > 0)
                    {
                        p.Vx += 135 * gust * dt;
                        p.Vy -= 30 * gust * dt;
                    }
                    else
                    {
                        p.Vx *= Math.Pow(0.25, dt);
                    }

                    p.X += (p.Vx + Math.Sin(now * 0.6 + p.Phase) * 9) * dt;
                    if (p.Y < -80 || p.X < -100 || p.X > StageWidth + 100) dead = true;
                    break;

                case Kind.Snow:
                    p.Y += p.Vy * dt;
                    p.X += Math.Sin(now * 1.15 + p.Phase) * 28 * dt;
                    if (p.Y > StageHeight + 40) dead = true;
                    break;

                case Kind.Sand:
                    p.Vy += p.Ay * dt;
                    p.X += p.Vx * dt;
                    p.Y += p.Vy * dt;

                    if (_morphAt > 0 && now >= _morphAt)
                    {
                        if (!p.MorphInitialized)
                        {
                            p.MorphInitialized = true;
                            p.TargetScale = (10 + _random.NextDouble() * 14) / p.BaseRadius;
                            if (p.Visual is Ellipse e) e.Fill = OrbBrushes[p.TintIndex];
                        }

                        var t = Math.Min(1, (now - _morphAt) / 1.0);
                        p.CurrentScale = Lerp(1.0, p.TargetScale, 1 - Math.Pow(1 - t, 3));
                        p.Scale.ScaleX = p.CurrentScale;
                        p.Scale.ScaleY = p.CurrentScale;
                        p.Alpha = Lerp(0.85, 0.72, t);

                        if (t >= 1)
                        {
                            p.Kind = Kind.Orb;
                            p.Vy = -(16 + _random.NextDouble() * 28);
                            p.Ay = 0;
                        }
                    }

                    if (p.Y > StageHeight + 60 || p.Y < -80) dead = true;
                    break;

                case Kind.Sakura:
                    p.Vx += (gust * 80 + Math.Sin(now * 1.8 + p.Phase) * 18) * dt;
                    p.Vy += 22 * dt;
                    p.X += p.Vx * dt;
                    p.Y += p.Vy * dt;
                    p.Spin.Angle += p.SpinSpeed * dt;
                    p.Scale.ScaleX = 0.28 + 0.72 * Math.Abs(Math.Cos(now * 3.1 + p.Phase));
                    p.Scale.ScaleY = 0.72 + 0.28 * Math.Sin(now * 2.2 + p.Phase);
                    if (p.X < -120 || p.X > StageWidth + 120 || p.Y < -120 || p.Y > StageHeight + 120)
                        dead = true;
                    break;
            }

            p.Move.X = p.X - p.BaseRadius;
            p.Move.Y = p.Y - p.BaseRadius;

            var breathe = p.Kind switch
            {
                Kind.Orb => 0.72 + 0.28 * Math.Sin(now * 1.1 + p.Phase),
                Kind.Snow => 0.8 + 0.2 * Math.Sin(now * 1.8 + p.Phase),
                Kind.Sakura => 0.88,
                _ => 1.0
            };

            p.Visual.Opacity = Math.Min(1, p.Alpha * breathe * (1 + pulse * 0.42));

            if (dead)
            {
                Children.Remove(p.Visual);
                if (p.Trail is not null) Children.Remove(p.Trail);
                _particles.RemoveAt(i);
            }
        }
    }

    private void UpdateTrails(double now)
    {
        var wind = now < _windEnd;
        foreach (var p in _particles)
        {
            if (p.Kind != Kind.Orb) continue;

            if (!wind)
            {
                if (p.Trail is not null) p.Trail.Visibility = Visibility.Collapsed;
                continue;
            }

            var speed = Math.Sqrt(p.Vx * p.Vx + p.Vy * p.Vy);
            if (speed < 25) continue;

            if (p.Trail is null)
            {
                var tint = OrbTints[p.TintIndex];
                var streakBrush = Freeze(new LinearGradientBrush
                {
                    StartPoint = new Point(0, 0.5),
                    EndPoint = new Point(1, 0.5),
                    GradientStops =
                    {
                        new GradientStop(Color.FromArgb(0x00, tint.R, tint.G, tint.B), 0),
                        new GradientStop(Color.FromArgb(0x48, tint.R, tint.G, tint.B), 1)
                    }
                });

                var streak = new Rectangle
                {
                    Width = 54,
                    Height = Math.Max(4, p.BaseRadius * p.CurrentScale * 0.65),
                    RadiusX = 6,
                    RadiusY = 6,
                    Fill = streakBrush,
                    IsHitTestVisible = false,
                    RenderTransformOrigin = new Point(1, 0.5),
                    RenderTransform = new TransformGroup
                    {
                        Children = { new RotateTransform(), new TranslateTransform() }
                    }
                };
                p.Trail = streak;
                Children.Insert(0, streak);
            }

            p.Trail.Visibility = Visibility.Visible;
            var group = (TransformGroup)p.Trail.RenderTransform;
            var rot = (RotateTransform)group.Children[0];
            var shift = (TranslateTransform)group.Children[1];
            rot.Angle = Math.Atan2(p.Vy, p.Vx) * 180 / Math.PI;
            shift.X = p.X - p.Trail.Width;
            shift.Y = p.Y - p.Trail.Height / 2;
        }
    }

    private void PullToCenter(double dt)
    {
        foreach (var p in _particles)
        {
            p.X += (CenterX - p.X) * dt * 2.8;
            p.Y += (CenterY - p.Y) * dt * 2.8;
            p.Alpha = Math.Min(1, p.Alpha + dt * 0.45);
        }
    }

    private void ExplodeSakura(double now)
    {
        var wanted = 62;
        while (_particles.Count < wanted)
        {
            var angle = (_random.NextDouble() - 0.5) * 1.35;
            var speed = 95 + _random.NextDouble() * 145;
            _particles.Add(AddSakura(angle, speed,
                CenterX + (_random.NextDouble() - 0.5) * 70,
                CenterY + (_random.NextDouble() - 0.5) * 70));
        }

        foreach (var p in _particles)
            if (p.Kind != Kind.Sakura) TurnIntoSakura(p);

        _orbPauseUntil = now + 3.2;
    }

    private void TurnIntoSakura(Particle p)
    {
        var angle = (_random.NextDouble() - 0.5) * 1.4;
        var speed = 95 + _random.NextDouble() * 140;
        p.Kind = Kind.Sakura;
        p.BaseRadius = 8 + _random.NextDouble() * 6;
        p.Vx = Math.Abs(Math.Cos(angle)) * speed + 45;
        p.Vy = Math.Sin(angle) * speed * 0.55 + 18;
        p.Spin.Angle = _random.NextDouble() * 360;
        p.SpinSpeed = (_random.NextDouble() - 0.5) * 160;
        p.Scale.ScaleX = 1;
        p.Scale.ScaleY = 1;

        Children.Remove(p.Visual);
        if (p.Trail is not null)
        {
            Children.Remove(p.Trail);
            p.Trail = null;
        }

        p.Visual = CreatePetalVisual(p);
        Children.Add(p.Visual);
    }

    private Particle AddSakura(double angle, double speed, double x, double y)
    {
        var p = new Particle
        {
            Kind = Kind.Sakura,
            X = x,
            Y = y,
            BaseRadius = 8 + _random.NextDouble() * 6,
            Phase = _random.NextDouble() * Math.PI * 2,
            Alpha = 0.65 + _random.NextDouble() * 0.3,
            Vx = Math.Abs(Math.Cos(angle)) * speed + 45,
            Vy = Math.Sin(angle) * speed * 0.55 + 18,
            SpinSpeed = (_random.NextDouble() - 0.5) * 160,
            TintIndex = _random.Next(SakuraBrushes.Length)
        };

        p.Spin.Angle = _random.NextDouble() * 360;
        p.Visual = CreatePetalVisual(p);
        Children.Add(p.Visual);
        return p;
    }

    private FrameworkElement CreatePetalVisual(Particle p)
    {
        var petal = new Path
        {
            Data = SakuraPetalGeometry,
            Stretch = Stretch.Fill,
            Width = p.BaseRadius * 2,
            Height = p.BaseRadius * 2.25,
            Fill = SakuraBrushes[p.TintIndex % SakuraBrushes.Length],
            IsHitTestVisible = false,
            RenderTransformOrigin = new Point(0.5, 0.5)
        };

        var group = new TransformGroup();
        group.Children.Add(p.Scale);
        group.Children.Add(p.Spin);
        group.Children.Add(p.Move);
        petal.RenderTransform = group;
        return petal;
    }

    private void Trigger(string lyric)
    {
        var now = _clock.Elapsed.TotalSeconds;

        if (lyric.Contains("砂時計ばかり", StringComparison.Ordinal))
        {
            ShowHourglass();
            _sandUntil = now + 3.4;
            _nextSand = 0;
            _morphAt = -1;
        }

        if (lyric.Contains("ほらまた始まるよ", StringComparison.Ordinal))
        {
            ReverseHourglass();
            foreach (var p in _particles)
            {
                if (p.Kind != Kind.Sand) continue;
                p.Ay = -270;
                p.Vx += (_random.NextDouble() - 0.5) * 60;
            }
            _morphAt = now + 0.85;
        }

        if (lyric.Contains("遠くなるよ", StringComparison.Ordinal))
        {
            _windEnd = now + 2.5;
        }

        if (lyric.Contains("刻んだ時だよ", StringComparison.Ordinal))
        {
            _pulseStart = now;
            _pulseEnd = now + 1.0;
            LaunchClockRings();
        }

        if (lyric.Contains("もう春なのに", StringComparison.Ordinal))
        {
            _snowUntil = now + 8.0;
        }

        if (lyric.Contains("歩き出す坂の道", StringComparison.Ordinal))
        {
            _chargeFireAt = now + 0.7;
        }
    }

    private void ShowHourglass()
    {
        if (_hourglass is null)
        {
            _hourglassSpin = new RotateTransform(0);
            _hourglass = new Image
            {
                Source = HourglassImage,
                Width = 220,
                Height = 300,
                Opacity = 0,
                IsHitTestVisible = false,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = _hourglassSpin
            };
            Canvas.SetLeft(_hourglass, CenterX - 110);
            Canvas.SetTop(_hourglass, CenterY - 150);
            Children.Insert(0, _hourglass);
        }

        _hourglass.BeginAnimation(OpacityProperty, new DoubleAnimation(0.55, TimeSpan.FromSeconds(0.6)));
        _hourglassSpin!.BeginAnimation(RotateTransform.AngleProperty,
            new DoubleAnimation(0, TimeSpan.FromSeconds(0.35)));
    }

    private void ReverseHourglass()
    {
        if (_hourglassSpin is null || _hourglass is null) return;

        _hourglassSpin.BeginAnimation(RotateTransform.AngleProperty,
            new DoubleAnimation(0, 180, TimeSpan.FromSeconds(1.25))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });

        _hourglass.BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.FromSeconds(0.75))
        {
            BeginTime = TimeSpan.FromSeconds(1.25)
        });
    }

    private void LaunchClockRings()
    {
        for (var i = 0; i < 2; i++)
        {
            var scale = new ScaleTransform(0.35, 0.35);
            var rotate = new RotateTransform(i * 15);
            var ring = new Image
            {
                Source = ClockRingImage,
                Width = 360,
                Height = 360,
                Opacity = 0,
                IsHitTestVisible = false,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = new TransformGroup { Children = { scale, rotate } }
            };
            Canvas.SetLeft(ring, CenterX - 180);
            Canvas.SetTop(ring, CenterY - 180);
            Children.Insert(0, ring);

            var delay = TimeSpan.FromSeconds(0.35 * i);
            var life = TimeSpan.FromSeconds(1.85);
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

            scale.BeginAnimation(ScaleTransform.ScaleXProperty,
                new DoubleAnimation(0.35, 2.55, life) { BeginTime = delay, EasingFunction = ease });
            scale.BeginAnimation(ScaleTransform.ScaleYProperty,
                new DoubleAnimation(0.35, 2.55, life) { BeginTime = delay, EasingFunction = ease });
            rotate.BeginAnimation(RotateTransform.AngleProperty,
                new DoubleAnimation(i * 15, i * 15 + 22, life) { BeginTime = delay, EasingFunction = ease });

            var fade = new DoubleAnimationUsingKeyFrames
            {
                BeginTime = delay,
                Duration = life,
                KeyFrames =
                [
                    new LinearDoubleKeyFrame(0, KeyTime.FromPercent(0)),
                    new LinearDoubleKeyFrame(0.38, KeyTime.FromPercent(0.14)),
                    new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1))
                ]
            };
            var captured = ring;
            fade.Completed += (_, _) => Children.Remove(captured);
            ring.BeginAnimation(OpacityProperty, fade);
        }
    }

    // ---------------------------------------------------------------- 静态冻结绘制资源

    private static Brush[] BuildOrbBrushes()
    {
        var brushes = new Brush[OrbTints.Length];
        for (var i = 0; i < OrbTints.Length; i++)
        {
            var c = OrbTints[i];
            brushes[i] = Freeze(new RadialGradientBrush
            {
                GradientStops =
                {
                    new GradientStop(Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF), 0.00),
                    new GradientStop(Color.FromArgb(0xE8, c.R, c.G, c.B), 0.26),
                    new GradientStop(Color.FromArgb(0x5A, c.R, c.G, c.B), 0.58),
                    new GradientStop(Color.FromArgb(0x00, c.R, c.G, c.B), 1.00)
                }
            });
        }
        return brushes;
    }

    private static Brush[] BuildSakuraBrushes() =>
    [
        Freeze(new LinearGradientBrush(
            Color.FromArgb(0xE8, 0xFF, 0xF1, 0xF5),
            Color.FromArgb(0xD8, 0xF4, 0x72, 0xB6), 90)),
        Freeze(new LinearGradientBrush(
            Color.FromArgb(0xE8, 0xFF, 0xE4, 0xEE),
            Color.FromArgb(0xD8, 0xFB, 0x9F, 0xC6), 90)),
        Freeze(new LinearGradientBrush(
            Color.FromArgb(0xE8, 0xFF, 0xFA, 0xFC),
            Color.FromArgb(0xCC, 0xFB, 0xCF, 0xE8), 90))
    ];

    private static Geometry BuildSakuraGeometry()
    {
        // 带经典花瓣顶端 V 形缺口的樱花瓣
        var geo = Geometry.Parse(
            "M 50,98 C 22,82 6,52 14,22 C 20,4 36,2 46,16 L 50,26 L 54,16 C 64,2 80,4 86,22 C 94,52 78,82 50,98 Z");
        geo.Freeze();
        return geo;
    }

    /// <summary>精致细线古董沙漏（220×300）：双层框轨、曲面玻璃泡、柔光反射与微光沙堆。</summary>
    private static ImageSource BuildHourglassImage()
    {
        var group = new DrawingGroup();
        using (var dc = group.Open())
        {
            var glowPen = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(0x28, 0xFD, 0xE6, 0x8A)), 5.0)
                { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round });
            var framePen = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(0xC8, 0xFD, 0xE6, 0x8A)), 1.6)
                { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round });
            var glassPen = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(0x98, 0xFF, 0xFA, 0xE6)), 1.35)
                { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round });
            var sheenPen = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(0x64, 0xFF, 0xFF, 0xFF)), 1.0)
                { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round });

            // 上下双层横轨与细柱
            dc.DrawLine(glowPen, new Point(22, 18), new Point(198, 18));
            dc.DrawLine(glowPen, new Point(22, 282), new Point(198, 282));
            dc.DrawLine(framePen, new Point(22, 18), new Point(198, 18));
            dc.DrawLine(framePen, new Point(30, 26), new Point(190, 26));
            dc.DrawLine(framePen, new Point(30, 274), new Point(190, 274));
            dc.DrawLine(framePen, new Point(22, 282), new Point(198, 282));

            dc.DrawLine(framePen, new Point(36, 26), new Point(36, 274));
            dc.DrawLine(framePen, new Point(184, 26), new Point(184, 274));

            // 玻璃泡柔和轮廓（上下对称收腰）
            var bulbs = Geometry.Parse(
                "M 52,26 C 50,94 68,128 106,148 C 68,172 50,206 52,274 " +
                "M 168,26 C 170,94 152,128 114,148 C 152,172 170,206 168,274");
            bulbs.Freeze();
            dc.DrawGeometry(null, glowPen, bulbs);
            dc.DrawGeometry(null, glassPen, bulbs);

            // 左侧玻璃高光弧线
            var sheen = Geometry.Parse(
                "M 62,46 C 60,86 72,114 96,134 M 62,254 C 60,214 72,186 96,166");
            sheen.Freeze();
            dc.DrawGeometry(null, sheenPen, sheen);

            // 上下微光沙堆剪影
            var sandFill = Freeze(new LinearGradientBrush(
                Color.FromArgb(0x55, 0xFD, 0xE6, 0x8A),
                Color.FromArgb(0x18, 0xFD, 0xE6, 0x8A), 90));
            var upperSand = Geometry.Parse("M 66,94 Q 110,104 154,94 C 142,122 126,138 110,147 C 94,138 78,122 66,94 Z");
            var lowerSand = Geometry.Parse("M 60,273 C 76,252 96,238 110,236 C 124,238 144,252 160,273 Z");
            upperSand.Freeze();
            lowerSand.Freeze();
            dc.DrawGeometry(sandFill, null, upperSand);
            dc.DrawGeometry(sandFill, null, lowerSand);
        }

        group.Freeze();
        var image = new DrawingImage(group);
        image.Freeze();
        return image;
    }

    /// <summary>极简刻度表盘光环（360×360）。</summary>
    private static ImageSource BuildClockRingImage()
    {
        const double size = 360;
        const double c = size / 2;
        var group = new DrawingGroup();
        using (var dc = group.Open())
        {
            var outerGlow = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(0x36, 0xFD, 0xE6, 0x8A)), 6));
            var outerRim = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(0xE0, 0xFF, 0xF3, 0xC4)), 1.4));
            var innerRim = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(0x70, 0xFD, 0xE6, 0x8A)), 0.9));
            var tickMajor = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(0xCC, 0xFF, 0xF3, 0xC4)), 1.5));
            var tickMinor = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(0x88, 0xFD, 0xE6, 0x8A)), 1.0));

            dc.DrawEllipse(null, outerGlow, new Point(c, c), 156, 156);
            dc.DrawEllipse(null, outerRim, new Point(c, c), 156, 156);
            dc.DrawEllipse(null, innerRim, new Point(c, c), 144, 144);

            for (var i = 0; i < 12; i++)
            {
                var rad = i * Math.PI / 6;
                var major = i % 3 == 0;
                var r1 = major ? 134 : 140;
                var r2 = 156;
                dc.DrawLine(major ? tickMajor : tickMinor,
                    new Point(c + Math.Cos(rad) * r1, c + Math.Sin(rad) * r1),
                    new Point(c + Math.Cos(rad) * r2, c + Math.Sin(rad) * r2));
            }
        }

        group.Freeze();
        var image = new DrawingImage(group);
        image.Freeze();
        return image;
    }

    private static T Freeze<T>(T obj) where T : Freezable
    {
        obj.Freeze();
        return obj;
    }

    private static double Lerp(double from, double to, double amount) => from + (to - from) * amount;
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