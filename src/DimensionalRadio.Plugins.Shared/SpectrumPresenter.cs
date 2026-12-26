// 频谱视觉树，照 AF Media Bar 的 SpectrumPresentationPolicy / SpectrumVisualFactory / SpectrumVisualSet
// 合并移植：几何常量和换算策略是一个类，形状工厂和绘制是一个类。
// 视觉树不拥有计时器或采样，只负责把显示值和峰值画到给定的 Canvas 上。
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;

namespace DimensionalRadio.Plugins.Shared;

/// <summary>频谱显示样式，供桌面频谱、媒体卡片与演出舞台共用。</summary>
internal enum SpectrumStyle
{
    Bars,
    Waveform,
    PixelBars,
    MirroredBars,
    Dots,
    Area,
    Round,
    Outline,
    Lines,
    Ghost,
    Lightning,
    Layers
}

/// <summary>
/// 样式名、枚举值和图示键的对照表。桌面频谱、媒体卡片、演出页的选项都从这里取，
/// 名字解析和选项清单不再各抄一份；新样式是从壁纸「潮汐听音室」的频谱画法里挑过来重写的。
/// 旧版样式名留在 Aliases 里，只用来认老配置，显示和保存一律走当前名。
/// </summary>
internal static class SpectrumStyleCatalog
{
    /// <summary>演出页和桌面频谱的默认样式：镜像柱（老配置里叫「对称柱状」，照样认）。</summary>
    public const string DefaultShowStyleName = "镜像柱";

    internal readonly record struct Entry(SpectrumStyle Style, string Name, string Glyph, string[] Aliases);

    public static readonly Entry[] Entries =
    [
        new(SpectrumStyle.Bars, "柱阵", "bars", ["柱状"]),
        new(SpectrumStyle.MirroredBars, DefaultShowStyleName, "symmetric", ["对称柱状"]),
        new(SpectrumStyle.PixelBars, "像素柱", "pixel", []),
        new(SpectrumStyle.Waveform, "声波", "wave", ["波形"]),
        new(SpectrumStyle.Dots, "光点", "dots", []),
        new(SpectrumStyle.Area, "峰面", "area", ["面积"]),
        new(SpectrumStyle.Round, "辉光柱", "round", ["圆头光柱"]),
        new(SpectrumStyle.Outline, "空心框", "outline", ["描边空心"]),
        new(SpectrumStyle.Lines, "细线", "lines", ["极简细线"]),
        new(SpectrumStyle.Ghost, "残影", "ghost", ["峰值残影"]),
        new(SpectrumStyle.Lightning, "电弧", "lightning", ["闪电折线"]),
        new(SpectrumStyle.Layers, "叠浪", "layers", ["三层频带"]),
    ];

    /// <summary>全部样式名，顺序就是设置页和演出页选项的顺序。</summary>
    public static string[] Names { get; } = [.. Entries.Select(entry => entry.Name)];

    /// <summary>枚举值对应的当前样式名；表里没有就返回空串。</summary>
    public static string NameOf(SpectrumStyle style)
    {
        foreach (var entry in Entries)
            if (entry.Style == style)
                return entry.Name;

        return string.Empty;
    }

    /// <summary>当前名和旧名都认，返回对应的样式枚举。</summary>
    public static bool TryParse(string? value, out SpectrumStyle style)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            var text = value.Trim();
            foreach (var entry in Entries)
            {
                if (string.Equals(entry.Name, text, StringComparison.Ordinal) ||
                    entry.Aliases.Any(alias => string.Equals(alias, text, StringComparison.Ordinal)))
                {
                    style = entry.Style;
                    return true;
                }
            }
        }

        style = default;
        return false;
    }

    /// <summary>把旧配置里的样式名归到当前名；认不出的原样返回，不在这一层兜底成某一种样式。</summary>
    public static string NormalizeName(string? value) =>
        TryParse(value, out var style) ? NameOf(style) : value ?? string.Empty;

    /// <summary>按样式名、旧名或图示键找图示键；都不认就返回空串。</summary>
    public static string GlyphFor(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            var text = value.Trim();
            foreach (var entry in Entries)
            {
                if (string.Equals(entry.Glyph, text, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(entry.Name, text, StringComparison.Ordinal) ||
                    entry.Aliases.Any(alias => string.Equals(alias, text, StringComparison.Ordinal)))
                    return entry.Glyph;
            }
        }

        return string.Empty;
    }

    /// <summary>柱高走合成线程 ScaleY 动画的样式：柱阵、镜像柱和辉光柱。</summary>
    public static bool UsesBarAnimation(SpectrumStyle style) =>
        style is SpectrumStyle.Bars or SpectrumStyle.MirroredBars or SpectrumStyle.Round;
}

/// <summary>频谱几何空间中的一个采样点。</summary>
internal readonly record struct SpectrumPoint(double X, double Y);

/// <summary>当前环境下的透明度、遮罩和峰值帽参数。桌面场景固定用装饰档。</summary>
internal readonly record struct SpectrumVisualTheme(
    bool UseMasks,
    bool ShowPeakMarkers,
    double BarBaseOpacity,
    double DotOpacity,
    double UnlitPixelOpacity)
{
    /// <summary>柱体透明度随电平从基础值升到 1，强信号更实。</summary>
    public double ResolveBarOpacity(float level)
    {
        var normalized = float.IsFinite(level) ? Math.Clamp(level, 0f, 1f) : 0f;
        return BarBaseOpacity + (1 - BarBaseOpacity) * normalized;
    }
}

/// <summary>频谱的几何与样式换算。柱宽柱距固定，高度来自设置，宽度完全由柱数决定。</summary>
internal static class SpectrumGeometry
{
    /// <summary>单根柱子的宽度；桌面看着够粗，圆角后呈胶囊形。</summary>
    public const double BarWidthDip = 5;

    /// <summary>相邻柱子之间的净间距。</summary>
    public const double BarGapDip = 2;

    /// <summary>柱体圆角，半径取半宽就是完整的胶囊。</summary>
    public const double BarCornerRadiusDip = BarWidthDip / 2;

    /// <summary>峰值帽高度。</summary>
    public const double PeakCapHeightDip = 2;

    public const double PeakCapCornerRadiusDip = PeakCapHeightDip / 2;

    /// <summary>光点直径。</summary>
    public const double DotDiameterDip = BarWidthDip;

    /// <summary>峰值点直径。</summary>
    public const double PeakDotDiameterDip = 2;

    /// <summary>柱距：柱宽加净间距。</summary>
    public const double BarPitchDip = BarWidthDip + BarGapDip;

    /// <summary>像素柱单个方块的高度。</summary>
    public const double PixelDotHeightDip = 3;

    /// <summary>像素柱相邻方块之间的净间距。</summary>
    public const double PixelDotGapDip = 2;

    /// <summary>像素柱未点亮方块的不透明度；不画背景分隔块，只显示点亮的方块。</summary>
    public const double UnlitPixelOpacity = 0;

    /// <summary>柱状图的最小柱高；静音时保留这一小段占住槽位。</summary>
    public const double MinimumBarHeightDip = 5;

    /// <summary>波形每两个控制点之间插入的细分段数。</summary>
    public const int WaveformSegmentsPerGap = 6;

    /// <summary>面积曲线每个频段之间只留直线段，峰值不被 Catmull-Rom 抹圆，对齐 audioMotion 的尖锐观感。</summary>
    public const int AreaSegmentsPerGap = 1;

    /// <summary>波形在垂直中线上下各自允许的最大振幅。</summary>
    public static double ResolveWaveformHalfHeightDip(double contentHeightDip) =>
        Math.Max(0, (contentHeightDip - 1) / 2);

    /// <summary>像素柱每列的方块数量。</summary>
    public static int ResolvePixelDotCount(double contentHeightDip) =>
        Math.Max(1, (int)((contentHeightDip + PixelDotGapDip) / (PixelDotHeightDip + PixelDotGapDip)));

    /// <summary>像素柱一列的实际高度。</summary>
    public static double ResolvePixelColumnHeightDip(double contentHeightDip) =>
        ResolvePixelDotCount(contentHeightDip) * (PixelDotHeightDip + PixelDotGapDip) - PixelDotGapDip;

    /// <summary>频谱内容区宽度；柱数为一时没有柱距。</summary>
    public static double CalculateContentWidthDip(int bandCount)
    {
        var count = Math.Max(1, bandCount);
        return count * BarWidthDip + (count - 1) * BarGapDip;
    }

    /// <summary>第 index 根柱子相对内容区左边界的偏移。</summary>
    public static double ResolveBarLeftDip(int index) => Math.Max(0, index) * BarPitchDip;

