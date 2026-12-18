using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using DimensionalRadio.Core.Storage;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 沿封面轮廓从顶部中点顺时针报告播放进度。细线样式只描一条贴边的线；注水样式从底部把已播放部分染上强调色，
/// 水面是两层错相位的滚动波浪。
/// </summary>
internal sealed class CoverProgress : FrameworkElement
{
    public CoverProgress()
    {
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += (_, _) => UpdateWaveAnimation();
    }

    public static readonly DependencyProperty ProgressProperty = DependencyProperty.Register(
        nameof(Progress), typeof(double), typeof(CoverProgress),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender, OnWaveStateChanged));

    public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(
        nameof(Stroke), typeof(Brush), typeof(CoverProgress),
        new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>封面本身的圆角半径（DIP），进度线沿同一条圆角走。</summary>
    public static readonly DependencyProperty CornerRadiusProperty = DependencyProperty.Register(
        nameof(CornerRadius), typeof(double), typeof(CoverProgress),
        new FrameworkPropertyMetadata(6d, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ProgressStyleProperty = DependencyProperty.Register(
        nameof(ProgressStyle), typeof(TaskbarCoverProgressStyle), typeof(CoverProgress),
        new FrameworkPropertyMetadata(TaskbarCoverProgressStyle.Line, FrameworkPropertyMetadataOptions.AffectsRender, OnWaveStateChanged));

    /// <summary>播放中才让注水波浪滚动，暂停时水面停住。</summary>
    public static readonly DependencyProperty AnimateWaveProperty = DependencyProperty.Register(
        nameof(AnimateWave), typeof(bool), typeof(CoverProgress),
        new FrameworkPropertyMetadata(false, OnWaveStateChanged));

    private static readonly DependencyProperty WavePhaseProperty = DependencyProperty.Register(
        nameof(WavePhase), typeof(double), typeof(CoverProgress),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));

    public double Progress
    {
        get => (double)GetValue(ProgressProperty);
        set => SetValue(ProgressProperty, value);
    }

    public Brush Stroke
    {
        get => (Brush)GetValue(StrokeProperty);
        set => SetValue(StrokeProperty, value);
    }

    public double CornerRadius
    {
        get => (double)GetValue(CornerRadiusProperty);
        set => SetValue(CornerRadiusProperty, value);
    }

    public TaskbarCoverProgressStyle ProgressStyle
    {
        get => (TaskbarCoverProgressStyle)GetValue(ProgressStyleProperty);
        set => SetValue(ProgressStyleProperty, value);
    }

    public bool AnimateWave
    {
        get => (bool)GetValue(AnimateWaveProperty);
        set => SetValue(AnimateWaveProperty, value);
    }

    private double WavePhase
    {
        get => (double)GetValue(WavePhaseProperty);
        set => SetValue(WavePhaseProperty, value);
    }

    private bool _waveLoaded;
    private bool _waveRunning;

    private static void OnWaveStateChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((CoverProgress)d).UpdateWaveAnimation();

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _waveLoaded = true;
        SystemParameters.StaticPropertyChanged += OnMotionEnvironmentChanged;
        RenderCapability.TierChanged += OnMotionEnvironmentChanged;
        UpdateWaveAnimation();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _waveLoaded = false;
        SystemParameters.StaticPropertyChanged -= OnMotionEnvironmentChanged;
        RenderCapability.TierChanged -= OnMotionEnvironmentChanged;
        StopWaveAnimation();
    }

    private void OnMotionEnvironmentChanged(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(UpdateWaveAnimation);

    private static bool CanAnimate =>
        SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast && (RenderCapability.Tier >> 16) > 0;

    private void UpdateWaveAnimation()
    {
        var shouldRun = ProgressStyle == TaskbarCoverProgressStyle.Fill && AnimateWave && _waveLoaded && IsVisible &&
                        double.IsFinite(Progress) && Progress > 0 && Progress < 1 && CanAnimate;
        if (!shouldRun)
        {
            StopWaveAnimation();
            return;
        }
        if (_waveRunning) return;

        _waveRunning = true;
        // 从当前相位接上，暂停或隐藏后继续时水面不跳。
        var from = double.IsFinite(WavePhase) ? WavePhase % TwoPi : 0;
        var animation = new DoubleAnimation(from, from + TwoPi, new Duration(TimeSpan.FromSeconds(WavePeriodSeconds)))
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        Timeline.SetDesiredFrameRate(animation, 30);
        BeginAnimation(WavePhaseProperty, animation);
    }

    private void StopWaveAnimation()
    {
        if (!_waveRunning) return;
        _waveRunning = false;
        var resting = double.IsFinite(WavePhase) ? WavePhase % TwoPi : 0;
        BeginAnimation(WavePhaseProperty, null);
        SetCurrentValue(WavePhaseProperty, resting);
    }

    private Size _pathSize;
    private double _pathRadius;
    private Point[] _points = [];
    private double _perimeter;
    private StreamGeometry? _fullGeometry;
    private StreamGeometry? _progressGeometry;
    private double _pathProgress;

    private const double StrokeWidth = 2;

    /// <summary>进度段下面垫的深色细边，浅色封面上也能看清。</summary>
    private const double HaloWidth = StrokeWidth + 1;

    private const double FillOpacity = 0.30;
    private const double WaveAmplitudeRatio = 0.035;
    private const double WaveCycles = 1.5;
    private const double WavePeriodSeconds = 2.4;
    private const double TwoPi = Math.PI * 2;
    private const double WaterlineWidth = 1.2;

    private static readonly Pen HaloPen = CreateHaloPen();

    private static Pen CreateHaloPen()
    {
        var pen = new Pen(new SolidColorBrush(Color.FromArgb(110, 0, 0, 0)), HaloWidth)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };
        pen.Freeze();
        return pen;
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        if (ProgressStyle == TaskbarCoverProgressStyle.Off ||
            RenderSize.Width <= 0 || RenderSize.Height <= 0)
            return;

        var progress = double.IsFinite(Progress) ? Math.Clamp(Progress, 0, 1) : 0;
        if (progress <= 0) return;

        if (ProgressStyle == TaskbarCoverProgressStyle.Fill)
        {
            RenderFill(drawingContext, progress);
            return;
        }

        if (RenderSize.Width <= StrokeWidth || RenderSize.Height <= StrokeWidth) return;
        if (_pathSize != RenderSize || _pathRadius != CornerRadius || _points.Length == 0)
            RebuildPath();

        if (_progressGeometry is null || _pathProgress != progress)
        {
            _pathProgress = progress;
            _progressGeometry = progress >= 1 ? _fullGeometry : BuildPath(progress);
        }

        var path = _progressGeometry!;
        drawingContext.DrawGeometry(null, HaloPen, path);
        drawingContext.DrawGeometry(null,
            new Pen(Stroke, StrokeWidth) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, path);
    }

    private void RenderFill(DrawingContext drawingContext, double progress)
    {
        var width = RenderSize.Width;
        var height = RenderSize.Height;
        var baseline = height * (1 - progress);
        var amplitude = Math.Clamp(height * WaveAmplitudeRatio, 0.8, 3);
        var back = BuildWave(width, height, baseline + 1, amplitude * 1.3, WavePhase + 1.4);
        var front = BuildWave(width, height, baseline, amplitude, WavePhase);
        var radius = Math.Max(0, CornerRadius);

        drawingContext.PushClip(new RectangleGeometry(new Rect(RenderSize), radius, radius));
        drawingContext.PushOpacity(0.16);
        drawingContext.DrawGeometry(Stroke, null, back.Fill);
        drawingContext.Pop();
        drawingContext.PushOpacity(FillOpacity);
        drawingContext.DrawGeometry(Stroke, null, front.Fill);
        drawingContext.Pop();
        drawingContext.DrawGeometry(null,
            new Pen(Stroke, WaterlineWidth) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, front.Surface);
        drawingContext.Pop();
    }

    private static (StreamGeometry Fill, StreamGeometry Surface) BuildWave(
        double width, double height, double baseline, double amplitude, double phase)
    {
        var segments = Math.Max(8, (int)Math.Ceiling(width / 2));
        var points = new Point[segments + 1];
        for (var index = 0; index <= segments; index++)
        {
            var x = width * index / segments;
            var y = baseline + amplitude * Math.Sin(phase + TwoPi * WaveCycles * index / segments);
            points[index] = new Point(x, y);
        }

        var fill = new StreamGeometry();
        using (var context = fill.Open())
        {
            context.BeginFigure(new Point(0, height), true, true);
            context.LineTo(points[0], true, false);
            for (var index = 1; index < points.Length; index++)
                context.LineTo(points[index], true, false);
            context.LineTo(new Point(width, height), true, false);
        }
        fill.Freeze();

        var surface = new StreamGeometry();
        using (var context = surface.Open())
        {
            context.BeginFigure(points[0], false, false);
            for (var index = 1; index < points.Length; index++)
                context.LineTo(points[index], true, false);
        }
        surface.Freeze();
        return (fill, surface);
    }

    private void RebuildPath()
    {
        _pathSize = RenderSize;
        _pathRadius = CornerRadius;
        // 线宽的一半是唯一的内缩量，外沿正好贴住封面边缘。
        var inset = StrokeWidth / 2;
        var bounds = new Rect(inset, inset, RenderSize.Width - StrokeWidth, RenderSize.Height - StrokeWidth);
        var radius = Math.Max(0, Math.Min(CornerRadius - inset, Math.Min(bounds.Width, bounds.Height) / 2));
        var path = new PathFigure { StartPoint = new Point(bounds.Left + bounds.Width / 2, bounds.Top), IsClosed = true };
        void Line(double x, double y) => path.Segments.Add(new LineSegment(new Point(x, y), true));
        void Arc(double x, double y) => path.Segments.Add(new ArcSegment(new Point(x, y), new Size(radius, radius), 0, false, SweepDirection.Clockwise, true));
        Line(bounds.Right - radius, bounds.Top);
        Arc(bounds.Right, bounds.Top + radius);
        Line(bounds.Right, bounds.Bottom - radius);
        Arc(bounds.Right - radius, bounds.Bottom);
        Line(bounds.Left + radius, bounds.Bottom);
        Arc(bounds.Left, bounds.Bottom - radius);
        Line(bounds.Left, bounds.Top + radius);
        Arc(bounds.Left + radius, bounds.Top);
        var flattened = new PathGeometry([path]).GetFlattenedPathGeometry(0.1, ToleranceType.Absolute).Figures[0];
        _points = new[] { flattened.StartPoint }
            .Concat(flattened.Segments.SelectMany(segment => segment switch
            {
                PolyLineSegment polyLine => polyLine.Points.AsEnumerable(),
                LineSegment line => new[] { line.Point }.AsEnumerable(),
                _ => Enumerable.Empty<Point>()
            }))
            .Append(flattened.StartPoint).ToArray();
        _perimeter = Enumerable.Range(1, _points.Length - 1).Sum(index => (_points[index] - _points[index - 1]).Length);
        _fullGeometry = BuildPath(1);
        _progressGeometry = null;
    }

    private StreamGeometry BuildPath(double progress)
    {
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            context.BeginFigure(_points[0], false, progress >= 1);
            var remaining = _perimeter * progress;
            for (var index = 1; index < _points.Length && remaining > 0; index++)
            {
                var delta = _points[index] - _points[index - 1];
                var length = delta.Length;
                if (length <= 0) continue;
                context.LineTo(_points[index - 1] + delta * Math.Min(1, remaining / length), true, false);
                remaining -= length;
            }
        }
        geometry.Freeze();
        return geometry;
    }
}