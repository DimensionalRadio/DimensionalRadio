using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DimensionalRadio.App.Views;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Models;
using DimensionalRadio.Core.Storage;
using DimensionalRadio.Core.Themes;

namespace DimensionalRadio.App.ViewModels;

public sealed partial class NavEntry(string key, string label, string glyph, ObservableObject page) : ObservableObject
{
    public string Key { get; } = key;
    public string Label { get; } = label;
    public string Glyph { get; } = glyph;
    public ObservableObject Page { get; } = page;

    /// <summary>样式包提供的自定义导航图标；为空时回退默认字体图标。</summary>
    [ObservableProperty] private ImageSource? _customIcon;

    public bool HasCustomIcon => CustomIcon is not null;
    public bool ShowGlyph => CustomIcon is null;

    partial void OnCustomIconChanged(ImageSource? value)
    {
        OnPropertyChanged(nameof(HasCustomIcon));
        OnPropertyChanged(nameof(ShowGlyph));
    }
}

/// <summary>
/// 主窗口的壳：导航、底部状态条，以及把运行时状态分发给各页面。
/// 状态只订阅一次、只分发一次，页面不各自去库里捞。
/// </summary>
public partial class MainViewModel : ObservableObject
{
    private readonly RadioRuntime _runtime;
    private readonly PluginHost _plugins;
    private readonly DispatcherTimer _progressTimer;
    private byte[]? _lastArtworkBytes;
    private bool _lastCoverEnhanced;

    // 播放状态就这两种颜色，画刷冻上复用，别每一拍都 new 一个。
    private static readonly Brush PlayingBrush = Frozen(Color.FromRgb(0x7B, 0xC4, 0x9A));
    private static readonly Brush PausedBrush = Frozen(Color.FromRgb(0x92, 0x95, 0xA3));
    private WallpaperConsoleWindow? _wallpaperConsole;
    private DesktopLyricsWindow? _desktopLyrics;
    private TaskbarControllerWindow? _taskbarController;
    private readonly Dictionary<int, TrackToastWindow> _trackToasts = new();
    private NoticeToastWindow? _noticeToast;
    private readonly LyricsBoard _lyricsBoard;
    private bool _webLyricsActive;
    private bool _pickingWebFile;
    private long _lastWebLyricsPushMs;
    private int _lastWebLyricIndex = -2;
    private bool _lastWebLyricPlaying;
    private string? _lastWebLyricText;
    private DimensionalRadio.Plugins.LyricDocument? _lastWebLyricDoc;
    private IReadOnlyList<DimensionalRadio.Core.Wallpaper.WallpaperLyricLine>? _lastWebLyricLines;
    private IReadOnlyList<DimensionalRadio.Core.Wallpaper.WallpaperLyricWord>? _lastWebLyricWords;

    private int _consoleSceneId;
    private string? _lastToastTrackKey;
    private bool _toastBootstrapped;
    private bool _notificationsSuspended;

    /// <summary>通知设置的指纹；变了才把新设置推给活着的窗口，没变就什么都不做。</summary>
    private string? _toastSettingsKey;

    /// <summary>全屏状态要稳住这么久才认，免得 Alt-Tab 瞬间通知收一下又弹回来。</summary>
    private const double FullscreenDebounceSeconds = 1.0;

    private bool _fullscreenRaw;
    private bool _fullscreenBlocked;
    private DateTime _fullscreenRawSinceUtc;
    private bool _toastAvoidingLyrics;

    internal LyricsBoard LyricsBoard => _lyricsBoard;

    public MainViewModel(RadioRuntime runtime, PluginHost pluginHost)
    {
        _runtime = runtime;
        _plugins = pluginHost;

        // 歌词数据和桌面歌词窗口分开持有：正在播放页的导入按钮不用等窗口创建就能送词进去。
        _lyricsBoard = new LyricsBoard(runtime, pluginHost);

        // 卸载插件上下文前先停掉搜词广播，正在跑的搜索任务会钉住插件程序集。
        pluginHost.OnBeforeUnload += () => _lyricsBoard.StopBroadcast();

        Show = new ShowViewModel(runtime, pluginHost, Progress, _lyricsBoard);
        ShowEditor = new ShowEditorViewModel(Show);
        Show.EditorRequested += (_, _) => OpenShowEditor();
        Dashboard = new DashboardViewModel(runtime, Show, pluginHost);
        WallpaperCenter = new WallpaperCenterViewModel(runtime, Downloads, pluginHost);
        NowPlaying = new NowPlayingViewModel(runtime, Progress, pluginHost, _lyricsBoard, WallpaperCenter);
        Library = new LibraryViewModel(runtime, pluginHost, Downloads, WallpaperCenter);
        PluginCenter = new PluginCenterViewModel(runtime, pluginHost, Downloads);
        Settings = new SettingsViewModel(runtime, pluginHost, Downloads);
        PluginCenter.AttachSettings(Settings);

        NavEntries =
        [
            new NavEntry("home", "首页", "\uE80F", Dashboard),
            new NavEntry("show", "演出", "\uE786", Show),
            new NavEntry("library", "场景库", "\uE91B", Library),
            new NavEntry("wallpaper", "壁纸中心", "\uE8B9", WallpaperCenter),
            new NavEntry("plugins", "扩展中心", "\uE71D", PluginCenter),
            new NavEntry("settings", "设置", "\uE713", Settings)
        ];

        _selectedNav = NavEntries[0];
        _currentPage = Dashboard;

        Dashboard.SceneManagerRequested += (_, _) =>
        {
            SelectedNav = Nav("library");
            Library.SwitchToScenesCommand.Execute(null);
        };
        Dashboard.LibraryRequested += (_, _) =>
        {
            SelectedNav = Nav("library");
            Library.SwitchToWorkCommand.Execute(null);
        };
        Dashboard.NowPlayingRequested += (_, _) => IsNowPlayingOpen = true;
        Dashboard.ShowPageRequested += (_, _) => SelectedNav = Nav("show");
        Dashboard.WallpaperCenterRequested += (_, _) => SelectedNav = Nav("wallpaper");
        Dashboard.PluginCenterRequested += (_, _) => SelectedNav = Nav("plugins");
        Dashboard.SettingsSectionRequested += (_, section) =>
        {
            switch (section)
            {
                case "general": Settings.SelectGeneralCommand.Execute(null); break;
                case "wallpaper": Settings.SelectWallpaperCommand.Execute(null); break;
                case "notification": Settings.SelectNotificationCommand.Execute(null); break;
            }
            SelectedNav = Nav("settings");
        };

        NowPlaying.LibraryRequested += (_, workId) =>
        {
            IsNowPlayingOpen = false;
            SelectedNav = Nav("library");
            Library.FocusWork(workId, openScenes: true);
        };
        NowPlaying.OpenLyricsSettingsRequested += (_, pluginId) =>
        {
            IsNowPlayingOpen = false;
            PluginCenter.FocusPluginDrawer(pluginId);
            SelectedNav = Nav("plugins");
        };
        NowPlaying.InstallOnlineLyricsRequested += (_, _) =>
        {
            IsNowPlayingOpen = false;
            PluginCenter.HighlightPlugin("lyrics", "请安装「在线歌词」扩展以开启自动匹配歌词");
            SelectedNav = Nav("plugins");
        };
        NowPlaying.InstallLyricsPanelRequested += (_, _) =>
        {
            IsNowPlayingOpen = false;
            PluginCenter.HighlightPlugin("lyrics-panel", "请安装「歌词面板」扩展以开启完整滚动歌词");
            SelectedNav = Nav("plugins");
        };

        PluginCenter.OpenPluginSettingsRequested += (_, pluginId) =>
        {
            PluginCenter.FocusPluginDrawer(pluginId);
            SelectedNav = Nav("plugins");
        };

        Settings.OpenExtensionDrawerRequested += (_, pluginId) =>
        {
            PluginCenter.FocusPluginDrawer(pluginId);
            SelectedNav = Nav("plugins");
        };

        Settings.OpenPluginCenterRequested += (_, _) => SelectedNav = Nav("plugins");

        runtime.StateChanged += OnStateChanged;
        runtime.SettingsChanged += OnSettingsChanged;
        runtime.WallpaperAccentChanged += OnWallpaperAccentChanged;
        runtime.WebMediaTakenOver += OnWebMediaTakenOver;
        runtime.WebLyricsSubscriptionChanged += OnWebLyricsSubscriptionChanged;
        runtime.WebPickFileRequested += OnWebPickFileRequested;
        _lyricsBoard.Updated += OnWebLyricsUpdated;
        if (runtime.HasWebLyricsSubscriber)
            OnWebLyricsSubscriptionChanged(this, true);
        PlayerLogoProvider.LogoReady += OnPlayerLogoReady;
        App.ThemeChanged += RefreshNavIcons;
        RefreshNavIcons();
        _showCoverHint = !runtime.Settings.NowPlayingCoverHintSeen;
        ApplyState(runtime.State);
        _toastBootstrapped = true;

        // 播放器不会每秒发事件，进度得自己按节拍算。半秒一次对进度条足够，也不折腾 UI 线程。
        _progressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _progressTimer.Tick += (_, _) => UpdateProgress();
        _progressTimer.Start();
        UpdateProgress();

        // 演出的桌面窗口等主窗先立起来再拉，避免启动时抢到主窗前面。
        Application.Current.Dispatcher.BeginInvoke(new Action(Show.StartIfEnabled), DispatcherPriority.ApplicationIdle);
    }