    /// <summary>
    /// 把归一化音量换算成柱子的纵向缩放。静音时返回最小柱高的比例而不是零，
    /// 暂停时才会留下固定的一小段。
    /// </summary>
    public static double ResolveBarScale(float value, int sensitivityPercent, double contentHeightDip)
    {
        var level = Math.Clamp(value * sensitivityPercent / 100f, 0f, 1f);
        var minHeight = contentHeightDip < 22
            ? Math.Min(MinimumBarHeightDip, Math.Max(2.0, contentHeightDip * 0.16))
            : MinimumBarHeightDip;
        var height = Math.Max(minHeight, contentHeightDip);
        return (minHeight + level * (height - minHeight)) / height;
    }

    /// <summary>把归一化音量换算成像素柱点亮的方块数，至少点亮一个。</summary>
    public static int ResolveLitPixelCount(float value, int sensitivityPercent, double contentHeightDip)
    {
        var level = Math.Clamp(value * sensitivityPercent / 100f, 0f, 1f);
        var dots = ResolvePixelDotCount(contentHeightDip);
        var lit = (int)Math.Round(level * dots, MidpointRounding.AwayFromZero);
        return Math.Clamp(lit, 1, dots);
    }

    /// <summary>像素柱第 dotIndex 个方块（自下而上）相对内容区上边界的偏移。</summary>
    public static double ResolvePixelDotTopDip(int dotIndex, double contentHeightDip)
    {
        var dots = ResolvePixelDotCount(contentHeightDip);
        var columnHeight = ResolvePixelColumnHeightDip(contentHeightDip);
        var index = Math.Clamp(dotIndex, 0, dots - 1);
        var verticalOffset = (contentHeightDip - columnHeight) / 2;
        return verticalOffset + (dots - 1 - index) * (PixelDotHeightDip + PixelDotGapDip);
    }

    /// <summary>波形样式的闭合轮廓：沿上缘向右，再镜像回左，围绕垂直中线对称。</summary>
    public static int WriteWaveformOutline(ReadOnlySpan<float> bands, int sensitivityPercent,
        double contentHeightDip, Span<SpectrumPoint> destination, double? spanWidthDip = null)
    {
        if (bands.Length < 2) return 0;

        var length = 2 * (WaveformSegmentsPerGap * (bands.Length - 1) + 1);
        if (destination.Length < length) throw new ArgumentException("波形轮廓缓冲太小。");

        var count = bands.Length;
        var height = double.IsFinite(contentHeightDip) ? Math.Max(0, contentHeightDip) : 0;
        var maximumHalfHeight = ResolveWaveformHalfHeightDip(height);
        var centre = height / 2;
        var totalWidth = spanWidthDip ?? (count * BarWidthDip + (count - 1) * BarGapDip);
        var step = totalWidth / (count - 1);
        var segments = WaveformSegmentsPerGap * (count - 1);
        WriteTopCurve(bands, sensitivityPercent, centre, maximumHalfHeight, step, WaveformSegmentsPerGap,
            destination[..(segments + 1)]);
        for (var index = 0; index <= segments; index++)
        {
            var point = destination[index];
            destination[length - 1 - index] = new SpectrumPoint(point.X, 2 * centre - point.Y);
        }

        return length;
    }

    /// <summary>面积样式的闭合轮廓：左基线 → 平滑上缘 → 右基线。单柱退化为顶边水平的矩形。</summary>
    public static int WriteAreaOutline(ReadOnlySpan<float> bands, int sensitivityPercent,
        double contentHeightDip, Span<SpectrumPoint> destination, double? spanWidthDip = null)
    {
        if (bands.Length == 0) return 0;

        var length = CalculateAreaPointCount(bands.Length);
        if (destination.Length < length) throw new ArgumentException("面积轮廓缓冲太小。");

        var count = bands.Length;
        var height = double.IsFinite(contentHeightDip) ? Math.Max(0, contentHeightDip) : 0;
        if (count == 1)
        {
            var top = height - ResolveLevel(bands[0], sensitivityPercent) * height;
            var singleWidth = spanWidthDip ?? BarWidthDip;
            destination[0] = new SpectrumPoint(0, height);
            destination[1] = new SpectrumPoint(0, top);
            destination[2] = new SpectrumPoint(singleWidth, top);
            destination[3] = new SpectrumPoint(singleWidth, height);
            return 4;
        }

        var totalWidth = spanWidthDip ?? (count * BarWidthDip + (count - 1) * BarGapDip);
        var step = totalWidth / (count - 1);
        var segments = AreaSegmentsPerGap * (count - 1);
        destination[0] = new SpectrumPoint(0, height);
        WriteTopCurve(bands, sensitivityPercent, height, height, step, AreaSegmentsPerGap,
            destination.Slice(1, segments + 1));
        destination[length - 1] = new SpectrumPoint((count - 1) * step, height);
        return length;
    }

    /// <summary>面积轮廓的点数；单柱为四个角点。</summary>
    public static int CalculateAreaPointCount(int bandCount)
    {
        var count = Math.Max(1, bandCount);
        return count == 1 ? 4 : AreaSegmentsPerGap * (count - 1) + 3;
    }

    /// <summary>频谱样式是否以垂直中线为对称轴。</summary>
    public static bool IsSymmetric(SpectrumStyle style) =>
        style is SpectrumStyle.Waveform or SpectrumStyle.MirroredBars;

    /// <summary>光点中心相对内容区上边界的纵向位置；静音时保留一个离底的槽位。</summary>
    public static double ResolveDotCenterYDip(float value, int sensitivityPercent, double contentHeightDip,
        double dotDiameterDip)
    {
        var level = float.IsFinite(value) ? Math.Clamp(value * sensitivityPercent / 100f, 0f, 1f) : 0f;
        var height = double.IsFinite(contentHeightDip) ? Math.Max(0, contentHeightDip) : 0;
        var radius = dotDiameterDip / 2;
        var usable = Math.Max(0, height - dotDiameterDip);
        return Math.Clamp(radius + (1 - level) * usable, Math.Min(radius, height / 2),
            Math.Max(height / 2, height - radius));
    }

    /// <summary>峰值帽中心相对内容区上边界的纵向位置；对称样式上下各一个。</summary>
    public static double ResolvePeakCapCenterYDip(float value, int sensitivityPercent, double contentHeightDip,
        double capHeightDip, bool symmetric, bool bottom)
    {
        var scale = ResolveBarScale(value, sensitivityPercent, contentHeightDip);
        var center = symmetric
            ? contentHeightDip * (bottom ? 1 + scale : 1 - scale) / 2
            : contentHeightDip * (1 - scale);
        return Math.Clamp(center - capHeightDip / 2, 0, Math.Max(0, contentHeightDip - capHeightDip));
    }

    /// <summary>波形轮廓的点数；长度只由柱数决定，控制端可以一次分配、逐帧原地改写。</summary>
    public static int CalculateWaveformPointCount(int bandCount)
    {
        var count = Math.Max(2, bandCount);
        return 2 * (WaveformSegmentsPerGap * (count - 1) + 1);
    }

    /// <summary>Catmull-Rom 写上缘曲线，控制点取相邻频段的电平。</summary>
    private static void WriteTopCurve(ReadOnlySpan<float> bands, int sensitivityPercent, double baseline,
        double amplitudeRange, double step, int segmentsPerGap, Span<SpectrumPoint> destination)
    {
        var count = bands.Length;
        var segments = segmentsPerGap * (count - 1);
        for (var segment = 0; segment < count - 1; segment++)
        {
            var p0 = ResolveLevel(bands[Math.Max(0, segment - 1)], sensitivityPercent) * amplitudeRange;
            var p1 = ResolveLevel(bands[segment], sensitivityPercent) * amplitudeRange;
            var p2 = ResolveLevel(bands[segment + 1], sensitivityPercent) * amplitudeRange;
            var p3 = ResolveLevel(bands[Math.Min(count - 1, segment + 2)], sensitivityPercent) * amplitudeRange;
            for (var stepIndex = 0; stepIndex < segmentsPerGap; stepIndex++)
            {
                var t = stepIndex / (double)segmentsPerGap;
                var y = 0.5 * ((2 * p1) +
                               (-p0 + p2) * t +
                               (2 * p0 - 5 * p1 + 4 * p2 - p3) * t * t +
                               (-p0 + 3 * p1 - 3 * p2 + p3) * t * t * t);
                var index = segment * segmentsPerGap + stepIndex;
                destination[index] = new SpectrumPoint((segment + t) * step, baseline - Math.Clamp(y, 0, amplitudeRange));
            }
        }

        destination[segments] = new SpectrumPoint(
            (count - 1) * step,
            baseline - ResolveLevel(bands[count - 1], sensitivityPercent) * amplitudeRange);
    }

