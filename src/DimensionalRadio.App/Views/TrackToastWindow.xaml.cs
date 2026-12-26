using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using DimensionalRadio.App.ViewModels;
using DimensionalRadio.Core.Storage;
using DimensionalRadio.Core.Wallpaper;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 原创灵动岛切歌通知窗：
/// - 真实宽高变形（小胶囊 → 左右上下丝滑展开为全宽胶囊，文字不缩放不变形）；
/// - 显式圆角几何裁剪，零圆角毛边；
/// - 连续切歌自动停止画线并保持展示，等用户稳定 0.85 秒后再重新顺时针画圈倒计时；
/// - 支持封面与作品信息异步到账后原地无缝刷新。
/// </summary>
public partial class TrackToastWindow : Window
{
    private enum ToastPhase
    {
        Hidden,
        Expanding,
        Settling,
        Drawing,
        Collapsing,
        ToPersistent,
        Persistent,
        ToControls,
        Controls
    }

    /// <summary>播控展开的两种形态，走的是同一条 ToControls/Controls 通道，只是目标尺寸和内容层不同。</summary>
    private enum ToastShape
    {
        /// <summary>卡片 + 播控按钮淡入。</summary>
        Compact,

        /// <summary>卡片 + 进度条与播放器图标的完整面板。</summary>
        FullPanel,

        /// <summary>就展开成最原本那张信息卡，不带播控也不带进度。</summary>
        Info
    }

    private static readonly double[] BarCharacter = [0.86, 1.06, 0.94, 1.12, 0.90, 1.0, 0.82, 1.04];

    private static readonly Brush ScrollFadeMask = CreateScrollFadeMask();

