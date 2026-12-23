using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using DimensionalRadio.App.ViewModels;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 演出快捷编辑器：左图层、中画布、右属性。
/// 画布本身用 1600×900 逻辑坐标，选择框和把柄画在屏幕空间，缩放时不会跟着变粗。
/// </summary>
public partial class ShowEditorView : UserControl
{
    private enum DragMode { None, Move, Resize, Rotate }

    private static readonly (double Sx, double Sy)[] Handles =
    [
        (-1, -1), (0, -1), (1, -1), (1, 0),
        (1, 1), (0, 1), (-1, 1), (-1, 0)
    ];

    private static readonly Cursor[] HandleCursors =
    [
        Cursors.SizeNWSE, Cursors.SizeNS, Cursors.SizeNESW, Cursors.SizeWE,
        Cursors.SizeNWSE, Cursors.SizeNS, Cursors.SizeNESW, Cursors.SizeWE
    ];

    private const double StageW = 1600;
    private const double StageH = 900;
    private const double HandleHitPx = 9;
    private const double RotateHandlePx = 26;
    private const double SnapPx = 6;

    private ShowEditorViewModel? _vm;

    private readonly Brush _accentBrush;
    private readonly Brush _guideBrush;
    private readonly Brush _badgeBrush;

    private DragMode _drag = DragMode.None;
    private ShowElementItem? _activeItem;
    private ShowElementItem? _hover;
    private Point _dragStartPoint;
    private Rect _dragStartRect;
    private double _dragStartRotation;
    private readonly Dictionary<ShowElementItem, Point> _dragStarts = [];
    private int _handleIndex = -1;
    private readonly List<double> _guideXs = [];
    private readonly List<double> _guideYs = [];

    private bool _layersDragging;
    private Point _layersDragStartMouse;
    private double _layersStartX;
    private double _layersStartY;
    private bool _layersCollapsed;

    public ShowEditorView()
    {
        InitializeComponent();
        _accentBrush = TryFindResource("AccentBrush") as Brush ?? new SolidColorBrush(Color.FromRgb(0x7F, 0xB6, 0xFF));
        _guideBrush = new SolidColorBrush(Color.FromArgb(0xFF, 0x6F, 0xD3, 0xFF));
        _badgeBrush = new SolidColorBrush(Color.FromArgb(0xCC, 0x0D, 0x10, 0x18));
        _accentBrush.Freeze();
        _guideBrush.Freeze();
        _badgeBrush.Freeze();

        DataContextChanged += OnViewModelChanged;
    }