    private static double ResolveLevel(float value, int sensitivityPercent) =>
        float.IsFinite(value) ? Math.Clamp(value * sensitivityPercent / 100f, 0f, 1f) : 0f;
}

/// <summary>创建无计时器、无订阅的频谱视觉元素。</summary>
internal static class SpectrumVisualFactory
{
    internal static (Border Bar, ScaleTransform Scale) CreateBar(int index, double height, SpectrumStyle style,
        Brush foreground, double initialScale, double widthDip = SpectrumGeometry.BarWidthDip, double? leftDip = null)
    {
        var scale = new ScaleTransform(1, initialScale);
        var bar = new Border
        {
            Background = foreground,
            // 辉光柱只圆顶、底部平；其余柱状样式整根是胶囊
            CornerRadius = style == SpectrumStyle.Round
                ? new CornerRadius(widthDip / 2, widthDip / 2, 0, 0)
                : new CornerRadius(widthDip / 2),
            Width = widthDip,
            Height = height,
            // 普通柱从底部往上长，对称柱从中线往两边长。
            RenderTransformOrigin = SpectrumGeometry.IsSymmetric(style) ? new Point(.5, .5) : new Point(.5, 1),
            RenderTransform = scale,
            IsHitTestVisible = false
        };
        Canvas.SetLeft(bar, leftDip ?? SpectrumGeometry.ResolveBarLeftDip(index));
        Canvas.SetTop(bar, 0);
        return (bar, scale);
    }

    internal static Border CreatePeakCap(Brush foreground, double widthDip = SpectrumGeometry.BarWidthDip) => new()
    {
        Background = foreground,
        Width = widthDip,
        Height = SpectrumGeometry.PeakCapHeightDip,
        CornerRadius = new CornerRadius(SpectrumGeometry.PeakCapCornerRadiusDip),
        IsHitTestVisible = false,
        Opacity = 0,
        RenderTransform = new TranslateTransform()
    };

    internal static Ellipse CreateDot(double diameter, Brush foreground) => new()
    {
        Width = diameter,
        Height = diameter,
        Fill = foreground,
        IsHitTestVisible = false,
        RenderTransform = new TranslateTransform()
    };

    internal static Border CreatePixel(Brush foreground,
        double widthDip = SpectrumGeometry.BarWidthDip) => new()
    {
        Background = foreground,
        CornerRadius = new CornerRadius(.5),
        Width = widthDip,
        Height = SpectrumGeometry.PixelDotHeightDip,
        Opacity = SpectrumGeometry.UnlitPixelOpacity,
        IsHitTestVisible = false
    };

    internal static (PathGeometry Geometry, PolyLineSegment Segment) CreateWaveform(ReadOnlySpan<SpectrumPoint> outline)
    {
        var points = new PointCollection(outline.Length);
        foreach (var point in outline) points.Add(new Point(point.X, point.Y));

        var segment = new PolyLineSegment { Points = points };
        var figure = new PathFigure { StartPoint = points[0], IsClosed = true, IsFilled = true };
        figure.Segments.Add(segment);
        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        return (geometry, segment);
    }

    /// <summary>透明渐变遮罩；只改变同一前景色的 alpha，不引入新颜色。</summary>
    internal static LinearGradientBrush CreateAlphaMask(double topOpacity, double bottomOpacity)
    {
        var mask = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        mask.GradientStops.Add(new GradientStop(
            Color.FromArgb((byte)Math.Round(Math.Clamp(topOpacity, 0, 1) * 255), 0, 0, 0), 0));
        mask.GradientStops.Add(new GradientStop(
            Color.FromArgb((byte)Math.Round(Math.Clamp(bottomOpacity, 0, 1) * 255), 0, 0, 0), 1));
        return mask;
    }

    private static readonly IEasingFunction SharedEaseOut = CreateFrozenEaseOut();

    private static IEasingFunction CreateFrozenEaseOut()
    {
        var ease = new PowerEase { EasingMode = EasingMode.EaseOut, Power = 3 };
        ease.Freeze();
        return ease;
    }

    internal static IEasingFunction CreateEaseOut() => SharedEaseOut;
}

/// <summary>
/// 一种频谱样式的视觉树。柱状图走 WPF 合成线程的 ScaleY 动画，其它样式按帧改值；
/// 面积和波形套透明遮罩（顶实底淡），高对比或关掉装饰时移除遮罩恢复实心。
/// </summary>
internal sealed class SpectrumVisualSet
{
    private const int GhostLineCount = 3;
    private const int LayerCurveSubdivisions = 4;
    /// <summary>辉光柱四周给自己光晕留的边，柱子和峰值帽都缩进这块里画，模糊才不会被画布边界切掉。</summary>
    private const double RoundGlowInset = 6;
    /// <summary>残影自己的峰值下落速度（单位/秒）：连续滑落，没有"峰值帽"那套 0.45 秒保持。</summary>
    private const float GhostPeakFallPerSecond = 0.7f;
    private static readonly (double Low, double High)[] LayerRanges = [(0, 0.34), (0.22, 0.74), (0.58, 1)];
    private static readonly double[] LayerAlphas = [0.92, 0.66, 0.44];

    private readonly Canvas _host;
    private readonly SpectrumStyle _style;
    private readonly int _bandCount;
    private readonly double _height;
    private readonly int _sensitivityPercent;
    private readonly bool _showPeakMarkers;
    private readonly double? _spanWidthDip;
    private readonly List<BarVisual> _bars = [];
    private readonly List<PixelVisual> _pixels = [];
    private readonly List<DotVisual> _dots = [];
    private readonly List<OutlineVisual> _outlines = [];
    private readonly List<Border> _lineBars = [];
    private readonly List<GhostVisual> _ghosts = [];
    private readonly List<BezierSegment> _lightningCurves = [];
    private readonly List<LayerVisual> _layers = [];
    private readonly float[] _lastLevels;
    private readonly float[] _lastPeaks;
    /// <summary>残影自己的下坠峰值，不借跟随器的峰值帽状态。</summary>
    private readonly float[] _ghostPeaks;
    private long _ghostLastTimestamp;
    private Canvas? _neonOuter;
    private Canvas? _neonInner;
    private Path? _curve;
    private PolyLineSegment? _curveSegment;
    private SpectrumPoint[] _curveOutline = [];
    private Path? _lightning;
    private PathFigure? _lightningFigure;
    private SpectrumPoint[] _layerUpper = [];
    private SpectrumPoint[] _layerLower = [];
    private Brush _foreground = Brushes.White;
    private SpectrumVisualTheme _theme;

    internal SpectrumVisualSet(Canvas host, SpectrumStyle style, int bandCount, double height,
        Brush foreground, SpectrumVisualTheme theme, int sensitivityPercent, bool showPeakMarkers,
        double? spanWidthDip = null)
    {
        _host = host;
        _style = style;
        _bandCount = Math.Max(1, bandCount);
        _height = Math.Max(0, height);
        _sensitivityPercent = sensitivityPercent;
        _showPeakMarkers = showPeakMarkers;
        _spanWidthDip = spanWidthDip;
        _theme = theme;
        _lastLevels = new float[_bandCount];
        _lastPeaks = new float[_bandCount];
        _ghostPeaks = new float[_bandCount];
        Build();
        ApplyForeground(foreground, theme);
    }

    /// <summary>柱状类样式实际拿来画柱子的高度；辉光柱上下各缩 RoundGlowInset，给光晕留位置。</summary>
    private double BarLayoutHeight => _style == SpectrumStyle.Round ? Math.Max(1, _height - RoundGlowInset * 2) : _height;

    /// <summary>残影自己的峰值是否已经落干净；其它样式恒为真，宿主据此决定能不能停帧。</summary>
    internal bool IsSettled
    {
        get
        {
            if (_style != SpectrumStyle.Ghost) return true;
            foreach (var peak in _ghostPeaks)
                if (peak > 0.01f)
                    return false;

            return true;
        }
    }

