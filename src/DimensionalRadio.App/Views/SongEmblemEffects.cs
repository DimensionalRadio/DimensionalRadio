using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 曲目彩蛋层：每首歌一套常驻微粒，加两句短触发词的瞬时特效。
///
/// 只认 Title / LyricText / IsPlaying，一层只演一首歌，切歌整层重建。
/// 纯透明覆盖，不改宿主背景、不碰歌词 DOM；所有静态笔刷与矢量路径冻结复用。
/// </summary>
internal sealed class SongEmblemEffects : Canvas
{
    private const double StageWidth = 1600;
    private const double StageHeight = 900;

    private enum Song { None, Eva, Butterfly, Railgun, GodKnows, SecretBase, Sparkle, HikaruNara, BadApple, Senbon, Renai, Unravel, Idol }

    private enum Kind { Dot, Ring, Square, Diamond, Star4, Petal, AtField, Glow, EdgeDot, Heart }

    private enum Motion { Rise, Fall, Float, Still, Diagonal, Sakura, Counter }

    private static readonly Color Coral = Color.FromRgb(0xFB, 0x71, 0x85);
    private static readonly Color AtOrange = Color.FromRgb(0xFB, 0x92, 0x3C);
    private static readonly Color Amber = Color.FromRgb(0xFD, 0xBA, 0x74);
    private static readonly Color Ice = Color.FromRgb(0x7D, 0xD3, 0xFC);
    private static readonly Color ElectricBlue = Color.FromRgb(0x38, 0xBD, 0xF8);
    private static readonly Color Mist = Color.FromRgb(0xE0, 0xF2, 0xFE);
    private static readonly Color Gold = Color.FromRgb(0xFB, 0xBF, 0x24);
    private static readonly Color Firefly = Color.FromRgb(0xFD, 0xE6, 0x8A);
    private static readonly Color Crimson = Color.FromRgb(0xE1, 0x1D, 0x48);
    private static readonly Color Rose = Color.FromRgb(0xFB, 0x71, 0x85);
    private static readonly Color SakuraPale = Color.FromRgb(0xFB, 0xCF, 0xE8);
    private static readonly Color SpiderCrimson = Color.FromRgb(0xB9, 0x1C, 0x1C);

    private static readonly Color[] NaraTints =
    [
        Color.FromRgb(0xF9, 0xA8, 0xD4),
        Color.FromRgb(0xA5, 0xF3, 0xFC),
        Color.FromRgb(0xFD, 0xE6, 0x8A),
        Color.FromRgb(0xA7, 0xF3, 0xD0)
    ];

    private static readonly Color[] MacaronTints =
    [
        Color.FromRgb(0xF9, 0xA8, 0xD4),
        Color.FromRgb(0xFD, 0xBA, 0x74),
        Color.FromRgb(0xA7, 0xF3, 0xD0),
        Color.FromRgb(0xBF, 0xDB, 0xFE),
        Color.FromRgb(0xFD, 0xE6, 0x8A)
    ];

    private static readonly Color[] IdolTints =
    [
        Color.FromRgb(0xF9, 0xA8, 0xD4),
        Color.FromRgb(0x67, 0xE8, 0xF9),
        Color.FromRgb(0xFC, 0xD3, 0x4D)
    ];

    // ---------------------------------------------------------------- 冻结矢量资产

    private static readonly Geometry PetalGeometry = FreezeGeometry(
        "M 0.5,0.20 L 0.36,0.02 C 0.14,0.06 0.02,0.34 0.12,0.62 C 0.20,0.82 0.38,0.95 0.50,1.00 C 0.62,0.95 0.80,0.82 0.88,0.62 C 0.98,0.34 0.86,0.06 0.64,0.02 Z");

    private static readonly Geometry Star4Geometry = FreezeGeometry(
        "M 0.5,0 Q 0.54,0.46 1,0.5 Q 0.54,0.54 0.5,1 Q 0.46,0.54 0,0.5 Q 0.46,0.46 0.5,0 Z");

    private static readonly Geometry StarEyeGeometry = FreezeGeometry(
        "M 0.5,0 Q 0.59,0.41 1,0.5 Q 0.59,0.59 0.5,1 Q 0.41,0.59 0,0.5 Q 0.41,0.41 0.5,0 Z");

    private static readonly Geometry DiamondGeometry = FreezeGeometry(
        "M 0.5,0 L 1,0.5 L 0.5,1 L 0,0.5 Z");

    private static readonly Geometry OctagonGeometry = BuildRegularPolygonGeometry(8);

    private static readonly Geometry HeartGeometry = FreezeGeometry(
        "M 0.5,0.92 C 0.18,0.68 0.02,0.46 0.02,0.28 C 0.02,0.10 0.16,0.02 0.31,0.02 C 0.41,0.02 0.47,0.09 0.5,0.17 C 0.53,0.09 0.59,0.02 0.69,0.02 C 0.84,0.02 0.98,0.10 0.98,0.28 C 0.98,0.46 0.82,0.68 0.5,0.92 Z");

    private static readonly Geometry SlashGeometry = FreezeGeometry(
        "M 0,0.5 Q 0.5,0.08 1,0.5 Q 0.5,0.92 0,0.5 Z");

    private static readonly Geometry SpiderLilyPetalGeometry = FreezeGeometry(
        "M 0.20,0.02 C 0.58,0.10 0.86,0.44 0.76,0.98 C 0.52,0.74 0.30,0.42 0.20,0.02 Z");

    private static readonly Geometry ButterflyLeftWing = FreezeGeometry(
        "M 24,20 C 18,4 2,2 3,16 C 4,24 12,26 17,27 C 9,30 7,41 15,43 C 21,44 23,36 24,29 Z");

    private static readonly Geometry ButterflyRightWing = FreezeGeometry(
        "M 24,20 C 30,4 46,2 45,16 C 44,24 36,26 31,27 C 39,30 41,41 33,43 C 27,44 25,36 24,29 Z");

    private static readonly Geometry[] ShardGeometries =
    [
        FreezeGeometry("M 0.15,0.05 L 0.95,0.25 L 0.42,0.96 Z"),
        FreezeGeometry("M 0.50,0.00 L 1.00,0.68 L 0.28,0.98 L 0.02,0.40 Z"),
        FreezeGeometry("M 0.08,0.22 L 0.92,0.04 L 0.72,0.94 Z")
    ];

    private static readonly ImageSource WhiteBlossomImage = BuildWhiteBlossomImage();
    private static readonly Brush WhiteSolid = FrozenBrush(Colors.White);
    private static readonly Brush BlackSolid = FrozenBrush(Color.FromRgb(0x0E, 0x0E, 0x12));

    private sealed class Mote
    {
        public FrameworkElement Visual = null!;
        public TranslateTransform Move = null!;
        public RotateTransform Spin = null!;
        public ScaleTransform Scale = null!;
        public double X;
        public double Y;
        public double Vx;
        public double Vy;
        public double Phase;
        public double Alpha;
        public double Twinkle;
        public double SwayAmp;
        public double SwayFreq;
        public double SpinSpeed;
        public double Pulse;
        public double FlutterSpeed;
        public Motion Mode;
    }

    private sealed class Ticker
    {
        public double Until;
        public Action<double, double> Step = null!;
        public Action? Done;
    }

    private readonly Canvas _ambient = new() { Width = StageWidth, Height = StageHeight, IsHitTestVisible = false };
    private readonly Canvas _fx = new() { Width = StageWidth, Height = StageHeight, IsHitTestVisible = false };
    private readonly List<Mote> _motes = [];
    private readonly List<Ticker> _tickers = [];
    private readonly Random _random = new();
    private readonly Stopwatch _clock = new();
    private INotifyPropertyChanged? _source;

    private Song _song = Song.None;
    private bool _mounted;
    private bool _playing;
    private string _lyric = string.Empty;
    private string _lastTrigger = string.Empty;
    private double _lastTick;
    private double _freezeUntil;
    private double _swayBoostUntil;
    private double _nextArcAt;

    public SongEmblemEffects()
    {
        Width = StageWidth;
        Height = StageHeight;
        Background = null;
        IsHitTestVisible = false;
        ClipToBounds = true;
        Children.Add(_ambient);
        Children.Add(_fx);
        DataContextChanged += OnContextChanged;
        Loaded += (_, _) => Refresh();
        Unloaded += (_, _) => Unmount();
    }

    private void OnContextChanged(object? sender, DependencyPropertyChangedEventArgs e)
    {
        if (_source is not null) _source.PropertyChanged -= OnSourceChanged;
        _source = e.NewValue as INotifyPropertyChanged;
        if (_source is not null) _source.PropertyChanged += OnSourceChanged;
        Refresh();
    }

