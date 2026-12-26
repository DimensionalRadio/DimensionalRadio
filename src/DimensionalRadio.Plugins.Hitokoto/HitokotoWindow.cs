using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using DimensionalRadio.Plugins.Shared;

namespace DimensionalRadio.Plugins.Hitokoto;

/// <summary>桌面一言挂件窗口：透明极简或毛玻璃卡片，支持自动反色、双击换句与柔滑切句动效。</summary>
internal sealed class HitokotoWindow : Window, IManagedPanelWindow
{
    private const int GwlExStyle = -20;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;

    private static readonly string PlacementPath = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DimensionalRadio", "plugins-data", "hitokoto", "placement.json");

    private static readonly IEasingFunction EaseOut = CreateEaseOut();

    private readonly Action<string, string> _writeSetting;
    private readonly Action _onHide;
    private readonly Border _card;
    private readonly StackPanel _contentStack;
    private readonly TranslateTransform _contentSlide = new();
    private readonly TextBlock _quoteText;
    private readonly TextBlock _sourceText;
    private readonly DropShadowEffect _textShadow;
    private readonly DispatcherTimer _refreshTimer;
    private readonly DispatcherTimer _toneTimer;

    private HitokotoConfig _config;
    private HitokotoQuote _currentQuote;
    private bool? _usesLightText = true;
    private bool _hovered;
    private bool _dragging;
    private bool _moved;
    private PanelWindowDrag.Origin _dragOrigin;
    private Action _applyDesktopPin = () => { };
    private CancellationTokenSource? _fetchCts;
    private Window? _activeMenu;
    private CustomQuotesWindow? _editorWindow;

    public bool Locked => _config.Locked;

    public PanelBounds Bounds => new(Left, Top, ActualWidth, ActualHeight);

    public HitokotoWindow(HitokotoConfig config, Action<string, string> writeSetting, Action onHide)
    {
        _config = config;
        _writeSetting = writeSetting;
        _onHide = onHide;
        _currentQuote = HitokotoClient.PickFallback();

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        Topmost = !config.PinToDesktop && config.AlwaysOnTop;

        _textShadow = new DropShadowEffect
        {
            Color = Colors.Black,
            BlurRadius = 6,
            ShadowDepth = 0,
            Opacity = 0.68,
            RenderingBias = RenderingBias.Performance
        };

        _quoteText = new TextBlock
        {
            Text = _currentQuote.Text,
            FontWeight = FontWeights.Medium,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 26,
            Effect = _textShadow
        };

        _sourceText = new TextBlock
        {
            Text = _currentQuote.SourceLine,
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 8, 0, 0),
            Opacity = 0.82,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Effect = _textShadow
        };

        _contentStack = new StackPanel
        {
            RenderTransform = _contentSlide
        };
        _contentStack.Children.Add(_quoteText);
        _contentStack.Children.Add(_sourceText);

        _card = new Border
        {
            CornerRadius = new CornerRadius(14),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(18, 14, 18, 13),
            Margin = new Thickness(8),
            Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent,
            Child = _contentStack
        };

        Content = _card;