    /// <summary>把显示值画到视觉树；柱状图可选择交给合成线程动画。</summary>
    internal void ApplyLevels(ReadOnlySpan<float> levels, bool animate, TimeSpan animationDuration = default)
    {
        Array.Clear(_lastLevels);
        levels[..Math.Min(levels.Length, _bandCount)].CopyTo(_lastLevels);
        switch (_style)
        {
            case SpectrumStyle.Bars:
            case SpectrumStyle.MirroredBars:
            case SpectrumStyle.Round:
                var layoutHeight = BarLayoutHeight;
                for (var index = 0; index < _bars.Count; index++)
                {
                    var level = ResolveLevel(levels, index);
                    var bar = _bars[index];
                    bar.Apply(SpectrumGeometry.ResolveBarScale(level, _sensitivityPercent, layoutHeight),
                        animate, animationDuration);
                    bar.Bar.Opacity = _theme.ResolveBarOpacity(level);
                }

                break;
            case SpectrumStyle.PixelBars:
                for (var index = 0; index < _pixels.Count; index++)
                {
                    var level = ResolveLevel(levels, index);
                    var lit = SpectrumGeometry.ResolveLitPixelCount(level, _sensitivityPercent, _height);
                    var column = _pixels[index];
                    var opacity = _theme.ResolveBarOpacity(level);
                    for (var dotIndex = 0; dotIndex < column.Blocks.Count; dotIndex++)
                        column.Blocks[dotIndex].Opacity = dotIndex < lit ? opacity : _theme.UnlitPixelOpacity;
                }

                break;
            case SpectrumStyle.Waveform:
                ApplyCurve(levels, area: false);
                break;
            case SpectrumStyle.Area:
                ApplyCurve(levels, area: true);
                break;
            case SpectrumStyle.Dots:
                for (var index = 0; index < _dots.Count; index++)
                {
                    var level = ResolveLevel(levels, index);
                    var dot = _dots[index];
                    dot.DotTransform.Y = SpectrumGeometry.ResolveDotCenterYDip(
                        level, _sensitivityPercent, _height, SpectrumGeometry.DotDiameterDip) -
                        SpectrumGeometry.DotDiameterDip / 2;
                    dot.Dot.Opacity = _theme.DotOpacity;
                }

                break;
            case SpectrumStyle.Outline:
                ApplyOutlines(levels);
                break;
            case SpectrumStyle.Lines:
                ApplyLines(levels);
                break;
            case SpectrumStyle.Ghost:
                ApplyGhost(levels);
                break;
            case SpectrumStyle.Lightning:
                ApplyLightning(levels);
                break;
            case SpectrumStyle.Layers:
                ApplyLayers();
                break;
        }
    }

    /// <summary>把峰值帽或峰值点画到视觉树；设置关掉时整组隐藏。</summary>
    internal void ApplyPeaks(ReadOnlySpan<float> peaks)
    {
        Array.Clear(_lastPeaks);
        peaks[..Math.Min(peaks.Length, _bandCount)].CopyTo(_lastPeaks);
        var show = _theme.ShowPeakMarkers && _showPeakMarkers;
        switch (_style)
        {
            case SpectrumStyle.Bars:
            case SpectrumStyle.MirroredBars:
            case SpectrumStyle.Round:
                var layoutHeight = BarLayoutHeight;
                for (var index = 0; index < _bars.Count; index++)
                {
                    var peak = ResolveLevel(peaks, index);
                    var bar = _bars[index];
                    var visible = show && peak > SpectrumMotion.FollowerTolerance;
                    ApplyCap(bar.TopCap, bar.TopTransform, visible,
                        SpectrumGeometry.ResolvePeakCapCenterYDip(peak, _sensitivityPercent, layoutHeight,
                            SpectrumGeometry.PeakCapHeightDip, bottom: false,
                            symmetric: _style == SpectrumStyle.MirroredBars));
                    ApplyCap(bar.BottomCap, bar.BottomTransform, visible,
                        SpectrumGeometry.ResolvePeakCapCenterYDip(peak, _sensitivityPercent, layoutHeight,
                            SpectrumGeometry.PeakCapHeightDip, bottom: true,
                            symmetric: _style == SpectrumStyle.MirroredBars));
                }

                break;
            case SpectrumStyle.PixelBars:
                for (var index = 0; index < _pixels.Count; index++)
                {
                    var peak = ResolveLevel(peaks, index);
                    var column = _pixels[index];
                    var visible = show && peak > SpectrumMotion.FollowerTolerance;
                    column.Peak.Opacity = visible ? 1 : 0;
                    if (visible)
                    {
                        var lit = SpectrumGeometry.ResolveLitPixelCount(peak, _sensitivityPercent, _height);
                        column.PeakTransform.Y = SpectrumGeometry.ResolvePixelDotTopDip(
                            Math.Max(0, lit - 1), _height);
                    }
                }

                break;
            case SpectrumStyle.Dots:
                for (var index = 0; index < _dots.Count; index++)
                {
                    var peak = ResolveLevel(peaks, index);
                    var dot = _dots[index];
                    var visible = show && peak > SpectrumMotion.FollowerTolerance;
                    dot.Peak.Opacity = visible ? 0.65 : 0;
                    if (visible)
                    {
                        dot.PeakTransform.Y = SpectrumGeometry.ResolveDotCenterYDip(
                            peak, _sensitivityPercent, _height, SpectrumGeometry.PeakDotDiameterDip) -
                            SpectrumGeometry.PeakDotDiameterDip / 2;
                    }
                }

                break;
            case SpectrumStyle.Ghost:
                // 残影自己维护下坠峰值并在 ApplyLevels 里画，不借跟随器的峰值帽
                break;
        }
    }

    /// <summary>更新前景与主题；关掉遮罩就恢复实心形状。</summary>
    internal void ApplyForeground(Brush foreground, SpectrumVisualTheme theme)
    {
        _foreground = foreground;
        _theme = theme;
        // 辉光柱用上实下透的渐变当灯管，其它柱状样式直接用前景色
        var barBrush = _style == SpectrumStyle.Round ? CreateNeonBrush(foreground) : foreground;
        for (var index = 0; index < _bars.Count; index++)
        {
            var bar = _bars[index];
            bar.Bar.Background = barBrush;
            if (bar.TopCap is not null) bar.TopCap.Background = foreground;
            if (bar.BottomCap is not null) bar.BottomCap.Background = foreground;
            bar.Bar.Opacity = theme.ResolveBarOpacity(_lastLevels[index]);
        }

        if (_style == SpectrumStyle.Round) ApplyNeonGlow(foreground);

        for (var index = 0; index < _pixels.Count; index++)
        {
            var column = _pixels[index];
            foreach (var block in column.Blocks) block.Background = foreground;

            column.Peak.Background = foreground;
            var level = ResolveLevel(_lastLevels, index);
            var lit = SpectrumGeometry.ResolveLitPixelCount(level, _sensitivityPercent, _height);
            var opacity = theme.ResolveBarOpacity(level);
            for (var dotIndex = 0; dotIndex < column.Blocks.Count; dotIndex++)
                column.Blocks[dotIndex].Opacity = dotIndex < lit ? opacity : theme.UnlitPixelOpacity;
        }

        foreach (var dot in _dots)
        {
            dot.Dot.Fill = foreground;
            dot.Peak.Fill = foreground;
            dot.Dot.Opacity = theme.DotOpacity;
        }

        if (_curve is not null)
        {
            _curve.Fill = foreground;
            _curve.Stroke = foreground;
            _curve.StrokeThickness = _style == SpectrumStyle.Area ? 0.8 : 0.5;
            // 面积与波形统一遵循"幅度越高越不透明"：面积顶缘更实，波形上下缘更实、中线更淡。
            _curve.OpacityMask = theme.UseMasks
                ? _style == SpectrumStyle.Area
                    ? SpectrumVisualFactory.CreateAlphaMask(0.92, 0.25)
                    : CreateRibbonMask()
                : null;
        }

        foreach (var outline in _outlines)
        {
            outline.Frame.BorderBrush = foreground;
            outline.Cap.Background = foreground;
        }

        foreach (var line in _lineBars) line.Background = foreground;

        if (_ghosts.Count > 0)
        {
            foreach (var ghost in _ghosts)
            {
                ghost.Body.Background = foreground;
                ghost.Trail.Background = foreground;
                ghost.Peak.Background = foreground;
                foreach (var glow in ghost.Glows) glow.Background = foreground;
            }
        }

        if (_lightning is not null) _lightning.Stroke = foreground;

        foreach (var layer in _layers)
        {
            layer.Fill.Fill = foreground;
            layer.Stroke.Stroke = foreground;
        }

        ApplyPeaks(_lastPeaks);
    }

    /// <summary>把视觉树恢复到静音槽位。</summary>
    internal void Clear()
    {
        Array.Clear(_lastLevels);
        Array.Clear(_lastPeaks);
        // 残影的自有峰值不跟着清会和静音帧打架，直接归零、下次采样重新计时
        Array.Clear(_ghostPeaks);
        _ghostLastTimestamp = 0;
        ApplyLevels(_lastLevels, animate: false);
        ApplyPeaks(_lastPeaks);
    }

