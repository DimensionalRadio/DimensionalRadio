using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Show;
using DimensionalRadio.Core.Wallpaper;
using DimensionalRadio.Plugins;
using DimensionalRadio.Plugins.Shared;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 演出舞台的独立 WPF 源窗口。舞台始终在单独的 STA 线程上排版和动画，
/// 主线程只负责把最新状态推过去，不再被整屏重绘拖住歌词和播放器。
/// </summary>
internal sealed class ShowStageSource : IDisposable
{
    private Thread? _thread;
    private volatile Dispatcher? _dispatcher;
    private volatile bool _disposed;
    private StageSnapshot? _snapshot;
    private Window? _window;
    private IntPtr _handle;
    private Exception? _error;
    private readonly ViewModels.ShowViewModel _viewModel;

    public ShowStageSource(ViewModels.ShowViewModel viewModel)
    {
        _viewModel = viewModel;
    }

    public IntPtr Handle => _handle;
    public Exception? Error => _error;

    public event Action<IntPtr>? Ready;

    public bool Start(MonitorBounds monitor)
    {
        if (_thread is not null) return true;

        _thread = new Thread(() => Run(monitor))
        {
            IsBackground = true,
            Name = "次元电台演出源",
            Priority = ThreadPriority.BelowNormal
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        return true;
    }

    public void Push(StageSceneFrame frame)
    {
        var dispatcher = _dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted) return;

        dispatcher.BeginInvoke(() => _snapshot?.Apply(frame), DispatcherPriority.Input);
    }

    /// <summary>鼓点包络单独推。整帧 Push 跟着属性变化走，追不上节拍。</summary>
    public void PushBeat(double pulse)
    {
        var dispatcher = _dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted) return;

        dispatcher.BeginInvoke(() =>
        {
            if (_snapshot is null) return;
            _snapshot.BeatPulse = pulse;

            // 警戒线在舞台线程上本地维护脉冲包络，这里保证专属线程每拍都能喂到新鲜脉冲，
            // 即使主线程正忙、VM 里的衰减暂时停住也不会断拍
            if (_snapshot.Layout == StageLayout.Crime) _snapshot.NotifyBeatTick();
        }, DispatcherPriority.Input);
    }

    /// <summary>整份换掉频谱数组。舞台线程只读当前引用，不原地改，免得读到半份数据。</summary>
    public void PushSpectrum(float[] levels)
    {
        var dispatcher = _dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted) return;

        var copy = levels.ToArray();
        dispatcher.BeginInvoke(() =>
        {
            if (_snapshot is not null) _snapshot.Spectrum = copy;
        }, DispatcherPriority.Input);
    }

    public void Show()
    {
        Dispatch(() => _window?.Show());
    }

    public void Hide()
    {
        Dispatch(() => _window?.Hide());
    }

    public void SetMonitor(MonitorBounds monitor)
    {
        Dispatch(() =>
        {
            if (_window is null) return;
            ApplyMonitorBounds(_window, monitor);
        });
    }

    private static void ApplyMonitorBounds(Window window, MonitorBounds monitor)
    {
        var dpi = VisualTreeHelper.GetDpi(window);
        var sx = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        var sy = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;
        window.Left = monitor.Left / sx;
        window.Top = monitor.Top / sy;
        window.Width = monitor.Width / sx;
        window.Height = monitor.Height / sy;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        var dispatcher = _dispatcher;
        var window = _window;
        if (dispatcher is not null && !dispatcher.HasShutdownStarted)
        {
            // 关窗只是异步通知舞台线程，别让主线程在这里等一个正在渲染的 Dispatcher。
            try
            {
                dispatcher.BeginInvoke(() =>
                {
                    window?.Close();
                    dispatcher.InvokeShutdown();
                }, DispatcherPriority.Send);
            }
            catch (InvalidOperationException)
            {
                // Dispatcher 已经开始关停了，Run 的 finally 会收尾。
            }
        }

        _thread = null;
        _dispatcher = null;
        _snapshot = null;
        _window = null;
        _handle = IntPtr.Zero;
    }

    private void Run(MonitorBounds monitor)
    {
        try
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            _dispatcher = dispatcher;
            if (_disposed) return;

            RadioLog.Info($"演出源线程：{Environment.CurrentManagedThreadId}");
            _snapshot = new StageSnapshot { PanelFactory = _viewModel.CreateShowPanel };
            var view = new ShowStageView
            {
                PanelSource = _viewModel,
                DataContext = _snapshot,
                IsHitTestVisible = false
            };

            _window = new Window
            {
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = Brushes.Transparent,
                ShowInTaskbar = false,
                ShowActivated = false,
                ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = monitor.Left,
                Top = monitor.Top,
                Width = monitor.Width,
                Height = monitor.Height,
                Content = new Viewbox
                {
                    Stretch = Stretch.UniformToFill,
                    Child = view
                }
            };

            // Dispose 可能在窗口构造期间插进来：已经作废就别再显示这个源窗口。
            if (_disposed) return;

            _window.Show();
            ApplyMonitorBounds(_window, monitor);
            _handle = new WindowInteropHelper(_window).Handle;

            var extendedStyle = GetWindowLongPtr(_handle, -20).ToInt64();
            // WS_EX_TOOLWINDOW (0x80) | WS_EX_TRANSPARENT (0x20) | WS_EX_NOACTIVATE (0x08000000)
            SetWindowLongPtr(_handle, -20,
                (IntPtr)(extendedStyle | 0x00000080L | 0x00000020L | 0x08000000L));

            var cloaked = 1;
            DwmSetWindowAttribute(_handle, 13, ref cloaked, sizeof(int));

            Ready?.Invoke(_handle);
            Dispatcher.Run();
        }
        catch (Exception exception)
        {
            _error = exception;
            RadioLog.Error("演出源线程异常退出", exception);
        }
        finally
        {
            _window?.Close();
            _window = null;
            _snapshot = null;
            _dispatcher = null;
        }
    }

    private void Dispatch(Action action)
    {
        var dispatcher = _dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted) return;
        dispatcher.BeginInvoke(action, DispatcherPriority.Background);
    }

    private static IntPtr GetWindowLongPtr(IntPtr hwnd, int index) =>
        IntPtr.Size == 8 ? GetWindowLongPtr64(hwnd, index) : new IntPtr(GetWindowLong32(hwnd, index));

    private static void SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value)
    {
        if (IntPtr.Size == 8) SetWindowLongPtr64(hwnd, index, value);
        else SetWindowLong32(hwnd, index, value.ToInt32());
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hwnd, int index);

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong32(IntPtr hwnd, int index);

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hwnd, int index, IntPtr value);

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong32(IntPtr hwnd, int index, int value);

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}

