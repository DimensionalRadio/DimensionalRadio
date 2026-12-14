using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using DimensionalRadio.Core.Storage;
using Microsoft.Win32;
using Path = System.Windows.Shapes.Path;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 贴合 Windows 任务栏空白区的常驻迷你控制条（汽水音乐同款形态）：
/// 支持封面点击直达正在播放、歌名/实时歌词切换、矢量播控按钮、水平拖动微调与任务栏深浅色自适应。
/// </summary>
internal sealed class TaskbarControllerWindow : Window
{
    private const int GwlExStyle = -20;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;

    private static readonly IntPtr HwndTopMost = new(-1);
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;

    [StructLayout(LayoutKind.Sequential)]
    private struct RectNative
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PointNative
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int newStyle);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr hwndParent, IntPtr hwndChildAfter, string lpszClass, string? lpszWindow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RectNative lpRect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out PointNative lpPoint);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    private static readonly Geometry PrevGeom = Geometry.Parse("M2.5,2 L2.5,10 M9.5,2 L4,6 L9.5,10 Z");
    private static readonly Geometry NextGeom = Geometry.Parse("M2.5,2 L8,6 L2.5,10 Z M9.5,2 L9.5,10");
    private static readonly Geometry PlayGeom = Geometry.Parse("M3,1.8 L10.5,6 L3,10.2 Z");
    private static readonly Geometry PauseGeom = Geometry.Parse("M2.5,2 L4.8,2 L4.8,10 L2.5,10 Z M7.2,2 L9.5,2 L9.5,10 L7.2,10 Z");
    private static readonly Geometry MusicNoteGeom = Geometry.Parse("M8.5,2 L8.5,8.5 A1.8,1.8 0 1 1 6.7,6.7 L6.7,3.5 L11,2.5 L11,7.5 A1.8,1.8 0 1 1 9.2,5.7");

    private static readonly Brush FadeRightMask = CreateFadeMask((0.0, 255), (0.95, 255), (1.0, 0));
    private static readonly Brush FadeBothMask = CreateFadeMask((0.0, 0), (0.04, 255), (0.96, 255), (1.0, 0));
    private static readonly Brush FadeLeftMask = CreateFadeMask((0.0, 0), (0.05, 255), (1.0, 255));

    private static Brush CreateFadeMask(params (double Offset, byte Alpha)[] stops)
    {
        var mask = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 0)
        };
        foreach (var (offset, alpha) in stops)
            mask.GradientStops.Add(new GradientStop(Color.FromArgb(alpha, 0, 0, 0), offset));
        mask.Freeze();
        return mask;
    }

    private readonly LyricsBoard _lyricsBoard;
    private readonly Action _onOpenNowPlaying;
    private readonly Action _onPrevious;
    private readonly Action _onPlayPause;
    private readonly Action _onNext;
    private readonly Action<double> _onOffsetChanged;
    private readonly Action<bool> _onToggleLocked;
    private readonly Action _onDisable;

    private readonly Border _shell;
    private readonly Border _coverBox;
    private readonly Image _coverImage;
    private readonly Path _coverFallbackIcon;
    private readonly StackPanel _textStack;
    private readonly Canvas _primaryClip;
    private readonly TranslateTransform _marqueeTransform = new();
    private readonly TextBlock _primaryText;
    private readonly TextBlock _secondaryText;
    private readonly DispatcherTimer _marqueeTimer;
    private double _marqueeOverflow;
    private double _marqueeElapsed;
    private double _marqueeHeadPause = 0.7;
    private double _marqueeSpeed = 42.0;
    private DateTime _lastMarqueeUtc;
    private readonly Path _prevIcon;
    private readonly Path _playPauseIcon;
    private readonly Path _nextIcon;
    private readonly Button[] _controlButtons;
    private Window? _activeMenu;
    private Window? _activeSubMenu;
    private DispatcherTimer? _subMenuCloseTimer;

    private bool? _isLightTaskbar;
    private Brush _hoverBg = new SolidColorBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF));
    private Brush _hoverBorder = new SolidColorBrush(Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF));
    private Brush _btnHoverBg = new SolidColorBrush(Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF));

    private string _coverSig = string.Empty;
    private bool _hasSession;
    private bool _isPlaying;
    private string _title = string.Empty;
    private string _artist = string.Empty;
    private string _lyricText = string.Empty;
    private double _lyricDuration;
    private double _lyricElapsed;
    private bool _showLyrics = true;
    private TaskbarControllerPosition _position = TaskbarControllerPosition.Auto;
    private double _offsetX;
    private bool _locked;
    private bool _taskbarCentered = Environment.OSVersion.Version.Build >= 22000;
    private bool _widgetsEnabled;

    private double _baseLeft;
    private double _minLeft;
    private double _maxLeft;
    private bool _isDragging;
    private bool _pressedOnDragZone;
    private bool _pressedOnCover;
    private int _dragStartCursorX;
    private double _dragStartWindowLeft;
    private double _lastDipScale = 1.0;
    private DateTime _lastThemeCheckUtc = DateTime.MinValue;

    public TaskbarControllerWindow(
        LyricsBoard lyricsBoard,
        Action onOpenNowPlaying,
        Action onPrevious,
        Action onPlayPause,
        Action onNext,
        Action<double> onOffsetChanged,
        Action<bool> onToggleLocked,
        Action onDisable)
    {
        _lyricsBoard = lyricsBoard;
        _onOpenNowPlaying = onOpenNowPlaying;
        _onPrevious = onPrevious;
        _onPlayPause = onPlayPause;
        _onNext = onNext;
        _onOffsetChanged = onOffsetChanged;
        _onToggleLocked = onToggleLocked;
        _onDisable = onDisable;

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        Width = 304;
        Height = 38;

        _coverImage = new Image
        {
            Stretch = Stretch.UniformToFill,
            Visibility = Visibility.Collapsed
        };
        RenderOptions.SetBitmapScalingMode(_coverImage, BitmapScalingMode.HighQuality);

        _coverFallbackIcon = new Path
        {
            Data = MusicNoteGeom,
            StrokeThickness = 1.4,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Width = 14,
            Height = 14,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var coverGrid = new Grid();
        coverGrid.Children.Add(_coverFallbackIcon);
        coverGrid.Children.Add(_coverImage);

        _coverBox = new Border
        {
            Width = 28,
            Height = 28,
            CornerRadius = new CornerRadius(6),
            ClipToBounds = true,
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = Cursors.Hand,
            ToolTip = "打开正在播放",
            Child = coverGrid
        };

        _primaryText = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransform = _marqueeTransform
        };
        Canvas.SetLeft(_primaryText, 0);
        Canvas.SetTop(_primaryText, 0);

        _primaryClip = new Canvas
        {
            Height = 17,
            ClipToBounds = true
        };
        _primaryClip.Children.Add(_primaryText);
        _primaryClip.SizeChanged += (_, _) => ResetMarquee();

        _secondaryText = new TextBlock
        {
            FontSize = 10.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, -1, 0, 0)
        };

        _textStack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Background = new SolidColorBrush(Color.FromArgb(0x01, 0x00, 0x00, 0x00)),
            Cursor = Cursors.SizeWE
        };
        _textStack.Children.Add(_primaryClip);
        _textStack.Children.Add(_secondaryText);

        _marqueeTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(16)
        };
        _marqueeTimer.Tick += (_, _) => TickMarquee();

        var prevBtn = CreateIconButton(PrevGeom, "上一首", _onPrevious, out _prevIcon, isStroke: true);
        var playBtn = CreateIconButton(PlayGeom, "播放 / 暂停", _onPlayPause, out _playPauseIcon, isStroke: false);
        var nextBtn = CreateIconButton(NextGeom, "下一首", _onNext, out _nextIcon, isStroke: true);
        _controlButtons = [prevBtn, playBtn, nextBtn];

        var controlsPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0)
        };
        controlsPanel.Children.Add(prevBtn);
        controlsPanel.Children.Add(playBtn);
        controlsPanel.Children.Add(nextBtn);

        var rootGrid = new Grid();
        rootGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        rootGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rootGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        Grid.SetColumn(_coverBox, 0);
        Grid.SetColumn(_textStack, 1);
        Grid.SetColumn(controlsPanel, 2);
        rootGrid.Children.Add(_coverBox);
        rootGrid.Children.Add(_textStack);
        rootGrid.Children.Add(controlsPanel);

        _shell = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(6, 3, 4, 3),
            Background = new SolidColorBrush(Color.FromArgb(0x01, 0x00, 0x00, 0x00)),
            BorderBrush = Brushes.Transparent,
            Child = rootGrid
        };

        _shell.MouseEnter += (_, _) =>
        {
            _shell.Background = _hoverBg;
            _shell.BorderBrush = _hoverBorder;
        };
        _shell.MouseLeave += (_, _) =>
        {
            if (_isDragging) return;
            _shell.Background = new SolidColorBrush(Color.FromArgb(0x01, 0x00, 0x00, 0x00));
            _shell.BorderBrush = Brushes.Transparent;
        };

        _coverBox.MouseLeftButtonDown += (s, e) => BeginDragCheck(e, onCover: true);
        _textStack.MouseLeftButtonDown += (s, e) => BeginDragCheck(e, onCover: false);
        _shell.MouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            ShowContextMenu();
        };
        MouseMove += OnWindowMouseMove;
        MouseLeftButtonUp += OnWindowMouseUp;

        Content = _shell;

        ApplyTaskbarTheme(force: true);
        RefreshTaskbarLayoutFlags();
        _lyricsBoard.Updated += OnLyricUpdated;
        UpdateTexts();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        var style = GetWindowLong(hwnd, GwlExStyle);
        SetWindowLong(hwnd, GwlExStyle, style | WsExToolWindow | WsExNoActivate);
    }

    protected override void OnClosed(EventArgs e)
    {
        _marqueeTimer.Stop();
        CloseContextMenu();
        _lyricsBoard.Updated -= OnLyricUpdated;
        base.OnClosed(e);
    }

    public void UpdatePlayback(
        bool hasSession,
        bool isPlaying,
        string title,
        string artist,
        byte[]? artwork,
        bool showLyrics,
        TaskbarControllerPosition position,
        double offsetX,
        bool locked)
    {
        var trackChanged = !string.Equals(_title, title, StringComparison.Ordinal) ||
                           !string.Equals(_artist, artist, StringComparison.Ordinal);

        _hasSession = hasSession;
        _isPlaying = isPlaying;
        _title = title;
        _artist = artist;
        _showLyrics = showLyrics;
        _position = position;
        _offsetX = offsetX;
        _locked = locked;
        if (trackChanged)
        {
            _lyricText = string.Empty;
            _lyricDuration = 0;
            _lyricElapsed = 0;
        }

        _playPauseIcon.Data = isPlaying ? PauseGeom : PlayGeom;
        _textStack.Cursor = locked ? Cursors.Arrow : Cursors.SizeWE;

        UpdateCover(artwork);
        UpdateTexts();
    }

    public void SyncTaskbarPlacement(bool fullscreenBlocked)
    {
        if (fullscreenBlocked)
        {
            if (IsVisible)
            {
                _marqueeTimer.Stop();
                Hide();
            }
            return;
        }

        var trayHwnd = FindWindow("Shell_TrayWnd", null);
        if (trayHwnd == IntPtr.Zero || !GetWindowRect(trayHwnd, out var trayRect))
        {
            if (IsVisible)
            {
                _marqueeTimer.Stop();
                Hide();
            }
            return;
        }

        var scale = GetDipScale(trayHwnd);
        _lastDipScale = scale;

        var trayLeft = trayRect.Left * scale;
        var trayTop = trayRect.Top * scale;
        var trayRight = trayRect.Right * scale;
        var trayBottom = trayRect.Bottom * scale;
        var trayWidth = trayRight - trayLeft;
        var trayHeight = trayBottom - trayTop;

        // 非底部任务栏、高度异常或任务栏自动隐藏滑出屏幕底部时隐藏控制器
        if (trayWidth <= trayHeight || trayHeight < 20 || trayTop >= SystemParameters.PrimaryScreenHeight - 4)
        {
            if (IsVisible)
            {
                _marqueeTimer.Stop();
                Hide();
            }
            return;
        }

        if ((DateTime.UtcNow - _lastThemeCheckUtc).TotalSeconds >= 2.5)
        {
            _lastThemeCheckUtc = DateTime.UtcNow;
            ApplyTaskbarTheme(force: false);
            RefreshTaskbarLayoutFlags();
        }

        Height = Math.Clamp(trayHeight - 8, 30, 42);

        var notifyHwnd = FindWindowEx(trayHwnd, IntPtr.Zero, "TrayNotifyWnd", null);
        var notifyLeft = trayRight - 220;
        if (notifyHwnd != IntPtr.Zero && GetWindowRect(notifyHwnd, out var notifyRect))
            notifyLeft = notifyRect.Left * scale;

        var leftSafeStart = trayLeft + (_taskbarCentered && _widgetsEnabled ? 168 : 12);
        var rightSafeLeft = notifyLeft - Width - 8;

        _baseLeft = _position switch
        {
            TaskbarControllerPosition.Right => rightSafeLeft,
            TaskbarControllerPosition.Left => leftSafeStart,
            _ => ResolveAutoBaseLeft(trayRight, notifyLeft, leftSafeStart, rightSafeLeft)
        };

        _minLeft = trayLeft + 4;
        _maxLeft = Math.Max(_minLeft, Math.Min(trayRight - Width - 4, notifyLeft - Width - 6));

        if (!_isDragging)
            Left = Math.Clamp(_baseLeft + _offsetX, _minLeft, _maxLeft);

        Top = trayTop + (trayHeight - Height) / 2;

        if (!IsVisible)
        {
            Show();
            ResetMarquee();
        }

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
            SetWindowPos(hwnd, HwndTopMost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
    }

    private void OnLyricUpdated(LyricFrame frame)
    {
        var next = frame.Playing ? frame.Text.Trim() : string.Empty;
        _lyricDuration = frame.Playing ? frame.Duration : 0;
        _lyricElapsed = frame.Playing ? frame.Elapsed : 0;
        if (string.Equals(_lyricText, next, StringComparison.Ordinal)) return;
        _lyricText = next;
        UpdateTexts();
    }

    private void UpdateTexts()
    {
        string nextPrimary;
        string nextSecondary;

        if (!_hasSession || string.IsNullOrWhiteSpace(_title))
        {
            nextPrimary = "次元电台";
            nextSecondary = "等待播放";
        }
        else if (_showLyrics && !IsPlaceholderLyric(_lyricText))
        {
            nextPrimary = _lyricText;
            nextSecondary = string.IsNullOrWhiteSpace(_artist) ? _title : $"{_title} · {_artist}";
        }
        else
        {
            nextPrimary = _title;
            nextSecondary = string.IsNullOrWhiteSpace(_artist) ? "未知歌手" : _artist;
        }

        _secondaryText.Text = nextSecondary;
        if (!string.Equals(_primaryText.Text, nextPrimary, StringComparison.Ordinal))
        {
            _primaryText.Text = nextPrimary;
            ResetMarquee();
        }
    }

    private static bool IsPlaceholderLyric(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;

        var trimmed = text.Trim();
        var stripped = trimmed.Trim('♪', '♫', '·', '•', '.', '…', '~', '-', '_', ' ');
        if (stripped.Length == 0) return true;

        if (trimmed.Equals("instrumental", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("pure music", StringComparison.OrdinalIgnoreCase))
            return true;

        return trimmed.Contains("纯音乐", StringComparison.Ordinal) ||
               trimmed.Contains("純音樂", StringComparison.Ordinal) ||
               trimmed.Contains("暂无歌词", StringComparison.Ordinal) ||
               trimmed.Contains("暫無歌詞", StringComparison.Ordinal) ||
               trimmed.Contains("无歌词", StringComparison.Ordinal) ||
               trimmed.Contains("無歌詞", StringComparison.Ordinal) ||
               trimmed.Contains("没有歌词", StringComparison.Ordinal) ||
               trimmed.Contains("沒有歌詞", StringComparison.Ordinal) ||
               trimmed.Contains("no lyrics", StringComparison.OrdinalIgnoreCase);
    }

    private void ResetMarquee()
    {
        _marqueeTimer.Stop();
        _marqueeTransform.X = 0;
        _marqueeElapsed = 0;

        var viewportWidth = _primaryClip.ActualWidth;
        if (!IsVisible || viewportWidth <= 4 || string.IsNullOrWhiteSpace(_primaryText.Text))
        {
            _primaryClip.OpacityMask = null;
            _marqueeOverflow = 0;
            return;
        }

        _primaryText.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var overflow = _primaryText.DesiredSize.Width - viewportWidth;
        if (overflow <= 1)
        {
            _primaryClip.OpacityMask = null;
            _marqueeOverflow = 0;
            return;
        }

        var showingLyric = _hasSession && _showLyrics && !IsPlaceholderLyric(_lyricText);
        if (showingLyric && _lyricDuration > 0.6)
        {
            _marqueeHeadPause = Math.Clamp(_lyricDuration * 0.14, 0.25, 0.7);
            var tailReserve = Math.Clamp(_lyricDuration * 0.12, 0.2, 0.6);
            var scrollTime = Math.Max(0.4, _lyricDuration - _marqueeHeadPause - tailReserve);
            _marqueeSpeed = Math.Clamp(overflow / scrollTime, 18.0, 140.0);
            _marqueeElapsed = _lyricElapsed > 0 ? Math.Min(_lyricElapsed, _lyricDuration) : 0;
        }
        else
        {
            _marqueeHeadPause = 0.7;
            _marqueeSpeed = 42.0;
            _marqueeElapsed = 0;
        }

        _marqueeOverflow = overflow;
        _lastMarqueeUtc = DateTime.UtcNow;
        ApplyMarqueePosition();
    }

    private void TickMarquee()
    {
        if (!IsVisible || _marqueeOverflow <= 1)
        {
            _marqueeTimer.Stop();
            return;
        }

        var now = DateTime.UtcNow;
        var dt = Math.Clamp((now - _lastMarqueeUtc).TotalSeconds, 0, 0.1);
        _lastMarqueeUtc = now;
        _marqueeElapsed += dt;

        ApplyMarqueePosition();
    }

    private void ApplyMarqueePosition()
    {
        if (_marqueeElapsed < _marqueeHeadPause)
        {
            _marqueeTransform.X = 0;
            _primaryClip.OpacityMask = FadeRightMask;
            if (!_marqueeTimer.IsEnabled) _marqueeTimer.Start();
            return;
        }

        var offset = (_marqueeElapsed - _marqueeHeadPause) * _marqueeSpeed;
        if (offset >= _marqueeOverflow)
        {
            _marqueeTransform.X = -_marqueeOverflow;
            _primaryClip.OpacityMask = FadeLeftMask;
            _marqueeTimer.Stop();
            return;
        }

        _marqueeTransform.X = -offset;
        _primaryClip.OpacityMask = FadeBothMask;
        if (!_marqueeTimer.IsEnabled) _marqueeTimer.Start();
    }

    private void UpdateCover(byte[]? artwork)
    {
        var sig = artwork is { Length: > 0 }
            ? $"{artwork.Length}:{artwork[0]}:{artwork[artwork.Length / 2]}:{artwork[^1]}"
            : string.Empty;
        if (string.Equals(sig, _coverSig, StringComparison.Ordinal)) return;
        _coverSig = sig;

        if (artwork is not { Length: > 0 })
        {
            _coverImage.Source = null;
            _coverImage.Visibility = Visibility.Collapsed;
            _coverFallbackIcon.Visibility = Visibility.Visible;
            return;
        }

        try
        {
            using var ms = new MemoryStream(artwork, writable: false);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 64;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();

            _coverImage.Source = bmp;
            _coverImage.Visibility = Visibility.Visible;
            _coverFallbackIcon.Visibility = Visibility.Collapsed;
        }
        catch
        {
            _coverImage.Source = null;
            _coverImage.Visibility = Visibility.Collapsed;
            _coverFallbackIcon.Visibility = Visibility.Visible;
        }
    }

    private void ApplyTaskbarTheme(bool force)
    {
        var light = ReadSystemUsesLightTheme();
        if (!force && _isLightTaskbar == light) return;
        _isLightTaskbar = light;

        if (light)
        {
            _primaryText.Foreground = FreezeBrush(Color.FromRgb(0x1A, 0x1D, 0x24));
            _secondaryText.Foreground = FreezeBrush(Color.FromRgb(0x5A, 0x62, 0x70));
            _coverBox.Background = FreezeBrush(Color.FromArgb(0x16, 0x00, 0x00, 0x00));
            _coverFallbackIcon.Stroke = FreezeBrush(Color.FromRgb(0x3B, 0x42, 0x52));
            _hoverBg = FreezeBrush(Color.FromArgb(0x18, 0x00, 0x00, 0x00));
            _hoverBorder = FreezeBrush(Color.FromArgb(0x1A, 0x00, 0x00, 0x00));
            _btnHoverBg = FreezeBrush(Color.FromArgb(0x1C, 0x00, 0x00, 0x00));

            var iconBrush = FreezeBrush(Color.FromRgb(0x1F, 0x24, 0x30));
            _prevIcon.Stroke = iconBrush;
            _nextIcon.Stroke = iconBrush;
            _playPauseIcon.Fill = iconBrush;
        }
        else
        {
            _primaryText.Foreground = FreezeBrush(Color.FromRgb(0xF5, 0xF7, 0xFA));
            _secondaryText.Foreground = FreezeBrush(Color.FromRgb(0xA8, 0xB2, 0xC4));
            _coverBox.Background = FreezeBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF));
            _coverFallbackIcon.Stroke = FreezeBrush(Color.FromRgb(0xD8, 0xDF, 0xEA));
            _hoverBg = FreezeBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF));
            _hoverBorder = FreezeBrush(Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF));
            _btnHoverBg = FreezeBrush(Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF));

            var iconBrush = FreezeBrush(Color.FromRgb(0xF5, 0xF7, 0xFA));
            _prevIcon.Stroke = iconBrush;
            _nextIcon.Stroke = iconBrush;
            _playPauseIcon.Fill = iconBrush;
        }

        foreach (var btn in _controlButtons)
            btn.Tag = _btnHoverBg;
    }

    private Button CreateIconButton(Geometry geometry, string tooltip, Action onClick, out Path iconPath, bool isStroke)
    {
        iconPath = new Path
        {
            Data = geometry,
            Width = 11,
            Height = 11,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (isStroke)
        {
            iconPath.StrokeThickness = 1.6;
            iconPath.StrokeStartLineCap = PenLineCap.Round;
            iconPath.StrokeEndLineCap = PenLineCap.Round;
            iconPath.StrokeLineJoin = PenLineJoin.Round;
        }

        var bd = new Border
        {
            Width = 26,
            Height = 26,
            CornerRadius = new CornerRadius(13),
            Background = Brushes.Transparent,
            Child = iconPath
        };

        var btn = new Button
        {
            Width = 26,
            Height = 26,
            Padding = new Thickness(0),
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            ToolTip = tooltip,
            Content = bd,
            Focusable = false,
            Template = CreateCircleButtonTemplate()
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static ControlTemplate CreateCircleButtonTemplate()
    {
        var template = new ControlTemplate(typeof(Button));
        var root = new FrameworkElementFactory(typeof(Border));
        root.Name = "BtnBg";
        root.SetValue(Border.CornerRadiusProperty, new CornerRadius(13));
        root.SetValue(Border.BackgroundProperty, Brushes.Transparent);

        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenter.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        root.AppendChild(presenter);

        template.VisualTree = root;

        var setter = new Setter(Border.BackgroundProperty,
            new System.Windows.Data.Binding(nameof(Tag)) { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.TemplatedParent) })
        {
            TargetName = "BtnBg"
        };
        var trigger = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        trigger.Setters.Add(setter);
        template.Triggers.Add(trigger);
        return template;
    }

    private void BeginDragCheck(MouseButtonEventArgs e, bool onCover)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        _pressedOnDragZone = true;
        _pressedOnCover = onCover;
        _isDragging = false;
        _dragStartWindowLeft = Left;
        if (GetCursorPos(out var pt))
            _dragStartCursorX = pt.X;
    }

    private void OnWindowMouseMove(object sender, MouseEventArgs e)
    {
        if (_locked || !_pressedOnDragZone || e.LeftButton != MouseButtonState.Pressed) return;
        if (!GetCursorPos(out var pt)) return;

        var scale = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformFromDevice.M11 ?? _lastDipScale;
        var dx = (pt.X - _dragStartCursorX) * scale;

        if (!_isDragging && Math.Abs(dx) >= 4)
        {
            _isDragging = true;
            CaptureMouse();
        }

        if (_isDragging)
            Left = Math.Clamp(_dragStartWindowLeft + dx, _minLeft, _maxLeft);
    }

    private void OnWindowMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_pressedOnDragZone || e.ChangedButton != MouseButton.Left) return;

        var wasDragging = _isDragging;
        var wasOnCover = _pressedOnCover;
        _pressedOnDragZone = false;
        _pressedOnCover = false;
        _isDragging = false;

        if (IsMouseCaptured) ReleaseMouseCapture();

        if (wasDragging)
        {
            var newOffset = Math.Round(Left - _baseLeft, 1);
            _offsetX = newOffset;
            _onOffsetChanged(newOffset);
        }
        else if (wasOnCover)
        {
            _onOpenNowPlaying();
        }
    }

    private void CloseContextMenu()
    {
        StopSubMenuCloseTimer();
        CloseSubMenu();
        if (_activeMenu is null) return;
        var m = _activeMenu;
        _activeMenu = null;
        try { m.Close(); } catch { }
    }

    private void CloseSubMenu()
    {
        if (_activeSubMenu is null) return;
        var s = _activeSubMenu;
        _activeSubMenu = null;
        try { s.Close(); } catch { }
    }

    private void StopSubMenuCloseTimer()
    {
        _subMenuCloseTimer?.Stop();
        _subMenuCloseTimer = null;
    }

    private void ScheduleCloseSubMenu()
    {
        StopSubMenuCloseTimer();
        _subMenuCloseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        _subMenuCloseTimer.Tick += (_, _) =>
        {
            StopSubMenuCloseTimer();
            if (_activeSubMenu is { IsMouseOver: true }) return;
            CloseSubMenu();
        };
        _subMenuCloseTimer.Start();
    }

    private void CheckMenuHierarchyFocus()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            var fgHwnd = GetForegroundWindow();
            var mainHwnd = _activeMenu is not null ? new WindowInteropHelper(_activeMenu).Handle : IntPtr.Zero;
            var subHwnd = _activeSubMenu is not null ? new WindowInteropHelper(_activeSubMenu).Handle : IntPtr.Zero;
            if (fgHwnd != IntPtr.Zero && (fgHwnd == mainHwnd || fgHwnd == subHwnd)) return;
            CloseContextMenu();
        });
    }

    private void ShowContextMenu()
    {
        CloseContextMenu();

        var light = _isLightTaskbar == true;
        var bg = FreezeBrush(light ? Color.FromArgb(0xF5, 0xF8, 0xFA, 0xFC) : Color.FromArgb(0xF2, 0x1A, 0x1D, 0x26));
        var border = FreezeBrush(light ? Color.FromArgb(0x26, 0x00, 0x00, 0x00) : Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF));
        var fg = FreezeBrush(light ? Color.FromRgb(0x1A, 0x1D, 0x24) : Color.FromRgb(0xF1, 0xF5, 0xF9));
        var hover = FreezeBrush(light ? Color.FromArgb(0x14, 0x00, 0x00, 0x00) : Color.FromArgb(0x1E, 0xFF, 0xFF, 0xFF));
        var sepBrush = FreezeBrush(light ? Color.FromArgb(0x18, 0x00, 0x00, 0x00) : Color.FromArgb(0x1E, 0xFF, 0xFF, 0xFF));

        var items = new StackPanel { MinWidth = 152 };
        Window? menuWin = null;

        Border MakeItem(string text, string? rightGlyph, Action? action)
        {
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var label = new TextBlock
            {
                Text = text,
                Foreground = fg,
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(label, 0);
            row.Children.Add(label);

            if (!string.IsNullOrEmpty(rightGlyph))
            {
                var glyph = new TextBlock
                {
                    Text = rightGlyph,
                    Foreground = fg,
                    FontSize = 11.5,
                    FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(12, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(glyph, 1);
                row.Children.Add(glyph);
            }

            var itemBorder = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 7, 10, 7),
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
                Child = row
            };
            itemBorder.MouseEnter += (_, _) => itemBorder.Background = hover;
            itemBorder.MouseLeave += (_, _) => itemBorder.Background = Brushes.Transparent;
            if (action is not null)
            {
                itemBorder.MouseLeftButtonUp += (_, _) =>
                {
                    CloseContextMenu();
                    action();
                };
            }
            return itemBorder;
        }

        var lyricsEntry = MakeItem("歌词源", "▸", null);
        lyricsEntry.MouseEnter += (_, _) =>
        {
            StopSubMenuCloseTimer();
            if (menuWin is not null)
                ShowLyricsSourceSubMenu(menuWin, lyricsEntry, bg, border, fg, hover, sepBrush);
        };
        lyricsEntry.MouseLeave += (_, _) => ScheduleCloseSubMenu();

        var lockEntry = MakeItem("锁定位置", _locked ? "✓" : null, () => _onToggleLocked(!_locked));
        lockEntry.MouseEnter += (_, _) => CloseSubMenu();

        var resetEntry = MakeItem("重置位置", null, () => _onOffsetChanged(0));
        resetEntry.MouseEnter += (_, _) => CloseSubMenu();

        var disableEntry = MakeItem("关闭任务栏控制器", null, _onDisable);
        disableEntry.MouseEnter += (_, _) => CloseSubMenu();

        items.Children.Add(lyricsEntry);
        items.Children.Add(new Rectangle { Height = 1, Fill = sepBrush, Margin = new Thickness(6, 4, 6, 4) });
        items.Children.Add(lockEntry);
        items.Children.Add(resetEntry);
        items.Children.Add(new Rectangle { Height = 1, Fill = sepBrush, Margin = new Thickness(6, 4, 6, 4) });
        items.Children.Add(disableEntry);

        menuWin = CreateMenuWindow(items, bg, border);
        _activeMenu = menuWin;
        menuWin.Deactivated += (_, _) => CheckMenuHierarchyFocus();
        menuWin.KeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape) CloseContextMenu();
        };
        menuWin.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeMenu, menuWin)) _activeMenu = null;
        };

        menuWin.ContentRendered += (_, _) =>
        {
            var mw = menuWin;
            if (mw is null) return;
            var hwnd = new WindowInteropHelper(mw).Handle;
            if (hwnd != IntPtr.Zero) SetForegroundWindow(hwnd);
            mw.Activate();
        };

        var workArea = SystemParameters.WorkArea;
        var cursorX = Left + Width / 2;
        if (GetCursorPos(out var pt))
            cursorX = pt.X * _lastDipScale;

        menuWin.Left = -10000;
        menuWin.Top = -10000;
        menuWin.Show();
        menuWin.UpdateLayout();

        var mwW = menuWin.ActualWidth > 0 ? menuWin.ActualWidth : 180;
        var mwH = menuWin.ActualHeight > 0 ? menuWin.ActualHeight : 168;
        menuWin.Left = Math.Clamp(cursorX - mwW / 2, workArea.Left + 4, Math.Max(workArea.Left + 4, workArea.Right - mwW - 4));
        menuWin.Top = Math.Max(workArea.Top + 4, Top - mwH + 4);
    }

    private void ShowLyricsSourceSubMenu(
        Window parentMenu,
        FrameworkElement anchorItem,
        Brush bg,
        Brush border,
        Brush fg,
        Brush hover,
        Brush sepBrush)
    {
        if (_activeSubMenu is not null) return;

        var holder = new ContextMenu();
        _lyricsBoard.PopulateSourceMenu(holder.Items);

        var items = new StackPanel { MinWidth = 158 };
        foreach (var raw in holder.Items)
        {
            if (raw is Separator)
            {
                items.Children.Add(new Rectangle { Height = 1, Fill = sepBrush, Margin = new Thickness(6, 4, 6, 4) });
                continue;
            }

            if (raw is not MenuItem src) continue;

            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var label = new TextBlock
            {
                Text = src.Header?.ToString() ?? string.Empty,
                Foreground = fg,
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(label, 0);
            row.Children.Add(label);

            if (src.IsChecked)
            {
                var check = new TextBlock
                {
                    Text = "✓",
                    Foreground = fg,
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(12, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(check, 1);
                row.Children.Add(check);
            }

            var itemBorder = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 7, 10, 7),
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
                Child = row
            };
            itemBorder.MouseEnter += (_, _) => itemBorder.Background = hover;
            itemBorder.MouseLeave += (_, _) => itemBorder.Background = Brushes.Transparent;
            itemBorder.MouseLeftButtonUp += (_, _) =>
            {
                CloseContextMenu();
                src.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            };
            items.Children.Add(itemBorder);
        }

        var subWin = CreateMenuWindow(items, bg, border);
        _activeSubMenu = subWin;
        subWin.MouseEnter += (_, _) => StopSubMenuCloseTimer();
        subWin.MouseLeave += (_, _) => ScheduleCloseSubMenu();
        subWin.Deactivated += (_, _) => CheckMenuHierarchyFocus();
        subWin.KeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape) CloseContextMenu();
        };
        subWin.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeSubMenu, subWin)) _activeSubMenu = null;
        };

        subWin.Left = -10000;
        subWin.Top = -10000;
        subWin.Show();
        subWin.UpdateLayout();

        var workArea = SystemParameters.WorkArea;
        var subW = subWin.ActualWidth > 0 ? subWin.ActualWidth : 180;
        var subH = subWin.ActualHeight > 0 ? subWin.ActualHeight : 140;
        var anchorTop = parentMenu.Top;
        try
        {
            var pt = anchorItem.TransformToAncestor(parentMenu).Transform(new Point(0, 0));
            anchorTop = parentMenu.Top + pt.Y - 4;
        }
        catch { }

        // 优先紧贴主菜单左侧展开，空间不够再贴右侧
        var leftSide = parentMenu.Left - subW + 10;
        var rightSide = parentMenu.Left + parentMenu.ActualWidth - 10;
        subWin.Left = leftSide >= workArea.Left + 4
            ? leftSide
            : Math.Min(rightSide, Math.Max(workArea.Left + 4, workArea.Right - subW - 4));
        subWin.Top = Math.Clamp(anchorTop, workArea.Top + 4, Math.Max(workArea.Top + 4, workArea.Bottom - subH - 4));
    }

    private static Window CreateMenuWindow(UIElement content, Brush bg, Brush border)
    {
        var frame = new Border
        {
            CornerRadius = new CornerRadius(10),
            Background = bg,
            BorderBrush = border,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(4),
            Margin = new Thickness(8),
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 14,
                ShadowDepth = 3,
                Opacity = 0.35
            },
            Child = content
        };

        return new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            Topmost = true,
            ShowInTaskbar = false,
            ResizeMode = ResizeMode.NoResize,
            SizeToContent = SizeToContent.WidthAndHeight,
            Content = frame
        };
    }

    private double ResolveAutoBaseLeft(double trayRight, double notifyLeft, double leftSafeStart, double rightSafeLeft)
    {
        // Win10 或 Win11 靠左对齐时，左侧放了开始菜单和任务栏图标，统一停靠右侧托盘旁
        if (!_taskbarCentered) return rightSafeLeft;

        // Win11 居中且关闭小组件时，左下角完全空着，停靠左侧
        if (!_widgetsEnabled) return leftSafeStart;

        // Win11 居中且开启小组件时，若右侧托盘区占用不大则优先停靠右侧，否则避开左侧小组件卡片
        var rightUsed = trayRight - notifyLeft;
        return rightUsed <= 240 ? rightSafeLeft : leftSafeStart;
    }

    private void RefreshTaskbarLayoutFlags()
    {
        var defaultCentered = Environment.OSVersion.Version.Build >= 22000;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced");
            _taskbarCentered = key?.GetValue("TaskbarAl") is int align ? align == 1 : defaultCentered;
            _widgetsEnabled = key?.GetValue("TaskbarDa") is int widgets && widgets == 1;
        }
        catch
        {
            _taskbarCentered = defaultCentered;
            _widgetsEnabled = false;
        }
    }

    private static double GetDipScale(IntPtr hwnd)
    {
        try
        {
            var dpi = GetDpiForWindow(hwnd);
            if (dpi > 0) return 96.0 / dpi;
        }
        catch { }
        return 1.0;
    }

    private static bool ReadSystemUsesLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("SystemUsesLightTheme") is int val) return val == 1;
        }
        catch { }
        return false;
    }

    private static SolidColorBrush FreezeBrush(Color color)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        return b;
    }
}