    private void Build()
    {
        switch (_style)
        {
            case SpectrumStyle.Bars:
            case SpectrumStyle.MirroredBars:
            case SpectrumStyle.Round:
                BuildBars();
                break;
            case SpectrumStyle.PixelBars:
                BuildPixels();
                break;
            case SpectrumStyle.Waveform:
            case SpectrumStyle.Area:
                BuildCurve();
                break;
            case SpectrumStyle.Dots:
                BuildDots();
                break;
            case SpectrumStyle.Outline:
                BuildOutlines();
                break;
            case SpectrumStyle.Lines:
                BuildLines();
                break;
            case SpectrumStyle.Ghost:
                BuildGhosts();
                break;
            case SpectrumStyle.Lightning:
                BuildLightning();
                break;
            case SpectrumStyle.Layers:
                BuildLayers();
                break;
        }
    }

    private void BuildBars()
    {
        var isNeon = _style == SpectrumStyle.Round;
        var layoutHeight = BarLayoutHeight;
        var inset = isNeon ? RoundGlowInset : 0;
        var totalWidth = _spanWidthDip ?? SpectrumGeometry.CalculateContentWidthDip(_bandCount);
        var initialScale = SpectrumGeometry.ResolveBarScale(0, _sensitivityPercent, layoutHeight);

        double pitch, barWidth;
        if (isNeon)
        {
            // 辉光柱比柱阵窄一档，四周缩进一圈给光晕：柱子和光晕都落在总宽里面，不被画布边界切掉
            pitch = (totalWidth - inset * 2) / _bandCount;
            barWidth = Math.Clamp(pitch * 0.5, 2.2, 7.0);
        }
        else
        {
            pitch = _spanWidthDip is { } span ? span / _bandCount : SpectrumGeometry.BarPitchDip;
            barWidth = _spanWidthDip is not null
                ? Math.Clamp(pitch * 0.48, 2.0, 14.0)
                : SpectrumGeometry.BarWidthDip;
        }

        // 辉光柱套两层画布：内层贴边的细光，外层大范围柔光；其它柱状样式直接画在宿主画布上
        Canvas target = _host;
        if (isNeon)
        {
            _neonInner = new Canvas
            {
                Width = totalWidth,
                Height = _height,
                IsHitTestVisible = false,
                Effect = CreateGlow(_foreground, blurRadius: 4, opacity: 0.9)
            };
            _neonOuter = new Canvas
            {
                Width = totalWidth,
                Height = _height,
                IsHitTestVisible = false,
                Effect = CreateGlow(_foreground, blurRadius: 14, opacity: 0.5)
            };
            _neonOuter.Children.Add(_neonInner);
            _host.Children.Add(_neonOuter);
            target = _neonInner;
        }

        for (var index = 0; index < _bandCount; index++)
        {
            var left = isNeon
                ? inset + index * pitch + (pitch - barWidth) / 2
                : _spanWidthDip is not null
                    ? index * pitch + (pitch - barWidth) / 2
                    : SpectrumGeometry.ResolveBarLeftDip(index);
            var (bar, scale) = SpectrumVisualFactory.CreateBar(index, layoutHeight, _style, _foreground, initialScale, barWidth, left);
            if (isNeon) Canvas.SetTop(bar, inset);
            target.Children.Add(bar);
            var top = SpectrumVisualFactory.CreatePeakCap(_foreground, barWidth);
            Canvas.SetLeft(top, left);
            if (isNeon) Canvas.SetTop(top, inset);
            target.Children.Add(top);
            Border? bottom = null;
            if (_style == SpectrumStyle.MirroredBars)
            {
                bottom = SpectrumVisualFactory.CreatePeakCap(_foreground, barWidth);
                Canvas.SetLeft(bottom, left);
                target.Children.Add(bottom);
            }

            _bars.Add(new BarVisual(bar, scale, top, (TranslateTransform)top.RenderTransform,
                bottom, bottom?.RenderTransform as TranslateTransform));
        }
    }

    private void BuildPixels()
    {
        var dotCount = SpectrumGeometry.ResolvePixelDotCount(_height);
        var pitch = _spanWidthDip is { } span ? span / _bandCount : SpectrumGeometry.BarPitchDip;
        var blockWidth = _spanWidthDip is not null
            ? Math.Clamp(pitch * 0.62, 2.5, 16.0)
            : SpectrumGeometry.BarWidthDip;

        for (var index = 0; index < _bandCount; index++)
        {
            var left = _spanWidthDip is not null
                ? index * pitch + (pitch - blockWidth) / 2
                : SpectrumGeometry.ResolveBarLeftDip(index);
            var blocks = new List<Border>(dotCount);
            for (var dotIndex = 0; dotIndex < dotCount; dotIndex++)
            {
                var block = SpectrumVisualFactory.CreatePixel(_foreground, blockWidth);
                _host.Children.Add(block);
                Canvas.SetLeft(block, left);
                Canvas.SetTop(block, SpectrumGeometry.ResolvePixelDotTopDip(dotIndex, _height));
                blocks.Add(block);
            }

            var peak = SpectrumVisualFactory.CreatePeakCap(_foreground, blockWidth);
            Canvas.SetLeft(peak, left);
            _host.Children.Add(peak);
            _pixels.Add(new PixelVisual(blocks, peak, (TranslateTransform)peak.RenderTransform));
        }
    }

    private void BuildDots()
    {
        var pitch = _spanWidthDip is { } span ? span / _bandCount : SpectrumGeometry.BarPitchDip;
        var dotDiameter = _spanWidthDip is not null
            ? Math.Clamp(pitch * 0.36, 3.5, 10.0)
            : SpectrumGeometry.DotDiameterDip;
        for (var index = 0; index < _bandCount; index++)
        {
            var left = _spanWidthDip is not null
                ? index * pitch + (pitch - dotDiameter) / 2
                : SpectrumGeometry.ResolveBarLeftDip(index) +
                  (SpectrumGeometry.BarWidthDip - SpectrumGeometry.DotDiameterDip) / 2;
            var dot = SpectrumVisualFactory.CreateDot(dotDiameter, _foreground);
            Canvas.SetLeft(dot, left);
            Canvas.SetTop(dot, 0);
            _host.Children.Add(dot);
            var peakLeft = _spanWidthDip is not null
                ? index * pitch + (pitch - SpectrumGeometry.PeakDotDiameterDip) / 2
                : SpectrumGeometry.ResolveBarLeftDip(index) +
                  (SpectrumGeometry.BarWidthDip - SpectrumGeometry.PeakDotDiameterDip) / 2;
            var peak = SpectrumVisualFactory.CreateDot(SpectrumGeometry.PeakDotDiameterDip, _foreground);
            Canvas.SetLeft(peak, peakLeft);
            Canvas.SetTop(peak, 0);
            peak.Opacity = 0;
            _host.Children.Add(peak);
            _dots.Add(new DotVisual(dot, (TranslateTransform)dot.RenderTransform,
                peak, (TranslateTransform)peak.RenderTransform));
        }
    }

    /// <summary>没有指定总宽时按柱距铺，指定了就按总宽均分，一列占一格。</summary>
    private double ResolvePitch() => _spanWidthDip is { } span ? span / _bandCount : SpectrumGeometry.BarPitchDip;

    /// <summary>柱状类样式的柱宽：默认是标准柱宽，铺满总宽时按格宽的 48% 收窄，跟柱状保持一致。</summary>
    private double ResolveBandWidth()
    {
        if (_spanWidthDip is not { } span) return SpectrumGeometry.BarWidthDip;
        return Math.Clamp(span / _bandCount * 0.48, 2.0, 14.0);
    }

    /// <summary>第 index 根柱子的左边缘，柱宽不同也能在格子里居中。</summary>
    private double ResolveBandLeft(int index, double width)
    {
        if (_spanWidthDip is not null)
        {
            var pitch = ResolvePitch();
            return index * pitch + (pitch - width) / 2;
        }

        return SpectrumGeometry.ResolveBarLeftDip(index) + (SpectrumGeometry.BarWidthDip - width) / 2;
    }

    private static Border CreateBlock(Brush foreground, double width, double height, double radius = 0) => new()
    {
        Background = foreground,
        Width = width,
        Height = height,
        CornerRadius = new CornerRadius(radius),
        IsHitTestVisible = false
    };

    /// <summary>光晕用的投影颜色：实色取本身，渐变取第一段，别的退回白色。</summary>
    private static Color ResolveGlowColor(Brush foreground) => foreground switch
    {
        SolidColorBrush solid => solid.Color,
        GradientBrush gradient when gradient.GradientStops.Count > 0 => gradient.GradientStops[0].Color,
        _ => Colors.White
    };

    /// <summary>零偏移的柔光投影。辉光柱套两层：内层贴着灯管、外层大范围散开。</summary>
    private static DropShadowEffect CreateGlow(Brush foreground, double blurRadius, double opacity) => new()
    {
        Color = ResolveGlowColor(foreground),
        ShadowDepth = 0,
        Direction = 0,
        BlurRadius = blurRadius,
        Opacity = opacity,
        RenderingBias = RenderingBias.Quality
    };