    private void OnViewModelChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_vm is not null)
        {
            _vm.SceneChanged -= OnSceneChanged;
            _vm.AutoZoomRequested -= OnAutoZoomRequested;
            _vm.PropertyChanged -= OnEditorPropertyChanged;
        }

        _vm = e.NewValue as ShowEditorViewModel;
        if (_vm is null) return;

        ScenePreview.Source = _vm.Show;
        ScenePreview.UseSampleText = true;
        ScenePreview.Scene = _vm.Scene;
        _vm.SceneChanged += OnSceneChanged;
        _vm.AutoZoomRequested += OnAutoZoomRequested;
        _vm.PropertyChanged += OnEditorPropertyChanged;

        ApplyZoom();
        if (_vm.IsOpen) HandleOpened();
    }

    private void HandleOpened()
    {
        ScenePreview.Scene = _vm?.Scene;
        OverlayCanvas.Visibility = _vm?.IsPreviewMode == true ? Visibility.Collapsed : Visibility.Visible;
        UpdateOverlay();
        Dispatcher.BeginInvoke(new Action(() =>
        {
            AutoFit();
            Focus();
        }), DispatcherPriority.Loaded);
    }

    private void HandleClosed()
    {
        if (InputCanvas.IsMouseCaptured) InputCanvas.ReleaseMouseCapture();
        _drag = DragMode.None;
        _activeItem = null;
        _hover = null;
        _handleIndex = -1;
        _dragStarts.Clear();
        _guideXs.Clear();
        _guideYs.Clear();
        OverlayCanvas.Children.Clear();
    }

    private void OnSceneChanged(object? sender, EventArgs e)
    {
        if (_vm is null) return;
        ScenePreview.Scene = _vm.Scene;
        UpdateOverlay();
    }

    private void OnAutoZoomRequested(object? sender, EventArgs e) => AutoFit();

    private void OnEditorPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_vm is null) return;
        switch (e.PropertyName)
        {
            case nameof(ShowEditorViewModel.SelectedItem):
                UpdateOverlay();
                break;
            case nameof(ShowEditorViewModel.Zoom):
                ApplyZoom();
                break;
            case nameof(ShowEditorViewModel.IsPreviewMode):
                if (_vm.IsPreviewMode && InputCanvas.IsMouseCaptured) InputCanvas.ReleaseMouseCapture();
                _drag = DragMode.None;
                _hover = null;
                _guideXs.Clear();
                _guideYs.Clear();
                OverlayCanvas.Visibility = _vm.IsPreviewMode ? Visibility.Collapsed : Visibility.Visible;
                UpdateOverlay();
                break;
            case nameof(ShowEditorViewModel.IsOpen):
                if (_vm.IsOpen) HandleOpened();
                else HandleClosed();
                break;
        }
    }

    private void ApplyZoom()
    {
        if (_vm is null) return;
        ZoomTransform.ScaleX = _vm.Zoom;
        ZoomTransform.ScaleY = _vm.Zoom;
        // 缩放变换要等这一帧布局完，TranslatePoint 才会返回新坐标。
        Dispatcher.BeginInvoke(UpdateOverlay, DispatcherPriority.Render);
    }

    private void AutoFit()
    {
        if (_vm is null || !_vm.IsOpen) return;
        var w = Viewport.ActualWidth - 56;
        var h = Viewport.ActualHeight - 56;
        if (w <= 100 || h <= 100) return;
        _vm.Zoom = Math.Clamp(Math.Min(w / StageW, h / StageH), 0.2, 1.0);
    }

    private void OnViewportSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_vm?.IsOpen == true && _vm.IsAutoZoom) AutoFit();
    }

    // ---------- 顶栏按钮 ----------

    private void OnCloseClick(object sender, RoutedEventArgs e) => _vm?.Close();

    private void OnZoomInClick(object sender, RoutedEventArgs e)
    {
        if (_vm is not null) _vm.SetManualZoom(_vm.Zoom + 0.1);
    }

    private void OnZoomOutClick(object sender, RoutedEventArgs e)
    {
        if (_vm is not null) _vm.SetManualZoom(_vm.Zoom - 0.1);
    }

    private void OnFitClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        if (_vm.IsAutoZoom) AutoFit();
        else _vm.IsAutoZoom = true;
    }

    private void OnViewportMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_vm is null || !_vm.IsOpen) return;
        e.Handled = true;
        _vm.SetManualZoom(_vm.Zoom + (e.Delta > 0 ? 0.1 : -0.1));
    }

    private void OnPickElementColor(object sender, RoutedEventArgs e)
    {
        if (_vm?.SelectedItem is not { } item) return;
        if (sender is not FrameworkElement { Tag: string field }) return;
        if (Window.GetWindow(this) is not { } owner) return;

        var current = field switch
        {
            "ShadowColor" => item.ShadowColor,
            "StrokeColor" => item.StrokeColor,
            "BorderColor" => item.BorderColor,
            _ => item.Color
        };

        var picker = new ColorPickerWindow(current) { Owner = owner };
        if (picker.ShowDialog() != true) return;

        var next = picker.SelectedHex;
        switch (field)
        {
            case "ShadowColor":
                item.ShadowColor = next;
                break;
            case "StrokeColor":
                item.StrokeColor = next;
                break;
            case "BorderColor":
                item.BorderColor = next;
                break;
            default:
                item.Color = next;
                if (item.Kind == DimensionalRadio.Core.Show.ShowElementKind.VinylRecord)
                    item.CoverStyle = "Custom";
                break;
        }
    }

    // ---------- 键盘 ----------

    private void OnEditorPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_vm is null || !_vm.IsOpen || Keyboard.FocusedElement is TextBoxBase) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var mods = Keyboard.Modifiers;

        if (key == Key.Escape && _vm.HasSelection)
        {
            _vm.Select(null);
            e.Handled = true;
            return;
        }

        if (_vm.IsPreviewMode) return;

        if (key == Key.A && mods.HasFlag(ModifierKeys.Control))
        {
            _vm.SelectAll();
            e.Handled = true;
            return;
        }

        if (key == Key.Delete && _vm.CanEditSelection)
        {
            _vm.DeleteSelectedCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (key == Key.D && mods.HasFlag(ModifierKeys.Control) && _vm.CanEditSelection)
        {
            _vm.DuplicateSelectedCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (key == Key.Z && mods.HasFlag(ModifierKeys.Control) && !mods.HasFlag(ModifierKeys.Shift) && _vm.CanUndo)
        {
            _vm.UndoCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (_vm.CanRedo
            && ((key == Key.Y && mods.HasFlag(ModifierKeys.Control))
                || (key == Key.Z && mods.HasFlag(ModifierKeys.Control) && mods.HasFlag(ModifierKeys.Shift))))
        {
            _vm.RedoCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (key is Key.Left or Key.Right or Key.Up or Key.Down)
        {
            if (!_vm.HasSelection) return;
            var step = mods.HasFlag(ModifierKeys.Shift) ? 10 : 1;
            var dx = key == Key.Left ? -step : key == Key.Right ? step : 0;
            var dy = key == Key.Up ? -step : key == Key.Down ? step : 0;
            _vm.NudgeSelection(dx, dy);
            e.Handled = true;
        }
    }

    // ---------- 画布鼠标交互 ----------

    private void OnStageMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_vm is null || !_vm.IsOpen || _vm.IsPreviewMode) return;
        var p = e.GetPosition(InputCanvas);
        Focus();
        var selected = _vm.SelectedItem;

        if (selected is not null && selected.IsVisible && !selected.IsLocked)
        {
            if (IsOverRotateHandle(selected, p))
            {
                BeginDrag(DragMode.Rotate, p, selected);
                InputCanvas.CaptureMouse();
                e.Handled = true;
                return;
            }

            var handle = FindHandle(selected, p);
            if (handle >= 0)
            {
                BeginDrag(DragMode.Resize, p, selected);
                _handleIndex = handle;
                InputCanvas.CaptureMouse();
                e.Handled = true;
                return;
            }
        }

        ShowElementItem? hit = null;
        foreach (var item in _vm.Elements)
        {
            if (!item.IsVisible) continue;
            if (HitTest(item, p))
            {
                hit = item;
                break;
            }
        }

        if (hit is null)
        {
            _vm.Select(null);
            UpdateOverlay();
            e.Handled = true;
            return;
        }

        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        if (ctrl)
            _vm.Select(hit, additive: true);
        else if (!_vm.IsSelected(hit))
            _vm.Select(hit);
        else
            _vm.SetPrimary(hit);

        if (!hit.IsLocked && _vm.IsSelected(hit))
        {
            BeginDrag(DragMode.Move, p, hit);
            InputCanvas.CaptureMouse();
        }
        UpdateOverlay();
        e.Handled = true;
    }

    private void BeginDrag(DragMode mode, Point p, ShowElementItem item)
    {
        _vm?.BeginGesture();
        _drag = mode;
        _activeItem = item;
        _dragStartPoint = p;
        _dragStartRect = new Rect(item.X, item.Y, item.Width, item.Height);
        _dragStartRotation = item.Rotation;
        _handleIndex = -1;
        _dragStarts.Clear();
        if (_vm is null) return;
        foreach (var selected in _vm.SelectedItems)
            _dragStarts[selected] = new Point(selected.X, selected.Y);
    }

    private void OnStageMouseMove(object sender, MouseEventArgs e)
    {
        if (_vm is null || !_vm.IsOpen || _vm.IsPreviewMode) return;
        var p = e.GetPosition(InputCanvas);

        if (_drag == DragMode.None)
        {
            UpdateHover(p);
            return;
        }

        var mods = Keyboard.Modifiers;
        switch (_drag)
        {
            case DragMode.Move:
                DoMove(p, mods);
                break;
            case DragMode.Resize:
                DoResize(p, mods);
                break;
            case DragMode.Rotate:
                DoRotate(p, mods);
                break;
        }
    }

    private void OnStageMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_drag == DragMode.None) return;
        _drag = DragMode.None;
        _vm?.EndGesture();
        _activeItem = null;
        _handleIndex = -1;
        _dragStarts.Clear();
        _guideXs.Clear();
        _guideYs.Clear();
        if (InputCanvas.IsMouseCaptured) InputCanvas.ReleaseMouseCapture();
        UpdateOverlay();
    }

    private void OnStageMouseLeave(object sender, MouseEventArgs e)
    {
        if (_drag != DragMode.None) return;
        if (_hover is null) return;
        _hover = null;
        InputCanvas.Cursor = Cursors.Arrow;
        UpdateOverlay();
    }

    private void UpdateHover(Point p)
    {
        if (_vm is null) return;
        ShowElementItem? next = null;
        foreach (var item in _vm.Elements)
        {
            if (!item.IsVisible) continue;
            if (HitTest(item, p))
            {
                next = ReferenceEquals(item, _vm.SelectedItem) ? null : item;
                break;
            }
        }
        if (!ReferenceEquals(next, _hover))
        {
            _hover = next;
            UpdateOverlay();
        }

        InputCanvas.Cursor = ResolveCursor(p);
    }

    private Cursor ResolveCursor(Point p)
    {
        if (_vm is null) return Cursors.Arrow;
        var selected = _vm.SelectedItem;
        if (selected is not null && selected.IsVisible && !selected.IsLocked)
        {
            if (IsOverRotateHandle(selected, p)) return Cursors.Hand;
            var handle = FindHandle(selected, p);
            if (handle >= 0) return HandleCursors[handle];
        }
        return _hover is not null ? Cursors.SizeAll : Cursors.Arrow;
    }

    private void DoMove(Point p, ModifierKeys mods)
    {
        var item = _activeItem;
        if (item is null || _vm is null) return;
        var x = _dragStartRect.X + (p.X - _dragStartPoint.X);
        var y = _dragStartRect.Y + (p.Y - _dragStartPoint.Y);
        var snap = !mods.HasFlag(ModifierKeys.Control);
        SnapMove(item, x, y, snap);

        if (_vm is not null && _vm.SelectionCount > 1)
        {
            var dx = item.X - _dragStartRect.X;
            var dy = item.Y - _dragStartRect.Y;
            foreach (var other in _vm.SelectedItems)
            {
                if (ReferenceEquals(other, item) || other.IsLocked) continue;
                if (!_dragStarts.TryGetValue(other, out var start)) continue;
                other.SetGeometry(ClampX(start.X + dx, other.Width), ClampY(start.Y + dy, other.Height), other.Width, other.Height);
            }
        }

        UpdateOverlay();
    }

    private void SnapMove(ShowElementItem item, double x, double y, bool enableSnap)
    {
        _guideXs.Clear();
        _guideYs.Clear();
        var w = item.Width;
        var h = item.Height;

        if (!enableSnap || _vm is null)
        {
            item.SetGeometry(ClampX(x, w), ClampY(y, h), w, h);
            return;
        }

        var tolerance = SnapPx / Math.Max(_vm.Zoom, 0.05);
        var xs = new List<double> { 0, StageW / 2, StageW };
        var ys = new List<double> { 0, StageH / 2, StageH };
        foreach (var other in _vm.Elements)
        {
            if (ReferenceEquals(other, item) || !other.IsVisible) continue;
            xs.Add(other.X);
            xs.Add(other.X + other.Width / 2);
            xs.Add(other.X + other.Width);
            ys.Add(other.Y);
            ys.Add(other.Y + other.Height / 2);
            ys.Add(other.Y + other.Height);
        }

        if (TrySnap([x, x + w / 2, x + w], xs, tolerance, out var dx, out var guideX))
        {
            x += dx;
            _guideXs.Add(guideX);
        }
        if (TrySnap([y, y + h / 2, y + h], ys, tolerance, out var dy, out var guideY))
        {
            y += dy;
            _guideYs.Add(guideY);
        }

        item.SetGeometry(ClampX(x, w), ClampY(y, h), w, h);
    }

    /// <summary>拿元素自己的左/中/右去贴参考线，返回偏移最小的一条。</summary>
    private static bool TrySnap(double[] anchors, List<double> candidates, double tolerance, out double delta, out double guide)
    {
        delta = 0;
        guide = 0;
        var best = tolerance + 0.001;
        var found = false;
        foreach (var candidate in candidates)
        {
            foreach (var anchor in anchors)
            {
                var d = candidate - anchor;
                var abs = Math.Abs(d);
                if (abs <= tolerance && abs < best)
                {
                    best = abs;
                    delta = d;
                    guide = candidate;
                    found = true;
                }
            }
        }
        return found;
    }

    private void DoResize(Point p, ModifierKeys mods)
    {
        var item = _activeItem;
        if (item is null || _handleIndex < 0 || _handleIndex >= Handles.Length) return;

        double w0 = _dragStartRect.Width, h0 = _dragStartRect.Height;
        var angle = _dragStartRotation;
        var center0 = new Point(_dragStartRect.X + w0 / 2, _dragStartRect.Y + h0 / 2);
        var (sx, sy) = Handles[_handleIndex];
        var local = Rotate(new Point(p.X - center0.X, p.Y - center0.Y), -angle);

        double newW = w0, newH = h0;
        const double minSize = 24;
        const double maxSize = 4000;
        if (sx != 0) newW = Math.Clamp(Math.Abs(local.X + sx * w0 / 2), minSize, maxSize);
        if (sy != 0) newH = Math.Clamp(Math.Abs(local.Y + sy * h0 / 2), minSize, maxSize);

        if (mods.HasFlag(ModifierKeys.Shift) && sx != 0 && sy != 0 && w0 > 0 && h0 > 0)
        {
            var scale = Math.Max(newW / w0, newH / h0);
            newW = w0 * scale;
            newH = h0 * scale;
            if (newW > maxSize || newH > maxSize)
            {
                var shrink = Math.Min(maxSize / newW, maxSize / newH);
                newW *= shrink;
                newH *= shrink;
            }
        }

        // 对边的点世界坐标不动，按新尺寸反推中心
        var anchorLocalOld = new Point(-sx * w0 / 2, -sy * h0 / 2);
        var anchorLocalNew = new Point(-sx * newW / 2, -sy * newH / 2);
        var ra = Rotate(anchorLocalOld, angle);
        var anchorWorld = new Point(center0.X + ra.X, center0.Y + ra.Y);
        var rn = Rotate(anchorLocalNew, angle);
        var center1 = new Point(anchorWorld.X - rn.X, anchorWorld.Y - rn.Y);

        item.SetGeometry(center1.X - newW / 2, center1.Y - newH / 2, newW, newH);
        UpdateOverlay();
    }

    private void DoRotate(Point p, ModifierKeys mods)
    {
        var item = _activeItem;
        if (item is null) return;

        var center = new Point(_dragStartRect.X + _dragStartRect.Width / 2, _dragStartRect.Y + _dragStartRect.Height / 2);
        var raw = Math.Atan2(p.Y - center.Y, p.X - center.X) * 180 / Math.PI + 90;
        raw = NormalizeAngle(raw);

        if (mods.HasFlag(ModifierKeys.Shift))
        {
            raw = NormalizeAngle(Math.Round(raw / 15) * 15);
        }
        else
        {
            foreach (var snap in new[] { -180.0, -90.0, 0.0, 90.0, 180.0 })
            {
                if (Math.Abs(raw - snap) <= 3.5)
                {
                    raw = snap;
                    break;
                }
            }
            raw = NormalizeAngle(raw);
        }

        item.Rotation = raw;
        UpdateOverlay();
    }

    // ---------- 命中测试 ----------

    private bool HitTest(ShowElementItem item, Point p)
    {
        var center = new Point(item.X + item.Width / 2, item.Y + item.Height / 2);
        var local = Rotate(new Point(p.X - center.X, p.Y - center.Y), -item.Rotation);
        return Math.Abs(local.X) <= item.Width / 2 && Math.Abs(local.Y) <= item.Height / 2;
    }

    private Point HandlePoint(ShowElementItem item, int index)
    {
        var (sx, sy) = Handles[index];
        return ToWorld(item, item.Width / 2 + sx * item.Width / 2, item.Height / 2 + sy * item.Height / 2);
    }

    private Point RotateHandlePoint(ShowElementItem item)
    {
        if (_vm is null) return new Point();
        var topCenter = ToWorld(item, item.Width / 2, 0);
        var dir = Rotate(new Point(0, -1), item.Rotation);
        var offset = RotateHandlePx / Math.Max(_vm.Zoom, 0.05);
        return new Point(topCenter.X + dir.X * offset, topCenter.Y + dir.Y * offset);
    }

    private int FindHandle(ShowElementItem item, Point p)
    {
        if (_vm is null) return -1;
        var tolerance = HandleHitPx / Math.Max(_vm.Zoom, 0.05);
        var best = tolerance + 0.001;
        var found = -1;
        for (var i = 0; i < Handles.Length; i++)
        {
            var hp = HandlePoint(item, i);
            var d = Distance(hp, p);
            if (d <= tolerance && d < best)
            {
                best = d;
                found = i;
            }
        }
        return found;
    }

    private bool IsOverRotateHandle(ShowElementItem item, Point p)
    {
        if (_vm is null) return false;
        var tolerance = (HandleHitPx + 1) / Math.Max(_vm.Zoom, 0.05);
        return Distance(RotateHandlePoint(item), p) <= tolerance;
    }

    /// <summary>元素本地坐标（左上角为 0,0）转舞台逻辑坐标，含旋转。</summary>
    private static Point ToWorld(ShowElementItem item, double localX, double localY)
    {
        var cx = item.X + item.Width / 2;
        var cy = item.Y + item.Height / 2;
        var v = Rotate(new Point(localX - item.Width / 2, localY - item.Height / 2), item.Rotation);
        return new Point(cx + v.X, cy + v.Y);
    }

    private static Point Rotate(Point v, double degrees)
    {
        var rad = degrees * Math.PI / 180;
        var cos = Math.Cos(rad);
        var sin = Math.Sin(rad);
        return new Point(v.X * cos - v.Y * sin, v.X * sin + v.Y * cos);
    }

    private static double Distance(Point a, Point b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static double NormalizeAngle(double angle)
    {
        while (angle > 180) angle -= 360;
        while (angle <= -180) angle += 360;
        return angle;
    }

    // 至少保留 40px 在画布内，避免比舞台更大的元素一移动就弹回 (0, 0)。
    private static double ClampX(double x, double width) => Math.Clamp(x, 40 - width, StageW - 40);
    private static double ClampY(double y, double height) => Math.Clamp(y, 40 - height, StageH - 40);

    // ---------- 选择框与参考线 ----------

    private void UpdateOverlay()
    {
        OverlayCanvas.Children.Clear();
        if (_vm is null || !_vm.IsOpen || _vm.IsPreviewMode) return;
        var s = _vm.Zoom;
        if (s <= 0.01) return;

        var origin = StageFrame.TranslatePoint(new Point(0, 0), OverlayCanvas);

        foreach (var gx in _guideXs)
            AddLine(origin.X + gx * s, origin.Y, origin.X + gx * s, origin.Y + StageH * s, _guideBrush, 1);
        foreach (var gy in _guideYs)
            AddLine(origin.X, origin.Y + gy * s, origin.X + StageW * s, origin.Y + gy * s, _guideBrush, 1);

        var selected = _vm.SelectedItem;
        if (_hover is not null && !_vm.IsSelected(_hover) && _hover.IsVisible)
            DrawFrame(_hover, origin, s, dashed: true, withHandles: false);

        foreach (var item in _vm.SelectedItems)
        {
            if (!item.IsVisible) continue;
            var primary = ReferenceEquals(item, selected);
            var editable = primary && _vm.SelectionCount == 1 && !item.IsLocked;
            DrawFrame(item, origin, s, dashed: !editable, withHandles: editable);
        }
    }

    private void DrawFrame(ShowElementItem item, Point origin, double scale, bool dashed, bool withHandles)
    {
        var w = Math.Max(2, item.Width * scale);
        var h = Math.Max(2, item.Height * scale);
        var frame = new Rectangle
        {
            Width = w,
            Height = h,
            Stroke = _accentBrush,
            StrokeThickness = 1.5,
            Fill = Brushes.Transparent,
            IsHitTestVisible = false,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new RotateTransform(item.Rotation)
        };
        if (dashed) frame.StrokeDashArray = new DoubleCollection { 4, 3 };
        Canvas.SetLeft(frame, origin.X + item.X * scale);
        Canvas.SetTop(frame, origin.Y + item.Y * scale);
        OverlayCanvas.Children.Add(frame);

        if (!withHandles) return;

        var topCenter = ToWorld(item, item.Width / 2, 0);
        var topScreen = new Point(origin.X + topCenter.X * scale, origin.Y + topCenter.Y * scale);
        var rotateLogical = RotateHandlePoint(item);
        var rotateScreen = new Point(origin.X + rotateLogical.X * scale, origin.Y + rotateLogical.Y * scale);
        AddLine(topScreen.X, topScreen.Y, rotateScreen.X, rotateScreen.Y, _accentBrush, 1.4);

        var rotateDot = new Ellipse { Width = 11, Height = 11, Fill = Brushes.White, Stroke = _accentBrush, StrokeThickness = 1.5 };
        Canvas.SetLeft(rotateDot, rotateScreen.X - 5.5);
        Canvas.SetTop(rotateDot, rotateScreen.Y - 5.5);
        OverlayCanvas.Children.Add(rotateDot);

        for (var i = 0; i < Handles.Length; i++)
        {
            var world = HandlePoint(item, i);
            var sp = new Point(origin.X + world.X * scale, origin.Y + world.Y * scale);
            var dot = new Border
            {
                Width = 9,
                Height = 9,
                CornerRadius = new CornerRadius(2),
                Background = Brushes.White,
                BorderBrush = _accentBrush,
                BorderThickness = new Thickness(1.5),
                IsHitTestVisible = false
            };
            Canvas.SetLeft(dot, sp.X - 4.5);
            Canvas.SetTop(dot, sp.Y - 4.5);
            OverlayCanvas.Children.Add(dot);
        }

        DrawBadge(item, origin, scale);
    }

    private void DrawBadge(ShowElementItem item, Point origin, double scale)
    {
        var text = _drag == DragMode.Rotate
            ? $"{item.Rotation:0}°"
            : $"{item.Width:0} × {item.Height:0}";
        var label = new TextBlock { Text = text, FontSize = 10.5, Foreground = Brushes.White };
        var badge = new Border
        {
            Background = _badgeBrush,
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(7, 2, 7, 3),
            Child = label,
            IsHitTestVisible = false
        };
        badge.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var bw = badge.DesiredSize.Width;
        var bh = badge.DesiredSize.Height;

        var bottomCenter = ToWorld(item, item.Width / 2, item.Height);
        var bx = origin.X + bottomCenter.X * scale - bw / 2;
        var by = origin.Y + bottomCenter.Y * scale + 10;
        bx = Math.Clamp(bx, 4, Math.Max(4, OverlayCanvas.ActualWidth - bw - 4));
        by = Math.Clamp(by, 4, Math.Max(4, OverlayCanvas.ActualHeight - bh - 4));

        Canvas.SetLeft(badge, bx);
        Canvas.SetTop(badge, by);
        OverlayCanvas.Children.Add(badge);
    }

    private void AddLine(double x1, double y1, double x2, double y2, Brush brush, double thickness)
    {
        var line = new Line
        {
            X1 = x1,
            Y1 = y1,
            X2 = x2,
            Y2 = y2,
            Stroke = brush,
            StrokeThickness = thickness,
            IsHitTestVisible = false
        };
        OverlayCanvas.Children.Add(line);
    }

    private void OnLayerPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_vm is null || !_vm.IsOpen || _vm.IsPreviewMode) return;
        if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) return;
        if (e.OriginalSource is not DependencyObject source) return;
        if (FindAncestor<ToggleButton>(source) is not null) return;
        if (FindAncestor<ListBoxItem>(source)?.DataContext is not ShowElementItem item) return;

        _vm.Select(item, additive: true);
        e.Handled = true;
        UpdateOverlay();
    }

    private void OnLayersPanelMouseWheel(object sender, MouseWheelEventArgs e)
    {
        // 图层列表自己滚动，不把滚轮冒泡给外层画布缩放。
        e.Handled = true;
    }

    private void OnLayersHeaderMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && FindAncestor<ButtonBase>(source) is not null)
            return;

        _layersDragging = true;
        _layersDragStartMouse = e.GetPosition(Viewport);
        _layersStartX = LayersPanelTransform.X;
        _layersStartY = LayersPanelTransform.Y;
        LayersPanelHeader.CaptureMouse();
        e.Handled = true;
    }

    private void OnLayersHeaderMouseMove(object sender, MouseEventArgs e)
    {
        if (!_layersDragging) return;
        var current = e.GetPosition(Viewport);
        var nextX = _layersStartX + (current.X - _layersDragStartMouse.X);
        var nextY = _layersStartY + (current.Y - _layersDragStartMouse.Y);

        var maxX = Math.Max(0, Viewport.ActualWidth - FloatingLayersPanel.ActualWidth - 24);
        var maxY = Math.Max(0, Viewport.ActualHeight - FloatingLayersPanel.ActualHeight - 24);
        LayersPanelTransform.X = Math.Clamp(nextX, -8, maxX);
        LayersPanelTransform.Y = Math.Clamp(nextY, -8, maxY);
        e.Handled = true;
    }

    private void OnLayersHeaderMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_layersDragging) return;
        _layersDragging = false;
        if (LayersPanelHeader.IsMouseCaptured) LayersPanelHeader.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void OnToggleLayersCollapseClick(object sender, RoutedEventArgs e)
    {
        _layersCollapsed = !_layersCollapsed;
        LayersPanelBody.Visibility = _layersCollapsed ? Visibility.Collapsed : Visibility.Visible;
        LayersCollapseGlyph.Text = _layersCollapsed ? "\uE70D" : "\uE70E";
    }

    private static T? FindAncestor<T>(DependencyObject current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match) return match;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }
}

/// <summary>色块描边跟自身颜色反着走：深色配浅边，浅色配深边，黑胶不会融进底板。</summary>
public sealed class ContrastBorderConverter : System.Windows.Data.IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
    {
        var color = value switch
        {
            SolidColorBrush solidBrush => solidBrush.Color,
            Color solid => solid,
            _ => Colors.Gray
        };
        var luminance = 0.299 * color.R + 0.587 * color.G + 0.114 * color.B;
        var edge = luminance < 150
            ? Color.FromArgb(0xD0, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(0xB0, 0x12, 0x14, 0x1A);
        var edgeBrush = new SolidColorBrush(edge);
        edgeBrush.Freeze();
        return edgeBrush;
    }

    public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
        throw new NotSupportedException();
}