        MouseEnter += (_, _) =>
        {
            _hovered = true;
            UpdateVisualPalette();
        };
        MouseLeave += (_, _) =>
        {
            _hovered = false;
            UpdateVisualPalette();
        };
        MouseLeftButtonDown += OnLeftDown;
        MouseMove += OnMouseMoveDrag;
        MouseLeftButtonUp += OnLeftUp;
        MouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            ShowContextMenu();
        };

        _refreshTimer = new DispatcherTimer();
        _refreshTimer.Tick += (_, _) => _ = RefreshQuoteAsync(animate: true);

        _toneTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
        _toneTimer.Tick += (_, _) => SampleToneAndUpdate();

        Loaded += OnLoaded;
        Closed += OnWindowClosed;

        ApplyConfig(config);
        _ = RefreshQuoteAsync(animate: false);
    }

    public void SetLocked(bool locked)
    {
        _config = _config with { Locked = locked };
        _writeSetting("locked", locked ? "true" : "false");
        UpdateVisualPalette();
    }

    public void ApplyConfig(HitokotoConfig config)
    {
        var categoryChanged = !string.Equals(_config.Category, config.Category, StringComparison.Ordinal);
        _config = config;

        _quoteText.FontSize = config.FontSize;
        _quoteText.LineHeight = Math.Round(config.FontSize * 1.55);
        _quoteText.MaxWidth = config.MaxWidth;
        _sourceText.MaxWidth = config.MaxWidth;
        _sourceText.FontSize = Math.Max(11, Math.Round(config.FontSize * 0.72));
        _sourceText.Visibility = config.ShowSource && !string.IsNullOrEmpty(_currentQuote.SourceLine)
            ? Visibility.Visible
            : Visibility.Collapsed;

        Topmost = !config.PinToDesktop && config.AlwaysOnTop;
        _applyDesktopPin();

        if (config.RefreshInterval is { } interval)
        {
            _refreshTimer.Interval = interval;
            if (!_refreshTimer.IsEnabled) _refreshTimer.Start();
        }
        else
        {
            _refreshTimer.Stop();
        }

        if (config.AutoInverse)
        {
            if (!_toneTimer.IsEnabled) _toneTimer.Start();
        }
        else
        {
            _toneTimer.Stop();
            _usesLightText = true;
        }

        UpdateVisualPalette();
        if (categoryChanged) _ = RefreshQuoteAsync(animate: true);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var handle = new WindowInteropHelper(this).Handle;
        if (handle != IntPtr.Zero)
        {
            var style = GetWindowLong(handle, GwlExStyle);
            SetWindowLong(handle, GwlExStyle, style | WsExToolWindow | WsExNoActivate);
        }

        _applyDesktopPin = PanelDesktopPin.Attach(this, () => _config.PinToDesktop);
        PanelClickThrough.Attach(this, _ => false, () => _config.Locked && _config.ClickThrough);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        var restored = PanelPlacement.Restore(PanelPlacement.Read(PlacementPath), this, ActualWidth, ActualHeight);
        if (restored is not null)
        {
            Left = restored.Left;
            Top = restored.Top;
        }
        else
        {
            var work = SystemParameters.WorkArea;
            Left = Math.Max(work.Left + 24, work.Right - ActualWidth - 48);
            Top = Math.Max(work.Top + 24, work.Top + 96);
        }

        SampleToneAndUpdate();
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _refreshTimer.Stop();
        _toneTimer.Stop();
        CloseContextMenu();
        _editorWindow?.Close();
        _editorWindow = null;
        _fetchCts?.Cancel();
        _fetchCts?.Dispose();
        _fetchCts = null;
    }

    private void DisplayQuote(HitokotoQuote next, bool animate)
    {
        _currentQuote = next;
        _quoteText.Text = next.Text;
        _sourceText.Text = next.SourceLine;
        _sourceText.Visibility = _config.ShowSource && !string.IsNullOrEmpty(next.SourceLine)
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (animate && IsVisible)
        {
            var duration = TimeSpan.FromMilliseconds(240);
            _contentStack.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0, 1, duration) { EasingFunction = EaseOut, FillBehavior = FillBehavior.Stop });
            _contentSlide.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(5, 0, duration) { EasingFunction = EaseOut, FillBehavior = FillBehavior.Stop });
        }
    }

    private async Task RefreshQuoteAsync(bool animate)
    {
        _fetchCts?.Cancel();
        _fetchCts?.Dispose();
        var cts = new CancellationTokenSource();
        _fetchCts = cts;
        var token = cts.Token;

        try
        {
            var next = await HitokotoClient.FetchAsync(_config.Category, token, _currentQuote.Text);
            if (token.IsCancellationRequested) return;
            DisplayQuote(next, animate);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void SampleToneAndUpdate()
    {
        if (!_config.AutoInverse || !IsVisible) return;

        var bounds = AdaptiveLyricsTone.PhysicalBounds(this);
        if (bounds.IsEmpty) return;

        var sampled = AdaptiveLyricsTone.Resolve([bounds], _usesLightText);
        if (sampled is { } usesLightText && usesLightText != _usesLightText)
        {
            _usesLightText = usesLightText;
            UpdateVisualPalette();
        }
    }

    private void UpdateVisualPalette()
    {
        var lightText = _usesLightText != false;
        var palette = AdaptiveLyricsPalette.For(lightText);

        var textBrush = Freeze(palette.Text);
        var sourceBrush = Freeze(palette.TextWithAlpha(lightText ? (byte)0xD2 : (byte)0xC4));
        _quoteText.Foreground = textBrush;
        _sourceText.Foreground = sourceBrush;

        _textShadow.Color = palette.Shadow;
        _textShadow.Opacity = _config.UseCardStyle ? 0.0 : (lightText ? 0.72 : 0.55);

        if (_config.UseCardStyle)
        {
            _card.Background = Freeze(palette.Card);
            _card.BorderBrush = Freeze(palette.CardBorder);
        }
        else if (_hovered && !_config.Locked)
        {
            _card.Background = Freeze(lightText
                ? Color.FromArgb(0x28, 0x0A, 0x0C, 0x12)
                : Color.FromArgb(0x32, 0xFF, 0xFF, 0xFF));
            _card.BorderBrush = Freeze(lightText
                ? Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF)
                : Color.FromArgb(0x30, 0x0D, 0x0F, 0x14));
        }
        else
        {
            _card.Background = Brushes.Transparent;
            _card.BorderBrush = Brushes.Transparent;
        }

        Cursor = _config.Locked ? Cursors.Arrow : Cursors.SizeAll;
    }

    private void OnLeftDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            _dragging = false;
            _ = RefreshQuoteAsync(animate: true);
            return;
        }

        if (_config.Locked) return;
        if (!PanelWindowDrag.TryBegin(this, out _dragOrigin)) return;
        _dragging = true;
        _moved = false;
        CaptureMouse();
    }

    private void OnMouseMoveDrag(object sender, MouseEventArgs e)
    {
        if (!_dragging || e.LeftButton != MouseButtonState.Pressed) return;
        var delta = PanelWindowDrag.Move(this, _dragOrigin);
        if (Math.Abs(delta.X) > 1 || Math.Abs(delta.Y) > 1) _moved = true;
    }

    private void OnLeftUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        if (IsMouseCaptured) ReleaseMouseCapture();
        if (_moved)
            PanelPlacement.Remember(PlacementPath, this, Left, Top, ActualWidth, ActualHeight);
    }

    private void ShowContextMenu()
    {
        CloseContextMenu();

        // 直接继承主程序当前主题配色，不跟壁纸明暗硬编码黑白。
        var bg = ResolveAppBrush("PanelBrush", Color.FromArgb(0xF2, 0x1A, 0x1D, 0x26));
        var border = ResolveAppBrush("BorderBrush", Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF));
        var fg = ResolveAppBrush("TextBrush", Color.FromRgb(0xF1, 0xF5, 0xF9));
        var hover = ResolveAppBrush("AccentSoftBrush", Color.FromArgb(0x24, 0x7C, 0x8C, 0xFF));
        var accent = ResolveAppBrush("AccentBrush", Color.FromRgb(0x7C, 0x8C, 0xFF));
        var sep = ResolveAppBrush("BorderBrush", Color.FromArgb(0x1E, 0xFF, 0xFF, 0xFF));

        var panel = new StackPanel { MinWidth = 138 };

        Border Item(string label, string? right, Action action)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var tb = new TextBlock { Text = label, Foreground = fg, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(tb, 0);
            grid.Children.Add(tb);

            if (!string.IsNullOrEmpty(right))
            {
                var rt = new TextBlock { Text = right, Foreground = accent, FontSize = 11.5, FontWeight = FontWeights.SemiBold, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(rt, 1);
                grid.Children.Add(rt);
            }

            var b = new Border { CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 7, 10, 7), Background = Brushes.Transparent, Cursor = Cursors.Hand, Child = grid };
            b.MouseEnter += (_, _) => b.Background = hover;
            b.MouseLeave += (_, _) => b.Background = Brushes.Transparent;
            b.MouseLeftButtonUp += (_, _) =>
            {
                CloseContextMenu();
                action();
            };
            return b;
        }

        panel.Children.Add(Item("换一句", null, () => _ = RefreshQuoteAsync(animate: true)));
        panel.Children.Add(Item("复制句子", null, () =>
        {
            try { Clipboard.SetText(_currentQuote.FormatForCopy(_config.ShowSource)); } catch { }
        }));
        panel.Children.Add(Item("收藏当前句子", null, () =>
        {
            HitokotoClient.AddCustomQuote(_currentQuote);
            _editorWindow?.ReloadList();
        }));
        panel.Children.Add(Item("编辑自定义句子…", null, OpenCustomQuotesEditor));
        panel.Children.Add(new Rectangle { Height = 1, Fill = sep, Margin = new Thickness(6, 4, 6, 4) });
        panel.Children.Add(Item("锁定位置", _config.Locked ? "✓" : null, () => SetLocked(!_config.Locked)));
        panel.Children.Add(Item("隐藏挂件", null, _onHide));

        var menu = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ShowInTaskbar = false,
            Topmost = true,
            ResizeMode = ResizeMode.NoResize,
            SizeToContent = SizeToContent.WidthAndHeight,
            Content = new Border
            {
                CornerRadius = new CornerRadius(10),
                Background = bg,
                BorderBrush = border,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(5),
                Margin = new Thickness(8),
                Effect = new DropShadowEffect { Color = Colors.Black, BlurRadius = 14, ShadowDepth = 3, Opacity = 0.35, RenderingBias = RenderingBias.Performance },
                Child = panel
            }
        };

        _activeMenu = menu;
        menu.Deactivated += (_, _) => CloseContextMenu();
        menu.KeyDown += (_, args) => { if (args.Key == Key.Escape) CloseContextMenu(); };
        menu.Closed += (_, _) => { if (ReferenceEquals(_activeMenu, menu)) _activeMenu = null; };

        if (GetCursorPos(out var pt))
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            var scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1;
            var scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1;
            menu.Left = pt.X / scaleX;
            menu.Top = pt.Y / scaleY;
        }
        menu.Show();
        menu.Activate();
    }

    private void OpenCustomQuotesEditor()
    {
        if (_editorWindow is not null)
        {
            _editorWindow.ReloadList();
            _editorWindow.Activate();
            return;
        }

        _editorWindow = new CustomQuotesWindow(
            onShowQuote: quote => DisplayQuote(quote, animate: true),
            onQuotesChanged: () =>
            {
                if (_config.Category == "自定义") _ = RefreshQuoteAsync(animate: true);
            });
        _editorWindow.Closed += (_, _) => _editorWindow = null;
        _editorWindow.Show();
        _editorWindow.Activate();
    }

    private void CloseContextMenu()
    {
        var menu = _activeMenu;
        _activeMenu = null;
        menu?.Close();
    }

    private static Brush ResolveAppBrush(string key, Color fallback) =>
        Application.Current?.TryFindResource(key) as Brush ?? Freeze(fallback);

    private static SolidColorBrush Freeze(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static IEasingFunction CreateEaseOut()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        ease.Freeze();
        return ease;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int value);
}