    /// <summary>辉光柱的灯管色：顶实（全不透明）到底部只剩两成多，跟实心柱一眼分开。</summary>
    private static Brush CreateNeonBrush(Brush foreground)
    {
        if (foreground is not SolidColorBrush solid) return foreground;

        var color = solid.Color;
        var brush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        brush.GradientStops.Add(new GradientStop(color, 0));
        brush.GradientStops.Add(new GradientStop(
            Color.FromArgb((byte)Math.Round(color.A * 0.66), color.R, color.G, color.B), 0.55));
        brush.GradientStops.Add(new GradientStop(
            Color.FromArgb((byte)Math.Round(color.A * 0.22), color.R, color.G, color.B), 1));
        brush.Freeze();
        return brush;
    }

    /// <summary>前景色换了，两层光晕的颜色跟着换。</summary>
    private void ApplyNeonGlow(Brush foreground)
    {
        var color = ResolveGlowColor(foreground);
        if (_neonInner?.Effect is DropShadowEffect inner) inner.Color = color;
        if (_neonOuter?.Effect is DropShadowEffect outer) outer.Color = color;
    }

    /// <summary>空心框：一列一个只描边框的矩形，顶上压一条实心帽。</summary>
    private void BuildOutlines()
    {
        var width = ResolveBandWidth();
        for (var index = 0; index < _bandCount; index++)
        {
            var left = ResolveBandLeft(index, width);
            var frame = new Border
            {
                Width = width,
                BorderThickness = new Thickness(1),
                BorderBrush = _foreground,
                Background = Brushes.Transparent,
                IsHitTestVisible = false
            };
            var cap = CreateBlock(_foreground, width + 2, 2, 1);
            var capTransform = new TranslateTransform();
            cap.RenderTransform = capTransform;
            Canvas.SetLeft(frame, left);
            Canvas.SetLeft(cap, left - 1);
            Canvas.SetTop(cap, 0);
            _host.Children.Add(frame);
            _host.Children.Add(cap);
            _outlines.Add(new OutlineVisual(frame, cap, capTransform));
        }
    }

    private void ApplyOutlines(ReadOnlySpan<float> levels)
    {
        var floorY = _height - 3;
        var usable = Math.Max(0, _height - 7);
        for (var index = 0; index < _outlines.Count; index++)
        {
            var level = ResolveLevel(levels, index);
            var top = floorY - Math.Max(2, level * usable);
            var height = Math.Max(1, floorY - top);
            var visual = _outlines[index];
            if (Math.Abs(visual.LastHeight - height) > 0.25)
            {
                visual.Frame.Height = height;
                Canvas.SetTop(visual.Frame, top);
                visual.LastHeight = height;
            }
            visual.Frame.Opacity = 0.42 + 0.5 * level;
            visual.CapTransform.Y = Math.Max(0, top - 1);
            visual.Cap.Opacity = 0.55 + 0.45 * level;
        }
    }

    /// <summary>细线：只有一排竖线，没有峰值帽和端帽，线宽压到普通柱的四成。</summary>
    private void BuildLines()
    {
        var width = Math.Clamp(ResolveBandWidth() * 0.4, 2.0, 6.0);
        var usable = Math.Max(1, _height - 7);
        for (var index = 0; index < _bandCount; index++)
        {
            var bar = CreateBlock(_foreground, width, usable, width / 2);
            var scale = new ScaleTransform(1, 0);
            bar.RenderTransformOrigin = new Point(0.5, 1);
            bar.RenderTransform = scale;
            Canvas.SetLeft(bar, ResolveBandLeft(index, width));
            Canvas.SetTop(bar, 4);
            _lineBars.Add(bar);
            _host.Children.Add(bar);
        }
    }

    private void ApplyLines(ReadOnlySpan<float> levels)
    {
        var usable = Math.Max(1, _height - 7);
        for (var index = 0; index < _lineBars.Count; index++)
        {
            var level = ResolveLevel(levels, index);
            var bar = _lineBars[index];
            var targetHeight = Math.Max(0.8, level * usable);
            if (bar.RenderTransform is ScaleTransform scale)
                scale.ScaleY = targetHeight / usable;
            bar.Opacity = 0.28 + 0.68 * level;
        }
    }

    /// <summary>
    /// 残影：柱体压成很淡的一层（约两成透明度），主角是峰值——一条亮线，和从峰值一路滑到柱顶的下坠拖尾，
    /// 峰值上方再叠三条递减残线。每个频段一份自己的峰值状态，不跟峰值帽开关走。
    /// </summary>
    private void BuildGhosts()
    {
        var width = ResolveBandWidth();
        var usable = Math.Max(1, _height - 7);
        var lineHeight = Math.Max(0.8, Math.Min(1.4, width * 0.16));
        for (var index = 0; index < _bandCount; index++)
        {
            var left = ResolveBandLeft(index, width);
            var trail = CreateBlock(_foreground, width, 1);
            trail.Opacity = 0;
            var trailScale = new ScaleTransform(1, 1);
            var trailShift = new TranslateTransform();
            trail.RenderTransform = new TransformGroup { Children = { trailScale, trailShift } };
            var body = CreateBlock(_foreground, width, usable);
            var bodyScale = new ScaleTransform(1, 0);
            body.RenderTransformOrigin = new Point(0.5, 1);
            body.RenderTransform = bodyScale;
            Canvas.SetLeft(trail, left);
            Canvas.SetTop(trail, 0);
            Canvas.SetLeft(body, left);
            Canvas.SetTop(body, 4);
            _host.Children.Add(trail);
            _host.Children.Add(body);

            // 峰值线和残线比柱体宽一圈，压在上面更醒目
            var peak = CreateBlock(_foreground, width + 4, 1.6, 0.8);
            peak.Opacity = 0;
            var peakShift = new TranslateTransform();
            peak.RenderTransform = peakShift;
            Canvas.SetLeft(peak, left - 2);
            Canvas.SetTop(peak, 0);
            _host.Children.Add(peak);
            var glows = new Border[GhostLineCount];
            var glowShifts = new TranslateTransform[GhostLineCount];
            for (var line = 0; line < glows.Length; line++)
            {
                glows[line] = CreateBlock(_foreground, width + 4, lineHeight);
                glows[line].Opacity = 0;
                glowShifts[line] = new TranslateTransform();
                glows[line].RenderTransform = glowShifts[line];
                Canvas.SetLeft(glows[line], left - 2);
                Canvas.SetTop(glows[line], 0);
                _host.Children.Add(glows[line]);
            }

            _ghosts.Add(new GhostVisual(body, bodyScale, trail, trailScale, trailShift, peak, peakShift, glows, glowShifts));
        }
    }

    private void ApplyGhost(ReadOnlySpan<float> levels)
    {
        if (_ghosts.Count == 0) return;

        var timestamp = Stopwatch.GetTimestamp();
        var elapsed = _ghostLastTimestamp == 0
            ? 1.0 / 60
            : Stopwatch.GetElapsedTime(_ghostLastTimestamp, timestamp).TotalSeconds;
        _ghostLastTimestamp = timestamp;
        var dt = Math.Clamp((float)elapsed, 0f, 0.1f);

        var floorY = _height - 3;
        var usable = Math.Max(1, _height - 7);
        var lineGap = Math.Max(3, usable * 0.055);
        for (var index = 0; index < _ghosts.Count; index++)
        {
            var level = ResolveLevel(levels, index);
            // 新电平冲上去就顶到峰值，否则按 0.7/秒 连续滑落，没有保持段
            var peak = level >= _ghostPeaks[index]
                ? level
                : Math.Max(level, _ghostPeaks[index] - GhostPeakFallPerSecond * dt);
            _ghostPeaks[index] = peak;

            var bodyHeight = Math.Max(1, level * usable);
            var top = floorY - bodyHeight;
            var peakY = floorY - peak * usable;
            var visual = _ghosts[index];
            visual.BodyScale.ScaleY = bodyHeight / usable;
            // 柱体压到两成上下；拖尾和峰值线要明显比柱体亮，下坠才看得出来
            visual.Body.Opacity = 0.12 + 0.10 * level;

            // 峰值和柱顶之间就是下坠拖尾：拉得越长说明电平掉得越多
            var gap = top - peakY;
            visual.Trail.Opacity = gap > 0.5 ? 0.32 : 0;
            if (gap > 0.5)
            {
                visual.TrailShift.Y = peakY;
                visual.TrailScale.ScaleY = gap;
            }

            visual.Peak.Opacity = peak > 0.02 ? 0.95 : 0;
            if (peak > 0.02) visual.PeakShift.Y = Math.Max(0, peakY - 0.8);

            for (var line = 0; line < visual.Glows.Length; line++)
            {
                var glowY = peakY - (line + 1) * lineGap;
                var visible = peak > 0.02 && glowY >= 1;
                visual.Glows[line].Opacity = visible ? 0.42 / (line + 1) : 0;
                if (!visible) continue;
                visual.GlowShifts[line].Y = glowY;
            }
        }
    }