/// <summary>主线程推给舞台线程的一帧状态，只带值，不带任何 WPF 对象。</summary>
internal sealed class StageSceneFrame
{
    public string ShowName { get; init; } = "星轨";
    public string ShowEnglishName { get; init; } = "STAR TRAIL";
    public string PlaybackStateText { get; init; } = "READY";
    public double StageOpacity { get; init; } = 1;
    public double BackgroundOpacity { get; init; } = 1;
    public double ContentScale { get; init; } = 1;
    public bool IsGlassBackdrop { get; init; }
    public bool IsArtworkBackdrop { get; init; }
    public bool IsBackdropVisible { get; init; }
    public bool IsCoverVisible { get; init; }
    public bool IsLyricVisible { get; init; }
    public bool IsTranslationVisible { get; init; }
    public bool IsRomanizationVisible { get; init; }
    public bool IsProgressVisible { get; init; }
    public bool ShowStageHeader { get; init; } = true;
    public bool IsPlaying { get; init; }
    public bool IsVinyl { get; init; }
    public StageLayout Layout { get; init; }
    public ShowScene? Scene { get; init; }
    public string SpectrumStyle { get; init; } = SpectrumStyleCatalog.DefaultShowStyleName;
    public bool BlockDesktop { get; init; }
    public bool HideBackdrop { get; init; }
    public double BeatPulse { get; init; }
    public bool ShowLyrics { get; init; } = true;
    public LyricsPanelFrame? LyricsPanel { get; init; }
    public GridLength CoverColumnWidth { get; init; } = new(0);
    public ImageSource? Cover { get; init; }
    public string? CoverAccentHex { get; init; }
    public string VinylColor { get; init; } = ShowVinylColors.Default;
    public string Title { get; init; } = "次元电台";
    /// <summary>特效匹配用的歌名：播放器标题 + 原名还原结果，舞台显示仍用 Title。</summary>
    public string EffectTitle { get; init; } = "次元电台";
    public string Artist { get; init; } = "等待音乐开始";
    public string Album { get; init; } = string.Empty;
    public string SourceName { get; init; } = string.Empty;
    public string LyricText { get; init; } = string.Empty;
    public string LyricTranslation { get; init; } = string.Empty;
    public string LyricRomanization { get; init; } = string.Empty;
    public double ProgressFraction { get; init; }
    public string ProgressPosition { get; init; } = "0:00";
    public string ProgressDuration { get; init; } = "0:00";
    public string ProgressRemaining { get; init; } = "0:00";
}

