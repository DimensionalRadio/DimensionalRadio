using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Wallpaper;

namespace DimensionalRadio.App.Views;

/// <summary>基于内置 libmpv 的视频预览弹窗（支持本地文件、直链及异步解析流秒开）。</summary>
public partial class VideoPreviewWindow : Window
{
    private const uint WdaMonitor = 0x00000001;
    private const uint WdaExcludeFromCapture = 0x00000011;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint dwAffinity);

    private readonly MpvPreviewPlayer _player;
    private readonly PreviewHealthMonitor _health;
    private readonly DispatcherTimer _timer;
    private readonly CancellationTokenSource _resolveCts = new();
    private readonly Func<CancellationToken, Task<(string Url, string? Cookie)?>>? _streamResolver;

    private string _videoPath;
    private string? _cookie;
    private bool _seeking;
    private bool _ready;
    private bool _attached;
    private bool _playbackStarted;
    private bool _closed;
    private bool _captureProtectionApplied;

    public VideoPreviewWindow(string videoPath, string? qualityLabel, RadioRuntime runtime,
        string? title = null, bool loop = false, string? cookie = null)
        : this(videoPath, qualityLabel, runtime, title, loop, cookie, streamResolver: null)
    {
    }

    /// <summary>异步解析模式：窗口秒开并展示加载提示，后台拿到直链后自动开播，关窗即取消。</summary>
    public VideoPreviewWindow(
        Func<CancellationToken, Task<(string Url, string? Cookie)?>> streamResolver,
        string? qualityLabel,
        RadioRuntime runtime,
        string title,
        bool loop = false)
        : this(string.Empty, qualityLabel, runtime, title, loop, cookie: null, streamResolver)
    {
    }

    private VideoPreviewWindow(
        string videoPath,
        string? qualityLabel,
        RadioRuntime runtime,
        string? title,
        bool loop,
        string? cookie,
        Func<CancellationToken, Task<(string Url, string? Cookie)?>>? streamResolver)
    {
        _videoPath = videoPath;
        _cookie = cookie;
        _streamResolver = streamResolver;
        _health = new PreviewHealthMonitor(streamResolver is not null || IsNetworkUrl(videoPath));
        InitializeComponent();

        if (DrVidPackager.IsDrVidFile(_videoPath))
            SourceInitialized += OnDrVidSourceInitialized;

        var displayTitle = string.IsNullOrWhiteSpace(title) ? Path.GetFileName(videoPath) : title;
        TitleText.Text = displayTitle;
        TitleText.ToolTip = displayTitle;
        if (!string.IsNullOrWhiteSpace(qualityLabel))
        {
            QualityText.Text = qualityLabel;
            QualityBadge.Visibility = Visibility.Visible;
        }

        var settings = runtime.Settings;
        var quality = MpvQualityOptions.FromSettings(settings);
        _player = new MpvPreviewPlayer(
            MpvLibrary.ResolvePath(),
            settings.PreviewVolume,
            settings.PreviewMuted,
            speed: 1,
            quality: quality,
            loop: loop,
            cookie: cookie);

        VolumeSlider.Value = settings.PreviewVolume;
        UpdateMuteIcon(settings.PreviewMuted);
        _ready = true;

        if (_streamResolver is not null)
        {
            OverlayHint.Text = "正在解析播放地址…";
            Loaded += async (_, _) => await ResolveStreamAsync();
        }

        PlayerHost.HandleCreated += handle =>
        {
            if (!_player.Attach(handle))
            {
                OverlayHint.Text = "视频引擎启动失败";
                return;
            }

            _attached = true;
            TryStartPlayback();
        };

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _timer.Tick += (_, _) => UpdateProgress();
        _timer.Start();
    }

    private async Task ResolveStreamAsync()
    {
        if (_streamResolver is null || _closed) return;
        try
        {
            var resolved = await _streamResolver(_resolveCts.Token);
            if (_closed || _resolveCts.IsCancellationRequested) return;
            if (resolved is null || string.IsNullOrWhiteSpace(resolved.Value.Url))
            {
                OverlayHint.Text = "未能获取播放地址";
                return;
            }

            _videoPath = resolved.Value.Url;
            _cookie = resolved.Value.Cookie;
            _health.Reset(isNetworkStream: IsNetworkUrl(_videoPath));
            TryStartPlayback();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!_closed)
                OverlayHint.Text = $"解析失败：{ex.Message}";
        }
    }

    private void TryStartPlayback()
    {
        if (_closed || !_attached || _playbackStarted || string.IsNullOrWhiteSpace(_videoPath)) return;
        if (DrVidPackager.IsDrVidFile(_videoPath))
            EnableDrVidCaptureProtection();
        if (!_player.Play(_videoPath, _cookie))
        {
            OverlayHint.Text = "无法播放该视频";
            return;
        }

        _playbackStarted = true;
        OverlayHint.Text = string.Empty;
        SetPlayingIcon(true);
    }

    private static bool IsNetworkUrl(string path) =>
        path.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    private void CloseClicked(object sender, RoutedEventArgs e) => Close();

    private void PlayPauseClicked(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_videoPath)) return;
        if (_player.Ended)
        {
            _player.Play(_videoPath, _cookie);
            SetPlayingIcon(true);
            SeekSlider.Value = 0;
            return;
        }

        var paused = !_player.IsPaused;
        _player.SetPaused(paused);
        SetPlayingIcon(!paused);
    }

    private void RewindClicked(object sender, RoutedEventArgs e)
    {
        _health.NotifySeek();
        _player.SeekRelative(-5);
    }

    private void ForwardClicked(object sender, RoutedEventArgs e)
    {
        _health.NotifySeek();
        _player.SeekRelative(5);
    }

    private void MuteClicked(object sender, RoutedEventArgs e)
    {
        var muted = !_player.Muted;
        _player.Muted = muted;
        UpdateMuteIcon(muted);
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_ready) return;
        _player.Volume = e.NewValue;
        if (e.NewValue > 0 && _player.Muted)
        {
            _player.Muted = false;
            UpdateMuteIcon(false);
        }
    }

    private void OnSeekStart(object sender, MouseButtonEventArgs e) => _seeking = true;

    private void OnSeekEnd(object sender, MouseButtonEventArgs e)
    {
        _seeking = false;
        _health.NotifySeek();
        _player.SeekAbsolute(SeekSlider.Value);
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Space:
                e.Handled = true;
                PlayPauseClicked(this, new RoutedEventArgs());
                break;
            case Key.Left:
                e.Handled = true;
                _health.NotifySeek();
                _player.SeekRelative(-5);
                break;
            case Key.Right:
                e.Handled = true;
                _health.NotifySeek();
                _player.SeekRelative(5);
                break;
            case Key.Escape:
                e.Handled = true;
                Close();
                break;
        }
    }

    private void UpdateProgress()
    {
        _player.Pump();
        if (!_playbackStarted) return;

        if (_player.Ended)
        {
            SetPlayingIcon(false);
            SeekSlider.Value = SeekSlider.Maximum;
            return;
        }

        var duration = _player.Duration;
        var position = _player.Position ?? 0;

        if (!_seeking && duration is > 0)
        {
            SeekSlider.Maximum = duration.Value;
            SeekSlider.Value = Math.Clamp(position, 0, duration.Value);
        }

        TimeText.Text = $"{FormatTime(position)} / {FormatTime(duration ?? 0)}";
        UpdateHealthHint();
    }

    private void UpdateHealthHint()
    {
        var message = _health.Sample(_player);
        if (message is not null)
        {
            HealthText.Text = message;
            HealthText.ToolTip = message;
            HealthBadge.Visibility = Visibility.Visible;
            return;
        }

        if (HealthBadge.Visibility == Visibility.Visible)
        {
            HealthBadge.Visibility = Visibility.Collapsed;
            HealthText.Text = string.Empty;
            HealthText.ToolTip = null;
        }
    }

    private void SetPlayingIcon(bool playing) => PlayPauseIcon.Text = playing ? "\uE769" : "\uE768";

    private void UpdateMuteIcon(bool muted) => MuteIcon.Text = muted ? "\uE74F" : "\uE767";

    private static string FormatTime(double seconds)
    {
        var total = Math.Max(0, (int)Math.Floor(seconds));
        return $"{total / 60:00}:{total % 60:00}";
    }

    private void OnDrVidSourceInitialized(object? sender, EventArgs e) => EnableDrVidCaptureProtection();

    private void EnableDrVidCaptureProtection()
    {
        if (_captureProtectionApplied) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        _captureProtectionApplied = true;

        // 优先使用 WDA_EXCLUDEFROMCAPTURE（截屏/录屏里完全隐藏），旧版系统失败则回退 WDA_MONITOR（显示纯黑）。
        if (SetWindowDisplayAffinity(hwnd, WdaExcludeFromCapture))
        {
            RadioLog.Info("特供视频预览已启用防截屏录屏保护（EXCLUDEFROMCAPTURE）");
            return;
        }

        if (SetWindowDisplayAffinity(hwnd, WdaMonitor))
        {
            RadioLog.Info("特供视频预览已启用防截屏录屏保护（MONITOR）");
            return;
        }

        RadioLog.Warn($"特供视频预览设置防截屏录屏失败，Win32 错误码：{Marshal.GetLastWin32Error()}");
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        _closed = true;
        try { _resolveCts.Cancel(); } catch { }
        _timer.Stop();
        _player.Stop();
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _resolveCts.Dispose();
        _player.Dispose();
        base.OnClosed(e);
    }
}