    /// <summary>把频段并成的控制点数：每五段一个，最少四个、最多十二个。</summary>
    private static int ResolveLightningControlCount(int bandCount) =>
        Math.Clamp((int)Math.Round(bandCount / 5.0), 4, 12);

    /// <summary>
    /// 电弧：把频段并成 4–12 个控制点，峰值落在每格 0.63 处、谷底压到基线的 8%，
    /// 用平滑三次曲线连起来。控制点先按最响的那点归一、压 1.25 次幂，再乘可用高度。
    /// </summary>
    private void BuildLightning()
    {
        var controlCount = ResolveLightningControlCount(_bandCount);
        var segments = new PathSegmentCollection();
        for (var index = 0; index < controlCount * 2; index++)
        {
            var curve = new BezierSegment();
            _lightningCurves.Add(curve);
            segments.Add(curve);
        }

        _lightningFigure = new PathFigure { IsClosed = false, IsFilled = false, Segments = segments };
        var geometry = new PathGeometry();
        geometry.Figures.Add(_lightningFigure);
        _lightning = new Path
        {
            Stroke = _foreground,
            StrokeThickness = 1.8,
            StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            IsHitTestVisible = false,
            Data = geometry
        };
        _host.Children.Add(_lightning);
        ApplyLightning(_lastLevels);
    }

    private void ApplyLightning(ReadOnlySpan<float> levels)
    {
        if (_lightningFigure is null) return;

        const float valleyRatio = 0.08f;
        const float peakPosition = 0.63f;
        var controlCount = ResolveLightningControlCount(_bandCount);
        var usable = Math.Max(0, _height - 10);
        var baseY = _height - 3;
        var totalWidth = _spanWidthDip ?? (_bandCount * SpectrumGeometry.BarPitchDip - SpectrumGeometry.BarGapDip);
        var step = totalWidth / controlCount;

        // 每个控制点取它盖住那几段的平均，最响的点定归一基准
        Span<float> control = stackalloc float[controlCount];
        var loudest = 0f;
        for (var index = 0; index < controlCount; index++)
        {
            var from = index * _bandCount / controlCount;
            var to = Math.Max(from + 1, (index + 1) * _bandCount / controlCount);
            var sum = 0f;
            var count = 0;
            for (var band = from; band < to && band < _bandCount; band++)
            {
                sum += ResolveLevel(levels, band);
                count++;
            }

            var value = count > 0 ? sum / count : 0f;
            control[index] = value;
            if (value > loudest) loudest = value;
        }

        Span<float> heights = stackalloc float[controlCount];
        for (var index = 0; index < controlCount; index++)
            heights[index] = loudest > 0
                ? loudest * MathF.Pow(control[index] / loudest, 1.25f) * (float)usable
                : 0f;

        var x = 0.0;
        var y = baseY - heights[0] * valleyRatio;
        _lightningFigure.StartPoint = new Point(x, y);
        var segment = 0;
        for (var index = 0; index < controlCount; index++)
        {
            // 峰：每格偏右 0.63 处顶到该控制点的高度
            var nextX = (index + peakPosition) * step;
            var nextY = baseY - heights[index];
            SetCurve(_lightningCurves[segment++], x, y, nextX, nextY);
            x = nextX;
            y = nextY;

            // 谷：落到下一格起点，贴着基线只留 8% 的谷底高度
            var nextHeight = index + 1 < controlCount ? heights[index + 1] : heights[index];
            nextX = (index + 1) * step;
            nextY = baseY - Math.Min(heights[index], nextHeight) * valleyRatio;
            SetCurve(_lightningCurves[segment++], x, y, nextX, nextY);
            x = nextX;
            y = nextY;
        }
    }

    /// <summary>两端切线水平的三次贝塞尔，手柄取横向差值的 0.42。</summary>
    private static void SetCurve(BezierSegment curve, double fromX, double fromY, double toX, double toY)
    {
        var handle = (toX - fromX) * 0.42;
        curve.Point1 = new Point(fromX + handle, fromY);
        curve.Point2 = new Point(toX - handle, toY);
        curve.Point3 = new Point(toX, toY);
    }

    /// <summary>叠浪：低 / 中 / 高各占一条横带，各取频谱的一段，绕各自中线上下镜像。</summary>
    private void BuildLayers()
    {
        _layerUpper = new SpectrumPoint[_bandCount];
        _layerLower = new SpectrumPoint[_bandCount];
        if (_bandCount < 2) return;

        var curvePointCount = (_bandCount - 2) * LayerCurveSubdivisions + 3;
        for (var layer = 0; layer < LayerRanges.Length; layer++)
        {
            var upperPoints = new PointCollection(curvePointCount);
            var lowerPoints = new PointCollection(curvePointCount);
            var loopPoints = new PointCollection(curvePointCount * 2);
            for (var index = 0; index < curvePointCount; index++)
            {
                upperPoints.Add(default);
                lowerPoints.Add(default);
            }

            for (var index = 0; index < curvePointCount * 2; index++) loopPoints.Add(default);

            // 注意 Points 要直接挂原集合：PolyLineSegment 的构造函数会把点拷一份，之后原地改就画不出来了
            var upperFigure = new PathFigure
            {
                IsClosed = false,
                IsFilled = false,
                Segments = new PathSegmentCollection { new PolyLineSegment { Points = upperPoints, IsStroked = true } }
            };
            var lowerFigure = new PathFigure
            {
                IsClosed = false,
                IsFilled = false,
                Segments = new PathSegmentCollection { new PolyLineSegment { Points = lowerPoints, IsStroked = true } }
            };
            var strokeGeometry = new PathGeometry();
            strokeGeometry.Figures.Add(upperFigure);
            strokeGeometry.Figures.Add(lowerFigure);

            var fillFigure = new PathFigure
            {
                IsClosed = true,
                IsFilled = true,
                Segments = new PathSegmentCollection { new PolyLineSegment { Points = loopPoints, IsStroked = false } }
            };
            var fillGeometry = new PathGeometry();
            fillGeometry.Figures.Add(fillFigure);

            var fill = new Path
            {
                Fill = _foreground,
                Opacity = LayerAlphas[layer] * 0.24,
                IsHitTestVisible = false,
                Data = fillGeometry
            };
            var stroke = new Path
            {
                Stroke = _foreground,
                StrokeThickness = 1.6 * (1 - layer * 0.12),
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                Opacity = LayerAlphas[layer],
                IsHitTestVisible = false,
                Data = strokeGeometry
            };
            _host.Children.Add(fill);
            _host.Children.Add(stroke);
            _layers.Add(new LayerVisual(fill, stroke, fillFigure, upperFigure, lowerFigure,
                upperPoints, lowerPoints, loopPoints));
        }

        ApplyLayers();
    }

    private void ApplyLayers()
    {
        if (_layers.Count == 0) return;

        var step = _spanWidthDip is { } span ? span / _bandCount : SpectrumGeometry.BarPitchDip;
        for (var layer = 0; layer < _layers.Count; layer++)
        {
            var range = LayerRanges[layer];
            var mid = _height * (layer + 1) / 4;
            var amplitude = Math.Max(3, _height / 4 - 3);
            for (var band = 0; band < _bandCount; band++)
            {
                var t = _bandCount > 1 ? band / (double)(_bandCount - 1) : 0;
                var source = (int)Math.Round((range.Low + (range.High - range.Low) * t) * (_bandCount - 1));
                var level = ResolveLevel(_lastLevels, Math.Clamp(source, 0, _bandCount - 1));
                var height = Math.Pow(level, 0.72) * amplitude;
                var x = (band + 0.5) * step;
                _layerUpper[band] = new SpectrumPoint(x, mid - height);
                _layerLower[band] = new SpectrumPoint(x, mid + height);
            }

            var visual = _layers[layer];
            WriteSmooth(visual.UpperPoints, _layerUpper);
            WriteSmooth(visual.LowerPoints, _layerLower);
            visual.UpperFigure.StartPoint = new Point(_layerUpper[0].X, _layerUpper[0].Y);
            visual.LowerFigure.StartPoint = new Point(_layerLower[0].X, _layerLower[0].Y);

            // 填充环：上半条正向接下半条反向，首尾自然闭合
            var curvePointCount = visual.UpperPoints.Count;
            visual.FillFigure.StartPoint = visual.UpperPoints[0];
            for (var index = 0; index < curvePointCount; index++)
            {
                visual.LoopPoints[index] = visual.UpperPoints[index];
                visual.LoopPoints[curvePointCount + index] = visual.LowerPoints[curvePointCount - 1 - index];
            }
        }
    }

