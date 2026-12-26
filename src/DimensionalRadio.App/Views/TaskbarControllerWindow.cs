using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using DimensionalRadio.Core.Models;
using DimensionalRadio.Core.Storage;
using DimensionalRadio.Core.Wallpaper;
using DimensionalRadio.Plugins.Shared;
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

    // 窗口比可见壳体多留一圈透明余量：悬停原地放大时封面要向上、向左长出，右侧文字与按钮也要被推开。
    // 余量按封面尺寸推导，封面尺寸又跟任务栏高度走（SyncTaskbarPlacement 里重算），所以这里留成属性而不是常量。
    private const double ShellWidth = 304;
    private const double CoverCornerRadius = 6;
    private const double CoverSlightScale = 1.1;
    private const double CoverZoomFactor = 2.0;
    private double _coverSize = 32;
    private double CoverZoomPush => _coverSize * (CoverZoomFactor - 1) / 2;
    private double CoverZoomLeftMargin => CoverZoomPush - 6;
    private double CoverZoomTopMargin => _coverSize;
    private double CoverZoomRightMargin => CoverZoomPush;
    private const double CoverPreviewHeight = 120;
    private const double CoverPreviewMinAspect = 0.6;
    private const double CoverPreviewMaxAspect = 1.8;
    private const double CoverPreviewGap = 10;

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
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(PointNative point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

    private const uint GaRoot = 2;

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
    // 16×16 格子里的实心八分音符，整条轮廓一笔画完。
    // 不能拆成符头、符干、旗三块叠着画：Geometry.Parse 默认 EvenOdd 填充，重叠处会被挖空。
    private static readonly Geometry MusicNoteGeom = Geometry.Parse(
        "M9.3,11.3 C9.3,12.63 7.92,13.7 6.2,13.7 C4.48,13.7 3.1,12.63 3.1,11.3 " +
        "C3.1,9.97 4.48,8.9 6.2,8.9 C7.1,8.9 7.9,9.2 8.45,9.7 L8.45,2.4 " +
        "C10.9,3.0 12.6,4.6 12.9,7.0 C12.2,5.5 10.9,4.6 9.3,4.3 Z");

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
    private readonly Action _onOpenPlayer;
    private readonly Action _onPrevious;
    private readonly Action _onPlayPause;
    private readonly Action _onNext;
    private readonly Action<double> _onOffsetChanged;
    private readonly Action<bool> _onToggleLocked;
    private readonly Action _onDisable;

    private readonly Border _shell;
    private readonly Border _coverBox;
    private readonly ImageBrush _coverBrush = new() { Stretch = Stretch.UniformToFill };
    private readonly Path _coverFallbackIcon;
    private readonly Border _coverPauseScrim;
    private readonly Path _coverPausedIcon;
    private readonly Border _coverHoverOverlay;
    private readonly SolidColorBrush _coverHoverSurfaceBrush = new(Color.FromArgb(0x13, 0xFF, 0xFF, 0xFF));
    private readonly SolidColorBrush _coverHoverBorderBrush = new(Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF));
    private Brush _coverBoxTintBrush = new SolidColorBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF));
    private readonly CoverProgress _coverProgress;
    private readonly SolidColorBrush _coverPauseScrimBrush = new(Color.FromArgb(0, 255, 255, 255));
    // 缩放锚点固定在封面底边中点；轻微放大时再补一点向下的平移，视觉上就变成绕中心放大。
    private readonly ScaleTransform _coverScale = new(1, 1, 16, 32);
    private readonly TranslateTransform _coverLift = new();
    private readonly TranslateTransform _pushText = new();
    private readonly TranslateTransform _pushControls = new();
    private readonly Popup _previewPopup;
    private readonly Border _previewCard;
    private readonly ImageBrush _previewBrush = new() { Stretch = Stretch.Uniform };
    private readonly SolidColorBrush _previewBorderBrush = new(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF));
    private readonly ScaleTransform _previewScale = new(0.75, 0.75);
    private BitmapImage? _previewBitmap;
    private string _previewBitmapSig = string.Empty;
    private byte[]? _artworkBytes;
    private readonly StackPanel _textStack;
    private readonly Canvas _primaryClip;
    private static readonly IEasingFunction LineEase = new CubicEase { EasingMode = EasingMode.EaseOut };
    private readonly TranslateTransform _marqueeTransform = new();
    private readonly TranslateTransform _primaryEnterOffset = new();
    private readonly ScaleTransform _primaryEnterScale = new(1, 1);
    private readonly TranslateTransform _secondaryEnterOffset = new();
    private readonly ScaleTransform _secondaryEnterScale = new(1, 1);
    private int _lastLineEffect = -1;
    private readonly TextBlock _primaryText;
    private readonly TextBlock _secondaryText;
    private readonly DispatcherTimer _marqueeTimer;
    private readonly DispatcherTimer _progressTimer;
    private double _marqueeOverflow;
    private double _marqueeElapsed;
    private double _marqueeHeadPause = 0.7;
    private double _marqueeSpeed = 42.0;
    private DateTime _lastMarqueeUtc;
    private readonly Path _prevIcon;
    private readonly Path _playPauseIcon;
    private readonly Path _nextIcon;
    private readonly Button[] _controlButtons;
    private readonly StackPanel _controlsPanel;
    private readonly DropShadowEffect? _textShadow;
    private readonly DropShadowEffect? _controlsShadow;
    private Window? _activeMenu;
    private Window? _activeSubMenu;
    private DispatcherTimer? _subMenuCloseTimer;

    private bool? _isLightTaskbar;
    private bool? _usesLightText;
    private Brush _hoverBg = new SolidColorBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF));
    private Brush _hoverBorder = new SolidColorBrush(Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF));
    private Brush _btnHoverBg = new SolidColorBrush(Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF));

    private string _coverSig = string.Empty;
    private bool _coverFadedForTrack;
    private bool _hasSession;
    private bool _isPlaying;
    private bool _hasArtwork;
    private TaskbarCoverHoverMode _coverHoverMode = TaskbarCoverHoverMode.Slight;
    private TrackToastClickAction _coverClickAction = TrackToastClickAction.OpenNowPlaying;
    private TaskbarCoverHoverMode _lastAppliedHoverMode = TaskbarCoverHoverMode.Slight;
    private bool _lastAppliedHasArtwork;
    private bool _coverHovered;
    private bool _coverZoomed;
    private TaskbarCoverProgressStyle _coverProgressStyle = TaskbarCoverProgressStyle.Line;
    private double _positionSeconds;
    private double _durationSeconds;
    private DateTimeOffset _timelineUpdatedAt;
    private double _contentHeight = 38;
    private string _title = string.Empty;
    private string _artist = string.Empty;
    private string _lyricText = string.Empty;
    private string _lyricTranslation = string.Empty;
    private string _lyricRomanization = string.Empty;
    private LyricSubLineMode _subLineMode = LyricSubLineMode.TrackInfo;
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
        Action onOpenPlayer,
        Action onPrevious,
        Action onPlayPause,
        Action onNext,
        Action<double> onOffsetChanged,
        Action<bool> onToggleLocked,
        Action onDisable)
    {
        _lyricsBoard = lyricsBoard;
        _onOpenNowPlaying = onOpenNowPlaying;
        _onOpenPlayer = onOpenPlayer;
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
        Width = ShellWidth + CoverZoomLeftMargin + CoverZoomRightMargin;
        Height = 38 + CoverZoomTopMargin;

        RenderOptions.SetBitmapScalingMode(_coverBrush, BitmapScalingMode.HighQuality);
        RenderOptions.SetBitmapScalingMode(_previewBrush, BitmapScalingMode.HighQuality);

        _coverFallbackIcon = new Path
        {
            Data = MusicNoteGeom,
            Width = 16,
            Height = 16,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            // 图形本身略偏下，往上提一点让它在封面格里居中。
            RenderTransform = new TranslateTransform(0, -0.05)
        };

        _coverPauseScrim = new Border
        {
            CornerRadius = new CornerRadius(CoverCornerRadius),
            Background = _coverPauseScrimBrush,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };
        _coverPausedIcon = new Path
        {
            Data = PlayGeom,
            Stretch = Stretch.Uniform,
            Width = 12,
            Height = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };
        _coverPausedIcon.SetResourceReference(Shape.FillProperty, "AccentBrush");

        // 悬停高光贴着封面同一条圆角走：顶部一线提亮，表面轻洗一层，按任务栏明暗取色。
        _coverHoverOverlay = new Border
        {
            CornerRadius = new CornerRadius(CoverCornerRadius),
            BorderThickness = new Thickness(0, 1.25, 0, 0),
            Background = _coverHoverSurfaceBrush,
            BorderBrush = _coverHoverBorderBrush,
            Opacity = 0,
            IsHitTestVisible = false
        };

        _coverProgress = new CoverProgress
        {
            CornerRadius = CoverCornerRadius,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed
        };
        _coverProgress.SetResourceReference(CoverProgress.StrokeProperty, "AccentBrush");

        var coverGrid = new Grid();
        coverGrid.Children.Add(_coverFallbackIcon);
        coverGrid.Children.Add(_coverPauseScrim);
        coverGrid.Children.Add(_coverPausedIcon);
        coverGrid.Children.Add(_coverHoverOverlay);
        coverGrid.Children.Add(_coverProgress);

        // 封面用 Border 背景承载 ImageBrush 才真正裁得出圆角；TransformGroup 同时包住背景和叠加层。
        var coverTransform = new TransformGroup();
        coverTransform.Children.Add(_coverScale);
        coverTransform.Children.Add(_coverLift);
        _coverBox = new Border
        {
            Width = _coverSize,
            Height = _coverSize,
            CornerRadius = new CornerRadius(CoverCornerRadius),
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Background = _coverBoxTintBrush,
            Cursor = Cursors.Hand,
            ToolTip = "打开正在播放",
            RenderTransform = coverTransform,
            Child = coverGrid
        };
        _coverBox.MouseEnter += (_, _) => SetCoverHovered(true);
        _coverBox.MouseLeave += (_, _) => SetCoverHovered(false);

        // 大图预览：独立的透明弹层，不接收鼠标，锚在封面正上方居中。底色压黑，宽高比极端时图片两侧留黑边。
        var previewImage = new Border
        {
            CornerRadius = new CornerRadius(9),
            Background = _previewBrush,
            IsHitTestVisible = false
        };
        _previewCard = new Border
        {
            Height = CoverPreviewHeight,
            CornerRadius = new CornerRadius(10),
            Background = new SolidColorBrush(Color.FromRgb(0x0B, 0x0D, 0x12)),
            BorderBrush = _previewBorderBrush,
            BorderThickness = new Thickness(1),
            RenderTransformOrigin = new Point(0.5, 1),
            RenderTransform = _previewScale,
            IsHitTestVisible = false,
            Child = previewImage
        };
        if (CanUseDecorativeEffects)
        {
            _previewCard.Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 16,
                ShadowDepth = 3,
                Opacity = 0.4,
                RenderingBias = RenderingBias.Performance
            };
        }
        _previewPopup = new Popup
        {
            AllowsTransparency = true,
            IsHitTestVisible = false,
            Placement = PlacementMode.Relative,
            PlacementTarget = _coverBox,
            StaysOpen = true,
            Child = _previewCard
        };

        var primaryTransform = new TransformGroup();
        primaryTransform.Children.Add(_marqueeTransform);
        primaryTransform.Children.Add(_primaryEnterOffset);
        primaryTransform.Children.Add(_primaryEnterScale);

        _primaryText = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransformOrigin = new Point(0, 0.5),
            RenderTransform = primaryTransform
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

        var secondaryTransform = new TransformGroup();
        secondaryTransform.Children.Add(_secondaryEnterOffset);
        secondaryTransform.Children.Add(_secondaryEnterScale);

        _secondaryText = new TextBlock
        {
            FontSize = 10.5,
            FontWeight = FontWeights.Medium,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, -1, 0, 0),
            RenderTransformOrigin = new Point(0, 0.5),
            RenderTransform = secondaryTransform
        };

        _textStack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Background = new SolidColorBrush(Color.FromArgb(0x01, 0x00, 0x00, 0x00)),
            Cursor = Cursors.SizeWE,
            RenderTransform = _pushText
        };
        if (CanUseDecorativeEffects)
        {
            _textShadow = new DropShadowEffect
            {
                ShadowDepth = 0,
                BlurRadius = 5,
                Opacity = 0.55,
                RenderingBias = RenderingBias.Performance
            };
            _textStack.Effect = _textShadow;
        }
        _textStack.Children.Add(_primaryClip);
        _textStack.Children.Add(_secondaryText);

        _marqueeTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(16)
        };
        _marqueeTimer.Tick += (_, _) => TickMarquee();

        _progressTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(33)
        };
        _progressTimer.Tick += (_, _) => UpdateCoverProgress();

        var prevBtn = CreateIconButton(PrevGeom, "上一首", _onPrevious, out _prevIcon, isStroke: true);
        var playBtn = CreateIconButton(PlayGeom, "播放 / 暂停", _onPlayPause, out _playPauseIcon, isStroke: false);
        var nextBtn = CreateIconButton(NextGeom, "下一首", _onNext, out _nextIcon, isStroke: true);
        _controlButtons = [prevBtn, playBtn, nextBtn];

        _controlsPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0),
            RenderTransform = _pushControls
        };
        if (CanUseDecorativeEffects)
        {
            _controlsShadow = new DropShadowEffect
            {
                ShadowDepth = 0,
                BlurRadius = 4,
                Opacity = 0.42,
                RenderingBias = RenderingBias.Performance
            };
            _controlsPanel.Effect = _controlsShadow;
        }
        _controlsPanel.Children.Add(prevBtn);
        _controlsPanel.Children.Add(playBtn);
        _controlsPanel.Children.Add(nextBtn);

        var rootGrid = new Grid();
        rootGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        rootGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rootGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        Grid.SetColumn(_coverBox, 0);
        Grid.SetColumn(_textStack, 1);
        Grid.SetColumn(_controlsPanel, 2);
        rootGrid.Children.Add(_coverBox);
        rootGrid.Children.Add(_textStack);
        rootGrid.Children.Add(_controlsPanel);

        _shell = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(6, 3, 4, 3),
            Margin = new Thickness(CoverZoomLeftMargin, CoverZoomTopMargin, CoverZoomRightMargin, 0),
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
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) return;
            _coverHovered = false;
            ApplyCoverHoverState(immediate: true);
        };
        _lyricsBoard.Updated += OnLyricUpdated;
        UpdateTexts();
    }

    private static bool CanUseDecorativeEffects =>
        !SystemParameters.HighContrast && (RenderCapability.Tier >> 16) > 0;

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
        _progressTimer.Stop();
        _previewPopup.IsOpen = false;
        CloseContextMenu();
        _lyricsBoard.Updated -= OnLyricUpdated;
        base.OnClosed(e);
    }

    public void UpdatePlayback(
        PlaybackSnapshot playback,
        bool showLyrics,
        LyricSubLineMode subLineMode,
        TaskbarCoverProgressStyle coverProgress,
        TaskbarCoverHoverMode coverHover,
        TrackToastClickAction coverClickAction,
        TaskbarControllerPosition position,
        double offsetX,
        bool locked)
    {
        var title = playback.Title;
        var artist = playback.Artist;
        var trackChanged = !string.Equals(_title, title, StringComparison.Ordinal) ||
                           !string.Equals(_artist, artist, StringComparison.Ordinal);

        _hasSession = playback.HasSession;
        _isPlaying = playback.IsPlaying;
        _title = title;
        _artist = artist;
        _positionSeconds = playback.PositionSeconds;
        _durationSeconds = playback.DurationSeconds;
        _timelineUpdatedAt = playback.TimelineUpdatedAt;
        _showLyrics = showLyrics;
        _subLineMode = subLineMode;
        _position = position;
        _offsetX = offsetX;
        _locked = locked;
        _coverHoverMode = coverHover;
        _coverClickAction = coverClickAction;
        _coverBox.ToolTip = coverClickAction == TrackToastClickAction.OpenPlayer ? "打开播放器" : "打开正在播放";
        if (trackChanged)
        {
            _coverFadedForTrack = false;
            _lyricText = string.Empty;
            _lyricTranslation = string.Empty;
            _lyricRomanization = string.Empty;
            _lyricDuration = 0;
            _lyricElapsed = 0;
        }

        _playPauseIcon.Data = playback.IsPlaying ? PauseGeom : PlayGeom;
        _textStack.Cursor = locked ? Cursors.Arrow : Cursors.SizeWE;

        UpdateCover(playback.Artwork);
        UpdateCoverProgressStyle(coverProgress);
        ApplyCoverPauseState();
        if (_lastAppliedHoverMode != _coverHoverMode || _lastAppliedHasArtwork != _hasArtwork)
            ApplyCoverHoverState();
        else if (_previewPopup.IsOpen)
            RefreshCoverPreviewContent();
        UpdateTexts();
        UpdateCoverProgress();
    }

    private void UpdateCoverProgressStyle(TaskbarCoverProgressStyle style)
    {
        if (_coverProgressStyle == style) return;
        _coverProgressStyle = style;
        _coverProgress.ProgressStyle = style;
    }

    /// <summary>暂停时按任务栏底色给封面蒙一层，露出播放图标。</summary>
    private void ApplyCoverPauseState()
    {
        var paused = _hasSession && !_isPlaying && _hasArtwork;
        _coverPauseScrimBrush.Opacity = paused ? 0.6 : 0;
        _coverPausedIcon.Visibility = paused ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateCoverProgress()
    {
        var hasDuration = _hasSession && _durationSeconds > 0;
        var progress = 0.0;
        if (hasDuration)
        {
            var position = _positionSeconds;
            if (_isPlaying && _timelineUpdatedAt != default)
                position += Math.Max(0, (DateTimeOffset.Now - _timelineUpdatedAt).TotalSeconds);
            progress = Math.Clamp(position / _durationSeconds, 0, 1);
        }
        _coverProgress.Progress = progress;
        _coverProgress.AnimateWave = _isPlaying;
        _coverProgress.Visibility = hasDuration && _coverProgressStyle != TaskbarCoverProgressStyle.Off
            ? Visibility.Visible
            : Visibility.Collapsed;

        var ticking = IsVisible && hasDuration && _isPlaying;
        if (ticking && !_progressTimer.IsEnabled) _progressTimer.Start();
        else if (!ticking && _progressTimer.IsEnabled) _progressTimer.Stop();
    }

    private void SetCoverHovered(bool hovered)
    {
        if (hovered == _coverHovered || (hovered && _isDragging)) return;
        _coverHovered = hovered;
        ApplyCoverHoverState();
    }

    /// <summary>按当前悬停方式和是否有封面，统一推进悬停高光、缩放推挤与大图预览。</summary>
    private void ApplyCoverHoverState(bool immediate = false)
    {
        _lastAppliedHoverMode = _coverHoverMode;
        _lastAppliedHasArtwork = _hasArtwork;

        var hover = _coverHovered && !_isDragging;
        AnimateCoverHighlight(hover, immediate);

        var mode = hover && _hasArtwork ? _coverHoverMode : TaskbarCoverHoverMode.None;
        if (mode == TaskbarCoverHoverMode.Preview) ShowCoverPreview(immediate);
        else HideCoverPreview();

        var zoomActive = mode == TaskbarCoverHoverMode.Zoom;
        var targetScale = mode switch
        {
            TaskbarCoverHoverMode.Slight => CoverSlightScale,
            TaskbarCoverHoverMode.Zoom => CoverZoomFactor,
            _ => 1.0
        };
        var targetPush = zoomActive ? CoverZoomPush : 0.0;
        // 缩放锚点一直在封面底边中点：原地放大只向上长；轻微放大补回半格高度，视觉上绕中心放大。
        var targetLift = mode == TaskbarCoverHoverMode.Slight ? _coverSize / 2 * (CoverSlightScale - 1) : 0.0;

        var wasZoom = _coverZoomed;
        _coverZoomed = zoomActive;
        if (immediate || !SystemParameters.ClientAreaAnimation)
        {
            SnapCoverTransform(targetScale, targetPush, targetLift);
            return;
        }

        if (zoomActive || wasZoom)
        {
            // 原地放大：二次缓出向上生长，收回换正弦缓入缓出，收和放都不生硬。
            AnimateCoverTransform(targetScale, targetPush, targetLift, 220,
                zoomActive
                    ? new PowerEase { Power = 2, EasingMode = EasingMode.EaseOut }
                    : new SineEase { EasingMode = EasingMode.EaseInOut });
        }
        else
        {
            AnimateCoverTransform(targetScale, targetPush, targetLift, 180,
                hover
                    ? new CubicEase { EasingMode = EasingMode.EaseOut }
                    : new SineEase { EasingMode = EasingMode.EaseInOut });
        }
    }

    private void AnimateCoverHighlight(bool show, bool immediate)
    {
        var target = show ? 1.0 : 0.0;
        if (immediate || !SystemParameters.ClientAreaAnimation)
        {
            _coverHoverOverlay.BeginAnimation(OpacityProperty, null);
            _coverHoverOverlay.Opacity = target;
            return;
        }
        IEasingFunction easing = show
            ? new CubicEase { EasingMode = EasingMode.EaseOut }
            : new SineEase { EasingMode = EasingMode.EaseInOut };
        _coverHoverOverlay.BeginAnimation(OpacityProperty,
            new DoubleAnimation(target, TimeSpan.FromMilliseconds(180)) { EasingFunction = easing });
    }

    private void AnimateCoverTransform(double scale, double push, double lift, int milliseconds, IEasingFunction easing)
    {
        var duration = TimeSpan.FromMilliseconds(milliseconds);
        _coverScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(scale, duration) { EasingFunction = easing });
        _coverScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(scale, duration) { EasingFunction = easing });
        _coverLift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(lift, duration) { EasingFunction = easing });
        _pushText.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(push, duration) { EasingFunction = easing });
        _pushControls.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(push, duration) { EasingFunction = easing });
    }

    private void SnapCoverTransform(double scale, double push, double lift)
    {
        _coverScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        _coverScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        _coverLift.BeginAnimation(TranslateTransform.YProperty, null);
        _pushText.BeginAnimation(TranslateTransform.XProperty, null);
        _pushControls.BeginAnimation(TranslateTransform.XProperty, null);
        _coverScale.ScaleX = scale;
        _coverScale.ScaleY = scale;
        _coverLift.Y = lift;
        _pushText.X = push;
        _pushControls.X = push;
    }

    /// <summary>在封面上方弹出独立预览卡片；内容没准备好就不弹。</summary>
    private void ShowCoverPreview(bool immediate)
    {
        if (!RefreshCoverPreviewContent()) return;
        if (_previewPopup.IsOpen) return;

        _previewPopup.IsOpen = true;
        if (immediate || !SystemParameters.ClientAreaAnimation)
        {
            _previewScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            _previewScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            _previewScale.ScaleX = 1;
            _previewScale.ScaleY = 1;
            return;
        }

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(180);
        _previewScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.75, 1, duration) { EasingFunction = ease });
        _previewScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.75, 1, duration) { EasingFunction = ease });
    }

    private void HideCoverPreview()
    {
        if (_previewPopup.IsOpen) _previewPopup.IsOpen = false;
    }

    /// <summary>刷预览图、按封面比例算宽度、把弹层居中托到封面上方。没有可用封面时返回 false。</summary>
    private bool RefreshCoverPreviewContent()
    {
        if (_artworkBytes is not { Length: > 0 }) return false;
        if (_previewBitmap is null || !string.Equals(_previewBitmapSig, _coverSig, StringComparison.Ordinal))
        {
            try
            {
                using var ms = new MemoryStream(_artworkBytes, writable: false);
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.DecodePixelWidth = 360;
                bmp.StreamSource = ms;
                bmp.EndInit();
                bmp.Freeze();
                _previewBitmap = bmp;
                _previewBitmapSig = _coverSig;
            }
            catch
            {
                _previewBitmap = null;
                _previewBitmapSig = string.Empty;
                return false;
            }
        }

        _previewBrush.ImageSource = _previewBitmap;
        var aspect = _previewBitmap.PixelHeight > 0
            ? (double)_previewBitmap.PixelWidth / _previewBitmap.PixelHeight
            : 1.0;
        var width = Math.Round(CoverPreviewHeight * Math.Clamp(aspect, CoverPreviewMinAspect, CoverPreviewMaxAspect));
        _previewCard.Width = width;
        _previewPopup.HorizontalOffset = Math.Round((_coverSize - width) / 2);
        _previewPopup.VerticalOffset = -(CoverPreviewHeight + CoverPreviewGap);
        return true;
    }

    private void StopPlaybackTimers()
    {
        _marqueeTimer.Stop();
        _progressTimer.Stop();
    }

    private void HideController()
    {
        StopPlaybackTimers();
        _coverHovered = false;
        ApplyCoverHoverState(immediate: true);
        Hide();
    }

    public void SyncTaskbarPlacement(bool fullscreenBlocked)
    {
        if (fullscreenBlocked)
        {
            if (IsVisible) HideController();
            return;
        }

        var trayHwnd = FindWindow("Shell_TrayWnd", null);
        if (trayHwnd == IntPtr.Zero || !IsWindowVisible(trayHwnd) || !GetWindowRect(trayHwnd, out var trayRect))
        {
            if (IsVisible) HideController();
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
            if (IsVisible) HideController();
            return;
        }

        // 全屏应用或盖住任务栏的无边框窗口在前面时，控制器要跟任务栏一起藏起来，不能继续悬在应用上面。
        if (FullscreenDetector.IsForegroundFullscreen() || IsTaskbarCovered(trayHwnd, trayRect))
        {
            if (IsVisible) HideController();
            return;
        }

        _contentHeight = Math.Clamp(trayHeight - 8, 30, 42);

        // 封面跟着任务栏高度走：比可见壳体矮 4DIP，夹在 28–36。变了才动窗口宽度和缩放锚点。
        var coverSize = Math.Clamp(_contentHeight - 4, 28, 36);
        if (!coverSize.Equals(_coverSize))
        {
            _coverSize = coverSize;
            _coverBox.Width = coverSize;
            _coverBox.Height = coverSize;
            _coverScale.CenterX = coverSize / 2;
            _coverScale.CenterY = coverSize;
            Width = ShellWidth + CoverZoomLeftMargin + CoverZoomRightMargin;
        }

        Height = _contentHeight + CoverZoomTopMargin;

        var notifyHwnd = FindWindowEx(trayHwnd, IntPtr.Zero, "TrayNotifyWnd", null);
        var notifyLeft = trayRight - 220;
        if (notifyHwnd != IntPtr.Zero && GetWindowRect(notifyHwnd, out var notifyRect))
            notifyLeft = notifyRect.Left * scale;

        var leftSafeStart = trayLeft + (_taskbarCentered && _widgetsEnabled ? 168 : 12);
        var rightSafeLeft = notifyLeft - ShellWidth - 8;

        var visualBaseLeft = _position switch
        {
            TaskbarControllerPosition.Right => rightSafeLeft,
            TaskbarControllerPosition.Left => leftSafeStart,
            _ => ResolveAutoBaseLeft(trayRight, notifyLeft, leftSafeStart, rightSafeLeft)
        };
        _baseLeft = visualBaseLeft - CoverZoomLeftMargin;
        _minLeft = trayLeft;
        _maxLeft = Math.Max(_minLeft,
            Math.Min(trayRight - ShellWidth - 4, notifyLeft - ShellWidth - 6) - CoverZoomLeftMargin);

        if (!_isDragging)
            Left = Math.Clamp(_baseLeft + _offsetX, _minLeft, _maxLeft);

        Top = trayTop + (trayHeight - _contentHeight) / 2 - CoverZoomTopMargin;

        if (!IsVisible)
        {
            Show();
            ResetMarquee();
            UpdateCoverProgress();
        }

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
            SetWindowPos(hwnd, HwndTopMost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);

        // 等窗口真正贴到任务栏上再取色，第一次显示也能按实际背景决定深浅字色。
        if ((DateTime.UtcNow - _lastThemeCheckUtc).TotalSeconds >= 2.5)
        {
            _lastThemeCheckUtc = DateTime.UtcNow;
            ApplyTaskbarTheme(force: false);
            RefreshTaskbarLayoutFlags();
        }
    }

    private void OnLyricUpdated(LyricFrame frame)
    {
        var next = frame.Playing ? frame.Text.Trim() : string.Empty;
        var nextTranslation = frame.Playing ? (frame.Translation?.Trim() ?? string.Empty) : string.Empty;
        var nextRomanization = frame.Playing ? (frame.Romanization?.Trim() ?? string.Empty) : string.Empty;
        _lyricDuration = frame.Playing ? frame.Duration : 0;
        _lyricElapsed = frame.Playing ? frame.Elapsed : 0;
        if (string.Equals(_lyricText, next, StringComparison.Ordinal) &&
            string.Equals(_lyricTranslation, nextTranslation, StringComparison.Ordinal) &&
            string.Equals(_lyricRomanization, nextRomanization, StringComparison.Ordinal))
            return;
        _lyricText = next;
        _lyricTranslation = nextTranslation;
        _lyricRomanization = nextRomanization;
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
            nextSecondary = _subLineMode switch
            {
                LyricSubLineMode.TranslationOrRomanization => !string.IsNullOrEmpty(_lyricTranslation) ? _lyricTranslation : _lyricRomanization,
                LyricSubLineMode.TranslationOnly => _lyricTranslation,
                LyricSubLineMode.RomanizationOnly => _lyricRomanization,
                LyricSubLineMode.ArtistOnly => string.IsNullOrWhiteSpace(_artist) ? _title : _artist,
                LyricSubLineMode.Off => string.Empty,
                _ => string.IsNullOrWhiteSpace(_artist) ? _title : $"{_title} · {_artist}"
            };
        }
        else
        {
            nextPrimary = _title;
            nextSecondary = string.IsNullOrWhiteSpace(_artist) ? "未知歌手" : _artist;
        }

        var primaryChanged = !string.Equals(_primaryText.Text, nextPrimary, StringComparison.Ordinal);
        var secondaryChanged = !string.Equals(_secondaryText.Text, nextSecondary, StringComparison.Ordinal);
        var hadPrimary = !string.IsNullOrEmpty(_primaryText.Text);

        if (secondaryChanged)
        {
            _secondaryText.Text = nextSecondary;
            _secondaryText.Visibility = string.IsNullOrWhiteSpace(nextSecondary) ? Visibility.Collapsed : Visibility.Visible;
        }

        if (primaryChanged)
        {
            _primaryText.Text = nextPrimary;
            ResetMarquee();
        }

        if (IsVisible)
        {
            var animatePrimary = primaryChanged && hadPrimary && !string.IsNullOrWhiteSpace(nextPrimary);
            var animateSecondary = secondaryChanged && !string.IsNullOrWhiteSpace(nextSecondary);
            if (animatePrimary || animateSecondary)
            {
                var fx = LyricLineMotion.PickNext(ref _lastLineEffect);
                if (animatePrimary)
                    LyricLineMotion.Play(fx, _primaryText, _primaryEnterOffset, _primaryEnterScale);
                if (animateSecondary)
                    LyricLineMotion.Play(fx, _secondaryText, _secondaryEnterOffset, _secondaryEnterScale);
            }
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
        _artworkBytes = artwork is { Length: > 0 } ? artwork : null;
        _previewBitmap = null;
        _previewBitmapSig = string.Empty;

        if (_artworkBytes is null)
        {
            ClearCover();
            return;
        }

        try
        {
            using var ms = new MemoryStream(_artworkBytes, writable: false);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 128;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();

            _hasArtwork = true;
            _coverBrush.ImageSource = bmp;
            _coverBox.Background = _coverBrush;
            _coverFallbackIcon.Visibility = Visibility.Collapsed;
            if (!_coverFadedForTrack)
            {
                _coverFadedForTrack = true;
                if (IsVisible) LyricLineMotion.FadeInCover(_coverBox);
            }
        }
        catch
        {
            ClearCover();
        }
    }

    private void ClearCover()
    {
        _coverFadedForTrack = false;
        _hasArtwork = false;
        _coverBrush.ImageSource = null;
        _coverBox.Background = _coverBoxTintBrush;
        _coverFallbackIcon.Visibility = Visibility.Visible;
    }

    private void ApplyTaskbarTheme(bool force)
    {
        // 任务栏可能是强调色、亚克力或半透明壁纸，不能只看系统深浅色开关，直接取任务栏两侧的实际像素。
        var usesLightText = ResolveTaskbarUsesLightText();
        if (!force && _usesLightText == usesLightText) return;
        _usesLightText = usesLightText;
        _isLightTaskbar = !usesLightText;

        if (!usesLightText)
        {
            _primaryText.Foreground = FreezeBrush(Color.FromRgb(0x11, 0x13, 0x18));
            _secondaryText.Foreground = FreezeBrush(Color.FromArgb(0xE6, 0x24, 0x29, 0x33));
            _coverBoxTintBrush = FreezeBrush(Color.FromArgb(0x16, 0x00, 0x00, 0x00));
            _coverFallbackIcon.Fill = FreezeBrush(Color.FromRgb(0x3B, 0x42, 0x52));
            _hoverBg = FreezeBrush(Color.FromArgb(0x18, 0x00, 0x00, 0x00));
            _hoverBorder = FreezeBrush(Color.FromArgb(0x1A, 0x00, 0x00, 0x00));
            _btnHoverBg = FreezeBrush(Color.FromArgb(0x1C, 0x00, 0x00, 0x00));
            _coverHoverSurfaceBrush.Color = Color.FromArgb(0x13, 0x00, 0x00, 0x00);
            _coverHoverBorderBrush.Color = Color.FromArgb(0x1A, 0x00, 0x00, 0x00);
            _previewBorderBrush.Color = Color.FromArgb(0x1A, 0x00, 0x00, 0x00);
            _coverPauseScrimBrush.Color = Colors.White;

            var iconBrush = FreezeBrush(Color.FromRgb(0x16, 0x1A, 0x22));
            _prevIcon.Stroke = iconBrush;
            _nextIcon.Stroke = iconBrush;
            _playPauseIcon.Fill = iconBrush;

            if (_textShadow is not null)
            {
                _textShadow.Color = Colors.White;
                _textShadow.BlurRadius = 5;
                _textShadow.Opacity = 0.55;
            }
            if (_controlsShadow is not null)
            {
                _controlsShadow.Color = Colors.White;
                _controlsShadow.BlurRadius = 4;
                _controlsShadow.Opacity = 0.42;
            }
        }
        else
        {
            _primaryText.Foreground = FreezeBrush(Color.FromRgb(0xFA, 0xFC, 0xFF));
            _secondaryText.Foreground = FreezeBrush(Color.FromArgb(0xEA, 0xE2, 0xE8, 0xF0));
            _coverBoxTintBrush = FreezeBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF));
            _coverFallbackIcon.Fill = FreezeBrush(Color.FromRgb(0xD8, 0xDF, 0xEA));
            _hoverBg = FreezeBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF));
            _hoverBorder = FreezeBrush(Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF));
            _btnHoverBg = FreezeBrush(Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF));
            _coverHoverSurfaceBrush.Color = Color.FromArgb(0x13, 0xFF, 0xFF, 0xFF);
            _coverHoverBorderBrush.Color = Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF);
            _previewBorderBrush.Color = Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF);
            _coverPauseScrimBrush.Color = Color.FromRgb(0x1A, 0x1D, 0x24);

            var iconBrush = FreezeBrush(Color.FromRgb(0xFA, 0xFC, 0xFF));
            _prevIcon.Stroke = iconBrush;
            _nextIcon.Stroke = iconBrush;
            _playPauseIcon.Fill = iconBrush;

            if (_textShadow is not null)
            {
                _textShadow.Color = Colors.Black;
                _textShadow.BlurRadius = 5;
                _textShadow.Opacity = 0.65;
            }
            if (_controlsShadow is not null)
            {
                _controlsShadow.Color = Colors.Black;
                _controlsShadow.BlurRadius = 4;
                _controlsShadow.Opacity = 0.52;
            }
        }

        // 有封面时封面盒背景是图片笔刷，没封面才用底色；这里只补上没封面时的底色切换。
        if (!_hasArtwork) _coverBox.Background = _coverBoxTintBrush;

        foreach (var btn in _controlButtons)
            btn.Tag = _btnHoverBg;
    }

    /// <summary>
    /// 取控制器左右两侧的任务栏背景，按亮度决定用浅字还是深字。
    /// 采样失败（窗口还没出来、任务栏被遮挡）就退回系统深浅色设置。
    /// </summary>
    private bool ResolveTaskbarUsesLightText()
    {
        var sampled = AdaptiveLyricsTone.Resolve(TaskbarBackgroundRegions(), _usesLightText);
        if (sampled is { } usesLightText) return usesLightText;

        return !ReadSystemUsesLightTheme();
    }

    /// <summary>控制器两侧各切一条竖带；避开窗口本身，任务栏图标只占其中一小块，中位数判色够稳。</summary>
    private IReadOnlyList<Int32Rect> TaskbarBackgroundRegions()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || !GetWindowRect(hwnd, out var rect)) return [];

        const int gap = 6;
        const int sampleWidth = 48;
        // 窗口顶部留了放大用的透明余量，只取贴着任务栏的那条壳体的高度。
        var shellHeightPx = (int)Math.Round(_contentHeight / Math.Max(0.1, _lastDipScale));
        var top = Math.Max(rect.Top, rect.Bottom - shellHeightPx) + 2;
        var height = Math.Max(1, rect.Bottom - top - 2);

        var regions = new List<Int32Rect>(2);
        AddRegion(rect.Left - gap - sampleWidth, rect.Left - gap);
        AddRegion(rect.Right + gap, rect.Right + gap + sampleWidth);
        return regions;

        void AddRegion(int left, int right)
        {
            if (right - left >= 8) regions.Add(new Int32Rect(left, top, right - left, height));
        }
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

        var iconScale = new ScaleTransform(1.0, 1.0);
        var bd = new Border
        {
            Width = 26,
            Height = 26,
            CornerRadius = new CornerRadius(13),
            Background = Brushes.Transparent,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = iconScale,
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
        void AnimateScale(double to, int ms)
        {
            var anim = new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms))
            {
                EasingFunction = LineEase
            };
            iconScale.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
            iconScale.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
        }
        btn.PreviewMouseLeftButtonDown += (_, _) => AnimateScale(0.86, 70);
        btn.PreviewMouseLeftButtonUp += (_, _) => AnimateScale(1.0, 140);
        btn.MouseLeave += (_, _) => AnimateScale(1.0, 140);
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
            _coverHovered = false;
            ApplyCoverHoverState(immediate: true);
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
        if (wasDragging && _coverBox.IsMouseOver)
            SetCoverHovered(true);

        if (wasDragging)
        {
            var newOffset = Math.Round(Left - _baseLeft, 1);
            _offsetX = newOffset;
            _onOffsetChanged(newOffset);
        }
        else if (wasOnCover)
        {
            if (_coverClickAction == TrackToastClickAction.OpenPlayer)
                _onOpenPlayer();
            else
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
        var cursorX = Left + CoverZoomLeftMargin + ShellWidth / 2;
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

    private static bool IsTaskbarCovered(IntPtr trayHwnd, RectNative trayRect)
    {
        // 取任务栏最右侧中间一点，命中的根窗口不是任务栏就说明任务栏被前面的窗口盖住了。
        var probe = new PointNative
        {
            X = trayRect.Right - 2,
            Y = trayRect.Top + Math.Max(1, (trayRect.Bottom - trayRect.Top) / 2)
        };
        var hit = WindowFromPoint(probe);
        return hit != IntPtr.Zero && GetAncestor(hit, GaRoot) != trayHwnd;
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
