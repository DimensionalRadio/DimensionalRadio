using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 轻量 UI 动效附加属性：
/// - HoverLift：悬停时平滑微浮起 + 轻放大，点击非交互空白区域时轻微回压；
/// - StaggerChildren：面板首次加载时让可见子项错峰淡入上浮。
/// </summary>
public static class UiMotion
{
    private static readonly IEasingFunction EaseOut = CreateFrozenCubicOut();
    private static readonly IEasingFunction SpringOut = CreateFrozenBackOut();

    private static IEasingFunction CreateFrozenCubicOut()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        ease.Freeze();
        return ease;
    }

    private static IEasingFunction CreateFrozenBackOut()
    {
        var ease = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.22 };
        ease.Freeze();
        return ease;
    }

    public static readonly DependencyProperty HoverLiftProperty =
        DependencyProperty.RegisterAttached(
            "HoverLift",
            typeof(bool),
            typeof(UiMotion),
            new PropertyMetadata(false, OnHoverLiftChanged));

    public static bool GetHoverLift(DependencyObject obj) => (bool)obj.GetValue(HoverLiftProperty);
    public static void SetHoverLift(DependencyObject obj, bool value) => obj.SetValue(HoverLiftProperty, value);

    public static readonly DependencyProperty LiftOffsetProperty =
        DependencyProperty.RegisterAttached(
            "LiftOffset",
            typeof(double),
            typeof(UiMotion),
            new PropertyMetadata(-2.5));

    public static double GetLiftOffset(DependencyObject obj) => (double)obj.GetValue(LiftOffsetProperty);
    public static void SetLiftOffset(DependencyObject obj, double value) => obj.SetValue(LiftOffsetProperty, value);

    public static readonly DependencyProperty LiftScaleProperty =
        DependencyProperty.RegisterAttached(
            "LiftScale",
            typeof(double),
            typeof(UiMotion),
            new PropertyMetadata(1.01));

    public static double GetLiftScale(DependencyObject obj) => (double)obj.GetValue(LiftScaleProperty);
    public static void SetLiftScale(DependencyObject obj, double value) => obj.SetValue(LiftScaleProperty, value);

    public static readonly DependencyProperty StaggerChildrenProperty =
        DependencyProperty.RegisterAttached(
            "StaggerChildren",
            typeof(bool),
            typeof(UiMotion),
            new PropertyMetadata(false, OnStaggerChildrenChanged));

    public static bool GetStaggerChildren(DependencyObject obj) => (bool)obj.GetValue(StaggerChildrenProperty);
    public static void SetStaggerChildren(DependencyObject obj, bool value) => obj.SetValue(StaggerChildrenProperty, value);

    public static readonly DependencyProperty StaggerStepMsProperty =
        DependencyProperty.RegisterAttached(
            "StaggerStepMs",
            typeof(int),
            typeof(UiMotion),
            new PropertyMetadata(38));

    public static int GetStaggerStepMs(DependencyObject obj) => (int)obj.GetValue(StaggerStepMsProperty);
    public static void SetStaggerStepMs(DependencyObject obj, int value) => obj.SetValue(StaggerStepMsProperty, value);

    private static void OnHoverLiftChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element) return;

        element.MouseEnter -= OnLiftMouseEnter;
        element.MouseLeave -= OnLiftMouseLeave;
        element.PreviewMouseLeftButtonDown -= OnLiftMouseDown;
        element.PreviewMouseLeftButtonUp -= OnLiftMouseUp;
        element.Unloaded -= OnLiftUnloaded;

        if (e.NewValue is true)
        {
            element.MouseEnter += OnLiftMouseEnter;
            element.MouseLeave += OnLiftMouseLeave;
            element.PreviewMouseLeftButtonDown += OnLiftMouseDown;
            element.PreviewMouseLeftButtonUp += OnLiftMouseUp;
            element.Unloaded += OnLiftUnloaded;
        }
        else
        {
            ResetLift(element);
        }
    }

    private static void OnLiftMouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is not FrameworkElement element) return;
        var (scale, translate) = EnsureTransforms(element);
        var duration = TimeSpan.FromMilliseconds(180);
        var targetScale = GetLiftScale(element);
        var targetY = GetLiftOffset(element);

        translate.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(targetY, duration) { EasingFunction = EaseOut });
        scale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(targetScale, duration) { EasingFunction = EaseOut });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(targetScale, duration) { EasingFunction = EaseOut });
    }

    private static void OnLiftMouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is not FrameworkElement element) return;
        var (scale, translate) = EnsureTransforms(element);
        var duration = TimeSpan.FromMilliseconds(160);

        translate.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(0, duration) { EasingFunction = EaseOut });
        scale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(1, duration) { EasingFunction = EaseOut });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(1, duration) { EasingFunction = EaseOut });
    }

    private static void OnLiftMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement element) return;
        if (IsInteractiveDescendant(e.OriginalSource as DependencyObject, element)) return;

        var (scale, _) = EnsureTransforms(element);
        var duration = TimeSpan.FromMilliseconds(80);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(0.985, duration) { EasingFunction = EaseOut });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(0.985, duration) { EasingFunction = EaseOut });
    }

    private static void OnLiftMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement element) return;
        if (IsInteractiveDescendant(e.OriginalSource as DependencyObject, element)) return;

        var (scale, _) = EnsureTransforms(element);
        var targetScale = element.IsMouseOver ? GetLiftScale(element) : 1.0;
        var duration = TimeSpan.FromMilliseconds(160);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(targetScale, duration) { EasingFunction = SpringOut });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(targetScale, duration) { EasingFunction = SpringOut });
    }

    private static void OnLiftUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element) ResetLift(element);
    }

    private static void ResetLift(FrameworkElement element)
    {
        if (element.RenderTransform is TransformGroup { Children.Count: >= 2 } group &&
            group.Children[0] is ScaleTransform scale &&
            group.Children[1] is TranslateTransform translate)
        {
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            translate.BeginAnimation(TranslateTransform.YProperty, null);
            scale.ScaleX = 1;
            scale.ScaleY = 1;
            translate.Y = 0;
        }
    }

    private static bool IsInteractiveDescendant(DependencyObject? source, FrameworkElement stopAt)
    {
        for (var current = source; current is not null && !ReferenceEquals(current, stopAt);
             current = current is Visual or System.Windows.Media.Media3D.Visual3D
                 ? VisualTreeHelper.GetParent(current)
                 : LogicalTreeHelper.GetParent(current))
        {
            if (current is ButtonBase or TextBoxBase)
                return true;
        }
        return false;
    }

    private static (ScaleTransform Scale, TranslateTransform Translate) EnsureTransforms(FrameworkElement element)
    {
        if (element.RenderTransform is TransformGroup { Children.Count: >= 2 } group &&
            group.Children[0] is ScaleTransform existingScale &&
            group.Children[1] is TranslateTransform existingTranslate)
        {
            return (existingScale, existingTranslate);
        }

        var scale = new ScaleTransform(1, 1);
        var translate = new TranslateTransform(0, 0);
        element.RenderTransformOrigin = new Point(0.5, 0.5);
        element.RenderTransform = new TransformGroup { Children = [scale, translate] };
        return (scale, translate);
    }

    private static void OnStaggerChildrenChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Panel panel) return;
        panel.Loaded -= OnStaggerPanelLoaded;
        if (e.NewValue is true)
            panel.Loaded += OnStaggerPanelLoaded;
    }

    private static void OnStaggerPanelLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Panel panel) return;
        var stepMs = Math.Max(0, GetStaggerStepMs(panel));

        panel.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (!panel.IsLoaded) return;

            var duration = TimeSpan.FromMilliseconds(260);
            var idx = 0;
            foreach (UIElement child in panel.Children)
            {
                if (child.Visibility != Visibility.Visible) continue;

                var delay = TimeSpan.FromMilliseconds(Math.Min(idx, 8) * stepMs);
                var translate = child.RenderTransform as TranslateTransform;
                if (translate is null || translate.IsFrozen)
                {
                    translate = new TranslateTransform(0, 0);
                    child.RenderTransform = translate;
                }

                child.BeginAnimation(UIElement.OpacityProperty, null);
                translate.BeginAnimation(TranslateTransform.YProperty, null);
                child.Opacity = 0;
                translate.Y = 12;

                child.BeginAnimation(UIElement.OpacityProperty,
                    new DoubleAnimation(0, 1, duration) { BeginTime = delay, EasingFunction = EaseOut });
                translate.BeginAnimation(TranslateTransform.YProperty,
                    new DoubleAnimation(12, 0, duration) { BeginTime = delay, EasingFunction = EaseOut });
                idx++;
            }
        });
    }

    /// <summary>
    /// 按元素实际布局尺寸动态应用圆角矩形几何裁切，避免白色 VisualBrush 遮罩在高 DPI 下渗白边
    /// 或被子树 BlurEffect 撑大包围盒导致圆角失效。
    /// </summary>
    public static readonly DependencyProperty ClipCornerRadiusProperty =
        DependencyProperty.RegisterAttached(
            "ClipCornerRadius",
            typeof(double),
            typeof(UiMotion),
            new PropertyMetadata(0d, OnClipCornerRadiusChanged));

    public static double GetClipCornerRadius(DependencyObject element) =>
        (double)element.GetValue(ClipCornerRadiusProperty);

    public static void SetClipCornerRadius(DependencyObject element, double value) =>
        element.SetValue(ClipCornerRadiusProperty, value);

    private static void OnClipCornerRadiusChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element) return;

        element.SizeChanged -= OnClipSizeChanged;
        element.Loaded -= OnClipElementLoaded;

        if ((double)e.NewValue > 0)
        {
            element.SizeChanged += OnClipSizeChanged;
            element.Loaded += OnClipElementLoaded;
            ApplyRoundedClip(element);
        }
        else
        {
            element.Clip = null;
        }
    }

    private static void OnClipElementLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element) ApplyRoundedClip(element);
    }

    private static void OnClipSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is FrameworkElement element) ApplyRoundedClip(element);
    }

    private static void ApplyRoundedClip(FrameworkElement element)
    {
        var r = GetClipCornerRadius(element);
        var w = element.ActualWidth;
        var h = element.ActualHeight;
        if (r <= 0 || w <= 0 || h <= 0) return;

        var geom = new RectangleGeometry(new Rect(0, 0, w, h), r, r);
        geom.Freeze();
        element.Clip = geom;
    }
}