    private void OnSourceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is "Title" or "LyricText" or "IsPlaying")
            Refresh();
    }

    private (string Title, string Lyric, bool Playing) ReadState() => DataContext switch
    {
        ViewModels.ShowViewModel viewModel => (viewModel.Title, viewModel.LyricText, viewModel.IsPlaying),
        StageSnapshot snapshot => (snapshot.Title, snapshot.LyricText, snapshot.IsPlaying),
        _ => (string.Empty, string.Empty, false)
    };

    private void Refresh()
    {
        var (title, lyric, playing) = ReadState();
        var song = playing ? SongOf(Normalize(title)) : Song.None;

        if (song != _song || playing != _playing || (song != Song.None && !_mounted))
            Rebuild(song);

        _playing = playing;
        if (!string.Equals(lyric, _lyric, StringComparison.Ordinal))
        {
            _lyric = lyric;
            HandleLyric(lyric);
        }
    }

    private void Rebuild(Song song)
    {
        Unmount();
        _song = song;
        if (song == Song.None) return;

        _clock.Restart();
        _lastTick = 0;
        _freezeUntil = -1;
        _swayBoostUntil = -1;
        _nextArcAt = 1.4;
        _lastTrigger = string.Empty;

        BuildAmbient();
        _mounted = true;
        CompositionTarget.Rendering += OnRendering;
    }

    private void Unmount()
    {
        _mounted = false;
        CompositionTarget.Rendering -= OnRendering;
        _clock.Stop();
        _tickers.Clear();
        _motes.Clear();
        _ambient.Children.Clear();
        _fx.Children.Clear();
        _song = Song.None;
    }

    private static Song SongOf(string title)
    {
        if (title.Contains("残酷な天使のテーゼ", StringComparison.Ordinal)) return Song.Eva;
        if (title.Contains("butterfly", StringComparison.Ordinal)) return Song.Butterfly;
        if (title.Contains("onlymyrailgun", StringComparison.Ordinal)) return Song.Railgun;
        if (title.Contains("godknows", StringComparison.Ordinal)) return Song.GodKnows;
        if (title.Contains("secretbase", StringComparison.Ordinal)) return Song.SecretBase;
        if (title.Contains("スパークル", StringComparison.Ordinal)) return Song.Sparkle;
        if (title.Contains("光るなら", StringComparison.Ordinal)) return Song.HikaruNara;
        if (title.Contains("badapple", StringComparison.Ordinal)) return Song.BadApple;
        if (title.Contains("千本桜", StringComparison.Ordinal)) return Song.Senbon;
        if (title.Contains("恋愛サーキュレーション", StringComparison.Ordinal)) return Song.Renai;
        if (title.Contains("unravel", StringComparison.Ordinal)) return Song.Unravel;
        if (title.Contains("アイドル", StringComparison.Ordinal)) return Song.Idol;
        return Song.None;
    }

    // ---------------------------------------------------------------- 常驻层

    private void BuildAmbient()
    {
        switch (_song)
        {
            case Song.Eva:
                for (var i = 0; i < 4; i++)
                {
                    var size = 78 + _random.NextDouble() * 44;
                    AddMote(Kind.AtField, size, size, i % 2 == 0 ? AtOrange : Coral, 0.24,
                        (_random.NextDouble() - 0.5) * 6, -3 + _random.NextDouble() * 4,
                        Motion.Float, (i % 2 == 0 ? 1 : -1) * (4 + _random.NextDouble() * 6), 0.7, 10, 0.35);
                }
                break;

            case Song.Butterfly:
                for (var i = 0; i < 16; i++)
                {
                    var w = 3.2 + _random.NextDouble() * 2.4;
                    AddMote(Kind.Square, w, w, _random.Next(2) == 0 ? Mist : Ice, 0.6,
                        0, -(20 + _random.NextDouble() * 18), Motion.Rise, 0, 1.8, 5, 0.45);
                }
                break;

            case Song.GodKnows:
                for (var i = 0; i < 20; i++)
                {
                    var w = 7 + _random.NextDouble() * 6;
                    AddMote(Kind.Glow, w, w, _random.Next(2) == 0 ? Gold : Amber, 0.65,
                        (_random.NextDouble() - 0.5) * 8, -(18 + _random.NextDouble() * 22),
                        Motion.Rise, 0, 2.4, 8, 0.55);
                }
                break;

            case Song.SecretBase:
                for (var i = 0; i < 16; i++)
                {
                    var w = 13 + _random.NextDouble() * 9;
                    AddMote(Kind.Glow, w, w, Firefly, 0.85,
                        (_random.NextDouble() - 0.5) * 14, -5 - _random.NextDouble() * 7,
                        Motion.Float, 0, 1.35, 26, 0.45);
                }
                break;

            case Song.Sparkle:
                for (var i = 0; i < 22; i++)
                {
                    var isStar = i % 5 == 0;
                    var w = isStar ? 8 + _random.NextDouble() * 5 : 2.0 + _random.NextDouble() * 1.8;
                    AddMote(isStar ? Kind.Star4 : Kind.Dot, w, w, i % 3 == 0 ? Mist : Colors.White, 0.5,
                        0, 0, Motion.Still, 0, 2.2 + _random.NextDouble() * 1.8, 0, 0, isStar ? 0.16 : 0);
                }
                break;

            case Song.HikaruNara:
                for (var i = 0; i < 20; i++)
                {
                    var w = 6 + _random.NextDouble() * 6;
                    AddMote(Kind.Diamond, w, w * 1.15, NaraTints[i % NaraTints.Length], 0.52,
                        10 + _random.NextDouble() * 12, -(16 + _random.NextDouble() * 16),
                        Motion.Diagonal, (_random.NextDouble() - 0.5) * 35, 1.2, 6, 0.35);
                }
                break;

            case Song.BadApple:
                for (var i = 0; i < 16; i++)
                {
                    var w = 4.2 + _random.NextDouble() * 2.8;
                    var up = i % 2 == 0;
                    AddMote(up ? Kind.Dot : Kind.EdgeDot, w, w,
                        up ? Colors.White : Color.FromRgb(0x11, 0x11, 0x14), 0.85,
                        0, up ? -(16 + _random.NextDouble() * 18) : 16 + _random.NextDouble() * 18,
                        Motion.Counter, 0, 0, 7, 0.45);
                }
                break;

            case Song.Senbon:
                for (var i = 0; i < 24; i++)
                {
                    var w = 9 + _random.NextDouble() * 7;
                    var tint = i % 4 == 0 ? SakuraPale : (i % 2 == 0 ? Crimson : Rose);
                    AddMote(Kind.Petal, w, w * 1.28, tint, 0.68,
                        -(92 + _random.NextDouble() * 54), 38 + _random.NextDouble() * 34,
                        Motion.Sakura, (_random.NextDouble() - 0.5) * 140, 0, 12, 0.35,
                        flutterSpeed: 2.2 + _random.NextDouble() * 2.4);
                }
                break;

            case Song.Renai:
                for (var i = 0; i < 16; i++)
                {
                    var w = 10 + _random.NextDouble() * 9;
                    var kind = i % 4 == 0 ? Kind.Heart : Kind.Ring;
                    AddMote(kind, w, w, MacaronTints[i % MacaronTints.Length], 0.55,
                        0, -(11 + _random.NextDouble() * 13), Motion.Rise,
                        kind == Kind.Heart ? (_random.NextDouble() - 0.5) * 20 : 0, 0.8, 7, 0.38);
                }
                break;

            case Song.Unravel:
                for (var i = 0; i < 22; i++)
                {
                    var w = 1.8 + _random.NextDouble() * 2.2;
                    AddMote(Kind.Dot, w, w, Color.FromRgb(0xD1, 0xD5, 0xDB), 0.32,
                        (_random.NextDouble() - 0.5) * 5, (_random.NextDouble() - 0.5) * 7,
                        Motion.Float, 0, 1.5, 14, 0.35);
                }
                break;

            case Song.Idol:
                for (var i = 0; i < 16; i++)
                {
                    var w = 10 + _random.NextDouble() * 10;
                    AddMote(Kind.Star4, w, w, IdolTints[i % IdolTints.Length], 0.68,
                        0, 0, Motion.Still, 0, 2.2 + _random.NextDouble() * 1.2, 0, 0, 0.22);
                }
                break;
        }
    }

    private void AddMote(Kind kind, double w, double h, Color tint, double alpha,
        double vx, double vy, Motion mode, double spin, double twinkle, double swayAmp, double swayFreq,
        double pulse = 0, double flutterSpeed = 0)
    {
        var visual = BuildVisual(kind, w, h, tint);
        visual.Opacity = alpha;

        var scale = new ScaleTransform(1, 1);
        var rotate = new RotateTransform(_random.NextDouble() * 360);
        var move = new TranslateTransform();
        var group = new TransformGroup();
        group.Children.Add(scale);
        group.Children.Add(rotate);
        group.Children.Add(move);
        visual.RenderTransformOrigin = new Point(0.5, 0.5);
        visual.RenderTransform = group;

        var mote = new Mote
        {
            Visual = visual,
            Move = move,
            Spin = rotate,
            Scale = scale,
            X = _random.NextDouble() * StageWidth,
            Y = _random.NextDouble() * StageHeight,
            Vx = vx,
            Vy = vy,
            Phase = _random.NextDouble() * Math.PI * 2,
            Alpha = alpha,
            Twinkle = twinkle,
            SwayAmp = swayAmp,
            SwayFreq = swayFreq,
            SpinSpeed = spin,
            Pulse = pulse,
            FlutterSpeed = flutterSpeed,
            Mode = mode
        };

        _ambient.Children.Add(visual);
        _motes.Add(mote);
    }

    private void UpdateMotes(double now, double dt)
    {
        var boost = now < _swayBoostUntil ? 2.4 : 1.0;

        foreach (var mote in _motes)
        {
            if (mote.Mode != Motion.Still)
            {
                mote.X += mote.Vx * dt;
                mote.Y += mote.Vy * dt;
            }

            var sway = Math.Sin(now * mote.SwayFreq + mote.Phase) * mote.SwayAmp * boost;
            var bob = mote.Mode == Motion.Float ? Math.Sin(now * 0.8 + mote.Phase) * 7 : 0;
            mote.Move.X = mote.X + sway - mote.Visual.Width / 2;
            mote.Move.Y = mote.Y + bob - mote.Visual.Height / 2;

            if (mote.SpinSpeed != 0) mote.Spin.Angle += mote.SpinSpeed * dt;

            if (mote.Twinkle > 0)
            {
                var breath = 0.45 + 0.55 * (0.5 + 0.5 * Math.Sin(now * mote.Twinkle + mote.Phase));
                mote.Visual.Opacity = mote.Alpha * breath;
            }

            if (mote.FlutterSpeed > 0)
            {
                mote.Scale.ScaleX = 0.25 + 0.75 * Math.Abs(Math.Cos(now * mote.FlutterSpeed + mote.Phase));
            }
            else if (mote.Pulse > 0)
            {
                var s = 1 + mote.Pulse * Math.Sin(now * 2.6 + mote.Phase);
                mote.Scale.ScaleX = s;
                mote.Scale.ScaleY = s;
            }

            Wrap(mote);
        }
    }

    private void Wrap(Mote mote)
    {
        switch (mote.Mode)
        {
            case Motion.Rise when mote.Y < -80:
                mote.Y = StageHeight + 50;
                mote.X = _random.NextDouble() * StageWidth;
                break;

            case Motion.Fall when mote.Y > StageHeight + 80:
                mote.Y = -50;
                mote.X = _random.NextDouble() * StageWidth;
                break;

            case Motion.Sakura when mote.X < -90 || mote.Y > StageHeight + 90:
                // 沿顶部和右侧分散补位，避免全部挤在右上角成一条细线。
                if (_random.NextDouble() < 0.62)
                {
                    mote.X = 120 + _random.NextDouble() * (StageWidth + 80);
                    mote.Y = -40 - _random.NextDouble() * 40;
                }
                else
                {
                    mote.X = StageWidth + 30 + _random.NextDouble() * 50;
                    mote.Y = _random.NextDouble() * (StageHeight * 0.75);
                }
                break;

            case Motion.Diagonal when mote.X > StageWidth + 80 || mote.Y < -80:
                if (_random.NextDouble() < 0.65)
                {
                    mote.X = _random.NextDouble() * StageWidth;
                    mote.Y = StageHeight + 40;
                }
                else
                {
                    mote.X = -40;
                    mote.Y = 200 + _random.NextDouble() * (StageHeight - 200);
                }
                break;

            case Motion.Float:
                if (mote.X < 0 || mote.X > StageWidth) { mote.Vx *= -1; mote.X = Math.Clamp(mote.X, 0, StageWidth); }
                if (mote.Y < 0 || mote.Y > StageHeight) { mote.Vy *= -1; mote.Y = Math.Clamp(mote.Y, 0, StageHeight); }
                break;

            case Motion.Counter:
                if (mote.Vy < 0 && mote.Y < -60)
                {
                    mote.Y = StageHeight + 40;
                    mote.X = _random.NextDouble() * StageWidth;
                }
                else if (mote.Vy > 0 && mote.Y > StageHeight + 60)
                {
                    mote.Y = -40;
                    mote.X = _random.NextDouble() * StageWidth;
                }
                break;
        }
    }

    private FrameworkElement BuildVisual(Kind kind, double w, double h, Color tint)
    {
        switch (kind)
        {
            case Kind.AtField:
                return BuildAtFieldVisual(w, tint, strokeThickness: 1.5, withInnerRing: true);

            case Kind.Ring:
                return new Ellipse
                {
                    Width = w,
                    Height = h,
                    Fill = null,
                    Stroke = FrozenBrush(tint),
                    StrokeThickness = 1.3,
                    IsHitTestVisible = false
                };

            case Kind.Heart:
                return new Path
                {
                    Width = w,
                    Height = h,
                    Data = HeartGeometry,
                    Stretch = Stretch.Fill,
                    Fill = null,
                    Stroke = FrozenBrush(tint),
                    StrokeThickness = 1.35,
                    IsHitTestVisible = false
                };

            case Kind.EdgeDot:
                return new Ellipse
                {
                    Width = w,
                    Height = h,
                    Fill = BlackSolid,
                    Stroke = WhiteSolid,
                    StrokeThickness = 1.2,
                    IsHitTestVisible = false
                };

            case Kind.Square:
                return new Rectangle
                {
                    Width = w,
                    Height = h,
                    RadiusX = 0.6,
                    RadiusY = 0.6,
                    Fill = FrozenBrush(tint),
                    IsHitTestVisible = false
                };

            case Kind.Glow:
                return new Ellipse
                {
                    Width = w,
                    Height = h,
                    Fill = FrozenRadialGlow(tint, centerWhite: true),
                    IsHitTestVisible = false
                };

            case Kind.Diamond:
                return new Path
                {
                    Width = w,
                    Height = h,
                    Data = DiamondGeometry,
                    Stretch = Stretch.Fill,
                    Fill = FrozenLinearGradient(Colors.White, tint, 0.85),
                    IsHitTestVisible = false
                };

            case Kind.Star4:
                return BuildSparkleStar(w, tint, isEye: false);

            case Kind.Petal:
                return new Path
                {
                    Width = w,
                    Height = h,
                    Data = PetalGeometry,
                    Stretch = Stretch.Fill,
                    Fill = FrozenLinearGradient(SakuraPale, tint, 0.92),
                    IsHitTestVisible = false
                };

            default:
                return new Ellipse
                {
                    Width = w,
                    Height = h,
                    Fill = FrozenBrush(tint),
                    IsHitTestVisible = false
                };
        }
    }

    // ---------------------------------------------------------------- 歌词触发

    private void HandleLyric(string lyric)
    {
        if (!_mounted) return;

        var text = Normalize(lyric);
        if (text.Length == 0 || string.Equals(text, _lastTrigger, StringComparison.Ordinal)) return;
        _lastTrigger = text;

        switch (_song)
        {
            case Song.Eva:
                if (text.Contains("神話になれ", StringComparison.Ordinal)) AtFieldPulse();
                if (text.Contains("翼があること", StringComparison.Ordinal)) WingBeams();
                break;

            case Song.Butterfly:
                if (text.Contains("無限大な夢", StringComparison.Ordinal) || text.Contains("無限大の夢", StringComparison.Ordinal))
                    Butterflies();
                if (text.Contains("きっと飛べるさ", StringComparison.Ordinal)) PixelRise();
                break;

            case Song.Railgun:
                if (text.Contains("コインが描く", StringComparison.Ordinal)) CoinToss();
                if (text.Contains("放て", StringComparison.Ordinal) || text.Contains("railgun", StringComparison.Ordinal))
                    Lightning();
                break;

            case Song.GodKnows:
                if (text.Contains("渇いた心", StringComparison.Ordinal)) GuitarStrings();
                if (text.Contains("ついていくよ", StringComparison.Ordinal)) CrossSparks();
                break;

            case Song.SecretBase:
                if (text.Contains("夏の終わり", StringComparison.Ordinal)) WhiteBlossoms();
                if (text.Contains("最高の思い出", StringComparison.Ordinal)) SenkoHanabi();
                break;

            case Song.Sparkle:
                if (text.Contains("美しくもがくよ", StringComparison.Ordinal)) MeteorSplit();
                if (text.Contains("運命だとか", StringComparison.Ordinal)) RedThread();
                break;

            case Song.HikaruNara:
                if (text.Contains("雨上がりの虹", StringComparison.Ordinal)) RainbowArcs();
                if (text.Contains("星空になる", StringComparison.Ordinal)) StarField();
                break;

            case Song.BadApple:
                if (text.Contains("グルグル廻って", StringComparison.Ordinal)
                    || text.Contains("ぐるぐる廻って", StringComparison.Ordinal)
                    || text.Contains("グルグル回って", StringComparison.Ordinal))
                    OrbitRings();
                if (text.Contains("黒にする", StringComparison.Ordinal)) Shards();
                break;

            case Song.Senbon:
                if (text.Contains("夜ニ紛レ", StringComparison.Ordinal) || text.Contains("夜に紛れ", StringComparison.Ordinal))
                    PetalSweep();
                if (text.Contains("光線銃", StringComparison.Ordinal)) LaserSlashes();
                break;

            case Song.Renai:
                if (text.Contains("せーの", StringComparison.Ordinal)) MacaronPop();
                if (text.Contains("ふわふわり", StringComparison.Ordinal)) _swayBoostUntil = Now + 2.2;
                break;

            case Song.Unravel:
                if (text.Contains("freeze", StringComparison.Ordinal)) _freezeUntil = Now + 1.2;
                if (text.Contains("揺れた", StringComparison.Ordinal)) CracksAndSpiderLily();
                break;

            case Song.Idol:
                if (text.Contains("無敵の笑顔", StringComparison.Ordinal)) StarEyePops();
                if (text.Contains("一番星の生まれ変わり", StringComparison.Ordinal)) ConfettiFall();
                break;
        }
    }

    // ---------------------------------------------------------------- 瞬时特效

    /// <summary>EVA：三层错峰扩散的发光八边形 A.T. Field 力场波纹。</summary>
    private void AtFieldPulse()
    {
        for (var i = 0; i < 3; i++)
        {
            const double size = 340;
            var tint = i == 1 ? Gold : AtOrange;
            var ring = BuildAtFieldVisual(size, tint, strokeThickness: 2.2, withInnerRing: i == 0);
            ring.Opacity = 0;
            ApplyCenter(ring);
            Canvas.SetLeft(ring, StageWidth / 2 - size / 2);
            Canvas.SetTop(ring, StageHeight / 2 - size / 2);

            var scale = new ScaleTransform(0.24, 0.24);
            var rotate = new RotateTransform(22.5 * i);
            ring.RenderTransform = new TransformGroup { Children = { scale, rotate } };
            _fx.Children.Add(ring);

            var delay = i * 0.16;
            var life = 1.45;
            var grow = new DoubleAnimation(0.24, 3.6, TimeSpan.FromSeconds(life))
            {
                BeginTime = TimeSpan.FromSeconds(delay),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, Clone(grow));
            rotate.BeginAnimation(RotateTransform.AngleProperty,
                new DoubleAnimation(22.5 * i, 22.5 * i + (i % 2 == 0 ? 18 : -18), TimeSpan.FromSeconds(life))
                { BeginTime = TimeSpan.FromSeconds(delay) });

            var fade = Keys(life, delay, f =>
            {
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.85, KeyTime.FromPercent(0.1)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.55, KeyTime.FromPercent(0.45)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
            });
            fade.Completed += (_, _) => _fx.Children.Remove(ring);
            ring.BeginAnimation(OpacityProperty, fade);
        }
    }

    /// <summary>EVA：中心绽放的双翼纺锤光束 + 细微十字闪光。</summary>
    private void WingBeams()
    {
        LaunchWingBlade(-32, 620, 0);
        LaunchWingBlade(32 - 180, 620, 0);
        LaunchWingBlade(-18, 460, 0.08);
        LaunchWingBlade(18 - 180, 460, 0.08);

        var core = BuildSparkleStar(130, Colors.White, isEye: false);
        core.Opacity = 0;
        ApplyCenter(core);
        Canvas.SetLeft(core, StageWidth / 2 - 65);
        Canvas.SetTop(core, StageHeight / 2 - 65);
        var scale = new ScaleTransform(0.3, 0.3);
        core.RenderTransform = scale;
        _fx.Children.Add(core);

        var pop = new DoubleAnimation(0.3, 1.8, TimeSpan.FromSeconds(0.55))
        { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, Clone(pop));
        var fade = Keys(0.75, 0, f =>
        {
            f.KeyFrames.Add(new LinearDoubleKeyFrame(0.95, KeyTime.FromPercent(0.15)));
            f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
        });
        fade.Completed += (_, _) => _fx.Children.Remove(core);
        core.BeginAnimation(OpacityProperty, fade);
    }

    private void LaunchWingBlade(double angleDeg, double length, double delay)
    {
        var blade = new Canvas { Width = length, Height = 26, Opacity = 0, IsHitTestVisible = false };
        blade.Children.Add(new Path
        {
            Width = length,
            Height = 26,
            Data = SlashGeometry,
            Stretch = Stretch.Fill,
            Fill = FrozenBrush(Color.FromArgb(0x48, 0xE0, 0xF2, 0xFE))
        });
        blade.Children.Add(new Path
        {
            Width = length,
            Height = 7,
            Data = SlashGeometry,
            Stretch = Stretch.Fill,
            Fill = FrozenBrush(Color.FromArgb(0xF0, 0xFF, 0xFF, 0xFF)),
            RenderTransform = new TranslateTransform(0, 9.5)
        });

        Canvas.SetLeft(blade, StageWidth / 2);
        Canvas.SetTop(blade, StageHeight / 2 - 13);
        var scale = new ScaleTransform(0.05, 1, 0, 13);
        var rot = new RotateTransform(angleDeg, 0, 13);
        blade.RenderTransform = new TransformGroup { Children = { scale, rot } };
        _fx.Children.Add(blade);

        scale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(0.05, 1.0, TimeSpan.FromSeconds(0.24))
            { BeginTime = TimeSpan.FromSeconds(delay), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });

        var fade = Keys(0.95, delay, f =>
        {
            f.KeyFrames.Add(new LinearDoubleKeyFrame(0.9, KeyTime.FromPercent(0.14)));
            f.KeyFrames.Add(new LinearDoubleKeyFrame(0.55, KeyTime.FromPercent(0.5)));
            f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
        });
        fade.Completed += (_, _) => _fx.Children.Remove(blade);
        blade.BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>Butter-Fly：曲线双翅光蝶错峰飞过，沿轨迹微倾并飘落细碎光点。</summary>
    private void Butterflies()
    {
        var start = Now;
        var list = new List<(Canvas Body, ScaleTransform L, ScaleTransform R, RotateTransform Tilt, TranslateTransform Move,
            double Delay, double Duration, double BaseY, double Amp, double Freq, double Phase, double FlapFreq)>();

        var wingBrush = FrozenLinearGradient(Color.FromArgb(0xEE, 0xFF, 0xFF, 0xFF), Color.FromArgb(0xC8, 0x7D, 0xD3, 0xFC), 1);
        var wingStroke = FrozenBrush(Color.FromArgb(0xD0, 0xE0, 0xF2, 0xFE));

        for (var i = 0; i < 5; i++)
        {
            var body = new Canvas { Width = 48, Height = 48, Opacity = 0, IsHitTestVisible = false };
            var ls = new ScaleTransform(1, 1, 24, 24);
            var rs = new ScaleTransform(1, 1, 24, 24);

            body.Children.Add(new Path
            {
                Data = ButterflyLeftWing,
                Fill = wingBrush,
                Stroke = wingStroke,
                StrokeThickness = 0.8,
                RenderTransform = ls
            });
            body.Children.Add(new Path
            {
                Data = ButterflyRightWing,
                Fill = wingBrush,
                Stroke = wingStroke,
                StrokeThickness = 0.8,
                RenderTransform = rs
            });
            body.Children.Add(new Line
            {
                X1 = 24, Y1 = 15, X2 = 24, Y2 = 34,
                Stroke = WhiteSolid,
                StrokeThickness = 1.6,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            });

            var s = 0.72 + _random.NextDouble() * 0.45;
            var tilt = new RotateTransform(0, 24, 24);
            var move = new TranslateTransform(-100, 0);
            body.RenderTransform = new TransformGroup
            {
                Children = { new ScaleTransform(s, s, 24, 24), tilt, move }
            };
            _fx.Children.Add(body);

            list.Add((body, ls, rs, tilt, move,
                Delay: i * 0.24 + _random.NextDouble() * 0.14,
                Duration: 2.3 + _random.NextDouble() * 0.7,
                BaseY: 160 + i * 125 + (_random.NextDouble() - 0.5) * 60,
                Amp: 36 + _random.NextDouble() * 28,
                Freq: 1.6 + _random.NextDouble() * 0.8,
                Phase: _random.NextDouble() * Math.PI * 2,
                FlapFreq: 8.5 + _random.NextDouble() * 3.0));
        }

        var nextSpark = start + 0.15;
        _tickers.Add(new Ticker
        {
            Until = start + 4.1,
            Step = (now, _) =>
            {
                var emit = now >= nextSpark;
                if (emit) nextSpark = now + 0.12;

                foreach (var b in list)
                {
                    var t = now - start - b.Delay;
                    if (t < 0 || t > b.Duration)
                    {
                        b.Body.Opacity = 0;
                        continue;
                    }

                    var p = t / b.Duration;
                    var x = -70 + p * (StageWidth + 150);
                    var y = b.BaseY + Math.Sin(t * b.Freq + b.Phase) * b.Amp;
                    var dy = Math.Cos(t * b.Freq + b.Phase) * b.Amp * b.Freq;
                    var dx = (StageWidth + 150) / b.Duration;

                    b.Move.X = x;
                    b.Move.Y = y;
                    b.Tilt.Angle = Math.Atan2(dy, dx) * 180 / Math.PI + 24;

                    var flap = 0.16 + 0.84 * Math.Abs(Math.Cos(t * b.FlapFreq + b.Phase));
                    b.L.ScaleX = flap;
                    b.R.ScaleX = flap;

                    b.Body.Opacity = p < 0.1 ? p / 0.1 : (p > 0.88 ? (1 - p) / 0.12 : 0.92);

                    if (emit && _random.NextDouble() < 0.45)
                        SpawnTinyTrailSquare(x + 18, y + 24);
                }
            },
            Done = () =>
            {
                foreach (var b in list) _fx.Children.Remove(b.Body);
            }
        });
    }

    private void SpawnTinyTrailSquare(double x, double y)
    {
        var sq = new Rectangle
        {
            Width = 3.2,
            Height = 3.2,
            Fill = FrozenBrush(_random.Next(2) == 0 ? Mist : Firefly),
            Opacity = 0.75,
            IsHitTestVisible = false
        };
        Canvas.SetLeft(sq, x);
        Canvas.SetTop(sq, y);
        var move = new TranslateTransform();
        sq.RenderTransform = move;
        _fx.Children.Add(sq);

        move.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(-(18 + _random.NextDouble() * 24), TimeSpan.FromSeconds(0.65)));
        Fade(sq, 0.75, 0, 0.65, 0, true);
    }

    /// <summary>Butter-Fly：实心与空心数码方块混合高速升腾。</summary>
    private void PixelRise()
    {
        for (var i = 0; i < 28; i++)
        {
            var w = 3.2 + _random.NextDouble() * 4.5;
            var hollow = i % 4 == 0;
            var tint = i % 3 == 0 ? Firefly : (i % 2 == 0 ? Ice : Mist);
            var shape = new Rectangle
            {
                Width = w,
                Height = w,
                Fill = hollow ? null : FrozenBrush(tint),
                Stroke = hollow ? FrozenBrush(tint) : null,
                StrokeThickness = hollow ? 1.2 : 0,
                Opacity = 0.9,
                IsHitTestVisible = false
            };

            Canvas.SetLeft(shape, 140 + _random.NextDouble() * (StageWidth - 280));
            Canvas.SetTop(shape, 280 + _random.NextDouble() * 460);
            var move = new TranslateTransform();
            shape.RenderTransform = move;
            _fx.Children.Add(shape);

            var life = 1.0 + _random.NextDouble() * 0.65;
            var delay = _random.NextDouble() * 0.25;
            move.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(-(260 + _random.NextDouble() * 300), TimeSpan.FromSeconds(life))
                { BeginTime = TimeSpan.FromSeconds(delay), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            move.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation((_random.NextDouble() - 0.5) * 90, TimeSpan.FromSeconds(life))
                { BeginTime = TimeSpan.FromSeconds(delay) });
            Fade(shape, 0.9, 0, life * 0.45, delay + life * 0.55, true);
        }
    }

    /// <summary>超电磁炮：金属质感硬币高速翻转上抛，顶点触发电磁闪环。</summary>
    private void CoinToss()
    {
        var body = new Canvas { Width = 46, Height = 46, IsHitTestVisible = false };
        var coinBrush = new RadialGradientBrush
        {
            GradientOrigin = new Point(0.35, 0.3),
            GradientStops =
            {
                new GradientStop(Color.FromRgb(0xFE, 0xF3, 0xC7), 0),
                new GradientStop(Gold, 0.55),
                new GradientStop(Color.FromRgb(0xD9, 0x77, 0x06), 1)
            }
        };
        coinBrush.Freeze();

        body.Children.Add(new Ellipse
        {
            Width = 46,
            Height = 46,
            Fill = coinBrush,
            Stroke = FrozenBrush(Color.FromRgb(0xFE, 0xF0, 0x8A)),
            StrokeThickness = 1.4
        });
        var inner = new Ellipse
        {
            Width = 32,
            Height = 32,
            Stroke = FrozenBrush(Color.FromArgb(0xB0, 0xB4, 0x53, 0x09)),
            StrokeThickness = 1.6
        };
        Canvas.SetLeft(inner, 7);
        Canvas.SetTop(inner, 7);
        body.Children.Add(inner);

        var sheen = new Line
        {
            X1 = 12, Y1 = 12, X2 = 34, Y2 = 34,
            Stroke = FrozenBrush(Color.FromArgb(0x90, 0xFF, 0xFF, 0xFF)),
            StrokeThickness = 2.2,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        };
        body.Children.Add(sheen);

        var flip = new ScaleTransform(1, 1, 23, 23);
        var move = new TranslateTransform(StageWidth / 2 - 23, 830);
        body.RenderTransform = new TransformGroup { Children = { flip, move } };
        _fx.Children.Add(body);

        var start = Now;
        var apexFlashed = false;
        _tickers.Add(new Ticker
        {
            Until = start + 1.45,
            Step = (now, _) =>
            {
                var t = now - start;
                var y = 830 - 690 * t + 420 * t * t;
                move.Y = y;
                flip.ScaleY = Math.Max(0.08, Math.Abs(Math.Cos(t * 12)));
                body.Opacity = t > 1.15 ? Math.Max(0, 1 - (t - 1.15) / 0.3) : 1;

                if (!apexFlashed && t >= 0.80)
                {
                    apexFlashed = true;
                    LaunchCoinApexFlash(StageWidth / 2, y + 23);
                }
            },
            Done = () => _fx.Children.Remove(body)
        });
    }

    private void LaunchCoinApexFlash(double x, double y)
    {
        var star = BuildSparkleStar(76, Ice, isEye: false);
        star.Opacity = 0;
        ApplyCenter(star);
        Canvas.SetLeft(star, x - 38);
        Canvas.SetTop(star, y - 38);
        var scale = new ScaleTransform(0.2, 0.2);
        star.RenderTransform = scale;
        _fx.Children.Add(star);

        var grow = new DoubleAnimation(0.2, 1.35, TimeSpan.FromSeconds(0.28))
        { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, Clone(grow));

        var fade = Keys(0.36, 0, f =>
        {
            f.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromPercent(0.18)));
            f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
        });
        fade.Completed += (_, _) => _fx.Children.Remove(star);
        star.BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>超电磁炮：三层发光主电弧 + 侧向分支闪电 + 飞溅电火花。</summary>
    private void Lightning()
    {
        var group = new Canvas { Width = StageWidth, Height = StageHeight, Opacity = 0, IsHitTestVisible = false };
        var mainPoints = new PointCollection();
        var y = 260 + _random.NextDouble() * 320;
        var x = 40.0;
        mainPoints.Add(new Point(x, y));

        const int segs = 16;
        for (var i = 0; i < segs; i++)
        {
            x += (StageWidth - 80.0) / segs;
            y = Math.Clamp(y + (_random.NextDouble() - 0.5) * 115, 120, StageHeight - 120);
            mainPoints.Add(new Point(x, y));
        }
        mainPoints.Freeze();

        AddLayeredBolt(group, mainPoints, outerW: 14, midW: 4.8, coreW: 1.8);

        // 3 条侧向分叉电弧
        for (var b = 0; b < 3; b++)
        {
            var anchor = mainPoints[3 + b * 4 + _random.Next(2)];
            var dirY = b % 2 == 0 ? -1 : 1;
            var branch = new PointCollection { anchor };
            var bx = anchor.X;
            var by = anchor.Y;
            for (var s = 0; s < 4; s++)
            {
                bx += 34 + _random.NextDouble() * 44;
                by += dirY * (24 + _random.NextDouble() * 34);
                branch.Add(new Point(bx, by));
            }
            branch.Freeze();
            AddLayeredBolt(group, branch, outerW: 7, midW: 2.6, coreW: 1.0);
        }

        _fx.Children.Add(group);
        var flicker = Keys(0.42, 0, f =>
        {
            f.KeyFrames.Add(new LinearDoubleKeyFrame(1.0, KeyTime.FromPercent(0.10)));
            f.KeyFrames.Add(new LinearDoubleKeyFrame(0.22, KeyTime.FromPercent(0.28)));
            f.KeyFrames.Add(new LinearDoubleKeyFrame(0.95, KeyTime.FromPercent(0.46)));
            f.KeyFrames.Add(new LinearDoubleKeyFrame(0.18, KeyTime.FromPercent(0.68)));
            f.KeyFrames.Add(new LinearDoubleKeyFrame(0.65, KeyTime.FromPercent(0.80)));
            f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
        });
        flicker.Completed += (_, _) => _fx.Children.Remove(group);
        group.BeginAnimation(OpacityProperty, flicker);

        for (var i = 0; i < 18; i++)
        {
            var p = mainPoints[_random.Next(1, mainPoints.Count - 1)];
            LaunchSparkStreak(p.X, p.Y, _random.NextDouble() * Math.PI * 2, 160 + _random.NextDouble() * 200,
                0.38 + _random.NextDouble() * 0.22, i % 3 == 0 ? Colors.White : Ice, 14);
        }
    }

    private static void AddLayeredBolt(Canvas owner, PointCollection points, double outerW, double midW, double coreW)
    {
        owner.Children.Add(new Polyline
        {
            Points = points,
            Stroke = FrozenBrush(Color.FromArgb(0x42, ElectricBlue.R, ElectricBlue.G, ElectricBlue.B)),
            StrokeThickness = outerW,
            StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        });
        owner.Children.Add(new Polyline
        {
            Points = points,
            Stroke = FrozenBrush(Color.FromArgb(0xC8, Ice.R, Ice.G, Ice.B)),
            StrokeThickness = midW,
            StrokeLineJoin = PenLineJoin.Round
        });
        owner.Children.Add(new Polyline
        {
            Points = points,
            Stroke = WhiteSolid,
            StrokeThickness = coreW,
            StrokeLineJoin = PenLineJoin.Round
        });
    }

    /// <summary>God knows...：三根带暖金光晕的吉他弦错峰拨动颤振。</summary>
    private void GuitarStrings()
    {
        var start = Now;
        var items = new List<(Path Glow, Path Core, double Y, double Freq, double Phase)>();
        var glowBrush = FrozenBrush(Color.FromArgb(0x55, Gold.R, Gold.G, Gold.B));
        var coreBrush = FrozenBrush(Color.FromArgb(0xEC, 0xFF, 0xFB, 0xEB));

        for (var i = 0; i < 3; i++)
        {
            var glow = new Path { Stroke = glowBrush, StrokeThickness = 5.5, IsHitTestVisible = false };
            var core = new Path { Stroke = coreBrush, StrokeThickness = 1.3, IsHitTestVisible = false };
            _fx.Children.Add(glow);
            _fx.Children.Add(core);
            items.Add((glow, core, 540 + i * 64, 42 + i * 11, i * 1.1));
        }

        _tickers.Add(new Ticker
        {
            Until = start + 0.78,
            Step = (now, _) =>
            {
                var t = now - start;
                var fade = Math.Max(0, 1 - t / 0.78);
                foreach (var item in items)
                {
                    var amp = 11 * Math.Exp(-t * 5.2);
                    var geo = BuildStringGeometry(item.Y, amp, t, item.Freq, item.Phase);
                    item.Glow.Data = geo;
                    item.Core.Data = geo;
                    item.Glow.Opacity = 0.65 * fade;
                    item.Core.Opacity = 0.85 * fade;
                }
            },
            Done = () =>
            {
                foreach (var item in items)
                {
                    _fx.Children.Remove(item.Glow);
                    _fx.Children.Remove(item.Core);
                }
            }
        });
    }

    private static Geometry BuildStringGeometry(double baseY, double amp, double t, double freq, double phase)
    {
        const double halfSpan = 340;
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(new Point(StageWidth / 2 - halfSpan, baseY), false, false);
            for (var x = -halfSpan + 16; x <= halfSpan; x += 16)
            {
                var envelope = Math.Cos(x / halfSpan * (Math.PI / 2));
                var y = baseY + Math.Sin(t * freq + phase) * amp * envelope * envelope;
                ctx.LineTo(new Point(StageWidth / 2 + x, y), true, true);
            }
        }
        geo.Freeze();
        return geo;
    }

    /// <summary>God knows...：舞台两侧向中心交错喷射暖金抛物线火花拖尾。</summary>
    private void CrossSparks()
    {
        for (var i = 0; i < 36; i++)
        {
            var fromLeft = i % 2 == 0;
            var startX = fromLeft ? -10 : StageWidth + 10;
            var startY = 300 + _random.NextDouble() * 380;
            var angle = fromLeft
                ? -0.42 + _random.NextDouble() * 0.34
                : Math.PI + 0.08 + _random.NextDouble() * 0.34;
            var speed = 640 + _random.NextDouble() * 440;
            var life = 0.8 + _random.NextDouble() * 0.45;
            var tint = i % 3 == 0 ? Firefly : (i % 2 == 0 ? Gold : AtOrange);
            LaunchSparkStreak(startX, startY, angle, speed, life, tint, 22, gravity: 420);
        }
    }

    /// <summary>secret base：轻柔摇曳飘落的白色勿忘我小花。</summary>
    private void WhiteBlossoms()
    {
        for (var i = 0; i < 20; i++)
        {
            var size = 13 + _random.NextDouble() * 10;
            var flower = new Image
            {
                Source = WhiteBlossomImage,
                Width = size,
                Height = size,
                Opacity = 0,
                IsHitTestVisible = false
            };
            ApplyCenter(flower);
            Canvas.SetLeft(flower, 80 + _random.NextDouble() * (StageWidth - 160));
            Canvas.SetTop(flower, -35 - _random.NextDouble() * 120);

            var scale = new ScaleTransform(1, 1);
            var rotate = new RotateTransform(_random.NextDouble() * 360);
            var move = new TranslateTransform();
            flower.RenderTransform = new TransformGroup { Children = { scale, rotate, move } };
            _fx.Children.Add(flower);

            var life = 4.4 + _random.NextDouble() * 1.8;
            move.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(StageHeight + 120, TimeSpan.FromSeconds(life)));
            move.BeginAnimation(TranslateTransform.XProperty, Keys(life, 0, f =>
            {
                var dir = i % 2 == 0 ? 1 : -1;
                f.KeyFrames.Add(new EasingDoubleKeyFrame(dir * 26, KeyTime.FromPercent(0.25), new SineEase()));
                f.KeyFrames.Add(new EasingDoubleKeyFrame(-dir * 24, KeyTime.FromPercent(0.55), new SineEase()));
                f.KeyFrames.Add(new EasingDoubleKeyFrame(dir * 18, KeyTime.FromPercent(0.85), new SineEase()));
                f.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromPercent(1)));
            }));
            rotate.BeginAnimation(RotateTransform.AngleProperty,
                new DoubleAnimation(rotate.Angle + (i % 2 == 0 ? 180 : -180), TimeSpan.FromSeconds(life)));
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, 0.35, TimeSpan.FromSeconds(0.9))
            {
                AutoReverse = true,
                RepeatBehavior = new RepeatBehavior(TimeSpan.FromSeconds(life))
            });

            var fade = Keys(life, 0, f =>
            {
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.85, KeyTime.FromPercent(0.08)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.8, KeyTime.FromPercent(0.78)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
            });
            fade.Completed += (_, _) => _fx.Children.Remove(flower);
            flower.BeginAnimation(OpacityProperty, fade);
        }
    }

    /// <summary>secret base：悬垂火球 + 噼啪放射的金色细针火星（线香花火）。</summary>
    private void SenkoHanabi()
    {
        const double cx = StageWidth * 0.5;
        const double cy = 585;

        var wire = new Line
        {
            X1 = cx, Y1 = cy - 95, X2 = cx, Y2 = cy,
            Stroke = FrozenBrush(Color.FromArgb(0x55, 0xFF, 0xED, 0xD5)),
            StrokeThickness = 1.1,
            Opacity = 0,
            IsHitTestVisible = false
        };
        var ember = new Ellipse
        {
            Width = 18,
            Height = 18,
            Fill = FrozenRadialGlow(AtOrange, centerWhite: true),
            Opacity = 0,
            IsHitTestVisible = false
        };
        Canvas.SetLeft(ember, cx - 9);
        Canvas.SetTop(ember, cy - 9);
        _fx.Children.Add(wire);
        _fx.Children.Add(ember);

        var start = Now;
        var nextWave = start + 0.08;
        var waveCount = 0;

        _tickers.Add(new Ticker
        {
            Until = start + 1.85,
            Step = (now, _) =>
            {
                var t = now - start;
                var alpha = t < 0.15 ? t / 0.15 : (t > 1.45 ? Math.Max(0, 1 - (t - 1.45) / 0.4) : 1);
                wire.Opacity = alpha * 0.6;
                ember.Opacity = alpha * (0.78 + 0.22 * Math.Sin(t * 28));

                if (now >= nextWave && waveCount < 5)
                {
                    waveCount++;
                    nextWave = now + 0.24 + _random.NextDouble() * 0.12;
                    for (var i = 0; i < 8; i++)
                    {
                        var angle = _random.NextDouble() * Math.PI * 2;
                        var speed = 90 + _random.NextDouble() * 140;
                        var tint = i % 3 == 0 ? Firefly : AtOrange;
                        LaunchSparkStreak(cx, cy, angle, speed, 0.36 + _random.NextDouble() * 0.2, tint, 16, gravity: 240);
                    }
                }
            },
            Done = () =>
            {
                _fx.Children.Remove(wire);
                _fx.Children.Remove(ember);
            }
        });
    }

    /// <summary>スパークル：沿倾角斜划的青紫彗星，中段分裂为两道真正分叉飞行的流光并拖散星尘。</summary>
    private void MeteorSplit()
    {
        var start = Now;
        var mainBrush = FrozenMeteorGradient(Color.FromRgb(0x67, 0xE8, 0xF9), Color.FromRgb(0xC4, 0xB5, 0xFD));
        var upperBrush = FrozenMeteorGradient(Color.FromRgb(0x7D, 0xD3, 0xFC), Colors.White);
        var lowerBrush = FrozenMeteorGradient(Color.FromRgb(0xF9, 0xA8, 0xD4), Color.FromRgb(0xC4, 0xB5, 0xFD));

        const double startX = 120;
        const double startY = 90;
        const double splitX = 760;
        const double splitY = 365;
        var baseAngle = Math.Atan2(splitY - startY, splitX - startX);
        var baseDeg = baseAngle * 180 / Math.PI;

        var main = BuildComet(230, 5.5, mainBrush, Ice);
        var mainMove = new TranslateTransform(startX, startY);
        main.RenderTransform = new TransformGroup { Children = { new RotateTransform(baseDeg, 230, 12), mainMove } };
        _fx.Children.Add(main);

        Canvas? upper = null;
        Canvas? lower = null;
        TranslateTransform? upperMove = null;
        TranslateTransform? lowerMove = null;
        var splitAt = -1.0;
        var nextDust = start + 0.05;

        var upperAngle = baseAngle - 0.16;
        var lowerAngle = baseAngle + 0.20;

        _tickers.Add(new Ticker
        {
            Until = start + 1.55,
            Step = (now, _) =>
            {
                var t = now - start;
                if (t <= 0.65)
                {
                    var p = t / 0.65;
                    var x = startX + (splitX - startX) * p;
                    var y = startY + (splitY - startY) * p;
                    mainMove.X = x - 230;
                    mainMove.Y = y - 12;
                    main.Opacity = p < 0.12 ? p / 0.12 : 1;

                    if (now >= nextDust)
                    {
                        nextDust = now + 0.045;
                        SpawnCometDust(x, y, Ice);
                    }
                }
                else
                {
                    if (splitAt < 0)
                    {
                        splitAt = now;
                        main.Opacity = 0;
                        LaunchCoinApexFlash(splitX, splitY);

                        upper = BuildComet(175, 4.0, upperBrush, Ice);
                        upperMove = new TranslateTransform(splitX - 175, splitY - 12);
                        upper.RenderTransform = new TransformGroup
                        {
                            Children = { new RotateTransform(upperAngle * 180 / Math.PI, 175, 12), upperMove }
                        };
                        _fx.Children.Add(upper);

                        lower = BuildComet(165, 3.8, lowerBrush, SakuraPale);
                        lowerMove = new TranslateTransform(splitX - 165, splitY - 12);
                        lower.RenderTransform = new TransformGroup
                        {
                            Children = { new RotateTransform(lowerAngle * 180 / Math.PI, 165, 12), lowerMove }
                        };
                        _fx.Children.Add(lower);
                    }

                    var st = now - splitAt;
                    var dist = st * 780;
                    var fade = Math.Max(0, 1 - st / 0.82);

                    var ux = splitX + Math.Cos(upperAngle) * dist;
                    var uy = splitY + Math.Sin(upperAngle) * dist;
                    upperMove!.X = ux - 175;
                    upperMove.Y = uy - 12;
                    upper!.Opacity = fade;

                    var lx = splitX + Math.Cos(lowerAngle) * (dist * 0.92);
                    var ly = splitY + Math.Sin(lowerAngle) * (dist * 0.92);
                    lowerMove!.X = lx - 165;
                    lowerMove.Y = ly - 12;
                    lower!.Opacity = fade;

                    if (now >= nextDust && fade > 0.2)
                    {
                        nextDust = now + 0.06;
                        SpawnCometDust(ux, uy, Ice);
                        SpawnCometDust(lx, ly, SakuraPale);
                    }
                }
            },
            Done = () =>
            {
                _fx.Children.Remove(main);
                if (upper is not null) _fx.Children.Remove(upper);
                if (lower is not null) _fx.Children.Remove(lower);
            }
        });
    }

    private static Canvas BuildComet(double tailLen, double thickness, Brush tailBrush, Color headTint)
    {
        var comet = new Canvas { Width = tailLen + 12, Height = 24, IsHitTestVisible = false };
        comet.Children.Add(new Path
        {
            Width = tailLen,
            Height = thickness * 2.2,
            Data = FreezeGeometry("M 0,0.5 L 1,0 L 1,1 Z"),
            Stretch = Stretch.Fill,
            Fill = tailBrush,
            RenderTransform = new TranslateTransform(0, 12 - thickness * 1.1)
        });
        var head = new Ellipse
        {
            Width = 16,
            Height = 16,
            Fill = FrozenRadialGlow(headTint, centerWhite: true)
        };
        Canvas.SetLeft(head, tailLen - 8);
        Canvas.SetTop(head, 4);
        comet.Children.Add(head);
        return comet;
    }

    private void SpawnCometDust(double x, double y, Color tint)
    {
        var dot = new Ellipse
        {
            Width = 3.2,
            Height = 3.2,
            Fill = FrozenBrush(tint),
            Opacity = 0.8,
            IsHitTestVisible = false
        };
        Canvas.SetLeft(dot, x + (_random.NextDouble() - 0.5) * 8);
        Canvas.SetTop(dot, y + (_random.NextDouble() - 0.5) * 8);
        _fx.Children.Add(dot);
        Fade(dot, 0.8, 0, 0.55, 0, true);
    }

    /// <summary>スパークル：双层渐变朱红丝线（结/红绳）横穿波动。</summary>
    private void RedThread()
    {
        var start = Now;
        var glowBrush = FrozenHorizontalFade(Color.FromArgb(0x52, 0xEF, 0x44, 0x44));
        var coreBrush = FrozenHorizontalFade(Color.FromArgb(0xE6, 0xDC, 0x26, 0x26));

        var glow = new Path { Stroke = glowBrush, StrokeThickness = 5.0, IsHitTestVisible = false };
        var core = new Path { Stroke = coreBrush, StrokeThickness = 1.5, IsHitTestVisible = false };
        _fx.Children.Add(glow);
        _fx.Children.Add(core);

        _tickers.Add(new Ticker
        {
            Until = start + 2.0,
            Step = (now, _) =>
            {
                var t = now - start;
                var geo = BuildRopeGeometry(t);
                glow.Data = geo;
                core.Data = geo;
                var alpha = t < 0.25 ? t / 0.25 : (t > 1.55 ? Math.Max(0, 1 - (t - 1.55) / 0.45) : 1);
                glow.Opacity = alpha;
                core.Opacity = alpha;
            },
            Done = () =>
            {
                _fx.Children.Remove(glow);
                _fx.Children.Remove(core);
            }
        });
    }

    private static Geometry BuildRopeGeometry(double t)
    {
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(new Point(0, 450 + Math.Sin(t * 3.2) * 26), false, false);
            for (var x = 18; x <= StageWidth; x += 18)
            {
                var y = 450 + Math.Sin(x * 0.0085 + t * 3.2) * 26 + Math.Sin(x * 0.019 - t * 2.1) * 9;
                ctx.LineTo(new Point(x, y), true, true);
            }
        }
        geo.Freeze();
        return geo;
    }

    /// <summary>光るなら：5 条柔光彩虹弧从左向右依次扫绘展开。</summary>
    private void RainbowArcs()
    {
        var colors = new[]
        {
            Color.FromRgb(0xF8, 0x71, 0x71),
            Color.FromRgb(0xFB, 0xBF, 0x24),
            Color.FromRgb(0xA3, 0xE6, 0x35),
            Color.FromRgb(0x38, 0xBD, 0xF8),
            Color.FromRgb(0xA7, 0x8B, 0xFA)
        };

        for (var i = 0; i < 5; i++)
        {
            var radius = 610 - i * 24;
            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                ctx.BeginFigure(new Point(StageWidth / 2 - radius, 720), false, false);
                ctx.ArcTo(new Point(StageWidth / 2 + radius, 720), new Size(radius, radius),
                    0, false, SweepDirection.Clockwise, true, true);
            }
            geo.Freeze();

            const double thickness = 2.0;
            var dashUnits = Math.PI * radius / thickness + 4;
            var arc = new Path
            {
                Data = geo,
                Stroke = FrozenBrush(colors[i]),
                StrokeThickness = thickness,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeDashArray = new DoubleCollection { dashUnits, dashUnits },
                StrokeDashOffset = dashUnits,
                Opacity = 0,
                IsHitTestVisible = false
            };
            _fx.Children.Add(arc);

            var delay = i * 0.08;
            arc.BeginAnimation(Shape.StrokeDashOffsetProperty,
                new DoubleAnimation(dashUnits, 0, TimeSpan.FromSeconds(1.05))
                {
                    BeginTime = TimeSpan.FromSeconds(delay),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                });

            var fade = Keys(2.5, delay, f =>
            {
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.46, KeyTime.FromPercent(0.14)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.42, KeyTime.FromPercent(0.66)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
            });
            fade.Completed += (_, _) => _fx.Children.Remove(arc);
            arc.BeginAnimation(OpacityProperty, fade);
        }
    }

    /// <summary>光るなら：曲边星芒闪烁 + 缺口樱花瓣斜向掠起。</summary>
    private void StarField()
    {
        for (var i = 0; i < 28; i++)
        {
            var size = 12 + _random.NextDouble() * 18;
            var tint = i % 3 == 0 ? NaraTints[i % NaraTints.Length] : Colors.White;
            var star = BuildSparkleStar(size, tint, isEye: false);
            star.Opacity = 0;
            ApplyCenter(star);
            Canvas.SetLeft(star, 60 + _random.NextDouble() * (StageWidth - 120));
            Canvas.SetTop(star, 40 + _random.NextDouble() * (StageHeight - 200));
            var scale = new ScaleTransform(0.4, 0.4);
            star.RenderTransform = scale;
            _fx.Children.Add(star);

            var delay = _random.NextDouble() * 0.65;
            var pop = new DoubleAnimation(0.4, 1.15, TimeSpan.FromSeconds(0.45))
            { BeginTime = TimeSpan.FromSeconds(delay), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, Clone(pop));

            var fade = Keys(1.65, delay, f =>
            {
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.92, KeyTime.FromPercent(0.12)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.28, KeyTime.FromPercent(0.32)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.75, KeyTime.FromPercent(0.50)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
            });
            fade.Completed += (_, _) => _fx.Children.Remove(star);
            star.BeginAnimation(OpacityProperty, fade);
        }

        for (var i = 0; i < 24; i++)
        {
            var w = 9 + _random.NextDouble() * 6;
            var petal = new Path
            {
                Width = w,
                Height = w * 1.28,
                Data = PetalGeometry,
                Stretch = Stretch.Fill,
                Fill = FrozenLinearGradient(SakuraPale, i % 2 == 0 ? Color.FromRgb(0xF9, 0xA8, 0xD4) : Rose, 0.9),
                Opacity = 0.78,
                IsHitTestVisible = false
            };
            ApplyCenter(petal);
            Canvas.SetLeft(petal, 160 + _random.NextDouble() * (StageWidth - 360));
            Canvas.SetTop(petal, 480 + _random.NextDouble() * 380);

            var scale = new ScaleTransform(1, 1);
            var rotate = new RotateTransform(_random.NextDouble() * 360);
            var move = new TranslateTransform();
            petal.RenderTransform = new TransformGroup { Children = { scale, rotate, move } };
            _fx.Children.Add(petal);

            var life = 1.6 + _random.NextDouble() * 0.8;
            move.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(320 + _random.NextDouble() * 400, TimeSpan.FromSeconds(life))
                { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            move.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(-(120 + _random.NextDouble() * 280), TimeSpan.FromSeconds(life)));
            rotate.BeginAnimation(RotateTransform.AngleProperty,
                new DoubleAnimation(rotate.Angle + 240, TimeSpan.FromSeconds(life)));
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, 0.25, TimeSpan.FromSeconds(0.45))
            {
                AutoReverse = true,
                RepeatBehavior = new RepeatBehavior(TimeSpan.FromSeconds(life))
            });
            Fade(petal, 0.78, 0, life * 0.4, life * 0.6, true);
        }
    }

    /// <summary>Bad Apple!!：高对比黑白双阴阳玉环绕细轨公转。</summary>
    private void OrbitRings()
    {
        var start = Now;
        var guide = new Ellipse
        {
            Width = 216,
            Height = 216,
            Stroke = FrozenBrush(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF)),
            StrokeThickness = 1.0,
            IsHitTestVisible = false
        };
        Canvas.SetLeft(guide, StageWidth / 2 - 108);
        Canvas.SetTop(guide, StageHeight / 2 - 108);
        _fx.Children.Add(guide);

        var whiteOrb = BuildYinYangOrb(isWhite: true);
        var blackOrb = BuildYinYangOrb(isWhite: false);
        _fx.Children.Add(whiteOrb);
        _fx.Children.Add(blackOrb);

        _tickers.Add(new Ticker
        {
            Until = start + 1.6,
            Step = (now, _) =>
            {
                var t = now - start;
                var p = Math.Min(1, t / 1.6);
                var angle = p * Math.PI * 3.2;
                var radius = 108 * (0.7 + 0.3 * Math.Sin(p * Math.PI));
                var alpha = p < 0.12 ? p / 0.12 : (p > 0.74 ? Math.Max(0, (1 - p) / 0.26) : 1);

                Canvas.SetLeft(whiteOrb, StageWidth / 2 - 34 + Math.Cos(angle) * radius);
                Canvas.SetTop(whiteOrb, StageHeight / 2 - 34 + Math.Sin(angle) * radius);
                Canvas.SetLeft(blackOrb, StageWidth / 2 - 34 + Math.Cos(angle + Math.PI) * radius);
                Canvas.SetTop(blackOrb, StageHeight / 2 - 34 + Math.Sin(angle + Math.PI) * radius);

                guide.Opacity = alpha * 0.7;
                whiteOrb.Opacity = alpha;
                blackOrb.Opacity = alpha;
            },
            Done = () =>
            {
                _fx.Children.Remove(guide);
                _fx.Children.Remove(whiteOrb);
                _fx.Children.Remove(blackOrb);
            }
        });
    }

    private static Canvas BuildYinYangOrb(bool isWhite)
    {
        var orb = new Canvas { Width = 68, Height = 68, IsHitTestVisible = false };
        orb.Children.Add(new Ellipse
        {
            Width = 68,
            Height = 68,
            Fill = isWhite ? WhiteSolid : BlackSolid,
            Stroke = isWhite ? BlackSolid : WhiteSolid,
            StrokeThickness = 2.0
        });
        var dot = new Ellipse
        {
            Width = 16,
            Height = 16,
            Fill = isWhite ? BlackSolid : WhiteSolid
        };
        Canvas.SetLeft(dot, 26);
        Canvas.SetTop(dot, 26);
        orb.Children.Add(dot);
        return orb;
    }

    /// <summary>Bad Apple!!：不规则锐边黑白多边形碎片向四周爆裂。</summary>
    private void Shards()
    {
        for (var i = 0; i < 32; i++)
        {
            var w = 8 + _random.NextDouble() * 14;
            var h = 8 + _random.NextDouble() * 16;
            var isBlack = i % 2 == 0;
            var shard = new Path
            {
                Width = w,
                Height = h,
                Data = ShardGeometries[i % ShardGeometries.Length],
                Stretch = Stretch.Fill,
                Fill = isBlack ? BlackSolid : WhiteSolid,
                Stroke = isBlack ? WhiteSolid : BlackSolid,
                StrokeThickness = 1.1,
                Opacity = 0.94,
                IsHitTestVisible = false
            };

            ApplyCenter(shard);
            Canvas.SetLeft(shard, StageWidth / 2 - w / 2 + (_random.NextDouble() - 0.5) * 28);
            Canvas.SetTop(shard, StageHeight / 2 - h / 2 + (_random.NextDouble() - 0.5) * 28);

            var scale = new ScaleTransform(1, 1);
            var rotate = new RotateTransform(_random.NextDouble() * 360);
            var move = new TranslateTransform();
            shard.RenderTransform = new TransformGroup { Children = { scale, rotate, move } };
            _fx.Children.Add(shard);

            var angle = _random.NextDouble() * Math.PI * 2;
            var speed = 260 + _random.NextDouble() * 380;
            var life = 0.85 + _random.NextDouble() * 0.45;

            move.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(Math.Cos(angle) * speed * life, TimeSpan.FromSeconds(life))
                { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            move.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(Math.Sin(angle) * speed * life + 70, TimeSpan.FromSeconds(life))
                { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } });
            rotate.BeginAnimation(RotateTransform.AngleProperty,
                new DoubleAnimation(rotate.Angle + (_random.NextDouble() - 0.5) * 540, TimeSpan.FromSeconds(life)));
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, 0.2, TimeSpan.FromSeconds(0.28))
            {
                AutoReverse = true,
                RepeatBehavior = new RepeatBehavior(TimeSpan.FromSeconds(life))
            });
            Fade(shard, 0.94, 0, life * 0.35, life * 0.65, true);
        }
    }

    /// <summary>千本桜：高流速绯红/淡粉缺口樱吹雪横扫。</summary>
    private void PetalSweep()
    {
        for (var i = 0; i < 38; i++)
        {
            var w = 10 + _random.NextDouble() * 9;
            var tint = i % 4 == 0 ? SakuraPale : (i % 2 == 0 ? Crimson : Rose);
            var petal = new Path
            {
                Width = w,
                Height = w * 1.28,
                Data = PetalGeometry,
                Stretch = Stretch.Fill,
                Fill = FrozenLinearGradient(SakuraPale, tint, 0.92),
                Opacity = 0.82,
                IsHitTestVisible = false
            };

            ApplyCenter(petal);
            Canvas.SetLeft(petal, StageWidth + 30 + _random.NextDouble() * 280);
            Canvas.SetTop(petal, -40 + _random.NextDouble() * (StageHeight - 40));

            var scale = new ScaleTransform(1, 1);
            var rotate = new RotateTransform(_random.NextDouble() * 360);
            var move = new TranslateTransform();
            petal.RenderTransform = new TransformGroup { Children = { scale, rotate, move } };
            _fx.Children.Add(petal);

            var life = 0.95 + _random.NextDouble() * 0.55;
            move.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(-(StageWidth + 460), TimeSpan.FromSeconds(life))
                { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn } });
            move.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(150 + _random.NextDouble() * 220, TimeSpan.FromSeconds(life)));
            rotate.BeginAnimation(RotateTransform.AngleProperty,
                new DoubleAnimation(rotate.Angle + 420, TimeSpan.FromSeconds(life)));
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, 0.2, TimeSpan.FromSeconds(0.24))
            {
                AutoReverse = true,
                RepeatBehavior = new RepeatBehavior(TimeSpan.FromSeconds(life))
            });
            Fade(petal, 0.82, 0, life * 0.3, life * 0.7, true);
        }
    }

    /// <summary>千本桜：3 道高速伸展的绯红/金色纺锤光斩。</summary>
    private void LaserSlashes()
    {
        for (var i = 0; i < 3; i++)
        {
            var length = 620 + _random.NextDouble() * 580;
            var x = 220 + _random.NextDouble() * (StageWidth - 440);
            var y = 160 + _random.NextDouble() * (StageHeight - 320);
            var angleDeg = -48 + _random.NextDouble() * 96;
            var tint = i % 2 == 0 ? Crimson : Gold;

            var slash = new Canvas { Width = length, Height = 18, Opacity = 0, IsHitTestVisible = false };
            slash.Children.Add(new Path
            {
                Width = length,
                Height = 18,
                Data = SlashGeometry,
                Stretch = Stretch.Fill,
                Fill = FrozenBrush(Color.FromArgb(0x64, tint.R, tint.G, tint.B))
            });
            slash.Children.Add(new Path
            {
                Width = length,
                Height = 5,
                Data = SlashGeometry,
                Stretch = Stretch.Fill,
                Fill = WhiteSolid,
                RenderTransform = new TranslateTransform(0, 6.5)
            });

            Canvas.SetLeft(slash, x - length / 2);
            Canvas.SetTop(slash, y - 9);
            var scale = new ScaleTransform(0.08, 1, length / 2, 9);
            var rot = new RotateTransform(angleDeg, length / 2, 9);
            slash.RenderTransform = new TransformGroup { Children = { scale, rot } };
            _fx.Children.Add(slash);

            var delay = i * 0.06;
            scale.BeginAnimation(ScaleTransform.ScaleXProperty,
                new DoubleAnimation(0.08, 1.15, TimeSpan.FromSeconds(0.14))
                { BeginTime = TimeSpan.FromSeconds(delay), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });

            var flash = Keys(0.28, delay, f =>
            {
                f.KeyFrames.Add(new LinearDoubleKeyFrame(1.0, KeyTime.FromPercent(0.15)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.85, KeyTime.FromPercent(0.55)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
            });
            flash.Completed += (_, _) => _fx.Children.Remove(slash);
            slash.BeginAnimation(OpacityProperty, flash);
        }
    }

    /// <summary>恋愛サーキュレーション：马卡龙空心爱心与尖角星从底部弹跳升起。</summary>
    private void MacaronPop()
    {
        for (var i = 0; i < 10; i++)
        {
            var size = 18 + _random.NextDouble() * 14;
            var tint = MacaronTints[i % MacaronTints.Length];
            var isHeart = i % 2 == 0;
            var shape = new Path
            {
                Width = size,
                Height = size,
                Data = isHeart ? HeartGeometry : Star4Geometry,
                Stretch = Stretch.Fill,
                Fill = FrozenBrush(Color.FromArgb(0x24, tint.R, tint.G, tint.B)),
                Stroke = FrozenBrush(tint),
                StrokeThickness = 1.6,
                Opacity = 0.88,
                IsHitTestVisible = false
            };

            ApplyCenter(shape);
            Canvas.SetLeft(shape, 160 + _random.NextDouble() * (StageWidth - 320));
            Canvas.SetTop(shape, StageHeight + 16);

            var scale = new ScaleTransform(0.3, 0.3);
            var move = new TranslateTransform();
            shape.RenderTransform = new TransformGroup { Children = { scale, move } };
            _fx.Children.Add(shape);

            var delay = i * 0.05;
            var life = 1.65 + _random.NextDouble() * 0.5;
            var pop = new DoubleAnimation(0.3, 1.0, TimeSpan.FromSeconds(0.38))
            {
                BeginTime = TimeSpan.FromSeconds(delay),
                EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.65 }
            };
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, Clone(pop));

            move.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(-(460 + _random.NextDouble() * 240), TimeSpan.FromSeconds(life))
                { BeginTime = TimeSpan.FromSeconds(delay), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            move.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation((_random.NextDouble() - 0.5) * 90, TimeSpan.FromSeconds(life))
                { BeginTime = TimeSpan.FromSeconds(delay) });
            Fade(shape, 0.88, 0, life * 0.35, delay + life * 0.65, true);
        }
    }

    /// <summary>unravel：四角蔓生带分支的玻璃裂纹 + 细长绯红彼岸花瓣与微烬上浮。</summary>
    private void CracksAndSpiderLily()
    {
        _freezeUntil = -1;

        var corners = new[]
        {
            new Point(0, 0), new Point(StageWidth, 0),
            new Point(0, StageHeight), new Point(StageWidth, StageHeight)
        };

        var crackGroup = new Canvas { Width = StageWidth, Height = StageHeight, Opacity = 0, IsHitTestVisible = false };
        var crackGlow = FrozenBrush(Color.FromArgb(0x40, 0xE2, 0xE8, 0xF0));
        var crackCore = FrozenBrush(Color.FromArgb(0xE8, 0xFF, 0xFF, 0xFF));

        foreach (var corner in corners)
        {
            var dirX = corner.X == 0 ? 1 : -1;
            var dirY = corner.Y == 0 ? 1 : -1;

            // 主裂纹
            var main = new PointCollection { corner };
            var px = corner.X;
            var py = corner.Y;
            for (var i = 1; i <= 6; i++)
            {
                px += dirX * (62 + _random.NextDouble() * 48);
                py += dirY * (34 + _random.NextDouble() * 34) + (_random.NextDouble() - 0.5) * 34;
                main.Add(new Point(px, py));

                // 中段长出 2 条斜向细分支
                if (i is 2 or 4)
                {
                    var branch = new PointCollection { new(px, py) };
                    var bx = px;
                    var by = py;
                    var bSign = i == 2 ? 1 : -1;
                    for (var s = 0; s < 3; s++)
                    {
                        bx += dirX * (32 + _random.NextDouble() * 32);
                        by += (dirY * 14 + bSign * 36) + (_random.NextDouble() - 0.5) * 18;
                        branch.Add(new Point(bx, by));
                    }
                    branch.Freeze();
                    crackGroup.Children.Add(new Polyline { Points = branch, Stroke = crackCore, StrokeThickness = 0.9 });
                }
            }
            main.Freeze();
            crackGroup.Children.Add(new Polyline { Points = main, Stroke = crackGlow, StrokeThickness = 4.0 });
            crackGroup.Children.Add(new Polyline { Points = main, Stroke = crackCore, StrokeThickness = 1.3 });
        }

        _fx.Children.Add(crackGroup);
        var crackFade = Keys(1.35, 0, f =>
        {
            f.KeyFrames.Add(new LinearDoubleKeyFrame(0.92, KeyTime.FromPercent(0.08)));
            f.KeyFrames.Add(new LinearDoubleKeyFrame(0.75, KeyTime.FromPercent(0.52)));
            f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
        });
        crackFade.Completed += (_, _) => _fx.Children.Remove(crackGroup);
        crackGroup.BeginAnimation(OpacityProperty, crackFade);

        // 细长彼岸花瓣上升
        for (var i = 0; i < 28; i++)
        {
            var w = 10 + _random.NextDouble() * 8;
            var petal = new Path
            {
                Width = w,
                Height = w * 2.1,
                Data = SpiderLilyPetalGeometry,
                Stretch = Stretch.Fill,
                Fill = FrozenLinearGradient(Crimson, SpiderCrimson, 0.92),
                Opacity = 0,
                IsHitTestVisible = false
            };

            ApplyCenter(petal);
            Canvas.SetLeft(petal, 100 + _random.NextDouble() * (StageWidth - 200));
            Canvas.SetTop(petal, StageHeight - 80 - _random.NextDouble() * 260);

            var scale = new ScaleTransform(1, 1);
            var rotate = new RotateTransform(_random.NextDouble() * 360);
            var move = new TranslateTransform();
            petal.RenderTransform = new TransformGroup { Children = { scale, rotate, move } };
            _fx.Children.Add(petal);

            var life = 1.4 + _random.NextDouble() * 0.7;
            move.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(-(280 + _random.NextDouble() * 340), TimeSpan.FromSeconds(life))
                { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } });
            move.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation((_random.NextDouble() - 0.5) * 240, TimeSpan.FromSeconds(life)));
            rotate.BeginAnimation(RotateTransform.AngleProperty,
                new DoubleAnimation(rotate.Angle + (_random.NextDouble() - 0.5) * 280, TimeSpan.FromSeconds(life)));
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, 0.25, TimeSpan.FromSeconds(0.4))
            {
                AutoReverse = true,
                RepeatBehavior = new RepeatBehavior(TimeSpan.FromSeconds(life))
            });

            var fade = Keys(life, 0, f =>
            {
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.88, KeyTime.FromPercent(0.18)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.82, KeyTime.FromPercent(0.64)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
            });
            fade.Completed += (_, _) => _fx.Children.Remove(petal);
            petal.BeginAnimation(OpacityProperty, fade);
        }
    }

    /// <summary>アイドル：错峰弹出的多层星瞳高光（彩晕外星 + 纯白内星）。</summary>
    private void StarEyePops()
    {
        for (var i = 0; i < 6; i++)
        {
            var size = 44 + _random.NextDouble() * 34;
            var tint = IdolTints[i % IdolTints.Length];
            var star = BuildSparkleStar(size, tint, isEye: true);
            star.Opacity = 0;
            ApplyCenter(star);
            Canvas.SetLeft(star, 180 + _random.NextDouble() * (StageWidth - 360));
            Canvas.SetTop(star, 140 + _random.NextDouble() * (StageHeight - 300));

            var scale = new ScaleTransform(0.1, 0.1);
            var rot = new RotateTransform((_random.NextDouble() - 0.5) * 24);
            star.RenderTransform = new TransformGroup { Children = { scale, rot } };
            _fx.Children.Add(star);

            var delay = i * 0.07;
            var pop = Keys(0.62, delay, f =>
            {
                f.KeyFrames.Add(new EasingDoubleKeyFrame(1.45, KeyTime.FromPercent(0.24),
                    new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.5 }));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.95, KeyTime.FromPercent(0.55)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.12, KeyTime.FromPercent(1)));
            });
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, CloneKeys(pop));

            var fade = Keys(0.62, delay, f =>
            {
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.96, KeyTime.FromPercent(0.14)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.9, KeyTime.FromPercent(0.55)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
            });
            fade.Completed += (_, _) => _fx.Children.Remove(star);
            star.BeginAnimation(OpacityProperty, fade);
        }
    }

    /// <summary>アイドル：带 3D 翻滚反光感的霓虹三色彩带下落。</summary>
    private void ConfettiFall()
    {
        for (var i = 0; i < 36; i++)
        {
            var w = 4.2 + _random.NextDouble() * 2.6;
            var ribbon = new Rectangle
            {
                Width = w,
                Height = w * 3.1,
                RadiusX = 1,
                RadiusY = 1,
                Fill = FrozenBrush(IdolTints[i % IdolTints.Length]),
                Opacity = 0.9,
                IsHitTestVisible = false
            };

            ApplyCenter(ribbon);
            Canvas.SetLeft(ribbon, 120 + _random.NextDouble() * (StageWidth - 240));
            Canvas.SetTop(ribbon, -40 - _random.NextDouble() * 180);

            var scale = new ScaleTransform(1, 1);
            var rotate = new RotateTransform(_random.NextDouble() * 360);
            var move = new TranslateTransform();
            ribbon.RenderTransform = new TransformGroup { Children = { scale, rotate, move } };
            _fx.Children.Add(ribbon);

            var life = 2.0 + _random.NextDouble() * 1.1;
            move.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(StageHeight + 140, TimeSpan.FromSeconds(life))
                { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn } });
            move.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation((_random.NextDouble() - 0.5) * 200, TimeSpan.FromSeconds(life)));
            rotate.BeginAnimation(RotateTransform.AngleProperty,
                new DoubleAnimation(rotate.Angle + (i % 2 == 0 ? 1 : -1) * (360 + _random.NextDouble() * 360), TimeSpan.FromSeconds(life)));
            scale.BeginAnimation(ScaleTransform.ScaleXProperty,
                new DoubleAnimation(1, -1, TimeSpan.FromSeconds(0.24 + _random.NextDouble() * 0.16))
                {
                    AutoReverse = true,
                    RepeatBehavior = new RepeatBehavior(TimeSpan.FromSeconds(life))
                });
            Fade(ribbon, 0.9, 0, life * 0.35, life * 0.65, true);
        }
    }

    /// <summary>Railgun 常驻边缘电弧：确保朝画布内侧放电，带双层电光。</summary>
    private void LaunchEdgeArc()
    {
        var edge = _random.Next(4); // 0=上, 1=下, 2=左, 3=右
        double x, y, dx, dy;
        switch (edge)
        {
            case 0:
                x = 120 + _random.NextDouble() * (StageWidth - 240);
                y = 0;
                dx = (_random.NextDouble() - 0.5) * 40;
                dy = 28 + _random.NextDouble() * 24;
                break;
            case 1:
                x = 120 + _random.NextDouble() * (StageWidth - 240);
                y = StageHeight;
                dx = (_random.NextDouble() - 0.5) * 40;
                dy = -(28 + _random.NextDouble() * 24);
                break;
            case 2:
                x = 0;
                y = 100 + _random.NextDouble() * (StageHeight - 200);
                dx = 30 + _random.NextDouble() * 26;
                dy = (_random.NextDouble() - 0.5) * 40;
                break;
            default:
                x = StageWidth;
                y = 100 + _random.NextDouble() * (StageHeight - 200);
                dx = -(30 + _random.NextDouble() * 26);
                dy = (_random.NextDouble() - 0.5) * 40;
                break;
        }

        var points = new PointCollection { new(x, y) };
        for (var i = 0; i < 4; i++)
        {
            x += dx + (_random.NextDouble() - 0.5) * 28;
            y += dy + (_random.NextDouble() - 0.5) * 28;
            points.Add(new Point(x, y));
        }
        points.Freeze();

        var group = new Canvas { Width = StageWidth, Height = StageHeight, Opacity = 0, IsHitTestVisible = false };
        AddLayeredBolt(group, points, outerW: 6.5, midW: 2.2, coreW: 0.9);
        _fx.Children.Add(group);

        var fade = Keys(0.22, 0, f =>
        {
            f.KeyFrames.Add(new LinearDoubleKeyFrame(0.95, KeyTime.FromPercent(0.18)));
            f.KeyFrames.Add(new LinearDoubleKeyFrame(0.25, KeyTime.FromPercent(0.5)));
            f.KeyFrames.Add(new LinearDoubleKeyFrame(0.75, KeyTime.FromPercent(0.72)));
            f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
        });
        fade.Completed += (_, _) => _fx.Children.Remove(group);
        group.BeginAnimation(OpacityProperty, fade);
    }

    // ---------------------------------------------------------------- 通用绘制与动画工具

    private double Now => _clock.Elapsed.TotalSeconds;

    private void OnRendering(object? sender, EventArgs e)
    {
        if (!_mounted || !IsVisible) return;

        var now = Now;
        var dt = Math.Min(0.05, now - _lastTick);
        if (dt <= 0) return;
        _lastTick = now;

        if (now >= _freezeUntil) UpdateMotes(now, dt);
        RunTickers(now, dt);

        if (_song == Song.Railgun && now >= _freezeUntil && now >= _nextArcAt)
        {
            _nextArcAt = now + 1.8 + _random.NextDouble() * 2.4;
            LaunchEdgeArc();
        }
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

    /// <summary>带方向拖尾的线状火花，适合闪电溅射、摇滚火花与线香花火。</summary>
    private void LaunchSparkStreak(double x, double y, double angleRad, double speed, double life,
        Color tint, double length, double gravity = 0)
    {
        var streak = new Line
        {
            X1 = -length,
            Y1 = 0,
            X2 = 0,
            Y2 = 0,
            Stroke = FrozenLinearGradient(Color.FromArgb(0, tint.R, tint.G, tint.B), tint, 1, horizontal: true),
            StrokeThickness = 2.0,
            StrokeEndLineCap = PenLineCap.Round,
            IsHitTestVisible = false
        };

        var rot = new RotateTransform(angleRad * 180 / Math.PI);
        var move = new TranslateTransform(x, y);
        streak.RenderTransform = new TransformGroup { Children = { rot, move } };
        _fx.Children.Add(streak);

        var start = Now;
        var vx = Math.Cos(angleRad) * speed;
        var vy = Math.Sin(angleRad) * speed;

        _tickers.Add(new Ticker
        {
            Until = start + life,
            Step = (now, dt) =>
            {
                var p = (now - start) / life;
                vy += gravity * dt;
                vx *= 1 - 1.6 * dt;
                move.X += vx * dt;
                move.Y += vy * dt;
                rot.Angle = Math.Atan2(vy, vx) * 180 / Math.PI;
                streak.Opacity = Math.Max(0, 1 - p * p);
            },
            Done = () => _fx.Children.Remove(streak)
        });
    }

    private static Canvas BuildAtFieldVisual(double size, Color tint, double strokeThickness, bool withInnerRing)
    {
        var canvas = new Canvas { Width = size, Height = size, IsHitTestVisible = false };
        canvas.Children.Add(new Path
        {
            Width = size,
            Height = size,
            Data = OctagonGeometry,
            Stretch = Stretch.Fill,
            Stroke = FrozenBrush(Color.FromArgb(0x44, tint.R, tint.G, tint.B)),
            StrokeThickness = strokeThickness * 3.8
        });
        canvas.Children.Add(new Path
        {
            Width = size,
            Height = size,
            Data = OctagonGeometry,
            Stretch = Stretch.Fill,
            Stroke = FrozenBrush(tint),
            StrokeThickness = strokeThickness
        });

        if (withInnerRing)
        {
            var innerSize = size * 0.72;
            var offset = (size - innerSize) / 2;
            var inner = new Path
            {
                Width = innerSize,
                Height = innerSize,
                Data = OctagonGeometry,
                Stretch = Stretch.Fill,
                Stroke = FrozenBrush(Color.FromArgb(0x88, Gold.R, Gold.G, Gold.B)),
                StrokeThickness = Math.Max(0.9, strokeThickness * 0.55)
            };
            Canvas.SetLeft(inner, offset);
            Canvas.SetTop(inner, offset);
            canvas.Children.Add(inner);
        }

        return canvas;
    }

    private static Canvas BuildSparkleStar(double size, Color tint, bool isEye)
    {
        var canvas = new Canvas { Width = size, Height = size, IsHitTestVisible = false };
        var glow = new Ellipse
        {
            Width = size,
            Height = size,
            Fill = FrozenRadialGlow(tint, centerWhite: false, peakAlpha: isEye ? (byte)0x88 : (byte)0x55)
        };
        canvas.Children.Add(glow);

        canvas.Children.Add(new Path
        {
            Width = size,
            Height = size,
            Data = isEye ? StarEyeGeometry : Star4Geometry,
            Stretch = Stretch.Fill,
            Fill = FrozenBrush(tint)
        });

        var innerSize = size * (isEye ? 0.58 : 0.48);
        var offset = (size - innerSize) / 2;
        var core = new Path
        {
            Width = innerSize,
            Height = innerSize,
            Data = Star4Geometry,
            Stretch = Stretch.Fill,
            Fill = WhiteSolid
        };
        Canvas.SetLeft(core, offset);
        Canvas.SetTop(core, offset);
        canvas.Children.Add(core);
        return canvas;
    }

    private static ImageSource BuildWhiteBlossomImage()
    {
        var group = new DrawingGroup();
        using (var dc = group.Open())
        {
            var petalBrush = FrozenRadialGlow(Colors.White, centerWhite: true, peakAlpha: 0xF5);
            for (var i = 0; i < 5; i++)
            {
                var angle = i * Math.PI * 2 / 5 - Math.PI / 2;
                var cx = 12 + Math.Cos(angle) * 5.2;
                var cy = 12 + Math.Sin(angle) * 5.2;
                dc.DrawEllipse(petalBrush, null, new Point(cx, cy), 4.4, 4.4);
            }

            dc.DrawEllipse(FrozenBrush(Color.FromArgb(0xD0, 0xE0, 0xF2, 0xFE)), null, new Point(12, 12), 2.4, 2.4);
            dc.DrawEllipse(FrozenBrush(Firefly), null, new Point(12, 12), 1.3, 1.3);
        }
        group.Freeze();
        var image = new DrawingImage(group);
        image.Freeze();
        return image;
    }

    private void Fade(FrameworkElement element, double from, double to, double seconds, double delay, bool remove)
    {
        var anim = new DoubleAnimation(from, to, TimeSpan.FromSeconds(seconds))
        {
            BeginTime = TimeSpan.FromSeconds(delay)
        };
        if (remove) anim.Completed += (_, _) => _fx.Children.Remove(element);
        element.BeginAnimation(OpacityProperty, anim);
    }

    private static DoubleAnimation Clone(DoubleAnimation source) => new()
    {
        From = source.From,
        To = source.To,
        Duration = source.Duration,
        BeginTime = source.BeginTime,
        EasingFunction = source.EasingFunction
    };

    private static DoubleAnimationUsingKeyFrames CloneKeys(DoubleAnimationUsingKeyFrames source)
    {
        var copy = new DoubleAnimationUsingKeyFrames { Duration = source.Duration, BeginTime = source.BeginTime };
        foreach (DoubleKeyFrame frame in source.KeyFrames)
        {
            if (frame is EasingDoubleKeyFrame easing)
                copy.KeyFrames.Add(new EasingDoubleKeyFrame(easing.Value, frame.KeyTime, easing.EasingFunction));
            else
                copy.KeyFrames.Add(new LinearDoubleKeyFrame(frame.Value, frame.KeyTime));
        }
        return copy;
    }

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

    private static Geometry FreezeGeometry(string pathData)
    {
        var geo = Geometry.Parse(pathData);
        if (geo.CanFreeze) geo.Freeze();
        return geo;
    }

    private static Geometry BuildRegularPolygonGeometry(int sides)
    {
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            for (var i = 0; i < sides; i++)
            {
                var angle = Math.PI * 2 * i / sides - Math.PI / 2;
                var pt = new Point(0.5 + 0.48 * Math.Cos(angle), 0.5 + 0.48 * Math.Sin(angle));
                if (i == 0) ctx.BeginFigure(pt, true, true);
                else ctx.LineTo(pt, true, false);
            }
        }
        geo.Freeze();
        return geo;
    }

    private static SolidColorBrush FrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static LinearGradientBrush FrozenLinearGradient(Color start, Color end, double opacity, bool horizontal = false)
    {
        var brush = new LinearGradientBrush(start, end,
            horizontal ? new Point(0, 0.5) : new Point(0.5, 0),
            horizontal ? new Point(1, 0.5) : new Point(0.5, 1))
        {
            Opacity = opacity
        };
        brush.Freeze();
        return brush;
    }

    private static LinearGradientBrush FrozenHorizontalFade(Color color)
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

    private static LinearGradientBrush FrozenMeteorGradient(Color tail, Color head)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0.5),
            EndPoint = new Point(1, 0.5),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0, tail.R, tail.G, tail.B), 0),
                new GradientStop(Color.FromArgb(0xAA, tail.R, tail.G, tail.B), 0.55),
                new GradientStop(Color.FromArgb(0xF5, head.R, head.G, head.B), 0.92),
                new GradientStop(Colors.White, 1)
            }
        };
        brush.Freeze();
        return brush;
    }

    private static RadialGradientBrush FrozenRadialGlow(Color tint, bool centerWhite, byte peakAlpha = 0xEE)
    {
        var center = centerWhite
            ? Color.FromArgb(peakAlpha, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(peakAlpha, tint.R, tint.G, tint.B);

        var brush = new RadialGradientBrush
        {
            GradientStops =
            {
                new GradientStop(center, 0),
                new GradientStop(Color.FromArgb((byte)(peakAlpha * 0.45), tint.R, tint.G, tint.B), 0.42),
                new GradientStop(Color.FromArgb(0, tint.R, tint.G, tint.B), 1)
            }
        };
        brush.Freeze();
        return brush;
    }

    private static void ApplyCenter(FrameworkElement element) => element.RenderTransformOrigin = new Point(0.5, 0.5);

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