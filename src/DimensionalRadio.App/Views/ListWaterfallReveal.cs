using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace DimensionalRadio.App.Views;

/// <summary>
/// ListBox 下拉瀑布流浮现：首屏条目错峰进场，视口下方的条目先隐藏待命，
/// 等用户向下滚动进入视口时再逐条淡入 + 上浮 + 轻弹。已揭晓过的条目回滚不重复闪动。
/// </summary>
internal sealed class ListWaterfallReveal
{
    private static readonly IEasingFunction EaseOut = new CubicEase { EasingMode = EasingMode.EaseOut };

    private readonly ListBox _list;
    private readonly HashSet<object> _revealed = new(ReferenceEqualityComparer.Instance);
    private ScrollViewer? _scrollViewer;
    private bool _resetPending;
    private bool _needsResetOnVisible;
    private bool _renderRetryPending;

    public ListWaterfallReveal(ListBox list)
    {
        _list = list;
        _list.Loaded += OnLoaded;
        _list.Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        HookScrollViewer();
        var items = (INotifyCollectionChanged)_list.Items;
        items.CollectionChanged -= OnItemsChanged;
        items.CollectionChanged += OnItemsChanged;
        _list.IsVisibleChanged -= OnIsVisibleChanged;
        _list.IsVisibleChanged += OnIsVisibleChanged;
        ScheduleReset();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        ((INotifyCollectionChanged)_list.Items).CollectionChanged -= OnItemsChanged;
        _list.IsVisibleChanged -= OnIsVisibleChanged;
        _needsResetOnVisible = false;
        _renderRetryPending = false;

        if (_scrollViewer is not null)
        {
            _scrollViewer.ScrollChanged -= OnScrollChanged;
            _scrollViewer.SizeChanged -= OnSizeChanged;
            _scrollViewer = null;
        }
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is not true || !_list.IsLoaded) return;

        if (_needsResetOnVisible)
        {
            _needsResetOnVisible = false;
            ScheduleReset();
            return;
        }

        ScheduleRenderReveal();
    }

    private void HookScrollViewer()
    {
        if (_scrollViewer is not null) return;

        _scrollViewer = FindVisualChild<ScrollViewer>(_list);
        if (_scrollViewer is null) return;

        _scrollViewer.ScrollChanged += OnScrollChanged;
        _scrollViewer.SizeChanged += OnSizeChanged;
    }

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e) => ScheduleReset();

    private void OnScrollChanged(object sender, ScrollChangedEventArgs e) => _ = RevealVisibleItems();

    private void OnSizeChanged(object sender, SizeChangedEventArgs e) => _ = RevealVisibleItems();

    private void ScheduleReset()
    {
        if (_resetPending) return;
        _resetPending = true;

        _list.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            _resetPending = false;
            if (!_list.IsLoaded) return;

            HookScrollViewer();
            if (!_list.IsVisible || _scrollViewer is null || _scrollViewer.ActualHeight <= 0)
            {
                _needsResetOnVisible = true;
                return;
            }

            _needsResetOnVisible = false;
            _revealed.Clear();
            _scrollViewer.ScrollToTop();
            PrepareAllContainersHidden();
            if (!RevealVisibleItems())
                ScheduleRenderReveal();
        });
    }

    private void ScheduleRenderReveal()
    {
        if (_renderRetryPending) return;
        _renderRetryPending = true;

        _list.Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
            _renderRetryPending = false;
            if (!_list.IsLoaded) return;
            _ = RevealVisibleItems();
        });
    }

    private void PrepareAllContainersHidden()
    {
        for (var i = 0; i < _list.Items.Count; i++)
        {
            if (_list.ItemContainerGenerator.ContainerFromIndex(i) is not ListBoxItem container) continue;

            var (translate, scale) = EnsureRevealTransforms(container);
            container.BeginAnimation(UIElement.OpacityProperty, null);
            translate.BeginAnimation(TranslateTransform.YProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);

            container.Opacity = 0;
            translate.Y = 18;
            scale.ScaleX = 0.97;
            scale.ScaleY = 0.97;
        }
    }

    private bool RevealVisibleItems()
    {
        if (!_list.IsVisible || _scrollViewer is null || _scrollViewer.ActualHeight <= 0)
        {
            if (_list.Items.Count > 0) _needsResetOnVisible = true;
            return true;
        }

        var viewportHeight = _scrollViewer.ActualHeight;
        var batchIndex = 0;
        var hasUnmeasured = false;

        for (var i = 0; i < _list.Items.Count; i++)
        {
            var item = _list.Items[i];
            if (_list.ItemContainerGenerator.ContainerFromIndex(i) is not ListBoxItem container) continue;

            // 虚拟化回收的容器可能带着上一条的隐藏状态回来；已经揭晓过的条目直接复位显示。
            if (_revealed.Contains(item))
            {
                ShowImmediately(container);
                continue;
            }

            if (!container.IsVisible || container.ActualHeight <= 0)
            {
                hasUnmeasured = true;
                continue;
            }

            var top = container.TranslatePoint(new Point(0, 0), _scrollViewer).Y;
            var bottom = top + container.ActualHeight;

            if (top > viewportHeight + 10) continue;
            if (bottom < -10) continue;

            _revealed.Add(item);
            AnimateItemReveal(container, batchIndex++);
        }

        return !hasUnmeasured;
    }

    private static void ShowImmediately(ListBoxItem container)
    {
        var (translate, scale) = EnsureRevealTransforms(container);
        container.BeginAnimation(UIElement.OpacityProperty, null);
        translate.BeginAnimation(TranslateTransform.YProperty, null);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        container.Opacity = 1;
        translate.Y = 0;
        scale.ScaleX = 1;
        scale.ScaleY = 1;
    }

    private static void AnimateItemReveal(ListBoxItem container, int batchIndex)
    {
        var (translate, scale) = EnsureRevealTransforms(container);
        var delay = TimeSpan.FromMilliseconds(Math.Min(batchIndex, 10) * 44);
        var duration = TimeSpan.FromMilliseconds(280);

        container.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, duration)
        {
            BeginTime = delay,
            EasingFunction = EaseOut
        });
        translate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(18, 0, duration)
        {
            BeginTime = delay,
            EasingFunction = EaseOut
        });
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.97, 1, duration)
        {
            BeginTime = delay,
            EasingFunction = EaseOut
        });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.97, 1, duration)
        {
            BeginTime = delay,
            EasingFunction = EaseOut
        });
    }

    private static (TranslateTransform Translate, ScaleTransform Scale) EnsureRevealTransforms(ListBoxItem container)
    {
        if (container.RenderTransform is TransformGroup { Children.Count: >= 2 } group &&
            group.Children[0] is TranslateTransform existingTranslate &&
            group.Children[1] is ScaleTransform existingScale)
        {
            return (existingTranslate, existingScale);
        }

        var translate = new TranslateTransform();
        var scale = new ScaleTransform(1, 1);
        container.RenderTransformOrigin = new Point(0.5, 0.5);
        container.RenderTransform = new TransformGroup { Children = [translate, scale] };
        return (translate, scale);
    }

    private static T? FindVisualChild<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            var nested = FindVisualChild<T>(child);
            if (nested is not null) return nested;
        }
        return null;
    }
}
