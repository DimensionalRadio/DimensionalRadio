using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 通知常驻歌词条与任务栏控制器共用的轻量切行特效与封面淡入。
/// 主副行同步 0ms 启动、共用同一次随机抽中的效果，所有动画均使用 FillBehavior.Stop，播完即释放时钟。
/// </summary>
internal static class LyricLineMotion
{
    private const int EffectCount = 5;

    private static readonly IEasingFunction CubicOut = new CubicEase { EasingMode = EasingMode.EaseOut };
    private static readonly IEasingFunction SineOut = new SineEase { EasingMode = EasingMode.EaseOut };

    /// <summary>随机挑一种切行特效，避免连续两次抽到同一个。</summary>
    public static int PickNext(ref int lastEffect)
    {
        var next = Random.Shared.Next(EffectCount);
        if (next == lastEffect)
            next = (next + 1 + Random.Shared.Next(EffectCount - 1)) % EffectCount;
        lastEffect = next;
        return next;
    }

    /// <summary>播放指定切行特效（需保证 target 的 RenderTransformOrigin 为左中 (0, 0.5)）。</summary>
    public static void Play(int effect, UIElement target, TranslateTransform enterOffset, ScaleTransform enterScale)
    {
        enterOffset.BeginAnimation(TranslateTransform.XProperty, null);
        enterOffset.BeginAnimation(TranslateTransform.YProperty, null);
        enterScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        enterScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        target.BeginAnimation(UIElement.OpacityProperty, null);

        enterOffset.X = 0;
        enterOffset.Y = 0;
        enterScale.ScaleX = 1;
        enterScale.ScaleY = 1;

        switch (effect)
        {
            case 0: // 轻浮上滑
                AnimateSlideY(target, enterOffset, fromY: 5, durationMs: 190, CubicOut);
                break;

            case 1: // 柔落下滑
                AnimateSlideY(target, enterOffset, fromY: -4, durationMs: 190, CubicOut);
                break;

            case 2: // 顺流横滑
                var slideX = TimeSpan.FromMilliseconds(200);
                enterOffset.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(8, 0, slideX)
                {
                    EasingFunction = CubicOut,
                    FillBehavior = FillBehavior.Stop
                });
                target.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, slideX)
                {
                    EasingFunction = CubicOut,
                    FillBehavior = FillBehavior.Stop
                });
                break;

            case 3: // 微缩聚焦
                var focus = TimeSpan.FromMilliseconds(195);
                var scaleAnim = new DoubleAnimation(0.96, 1.0, focus)
                {
                    EasingFunction = CubicOut,
                    FillBehavior = FillBehavior.Stop
                };
                enterScale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim);
                enterScale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim);
                target.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, focus)
                {
                    EasingFunction = CubicOut,
                    FillBehavior = FillBehavior.Stop
                });
                break;

            default: // 柔光溶解
                AnimateSlideY(target, enterOffset, fromY: 2, durationMs: 220, SineOut);
                break;
        }
    }

    /// <summary>切歌换新封面时的柔和淡入过渡。</summary>
    public static void FadeInCover(UIElement target)
    {
        target.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.35, 1.0, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = CubicOut,
            FillBehavior = FillBehavior.Stop
        });
    }

    private static void AnimateSlideY(UIElement target, TranslateTransform enterOffset, double fromY, int durationMs, IEasingFunction easing)
    {
        var duration = TimeSpan.FromMilliseconds(durationMs);
        enterOffset.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(fromY, 0, duration)
        {
            EasingFunction = easing,
            FillBehavior = FillBehavior.Stop
        });
        target.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, duration)
        {
            EasingFunction = easing,
            FillBehavior = FillBehavior.Stop
        });
    }
}