    /// <summary>窗口要关了就把订阅全断掉，别再往已经关掉的窗口上推状态。</summary>
    public void Detach()
    {
        _runtime.StateChanged -= OnStateChanged;
        _runtime.SettingsChanged -= OnSettingsChanged;
        _runtime.WallpaperAccentChanged -= OnWallpaperAccentChanged;
        _runtime.WebMediaTakenOver -= OnWebMediaTakenOver;
        _runtime.WebLyricsSubscriptionChanged -= OnWebLyricsSubscriptionChanged;
        _runtime.WebPickFileRequested -= OnWebPickFileRequested;
        _lyricsBoard.Updated -= OnWebLyricsUpdated;
        PlayerLogoProvider.LogoReady -= OnPlayerLogoReady;
        App.ThemeChanged -= RefreshNavIcons;
        _progressTimer.Stop();

        _wallpaperConsole?.Close();
        _wallpaperConsole = null;

        _desktopLyrics?.Close();
        _desktopLyrics = null;

        _taskbarController?.Close();
        _taskbarController = null;

        _noticeToast?.Close();
        _noticeToast = null;

        if (ShowEditor.IsOpen) ShowEditor.Close();
        Settings.Detach();
        Show.Detach();
        Dashboard.Detach();
        WallpaperCenter.Detach();

        foreach (var toast in _trackToasts.Values) toast.Close();
        _trackToasts.Clear();
    }

    /// <summary>同步样式包里的左侧导航自定义图标，未提供则回退默认字体图标。</summary>
    private void RefreshNavIcons()
    {
        var icons = App.CurrentThemeIcons;
        foreach (var entry in NavEntries)
        {
            if (icons.TryGetValue(entry.Key, out var path) && File.Exists(path))
                entry.CustomIcon = LoadNavIcon(path);
            else
                entry.CustomIcon = null;
        }
    }

    private static ImageSource? LoadNavIcon(string path) =>
        App.LoadSafeThemeBitmap(
            path,
            maxDecodeSide: 32,
            ThemePackageStore.MaxIconDimension,
            ThemePackageStore.MaxIconBytes);

    /// <summary>播放进度，底部条和正在播放页共用这一份。</summary>
    public PlaybackProgress Progress { get; } = new();

    /// <summary>插件安装/更新的下载队列，右下角浮窗显示。切到别的页面也看得见。</summary>
    public DownloadCenter Downloads { get; } = new();

    public IReadOnlyList<NavEntry> NavEntries { get; }

    public DashboardViewModel Dashboard { get; }
    public NowPlayingViewModel NowPlaying { get; }
    public LibraryViewModel Library { get; }
    public WallpaperCenterViewModel WallpaperCenter { get; }
    public ShowViewModel Show { get; }
    public ShowEditorViewModel ShowEditor { get; }
    public PluginCenterViewModel PluginCenter { get; }
    public SettingsViewModel Settings { get; }

    /// <summary>侧栏选中项。</summary>
    [ObservableProperty] private NavEntry? _selectedNav;
    [ObservableProperty] private ObservableObject _currentPage;
    [ObservableProperty] private string _pageTitle = "首页";
    [ObservableProperty] private bool _isNowPlayingOpen;
    [ObservableProperty] private bool _showCoverHint;

    /// <summary>正在播放抽屉展开且当前有封面时，底栏同步玻璃化以透出封面氛围底。</summary>
    public bool ShowCoverBackdrop => IsNowPlayingOpen && HasCover;

    public string CoverToggleHint => IsNowPlayingOpen ? "收起正在播放" : "展开正在播放";