    /// <summary>
    /// 把采样点写成平滑折线：第一段直线到前两点中点，之后每段以「前一个采样点」为控制点、
    /// 两端中点为端点的二次曲线，最后一段直线收尾。跟壁纸 traceSmooth 的走法一致，只是把曲线采成折线。
    /// </summary>
    private static void WriteSmooth(PointCollection destination, ReadOnlySpan<SpectrumPoint> points)
    {
        var count = points.Length;
        destination[0] = new Point(points[0].X, points[0].Y);
        var write = 1;
        for (var index = 1; index < count; index++)
        {
            var previous = points[index - 1];
            var current = points[index];
            var midX = (previous.X + current.X) / 2;
            var midY = (previous.Y + current.Y) / 2;
            if (index == 1)
            {
                destination[write++] = new Point(midX, midY);
                continue;
            }

            var before = points[index - 2];
            var startX = (before.X + previous.X) / 2;
            var startY = (before.Y + previous.Y) / 2;
            for (var sample = 1; sample <= LayerCurveSubdivisions; sample++)
            {
                var t = sample / (double)LayerCurveSubdivisions;
                var rest = 1 - t;
                destination[write++] = new Point(
                    rest * rest * startX + 2 * rest * t * previous.X + t * t * midX,
                    rest * rest * startY + 2 * rest * t * previous.Y + t * t * midY);
            }
        }

        destination[write] = new Point(points[count - 1].X, points[count - 1].Y);
    }

    private void BuildCurve()
    {
        var zeros = new float[_bandCount];
        var outline = _style == SpectrumStyle.Area
            ? new SpectrumPoint[SpectrumGeometry.CalculateAreaPointCount(_bandCount)]
            : new SpectrumPoint[SpectrumGeometry.CalculateWaveformPointCount(_bandCount)];
        _curveOutline = outline;
        _curve = new Path
        {
            Fill = _foreground,
            Stroke = _foreground,
            StrokeThickness = _style == SpectrumStyle.Area ? 0.8 : 0.5,
            StrokeLineJoin = PenLineJoin.Round,
            IsHitTestVisible = false
        };
        _host.Children.Add(_curve);
        var written = _style == SpectrumStyle.Area
            ? SpectrumGeometry.WriteAreaOutline(zeros, _sensitivityPercent, _height, outline, _spanWidthDip)
            : SpectrumGeometry.WriteWaveformOutline(zeros, _sensitivityPercent, _height, outline, _spanWidthDip);
        if (written == 0)
        {
            _curve.Data = null;
            return;
        }

        var (geometry, segment) = SpectrumVisualFactory.CreateWaveform(outline.AsSpan(0, written));
        _curveSegment = segment;
        _curve.Data = geometry;
    }

    private void ApplyCurve(ReadOnlySpan<float> levels, bool area)
    {
        if (_curve is null || _curveSegment is null) return;

        var written = area
            ? SpectrumGeometry.WriteAreaOutline(levels, _sensitivityPercent, _height, _curveOutline, _spanWidthDip)
            : SpectrumGeometry.WriteWaveformOutline(levels, _sensitivityPercent, _height, _curveOutline, _spanWidthDip);
        if (written == 0)
        {
            _curve.Data = null;
            return;
        }

        if (_curveSegment.Points.Count != written)
        {
            var (geometry, segment) = SpectrumVisualFactory.CreateWaveform(_curveOutline.AsSpan(0, written));
            _curveSegment = segment;
            _curve.Data = geometry;
            return;
        }

        for (var index = 0; index < written; index++)
            _curveSegment.Points[index] = new Point(_curveOutline[index].X, _curveOutline[index].Y);
    }

    private LinearGradientBrush CreateRibbonMask()
    {
        var mask = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        mask.GradientStops.Add(new GradientStop(Color.FromArgb(235, 0, 0, 0), 0));
        mask.GradientStops.Add(new GradientStop(Color.FromArgb(102, 0, 0, 0), 0.5));
        mask.GradientStops.Add(new GradientStop(Color.FromArgb(235, 0, 0, 0), 1));
        return mask;
    }

    private static void ApplyCap(Border? cap, TranslateTransform? transform, bool visible, double top)
    {
        if (cap is null || transform is null) return;

        cap.Opacity = visible ? 1 : 0;
        if (visible) transform.Y = top;
    }

    private static float ResolveLevel(ReadOnlySpan<float> values, int index) =>
        index < values.Length && float.IsFinite(values[index]) ? Math.Clamp(values[index], 0f, 1f) : 0f;

    private sealed class BarVisual(
        Border bar,
        ScaleTransform scale,
        Border topCap,
        TranslateTransform topTransform,
        Border? bottomCap,
        TranslateTransform? bottomTransform)
    {
        private (double Target, bool Animate)? _last;
        private readonly DoubleAnimation _scaleAnimation = new()
        {
            EasingFunction = SpectrumVisualFactory.CreateEaseOut()
        };
        internal Border Bar { get; } = bar;
        internal ScaleTransform Scale { get; } = scale;
        internal Border TopCap { get; } = topCap;
        internal TranslateTransform TopTransform { get; } = topTransform;
        internal Border? BottomCap { get; } = bottomCap;
        internal TranslateTransform? BottomTransform { get; } = bottomTransform;

        internal void Apply(double target, bool animate, TimeSpan duration)
        {
            if (_last is { } last && Math.Abs(last.Target - target) < 0.002 && last.Animate == animate) return;

            _last = (target, animate);
            if (!animate || duration <= TimeSpan.Zero)
            {
                Scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                Scale.ScaleY = target;
                return;
            }

            _scaleAnimation.To = target;
            _scaleAnimation.Duration = duration;
            Scale.BeginAnimation(ScaleTransform.ScaleYProperty, _scaleAnimation, HandoffBehavior.SnapshotAndReplace);
        }
    }

    private sealed class PixelVisual(List<Border> blocks, Border peak, TranslateTransform peakTransform)
    {
        internal List<Border> Blocks { get; } = blocks;
        internal Border Peak { get; } = peak;
        internal TranslateTransform PeakTransform { get; } = peakTransform;
    }

    private sealed class DotVisual(Ellipse dot, TranslateTransform dotTransform,
        Ellipse peak, TranslateTransform peakTransform)
    {
        internal Ellipse Dot { get; } = dot;
        internal TranslateTransform DotTransform { get; } = dotTransform;
        internal Ellipse Peak { get; } = peak;
        internal TranslateTransform PeakTransform { get; } = peakTransform;
    }

    private sealed class OutlineVisual(Border frame, Border cap, TranslateTransform capTransform)
    {
        internal Border Frame { get; } = frame;
        internal Border Cap { get; } = cap;
        internal TranslateTransform CapTransform { get; } = capTransform;
        internal double LastHeight { get; set; } = -1;
    }

    private sealed class GhostVisual(
        Border body, ScaleTransform bodyScale,
        Border trail, ScaleTransform trailScale, TranslateTransform trailShift,
        Border peak, TranslateTransform peakShift,
        Border[] glows, TranslateTransform[] glowShifts)
    {
        internal Border Body { get; } = body;
        internal ScaleTransform BodyScale { get; } = bodyScale;
        internal Border Trail { get; } = trail;
        internal ScaleTransform TrailScale { get; } = trailScale;
        internal TranslateTransform TrailShift { get; } = trailShift;
        internal Border Peak { get; } = peak;
        internal TranslateTransform PeakShift { get; } = peakShift;
        internal Border[] Glows { get; } = glows;
        internal TranslateTransform[] GlowShifts { get; } = glowShifts;
    }

    private sealed class LayerVisual(
        Path fill, Path stroke, PathFigure fillFigure, PathFigure upperFigure, PathFigure lowerFigure,
        PointCollection upperPoints, PointCollection lowerPoints, PointCollection loopPoints)
    {
        internal Path Fill { get; } = fill;
        internal Path Stroke { get; } = stroke;
        internal PathFigure FillFigure { get; } = fillFigure;
        internal PathFigure UpperFigure { get; } = upperFigure;
        internal PathFigure LowerFigure { get; } = lowerFigure;
        internal PointCollection UpperPoints { get; } = upperPoints;
        internal PointCollection LowerPoints { get; } = lowerPoints;
        internal PointCollection LoopPoints { get; } = loopPoints;
    }
}