    private static Brush CreateScrollFadeMask()
    {
        var mask = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 0),
            GradientStops =
            [
                new GradientStop(Colors.Transparent, 0.0),
                new GradientStop(Colors.Black, 0.02),
                new GradientStop(Colors.Black, 0.98),
                new GradientStop(Colors.Transparent, 1.0)
            ]
        };
        mask.Freeze();
        return mask;
    }

    private const int GwlExStyle = -20;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;
    private const int WmNcHitTest = 0x0084;
    private const int HtTransparent = -1;

    private const double CollapsedWidth = 96;
    private const double CollapsedHeight = 36;
    private const double CollapsedRadius = 18;
    private const double PersistentWidth = 300;
    private const double PersistentHeight = 46;
    private const double PersistentRadius = 20;
    private const double ExpandedWidth = 368;
    private const double ExpandedHeight = 68;
    private const double ExpandedRadius = 22;

    // 完整面板：窗口已经按这个尺寸一次性留够，动画期间只动岛体
    private const double FullPanelHeight = 156;
    private const double FullPanelRadius = 26;

    private const double HoverExpandSeconds = 0.19;
    private const double LeaveGraceSeconds = 0.30;

    // 波浪线进度条：参数与媒体卡片保持一致，两处看着得是同一个东西
    private const double WaveHeight = 16;
    private const int WavePointCount = 120;
    private const double WaveLength = 26;
    private const double WaveCyclesPerSecond = 0.45;
    private const double WaveHeadTaper = 10;
    private const double WaveAmplitude = 2.4;
    private const double RingStroke = 2.2;

    private const double ExpandSeconds = 0.30;
    private const double CollapseSeconds = 0.24;
    private const double RapidSwitchSettleSeconds = 0.85;

    private static readonly double PerimeterDashUnits =
        (2.0 * (ExpandedWidth - 2 * ExpandedRadius)
         + 2.0 * (ExpandedHeight - 2 * ExpandedRadius)
         + 2.0 * Math.PI * ExpandedRadius) / RingStroke;

    private static readonly IEasingFunction HoverEase = new CubicEase { EasingMode = EasingMode.EaseOut };

    private readonly Action _onOpenNowPlaying;
    private readonly Action? _onPrevious;
    private readonly Action? _onPlayPause;
    private readonly Action? _onNext;
    private readonly Func<Span<float>, bool>? _readSpectrum;
    private readonly Func<ToastLyricState>? _readLyric;
    private readonly Action? _onOpenPlayer;
    private readonly PlaybackProgress? _progress;
    private readonly DispatcherTimer _frameTimer;
    private readonly Border[] _waveBars;
    private readonly Border[] _persistBars;
    private readonly float[] _spectrumBuf = new float[8];

    private ToastPhase _phase = ToastPhase.Hidden;
    private double _phaseElapsed;
    private double _settleTarget;
    private double _durationSeconds = 4.0;
    private bool _persistent;
    private string _lyricText = string.Empty;
    private string _translationText = string.Empty;
    private string _titleText = string.Empty;
    private string _artistText = string.Empty;
    private LyricSubLineMode _subLineMode = LyricSubLineMode.TranslationOrRomanization;
    private byte[]? _lastArtwork;
    private HwndSource? _hwndSource;
    private double _lyricPollAccum;
    // 主行与副行各自要滚的总距离，0 表示不滚
    private double _marqueeRange;
    private double _subMarqueeRange;
    private int _lastLineEffect = -1;
    private string? _lastCoverFadeTrackKey;
    private double _persistentWidth = PersistentWidth;
    private double _persistentTargetWidth = PersistentWidth;
    private bool _returnToDrawing;
    private TrackToastPosition _position = TrackToastPosition.TopCenter;
    private TrackToastHoverMode _hoverMode = TrackToastHoverMode.ShowControls;
    private TrackToastClickAction _clickAction = TrackToastClickAction.OpenNowPlaying;
    private int _monitorIndex;
    private double _hiddenOffsetY = -16;
    private bool _avoidTopConsole;
    private bool _avoidBottomConsole;

    /// <summary>正在"收回去准备换到另一条边"：退场动画走完要立刻在新边重新出现，而不是 Hide。</summary>
    private bool _relocatePending;
    private bool _hovered;
    private bool _isPlaying = true;
    private DateTime _lastTickUtc;

    /// <summary>当前展开的是紧凑播控还是完整面板。</summary>
    private ToastShape _controlsShape = ToastShape.Compact;

    /// <summary>播控收起后回哪个阶段：常驻模式回歌词条，切歌模式回卡片继续走圈。</summary>
    private ToastPhase _controlsReturn = ToastPhase.Persistent;

    private double _hoverExpandElapsed;
    private bool _hoverPending;
    private double _leaveGrace = -1;
    private double _drawingElapsedBeforePanel;

    private bool _canSeek;
    private bool _canSeekBackward;
    private double _seekFloorFraction;
    private bool _seekDragging;
    private double _seekDurationSeconds;
    private double _lastPreviewFraction;
    private TrackToastSeekStyle _seekStyle = TrackToastSeekStyle.Bar;
    private double _wavePhase;
    private double _waveAmplitude;
    private readonly PointCollection _wavePoints = new(WavePointCount);
    private readonly Action<double>? _onSeek;
    private readonly Action<ItemCollection>? _populateLyricSources;
    private Window? _activeContextMenu;
    private bool _contextMenuOpen;

    private double _animStartW;
    private double _animStartH;
    private double _animStartR;
    private double _animStartY;
    private double _animStartOpacity;
    private double _animStartInfo;
    private double _animStartPill;
    private double _animStartPanel;
    private double _animStartRing;

    public TrackToastWindow(
        Action onOpenNowPlaying,
        Func<Span<float>, bool>? readSpectrum = null,
        Action? onPrevious = null,
        Action? onPlayPause = null,
        Action? onNext = null,
        Func<ToastLyricState>? readLyric = null,
        Action? onOpenPlayer = null,
        Action<double>? onSeek = null,
        PlaybackProgress? progress = null,
        Action<ItemCollection>? populateLyricSources = null)
    {
        InitializeComponent();
        _onOpenNowPlaying = onOpenNowPlaying;
        _readSpectrum = readSpectrum;
        _onPrevious = onPrevious;
        _onPlayPause = onPlayPause;
        _onNext = onNext;
        _readLyric = readLyric;
        _onOpenPlayer = onOpenPlayer;
        _onSeek = onSeek;
        _progress = progress;
        _populateLyricSources = populateLyricSources;
        _waveBars = [WaveBar0, WaveBar1, WaveBar2, WaveBar3, WaveBar4, WaveBar5, WaveBar6, WaveBar7];
        _persistBars = [PersistBar0, PersistBar1, PersistBar2, PersistBar3, PersistBar4];

        for (var index = 0; index < WavePointCount; index++)
            _wavePoints.Add(new Point(0, WaveHeight / 2));
        PanelWaveLine.Points = _wavePoints;

        ProgressRing.StrokeDashArray = [PerimeterDashUnits, PerimeterDashUnits];
        ProgressRing.StrokeDashOffset = PerimeterDashUnits;

        _frameTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(16)
        };
        _frameTimer.Tick += OnFrameTick;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var handle = new WindowInteropHelper(this).Handle;
        var style = GetWindowLongPtr(handle, GwlExStyle);
        SetWindowLongPtr(handle, GwlExStyle, style | WsExToolWindow | WsExNoActivate);

        if (PresentationSource.FromVisual(this) is HwndSource source)
        {
            _hwndSource = source;
            source.AddHook(OnWndProc);
        }
    }

    /// <summary>
    /// 窗口比胶囊大一圈（阴影和入场位移的留白），这一圈必须让鼠标穿过去。
    /// 不然常驻的时候，桌面顶部一整块都点不动。
    /// </summary>
    private IntPtr OnWndProc(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != WmNcHitTest) return IntPtr.Zero;

        Rect island;
        try
        {
            var origin = IslandHost.TransformToAncestor(this).Transform(new Point(0, 0));
            island = new Rect(origin.X, origin.Y, IslandHost.ActualWidth, IslandHost.ActualHeight);
        }
        catch (InvalidOperationException)
        {
            return IntPtr.Zero;
        }

        var packed = (int)(lParam.ToInt64() & 0xFFFFFFFF);
        var cursor = new Point((short)(packed & 0xFFFF), (short)((packed >> 16) & 0xFFFF));

        if (island.Contains(PointFromScreen(cursor))) return IntPtr.Zero;

        handled = true;
        return new IntPtr(HtTransparent);
    }

    /// <summary>切歌时展示或原地续命更新通知。</summary>
    public void ShowTrack(ToastOptionsSnapshot options, ToastMediaState media, int monitorIndex)
    {
        ApplyOptionsFields(options, monitorIndex);
        _relocatePending = false; // 切歌优先：按新位置直接展开，不再补那次换位重摆

        // 用户正在操作播控或完整面板时切歌：直接原地刷新歌曲信息与进度，不重弹切歌通知打断操作
        if (IsVisible && _phase is ToastPhase.Controls or ToastPhase.ToControls)
        {
            _seekDragging = false;
            _seekFloorFraction = 0;
            _drawingElapsedBeforePanel = 0;
            if (PanelSeekHit.IsMouseCaptured) PanelSeekHit.ReleaseMouseCapture();

            ApplyVisualContent(media);
            AnchorToScreen(options.Position, monitorIndex);
            _lastTickUtc = DateTime.UtcNow;

            if (!_frameTimer.IsEnabled)
            {
                _frameTimer.Interval = TimeSpan.FromMilliseconds(16);
                _frameTimer.Start();
            }
            return;
        }

        ResetPanelState();
        ApplyVisualContent(media);

        AnchorToScreen(options.Position, monitorIndex);
        _lastTickUtc = DateTime.UtcNow;

        if (!IsVisible || _phase == ToastPhase.Hidden)
        {
            BeginEntryAnimation();
            Show();
        }
        else if (_phase is ToastPhase.Persistent or ToastPhase.ToPersistent)
        {
            // 常驻歌词条上切歌：重新展开成通知，走完停留再回常驻
            CaptureAnimStart();
            ProgressRing.Opacity = 0;
            ProgressRing.StrokeDashOffset = PerimeterDashUnits;
            PersistentLayer.IsHitTestVisible = false;
            InnerContent.IsHitTestVisible = true;
            _phase = ToastPhase.Expanding;
            _phaseElapsed = 0;
            _settleTarget = 0;
            _frameTimer.Interval = TimeSpan.FromMilliseconds(16);
        }
        else if (_phase == ToastPhase.Collapsing)
        {
            // 正在退场时用户又切歌：丝滑逆转重新展开，进入稳定期
            CaptureAnimStart();
            ProgressRing.Opacity = 0;
            ProgressRing.StrokeDashOffset = PerimeterDashUnits;
            _phase = ToastPhase.Expanding;
            _phaseElapsed = 0;
            _settleTarget = RapidSwitchSettleSeconds;
        }
        else
        {
            // 连续切歌：立刻停止并清空画线，保持展开继续显示，等用户停手稳定后再重新画线退场
            ProgressRing.Opacity = 0;
            ProgressRing.StrokeDashOffset = PerimeterDashUnits;
            if (_phase != ToastPhase.Expanding)
            {
                _phase = ToastPhase.Settling;
                _phaseElapsed = 0;
            }
            _settleTarget = RapidSwitchSettleSeconds;
        }

        if (!_frameTimer.IsEnabled)
        {
            _frameTimer.Interval = TimeSpan.FromMilliseconds(16);
            _frameTimer.Start();
        }
    }

    /// <summary>同一首歌的封面、场景名、播放态或回避状态变了，原地补上，不打断动画与倒计时。</summary>
    public void UpdateMedia(ToastMediaState media, ToastOptionsSnapshot options)
    {
        if (!IsVisible || _phase == ToastPhase.Hidden) return;

        if (_avoidTopConsole != options.AvoidTopConsole || _avoidBottomConsole != options.AvoidBottomConsole)
        {
            _avoidTopConsole = options.AvoidTopConsole;
            _avoidBottomConsole = options.AvoidBottomConsole;
            // 正在换位重摆的话别插一脚，RevealAtNewAnchor 会带着最新的回避值贴边
            if (!_relocatePending) AnchorToScreen(_position, _monitorIndex);
        }

        ApplyVisualContent(media);
    }

    /// <summary>
    /// 设置改了就地生效：贴边、悬停行为、停留时长、上下回避立刻套到正在显示的窗口上。
    /// 换边换屏走"原位收回→新位展开"，其余就地改，不重播动画。
    /// </summary>
    /// <returns>屏幕上正在显示的通知是否因这次改动被重摆或改画（调用方据此记日志）。</returns>
    public bool ApplyOptions(ToastOptionsSnapshot options, int monitorIndex)
    {
        // 上下回避只是给三点胶囊让出二三十像素，直接挪没感觉，别为它播动画
        var relocating = _position != options.Position || _monitorIndex != monitorIndex;
        var nudging = !relocating &&
            (_avoidTopConsole != options.AvoidTopConsole || _avoidBottomConsole != options.AvoidBottomConsole);
        var hoverChanged = _hoverMode != options.HoverMode;
        var styleChanged = _seekStyle != options.SeekStyle;
        var subLineChanged = _subLineMode != options.SubLineMode;

        ApplyOptionsFields(options, monitorIndex);

        if (!IsVisible || _phase == ToastPhase.Hidden) return false;

        if (relocating)
        {
            _relocatePending = true;
            BeginCollapse();
            return true;
        }

        if (nudging) AnchorToScreen(options.Position, monitorIndex);
        // 悬停行为改了要立刻按新模式重摆当前画面，不然鼠标一直压着就维持改之前的样子，看着跟"没生效"一样
        if (hoverChanged) ApplyHoverState();
        // 进度条样式改了，面板正开着就立刻换画法
        if (styleChanged) ApplySeekStyle();
        if (subLineChanged) RefreshPersistentLyric();
        return nudging || hoverChanged || styleChanged || subLineChanged;
    }

    private void ApplyOptionsFields(ToastOptionsSnapshot options, int monitorIndex)
    {
        _durationSeconds = options.ClampedDurationSeconds;
        _avoidTopConsole = options.AvoidTopConsole;
        _avoidBottomConsole = options.AvoidBottomConsole;
        _position = options.Position;
        _hoverMode = options.HoverMode;
        _monitorIndex = monitorIndex;
        _persistent = options.DisplayMode == ToastDisplayMode.PersistentLyrics;
        _subLineMode = options.SubLineMode;
        _controlsReturn = _persistent ? ToastPhase.Persistent : ToastPhase.Drawing;
        _clickAction = options.ClickAction;
        _seekStyle = options.SeekStyle;
    }

    /// <summary>切歌或收起时把面板、悬停排队和进度拖动都退回未展开态。</summary>
    private void ResetPanelState()
    {
        _hoverPending = false;
        _hoverExpandElapsed = 0;
        _leaveGrace = -1;
        _seekDragging = false;
        _seekFloorFraction = 0;
        _controlsShape = ToastShape.Compact;
        _controlsReturn = _persistent ? ToastPhase.Persistent : ToastPhase.Drawing;
        _drawingElapsedBeforePanel = 0;
        if (PanelSeekHit.IsMouseCaptured) PanelSeekHit.ReleaseMouseCapture();

        FullPanel.BeginAnimation(OpacityProperty, null);
        FullPanel.Opacity = 0;
        FullPanel.IsHitTestVisible = false;
        ResetHoverCrossfade();
    }

    /// <summary>
    /// 悬停行为改了之后重摆当前画面：正压着鼠标就按新模式立刻展开该展开的形态，
    /// 不该展开的切回歌名；没压着就只退回常态，等下次悬停自己判。
    /// </summary>
    private void ApplyHoverState()
    {
        _hoverPending = false;
        _hoverExpandElapsed = 0;

        if (_phase is ToastPhase.Controls or ToastPhase.ToControls)
        {
            // 形态换了就按新形态重走一次展开通道；改成"不展开"就直接收回原路径
            var shape = ShapeForMode();
            if (shape is null) CollapseControls();
            else BeginToControls(shape.Value);
            return;
        }

        if (_phase is ToastPhase.Persistent or ToastPhase.ToPersistent)
        {
            if (ShapeForMode() is null) BeginToPersistent();
            else if (IsMouseOver) BeginToControls(ShapeForMode()!.Value);
            return;
        }

        if (_phase is not (ToastPhase.Expanding or ToastPhase.Settling or ToastPhase.Drawing)) return;

        if (_hoverMode == TrackToastHoverMode.ShowControls)
        {
            AnimateHoverMode(showControls: IsMouseOver);
            return;
        }

        AnimateHoverMode(showControls: false);
        if (_hoverMode == TrackToastHoverMode.ShowFullPanel && IsMouseOver) BeginToControls(ToastShape.FullPanel);
    }

    /// <summary>当前悬停模式对应的展开形态，"不展开"返回 null。</summary>
    private ToastShape? ShapeForMode() => _hoverMode switch
    {
        TrackToastHoverMode.ShowControls => ToastShape.Compact,
        TrackToastHoverMode.ShowFullPanel => ToastShape.FullPanel,
        TrackToastHoverMode.ShowInfo => ToastShape.Info,
        _ => null
    };

    /// <summary>
    /// 换位退场走完后第二段：窗口不关，重新贴到新边，然后走一遍和切歌时一模一样的入场动画。
    /// </summary>
    private void RevealAtNewAnchor()
    {
        AnchorToScreen(_position, _monitorIndex);
        BeginEntryAnimation();
    }

    /// <summary>
    /// 原样入场：复位成贴边收拢的小胶囊，再 0.30s 阻尼展开。首次弹出和换位重摆共用这一段，免得两处动画漂移。
    /// </summary>
    private void BeginEntryAnimation()
    {
        ResetIslandToCollapsed();
        _hovered = false;
        _lastTickUtc = DateTime.UtcNow;
        CaptureAnimStart();
        _phase = ToastPhase.Expanding;
        _phaseElapsed = 0;
        _settleTarget = 0; // 展开完成后立即开始画线
        _frameTimer.Interval = TimeSpan.FromMilliseconds(16);
        if (!_frameTimer.IsEnabled) _frameTimer.Start();
    }

    /// <summary>把小岛复位成"贴在某条边外、尺寸收拢、内容全隐藏"的起步姿态，首次弹出和换位重摆共用。</summary>
    private void ResetIslandToCollapsed()
    {
        PersistentLayer.Opacity = 0;
        PersistentLayer.IsHitTestVisible = false;
        InnerContent.IsHitTestVisible = true;
        _persistentWidth = PersistentWidth;
        _persistentTargetWidth = PersistentWidth;
        _lyricText = string.Empty;
        _translationText = string.Empty;
        ResetPanelState();

        ApplyGeometry(CollapsedWidth, CollapsedHeight, CollapsedRadius, _hiddenOffsetY, 0);
        InnerContent.Opacity = 0;
        ProgressRing.Opacity = 0;
        ProgressRing.StrokeDashOffset = PerimeterDashUnits;
    }

    /// <summary>正在以常驻歌词条形态挂着。</summary>
    public bool IsPinned => _phase is ToastPhase.Persistent or ToastPhase.ToPersistent;

    /// <summary>屏幕上正在放东西（卡片、播控或常驻条）。对账拿它判断该不该再挂一次。</summary>
    public bool IsShowing => IsVisible && _phase != ToastPhase.Hidden;

    /// <summary>对账要求收走时走现有退场动画，不硬切。</summary>
    public void RequestDismiss()
    {
        if (!IsShowing) return;
        _relocatePending = false;
        BeginCollapse();
    }

    public void DismissImmediately()
    {
        _frameTimer.Stop();
        _phase = ToastPhase.Hidden;
        _relocatePending = false;
        PersistentLayer.Opacity = 0;
        PersistentLayer.IsHitTestVisible = false;
        InnerContent.IsHitTestVisible = true;
        PersistLyricSlide.X = 0;
        PersistLyricEnterOffset.X = 0;
        PersistLyricEnterOffset.Y = 0;
        PersistLyricEnterScale.ScaleX = 1;
        PersistLyricEnterScale.ScaleY = 1;
        PersistTranslationSlide.X = 0;
        PersistTranslationEnterOffset.X = 0;
        PersistTranslationEnterOffset.Y = 0;
        PersistTranslationEnterScale.ScaleX = 1;
        PersistTranslationEnterScale.ScaleY = 1;
        _subMarqueeRange = 0;
        ResetPanelState();
        if (IsVisible) Hide();
    }

    private void ApplyVisualContent(ToastMediaState media)
    {
        var title = media.Title;
        var artist = media.Artist;
        var workName = media.BadgeText;
        var accent = media.Accent;

        _isPlaying = media.IsPlaying;
        UpdatePlayPauseGlyph();
        TitleText.Text = string.IsNullOrWhiteSpace(title) ? "未知曲目" : title;
        _titleText = TitleText.Text;
        _artistText = artist ?? string.Empty;
        ArtistText.Text = string.IsNullOrWhiteSpace(artist) ? "未知歌手" : artist;
        PanelTitle.Text = _titleText;
        PanelArtist.Text = ArtistText.Text;

        if (!string.IsNullOrWhiteSpace(workName))
        {
            WorkBadge.Visibility = Visibility.Visible;
            var badgeBg = new SolidColorBrush(Color.FromArgb(0x36, accent.R, accent.G, accent.B));
            badgeBg.Freeze();
            var badgeFg = new SolidColorBrush(BrightenColor(accent));
            badgeFg.Freeze();
            WorkBadge.Background = badgeBg;
            WorkText.Foreground = badgeFg;
            WorkText.Text = workName;
        }
        else
        {
            WorkBadge.Visibility = Visibility.Collapsed;
        }

        if (!ReferenceEquals(media.Artwork, _lastArtwork))
        {
            _lastArtwork = media.Artwork;
            // 通知里最大只显示 52px，按 128 解码覆盖高 DPI。
            var cover = ArtworkImage.Create(media.Artwork, 128);
            CoverImage.Source = cover;
            CoverFallback.Visibility = cover is null ? Visibility.Visible : Visibility.Collapsed;
            PersistCover.Source = cover;
            PersistCoverFallback.Visibility = cover is null ? Visibility.Visible : Visibility.Collapsed;
            PanelCover.Source = cover;
            PanelCoverFallback.Visibility = cover is null ? Visibility.Visible : Visibility.Collapsed;
            if (cover is not null && IsVisible)
            {
                // 同曲异步补齐高清封面时原地静默替换，不重播淡入以免闪烁。
                var trackKey = $"{_titleText}\u0001{_artistText}";
                if (!string.Equals(trackKey, _lastCoverFadeTrackKey, StringComparison.Ordinal))
                {
                    _lastCoverFadeTrackKey = trackKey;
                    LyricLineMotion.FadeInCover(CoverImage);
                    LyricLineMotion.FadeInCover(PersistCover);
                    LyricLineMotion.FadeInCover(PanelCover);
                }
            }
        }

        // 播放器图标由后台取，取到之前先亮内置音符
        PanelLogo.Source = media.PlayerLogo;
        PanelLogo.Visibility = media.PlayerLogo is null ? Visibility.Collapsed : Visibility.Visible;
        PanelLogoFallback.Visibility = media.PlayerLogo is null ? Visibility.Visible : Visibility.Collapsed;

        _canSeek = media.CanSeek;
        _canSeekBackward = media.CanSeekBackward;
        _seekDurationSeconds = media.DurationSeconds;
        PanelSeekHit.Cursor = media.CanSeek ? Cursors.Hand : Cursors.Arrow;
        PanelSeekThumb.Visibility = media.CanSeek ? Visibility.Visible : Visibility.Collapsed;
        if (!_seekDragging) ApplySeekPreview(media.DurationSeconds > 0 ? media.PositionSeconds / media.DurationSeconds : 0);

        // 进度条用封面主色提亮一档，暗封面也不会看不见；底轨用同色低透明度保持同色系
        var seekBrush = new SolidColorBrush(BrightenColor(accent));
        seekBrush.Freeze();
        var restBrush = new SolidColorBrush(Color.FromArgb(0x59, accent.R, accent.G, accent.B));
        restBrush.Freeze();
        PanelWaveLine.Stroke = seekBrush;
        PanelWaveDot.Fill = seekBrush;
        PanelSeekRest.Background = restBrush;
        PanelSeekFill.Background = seekBrush;
        // 卡片层已经没有进度条了，进度只在完整面板里
        PanelSeekThumb.Fill = seekBrush;

        var accentBrush = new SolidColorBrush(accent);
        accentBrush.Freeze();
        AmbientGlow.Background = accentBrush;
        ProgressRing.Stroke = accentBrush;
        var playPauseBrush = new SolidColorBrush(Color.FromArgb(0xCC, accent.R, accent.G, accent.B));
        playPauseBrush.Freeze();
        PlayPauseButton.Background = playPauseBrush;
        RingGlow.Color = accent;
        foreach (var bar in _waveBars)
            bar.Background = accentBrush;
        foreach (var bar in _persistBars)
            bar.Background = accentBrush;
    }

    private void UpdatePlayPauseGlyph()
    {
        var key = _isPlaying ? "IconPauseGeometry" : "IconPlayGeometry";
        if (TryFindResource(key) is not Geometry geo) return;

        PlayPauseIcon.Data = geo;
        PlayPauseIcon.Margin = _isPlaying ? new Thickness(0) : new Thickness(2, 0, 0, 0);
        PanelPlayPauseIcon.Data = geo;
        PanelPlayPauseIcon.Margin = _isPlaying ? new Thickness(0) : new Thickness(2, 0, 0, 0);
    }

    private void AnchorToScreen(TrackToastPosition position, int monitorIndex)
    {
        var area = ResolveMonitorWorkAreaDip(monitorIndex);
        // 窗口外层 Grid 已自带四周阴影留白（左右 24 / 上 14 / 下 26），直接贴齐工作区边缘即有舒适视觉边距。
        var isBottom = position is TrackToastPosition.BottomLeft or TrackToastPosition.BottomCenter or TrackToastPosition.BottomRight;
        _hiddenOffsetY = isBottom ? 16.0 : -16.0;

        // 岛体从固定那条边单向生长，内容层也必须贴同一条边：
        // 居中会让 46→156 的生长途中露出面板中间那 88 高的一条，看着像先闪了一下卡片形态
        var contentAnchor = isBottom ? VerticalAlignment.Bottom : VerticalAlignment.Top;
        IslandHost.VerticalAlignment = contentAnchor;
        InnerContent.VerticalAlignment = contentAnchor;
        FullPanel.VerticalAlignment = contentAnchor;
        IslandHost.HorizontalAlignment = position switch
        {
            TrackToastPosition.TopLeft or TrackToastPosition.BottomLeft => HorizontalAlignment.Left,
            TrackToastPosition.TopRight or TrackToastPosition.BottomRight => HorizontalAlignment.Right,
            _ => HorizontalAlignment.Center
        };

        Left = position switch
        {
            TrackToastPosition.TopLeft or TrackToastPosition.BottomLeft => Math.Round(area.Left),
            TrackToastPosition.TopRight or TrackToastPosition.BottomRight => Math.Round(area.Right - Width),
            _ => Math.Round(area.Left + (area.Width - Width) / 2.0)
        };

        Top = position switch
        {
            TrackToastPosition.BottomLeft or TrackToastPosition.BottomRight => Math.Round(area.Bottom - Height),
            TrackToastPosition.BottomCenter => Math.Round(area.Bottom - Height - (_avoidBottomConsole && monitorIndex == 0 ? 22.0 : 0.0)),
            TrackToastPosition.TopLeft or TrackToastPosition.TopRight => Math.Round(area.Top + 4.0),
            _ => Math.Round(area.Top + (_avoidTopConsole && monitorIndex == 0 ? 34.0 : 4.0))
        };
    }

    private Rect ResolveMonitorWorkAreaDip(int monitorIndex)
    {
        if (monitorIndex <= 0) return SystemParameters.WorkArea;

        var monitor = Monitors.Of(monitorIndex);
        if (monitor.Index == 0) return SystemParameters.WorkArea;

        var dpi = VisualTreeHelper.GetDpi(this);
        var scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        var scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;
        var left = monitor.Left / scaleX;
        var top = monitor.Top / scaleY;
        var width = monitor.Width / scaleX;
        var height = Math.Max(120, monitor.Height / scaleY - 40.0);
        return new Rect(left, top, width, height);
    }

    private void CaptureAnimStart()
    {
        _animStartW = IslandHost.Width;
        _animStartH = IslandHost.Height;
        _animStartR = IslandBody.CornerRadius.TopLeft;
        _animStartY = IslandMove.Y;
        _animStartOpacity = IslandHost.Opacity;
        _animStartInfo = InnerContent.Opacity;
        _animStartPill = PersistentLayer.Opacity;
        _animStartPanel = FullPanel.Opacity;
        _animStartRing = ProgressRing.Opacity;
    }

    /// <summary>
    /// 内容层统一从"动画起点各自的实际透明度"混到目标。
    /// 以前是逐层写死 1 - t*k，起点本来是 0（没在显示）的层也会被顶到 1 再淡下去，
    /// 那个"缩小闪一下播放器图标"就是这么来的。
    /// </summary>
    private void MixLayers(double info, double pill, double panel, double ring, double weight)
    {
        InnerContent.Opacity = Blend(_animStartInfo, info, weight);
        PersistentLayer.Opacity = Blend(_animStartPill, pill, weight);
        FullPanel.Opacity = Blend(_animStartPanel, panel, weight);
        ProgressRing.Opacity = Blend(_animStartRing, ring, weight);
    }

    private static double Blend(double from, double to, double weight) => from + (to - from) * Math.Clamp(weight, 0.0, 1.0);

    private void ApplyGeometry(double w, double h, double radius, double y, double opacity)
    {
        IslandHost.Width = w;
        IslandHost.Height = h;
        IslandHost.Opacity = opacity;
        IslandMove.Y = y;

        IslandBody.CornerRadius = new CornerRadius(radius);
        ContentClip.Rect = new Rect(0, 0, Math.Max(0, w - 2), Math.Max(0, h - 2));
        ContentClip.RadiusX = Math.Max(0, radius - 1);
        ContentClip.RadiusY = Math.Max(0, radius - 1);
    }

    private void OnFrameTick(object? sender, EventArgs e)
    {
        var now = DateTime.UtcNow;
        var dt = Math.Clamp((now - _lastTickUtc).TotalSeconds, 0.005, 0.08);
        _lastTickUtc = now;

        // 仅可见的声波层读取频谱并更新高度，避免隐藏层空转布局重算
        var needCardWave = InnerContent.Opacity > 0.01;
        var needPersistWave = PersistentLayer.Opacity > 0.01;
        if (needCardWave || needPersistWave)
        {
            var hasAudio = _readSpectrum is not null && _readSpectrum(_spectrumBuf);
            var phase = now.TimeOfDay.TotalSeconds * 5.2;

            if (needCardWave)
            {
                for (var i = 0; i < _waveBars.Length; i++)
                {
                    var level = hasAudio
                        ? ShapeLevel(_spectrumBuf[i], i)
                        : 0.22 + 0.36 * (0.5 + 0.5 * Math.Sin(phase + i * 0.95));
                    var targetH = Math.Clamp(4.0 + level * 17.0, 4.0, 21.0);
                    _waveBars[i].Height += (targetH - _waveBars[i].Height) * 0.32;
                }
            }

            if (needPersistWave)
            {
                // 常驻条 5 根，取频谱前中段
                for (var i = 0; i < _persistBars.Length; i++)
                {
                    var level = hasAudio
                        ? ShapeLevel(_spectrumBuf[i + 1], i + 1)
                        : 0.20 + 0.30 * (0.5 + 0.5 * Math.Sin(phase + i * 0.8));
                    var targetH = Math.Clamp(3.0 + level * 11.0, 3.0, 14.0);
                    _persistBars[i].Height += (targetH - _persistBars[i].Height) * 0.30;
                }
            }
        }

        // 波浪线要跑起来，得每帧推相位
        if (_seekStyle == TrackToastSeekStyle.Wave && _controlsShape == ToastShape.FullPanel &&
            _phase is ToastPhase.Controls or ToastPhase.ToControls) UpdateWave(dt);

        // 常驻歌词条跟歌词帧走：换句重排，滚动位置按句内时间每帧推进
        RefreshPersistentLyric();

        // 歌词没必要每帧问，8 帧一次刚好跟得上换行
        _lyricPollAccum += dt;
        if (_lyricPollAccum >= 0.12)
        {
            _lyricPollAccum = 0;
            if (_controlsShape == ToastShape.FullPanel && _phase is ToastPhase.Controls or ToastPhase.ToControls)
                RefreshPanelProgress();
        }

        // 悬停满防抖才展开，鼠标扫过屏幕边缘不会误弹
        if (_hoverPending)
        {
            _hoverExpandElapsed += dt;
            if (_hoverExpandElapsed >= HoverExpandSeconds)
            {
                _hoverPending = false;
                ExpandByMode();
            }
        }

        // 卡片上的紧凑播控：移出岛体缓一拍再切回歌名，中途回来就不切
        if (_leaveGrace > 0 && !_seekDragging &&
            _phase is ToastPhase.Expanding or ToastPhase.Settling or ToastPhase.Drawing)
        {
            _leaveGrace -= dt;
            if (_leaveGrace <= 0 && !IsMouseOver) AnimateHoverMode(showControls: false);
        }

        switch (_phase)
        {
            case ToastPhase.Expanding:
            {
                _phaseElapsed += dt;
                var t = Math.Clamp(_phaseElapsed / ExpandSeconds, 0.0, 1.0);
                // 苹果灵动岛阻尼曲线：先快后极柔和落定
                var ease = EaseOutExpo(t);
                var w = Lerp(_animStartW, ExpandedWidth, ease);
                var h = Lerp(_animStartH, ExpandedHeight, ease);
                var r = Lerp(_animStartR, ExpandedRadius, ease);
                var y = Lerp(_animStartY, 0, ease);
                var op = Lerp(_animStartOpacity, 1.0, Math.Min(1.0, t * 2.2));
                ApplyGeometry(w, h, r, y, op);

                // 胶囊拉宽到一半后再柔顺淡入文字内容，避免被边裁剪生硬露出
                var contentT = EaseOutCubic(Math.Clamp((t - 0.28) / 0.72, 0.0, 1.0));
                MixLayers(info: 1.0, pill: 0.0, panel: 0.0, ring: _animStartRing, weight: contentT);

                if (t >= 1.0)
                {
                    ApplyGeometry(ExpandedWidth, ExpandedHeight, ExpandedRadius, 0, 1.0);
                    InnerContent.Opacity = 1.0;
                    PersistentLayer.Opacity = 0;
                    PersistentLayer.IsHitTestVisible = false;
                    InnerContent.IsHitTestVisible = true;
                    _phaseElapsed = 0;
                    _phase = _settleTarget > 0 ? ToastPhase.Settling : ToastPhase.Drawing;
                    if (_phase == ToastPhase.Drawing)
                    {
                        ProgressRing.StrokeDashOffset = PerimeterDashUnits;
                        ProgressRing.Opacity = 1.0;
                    }
                }
                break;
            }

            case ToastPhase.Settling:
            {
                if (_hovered) return;
                _phaseElapsed += dt;
                if (_phaseElapsed >= _settleTarget)
                {
                    _settleTarget = 0;
                    _phaseElapsed = 0;
                    _phase = ToastPhase.Drawing;
                    ProgressRing.StrokeDashOffset = PerimeterDashUnits;
                    ProgressRing.Opacity = 1.0;
                }
                break;
            }

            case ToastPhase.Drawing:
            {
                if (_hovered) return;
                _phaseElapsed += dt;
                var progress = Math.Clamp(_phaseElapsed / _durationSeconds, 0.0, 1.0);
                ProgressRing.StrokeDashOffset = PerimeterDashUnits * (1.0 - progress);
                if (progress >= 1.0)
                {
                    // 常驻模式走完这一圈就缩回歌词条，不再彻底消失
                    if (_persistent) BeginToPersistent();
                    else BeginCollapse();
                }
                break;
            }

            case ToastPhase.ToPersistent:
            {
                _phaseElapsed += dt;
                var t = Math.Clamp(_phaseElapsed / CollapseSeconds, 0.0, 1.0);
                var ease = EaseInOutCubic(t);

                // 文字先淡出，再把胶囊收到常驻条尺寸，歌词随后浮上来
                MixLayers(info: 0.0, pill: 1.0, panel: 0.0, ring: 0.0, Math.Clamp(t * 2.2, 0.0, 1.0));

                var w = Lerp(_animStartW, _persistentTargetWidth, ease);
                var h = Lerp(_animStartH, PersistentHeight, ease);
                var r = Lerp(_animStartR, PersistentRadius, ease);
                var y = Lerp(_animStartY, 0, ease);
                ApplyGeometry(w, h, r, y, 1.0);

                if (t >= 1.0)
                {
                    _persistentWidth = _persistentTargetWidth;
                    ApplyGeometry(_persistentWidth, PersistentHeight, PersistentRadius, 0, 1.0);
                    InnerContent.Opacity = 0;
                    InnerContent.IsHitTestVisible = false;
                    FullPanel.Opacity = 0;
                    FullPanel.IsHitTestVisible = false;
                    PersistentLayer.Opacity = 1.0;
                    PersistentLayer.IsHitTestVisible = true;
                    _phase = ToastPhase.Persistent;
                    _phaseElapsed = 0;
                    _controlsShape = ToastShape.Compact;
                    // 常驻以后不用每 16ms 跑一次，30 帧足够歌词和波形看了
                    _frameTimer.Interval = TimeSpan.FromMilliseconds(33);
                }
                break;
            }

            case ToastPhase.Persistent:
            {
                // 换句歌词时宽度平滑跟过去，短句收窄，长句放宽
                if (Math.Abs(_persistentWidth - _persistentTargetWidth) > 0.5)
                {
                    _persistentWidth += (_persistentTargetWidth - _persistentWidth) * Math.Min(1.0, dt * 14.0);
                    ApplyGeometry(_persistentWidth, PersistentHeight, PersistentRadius, 0, 1.0);
                }
                break;
            }

            case ToastPhase.ToControls:
            {
                _phaseElapsed += dt;
                var t = Math.Clamp(_phaseElapsed / ExpandSeconds, 0.0, 1.0);
                var ease = EaseOutExpo(t);
                var full = _controlsShape == ToastShape.FullPanel;
                var targetHeight = full ? FullPanelHeight : ExpandedHeight;
                var targetRadius = full ? FullPanelRadius : ExpandedRadius;

                var w = Lerp(_animStartW, ExpandedWidth, ease);
                var h = Lerp(_animStartH, targetHeight, ease);
                var r = Lerp(_animStartR, targetRadius, ease);
                var y = Lerp(_animStartY, 0, ease);
                ApplyGeometry(w, h, r, y, 1.0);

                // 完整面板换整层，紧凑/信息形态只是把卡片露出来；都从各层当前透明度混过去
                MixLayers(info: full ? 0.0 : 1.0, pill: 0.0, panel: full ? 1.0 : 0.0, ring: 0.0,
                    EaseOutCubic(Math.Clamp((t - 0.10) / 0.90, 0.0, 1.0)));

                if (t >= 1.0)
                {
                    ApplyGeometry(ExpandedWidth, targetHeight, targetRadius, 0, 1.0);
                    PersistentLayer.Opacity = 0;
                    PersistentLayer.IsHitTestVisible = false;
                    ProgressRing.Opacity = 0;
                    InnerContent.IsHitTestVisible = !full;
                    FullPanel.IsHitTestVisible = full;
                    if (full) InnerContent.Opacity = 0;
                    else FullPanel.Opacity = 0;

                    _phaseElapsed = 0;

                    // 从完整面板收回卡片：走完这段就回 Drawing 接着画圈，不在 Controls 停着
                    if (_returnToDrawing)
                    {
                        _returnToDrawing = false;
                        ReturnToCard();
                        break;
                    }

                    if (_controlsShape == ToastShape.Compact) AnimateHoverMode(showControls: true);
                    else if (_controlsShape == ToastShape.Info) AnimateHoverMode(showControls: false);
                    _phase = ToastPhase.Controls;
                    // 鼠标只是路过的话，展开完就别赖着
                    if (!IsMouseOver && !_seekDragging) _leaveGrace = LeaveGraceSeconds;
                }
                break;
            }

            case ToastPhase.Controls:
            {
                // 移出岛体后缓一拍再收，免得从封面挪到按钮的途中误收；拖进度条期间锁住不收
                if (_leaveGrace > 0 && !_seekDragging)
                {
                    _leaveGrace -= dt;
                    if (_leaveGrace <= 0 && !IsMouseOver) CollapseControls();
                }
                break;
            }

            case ToastPhase.Collapsing:
            {
                _phaseElapsed += dt;
                var t = Math.Clamp(_phaseElapsed / CollapseSeconds, 0.0, 1.0);
                var ease = EaseInOutCubic(t);

                // 文字和描边先快速柔和淡出，再缩回小胶囊上收
                var fade = Math.Clamp(t * 2.4, 0.0, 1.0);
                MixLayers(info: 0.0, pill: 0.0, panel: 0.0, ring: 0.0, fade);

                var w = Lerp(_animStartW, CollapsedWidth, ease);
                var h = Lerp(_animStartH, CollapsedHeight, ease);
                var r = Lerp(_animStartR, CollapsedRadius, ease);
                var y = Lerp(_animStartY, _hiddenOffsetY, ease);
                var op = Math.Clamp(1.0 - Math.Max(0, (t - 0.35) / 0.65), 0.0, 1.0);
                ApplyGeometry(w, h, r, y, op);

                if (t >= 1.0)
                {
                    _phase = ToastPhase.Hidden;

                    // 换边/换屏的退场只是前半段，收到位就立刻在新边长回来，别让通知凭空消失
                    if (_relocatePending)
                    {
                        _relocatePending = false;
                        RevealAtNewAnchor();
                    }
                    else
                    {
                        ResetPanelState();
                        _frameTimer.Stop();
                        Hide();
                    }
                }
                break;
            }
        }
    }

    private void BeginCollapse()
    {
        if (_phase is ToastPhase.Collapsing or ToastPhase.Hidden) return;
        CaptureAnimStart();
        _phase = ToastPhase.Collapsing;
        _phaseElapsed = 0;
    }

    /// <summary>从通知或控制器缩回常驻歌词条。</summary>
    private void BeginToPersistent()
    {
        if (_phase is ToastPhase.ToPersistent or ToastPhase.Persistent) return;
        CaptureAnimStart();
        _phase = ToastPhase.ToPersistent;
        _phaseElapsed = 0;
        ProgressRing.Opacity = 0;
        ProgressRing.StrokeDashOffset = PerimeterDashUnits;
        RefreshPersistentLyric();
    }

    /// <summary>展开播控。紧凑形态就是卡片里换出按钮，完整形态岛体再长一截露出面板，走的是同一条通道。</summary>
    private void BeginToControls(ToastShape shape)
    {
        if (_phase is ToastPhase.ToControls or ToastPhase.Controls && _controlsShape == shape) return;

        _controlsShape = shape;
        _controlsReturn = _persistent ? ToastPhase.Persistent : ToastPhase.Drawing;
        if (_phase == ToastPhase.Drawing) _drawingElapsedBeforePanel = _phaseElapsed;

        // 主动展开就取消"缩完回卡片"那次排队，否则面板会被自己的收回半途吞掉
        // 并把卡片内"歌名↔播控"的淡入复位掉：紧凑播控是"展开播控按钮"模式的形态，不该残留进完整面板
        if (shape == ToastShape.FullPanel)
        {
            _returnToDrawing = false;
            ResetHoverCrossfade();
            ApplySeekStyle();
        }

        CaptureAnimStart();
        _phase = ToastPhase.ToControls;
        _phaseElapsed = 0;
        _leaveGrace = -1;
        ProgressRing.Opacity = 0;
        _frameTimer.Interval = TimeSpan.FromMilliseconds(16);
        if (shape == ToastShape.FullPanel) RefreshPanelProgress();
    }

    /// <summary>播控收起回它来的地方：常驻回歌词条，切歌卡片回 Drawing 接着走圈。</summary>
    private void CollapseControls()
    {
        if (!_persistent)
        {
            if (_controlsReturn != ToastPhase.Drawing)
            {
                BeginCollapse();
                return;
            }

            // 完整面板得先缩回卡片尺寸，缩完再由 ToControls 收尾时回 Drawing
            if (_controlsShape == ToastShape.FullPanel)
            {
                _returnToDrawing = true;
                BeginToControls(ToastShape.Compact);
                return;
            }

            ReturnToCard();
            return;
        }

        BeginToPersistent();
    }

    private void ReturnToCard()
    {
        _phase = ToastPhase.Drawing;
        _phaseElapsed = _drawingElapsedBeforePanel;
        FullPanel.Opacity = 0;
        FullPanel.IsHitTestVisible = false;
        InnerContent.Opacity = 1.0;
        InnerContent.IsHitTestVisible = true;
        AnimateHoverMode(showControls: false);
        ProgressRing.Opacity = 1.0;
        ProgressRing.StrokeDashOffset = PerimeterDashUnits *
            (1.0 - Math.Clamp(_phaseElapsed / _durationSeconds, 0.0, 1.0));
    }

    /// <summary>悬停满防抖后按当前模式展开该展开的形态。</summary>
    private void ExpandByMode()
    {
        switch (_hoverMode)
        {
            case TrackToastHoverMode.ShowControls:
                if (_phase == ToastPhase.Persistent) BeginToControls(ToastShape.Compact);
                else AnimateHoverMode(showControls: true);
                break;

            case TrackToastHoverMode.ShowInfo:
                // 卡片本来就在显示歌曲信息，悬停只是停住倒计时；常驻条才需要展开成信息卡
                if (_phase == ToastPhase.Persistent) BeginToControls(ToastShape.Info);
                break;

            case TrackToastHoverMode.ShowFullPanel:
                BeginToControls(ToastShape.FullPanel);
                break;
        }
    }

    /// <summary>常驻条上的当前歌词和翻译。换句才重排，滚动位置每帧按句内时间走。</summary>
    private void RefreshPersistentLyric()
    {
        if (_phase is not (ToastPhase.Persistent or ToastPhase.ToPersistent)) return;

        var frame = _readLyric?.Invoke() ?? default;
        var lyric = (frame.Text ?? string.Empty).Trim();
        // 纯音乐或者歌词插件没供词的时候，常驻条退回歌名，总比空着强
        if (lyric.Length == 0) lyric = _titleText;
        var translation = (frame.Translation ?? string.Empty).Trim();
        var romanization = (frame.Romanization ?? string.Empty).Trim();
        var subLine = _subLineMode switch
        {
            LyricSubLineMode.TranslationOnly => translation,
            LyricSubLineMode.RomanizationOnly => romanization,
            LyricSubLineMode.TrackInfo => string.IsNullOrWhiteSpace(_artistText) ? _titleText : $"{_titleText} · {_artistText}",
            LyricSubLineMode.ArtistOnly => string.IsNullOrWhiteSpace(_artistText) ? _titleText : _artistText,
            LyricSubLineMode.Off => string.Empty,
            _ => translation.Length > 0 ? translation : romanization
        };

        var lyricChanged = !string.Equals(lyric, _lyricText, StringComparison.Ordinal);
        var subChanged = !string.Equals(subLine, _translationText, StringComparison.Ordinal);

        if (lyricChanged || subChanged)
        {
            var hadLyric = _lyricText.Length > 0;
            _lyricText = lyric;
            _translationText = subLine;
            PersistLyric.Text = lyric;
            PersistTranslation.Text = subLine;
            PersistTranslationClip.Visibility = subLine.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            LayoutPersistentText();

            if (IsVisible)
            {
                var animateLyric = lyricChanged && hadLyric && lyric.Length > 0;
                var animateSub = subChanged && subLine.Length > 0;
                if (animateLyric || animateSub)
                {
                    var fx = LyricLineMotion.PickNext(ref _lastLineEffect);
                    if (animateLyric)
                        LyricLineMotion.Play(fx, PersistLyric, PersistLyricEnterOffset, PersistLyricEnterScale);
                    if (animateSub)
                        LyricLineMotion.Play(fx, PersistTranslation, PersistTranslationEnterOffset, PersistTranslationEnterScale);
                }
            }
        }

        if (_marqueeRange <= 0 && _subMarqueeRange <= 0)
        {
            PersistLyricSlide.X = 0;
            PersistTranslationSlide.X = 0;
            return;
        }

        // 跟着歌词的时间走：超宽的那一行才滚，短行稳稳停在左边；没给时长就不滚
        var progress = frame.Duration > 0.05 ? Math.Clamp(frame.Elapsed / frame.Duration, 0.0, 1.0) : 0.0;
        PersistLyricSlide.X = _marqueeRange > 0 ? -_marqueeRange * progress : 0;
        PersistTranslationSlide.X = _subMarqueeRange > 0 ? -_subMarqueeRange * progress : 0;
    }

    /// <summary>
    /// 胶囊宽度跟着歌词走，短句就窄，长句撑到上限再滚动。
    /// 固定开销：左 9 + 封面 24 + 两个 8 的间距 + 波形 23 + 右 12。
    /// </summary>
    private void LayoutPersistentText()
    {
        if (_lyricText.Length == 0) return;

        const double chrome = 84;
        var primaryWidth = MeasureText(PersistLyric);
        var subWidth = _translationText.Length > 0 ? MeasureText(PersistTranslation) : 0;
        var textWidth = Math.Max(primaryWidth, subWidth);

        // 多留 4px：布局取整和 ClearType 边缘会吃掉最后半个字
        _persistentTargetWidth = Math.Clamp(chrome + textWidth + 4, 200, ExpandedWidth);

        var available = _persistentTargetWidth - chrome - 4;
        _marqueeRange = LayoutLine(PersistLyricClip, PersistLyric, primaryWidth, available);
        _subMarqueeRange = subWidth > 0
            ? LayoutLine(PersistTranslationClip, PersistTranslation, subWidth, available)
            : 0;
    }

    private static double LayoutLine(Border clip, TextBlock text, double width, double available)
    {
        var overflow = width - available;
        if (overflow <= 2)
        {
            text.Margin = new Thickness(0);
            clip.OpacityMask = null;
            return 0;
        }

        // 需要滚动时两端各留 6px 缓冲配窄渐隐，保证首尾字清晰，滚动经过边界不硬切
        const double fadePad = 6;
        text.Margin = new Thickness(fadePad, 0, fadePad, 0);
        clip.OpacityMask = ScrollFadeMask;
        return overflow + fadePad * 2;
    }

    /// <summary>
    /// 让 TextBlock 自己量一遍。日文假名和中英文会走不同回退字体，
    /// 拿 FormattedText 手算会比实际窄几像素，最后一个字就被裁了。
    /// </summary>
    private double MeasureText(TextBlock block)
    {
        block.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return block.DesiredSize.Width > 0 ? block.DesiredSize.Width : 0;
    }

    /// <summary>
    /// 频谱原始值带着 AGC，大半时候挤在 0.6 以上，直接画出来每根都差不多长。
    /// 把 0.30~0.95 这段拉开，再乘上每根柱子的性格系数，看着才有起伏。
    /// </summary>
    private static double ShapeLevel(double raw, int index)
    {
        var normalized = Math.Clamp((raw - 0.30) / 0.65, 0.0, 1.0);
        var shaped = Math.Pow(normalized, 1.55) * BarCharacter[index % BarCharacter.Length];
        return Math.Clamp(shaped, 0.0, 1.0);
    }

    private void OnMouseEnter(object sender, MouseEventArgs e)
    {
        // 倒计时立刻停，不等防抖；展开要压满 HoverExpandSeconds 才做，免得扫过屏幕边缘就弹
        _hovered = true;
        _leaveGrace = -1;
        _hoverPending = true;
        _hoverExpandElapsed = 0;
    }

    private void OnMouseLeave(object sender, MouseEventArgs e)
    {
        _hovered = false;
        _lastTickUtc = DateTime.UtcNow;
        _hoverPending = false;

        // 拖进度条或右键菜单打开期间不能收，等结束再判
        if (_seekDragging || _contextMenuOpen) return;

        if (_phase is ToastPhase.Controls or ToastPhase.ToControls)
        {
            _leaveGrace = LeaveGraceSeconds;
            return;
        }

        if (_phase is ToastPhase.Persistent or ToastPhase.ToPersistent) return;

        // 卡片上的紧凑播控同样给一拍宽容，移回来就取消
        if (_hoverMode == TrackToastHoverMode.ShowControls) _leaveGrace = LeaveGraceSeconds;
    }

    /// <summary>悬停时丝滑把歌名/歌手淡出并切出播控器，移出后切回歌曲信息。</summary>
    private void AnimateHoverMode(bool showControls)
    {
        // 紧凑播控只属于"展开播控按钮"模式：别的模式下任何路径都不许把按钮淡进来
        if (showControls && _hoverMode != TrackToastHoverMode.ShowControls) return;

        var duration = TimeSpan.FromMilliseconds(180);
        ControlsPanel.IsHitTestVisible = showControls;

        TrackInfoPanel.BeginAnimation(OpacityProperty, new DoubleAnimation(showControls ? 0 : 1, duration) { EasingFunction = HoverEase });
        TrackInfoSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(showControls ? -6 : 0, duration) { EasingFunction = HoverEase });

        ControlsPanel.BeginAnimation(OpacityProperty, new DoubleAnimation(showControls ? 1 : 0, duration) { EasingFunction = HoverEase });
        ControlsSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(showControls ? 0 : 6, duration) { EasingFunction = HoverEase });
    }

    /// <summary>把卡片内"歌名↔播控"的交叉淡入硬复位到歌名，不走动画。切歌和进完整面板时用。</summary>
    private void ResetHoverCrossfade()
    {
        TrackInfoPanel.BeginAnimation(OpacityProperty, null);
        TrackInfoSlide.BeginAnimation(TranslateTransform.YProperty, null);
        ControlsPanel.BeginAnimation(OpacityProperty, null);
        ControlsSlide.BeginAnimation(TranslateTransform.YProperty, null);
        TrackInfoPanel.Opacity = 1;
        TrackInfoSlide.Y = 0;
        ControlsPanel.Opacity = 0;
        ControlsSlide.Y = 6;
        ControlsPanel.IsHitTestVisible = false;
    }

    private void OnPreviousClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _onPrevious?.Invoke();
    }

    private void OnPlayPauseClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _isPlaying = !_isPlaying;
        UpdatePlayPauseGlyph();
        _onPlayPause?.Invoke();
    }

    private void OnNextClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _onNext?.Invoke();
    }

    private void OnControlMouseUp(object sender, MouseButtonEventArgs e) => e.Handled = true;

    private void OnLeftClick(object sender, MouseButtonEventArgs e)
    {
        if (e.Handled) return;

        // 每次点击现读设置，改完设置不用等下一首歌
        var action = _clickAction;
        switch (action)
        {
            case TrackToastClickAction.OpenNowPlaying:
                _onOpenNowPlaying();
                break;
            case TrackToastClickAction.OpenPlayer:
                _onOpenPlayer?.Invoke();
                break;
        }

        // 常驻条和控制器上左键只负责动作，不收起
        if (_phase is ToastPhase.Persistent or ToastPhase.Controls) return;

        // 常驻模式下点了也只是缩回歌词条，别让它消失再重新弹一遍
        if (_persistent) BeginToPersistent();
        else BeginCollapse();
    }

    /// <summary>右键弹出歌词源切换与当前形态快捷动作；未接入歌词源时保持原直接切换行为。</summary>
    private void OnRightClick(object sender, MouseButtonEventArgs e)
    {
        if (e.Handled) return;

        if (_populateLyricSources is not null)
        {
            ShowPopupMenu();
            e.Handled = true;
            return;
        }

        switch (_phase)
        {
            case ToastPhase.Persistent:
                e.Handled = true;
                // 右键是手动展开，"不展开"模式下也给个入口，按紧凑形态开
                BeginToControls(ShapeForMode() ?? ToastShape.Compact);
                return;

            case ToastPhase.Controls:
                e.Handled = true;
                CollapseControls();
                return;

            case ToastPhase.Expanding:
            case ToastPhase.Settling:
            case ToastPhase.Drawing:
                if (_persistent)
                {
                    e.Handled = true;
                    BeginToPersistent();
                    return;
                }
                break;
        }

        BeginCollapse();
    }

    private void ShowPopupMenu()
    {
        if (_populateLyricSources is null) return;

        try { _activeContextMenu?.Close(); } catch { }
        _activeContextMenu = null;

        var items = new StackPanel();
        Window? menuWindow = null;

        void CloseMenu()
        {
            if (menuWindow is null) return;
            var closing = menuWindow;
            menuWindow = null;
            try { closing.Close(); } catch { }
        }

        void AddMenuRow(string glyph, string label, Action action, bool accentIcon = true)
        {
            var row = new Border
            {
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(12, 8, 16, 8),
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand
            };

            var content = new StackPanel { Orientation = Orientation.Horizontal };
            content.Children.Add(new TextBlock
            {
                Text = glyph,
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = 12,
                Width = 20,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = (Brush)Application.Current.FindResource(accentIcon ? "AccentBrush" : "MutedBrush")
            });
            content.Children.Add(new TextBlock
            {
                Text = label,
                FontSize = 13,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = (Brush)Application.Current.FindResource("TextBrush")
            });
            row.Child = content;

            row.MouseEnter += (_, _) => row.Background = (Brush)Application.Current.FindResource("HoverBrush");
            row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;
            row.MouseLeftButtonUp += (_, args) =>
            {
                args.Handled = true;
                CloseMenu();
                action();
            };
            items.Children.Add(row);
        }

        void AddMenuSeparator()
        {
            items.Children.Add(new Rectangle
            {
                Height = 1,
                Margin = new Thickness(8, 4, 8, 4),
                Fill = (Brush)Application.Current.FindResource("BorderBrush"),
                Opacity = 0.7
            });
        }

        var holder = new ContextMenu();
        _populateLyricSources(holder.Items);
        foreach (var raw in holder.Items)
        {
            if (raw is Separator)
            {
                AddMenuSeparator();
                continue;
            }

            if (raw is MenuItem mi)
            {
                var target = mi;
                var label = target.Header?.ToString() ?? string.Empty;
                var glyph = target.IsChecked ? "\uE73E" : label == "重新搜索歌词" ? "\uE72C" : string.Empty;
                AddMenuRow(glyph, label, () => target.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)));
            }
        }

        AddMenuSeparator();
        switch (_phase)
        {
            case ToastPhase.Persistent:
                AddMenuRow("\uE768", "展开播控", () => BeginToControls(ShapeForMode() ?? ToastShape.Compact), accentIcon: false);
                break;
            case ToastPhase.Controls:
                AddMenuRow("\uE70E", "收起面板", CollapseControls, accentIcon: false);
                break;
            default:
                AddMenuRow("\uE711", "收起通知", () =>
                {
                    if (_persistent) BeginToPersistent();
                    else BeginCollapse();
                }, accentIcon: false);
                break;
        }

        var card = new Border
        {
            MinWidth = 176,
            Margin = new Thickness(12),
            Padding = new Thickness(6),
            CornerRadius = new CornerRadius(12),
            Background = (Brush)Application.Current.FindResource("PanelBrush"),
            BorderBrush = (Brush)Application.Current.FindResource("BorderBrush"),
            BorderThickness = new Thickness(1),
            Effect = new DropShadowEffect
            {
                BlurRadius = 18,
                ShadowDepth = 4,
                Opacity = 0.32,
                Color = Colors.Black
            },
            Child = items
        };

        menuWindow = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            Topmost = true,
            SizeToContent = SizeToContent.WidthAndHeight,
            FontFamily = (FontFamily)Application.Current.FindResource("UiFont"),
            Content = card
        };

        _contextMenuOpen = true;
        _leaveGrace = -1;
        _activeContextMenu = menuWindow;

        menuWindow.Deactivated += (_, _) => CloseMenu();
        menuWindow.KeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape) CloseMenu();
        };
        menuWindow.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeContextMenu, menuWindow))
                _activeContextMenu = null;
            _contextMenuOpen = false;
            if (!IsMouseOver && _phase is ToastPhase.Controls or ToastPhase.ToControls)
                _leaveGrace = LeaveGraceSeconds;
        };
        menuWindow.Loaded += (_, _) =>
        {
            if (GetCursorPos(out var pt))
            {
                var dpi = VisualTreeHelper.GetDpi(menuWindow);
                var x = pt.X / dpi.DpiScaleX;
                var y = pt.Y / dpi.DpiScaleY;
                var area = SystemParameters.WorkArea;
                var w = menuWindow.ActualWidth;
                var h = menuWindow.ActualHeight;
                var left = x + w <= area.Right ? x - 8 : x - w + 8;
                var top = y + h <= area.Bottom ? y - 6 : y - h + 6;
                menuWindow.Left = Math.Clamp(left, area.Left, Math.Max(area.Left, area.Right - w));
                menuWindow.Top = Math.Clamp(top, area.Top, Math.Max(area.Top, area.Bottom - h));
            }

            var hwnd = new WindowInteropHelper(menuWindow).Handle;
            if (hwnd != IntPtr.Zero) SetForegroundWindow(hwnd);
            menuWindow.Activate();
        };

        menuWindow.Show();
    }

    /// <summary>面板上的播放器图标：固定唤起播放器，不参与"点击通知"那个设置。</summary>
    private void OnLogoClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _onOpenPlayer?.Invoke();
    }

    private void OnSeekDown(object sender, MouseButtonEventArgs e)
    {
        if (!_canSeek) return;

        _seekDragging = true;
        // 播放器没报后退能力（QQ 音乐三项全 false）时，往左拖就夹在按下那一刻的位置上
        _seekFloorFraction = _canSeekBackward ? 0 : _lastPreviewFraction;
        PanelSeekHit.CaptureMouse();
        ApplySeekPreview(FractionAt(e.GetPosition(PanelSeekHit).X));
        e.Handled = true;
    }

    private void OnSeekMove(object sender, MouseEventArgs e)
    {
        if (!_seekDragging) return;
        ApplySeekPreview(FractionAt(e.GetPosition(PanelSeekHit).X));
    }

    private void OnSeekUp(object sender, MouseButtonEventArgs e)
    {
        if (!_seekDragging) return;
        EndSeek(commit: true);
        e.Handled = true;
    }

    private void OnSeekLost(object sender, MouseEventArgs e)
    {
        if (!_seekDragging) return;
        EndSeek(commit: true);
    }

    /// <summary>松手：本地预览提交一次，再按指针此刻在不在岛体里决定要不要收。</summary>
    private void EndSeek(bool commit)
    {
        _seekDragging = false;
        if (PanelSeekHit.IsMouseCaptured) PanelSeekHit.ReleaseMouseCapture();
        if (commit && _canSeek) _onSeek?.Invoke(_lastPreviewFraction * _seekDurationSeconds);

        _leaveGrace = IsMouseOver ? -1 : LeaveGraceSeconds;
    }

    private double FractionAt(double x) => Math.Clamp(
        PanelSeekHit.ActualWidth > 0 ? x / PanelSeekHit.ActualWidth : 0,
        _seekDragging ? _seekFloorFraction : 0.0, 1.0);

    /// <summary>拖动期间本地画进度，松手才发一次跳转请求。</summary>
    private void ApplySeekPreview(double fraction)
    {
        _lastPreviewFraction = Math.Clamp(fraction, 0.0, 1.0);
        var width = PanelSeekHit.ActualWidth;
        PanelSeekFill.Width = width * _lastPreviewFraction;
        PanelSeekThumb.Margin = new Thickness(width * _lastPreviewFraction - 5, 0, 0, 0);
        PanelPosition.Text = FormatClock(_lastPreviewFraction * _seekDurationSeconds);
    }

    /// <summary>按设置切换进度条画法：细条带滑块，或者播过的部分起伏成波浪线。</summary>
    private void ApplySeekStyle()
    {
        var wave = _seekStyle == TrackToastSeekStyle.Wave;
        PanelSeekBar.Visibility = wave ? Visibility.Collapsed : Visibility.Visible;
        PanelSeekWave.Visibility = wave ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// 波浪线照媒体卡片那套画：点集只铺在播过的宽度上，头尾 10px 内幅度渐变到 0 融进直线，
    /// 相位随播放推进所以波浪会跑，暂停时振幅平滑归零变成直线。
    /// </summary>
    private void UpdateWave(double dt)
    {
        var width = PanelSeekHit.ActualWidth;
        if (width < 40) return;

        var playedWidth = width * _lastPreviewFraction;
        // 已播那段由波浪线表示，直线底从圆点处才开始，否则波浪下面会压着一条横线
        PanelSeekRest.Margin = new Thickness(playedWidth, 0, 0, 0);
        PanelWaveDot.Margin = new Thickness(Math.Clamp(playedWidth - 4, 0, width - 8), 0, 0, 0);
        if (playedWidth < 1)
        {
            PanelWaveLine.Visibility = Visibility.Collapsed;
            return;
        }

        PanelWaveLine.Visibility = Visibility.Visible;

        var target = _isPlaying ? WaveAmplitude : 0.0;
        _waveAmplitude += (target - _waveAmplitude) * Math.Min(1, dt * 8);
        if (_isPlaying) _wavePhase += 2 * Math.PI * WaveCyclesPerSecond * dt;

        var midY = WaveHeight / 2;
        for (var index = 0; index < WavePointCount; index++)
        {
            var x = index / (double)(WavePointCount - 1) * playedWidth;
            var headFade = Math.Clamp((playedWidth - x) / WaveHeadTaper, 0.0, 1.0);
            var tailFade = Math.Clamp(x / WaveHeadTaper, 0.0, 1.0);
            _wavePoints[index] = new Point(x, midY +
                Math.Sin(x / WaveLength * 2 * Math.PI - _wavePhase) * _waveAmplitude * headFade * tailFade);
        }
    }

    /// <summary>进度只在完整面板展开时刷，收起或隐藏就不碰。</summary>
    private void RefreshPanelProgress()
    {
        if (_seekDragging || _progress is not { IsVisible: true }) return;

        // 拖动的换算时长也跟实时值走，快照里那个可能是 0
        _seekDurationSeconds = _progress.DurationSeconds;
        _lastPreviewFraction = Math.Clamp(_progress.Fraction, 0.0, 1.0);
        ApplySeekPreview(_lastPreviewFraction);
        // 时间戳用实时进度对象给的文本，别拿快照时长反算：播放器晚报时长时快照里还是 0，
        // 会出现波浪已经走到 14%、左边仍然写 0:00 的怪事
        PanelPosition.Text = _progress.PositionText;
        PanelDuration.Text = _progress.DurationText;
    }

    private static string FormatClock(double seconds)
    {
        var span = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return span.TotalHours >= 1
            ? $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}"
            : $"{(int)span.TotalMinutes}:{span.Seconds:00}";
    }

    protected override void OnClosed(EventArgs e)
    {
        _frameTimer.Stop();
        _hwndSource?.RemoveHook(OnWndProc);
        _hwndSource = null;
        base.OnClosed(e);
    }

    private static double Lerp(double from, double to, double t) => from + (to - from) * t;
    private static double EaseOutExpo(double t) => t >= 1.0 ? 1.0 : 1.0 - Math.Pow(2.0, -8.0 * t);
    private static double EaseOutCubic(double t) => 1.0 - Math.Pow(1.0 - t, 3.0);
    private static double EaseInOutCubic(double t) => t < 0.5 ? 4 * t * t * t : 1 - Math.Pow(-2 * t + 2, 3) / 2;

    private static Color BrightenColor(Color c) => Color.FromRgb(
        (byte)Math.Min(255, c.R + 48),
        (byte)Math.Min(255, c.G + 48),
        (byte)Math.Min(255, c.B + 48));

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint lpPoint);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }
}