    partial void OnIsNowPlayingOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowCoverBackdrop));
        OnPropertyChanged(nameof(CoverToggleHint));
        NowPlaying.SetActive(value);
        Show.SetActive(!value && CurrentPage is ShowViewModel);
        if (value)
        {
            NowPlaying.Refresh();
            if (ShowCoverHint) DismissCoverHint();
        }
    }

    partial void OnHasCoverChanged(bool value) => OnPropertyChanged(nameof(ShowCoverBackdrop));

    [ObservableProperty] private ImageSource? _cover;
    [ObservableProperty] private bool _hasCover;
    [ObservableProperty] private string _nowTitle = "没有正在播放的媒体";
    [ObservableProperty] private string _nowSubtitle = "等待播放器";
    [ObservableProperty] private string _nowSourceName = string.Empty;
    [ObservableProperty] private bool _hasNowSource;
    [ObservableProperty] private ImageSource? _nowPlayerLogo;
    [ObservableProperty] private bool _hasNowPlayerLogo;
    [ObservableProperty] private string _playbackText = "无媒体";
    [ObservableProperty] private Brush _playbackBrush = PausedBrush;
    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private string _backendText = "";
    [ObservableProperty] private bool _hasActiveWallpaper;
    [ObservableProperty] private bool _isWallpaperPaused;
    [ObservableProperty] private bool _showTopStagePill;
    [ObservableProperty] private string _topStagePillPrefix = "正在律动";
    [ObservableProperty] private string _topStagePillText = string.Empty;
    [ObservableProperty] private double _quickWallpaperVolume = 70;
    private bool _syncingQuickVolume;

    public string WallpaperPauseText => !HasActiveWallpaper ? "未运行" : IsWallpaperPaused ? "已暂停" : "播放中";
    public bool IsWallpaperRunningAndPlaying => HasActiveWallpaper && !IsWallpaperPaused;
    public string QuickWallpaperVolumeText => $"{QuickWallpaperVolume:0}%";

    partial void OnQuickWallpaperVolumeChanged(double value)
    {
        OnPropertyChanged(nameof(QuickWallpaperVolumeText));
        if (_syncingQuickVolume) return;
        var updated = _runtime.Settings.Clone();
        updated.WallpaperVolume = Math.Clamp(value, 0, 100);
        _runtime.UpdateSettings(updated);
    }

    partial void OnHasActiveWallpaperChanged(bool value)
    {
        OnPropertyChanged(nameof(WallpaperPauseText));
        OnPropertyChanged(nameof(IsWallpaperRunningAndPlaying));
    }

    partial void OnIsWallpaperPausedChanged(bool value)
    {
        OnPropertyChanged(nameof(WallpaperPauseText));
        OnPropertyChanged(nameof(IsWallpaperRunningAndPlaying));
    }

    [RelayCommand]
    private void ToggleWallpaperPause()
    {
        if (!HasActiveWallpaper) return;
        _runtime.ToggleWallpaperPaused();
        IsWallpaperPaused = _runtime.IsWallpaperManuallyPaused;
    }

    [RelayCommand]
    private async Task ExitWallpaperAsync() => await _runtime.ExitWallpaperAsync();

    [RelayCommand]
    private void ToggleQuickShow() => Dashboard.ShowEnabled = !Dashboard.ShowEnabled;

    [RelayCommand]
    private void ToggleQuickLyrics() => Dashboard.DesktopLyricsEnabled = !Dashboard.DesktopLyricsEnabled;

    [RelayCommand]
    private void ToggleQuickWallpaperAudio() => Dashboard.WallpaperAudioEnabled = !Dashboard.WallpaperAudioEnabled;

    [RelayCommand]
    private void OpenCurrentPlayer() => OpenPlayer();

    partial void OnSelectedNavChanged(NavEntry? value)
    {
        if (value is not null) NavigateTo(value);
    }

    private int _navRefreshVersion;

    /// <summary>侧栏切页，页面状态只在一处更新；刷新延后至空闲优先级并防抖，连点菜单时不阻塞动画。</summary>
    private void NavigateTo(NavEntry entry)
    {
        CurrentPage = entry.Page;
        Show.SetActive(!IsNowPlayingOpen && entry.Page is ShowViewModel);
        PageTitle = entry.Label;

        var version = ++_navRefreshVersion;
        if (entry.Page is IRefreshable refreshable)
        {
            Application.Current.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                if (version == _navRefreshVersion && ReferenceEquals(CurrentPage, entry.Page))
                    refreshable.Refresh();
            });
        }
    }

    private void OnStateChanged(object? sender, RadioState state) =>
        Application.Current.Dispatcher.InvokeAsync(() => ApplyState(state));

    private void ApplyState(RadioState state)
    {
        Dashboard.ApplyState(state);
        NowPlaying.ApplyState(state);
        Show.ApplyState(state);

        var playback = state.Playback;
        NowTitle = playback.HasSession && !string.IsNullOrWhiteSpace(playback.Title)
            ? playback.Title
            : "没有正在播放的媒体";

        if (playback.HasSession)
        {
            var subtitle = string.Join(" · ", new[] { playback.Artist, state.Match.Work?.Name }
                .Where(part => !string.IsNullOrWhiteSpace(part)));
            NowSubtitle = string.IsNullOrWhiteSpace(subtitle) ? "未知歌手" : subtitle;
            NowSourceName = playback.SourceName;
            HasNowSource = !string.IsNullOrWhiteSpace(playback.SourceName);
            PlayerLogoProvider.RequestLoad(playback.SourceId);
            NowPlayerLogo = PlayerLogoProvider.Peek(playback.SourceId);
            HasNowPlayerLogo = NowPlayerLogo is not null;
        }
        else
        {
            NowSubtitle = "等待播放器";
            NowSourceName = string.Empty;
            HasNowSource = false;
            NowPlayerLogo = null;
            HasNowPlayerLogo = false;
        }

        var playing = state.Playback.HasSession && playback.IsPlaying;
        IsPlaying = playing;
        PlaybackText = !state.Playback.HasSession ? "无媒体" : playback.IsPlaying ? "播放中" : "已暂停";
        PlaybackBrush = playing ? PlayingBrush : PausedBrush;

        // 任务栏预览那张图只放封面；封面增强换图时要把 DWM 缓存一起顶掉。
        var coverEnhancedChanged = _lastCoverEnhanced != playback.CoverEnhanced;
        if (!ReferenceEquals(_lastArtworkBytes, playback.Artwork) || coverEnhancedChanged)
        {
            _lastArtworkBytes = playback.Artwork;
            _lastCoverEnhanced = playback.CoverEnhanced;
            // 同一张图还用作窗口背景虚化，640 足够，不再按原图尺寸解码。
            Cover = ArtworkImage.Create(playback.Artwork, 640);
            HasCover = Cover is not null;
            TaskbarThumbnail.SetCover(playback.Artwork, force: coverEnhancedChanged);
        }

        // 开启「强调色跟随音乐封面主色」时封面主色优先，否则用网页壁纸自己的主题色。
        ApplyAccentOverrides();

        BackendText = _runtime.Wallpaper.IsAvailable
            ? _runtime.Wallpaper.ProviderName
            : "壁纸后端未就绪";

        HasActiveWallpaper = state.CurrentScene is not null;
        IsWallpaperPaused = _runtime.IsWallpaperManuallyPaused;
        ShowTopStagePill = playing || HasActiveWallpaper || Dashboard.ShowEnabled;
        TopStagePillPrefix = playing ? "正在律动" : HasActiveWallpaper ? "桌面壁纸" : "桌面演出";
        TopStagePillText = playing ? NowTitle : HasActiveWallpaper ? Dashboard.SceneName : Dashboard.ShowSummary;
        _syncingQuickVolume = true;
        try { QuickWallpaperVolume = Math.Clamp(_runtime.Settings.WallpaperVolume, 0, 100); }
        finally { _syncingQuickVolume = false; }

        UpdateWallpaperConsole(state);
        UpdateTrackToast(state);
        UpdateTaskbarController();
    }

    private void UpdateTrackToast(RadioState state)
    {
        var playback = state.Playback;
        if (!playback.HasSession || string.IsNullOrWhiteSpace(playback.Title)) return;

        var settings = _runtime.Settings;
        var key = $"{playback.Title}\u001F{playback.Artist}";

        // 强更弹窗期间不弹任何切歌通知；把当前曲目记成已处理，关掉弹窗后不会补弹旧歌。
        if (_notificationsSuspended)
        {
            _lastToastTrackKey = key;
            return;
        }

        if (!_toastBootstrapped)
        {
            // 仅静默跳过启动那一刻已经在播的歌；启动后任何播放器新开播或切歌都会弹出通知。
            // 常驻歌词条例外，它本来就该一直挂着。
            _lastToastTrackKey = key;
            if (settings.TrackToastDisplayMode != ToastDisplayMode.PersistentLyrics) return;
        }

        if (_toastBootstrapped && string.Equals(key, _lastToastTrackKey, StringComparison.Ordinal))
        {
            // 同一首歌的封面、场景名、播放器图标往往晚一拍到达，胶囊还在展示时原地无缝补上
            UpdateToastMedia(state);
            return;
        }

        _lastToastTrackKey = key;
        if (!settings.TrackToastEnabled) return;
        if (IsBlockedByFullscreen(settings))
        {
            RadioLog.Info($"[切歌通知] 跳过（前台全屏避让）：{playback.Title}");
            return;
        }

        RadioLog.Info($"[切歌通知] 弹出：{playback.Title} · {playback.Artist}（停留 {settings.TrackToastDurationSeconds:0}s）");
        ShowTrackToasts(BuildToastMedia(state), settings);
    }

    /// <summary>原地补曲目信息（封面、场景名、播放器图标这些晚到的），不打断动画与倒计时。</summary>
    private void UpdateToastMedia(RadioState state)
    {
        if (_notificationsSuspended || _trackToasts.Count == 0) return;

        var settings = _runtime.Settings;
        var media = BuildToastMedia(state);
        var desktopLyricsOn = DesktopLyricsVisible();

        foreach (var (monitorIndex, toast) in _trackToasts)
        {
            if (!toast.IsShowing) continue;
            toast.UpdateMedia(media, BuildToastOptions(settings, monitorIndex, desktopLyricsOn));
        }
    }

    /// <summary>强制更新等拦截场景临时停掉切歌通知，不写设置；恢复后下一首歌照常弹。</summary>
    public void SetNotificationsSuspended(bool suspended)
    {
        if (_notificationsSuspended == suspended) return;
        _notificationsSuspended = suspended;

        if (!suspended) return;

        foreach (var toast in _trackToasts.Values)
            toast.DismissImmediately();

        _lyricsBoard.SetToastWants(false);
    }

    /// <summary>在设置「通知」页点击预览时，按当前最新设置立刻在目标显示器弹出切歌通知。</summary>
    public void PreviewTrackToast()
    {
        if (_notificationsSuspended) return;

        var settings = _runtime.Settings;
        var state = _runtime.State;
        var playback = state.Playback;
        var hasTrack = playback.HasSession && !string.IsNullOrWhiteSpace(playback.Title);

        var media = hasTrack
            ? BuildToastMedia(state)
            : new ToastMediaState("次元电台 · 通知效果预览", "Dimensional Radio", "示例预览", null,
                ResolveToastAccent(null), true, 0, 0, false, false, playback.SourceId, PlayerLogoProvider.Peek(playback.SourceId));

        ShowTrackToasts(media, settings, ToastDisplayMode.OnTrackChange);
    }

    private void ShowTrackToasts(ToastMediaState media, RadioSettings settings, ToastDisplayMode? displayModeOverride = null)
    {
        if (_notificationsSuspended) return;

        // 弹窗一出现就要词，别等半秒对账那轮才把歌词板叫醒
        _lyricsBoard.SetToastWants(true);

        var desktopLyricsOn = DesktopLyricsVisible();
        foreach (var monitorIndex in TargetToastMonitors(settings))
            ShowToastOn(monitorIndex, media, settings, desktopLyricsOn, displayModeOverride);
    }

    private void ShowToastOn(int monitorIndex, ToastMediaState media, RadioSettings settings, bool desktopLyricsOn,
        ToastDisplayMode? displayModeOverride = null)
    {
        if (!_trackToasts.TryGetValue(monitorIndex, out var toast))
        {
            toast = CreateToast();
            _trackToasts[monitorIndex] = toast;
        }

        toast.ShowTrack(BuildToastOptions(settings, monitorIndex, desktopLyricsOn, displayModeOverride), media, monitorIndex);
    }

    private TrackToastWindow CreateToast() => new(
        onOpenNowPlaying: OpenNowPlayingPage,
        readSpectrum: _plugins.ReadAudioSpectrum,
        onPrevious: () => _ = _runtime.TryPreviousAsync(),
        onPlayPause: () => _ = _runtime.TryPlayPauseAsync(),
        onNext: () => _ = _runtime.TryNextAsync(),
        readLyric: () => Show.ToastLyric,
        onOpenPlayer: OpenPlayer,
        onSeek: seconds => _ = _runtime.TrySeekAsync(seconds),
        progress: Progress,
        populateLyricSources: _lyricsBoard.PopulateSourceMenu);

    /// <summary>左下角封面点进来：切换正在播放上滑抽屉的展开与收起。</summary>
    [RelayCommand]
    private void ToggleNowPlaying() => IsNowPlayingOpen = !IsNowPlayingOpen;

    /// <summary>抽屉左上角叉号或 Esc 收起正在播放抽屉。</summary>
    [RelayCommand]
    private void CloseNowPlaying() => IsNowPlayingOpen = false;

    private void OpenShowEditor()
    {
        IsNowPlayingOpen = false;
        var preset = Show.IsCustom ? Show.Definition : Show.CreateCustomPreset();
        ShowEditor.Open(preset);
    }

    /// <summary>关闭首次封面入口引导气泡并持久化，之后不再弹出。</summary>
    [RelayCommand]
    private void DismissCoverHint()
    {
        if (!ShowCoverHint) return;
        ShowCoverHint = false;
        if (_runtime.Settings.NowPlayingCoverHintSeen) return;

        var updated = _runtime.Settings.Clone();
        updated.NowPlayingCoverHintSeen = true;
        _runtime.UpdateSettings(updated);
    }

    /// <summary>通知卡片等外部入口唤起正在播放抽屉并激活主窗口。</summary>
    [RelayCommand]
    private void OpenNowPlayingPage()
    {
        IsNowPlayingOpen = true;

        if (Application.Current.MainWindow is not { } win) return;

        if (!win.IsVisible) win.Show();
        if (win.WindowState == WindowState.Minimized) win.WindowState = WindowState.Normal;
        win.Activate();
    }

    /// <summary>
    /// 通知的显示配置快照。贴边取这块屏自己的值（没单独设过就用共用值），
    /// 主屏开着桌面歌词时底部居中自动走顶部，避开歌词占的那几十像素。
    /// </summary>
    private ToastOptionsSnapshot BuildToastOptions(RadioSettings settings, int monitorIndex, bool desktopLyricsOn,
        ToastDisplayMode? displayModeOverride = null)
    {
        var consoleVisible = _wallpaperConsole is { IsVisible: true };
        return new ToastOptionsSnapshot(
            settings.TrackToastEnabled,
            displayModeOverride ?? settings.TrackToastDisplayMode,
            settings.TrackToastSubLineMode,
            settings.TrackToastClickAction,
            settings.TrackToastDurationSeconds,
            settings.TrackToastHoverMode,
            settings.TrackToastSeekStyle,
            EffectiveToastPosition(monitorIndex, desktopLyricsOn, settings.ToastPositionFor(monitorIndex)),
            consoleVisible && desktopLyricsOn,
            consoleVisible && !desktopLyricsOn);
    }

    private ToastMediaState BuildToastMedia(RadioState state)
    {
        var playback = state.Playback;
        PlayerLogoProvider.RequestLoad(playback.SourceId);

        return new ToastMediaState(
            playback.Title,
            playback.Artist,
            ResolveToastBadge(state),
            playback.Artwork,
            ResolveToastAccent(playback.Artwork),
            playback.IsPlaying,
            playback.PositionSeconds,
            playback.DurationSeconds,
            playback.CanSeek,
            playback.CanSeekBackward,
            playback.SourceId,
            PlayerLogoProvider.Peek(playback.SourceId));
    }

    private static Color ResolveToastAccent(byte[]? artwork)
    {
        var accent = Application.Current?.TryFindResource("AccentBrush") is SolidColorBrush themeBrush
            ? themeBrush.Color
            : Color.FromRgb(0x7D, 0xD3, 0xFC);
        var coverHex = CoverAccentExtractor.ExtractHex(artwork);
        try
        {
            if (!string.IsNullOrWhiteSpace(coverHex) && ColorConverter.ConvertFromString(coverHex) is Color parsed)
                accent = parsed;
        }
        catch
        {
        }
        return accent;
    }

    /// <summary>建一支冻结的画刷，赋值给属性后不会被 WPF 再改，复用也不怕。</summary>
    private static Brush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    /// <summary>只在歌曲视频场景下冒那个壁纸进度悬浮胶囊；默认桌面壁纸和静态图片不需要同步，也不出胶囊。</summary>
    private void UpdateWallpaperConsole(RadioState state)
    {
        var shouldShow = state.CurrentScene is not null
                         && !RadioRuntime.IsDesktopScene(state.CurrentScene)
                         && state.CurrentScene.ResourceType == SceneResourceType.Video
                         && state.WallpaperError is null;

        if (shouldShow)
        {
            _wallpaperConsole ??= new WallpaperConsoleWindow(_runtime);

            // 桌面歌词开着，胶囊要在创建时就知道自己该待在顶部。
            _wallpaperConsole.DockAboveLyrics(DesktopLyricsVisible());

            if (!_wallpaperConsole.IsVisible) _wallpaperConsole.Show();

            // 换了新场景就亮一下，平时它自己会淡下去。
            var sceneId = state.CurrentScene!.Id;
            if (sceneId != _consoleSceneId)
            {
                _consoleSceneId = sceneId;
                _wallpaperConsole.Pulse();
            }

            return;
        }

        _consoleSceneId = 0;

        if (_wallpaperConsole is { IsVisible: true }) _wallpaperConsole.Hide();
    }

    private void UpdateProgress()
    {
        Progress.Update(_runtime.State.Playback, DateTimeOffset.Now);
        UpdateDesktopLyrics();
        UpdateTaskbarController();
        SyncPersistentToast();
        SyncToastSettings();
        SyncShowFullscreen();
    }

    private void SyncShowFullscreen()
    {
        var settings = _runtime.Settings;
        if (!Show.Enabled || (settings.WallpaperPauseMode == DimensionalRadio.Core.Storage.WallpaperPauseMode.Off && !settings.PauseOnBattery))
        {
            Show.SetFullscreenSuspended(false);
            Show.SyncAutoPowerState();
            return;
        }

        Show.SetFullscreenSuspended(DimensionalRadio.Core.Wallpaper.FullscreenDetector.ShouldAutoPause(settings, out _));
        Show.SyncAutoPowerState();
    }

    /// <summary>
    /// 常驻歌词条不是事件驱动的，每半秒按"目标屏集合 vs 已有窗口集合"对一次账：
    /// 该挂的屏挂上（新勾选的立刻出条），已经挂着的不动，不该挂的收走。
    /// </summary>
    private void SyncPersistentToast()
    {
        var settings = _runtime.Settings;
        var state = _runtime.State;
        var playback = state.Playback;
        var hasTrack = playback.HasSession && !string.IsNullOrWhiteSpace(playback.Title);
        var blocked = IsBlockedByFullscreen(settings);
        var persistent = settings.TrackToastEnabled && hasTrack && !blocked
                         && settings.TrackToastDisplayMode == ToastDisplayMode.PersistentLyrics;

        // 通知要显示歌词，歌词板就得算词：常驻条一直挂着，切歌弹窗则是有窗在亮的那几秒。
        // 不然用户没开桌面歌词、也没停在播放页时，歌词板整个停摆，通知只剩歌名。
        _lyricsBoard.SetToastWants(persistent || (hasTrack && _trackToasts.Values.Any(t => t.IsShowing)));

        var targets = TargetToastMonitors(settings);
        var desktopLyricsOn = DesktopLyricsVisible();
        ToastMediaState? media = null;

        foreach (var monitorIndex in targets)
        {
            if (!persistent) break;
            if (_trackToasts.TryGetValue(monitorIndex, out var showing) && showing.IsShowing) continue;

            media ??= BuildToastMedia(state);
            ShowToastOn(monitorIndex, media, settings, desktopLyricsOn);
        }

        foreach (var (monitorIndex, toast) in _trackToasts)
        {
            if (!toast.IsShowing) continue;

            if (!settings.TrackToastEnabled || !targets.Contains(monitorIndex))
            {
                // 关掉通知、取消勾选这块屏：正在显示的立刻收走，不等它自己播完
                toast.DismissImmediately();
                continue;
            }

            if (blocked)
            {
                // 进全屏：走现有退场动画收，不硬切
                toast.RequestDismiss();
                continue;
            }

            // 只是显示方式改回"仅切歌"：挂着的条收走，正在放的卡片让它自己走完
            if (!persistent && toast.IsPinned) toast.RequestDismiss();
        }
    }

    /// <summary>
    /// 全屏避让跟着半秒对账持续判，状态稳住约 1 秒才认 —— Alt-Tab 那一闪不该让通知收一下又弹回来。
    /// </summary>
    private bool IsBlockedByFullscreen(RadioSettings settings) =>
        !settings.TrackToastShowInFullscreen && UpdateFullscreenBlocked();

    private bool UpdateFullscreenBlocked()
    {
        var blocked = DimensionalRadio.Core.Wallpaper.FullscreenDetector.IsForegroundFullscreen();
        if (blocked != _fullscreenRaw)
        {
            _fullscreenRaw = blocked;
            _fullscreenRawSinceUtc = DateTime.UtcNow;
            return _fullscreenBlocked;
        }

        if (blocked != _fullscreenBlocked && (DateTime.UtcNow - _fullscreenRawSinceUtc).TotalSeconds >= FullscreenDebounceSeconds)
        {
            _fullscreenBlocked = blocked;
            RadioLog.Info($"[全屏检测] 状态切换：{(blocked ? "进入全屏" : "退出全屏")}");
        }

        return _fullscreenBlocked;
    }

    /// <summary>
    /// 通知设置实时生效：贴边、悬停行为、停留时长、上下回避和勾选的显示器改了，立刻套到活着的窗口上。
    /// 设置页存盘走 SettingsChanged 立刻推一次，半秒对账再兜一层 —— 桌面歌词显隐和胶囊出现这类
    /// 不由设置页驱动的变化，只有对账能看见。
    /// </summary>
    private void OnSettingsChanged(object? sender, RadioSettings settings) =>
        Application.Current.Dispatcher.InvokeAsync(() =>
        {
            UpdateDesktopLyrics();
            SyncPersistentToast();
            SyncToastSettings(force: true);
        });

    private void OnWallpaperAccentChanged(object? sender, EventArgs e) =>
        Application.Current.Dispatcher.InvokeAsync(ApplyAccentOverrides);

    private void ApplyAccentOverrides()
    {
        var playback = _runtime.State.Playback;
        var coverAccentHex = playback.HasSession ? CoverAccentExtractor.ExtractHex(playback.Artwork) : null;
        App.SetCoverAccentOverride(_runtime.Settings.FollowCoverAccent ? coverAccentHex : null);
        App.SetWallpaperAccentOverride(_runtime.WallpaperAccentHex);
        _runtime.SetLightingAccent(coverAccentHex ?? _runtime.WallpaperAccentHex);
    }

    /// <summary>播放器图标在后台取好了，补到正在显示的通知与底部来源胶囊上，不用等下次切歌。</summary>
    private void OnPlayerLogoReady() =>
        Application.Current.Dispatcher.InvokeAsync(() =>
        {
            var state = _runtime.State;
            if (state.Playback.HasSession)
            {
                NowPlayerLogo = PlayerLogoProvider.Peek(state.Playback.SourceId);
                HasNowPlayerLogo = NowPlayerLogo is not null;
            }
            UpdateToastMedia(state);
        });

    private bool _openingPlayer;

    /// <summary>点播放器入口：唤不起来就给句提示，别让人以为点了没反应。</summary>
    private async void OpenPlayer()
    {
        if (_openingPlayer) return;
        _openingPlayer = true;
        try
        {
            if (await PlayerLauncher.TryActivateAsync(_runtime.State.Playback.SourceId)) return;
            if (_notificationsSuspended || IsBlockedByFullscreen(_runtime.Settings)) return;
            _noticeToast ??= new NoticeToastWindow();
            _noticeToast.ShowToast("唤起播放器失败，可能它正以管理员身份运行", _runtime.WallpaperAccentHex);
        }
        finally
        {
            _openingPlayer = false;
        }
    }

    private void OnWebMediaTakenOver(object? sender, EventArgs e) =>
        Application.Current.Dispatcher.InvokeAsync(() =>
        {
            if (_notificationsSuspended || IsBlockedByFullscreen(_runtime.Settings)) return;
            RadioLog.Info("[网页壁纸] 已接管媒体信息，弹出接管提示");
            _noticeToast ??= new NoticeToastWindow();
            _noticeToast.ShowToast("已接管媒体信息，并提供高清封面图", _runtime.WallpaperAccentHex);
        });

    private void OnWebPickFileRequested(object? sender, DimensionalRadio.Core.Wallpaper.WebPickFileRequest request)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted) return;
        dispatcher.InvokeAsync(() =>
        {
            if (_pickingWebFile)
            {
                _runtime.SendWebPickFileResult(request.RequestId, null);
                return;
            }
            _pickingWebFile = true;
            try
            {
                var dialog = new Microsoft.Win32.OpenFileDialog
                {
                    Title = request.Accept switch
                    {
                        "image" => "选择背景图片",
                        "video" => "选择背景视频",
                        _ => "选择背景图片或视频"
                    },
                    Filter = DimensionalRadio.Core.Wallpaper.WebAssetStore.BuildDialogFilter(request.Accept)
                };
                var owner = Application.Current?.MainWindow;
                var ok = owner is not null && owner.IsVisible ? dialog.ShowDialog(owner) == true : dialog.ShowDialog() == true;
                var picked = ok ? DimensionalRadio.Core.Wallpaper.WebAssetStore.ImportFile(dialog.FileName) : null;
                _runtime.SendWebPickFileResult(request.RequestId, picked);
            }
            catch (Exception exception)
            {
                RadioLog.Warn("网页壁纸选择媒体文件失败", exception);
                _runtime.SendWebPickFileResult(request.RequestId, null);
            }
            finally
            {
                _pickingWebFile = false;
            }
        });
    }

    private void OnWebLyricsSubscriptionChanged(object? sender, bool wants)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted) return;
        dispatcher.InvokeAsync(() =>
        {
            _webLyricsActive = wants;
            _lyricsBoard.SetWebWallpaperWants(wants);
            if (!wants)
            {
                _runtime.UpdateWallpaperLyrics(null);
                return;
            }
            PushCurrentWebLyrics();
        });
    }

    private void OnWebLyricsUpdated(LyricFrame frame)
    {
        if (!_webLyricsActive) return;
        PushWebLyrics(frame);
    }

    private void PushCurrentWebLyrics()
    {
        var panel = _lyricsBoard.CurrentPanelFrame;
        if (panel is null)
        {
            _runtime.UpdateWallpaperLyrics(null);
            return;
        }
        var doc = panel.Document;
        var index = panel.LineIndex;
        var line = doc is not null && index >= 0 && index < doc.Lines.Count ? doc.Lines[index] : null;
        var frame = new LyricFrame(
            panel.Playing,
            line?.Text ?? string.Empty,
            line?.Translation,
            line?.Romanization,
            null,
            panel.Elapsed,
            line is not null ? Math.Max(0, line.End - line.Start) : 0);
        PushWebLyrics(frame);
    }

    private void PushWebLyrics(LyricFrame frame)
    {
        var panel = _lyricsBoard.CurrentPanelFrame;
        var doc = panel?.Document;
        var activeIndex = panel?.LineIndex ?? -1;
        var nowMs = Environment.TickCount64;
        var docChanged = !ReferenceEquals(_lastWebLyricDoc, doc);
        var lineChanged = docChanged || activeIndex != _lastWebLyricIndex;
        var stateChanged = lineChanged
            || frame.Playing != _lastWebLyricPlaying
            || !string.Equals(frame.Text, _lastWebLyricText, StringComparison.Ordinal);

        if (!stateChanged && !frame.Playing) return;
        if (!stateChanged && nowMs - _lastWebLyricsPushMs < 80) return;

        _lastWebLyricsPushMs = nowMs;
        _lastWebLyricIndex = activeIndex;
        _lastWebLyricPlaying = frame.Playing;
        _lastWebLyricText = frame.Text;

        if (docChanged)
        {
            _lastWebLyricDoc = doc;
            _lastWebLyricLines = doc?.Lines is { Count: > 0 }
                ? doc.Lines.Select(line => new DimensionalRadio.Core.Wallpaper.WallpaperLyricLine(
                    line.Start, line.Text, line.Translation, line.Romanization)).ToArray()
                : [];
        }

        if (lineChanged)
        {
            var activeWords = doc is not null && activeIndex >= 0 && activeIndex < doc.Lines.Count
                ? doc.Lines[activeIndex].Words
                : null;
            _lastWebLyricWords = activeWords is { Count: > 0 }
                ? activeWords.Select(word => new DimensionalRadio.Core.Wallpaper.WallpaperLyricWord(
                    word.Start, Math.Max(0, word.End - word.Start), word.Text)).ToArray()
                : null;
        }

        var hasLyrics = !string.IsNullOrWhiteSpace(frame.Text) || (_lastWebLyricLines?.Count > 0);
        _runtime.UpdateWallpaperLyrics(new DimensionalRadio.Core.Wallpaper.WallpaperLyricsState(
            hasLyrics,
            frame.Playing,
            frame.Text,
            frame.Translation ?? string.Empty,
            frame.Romanization ?? string.Empty,
            frame.Elapsed,
            frame.Duration,
            activeIndex,
            _lastWebLyricLines,
            _lastWebLyricWords,
            panel?.Position ?? 0));
    }

    private void SyncToastSettings(bool force = false)
    {
        if (_trackToasts.Count == 0)
        {
            _toastSettingsKey = null;
            return;
        }

        var settings = _runtime.Settings;
        var desktopLyricsOn = DesktopLyricsVisible();
        var targetMonitors = TargetToastMonitors(settings);
        var consoleVisible = _wallpaperConsole is { IsVisible: true };

        // 指纹按"每块屏实际贴哪条边"算，共用值和逐屏覆盖都能被它认出来
        var edges = string.Join(',', targetMonitors.Select(monitorIndex =>
            $"{monitorIndex}:{EffectiveToastPosition(monitorIndex, desktopLyricsOn, settings.ToastPositionFor(monitorIndex))}"));
        var key = string.Join('|', settings.TrackToastEnabled, settings.TrackToastDisplayMode,
            settings.TrackToastSubLineMode, settings.TrackToastClickAction, settings.TrackToastHoverMode,
            settings.TrackToastSeekStyle, settings.TrackToastDurationSeconds, desktopLyricsOn, consoleVisible, edges);
        if (!force && key == _toastSettingsKey) return;
        _toastSettingsKey = key;

        var applied = 0;
        foreach (var (monitorIndex, toast) in _trackToasts)
        {
            // 收走由常驻对账负责，这里只管把新设置推给留下来的窗口
            if (!settings.TrackToastEnabled || !targetMonitors.Contains(monitorIndex)) continue;
            if (toast.ApplyOptions(BuildToastOptions(settings, monitorIndex, desktopLyricsOn), monitorIndex)) applied++;
        }

        if (applied > 0 || force)
        {
            // 每次设置存盘都留一行，改悬停/时长这类不动窗口的项也能从日志看出它到没到窗口
            RadioLog.Info($"[通知] 设置已套用：贴边={edges} 悬停={settings.TrackToastHoverMode} " +
                $"停留={settings.TrackToastDurationSeconds:0}s 避让胶囊={consoleVisible} 桌面歌词={desktopLyricsOn} " +
                $"{applied} 个窗口就地更新");
        }
        else if (_trackToasts.Values.All(t => !t.IsShowing))
        {
            // 改了设置但屏幕上没有活着的通知：只能等下次弹出按新值走。
            RadioLog.Info($"[通知] 设置已存（贴边={edges} 悬停={settings.TrackToastHoverMode}），当前没有正在显示的通知，下次弹出生效");
        }

        CheckToastLyricsAvoidance();
    }

    /// <summary>通知上的小徽标：优先当前歌曲场景名（排除默认桌面壁纸），没有就退到作品名。</summary>
    private static string? ResolveToastBadge(RadioState state) =>
        state.CurrentScene is { } scene && !RadioRuntime.IsDesktopScene(scene) && !string.IsNullOrWhiteSpace(scene.Name)
            ? scene.Name
            : state.Match.Work?.Name;

    /// <summary>主屏开着桌面歌词时，底部居中通知自动走顶部居中，避免与桌面歌词重叠同时仍贴屏幕边缘。</summary>
    private static TrackToastPosition EffectiveToastPosition(int monitorIndex, bool desktopLyricsOn, TrackToastPosition configured) =>
        monitorIndex == 0 && desktopLyricsOn && configured == TrackToastPosition.BottomCenter
            ? TrackToastPosition.TopCenter
            : configured;

    /// <summary>设置里勾选的显示器；一块都没勾就退回主屏。</summary>
    private static List<int> TargetToastMonitors(RadioSettings settings)
    {
        var availableCount = DimensionalRadio.Core.Wallpaper.Monitors.All().Count;
        var targets = settings.TrackToastMonitors.Where(i => i >= 0 && i < availableCount).Distinct().ToList();
        if (targets.Count == 0) targets.Add(0);
        return targets;
    }

    /// <summary>
    /// 桌面歌词窗口归主程序，开关也在主程序设置里；歌词有没有内容看各歌词插件供不供词。
    /// 每半秒对一次设置，用户在设置页改完不用重启。
    /// </summary>
    private void UpdateDesktopLyrics()
    {
        // 桌面舞台正占着屏，歌词已经在台上唱了，浮窗再叠一份就是重影
        var enabled = DesktopLyricsEnabled() && !Show.IsStageOnScreen;

        // 歌词开着，三点胶囊让到顶部；关掉再回底部。
        _wallpaperConsole?.DockAboveLyrics(enabled);

        if (!enabled)
        {
            if (_desktopLyrics is { IsVisible: true }) _desktopLyrics.Hide();
            CheckToastLyricsAvoidance();
            return;
        }

        // 调试开关还在在线歌词插件的开发者选项里，窗只管按值开日志。
        var autoInverse = _runtime.Settings.DesktopLyricsAutoInverse;
        _desktopLyrics ??= new DesktopLyricsWindow(_lyricsBoard,
            () => _plugins.GetSetting("lyrics", "debug") == "1", autoInverse);
        _desktopLyrics.SetAutoInverse(autoInverse);
        if (!_desktopLyrics.IsVisible) _desktopLyrics.Show();
        CheckToastLyricsAvoidance();
    }

    private void CheckToastLyricsAvoidance()
    {
        var settings = _runtime.Settings;
        var avoiding = settings.TrackToastEnabled
                       && DesktopLyricsVisible()
                       && TargetToastMonitors(settings).Contains(0)
                       && settings.ToastPositionFor(0) == TrackToastPosition.BottomCenter;

        if (avoiding && !_toastAvoidingLyrics && _toastBootstrapped)
            (Application.Current.MainWindow as MainWindow)?.ShowToast("桌面歌词已开启，主屏底部居中通知已自动改从顶部弹出");

        _toastAvoidingLyrics = avoiding;
    }

    private bool DesktopLyricsEnabled() => _runtime.Settings.DesktopLyrics;

    /// <summary>
    /// 桌面歌词此刻真的占着屏幕吗。开关打开但窗口被演出舞台顶掉时不算占，
    /// 通知的底部让位要看这个，不然会无故改从顶部弹出。
    /// </summary>
    private bool DesktopLyricsVisible() => _desktopLyrics is { IsVisible: true };

    private void UpdateTaskbarController()
    {
        var settings = _runtime.Settings;
        if (!settings.TaskbarControllerEnabled)
        {
            if (_taskbarController is not null)
            {
                _taskbarController.Close();
                _taskbarController = null;
            }
            _lyricsBoard.SetTaskbarWants(false);
            return;
        }

        var fullscreenBlocked = settings.PauseOnFullscreen && UpdateFullscreenBlocked();
        if (fullscreenBlocked)
        {
            if (_taskbarController is { IsVisible: true }) _taskbarController.Hide();
            _lyricsBoard.SetTaskbarWants(false);
            return;
        }

        var playback = _runtime.State.Playback;
        var hasTrack = playback.HasSession && !string.IsNullOrWhiteSpace(playback.Title);

        _taskbarController ??= new TaskbarControllerWindow(
            _lyricsBoard,
            onOpenNowPlaying: OpenNowPlayingPage,
            onOpenPlayer: OpenPlayer,
            onPrevious: () => _ = _runtime.TryPreviousAsync(),
            onPlayPause: () => _ = _runtime.TryPlayPauseAsync(),
            onNext: () => _ = _runtime.TryNextAsync(),
            onOffsetChanged: offset => UpdateTaskbarSetting(s => s.TaskbarControllerOffsetX = offset),
            onToggleLocked: locked => UpdateTaskbarSetting(s => s.TaskbarControllerLocked = locked),
            onDisable: () => UpdateTaskbarSetting(s => s.TaskbarControllerEnabled = false));

        _taskbarController.UpdatePlayback(
            playback,
            settings.TaskbarControllerShowLyrics,
            settings.TaskbarControllerSubLineMode,
            settings.TaskbarControllerCoverProgress,
            settings.TaskbarControllerCoverHover,
            settings.TaskbarControllerCoverClickAction,
            settings.TaskbarControllerPosition,
            settings.TaskbarControllerOffsetX,
            settings.TaskbarControllerLocked);

        _taskbarController.SyncTaskbarPlacement(fullscreenBlocked: false);
        _lyricsBoard.SetTaskbarWants(hasTrack && settings.TaskbarControllerShowLyrics);
    }

    private void UpdateTaskbarSetting(Action<RadioSettings> mutate)
    {
        var updated = _runtime.Settings.Clone();
        mutate(updated);
        _runtime.UpdateSettings(updated);
    }

    private NavEntry Nav(string key) => NavEntries.First(entry => entry.Key == key);

    /// <summary>主窗口隐藏进托盘时释放闲置缩略图与头像缓存。</summary>
    public void ReleaseIdleCaches()
    {
        WallpaperCenter.ReleaseIdleThumbnails();
        CreditsWindow.ClearAvatarCache();
    }
}
