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

    private enum Song { None, Eva, Butterfly, Railgun, GodKnows, SecretBase, Sparkle, HikaruNara, BadApple, Senbon, Renai, Unravel, Idol, MySong, CrowSong, YaniNeko, Yakeochinai, AlkaTale, Asterlore, Senren }

    private enum Kind { Dot, Ring, Square, Diamond, Star4, Petal, AtField, Glow, EdgeDot, Heart, Feather }

    private enum Motion { Rise, Fall, Float, Still, Diagonal, Sakura, Counter, Ascend }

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
    private static readonly Color AshDust = Color.FromRgb(0xD6, 0xD3, 0xD1);
    private static readonly Color Silver = Color.FromRgb(0xE7, 0xE5, 0xE4);
    private static readonly Color CrowBody = Color.FromRgb(0x17, 0x15, 0x1F);
    private static readonly Color CrowBlack = Color.FromRgb(0x0B, 0x0A, 0x10);
    private static readonly Color CrowRim = Color.FromRgb(0xE0, 0xF2, 0xFE);
    private static readonly Color CrowPurple = Color.FromRgb(0x8B, 0x7C, 0xC9);
    private static readonly Color HopeWarm = Color.FromRgb(0xFF, 0xF3, 0xD6);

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

    private static readonly Geometry SeamGeometry = FreezeGeometry(
        "M 0.5,0 Q 0.94,0.5 0.5,1 Q 0.06,0.5 0.5,0 Z");

    private static readonly Geometry TearGeometry = FreezeGeometry(
        "M 0.50,0.02 C 0.56,0.22 0.88,0.56 0.86,0.74 C 0.84,0.90 0.69,0.98 0.50,0.98 C 0.31,0.98 0.16,0.90 0.14,0.74 C 0.12,0.56 0.44,0.22 0.50,0.02 Z");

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
    private static readonly ImageSource CrowColdFeather = BuildFeatherImage(Color.FromRgb(0x1E, 0x24, 0x3D), CrowRim, 0xAA);
    private static readonly ImageSource CrowPurpleFeather = BuildFeatherImage(Color.FromRgb(0x2E, 0x25, 0x48), CrowPurple, 0x9C);
    private static readonly ImageSource CrowBlackFeather = BuildFeatherImage(Color.FromRgb(0x16, 0x1A, 0x2E), CrowRim, 0xC4);
    private static readonly ImageSource WhiteSkyFeather = BuildFeatherImage(Color.FromRgb(0xE0, 0xF2, 0xFE), Ice, 0xCC, light: true);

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
        public double VanishBorn;
        public double VanishLife;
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
        if (e.PropertyName is "EffectTitle" or "LyricText" or "IsPlaying")
            Refresh();
    }

    private (string Title, string Lyric, bool Playing) ReadState() => DataContext switch
    {
        ViewModels.ShowViewModel viewModel => (viewModel.EffectTitle, viewModel.LyricText, viewModel.IsPlaying),
        StageSnapshot snapshot => (snapshot.EffectTitle, snapshot.LyricText, snapshot.IsPlaying),
        _ => (string.Empty, string.Empty, false)
    };

    private void Refresh()
    {
        var (title, lyric, playing) = ReadState();
        var song = playing ? SongOf(title) : Song.None;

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

    private static Song SongOf(string rawTitle)
    {
        var title = Normalize(rawTitle);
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
        if (title.Contains("crowsong", StringComparison.Ordinal)) return Song.CrowSong;
        if (title.Contains("なんもねえ", StringComparison.Ordinal)) return Song.YaniNeko;
        if (title.Contains("灼け落ちない翼", StringComparison.Ordinal) ||
            title.Contains("燃烧未落的羽翼", StringComparison.Ordinal)) return Song.Yakeochinai;
        if (title.Contains("アルカテイル", StringComparison.Ordinal) ||
            title.Contains("alkatale", StringComparison.Ordinal)) return Song.AlkaTale;
        if (title.Contains("アスタロア", StringComparison.Ordinal) ||
            title.Contains("asterlore", StringComparison.Ordinal)) return Song.Asterlore;
        if (title.Contains("恋ひ恋う縁", StringComparison.Ordinal) ||
            title.Contains("恋ひ恋ふ縁", StringComparison.Ordinal) ||
            title.Contains("以恋结缘", StringComparison.Ordinal)) return Song.Senren;
        if (IsMySong(rawTitle, title)) return Song.MySong;
        return Song.None;
    }

    /// <summary>
    /// My Song 只认整首同名或带版本后缀的写法，别把 "My Song Your Song" 这类杂曲捞进来。
    /// Normalize 会吃掉括号和连字符，所以后缀判定走只去空白的原文。
    /// </summary>
    internal static bool IsMySongTitle(string rawTitle) => IsMySong(rawTitle, Normalize(rawTitle));

    private static bool IsMySong(string rawTitle, string normalized)
    {
        if (normalized == "mysong") return true;

        var head = Compact(rawTitle);
        return head.StartsWith("mysong(", StringComparison.Ordinal)
            || head.StartsWith("mysong-", StringComparison.Ordinal);
    }

    private static string Compact(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;

        var buffer = new char[text.Length];
        var length = 0;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c)) continue;
            buffer[length++] = c switch
            {
                '（' => '(',
                '）' => ')',
                '－' or '–' or '—' => '-',
                _ => char.ToLowerInvariant(c)
            };
        }

        return new string(buffer, 0, length);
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

            case Song.MySong:
                for (var i = 0; i < 16; i++)
                {
                    var w = 3.0 + _random.NextDouble() * 3.4;
                    AddMote(i % 3 == 0 ? Kind.Glow : Kind.Dot, w, w, i % 3 == 0 ? Silver : AshDust, 0.38,
                        (_random.NextDouble() - 0.5) * 4, -(3.5 + _random.NextDouble() * 6),
                        Motion.Float, 0, 1.1 + _random.NextDouble() * 0.9, 10, 0.3);
                }
                break;

            case Song.CrowSong:
                for (var i = 0; i < 10; i++)
                {
                    var depth = 0.72 + _random.NextDouble() * 0.56;
                    var w = 18 * depth;
                    AddMote(Kind.Feather, w, w * 1.78, Colors.White, 0.58 + 0.16 * depth,
                        (_random.NextDouble() - 0.5) * 10, 6 + _random.NextDouble() * 10,
                        Motion.Float, (_random.NextDouble() - 0.5) * 20, 0.45, 16, 0.32,
                        flutterSpeed: 1.0 + _random.NextDouble() * 0.9);
                }
                break;

            case Song.YaniNeko:
                for (var i = 0; i < 9; i++)
                {
                    var w = 18 + _random.NextDouble() * 20;
                    AddMote(Kind.Ring, w, w, Silver, 0.22,
                        (_random.NextDouble() - 0.5) * 7, -(6 + _random.NextDouble() * 9),
                        Motion.Rise, (_random.NextDouble() - 0.5) * 12, 0.7, 16, 0.38, pulse: 0.12);
                }
                for (var i = 0; i < 6; i++)
                {
                    var w = 3.5 + _random.NextDouble() * 2.5;
                    AddMote(Kind.Glow, w, w, AtOrange, 0.58,
                        (_random.NextDouble() - 0.5) * 5, -(3 + _random.NextDouble() * 5),
                        Motion.Float, 0, 2.2, 8, 0.4);
                }
                break;

            case Song.Yakeochinai:
                for (var i = 0; i < 14; i++)
                {
                    var isStar = i % 3 == 0;
                    var w = isStar ? 7 + _random.NextDouble() * 6 : 3 + _random.NextDouble() * 4;
                    var tint = i % 4 == 0 ? Firefly : (i % 2 == 0 ? Ice : Mist);
                    AddMote(isStar ? Kind.Star4 : Kind.Glow, w, w, tint, isStar ? 0.72 : 0.45,
                        (_random.NextDouble() - 0.5) * 5, -(2 + _random.NextDouble() * 5),
                        Motion.Float, isStar ? (_random.NextDouble() - 0.5) * 18 : 0,
                        1.4 + _random.NextDouble() * 1.1, 10, 0.28);
                }
                break;

            case Song.AlkaTale:
                for (var i = 0; i < 14; i++)
                {
                    var w = 4 + _random.NextDouble() * 7;
                    var tint = i % 3 == 0 ? Firefly : (i % 2 == 0 ? ElectricBlue : Mist);
                    AddMote(Kind.Glow, w, w, tint, 0.42,
                        (_random.NextDouble() - 0.5) * 6, -(3 + _random.NextDouble() * 6),
                        Motion.Float, 0, 1.3 + _random.NextDouble(), 14, 0.34);
                }
                break;

            case Song.Asterlore:
                for (var i = 0; i < 15; i++)
                {
                    var isStar = i % 4 == 0;
                    var w = isStar ? 7 + _random.NextDouble() * 5 : 3.2 + _random.NextDouble() * 4.8;
                    var tint = i % 3 == 0 ? Color.FromRgb(0xC4, 0xB5, 0xFD) : (i % 2 == 0 ? Color.FromRgb(0x3B, 0x82, 0xF6) : Ice);
                    AddMote(isStar ? Kind.Star4 : Kind.Glow, w, w, tint, isStar ? 0.72 : 0.46,
                        (_random.NextDouble() - 0.5) * 6, -(3 + _random.NextDouble() * 6),
                        Motion.Float, isStar ? (_random.NextDouble() - 0.5) * 20 : 0,
                        1.5 + _random.NextDouble(), 12, 0.32);
                }
                break;

            case Song.Senren:
                for (var i = 0; i < 10; i++)
                {
                    var w = 12 + _random.NextDouble() * 8;
                    var tint = i % 3 == 0 ? SakuraPale : (i % 2 == 0 ? Crimson : Rose);
                    AddMote(Kind.Petal, w, w * 1.28, tint, 0.64,
                        -(18 + _random.NextDouble() * 20), 14 + _random.NextDouble() * 18,
                        Motion.Sakura, (_random.NextDouble() - 0.5) * 55, 0, 14, 0.45);
                }
                for (var i = 0; i < 6; i++)
                {
                    var w = 3.5 + _random.NextDouble() * 3.5;
                    AddMote(Kind.Glow, w, w, Gold, 0.56,
                        (_random.NextDouble() - 0.5) * 6, -(4 + _random.NextDouble() * 6),
                        Motion.Float, 0, 1.8 + _random.NextDouble(), 10, 0.38);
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

        for (var i = _motes.Count - 1; i >= 0; i--)
        {
            var mote = _motes[i];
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

            // 消逝段：转金后缓缓上飘淡尽，到点摘掉，不再补位
            if (mote.Mode == Motion.Ascend)
            {
                if (now < mote.VanishBorn)
                {
                    mote.Visual.Opacity = 0;
                    continue;
                }

                var age = Math.Clamp((now - mote.VanishBorn) / mote.VanishLife, 0, 1);
                mote.Visual.Opacity = mote.Alpha * (1 - age * age);
                if (age >= 1)
                {
                    _ambient.Children.Remove(mote.Visual);
                    _motes.RemoveAt(i);
                }
                continue;
            }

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

            case Kind.Feather:
                // 深色羽身靠冷白/暗紫勾边在暗背景上显形，勾边色按序号轮换
                return new Image
                {
                    Width = w,
                    Height = h,
                    Source = _random.Next(2) == 0 ? CrowColdFeather : CrowPurpleFeather,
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

            case Song.MySong:
                if (text.Contains("落とした涙", StringComparison.Ordinal)) SilverTears();
                if (text.Contains("扉はある", StringComparison.Ordinal)) DoorSeam();
                if (text.Contains("出会えた奇跡", StringComparison.Ordinal)) MiracleVanish();
                break;

            case Song.CrowSong:
                if (text.Contains("星空が最高の舞台", StringComparison.Ordinal)) CrowStars();
                if (text.Contains("漆黒の羽", StringComparison.Ordinal)) BlackFeatherSweep();
                if (text.Contains("希望照らす光", StringComparison.Ordinal)) HopeSweep();
                break;

            case Song.YaniNeko:
                if (text.Contains("笑ったら殺すぞ", StringComparison.Ordinal)) YaniAngerPop();
                if (text.Contains("サンサンゼロワン", StringComparison.Ordinal) ||
                    text.Contains("ゼロワン", StringComparison.Ordinal)) YaniCallPop();
                if (text.Contains("終わってる", StringComparison.Ordinal) ||
                    text.Contains("ポンコツの森", StringComparison.Ordinal)) YaniSoulDrift();
                break;

            case Song.Yakeochinai:
                if (text.Contains("風が強く吹いたら", StringComparison.Ordinal)) CharlotteStarTrails();
                if (text.Contains("世界の果てさえ", StringComparison.Ordinal)) CharlotteMeteorShower();
                if (text.Contains("空が変わり果て", StringComparison.Ordinal) ||
                    text.Contains("明日への架け橋", StringComparison.Ordinal)) CharlotteWingBridge();
                break;

            case Song.AlkaTale:
                if (text.Contains("空を舞う羽", StringComparison.Ordinal)) AlkaWings();
                if (text.Contains("夏を刻む花火", StringComparison.Ordinal)) AlkaFireworks();
                if (text.Contains("夏の面影", StringComparison.Ordinal) ||
                    text.Contains("風が涙をさらった", StringComparison.Ordinal)) AlkaPaperPlane();
                break;

            case Song.Asterlore:
                if (text.Contains("青の果てへと羽ばたく", StringComparison.Ordinal)) AsterBlueButterflies();
                if (text.Contains("懐かしい海", StringComparison.Ordinal) ||
                    text.Contains("海に帰る", StringComparison.Ordinal) ||
                    text.Contains("懐かしい夏", StringComparison.Ordinal) ||
                    text.Contains("夏に還る", StringComparison.Ordinal)) AsterSeaShimmer();
                if (text.Contains("夏に迷う", StringComparison.Ordinal) ||
                    text.Contains("覚えているから", StringComparison.Ordinal)) AsterReflectionGlow();
                break;

            case Song.Senren:
                if (text.Contains("蝶と舞ひ", StringComparison.Ordinal) ||
                    text.Contains("蝶と舞い", StringComparison.Ordinal) ||
                    text.Contains("花ひとひら", StringComparison.Ordinal)) SenrenPetalsAndButterflies();
                if (text.Contains("刀となり", StringComparison.Ordinal) ||
                    text.Contains("祓いましょう", StringComparison.Ordinal)) SenrenBladeSlash();
                if (text.Contains("縁に選ばれた", StringComparison.Ordinal) ||
                    text.Contains("袂触合う", StringComparison.Ordinal) ||
                    text.Contains("夜風に願ふ", StringComparison.Ordinal) ||
                    text.Contains("夜風に願う", StringComparison.Ordinal)) SenrenEnishiThread();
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

    /// <summary>My Song：7~8 滴真实水滴泪痕 + 银白拖尾光丝垂落，落点漾开双层水平水波涟漪环。</summary>
    private void SilverTears()
    {
        var count = 7 + _random.Next(2);
        var tearFill = Freeze(new LinearGradientBrush
        {
            StartPoint = new Point(0.5, 0),
            EndPoint = new Point(0.5, 1),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0x28, Silver.R, Silver.G, Silver.B), 0),
                new GradientStop(Color.FromArgb(0xB8, 0xF5, 0xF5, 0xF7), 0.55),
                new GradientStop(Color.FromArgb(0xFA, 0xFF, 0xFF, 0xFF), 1)
            }
        });
        var trailFill = FrozenLinearGradient(Color.FromArgb(0x00, Silver.R, Silver.G, Silver.B),
            Color.FromArgb(0xA0, 0xFF, 0xFF, 0xFF), 1);

        for (var i = 0; i < count; i++)
        {
            var w = 6.5 + _random.NextDouble() * 2.5;
            var h = 15 + _random.NextDouble() * 7;
            var x = 220 + _random.NextDouble() * (StageWidth - 440);
            var y = 100 + _random.NextDouble() * 210;
            var fall = 390 + _random.NextDouble() * 210;
            var life = 1.15 + _random.NextDouble() * 0.45;
            var delay = i * 0.13;

            var unit = new Canvas { Width = w, Height = h + 26, Opacity = 0, IsHitTestVisible = false };
            unit.Children.Add(new Rectangle
            {
                Width = 1.2,
                Height = 26,
                Fill = trailFill,
                IsHitTestVisible = false
            });
            Canvas.SetLeft(unit.Children[0], w / 2 - 0.6);

            var drop = new Path
            {
                Width = w,
                Height = h,
                Data = TearGeometry,
                Stretch = Stretch.Fill,
                Fill = tearFill,
                Stroke = Freeze(new SolidColorBrush(Color.FromArgb(0xAA, 0xFF, 0xFF, 0xFF))),
                StrokeThickness = 0.6,
                IsHitTestVisible = false
            };
            Canvas.SetTop(drop, 22);
            unit.Children.Add(drop);

            Canvas.SetLeft(unit, x - w / 2);
            Canvas.SetTop(unit, y - 22);
            var move = new TranslateTransform();
            var scale = new ScaleTransform(1, 1);
            unit.RenderTransformOrigin = new Point(0.5, 0.8);
            unit.RenderTransform = new TransformGroup { Children = { scale, move } };
            _fx.Children.Add(unit);

            move.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(0, fall, TimeSpan.FromSeconds(life))
                {
                    BeginTime = TimeSpan.FromSeconds(delay),
                    EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
                });
            scale.BeginAnimation(ScaleTransform.ScaleYProperty,
                new DoubleAnimation(0.95, 1.32, TimeSpan.FromSeconds(life))
                { BeginTime = TimeSpan.FromSeconds(delay) });

            var fade = Keys(life, delay, f =>
            {
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.9, KeyTime.FromPercent(0.16)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.75, KeyTime.FromPercent(0.76)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
            });
            fade.Completed += (_, _) => _fx.Children.Remove(unit);
            unit.BeginAnimation(OpacityProperty, fade);

            // 落点：柔和微晕 + 双层水平椭圆水波涟漪环
            var bloomDelay = delay + life * 0.88;
            var bloomSize = 54 + _random.NextDouble() * 28;
            var bloom = new Ellipse
            {
                Width = bloomSize,
                Height = bloomSize * 0.42,
                Opacity = 0,
                IsHitTestVisible = false,
                Fill = FrozenRadialGlow(Silver, centerWhite: true, peakAlpha: 0x64),
                RenderTransformOrigin = new Point(0.5, 0.5)
            };
            Canvas.SetLeft(bloom, x - bloomSize / 2);
            Canvas.SetTop(bloom, y + fall - bloomSize * 0.21);
            var bloomScale = new ScaleTransform(0.35, 0.35);
            bloom.RenderTransform = bloomScale;
            _fx.Children.Add(bloom);

            var grow = new DoubleAnimation(0.35, 1.45, TimeSpan.FromSeconds(0.75))
            {
                BeginTime = TimeSpan.FromSeconds(bloomDelay),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            bloomScale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
            bloomScale.BeginAnimation(ScaleTransform.ScaleYProperty, Clone(grow));
            var bloomFade = Keys(0.75, bloomDelay, f =>
            {
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.42, KeyTime.FromPercent(0.2)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
            });
            bloomFade.Completed += (_, _) => _fx.Children.Remove(bloom);
            bloom.BeginAnimation(OpacityProperty, bloomFade);

            for (var r = 0; r < 2; r++)
            {
                var ringW = 46 + r * 14 + _random.NextDouble() * 14;
                var ring = new Ellipse
                {
                    Width = ringW,
                    Height = ringW * 0.34,
                    Stroke = Freeze(new SolidColorBrush(Color.FromArgb(0xC8, 0xF5, 0xF5, 0xF7))),
                    StrokeThickness = r == 0 ? 1.0 : 0.7,
                    Opacity = 0,
                    IsHitTestVisible = false,
                    RenderTransformOrigin = new Point(0.5, 0.5)
                };
                Canvas.SetLeft(ring, x - ringW / 2);
                Canvas.SetTop(ring, y + fall - ringW * 0.17);
                var rScale = new ScaleTransform(0.2, 0.2);
                ring.RenderTransform = rScale;
                _fx.Children.Add(ring);

                var rDelay = bloomDelay + r * 0.12;
                var rLife = 0.82;
                var rGrow = new DoubleAnimation(0.2, 1.65, TimeSpan.FromSeconds(rLife))
                {
                    BeginTime = TimeSpan.FromSeconds(rDelay),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                rScale.BeginAnimation(ScaleTransform.ScaleXProperty, rGrow);
                rScale.BeginAnimation(ScaleTransform.ScaleYProperty, Clone(rGrow));
                var rFade = Keys(rLife, rDelay, f =>
                {
                    f.KeyFrames.Add(new LinearDoubleKeyFrame(0.52 - r * 0.14, KeyTime.FromPercent(0.18)));
                    f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
                });
                rFade.Completed += (_, _) => _fx.Children.Remove(ring);
                ring.BeginAnimation(OpacityProperty, rFade);
            }
        }
    }

    /// <summary>My Song：中上部细窄柔和光柱先淡入后向两侧展宽，边缘透出微斜光扇，再合拢淡出。</summary>
    private void DoorSeam()
    {
        const double seamW = 54;
        const double seamH = 340;
        var x = StageWidth / 2;
        var y = 84;

        var halo = new Ellipse
        {
            Width = 220,
            Height = seamH + 90,
            Opacity = 0,
            IsHitTestVisible = false,
            Fill = FrozenRadialGlow(HopeWarm, centerWhite: false, peakAlpha: 0x5A)
        };
        Canvas.SetLeft(halo, x - 110);
        Canvas.SetTop(halo, y - 45);
        _fx.Children.Add(halo);

        // 左右两道极淡微斜光扇，随光缝推开轻轻透出
        for (var side = -1; side <= 1; side += 2)
        {
            var ray = new Rectangle
            {
                Width = 90,
                Height = seamH + 40,
                Opacity = 0,
                IsHitTestVisible = false,
                Fill = Freeze(new LinearGradientBrush
                {
                    StartPoint = new Point(0.5, 0),
                    EndPoint = new Point(0.5, 1),
                    GradientStops =
                    {
                        new GradientStop(Color.FromArgb(0x00, HopeWarm.R, HopeWarm.G, HopeWarm.B), 0),
                        new GradientStop(Color.FromArgb(0xD0, HopeWarm.R, HopeWarm.G, HopeWarm.B), 0.35),
                        new GradientStop(Color.FromArgb(0x80, HopeWarm.R, HopeWarm.G, HopeWarm.B), 0.72),
                        new GradientStop(Color.FromArgb(0x00, HopeWarm.R, HopeWarm.G, HopeWarm.B), 1)
                    }
                }),
                RenderTransformOrigin = new Point(0.5, 0)
            };
            Canvas.SetLeft(ray, x - 45 + side * 14);
            Canvas.SetTop(ray, y);
            ray.RenderTransform = new RotateTransform(side * 10);
            _fx.Children.Add(ray);

            var rayFade = Keys(2.2, 0.35, f =>
            {
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.11, KeyTime.FromPercent(0.28)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.08, KeyTime.FromPercent(0.62)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
            });
            rayFade.Completed += (_, _) => _fx.Children.Remove(ray);
            ray.BeginAnimation(OpacityProperty, rayFade);
        }

        // 上下羽化 + 左右柔化的光柱，告别尖梭硬边
        var pillar = new Rectangle
        {
            Width = seamW,
            Height = seamH,
            Opacity = 0,
            IsHitTestVisible = false,
            Fill = Freeze(new LinearGradientBrush
            {
                StartPoint = new Point(0, 0.5),
                EndPoint = new Point(1, 0.5),
                GradientStops =
                {
                    new GradientStop(Color.FromArgb(0x00, HopeWarm.R, HopeWarm.G, HopeWarm.B), 0),
                    new GradientStop(Color.FromArgb(0x70, HopeWarm.R, HopeWarm.G, HopeWarm.B), 0.32),
                    new GradientStop(Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF), 0.5),
                    new GradientStop(Color.FromArgb(0x70, HopeWarm.R, HopeWarm.G, HopeWarm.B), 0.68),
                    new GradientStop(Color.FromArgb(0x00, HopeWarm.R, HopeWarm.G, HopeWarm.B), 1)
                }
            }),
            OpacityMask = Freeze(new LinearGradientBrush
            {
                StartPoint = new Point(0.5, 0),
                EndPoint = new Point(0.5, 1),
                GradientStops =
                {
                    new GradientStop(Color.FromArgb(0x00, 0, 0, 0), 0),
                    new GradientStop(Color.FromArgb(0xFF, 0, 0, 0), 0.22),
                    new GradientStop(Color.FromArgb(0xFF, 0, 0, 0), 0.78),
                    new GradientStop(Color.FromArgb(0x00, 0, 0, 0), 1)
                }
            }),
            RenderTransformOrigin = new Point(0.5, 0.5)
        };
        Canvas.SetLeft(pillar, x - seamW / 2);
        Canvas.SetTop(pillar, y);
        var widen = new ScaleTransform(0.24, 1);
        pillar.RenderTransform = widen;
        _fx.Children.Add(pillar);

        const double life = 2.4;
        var widthKeys = Keys(life, 0, f =>
        {
            f.KeyFrames.Add(new EasingDoubleKeyFrame(0.28, KeyTime.FromPercent(0.24)));
            f.KeyFrames.Add(new EasingDoubleKeyFrame(1.45, KeyTime.FromPercent(0.54),
                new CubicEase { EasingMode = EasingMode.EaseOut }));
            f.KeyFrames.Add(new EasingDoubleKeyFrame(0.65, KeyTime.FromPercent(1),
                new CubicEase { EasingMode = EasingMode.EaseIn }));
        });
        widen.BeginAnimation(ScaleTransform.ScaleXProperty, widthKeys);

        var seamFade = Keys(life, 0, f =>
        {
            f.KeyFrames.Add(new LinearDoubleKeyFrame(0.68, KeyTime.FromPercent(0.26)));
            f.KeyFrames.Add(new LinearDoubleKeyFrame(0.54, KeyTime.FromPercent(0.6)));
            f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
        });
        seamFade.Completed += (_, _) => _fx.Children.Remove(pillar);
        pillar.BeginAnimation(OpacityProperty, seamFade);

        var haloFade = Keys(life, 0, f =>
        {
            f.KeyFrames.Add(new LinearDoubleKeyFrame(0.2, KeyTime.FromPercent(0.32)));
            f.KeyFrames.Add(new LinearDoubleKeyFrame(0.14, KeyTime.FromPercent(0.62)));
            f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
        });
        haloFade.Completed += (_, _) => _fx.Children.Remove(halo);
        halo.BeginAnimation(OpacityProperty, haloFade);
    }

    /// <summary>My Song：满屏微尘转暖金并错峰补发 36 颗光斑与星芒，缓缓摇曳升腾直到完全消逝。</summary>
    private void MiracleVanish()
    {
        var now = Now;
        var gold = FrozenRadialGlow(Gold, centerWhite: true, peakAlpha: 0xF4);

        foreach (var mote in _motes)
        {
            if (mote.Visual is Shape shape)
            {
                shape.Fill = gold;
                shape.Stroke = null;
            }

            mote.Mode = Motion.Ascend;
            mote.Vx = (_random.NextDouble() - 0.5) * 12;
            mote.Vy = -(18 + _random.NextDouble() * 28);
            mote.Twinkle = 0;
            mote.SwayAmp = 18;
            mote.SwayFreq = 0.55;
            mote.Alpha = Math.Min(0.94, mote.Alpha + 0.44);
            mote.VanishBorn = now;
            mote.VanishLife = 4.2 + _random.NextDouble() * 1.4;
        }

        for (var i = 0; i < 36; i++)
        {
            var isStar = i % 5 == 0;
            var w = isStar ? 7 + _random.NextDouble() * 6 : 3.2 + _random.NextDouble() * 6.5;
            AddMote(isStar ? Kind.Star4 : Kind.Glow, w, w, i % 3 == 0 ? Firefly : Gold,
                isStar ? 0.8 : 0.66,
                (_random.NextDouble() - 0.5) * 16, -(22 + _random.NextDouble() * 34),
                Motion.Ascend, isStar ? (_random.NextDouble() - 0.5) * 28 : 0, 0, 20, 0.48);

            var spark = _motes[^1];
            spark.VanishBorn = now + i * 0.045;
            spark.VanishLife = 3.6 + _random.NextDouble() * 1.8;
        }
    }

    /// <summary>Crow Song：上半区 14~16 颗双层十字星芒 + 柔晕星核错峰双闪。</summary>
    private void CrowStars()
    {
        var count = 14 + _random.Next(3);
        for (var i = 0; i < count; i++)
        {
            var size = 10 + _random.NextDouble() * 11;
            var unit = new Canvas { Width = size * 2, Height = size * 2, Opacity = 0, IsHitTestVisible = false };

            var halo = new Ellipse
            {
                Width = size * 1.9,
                Height = size * 1.9,
                Fill = FrozenRadialGlow(CrowRim, centerWhite: true, peakAlpha: 0x70),
                IsHitTestVisible = false
            };
            Canvas.SetLeft(halo, size * 0.05);
            Canvas.SetTop(halo, size * 0.05);
            unit.Children.Add(halo);

            var sub = new Path
            {
                Width = size * 0.68,
                Height = size * 0.68,
                Data = Star4Geometry,
                Stretch = Stretch.Fill,
                Fill = Freeze(new SolidColorBrush(Color.FromArgb(0xB8, CrowRim.R, CrowRim.G, CrowRim.B))),
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = new RotateTransform(45),
                IsHitTestVisible = false
            };
            Canvas.SetLeft(sub, size - size * 0.34);
            Canvas.SetTop(sub, size - size * 0.34);
            unit.Children.Add(sub);

            var main = BuildSparkleStar(size, Colors.White, isEye: false);
            Canvas.SetLeft(main, size / 2);
            Canvas.SetTop(main, size / 2);
            unit.Children.Add(main);

            var x = 110 + _random.NextDouble() * (StageWidth - 220);
            var y = 36 + _random.NextDouble() * (StageHeight * 0.44);
            Canvas.SetLeft(unit, x - size);
            Canvas.SetTop(unit, y - size);

            var scale = new ScaleTransform(0.35, 0.35);
            var spin = new RotateTransform(_random.NextDouble() * 60);
            unit.RenderTransformOrigin = new Point(0.5, 0.5);
            unit.RenderTransform = new TransformGroup { Children = { scale, spin } };
            _fx.Children.Add(unit);

            var delay = i * 0.07;
            var life = 2.3 + _random.NextDouble() * 1.2;
            var pop = new DoubleAnimation(0.35, 1.05, TimeSpan.FromSeconds(life * 0.32))
            {
                BeginTime = TimeSpan.FromSeconds(delay),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, Clone(pop));
            spin.BeginAnimation(RotateTransform.AngleProperty,
                new DoubleAnimation(spin.Angle, spin.Angle + 36, TimeSpan.FromSeconds(life))
                { BeginTime = TimeSpan.FromSeconds(delay) });

            var fade = Keys(life, delay, f =>
            {
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.94, KeyTime.FromPercent(0.12)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.24, KeyTime.FromPercent(0.35)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.88, KeyTime.FromPercent(0.55)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.26, KeyTime.FromPercent(0.78)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
            });
            fade.Completed += (_, _) => _fx.Children.Remove(unit);
            unit.BeginAnimation(OpacityProperty, fade);
        }
    }

    /// <summary>Crow Song：14 片景深错落的真实乌鸦羽毛 + 3 条银紫气流弧线沿对角线高速掠过。</summary>
    private void BlackFeatherSweep()
    {
        var angleDeg = 28 + _random.NextDouble() * 10;
        var angle = angleDeg * Math.PI / 180;
        var cos = Math.Cos(angle);
        var sin = Math.Sin(angle);
        const double distance = 2460;

        for (var i = 0; i < 3; i++)
        {
            var streak = new Path
            {
                Width = 420 + i * 110,
                Height = 36,
                Data = SlashGeometry,
                Stretch = Stretch.Fill,
                Opacity = 0,
                IsHitTestVisible = false,
                Fill = Freeze(new LinearGradientBrush
                {
                    StartPoint = new Point(0, 0.5),
                    EndPoint = new Point(1, 0.5),
                    GradientStops =
                    {
                        new GradientStop(Color.FromArgb(0x00, CrowRim.R, CrowRim.G, CrowRim.B), 0),
                        new GradientStop(Color.FromArgb(0x36, CrowPurple.R, CrowPurple.G, CrowPurple.B), 0.45),
                        new GradientStop(Color.FromArgb(0x52, CrowRim.R, CrowRim.G, CrowRim.B), 0.72),
                        new GradientStop(Color.FromArgb(0x00, CrowRim.R, CrowRim.G, CrowRim.B), 1)
                    }
                })
            };
            Canvas.SetLeft(streak, -460);
            Canvas.SetTop(streak, 120 + i * 190);
            var sMove = new TranslateTransform();
            streak.RenderTransformOrigin = new Point(0.5, 0.5);
            streak.RenderTransform = new TransformGroup { Children = { new RotateTransform(angleDeg), sMove } };
            _fx.Children.Add(streak);

            var sLife = 0.85 + i * 0.12;
            var sDelay = i * 0.09;
            sMove.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(0, cos * distance, TimeSpan.FromSeconds(sLife))
                { BeginTime = TimeSpan.FromSeconds(sDelay) });
            sMove.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(0, sin * distance, TimeSpan.FromSeconds(sLife))
                { BeginTime = TimeSpan.FromSeconds(sDelay) });
            var sFade = Keys(sLife, sDelay, f =>
            {
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.32, KeyTime.FromPercent(0.24)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
            });
            sFade.Completed += (_, _) => _fx.Children.Remove(streak);
            streak.BeginAnimation(OpacityProperty, sFade);
        }

        for (var i = 0; i < 14; i++)
        {
            var depth = 0.72 + _random.NextDouble() * 0.65;
            var w = 22 * depth;
            var feather = new Image
            {
                Width = w,
                Height = w * 1.78,
                Source = i % 3 == 0 ? CrowPurpleFeather : CrowBlackFeather,
                Opacity = 0,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(feather, -180 - _random.NextDouble() * 440);
            Canvas.SetTop(feather, -130 + _random.NextDouble() * 450);

            var move = new TranslateTransform();
            var spin = new RotateTransform(angleDeg + 90 + (_random.NextDouble() - 0.5) * 24);
            var scale = new ScaleTransform(1, 1);
            feather.RenderTransformOrigin = new Point(0.5, 0.5);
            feather.RenderTransform = new TransformGroup { Children = { scale, spin, move } };
            _fx.Children.Add(feather);

            var speed = (980 + _random.NextDouble() * 520) * (0.85 + depth * 0.25);
            var life = distance / speed;
            var delay = i * 0.04;
            move.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(0, cos * distance, TimeSpan.FromSeconds(life))
                { BeginTime = TimeSpan.FromSeconds(delay) });
            move.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(0, sin * distance, TimeSpan.FromSeconds(life))
                { BeginTime = TimeSpan.FromSeconds(delay) });
            spin.BeginAnimation(RotateTransform.AngleProperty,
                new DoubleAnimation(spin.Angle, spin.Angle + (_random.NextDouble() > 0.3 ? 115 : -95),
                    TimeSpan.FromSeconds(life))
                { BeginTime = TimeSpan.FromSeconds(delay) });
            scale.BeginAnimation(ScaleTransform.ScaleXProperty,
                new DoubleAnimation(1, 0.35, TimeSpan.FromSeconds(0.18 + _random.NextDouble() * 0.08))
                {
                    BeginTime = TimeSpan.FromSeconds(delay),
                    AutoReverse = true,
                    RepeatBehavior = new RepeatBehavior(TimeSpan.FromSeconds(life))
                });

            var fade = Keys(life, delay, f =>
            {
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.95, KeyTime.FromPercent(0.08)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.88, KeyTime.FromPercent(0.72)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
            });
            fade.Completed += (_, _) => _fx.Children.Remove(feather);
            feather.BeginAnimation(OpacityProperty, fade);
        }
    }

    /// <summary>Crow Song：宽柔暖白追光束 + 纤细亮芯光丝斜扫舞台，伴随 12 颗带柔晕的上升光点。</summary>
    private void HopeSweep()
    {
        const double width = 320;
        const double height = 1580;
        var band = new Grid { Width = width, Height = height, Opacity = 0, IsHitTestVisible = false };
        band.Children.Add(new Rectangle
        {
            Width = width,
            Height = height,
            Fill = FrozenHorizontalFade(HopeWarm),
            IsHitTestVisible = false
        });
        band.Children.Add(new Rectangle
        {
            Width = 28,
            Height = height,
            Opacity = 0.55,
            HorizontalAlignment = HorizontalAlignment.Center,
            Fill = FrozenHorizontalFade(Colors.White),
            IsHitTestVisible = false
        });
        Canvas.SetLeft(band, -width - 340);
        Canvas.SetTop(band, -340);
        var move = new TranslateTransform();
        band.RenderTransformOrigin = new Point(0.5, 0.5);
        band.RenderTransform = new TransformGroup { Children = { new RotateTransform(-22), move } };
        _fx.Children.Add(band);

        var life = 1.8;
        move.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(0, StageWidth + width + 680, TimeSpan.FromSeconds(life))
            { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseInOut } });

        var fade = Keys(life, 0, f =>
        {
            f.KeyFrames.Add(new LinearDoubleKeyFrame(0.16, KeyTime.FromPercent(0.3)));
            f.KeyFrames.Add(new LinearDoubleKeyFrame(0.11, KeyTime.FromPercent(0.64)));
            f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
        });
        fade.Completed += (_, _) => _fx.Children.Remove(band);
        band.BeginAnimation(OpacityProperty, fade);

        for (var i = 0; i < 12; i++)
        {
            var size = 5 + _random.NextDouble() * 6;
            var dot = new Ellipse
            {
                Width = size,
                Height = size,
                Opacity = 0,
                IsHitTestVisible = false,
                Fill = FrozenRadialGlow(i % 3 == 0 ? Firefly : HopeWarm, centerWhite: true, peakAlpha: 0xE8)
            };
            var x = 180 + _random.NextDouble() * (StageWidth - 360);
            var y = 410 + _random.NextDouble() * (StageHeight - 450);
            Canvas.SetLeft(dot, x - size / 2);
            Canvas.SetTop(dot, y - size / 2);
            var rise = new TranslateTransform();
            dot.RenderTransform = rise;
            _fx.Children.Add(dot);

            var dotLife = 2.5 + _random.NextDouble() * 1.4;
            var delay = 0.16 + i * 0.1;
            rise.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(0, -(230 + _random.NextDouble() * 250), TimeSpan.FromSeconds(dotLife))
                {
                    BeginTime = TimeSpan.FromSeconds(delay),
                    EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
                });
            rise.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(0, (_random.NextDouble() - 0.5) * 90, TimeSpan.FromSeconds(dotLife))
                { BeginTime = TimeSpan.FromSeconds(delay) });

            var dotFade = Keys(dotLife, delay, f =>
            {
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.76, KeyTime.FromPercent(0.2)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.42, KeyTime.FromPercent(0.64)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
            });
            dotFade.Completed += (_, _) => _fx.Children.Remove(dot);
            dot.BeginAnimation(OpacityProperty, dotFade);
        }
    }

    private static readonly Geometry YaniVeinGeometry = FreezeGeometry(
        "M 14,2 Q 16,12 6,16 M 26,2 Q 24,12 34,16 M 6,24 Q 16,28 14,38 M 34,24 Q 24,28 26,38");

    /// <summary>尼古猫猫：边缘弹出经典红十字怒筋 + 死鱼眼叼烟猫猫简笔轮廓，猛弹抖动后淡出。</summary>
    private void YaniAngerPop()
    {
        var veinBrush = FrozenBrush(Color.FromRgb(0xEF, 0x44, 0x44));
        for (var i = 0; i < 5; i++)
        {
            var size = 34 + _random.NextDouble() * 14;
            var vein = new Path
            {
                Width = size,
                Height = size,
                Data = YaniVeinGeometry,
                Stretch = Stretch.Fill,
                Stroke = veinBrush,
                StrokeThickness = 3.2,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                Opacity = 0,
                IsHitTestVisible = false,
                RenderTransformOrigin = new Point(0.5, 0.5)
            };

            // 只在左右两侧与顶部边缘活动，避开中心歌词
            var leftSide = i % 2 == 0;
            var x = leftSide ? 70 + _random.NextDouble() * 200 : StageWidth - 290 + _random.NextDouble() * 190;
            var y = 80 + _random.NextDouble() * (StageHeight - 220);
            Canvas.SetLeft(vein, x);
            Canvas.SetTop(vein, y);
            var scale = new ScaleTransform(0.2, 0.2);
            var spin = new RotateTransform((_random.NextDouble() - 0.5) * 32);
            vein.RenderTransform = new TransformGroup { Children = { scale, spin } };
            _fx.Children.Add(vein);

            var delay = i * 0.08;
            const double life = 1.25;
            var pop = new DoubleAnimation(0.2, 1.18, TimeSpan.FromSeconds(0.18))
            {
                BeginTime = TimeSpan.FromSeconds(delay),
                EasingFunction = new BackEase { Amplitude = 0.6, EasingMode = EasingMode.EaseOut }
            };
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, Clone(pop));
            var fade = Keys(life, delay, f =>
            {
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.92, KeyTime.FromPercent(0.14)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.84, KeyTime.FromPercent(0.7)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
            });
            fade.Completed += (_, _) => _fx.Children.Remove(vein);
            vein.BeginAnimation(OpacityProperty, fade);
        }

        // 左右角各冒出一只死鱼眼叼烟猫猫头
        for (var i = 0; i < 2; i++)
        {
            var cat = BuildYaniCat();
            cat.Opacity = 0;
            var x = i == 0 ? 110 + _random.NextDouble() * 90 : StageWidth - 230 + _random.NextDouble() * 80;
            var y = 140 + _random.NextDouble() * 480;
            Canvas.SetLeft(cat, x);
            Canvas.SetTop(cat, y);
            var scale = new ScaleTransform(0.3, 0.3);
            var tilt = new RotateTransform(i == 0 ? -12 : 12);
            cat.RenderTransformOrigin = new Point(0.5, 0.5);
            cat.RenderTransform = new TransformGroup { Children = { scale, tilt } };
            _fx.Children.Add(cat);

            var delay = 0.12 + i * 0.18;
            var pop = new DoubleAnimation(0.3, 1.0, TimeSpan.FromSeconds(0.22))
            {
                BeginTime = TimeSpan.FromSeconds(delay),
                EasingFunction = new BackEase { Amplitude = 0.5, EasingMode = EasingMode.EaseOut }
            };
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, Clone(pop));
            var fade = Keys(1.6, delay, f =>
            {
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.86, KeyTime.FromPercent(0.14)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.75, KeyTime.FromPercent(0.72)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
            });
            fade.Completed += (_, _) => _fx.Children.Remove(cat);
            cat.BeginAnimation(OpacityProperty, fade);
        }
    }

    /// <summary>尼古猫猫：サン・サン・ゼロワン！四周边缘蹦出霓虹撞色 3 / 3 / 0 / 1 弹跳字与闪星。</summary>
    private void YaniCallPop()
    {
        var tokens = new[] { "3", "3", "0", "1" };
        var colors = new[]
        {
            Color.FromRgb(0xF4, 0x3F, 0x5E),
            Color.FromRgb(0xFA, 0xCC, 0x15),
            Color.FromRgb(0x38, 0xBD, 0xF8),
            Color.FromRgb(0xA3, 0xE6, 0x35)
        };
        var slots = new Point[]
        {
            new(140, 140),
            new(StageWidth - 220, 150),
            new(150, StageHeight - 230),
            new(StageWidth - 230, StageHeight - 220)
        };

        for (var i = 0; i < tokens.Length; i++)
        {
            var badge = new Border
            {
                Padding = new Thickness(14, 4, 14, 4),
                CornerRadius = new CornerRadius(12),
                Background = Freeze(new SolidColorBrush(Color.FromArgb(0x28, colors[i].R, colors[i].G, colors[i].B))),
                BorderBrush = FrozenBrush(colors[i]),
                BorderThickness = new Thickness(1.6),
                Opacity = 0,
                IsHitTestVisible = false,
                Child = new TextBlock
                {
                    Text = tokens[i],
                    FontSize = 36,
                    FontWeight = FontWeights.Black,
                    Foreground = FrozenBrush(colors[i])
                }
            };

            var pt = slots[i];
            Canvas.SetLeft(badge, pt.X + (_random.NextDouble() - 0.5) * 40);
            Canvas.SetTop(badge, pt.Y + (_random.NextDouble() - 0.5) * 40);
            var scale = new ScaleTransform(0.2, 0.2);
            var spin = new RotateTransform((_random.NextDouble() - 0.5) * 26);
            badge.RenderTransformOrigin = new Point(0.5, 0.5);
            badge.RenderTransform = new TransformGroup { Children = { scale, spin } };
            _fx.Children.Add(badge);

            var delay = i * 0.14;
            const double life = 1.15;
            var pop = new DoubleAnimation(0.2, 1.05, TimeSpan.FromSeconds(0.2))
            {
                BeginTime = TimeSpan.FromSeconds(delay),
                EasingFunction = new BackEase { Amplitude = 0.65, EasingMode = EasingMode.EaseOut }
            };
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, Clone(pop));
            var fade = Keys(life, delay, f =>
            {
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.92, KeyTime.FromPercent(0.16)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.8, KeyTime.FromPercent(0.68)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
            });
            fade.Completed += (_, _) => _fx.Children.Remove(badge);
            badge.BeginAnimation(OpacityProperty, fade);
        }
    }

    /// <summary>尼古猫猫：摆烂灵魂出窍——8 只半透明猫耳白魂缓缓飘向天际。</summary>
    private void YaniSoulDrift()
    {
        for (var i = 0; i < 8; i++)
        {
            var ghost = BuildYaniGhost();
            ghost.Opacity = 0;
            var x = 140 + _random.NextDouble() * (StageWidth - 280);
            var y = 520 + _random.NextDouble() * 240;
            Canvas.SetLeft(ghost, x);
            Canvas.SetTop(ghost, y);

            var move = new TranslateTransform();
            var sway = new RotateTransform((_random.NextDouble() - 0.5) * 14);
            ghost.RenderTransformOrigin = new Point(0.5, 0.5);
            ghost.RenderTransform = new TransformGroup { Children = { sway, move } };
            _fx.Children.Add(ghost);

            var delay = i * 0.16;
            var life = 2.8 + _random.NextDouble() * 1.1;
            move.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(0, -(260 + _random.NextDouble() * 200), TimeSpan.FromSeconds(life))
                { BeginTime = TimeSpan.FromSeconds(delay), EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } });
            move.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(0, (_random.NextDouble() - 0.5) * 90, TimeSpan.FromSeconds(life))
                { BeginTime = TimeSpan.FromSeconds(delay) });

            var fade = Keys(life, delay, f =>
            {
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.42, KeyTime.FromPercent(0.2)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.32, KeyTime.FromPercent(0.65)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
            });
            fade.Completed += (_, _) => _fx.Children.Remove(ghost);
            ghost.BeginAnimation(OpacityProperty, fade);
        }
    }

    private static Canvas BuildYaniCat()
    {
        var canvas = new Canvas { Width = 92, Height = 84, IsHitTestVisible = false };
        var outline = FrozenBrush(Color.FromArgb(0xDC, 0xF4, 0xF4, 0xF5));
        var head = FreezeGeometry("M 16,32 L 22,10 L 38,24 L 54,24 L 70,10 L 76,32 C 80,54 70,74 46,74 C 22,74 12,54 16,32 Z");
        canvas.Children.Add(new Path
        {
            Data = head,
            Fill = FrozenBrush(Color.FromArgb(0xB8, 0x18, 0x18, 0x1B)),
            Stroke = outline,
            StrokeThickness = 1.8,
            IsHitTestVisible = false
        });
        // 死鱼眼
        var eyes = FreezeGeometry("M 26,42 L 40,42 M 52,42 L 66,42 M 31,42 L 31,46 M 57,42 L 57,46");
        canvas.Children.Add(new Path { Data = eyes, Stroke = outline, StrokeThickness = 1.8, IsHitTestVisible = false });
        // 叼着的一根烟 + 橙红烟头
        canvas.Children.Add(new Line
        {
            X1 = 48,
            Y1 = 58,
            X2 = 82,
            Y2 = 66,
            Stroke = WhiteSolid,
            StrokeThickness = 2.6,
            StrokeEndLineCap = PenLineCap.Round,
            IsHitTestVisible = false
        });
        var ember = new Ellipse
        {
            Width = 5,
            Height = 5,
            Fill = FrozenBrush(AtOrange),
            IsHitTestVisible = false
        };
        Canvas.SetLeft(ember, 80);
        Canvas.SetTop(ember, 63.5);
        canvas.Children.Add(ember);
        return canvas;
    }

    private static Canvas BuildYaniGhost()
    {
        var canvas = new Canvas { Width = 44, Height = 54, IsHitTestVisible = false };
        var body = FreezeGeometry("M 8,24 L 10,8 L 19,17 L 25,17 L 34,8 L 36,24 C 38,38 35,48 31,46 C 28,44 25,49 22,49 C 19,49 16,44 13,46 C 9,48 6,38 8,24 Z");
        canvas.Children.Add(new Path
        {
            Data = body,
            Fill = FrozenBrush(Color.FromArgb(0x58, 0xFF, 0xFF, 0xFF)),
            Stroke = FrozenBrush(Color.FromArgb(0xA0, 0xE4, 0xE4, 0xE7)),
            StrokeThickness = 1.2,
            IsHitTestVisible = false
        });
        var eyes = FreezeGeometry("M 16,28 L 19,28 M 25,28 L 28,28");
        canvas.Children.Add(new Path
        {
            Data = eyes,
            Stroke = FrozenBrush(Color.FromArgb(0xC0, 0x18, 0x18, 0x1B)),
            StrokeThickness = 1.8,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            IsHitTestVisible = false
        });
        return canvas;
    }

    /// <summary>灼け落ちない翼：4 条同心渐隐星轨光弧缓缓旋转展开，避开中心歌词。</summary>
    private void CharlotteStarTrails()
    {
        var palette = new[] { Mist, Ice, Firefly, ElectricBlue };
        for (var i = 0; i < 4; i++)
        {
            var radius = 290 + i * 76;
            var angleSpan = 105 + _random.NextDouble() * 50;
            var rad = angleSpan * Math.PI / 180;
            var endX = radius + Math.Sin(rad) * radius;
            var endY = radius - Math.Cos(rad) * radius;

            var arcGeo = new PathGeometry();
            var fig = new PathFigure { StartPoint = new Point(radius, 0), IsClosed = false };
            fig.Segments.Add(new ArcSegment(
                new Point(endX, endY),
                new Size(radius, radius),
                0,
                angleSpan > 180,
                SweepDirection.Clockwise,
                true));
            arcGeo.Figures.Add(fig);
            arcGeo.Freeze();

            var tint = palette[i % palette.Length];
            var arc = new Path
            {
                Width = radius * 2,
                Height = radius * 2,
                Data = arcGeo,
                Stroke = Freeze(new LinearGradientBrush
                {
                    StartPoint = new Point(0.5, 0),
                    EndPoint = new Point(1, 0.7),
                    GradientStops =
                    {
                        new GradientStop(Color.FromArgb(0x00, tint.R, tint.G, tint.B), 0),
                        new GradientStop(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF), 0.35),
                        new GradientStop(Color.FromArgb(0x90, tint.R, tint.G, tint.B), 0.75),
                        new GradientStop(Color.FromArgb(0x00, tint.R, tint.G, tint.B), 1)
                    }
                }),
                StrokeThickness = 1.4 - i * 0.15,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                Opacity = 0,
                IsHitTestVisible = false
            };

            // 偏移圆心到偏右上或偏左上夜空，避免压中心歌词
            var cx = StageWidth * (i % 2 == 0 ? 0.58 : 0.42);
            var cy = StageHeight * 0.38;
            Canvas.SetLeft(arc, cx - radius);
            Canvas.SetTop(arc, cy - radius);

            var spin = new RotateTransform(i * 42 - 30, radius, radius);
            arc.RenderTransform = spin;
            _fx.Children.Add(arc);

            var delay = i * 0.14;
            const double life = 3.8;
            spin.BeginAnimation(RotateTransform.AngleProperty,
                new DoubleAnimation(spin.Angle, spin.Angle + 28, TimeSpan.FromSeconds(life))
                { BeginTime = TimeSpan.FromSeconds(delay) });

            var fade = Keys(life, delay, f =>
            {
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.54, KeyTime.FromPercent(0.24)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.42, KeyTime.FromPercent(0.7)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
            });
            fade.Completed += (_, _) => _fx.Children.Remove(arc);
            arc.BeginAnimation(OpacityProperty, fade);
        }
    }

    /// <summary>灼け落ちない翼：8 颗带冰蓝/暖白拖尾与星芒核的斜向流星掠过夜空。</summary>
    private void CharlotteMeteorShower()
    {
        for (var i = 0; i < 8; i++)
            LaunchCharlotteMeteor(i * 0.16);
    }

    private void LaunchCharlotteMeteor(double delay)
    {
        var angleDeg = 26 + _random.NextDouble() * 12;
        var rad = angleDeg * Math.PI / 180;
        var length = 140 + _random.NextDouble() * 110;
        var tint = _random.Next(3) == 0 ? Firefly : Ice;

        var unit = new Grid { Width = length + 14, Height = 14, Opacity = 0, IsHitTestVisible = false };
        unit.Children.Add(new Rectangle
        {
            Width = length,
            Height = 2.0,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            RadiusX = 1,
            RadiusY = 1,
            Fill = FrozenLinearGradient(Color.FromArgb(0x00, tint.R, tint.G, tint.B), Colors.White, 1, horizontal: true),
            IsHitTestVisible = false
        });
        var head = BuildSparkleStar(13, tint, isEye: false);
        head.HorizontalAlignment = HorizontalAlignment.Right;
        head.VerticalAlignment = VerticalAlignment.Center;
        unit.Children.Add(head);

        var startX = 80 + _random.NextDouble() * (StageWidth * 0.65);
        var startY = -40 + _random.NextDouble() * (StageHeight * 0.35);
        Canvas.SetLeft(unit, startX);
        Canvas.SetTop(unit, startY);

        var move = new TranslateTransform();
        unit.RenderTransformOrigin = new Point(1, 0.5);
        unit.RenderTransform = new TransformGroup { Children = { new RotateTransform(angleDeg), move } };
        _fx.Children.Add(unit);

        var distance = 680 + _random.NextDouble() * 440;
        var life = 0.85 + _random.NextDouble() * 0.35;
        move.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(0, Math.Cos(rad) * distance, TimeSpan.FromSeconds(life))
            { BeginTime = TimeSpan.FromSeconds(delay), EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } });
        move.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(0, Math.Sin(rad) * distance, TimeSpan.FromSeconds(life))
            { BeginTime = TimeSpan.FromSeconds(delay), EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } });

        var fade = Keys(life, delay, f =>
        {
            f.KeyFrames.Add(new LinearDoubleKeyFrame(0.92, KeyTime.FromPercent(0.14)));
            f.KeyFrames.Add(new LinearDoubleKeyFrame(0.75, KeyTime.FromPercent(0.6)));
            f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
        });
        fade.Completed += (_, _) => _fx.Children.Remove(unit);
        unit.BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>灼け落ちない翼：冰蓝/暖金双色星尘光弧 + 上升星火余烬。</summary>
    private void CharlotteWingBridge()
    {
        for (var side = 0; side < 2; side++)
        {
            var tint = side == 0 ? Ice : Firefly;
            var band = new Rectangle
            {
                Width = 1100,
                Height = 64,
                RadiusX = 32,
                RadiusY = 32,
                Opacity = 0,
                IsHitTestVisible = false,
                Fill = Freeze(new LinearGradientBrush
                {
                    StartPoint = new Point(0, 0.5),
                    EndPoint = new Point(1, 0.5),
                    GradientStops =
                    {
                        new GradientStop(Color.FromArgb(0x00, tint.R, tint.G, tint.B), 0),
                        new GradientStop(Color.FromArgb(0x9A, tint.R, tint.G, tint.B), 0.36),
                        new GradientStop(Color.FromArgb(0xDC, 0xFF, 0xFF, 0xFF), 0.5),
                        new GradientStop(Color.FromArgb(0x9A, tint.R, tint.G, tint.B), 0.64),
                        new GradientStop(Color.FromArgb(0x00, tint.R, tint.G, tint.B), 1)
                    }
                })
            };
            Canvas.SetLeft(band, StageWidth / 2 - 550);
            Canvas.SetTop(band, side == 0 ? 150 : 680);
            var drift = new TranslateTransform();
            band.RenderTransformOrigin = new Point(0.5, 0.5);
            band.RenderTransform = new TransformGroup { Children = { new RotateTransform(side == 0 ? -7 : 7), drift } };
            _fx.Children.Add(band);

            drift.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(-60, 60, TimeSpan.FromSeconds(2.8)));
            var fade = Keys(2.8, side * 0.18, f =>
            {
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.24, KeyTime.FromPercent(0.25)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.16, KeyTime.FromPercent(0.68)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
            });
            fade.Completed += (_, _) => _fx.Children.Remove(band);
            band.BeginAnimation(OpacityProperty, fade);
        }

        for (var i = 0; i < 14; i++)
        {
            var size = 5 + _random.NextDouble() * 5;
            var dot = new Ellipse
            {
                Width = size,
                Height = size,
                Opacity = 0,
                IsHitTestVisible = false,
                Fill = FrozenRadialGlow(i % 2 == 0 ? Firefly : Ice, centerWhite: true, peakAlpha: 0xE6)
            };
            var x = 180 + _random.NextDouble() * (StageWidth - 360);
            var y = 440 + _random.NextDouble() * (StageHeight - 480);
            Canvas.SetLeft(dot, x - size / 2);
            Canvas.SetTop(dot, y - size / 2);
            var rise = new TranslateTransform();
            dot.RenderTransform = rise;
            _fx.Children.Add(dot);

            var life = 2.4 + _random.NextDouble() * 1.4;
            var delay = i * 0.085;
            rise.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(0, -(220 + _random.NextDouble() * 240), TimeSpan.FromSeconds(life))
                { BeginTime = TimeSpan.FromSeconds(delay), EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } });
            rise.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(0, (_random.NextDouble() - 0.5) * 90, TimeSpan.FromSeconds(life))
                { BeginTime = TimeSpan.FromSeconds(delay) });

            var fade = Keys(life, delay, f =>
            {
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.76, KeyTime.FromPercent(0.2)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
            });
            fade.Completed += (_, _) => _fx.Children.Remove(dot);
            dot.BeginAnimation(OpacityProperty, fade);
        }
    }

    /// <summary>アルカテイル：8 片洁白晴空羽斜掠 + 3 只淡蓝七影蝶翩跹飞过。</summary>
    private void AlkaWings()
    {
        const double angleDeg = 22;
        var rad = angleDeg * Math.PI / 180;
        var cos = Math.Cos(rad);
        var sin = Math.Sin(rad);
        const double distance = 2200;

        for (var i = 0; i < 8; i++)
        {
            var depth = 0.78 + _random.NextDouble() * 0.55;
            var w = 20 * depth;
            var feather = new Image
            {
                Width = w,
                Height = w * 1.78,
                Source = WhiteSkyFeather,
                Opacity = 0,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(feather, -160 - _random.NextDouble() * 340);
            Canvas.SetTop(feather, 60 + _random.NextDouble() * 440);

            var move = new TranslateTransform();
            var spin = new RotateTransform(angleDeg + 78 + (_random.NextDouble() - 0.5) * 28);
            var scale = new ScaleTransform(1, 1);
            feather.RenderTransformOrigin = new Point(0.5, 0.5);
            feather.RenderTransform = new TransformGroup { Children = { scale, spin, move } };
            _fx.Children.Add(feather);

            var life = 2.6 + _random.NextDouble() * 0.9;
            var delay = i * 0.09;
            move.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(0, cos * distance, TimeSpan.FromSeconds(life)) { BeginTime = TimeSpan.FromSeconds(delay) });
            move.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(0, sin * distance * 0.55, TimeSpan.FromSeconds(life)) { BeginTime = TimeSpan.FromSeconds(delay) });
            spin.BeginAnimation(RotateTransform.AngleProperty,
                new DoubleAnimation(spin.Angle, spin.Angle + (_random.NextDouble() > 0.5 ? 90 : -90), TimeSpan.FromSeconds(life))
                { BeginTime = TimeSpan.FromSeconds(delay) });
            scale.BeginAnimation(ScaleTransform.ScaleXProperty,
                new DoubleAnimation(1, 0.35, TimeSpan.FromSeconds(0.24))
                {
                    BeginTime = TimeSpan.FromSeconds(delay),
                    AutoReverse = true,
                    RepeatBehavior = new RepeatBehavior(TimeSpan.FromSeconds(life))
                });

            var fade = Keys(life, delay, f =>
            {
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.88, KeyTime.FromPercent(0.14)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.76, KeyTime.FromPercent(0.72)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
            });
            fade.Completed += (_, _) => _fx.Children.Remove(feather);
            feather.BeginAnimation(OpacityProperty, fade);
        }

        LaunchSevenShadowButterflies(3, Mist, Ice, 4.4);
    }

    /// <summary>アルカテイル：上侧左右错峰绽放 3 朵夏日祭典细丝放射状轻盈花火。</summary>
    private void AlkaFireworks()
    {
        var spots = new Point[] { new(290, 170), new(StageWidth - 300, 190), new(StageWidth * 0.62, 130) };
        var palette = new[] { Firefly, Ice, Coral };

        for (var b = 0; b < spots.Length; b++)
        {
            var center = spots[b];
            var tint = palette[b];
            var baseDelay = b * 0.28;
            for (var i = 0; i < 16; i++)
            {
                var angle = Math.PI * 2 * i / 16 + (_random.NextDouble() - 0.5) * 0.14;
                var len = 24 + _random.NextDouble() * 14;
                var streak = new Line
                {
                    X1 = 0,
                    Y1 = 0,
                    X2 = Math.Cos(angle) * len,
                    Y2 = Math.Sin(angle) * len,
                    Stroke = FrozenLinearGradient(Color.FromArgb(0x00, tint.R, tint.G, tint.B), Colors.White, 1),
                    StrokeThickness = 1.6,
                    StrokeEndLineCap = PenLineCap.Round,
                    Opacity = 0,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(streak, center.X);
                Canvas.SetTop(streak, center.Y);
                var move = new TranslateTransform();
                streak.RenderTransform = move;
                _fx.Children.Add(streak);

                var dist = 70 + _random.NextDouble() * 55;
                const double life = 1.15;
                var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
                move.BeginAnimation(TranslateTransform.XProperty,
                    new DoubleAnimation(0, Math.Cos(angle) * dist, TimeSpan.FromSeconds(life))
                    { BeginTime = TimeSpan.FromSeconds(baseDelay), EasingFunction = ease });
                move.BeginAnimation(TranslateTransform.YProperty,
                    new DoubleAnimation(0, Math.Sin(angle) * dist + 28, TimeSpan.FromSeconds(life))
                    { BeginTime = TimeSpan.FromSeconds(baseDelay), EasingFunction = ease });

                var fade = Keys(life, baseDelay, f =>
                {
                    f.KeyFrames.Add(new LinearDoubleKeyFrame(0.88, KeyTime.FromPercent(0.16)));
                    f.KeyFrames.Add(new LinearDoubleKeyFrame(0.62, KeyTime.FromPercent(0.62)));
                    f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
                });
                fade.Completed += (_, _) => _fx.Children.Remove(streak);
                streak.BeginAnimation(OpacityProperty, fade);
            }
        }
    }

    /// <summary>アルカテイル：一架白色纸飞机沿优雅弧线滑翔掠过，身后飘落金白回忆光尘。</summary>
    private void AlkaPaperPlane()
    {
        var plane = new Canvas { Width = 58, Height = 36, Opacity = 0, IsHitTestVisible = false };
        var wingFill = FrozenBrush(Color.FromArgb(0xEB, 0xFF, 0xFF, 0xFF));
        var foldFill = FrozenBrush(Color.FromArgb(0xC8, 0xBA, 0xE6, 0xFD));
        var stroke = FrozenBrush(Color.FromArgb(0xD8, Ice.R, Ice.G, Ice.B));

        plane.Children.Add(new Path
        {
            Data = FreezeGeometry("M 2,16 L 56,14 L 18,32 Z"),
            Fill = wingFill,
            Stroke = stroke,
            StrokeThickness = 0.9,
            IsHitTestVisible = false
        });
        plane.Children.Add(new Path
        {
            Data = FreezeGeometry("M 18,32 L 56,14 L 22,22 Z"),
            Fill = foldFill,
            Stroke = stroke,
            StrokeThickness = 0.8,
            IsHitTestVisible = false
        });
        plane.Children.Add(new Path
        {
            Data = FreezeGeometry("M 6,6 L 56,14 L 22,22 Z"),
            Fill = wingFill,
            Stroke = stroke,
            StrokeThickness = 0.9,
            IsHitTestVisible = false
        });

        Canvas.SetLeft(plane, -120);
        Canvas.SetTop(plane, 220);
        var move = new TranslateTransform();
        var tilt = new RotateTransform(-10, 29, 18);
        plane.RenderTransform = new TransformGroup { Children = { tilt, move } };
        _fx.Children.Add(plane);

        const double life = 3.2;
        move.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(0, StageWidth + 240, TimeSpan.FromSeconds(life))
            { EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } });
        move.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimationUsingKeyFrames
            {
                Duration = TimeSpan.FromSeconds(life),
                KeyFrames =
                {
                    new LinearDoubleKeyFrame(-70, KeyTime.FromPercent(0.45)),
                    new LinearDoubleKeyFrame(-160, KeyTime.FromPercent(1))
                }
            });
        var fade = Keys(life, 0, f =>
        {
            f.KeyFrames.Add(new LinearDoubleKeyFrame(0.92, KeyTime.FromPercent(0.1)));
            f.KeyFrames.Add(new LinearDoubleKeyFrame(0.86, KeyTime.FromPercent(0.82)));
            f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
        });
        fade.Completed += (_, _) => _fx.Children.Remove(plane);
        plane.BeginAnimation(OpacityProperty, fade);

        for (var i = 0; i < 10; i++)
        {
            var size = 5 + _random.NextDouble() * 5;
            var dot = new Ellipse
            {
                Width = size,
                Height = size,
                Opacity = 0,
                IsHitTestVisible = false,
                Fill = FrozenRadialGlow(i % 2 == 0 ? Firefly : Mist, centerWhite: true, peakAlpha: 0xE6)
            };
            var x = 140 + i * 135;
            var y = 190 - i * 11 + (_random.NextDouble() - 0.5) * 32;
            Canvas.SetLeft(dot, x);
            Canvas.SetTop(dot, y);
            _fx.Children.Add(dot);

            var delay = 0.25 + i * 0.24;
            var dFade = Keys(1.6, delay, f =>
            {
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.75, KeyTime.FromPercent(0.2)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
            });
            dFade.Completed += (_, _) => _fx.Children.Remove(dot);
            dot.BeginAnimation(OpacityProperty, dFade);
        }
    }

    /// <summary>アスタロア：6 只蓝紫虹彩发光七影蝶斜向飞向苍穹。</summary>
    private void AsterBlueButterflies()
    {
        LaunchSevenShadowButterflies(6, Color.FromRgb(0xC4, 0xB5, 0xFD), Color.FromRgb(0x3B, 0x82, 0xF6), 5.0);
    }

    /// <summary>アスタロア：底部 3 层低透明蔚蓝海面波光横纹荡漾 + 16 颗海面星光波点闪烁。</summary>
    private void AsterSeaShimmer()
    {
        var seaColors = new[]
        {
            Color.FromRgb(0x38, 0xBD, 0xF8),
            Color.FromRgb(0x3B, 0x82, 0xF6),
            Color.FromRgb(0x7D, 0xD3, 0xFC)
        };
        for (var i = 0; i < 3; i++)
        {
            var band = new Rectangle
            {
                Width = StageWidth * 0.86,
                Height = 16 + i * 8,
                RadiusX = 12,
                RadiusY = 12,
                Opacity = 0,
                IsHitTestVisible = false,
                Fill = Freeze(new LinearGradientBrush
                {
                    StartPoint = new Point(0, 0.5),
                    EndPoint = new Point(1, 0.5),
                    GradientStops =
                    {
                        new GradientStop(Color.FromArgb(0x00, seaColors[i].R, seaColors[i].G, seaColors[i].B), 0),
                        new GradientStop(Color.FromArgb(0xB8, seaColors[i].R, seaColors[i].G, seaColors[i].B), 0.5),
                        new GradientStop(Color.FromArgb(0x00, seaColors[i].R, seaColors[i].G, seaColors[i].B), 1)
                    }
                })
            };
            Canvas.SetLeft(band, StageWidth * 0.07);
            Canvas.SetTop(band, StageHeight - 135 + i * 32);
            var drift = new TranslateTransform();
            band.RenderTransform = drift;
            _fx.Children.Add(band);

            var delay = i * 0.22;
            drift.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(i % 2 == 0 ? -45 : 45, i % 2 == 0 ? 45 : -45, TimeSpan.FromSeconds(3.2))
                { BeginTime = TimeSpan.FromSeconds(delay) });
            var fade = Keys(3.2, delay, f =>
            {
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.15, KeyTime.FromPercent(0.28)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.11, KeyTime.FromPercent(0.72)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
            });
            fade.Completed += (_, _) => _fx.Children.Remove(band);
            band.BeginAnimation(OpacityProperty, fade);
        }

        for (var i = 0; i < 16; i++)
        {
            var size = 5 + _random.NextDouble() * 6;
            var star = BuildSparkleStar(size, i % 2 == 0 ? Ice : Mist, isEye: false);
            star.Opacity = 0;
            Canvas.SetLeft(star, 140 + _random.NextDouble() * (StageWidth - 280));
            Canvas.SetTop(star, StageHeight - 160 + _random.NextDouble() * 120);
            _fx.Children.Add(star);

            var delay = i * 0.1;
            var fade = Keys(1.6, delay, f =>
            {
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.84, KeyTime.FromPercent(0.22)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.25, KeyTime.FromPercent(0.54)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.74, KeyTime.FromPercent(0.74)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
            });
            fade.Completed += (_, _) => _fx.Children.Remove(star);
            star.BeginAnimation(OpacityProperty, fade);
        }
    }

    /// <summary>アスタロア：上下呼应的冰蓝/淡紫双色星海光弧 + 12 颗闪烁四角星芒。</summary>
    private void AsterReflectionGlow()
    {
        var tints = new[] { Ice, Color.FromRgb(0xC4, 0xB5, 0xFD) };
        for (var side = 0; side < 2; side++)
        {
            var tint = tints[side];
            var band = new Rectangle
            {
                Width = 1080,
                Height = 68,
                RadiusX = 34,
                RadiusY = 34,
                Opacity = 0,
                IsHitTestVisible = false,
                Fill = Freeze(new LinearGradientBrush
                {
                    StartPoint = new Point(0, 0.5),
                    EndPoint = new Point(1, 0.5),
                    GradientStops =
                    {
                        new GradientStop(Color.FromArgb(0x00, tint.R, tint.G, tint.B), 0),
                        new GradientStop(Color.FromArgb(0xA4, tint.R, tint.G, tint.B), 0.4),
                        new GradientStop(Color.FromArgb(0xDC, 0xFF, 0xFF, 0xFF), 0.5),
                        new GradientStop(Color.FromArgb(0xA4, tint.R, tint.G, tint.B), 0.6),
                        new GradientStop(Color.FromArgb(0x00, tint.R, tint.G, tint.B), 1)
                    }
                })
            };
            Canvas.SetLeft(band, StageWidth / 2 - 540);
            Canvas.SetTop(band, side == 0 ? 120 : 710);
            _fx.Children.Add(band);

            var fade = Keys(2.8, side * 0.16, f =>
            {
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.22, KeyTime.FromPercent(0.26)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.14, KeyTime.FromPercent(0.68)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
            });
            fade.Completed += (_, _) => _fx.Children.Remove(band);
            band.BeginAnimation(OpacityProperty, fade);
        }

        for (var i = 0; i < 12; i++)
        {
            var size = 8 + _random.NextDouble() * 8;
            var star = BuildSparkleStar(size, i % 2 == 0 ? Ice : Color.FromRgb(0xC4, 0xB5, 0xFD), isEye: false);
            star.Opacity = 0;
            Canvas.SetLeft(star, 140 + _random.NextDouble() * (StageWidth - 280));
            Canvas.SetTop(star, 70 + _random.NextDouble() * (StageHeight - 160));
            _fx.Children.Add(star);

            var delay = i * 0.08;
            var fade = Keys(2.2, delay, f =>
            {
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.86, KeyTime.FromPercent(0.2)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.32, KeyTime.FromPercent(0.6)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
            });
            fade.Completed += (_, _) => _fx.Children.Remove(star);
            star.BeginAnimation(OpacityProperty, fade);
        }
    }

    /// <summary>Summer Pockets 共用七影蝶飞行群：双翅真实扇动 + 弧线穿屏。</summary>
    private void LaunchSevenShadowButterflies(int count, Color outerTint, Color innerTint, double maxDuration)
    {
        var start = Now;
        var list = new List<(Canvas Body, ScaleTransform L, ScaleTransform R, RotateTransform Tilt, TranslateTransform Move,
            double Delay, double Duration, double BaseY, double Amp, double Freq, double Phase, double FlapFreq)>();

        var wingBrush = FrozenLinearGradient(Color.FromArgb(0xE8, outerTint.R, outerTint.G, outerTint.B),
            Color.FromArgb(0xC8, innerTint.R, innerTint.G, innerTint.B), 1);
        var wingStroke = FrozenBrush(Color.FromArgb(0xD4, 0xFF, 0xFF, 0xFF));

        for (var i = 0; i < count; i++)
        {
            var body = new Canvas { Width = 48, Height = 48, Opacity = 0, IsHitTestVisible = false };
            var ls = new ScaleTransform(1, 1, 24, 24);
            var rs = new ScaleTransform(1, 1, 24, 24);

            body.Children.Add(new Path { Data = ButterflyLeftWing, Fill = wingBrush, Stroke = wingStroke, StrokeThickness = 0.8, RenderTransform = ls });
            body.Children.Add(new Path { Data = ButterflyRightWing, Fill = wingBrush, Stroke = wingStroke, StrokeThickness = 0.8, RenderTransform = rs });
            body.Children.Add(new Line
            {
                X1 = 24, Y1 = 15, X2 = 24, Y2 = 34,
                Stroke = WhiteSolid, StrokeThickness = 1.5,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
            });

            var s = 0.68 + _random.NextDouble() * 0.42;
            var tilt = new RotateTransform(0, 24, 24);
            var move = new TranslateTransform(-100, 0);
            body.RenderTransform = new TransformGroup { Children = { new ScaleTransform(s, s, 24, 24), tilt, move } };
            _fx.Children.Add(body);

            list.Add((body, ls, rs, tilt, move,
                i * 0.22,
                maxDuration - 0.8 + _random.NextDouble() * 0.8,
                180 + _random.NextDouble() * (StageHeight - 340),
                32 + _random.NextDouble() * 38,
                1.8 + _random.NextDouble() * 1.1,
                _random.NextDouble() * Math.PI * 2,
                10 + _random.NextDouble() * 4));
        }

        _tickers.Add(new Ticker
        {
            Until = start + maxDuration + 1.5,
            Step = (now, _) =>
            {
                foreach (var b in list)
                {
                    var t = now - start - b.Delay;
                    if (t < 0 || t > b.Duration)
                    {
                        b.Body.Opacity = 0;
                        continue;
                    }
                    var p = t / b.Duration;
                    var x = -90 + (StageWidth + 180) * p;
                    var y = b.BaseY - p * 120 + Math.Sin(t * b.Freq + b.Phase) * b.Amp;
                    var dy = -120 / b.Duration + Math.Cos(t * b.Freq + b.Phase) * b.Amp * b.Freq;
                    var flap = 0.16 + 0.84 * Math.Abs(Math.Cos(t * b.FlapFreq + b.Phase));
                    b.L.ScaleX = flap;
                    b.R.ScaleX = flap;
                    b.Tilt.Angle = 60 + Math.Clamp(dy * 0.08, -22, 22);
                    b.Move.X = x - 24;
                    b.Move.Y = y - 24;
                    b.Body.Opacity = 0.88 * Math.Sin(p * Math.PI);
                }
            },
            Done = () =>
            {
                foreach (var b in list) _fx.Children.Remove(b.Body);
            }
        });
    }

    /// <summary>恋ひ恋う縁：14 片绯红与樱粉花瓣随风斜掠 + 4 只朱红金边和风蝴蝶翩跹飞舞。</summary>
    private void SenrenPetalsAndButterflies()
    {
        for (var i = 0; i < 14; i++)
        {
            var size = 12 + _random.NextDouble() * 9;
            var tint = i % 3 == 0 ? SakuraPale : (i % 2 == 0 ? Crimson : Rose);
            var petal = new Path
            {
                Width = size,
                Height = size * 1.28,
                Data = PetalGeometry,
                Stretch = Stretch.Fill,
                Fill = FrozenLinearGradient(SakuraPale, tint, 0.92),
                Opacity = 0,
                IsHitTestVisible = false
            };

            Canvas.SetLeft(petal, StageWidth + 40 + _random.NextDouble() * 140);
            Canvas.SetTop(petal, -40 + _random.NextDouble() * (StageHeight * 0.65));
            var move = new TranslateTransform();
            var spin = new RotateTransform(_random.NextDouble() * 360, size / 2, size * 0.64);
            petal.RenderTransform = new TransformGroup { Children = { spin, move } };
            _fx.Children.Add(petal);

            var delay = i * 0.075;
            var life = 2.6 + _random.NextDouble() * 1.1;
            move.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(0, -(StageWidth + 280), TimeSpan.FromSeconds(life))
                { BeginTime = TimeSpan.FromSeconds(delay), EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } });
            move.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(0, 220 + _random.NextDouble() * 240, TimeSpan.FromSeconds(life))
                { BeginTime = TimeSpan.FromSeconds(delay) });
            spin.BeginAnimation(RotateTransform.AngleProperty,
                new DoubleAnimation(spin.Angle, spin.Angle + 280, TimeSpan.FromSeconds(life))
                { BeginTime = TimeSpan.FromSeconds(delay) });

            var fade = Keys(life, delay, f =>
            {
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.84, KeyTime.FromPercent(0.14)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.72, KeyTime.FromPercent(0.72)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
            });
            fade.Completed += (_, _) => _fx.Children.Remove(petal);
            petal.BeginAnimation(OpacityProperty, fade);
        }

        LaunchSevenShadowButterflies(4, Crimson, Gold, 4.6);
    }

    /// <summary>恋ひ恋う縁：太刀弯月斩光弧斜掠舞台 + 沿刀痕散开绯红花瓣与神乐金粉。</summary>
    private void SenrenBladeSlash()
    {
        var slash = new Path
        {
            Width = 1040,
            Height = 22,
            Data = SlashGeometry,
            Stretch = Stretch.Fill,
            Opacity = 0,
            IsHitTestVisible = false,
            Fill = FrozenLinearGradient(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), Gold, 1, horizontal: true)
        };
        Canvas.SetLeft(slash, StageWidth / 2 - 520);
        Canvas.SetTop(slash, StageHeight / 2 - 11);
        var scale = new ScaleTransform(0.12, 1, 520, 11);
        var rot = new RotateTransform(-24, 520, 11);
        slash.RenderTransform = new TransformGroup { Children = { scale, rot } };
        _fx.Children.Add(slash);

        scale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(0.12, 1.45, TimeSpan.FromSeconds(0.36))
            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        var sFade = Keys(0.58, 0, f =>
        {
            f.KeyFrames.Add(new LinearDoubleKeyFrame(0.88, KeyTime.FromPercent(0.18)));
            f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
        });
        sFade.Completed += (_, _) => _fx.Children.Remove(slash);
        slash.BeginAnimation(OpacityProperty, sFade);

        for (var i = 0; i < 14; i++)
        {
            var isGold = i % 2 == 0;
            var size = isGold ? 6 + _random.NextDouble() * 6 : 11 + _random.NextDouble() * 7;
            FrameworkElement node = isGold
                ? new Ellipse
                {
                    Width = size,
                    Height = size,
                    Opacity = 0,
                    IsHitTestVisible = false,
                    Fill = FrozenRadialGlow(Gold, centerWhite: true, peakAlpha: 0xEE)
                }
                : new Path
                {
                    Width = size,
                    Height = size * 1.28,
                    Data = PetalGeometry,
                    Stretch = Stretch.Fill,
                    Fill = FrozenLinearGradient(SakuraPale, Crimson, 0.92),
                    Opacity = 0,
                    IsHitTestVisible = false
                };

            var t = (i / 13.0) - 0.5;
            var x = StageWidth / 2 + t * 880;
            var y = StageHeight / 2 - t * 390;
            Canvas.SetLeft(node, x);
            Canvas.SetTop(node, y);
            var move = new TranslateTransform();
            node.RenderTransform = move;
            _fx.Children.Add(node);

            var delay = 0.08 + i * 0.025;
            var life = 1.6 + _random.NextDouble() * 0.7;
            move.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(0, (_random.NextDouble() - 0.5) * 140, TimeSpan.FromSeconds(life))
                { BeginTime = TimeSpan.FromSeconds(delay), EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } });
            move.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(0, (_random.NextDouble() - 0.5) * 140 + 40, TimeSpan.FromSeconds(life))
                { BeginTime = TimeSpan.FromSeconds(delay) });
            var fade = Keys(life, delay, f =>
            {
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.86, KeyTime.FromPercent(0.18)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
            });
            fade.Completed += (_, _) => _fx.Children.Remove(node);
            node.BeginAnimation(OpacityProperty, fade);
        }
    }

    /// <summary>恋ひ恋う縁：上下边缘优雅蜿蜒的朱红结缘丝线 + 暖金上升微尘。</summary>
    private void SenrenEnishiThread()
    {
        for (var side = 0; side < 2; side++)
        {
            var y = side == 0 ? 115 : 735;
            var curve = new PathGeometry();
            var fig = new PathFigure { StartPoint = new Point(0, 40), IsClosed = false };
            fig.Segments.Add(new BezierSegment(
                new Point(StageWidth * 0.28, side == 0 ? 95 : -15),
                new Point(StageWidth * 0.68, side == 0 ? -10 : 95),
                new Point(StageWidth, 40),
                true));
            curve.Figures.Add(fig);
            curve.Freeze();

            var thread = new Path
            {
                Width = StageWidth,
                Height = 90,
                Data = curve,
                Stroke = Freeze(new LinearGradientBrush
                {
                    StartPoint = new Point(0, 0.5),
                    EndPoint = new Point(1, 0.5),
                    GradientStops =
                    {
                        new GradientStop(Color.FromArgb(0x00, Crimson.R, Crimson.G, Crimson.B), 0),
                        new GradientStop(Color.FromArgb(0xD8, Crimson.R, Crimson.G, Crimson.B), 0.3),
                        new GradientStop(Color.FromArgb(0xF0, 0xFF, 0x9E, 0xB5), 0.5),
                        new GradientStop(Color.FromArgb(0xD8, Crimson.R, Crimson.G, Crimson.B), 0.7),
                        new GradientStop(Color.FromArgb(0x00, Crimson.R, Crimson.G, Crimson.B), 1)
                    }
                }),
                StrokeThickness = 1.6,
                Opacity = 0,
                IsHitTestVisible = false
            };
            Canvas.SetTop(thread, y);
            _fx.Children.Add(thread);

            var fade = Keys(3.2, side * 0.16, f =>
            {
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.58, KeyTime.FromPercent(0.24)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.46, KeyTime.FromPercent(0.68)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
            });
            fade.Completed += (_, _) => _fx.Children.Remove(thread);
            thread.BeginAnimation(OpacityProperty, fade);
        }

        for (var i = 0; i < 10; i++)
        {
            var size = 5 + _random.NextDouble() * 5;
            var dot = new Ellipse
            {
                Width = size,
                Height = size,
                Opacity = 0,
                IsHitTestVisible = false,
                Fill = FrozenRadialGlow(i % 2 == 0 ? Gold : Rose, centerWhite: true, peakAlpha: 0xE2)
            };
            Canvas.SetLeft(dot, 200 + _random.NextDouble() * (StageWidth - 400));
            Canvas.SetTop(dot, 480 + _random.NextDouble() * 320);
            var rise = new TranslateTransform();
            dot.RenderTransform = rise;
            _fx.Children.Add(dot);

            var life = 2.4 + _random.NextDouble() * 1.2;
            var delay = i * 0.1;
            rise.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(0, -(200 + _random.NextDouble() * 200), TimeSpan.FromSeconds(life))
                { BeginTime = TimeSpan.FromSeconds(delay), EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } });
            var fade = Keys(life, delay, f =>
            {
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0.75, KeyTime.FromPercent(0.22)));
                f.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
            });
            fade.Completed += (_, _) => _fx.Children.Remove(dot);
            dot.BeginAnimation(OpacityProperty, fade);
        }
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
        else if (_song == Song.Yakeochinai && now >= _freezeUntil && now >= _nextArcAt)
        {
            _nextArcAt = now + 5.5 + _random.NextDouble() * 3.0;
            LaunchCharlotteMeteor(0);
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

    /// <summary>真·羽毛（36×64）：非对称羽片分叉缺口、渐变羽身、微弯羽轴与顺曲率细羽枝。</summary>
    private static ImageSource BuildFeatherImage(Color midTone, Color rim, byte rimAlpha, bool light = false)
    {
        var group = new DrawingGroup();
        using (var dc = group.Open())
        {
            // 非对称鸟羽外轮廓：左窄右宽，带两处真实羽片分叉缺口，底部收进细羽根
            var vane = Geometry.Parse(
                "M 16.5,2.5 " +
                "C 22.0,6.0 27.5,14.5 27.8,24.5 L 24.4,26.2 L 27.4,28.8 " +
                "C 26.8,36.5 25.0,42.0 23.0,45.8 L 20.6,46.4 L 22.1,48.6 " +
                "C 20.8,51.2 19.6,53.2 18.6,54.2 " +
                "L 16.2,54.0 " +
                "C 14.2,50.5 11.8,45.0 10.6,38.0 L 12.6,36.2 L 10.0,34.5 " +
                "C 9.4,23.0 11.4,11.0 16.5,2.5 Z");
            vane.Freeze();

            var bodyBrush = Freeze(new LinearGradientBrush
            {
                StartPoint = new Point(0.18, 0.05),
                EndPoint = new Point(0.88, 0.92),
                GradientStops = light
                    ? new GradientStopCollection
                    {
                        new(Color.FromRgb(0xFF, 0xFF, 0xFF), 0),
                        new(midTone, 0.56),
                        new(Color.FromRgb(0xBA, 0xE6, 0xFD), 1)
                    }
                    : new GradientStopCollection
                    {
                        new(Color.FromRgb(0x0B, 0x0B, 0x14), 0),
                        new(midTone, 0.48),
                        new(Color.FromRgb(0x12, 0x12, 0x1E), 1)
                    }
            });
            dc.DrawGeometry(bodyBrush,
                new Pen(FrozenBrush(Color.FromArgb(rimAlpha, rim.R, rim.G, rim.B)), 0.85), vane);

            // 顺曲率弧弯的细羽枝，左右非对称错开
            var barbs = Geometry.Parse(
                "M 16.6,9 Q 21.5,11.5 24.4,15.5 M 16.7,15 Q 22.8,18.0 26.2,22.2 " +
                "M 16.9,22 Q 22.4,25.5 25.6,30.0 M 17.2,29 Q 22.2,32.5 25.2,37.0 " +
                "M 17.5,36 Q 21.4,39.5 23.4,43.5 M 17.7,43 Q 20.2,46.0 21.4,49.0 " +
                "M 16.6,10 Q 13.0,12.5 11.5,16.5 M 16.7,17 Q 12.6,19.5 10.7,23.8 " +
                "M 16.9,24 Q 12.8,26.8 10.4,31.0 M 17.2,32 Q 13.4,34.5 11.4,38.5 " +
                "M 17.5,40 Q 14.8,42.5 13.6,46.2");
            barbs.Freeze();
            dc.DrawGeometry(null,
                new Pen(FrozenBrush(Color.FromArgb((byte)(rimAlpha * 0.42), rim.R, rim.G, rim.B)), 0.55), barbs);

            // 底部几根微散羽根绒丝
            var fluff = Geometry.Parse("M 17.4,54 Q 14.5,56.5 12.6,55.5 M 18.0,55 Q 20.8,57.5 22.2,56.2");
            fluff.Freeze();
            dc.DrawGeometry(null,
                new Pen(FrozenBrush(Color.FromArgb((byte)(rimAlpha * 0.5), rim.R, rim.G, rim.B)), 0.55), fluff);

            // 微弯羽轴：从羽尖延伸至 62 处羽根
            var shaft = Geometry.Parse("M 16.5,4.0 Q 16.8,28.0 18.8,62.0");
            shaft.Freeze();
            var shaftBrush = Freeze(new LinearGradientBrush
            {
                StartPoint = new Point(0.5, 0),
                EndPoint = new Point(0.5, 1),
                GradientStops =
                {
                    new GradientStop(Color.FromArgb((byte)(rimAlpha * 0.65), rim.R, rim.G, rim.B), 0),
                    new GradientStop(Color.FromArgb((byte)(rimAlpha * 0.92), 0xFF, 0xFF, 0xFF), 0.58),
                    new GradientStop(Color.FromArgb((byte)(rimAlpha * 0.45), rim.R, rim.G, rim.B), 1)
                }
            });
            dc.DrawGeometry(null, new Pen(shaftBrush, 0.9), shaft);
        }

        group.Freeze();
        var image = new DrawingImage(group);
        image.Freeze();
        return image;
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

    private static T Freeze<T>(T obj) where T : Freezable
    {
        obj.Freeze();
        return obj;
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