internal sealed partial class StageSnapshot : ObservableObject
{
    [ObservableProperty] private string _showName = "星轨";
    [ObservableProperty] private string _showEnglishName = "STAR TRAIL";
    [ObservableProperty] private string _playbackStateText = "READY";
    [ObservableProperty] private double _stageOpacity = 1;
    [ObservableProperty] private double _backgroundOpacity = 1;
    [ObservableProperty] private double _contentScale = 1;
    [ObservableProperty] private bool _isGlassBackdrop;
    [ObservableProperty] private bool _isArtworkBackdrop;
    [ObservableProperty] private bool _isBackdropVisible;
    [ObservableProperty] private bool _isCoverVisible;
    [ObservableProperty] private bool _isLyricVisible;
    [ObservableProperty] private bool _isTranslationVisible;
    [ObservableProperty] private bool _isRomanizationVisible;
    [ObservableProperty] private bool _isProgressVisible;
    [ObservableProperty] private bool _showStageHeader = true;
    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private bool _isVinyl;
    [ObservableProperty] private StageLayout _layout;
    [ObservableProperty] private ShowScene? _scene;
    [ObservableProperty] private string _spectrumStyle = SpectrumStyleCatalog.DefaultShowStyleName;
    [ObservableProperty] private bool _blockDesktop;
    [ObservableProperty] private bool _backdropLayerVisible = true;
    [ObservableProperty] private double _beatPulse;
    [ObservableProperty] private bool _isVinylSpectrumVisible;
    [ObservableProperty] private bool _showLyrics = true;
    [ObservableProperty] private LyricsPanelFrame? _lyricsPanel;
    [ObservableProperty] private GridLength _coverColumnWidth = new(0);
    [ObservableProperty] private ImageSource? _cover;
    [ObservableProperty] private string? _coverAccentHex;
    [ObservableProperty] private string _vinylColor = ShowVinylColors.Default;
    [ObservableProperty] private string _title = "次元电台";
    [ObservableProperty] private string _effectTitle = "次元电台";
    [ObservableProperty] private string _artist = "等待音乐开始";
    [ObservableProperty] private string _album = string.Empty;
    [ObservableProperty] private string _sourceName = string.Empty;
    [ObservableProperty] private string _lyricText = string.Empty;
    [ObservableProperty] private string _lyricTranslation = string.Empty;
    [ObservableProperty] private string _lyricRomanization = string.Empty;

    public StageProgress Progress { get; } = new();

    /// <summary>十六段频谱，宿主每帧整份换掉并通知订阅者（警戒线等版式用它做连续能量驱动）。</summary>
    [ObservableProperty] private float[] _spectrum = new float[16];
    public Func<string, IShowPanel?>? PanelFactory { get; init; }

    /// <summary>强制通知一次 BeatPulse 变化，用于专属推送线程给警戒线喂新鲜节拍（值没变也会通知）。</summary>
    public void NotifyBeatTick() => OnPropertyChanged(nameof(BeatPulse));

    public void Apply(StageSceneFrame frame)
    {
        ShowName = frame.ShowName;
        ShowEnglishName = frame.ShowEnglishName;
        PlaybackStateText = frame.PlaybackStateText;
        StageOpacity = frame.StageOpacity;
        BackgroundOpacity = frame.BackgroundOpacity;
        ContentScale = frame.ContentScale;
        IsGlassBackdrop = frame.IsGlassBackdrop;
        IsArtworkBackdrop = frame.IsArtworkBackdrop;
        IsBackdropVisible = frame.IsBackdropVisible;
        IsCoverVisible = frame.IsCoverVisible;
        IsLyricVisible = frame.IsLyricVisible;
        IsTranslationVisible = frame.IsTranslationVisible;
        IsRomanizationVisible = frame.IsRomanizationVisible;
        IsProgressVisible = frame.IsProgressVisible;
        ShowStageHeader = frame.ShowStageHeader;
        IsPlaying = frame.IsPlaying;
        IsVinyl = frame.IsVinyl;
        Layout = frame.Layout;
        Scene = frame.Scene;
        SpectrumStyle = frame.SpectrumStyle;
        BlockDesktop = frame.BlockDesktop;
        BackdropLayerVisible = !frame.HideBackdrop;
        BeatPulse = frame.BeatPulse;
        IsVinylSpectrumVisible = frame.IsVinyl && frame.IsProgressVisible;
        ShowLyrics = frame.ShowLyrics;
        LyricsPanel = frame.LyricsPanel;
        CoverColumnWidth = frame.CoverColumnWidth;
        Cover = frame.Cover;
        CoverAccentHex = frame.CoverAccentHex;
        VinylColor = frame.VinylColor;
        Title = frame.Title;
        EffectTitle = frame.EffectTitle;
        Artist = frame.Artist;
        Album = frame.Album;
        SourceName = frame.SourceName;
        LyricText = frame.LyricText;
        LyricTranslation = frame.LyricTranslation;
        LyricRomanization = frame.LyricRomanization;
        Progress.Fraction = frame.ProgressFraction;
        Progress.PositionText = frame.ProgressPosition;
        Progress.DurationText = frame.ProgressDuration;
        Progress.RemainingText = frame.ProgressRemaining;
    }
}

internal sealed partial class StageProgress : ObservableObject
{
    [ObservableProperty] private double _fraction;
    [ObservableProperty] private string _positionText = "0:00";
    [ObservableProperty] private string _durationText = "0:00";
    [ObservableProperty] private string _remainingText = "0:00";
}
