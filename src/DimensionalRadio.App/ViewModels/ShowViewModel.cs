using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DimensionalRadio.App.Views;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Models;
using DimensionalRadio.Core.Show;
using DimensionalRadio.Core.Wallpaper;
using DimensionalRadio.Plugins;
using DimensionalRadio.Plugins.Shared;

namespace DimensionalRadio.App.ViewModels;

/// <summary>通知常驻歌词条读的一帧：正文、译文、句内已唱秒数和这句歌词的时长。</summary>
public readonly record struct ToastLyricState(string Text, string Translation, double Elapsed, double Duration);

/// <summary>演出页的频谱样式胶囊：只带名字和选中态，点下去由 <see cref="ShowViewModel"/> 统一改。</summary>
public sealed partial class ShowSpectrumStyleOption : ObservableObject
{
    public ShowSpectrumStyleOption(string name) => Name = name;

    public string Name { get; }

    [ObservableProperty] private bool _isSelected;
}

/// <summary>
/// 演出页。舞台本身是 <see cref="ShowStageHost"/>，这里管状态、参数和预览绑定。
/// 场景库只负责背景；演出停了也不会去碰 SceneDispatcher。
/// </summary>
public partial class ShowViewModel : ObservableObject, IRefreshable
{
    private readonly RadioRuntime _runtime;
    private readonly ShowRuntime _show;
    private readonly PluginHost _host;
    private readonly LyricsBoard _lyricsBoard;
    private readonly PlaybackProgress _progress;
    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(320) };
    private readonly DispatcherTimer _beatTimer = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private readonly DispatcherTimer _coverClearTimer = new() { Interval = TimeSpan.FromMilliseconds(1500) };
    private byte[]? _lastArtworkBytes;
    private ShowStageHost? _stage;
    private bool _loading;
    private bool _savePending;
    private bool _manuallyPaused;
    private bool _updateSuspended;

    private readonly object _beatLock = new();
    private readonly StageBeatDetector _beatDetector = new();
    private long _beatLastTimestamp;
    private volatile float _beatPulse;

    // 特效层在渲染线程上读它，不走 settings，避免跨线程翻 ShowPresets 集合
    private volatile int _stageFx = (int)StageFx.None;

    /// <summary>当前套装带的那套特效，给 <see cref="ShowEffectChannel"/> 每帧掏一次。</summary>
    internal StageFx CurrentStageFx => (StageFx)_stageFx;

    /// <summary>LyricsBoard 是 internal 的，构造也只留在程序集里。</summary>
    internal ShowViewModel(RadioRuntime runtime, PluginHost host, PlaybackProgress progress, LyricsBoard lyricsBoard)
    {
        _runtime = runtime;
        _host = host;
        _progress = progress;
        _lyricsBoard = lyricsBoard;
        _show = new ShowRuntime(runtime);
        _saveTimer.Tick += (_, _) =>
        {
            _saveTimer.Stop();
            if (_savePending) SaveNow();
        };
        _beatTimer.Tick += (_, _) =>
        {
            if (_beatPulse <= 0f) return;
            _beatPulse = Math.Max(0f, _beatPulse - 0.075f);
            OnPropertyChanged(nameof(BeatPulse));
        };
        _beatTimer.Start();
        _coverClearTimer.Tick += (_, _) =>
        {
            _coverClearTimer.Stop();
            if (_lastArtworkBytes is not null) return;
            Cover = null;
            HasCover = false;
            CoverAccentHex = null;
        };

        Monitors = DimensionalRadio.Core.Wallpaper.Monitors.All();
        _lyricsBoard.Updated += OnLyricFrameUpdated;

        var options = _show.Options;
        _loading = true;
        Enabled = options.Enabled;
        MonitorIndex = options.MonitorIndex;
        Background = options.Background;
        ShowCover = options.ShowCover;
        ShowLyrics = options.ShowLyrics;
        ShowLyricsTranslation = options.ShowLyricsTranslation;
        ShowLyricsRomanization = options.ShowLyricsRomanization;
        ShowStageHeader = options.ShowStageHeader;
        ShowProgress = options.ShowProgress;
        ContentScale = options.ContentScale;
        StageOpacity = options.Opacity;
        BackgroundOpacity = options.BackgroundOpacity;
        BlockDesktop = options.BlockDesktop && Background != ShowBackgroundSource.Wallpaper;
        // 老设置里存的还是旧样式名（对称柱状、光点……），载入时归到当前名，胶囊才高亮得出来
        SpectrumStyle = SpectrumStyleCatalog.NormalizeName(options.SpectrumStyle);
        SyncSpectrumStyleSelection();
        EffectOpacity = options.EffectOpacity;
        ActivePresetId = _show.Definition.Id;
        if (Monitors.All(monitor => monitor.Index != MonitorIndex)) MonitorIndex = 0;
        _loading = false;
        _host.Changed += OnPluginsChanged;
        SyncShowHosted();
        RebuildPresets();
        _stageFx = (int)Definition.StageFx;
    }

    public bool IsVinyl => Definition.Id == "vinyl-session";
    public string ProgressComponentName => IsVinyl ? "频谱" : "进度";

    /// <summary>唱片和警戒线都往舞台里嵌频谱面板，样式下拉这两套都露出来。</summary>
    public bool ShowsSpectrumStyle => IsVinyl || Definition.Layout == StageLayout.Crime;

    /// <summary>带 D3D 层的套装才给亮度滑杆，星轨和唱片没有这层可调。</summary>
    public bool ShowsEffectOpacity => Definition.StageFx != StageFx.None;

    /// <summary>舞台按它切整块版式，Classic 是星轨那套。</summary>
    public StageLayout Layout => Definition.Layout;

    /// <summary>演出特效层要的实时频谱，直接借宿主的共享采集，不另开设备。</summary>
    internal bool ReadSpectrum(Span<float> destination)
    {
        var ok = _host.ReadAudioSpectrum(destination);

        // 演出层主推送（后台定时器）、特效层和全息环（渲染线程）都会调进来，判拍状态要串行更新
        lock (_beatLock)
        {
            var timestamp = Stopwatch.GetTimestamp();
            var elapsed = _beatLastTimestamp == 0
                ? 0f
                : (float)Stopwatch.GetElapsedTime(_beatLastTimestamp, timestamp).TotalSeconds;
            _beatLastTimestamp = timestamp;

            // 断流时喂空频段：底噪和能量照常往下落，间隔计时也照常走
            ReadOnlySpan<float> bands = ok ? destination : default;
            var sample = _beatDetector.Sample(bands, elapsed);

            // 鼓点强度就是包络峰值，弱拍给低一点的峰值，残值没落完时不盖过它
            if (sample.BeatStrength > 0f) _beatPulse = Math.Max(_beatPulse, sample.BeatStrength);
        }

        return ok;
    }

    /// <summary>鼓点包络，0-1。打上来瞬间置 1，之后每帧往下掉，给封面这类要跟着节奏胀缩的元素用。</summary>
    public double BeatPulse => _beatPulse;
    public bool IsVinylSpectrumVisible => IsVinyl && IsProgressVisible;

    /// <summary>桌面舞台是不是正占着屏幕。桌面歌词看到这个就让位，别跟台上的词重影。</summary>
    public bool IsStageOnScreen => Enabled && !_updateSuspended && _stage is { IsVisible: true };

    public bool IsShowManuallyPaused => _manuallyPaused;
    private bool _fullscreenSuspended;

    /// <summary>全屏应用遮挡桌面时自动挂起演出层，退出全屏后恢复。</summary>
    public void SetFullscreenSuspended(bool suspended)
    {
        if (_fullscreenSuspended == suspended) return;
        _fullscreenSuspended = suspended;
        if (!Enabled || _manuallyPaused) return;

        if (suspended || _updateSuspended)
        {
            HideStage();
            _lyricsBoard.SetStageWants(false);
        }
        else
        {
            EnsureStage();
            _lyricsBoard.SetStageWants(true);
        }

        SyncShowHosted();
    }

    /// <summary>
    /// 强制更新弹窗期间临时收起桌面演出，不改写持久化的“桌面演出”开关。
    /// 弹窗关闭后按进入前的状态恢复，和全屏避让、手动暂停互不覆盖。
    /// </summary>
    public void SetUpdateSuspended(bool suspended)
    {
        if (_updateSuspended == suspended) return;
        _updateSuspended = suspended;

        if (!Enabled)
        {
            SyncShowHosted();
            return;
        }

        // 手动暂停和全屏避让时舞台本来就不该出现，恢复时也要等它们都结束。
        if (suspended || _manuallyPaused || _fullscreenSuspended)
        {
            HideStage();
            _lyricsBoard.SetStageWants(false);
        }
        else
        {
            EnsureStage();
            _lyricsBoard.SetStageWants(true);
        }

        SyncShowHosted();
    }

    public bool IsShowActive => Enabled && !_manuallyPaused && !_fullscreenSuspended && !_updateSuspended;

    public bool IsShowPaused => _manuallyPaused;

    /// <summary>托盘菜单临时暂停 / 恢复桌面演出，不改动持久化的“桌面演出”开关。</summary>
    public void ToggleShowPaused()
    {
        if (!Enabled) return;

        _manuallyPaused = !_manuallyPaused;
        if (_manuallyPaused)
        {
            HideStage();
            _lyricsBoard.SetStageWants(false);
        }
        else if (!_fullscreenSuspended && !_updateSuspended)
        {
            EnsureStage();
            _lyricsBoard.SetStageWants(true);
        }

        SyncShowHosted();
    }

    /// <summary>按指定状态暂停或恢复桌面演出（用于 GPU 保护机制）。</summary>
    public void SetShowPaused(bool paused)
    {
        if (!Enabled || _manuallyPaused == paused) return;
        ToggleShowPaused();
    }

    /// <summary>托盘菜单退出演出，直接关掉桌面演出开关。</summary>
    public void ExitShow() => Enabled = false;

    /// <summary>底部频谱的样式胶囊，名字和顺序都取自共享样式表，改成什么都能被频谱插件直接认出来。</summary>
    public IReadOnlyList<ShowSpectrumStyleOption> SpectrumStyleOptions { get; } =
        [.. SpectrumStyleCatalog.Entries.Select(entry => new ShowSpectrumStyleOption(entry.Name))];

    public ShowPreset Definition => _show.Definition;
    public string ShowName => Definition.Name;
    public string ShowEnglishName => Definition.EnglishName;
    public string ShowDescription => Definition.Description;

    public ObservableCollection<ShowPresetCard> Presets { get; } = new();

    [ObservableProperty] private string _activePresetId = ShowCatalog.Default.Id;

    public PlaybackProgress Progress => _progress;
    public IReadOnlyList<MonitorBounds> Monitors { get; private set; }
    public bool HasMultipleMonitors => Monitors.Count > 1;

    public MonitorBounds? SelectedMonitor
    {
        get => Monitors.FirstOrDefault(monitor => monitor.Index == MonitorIndex) ?? Monitors.FirstOrDefault();
        set
        {
            if (value is not null && value.Index != MonitorIndex)
                MonitorIndex = value.Index;
        }
    }

    [ObservableProperty] private bool _enabled;
    [ObservableProperty] private int _monitorIndex;
    [ObservableProperty] private ShowBackgroundSource _background;
    [ObservableProperty] private bool _showCover;
    [ObservableProperty] private bool _showLyrics;
    [ObservableProperty] private bool _showProgress;
    [ObservableProperty] private bool _showStageHeader = true;
    [ObservableProperty] private double _contentScale = 1.0;
    [ObservableProperty] private double _stageOpacity = 1.0;
    [ObservableProperty] private double _backgroundOpacity = 1.0;

    /// <summary>整层 D3D 的亮度，只有带这层的套装才露滑杆。</summary>
    [ObservableProperty] private double _effectOpacity = 1.0;
    [ObservableProperty] private bool _blockDesktop;
    [ObservableProperty] private string _spectrumStyle = SpectrumStyleCatalog.DefaultShowStyleName;

    [ObservableProperty] private ImageSource? _cover;
    [ObservableProperty] private string? _coverAccentHex;
    [ObservableProperty] private bool _hasCover;
    [ObservableProperty] private string _title = "次元电台";
    /// <summary>Apple Music 原名还原出的原名；播放器没给就是空。只给特效匹配拼歌名用，不对外暴露。</summary>
    private string _canonicalTitle = string.Empty;
    /// <summary>特效匹配用的歌名：播放器标题和原名拼一起给各特效层 contains 匹配，舞台显示的仍是 Title。</summary>
    [ObservableProperty] private string _effectTitle = "次元电台";
    [ObservableProperty] private string _artist = "等待音乐开始";
    [ObservableProperty] private string _album = string.Empty;
    [ObservableProperty] private string _sourceName = string.Empty;
    [ObservableProperty] private bool _hasSession;
    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private string _lyricText = string.Empty;
    [ObservableProperty] private LyricsPanelFrame? _lyricsPanel;
    [ObservableProperty] private string _lyricTranslation = string.Empty;
    [ObservableProperty] private string _lyricRomanization = string.Empty;
    private double _lyricElapsed;
    private double _lyricDuration;

    /// <summary>通知常驻歌词条拿的一帧，滚动按句内时间算。</summary>
    internal ToastLyricState ToastLyric => new(LyricText, LyricTranslation, _lyricElapsed, _lyricDuration);
    [ObservableProperty] private bool _showLyricsTranslation = true;
    [ObservableProperty] private bool _showLyricsRomanization = true;
    [ObservableProperty] private bool _hasLyric;
    [ObservableProperty] private string _sceneName = "未应用场景";

    public string StatusText => Enabled ? "开启" : "关闭";
    public string BackgroundHint => Background switch
    {
        ShowBackgroundSource.Wallpaper => "叠在当前场景壁纸上",
        ShowBackgroundSource.Artwork => "用当前封面生成模糊氛围",
        _ => "深色玻璃底"
    };

    public string OpacityText => $"{StageOpacity:P0}";
    public string BackgroundOpacityText => $"{BackgroundOpacity:P0}";
    public string EffectOpacityText => $"{EffectOpacity:P0}";
    public string ScaleText => $"{ContentScale:P0}";
    public string PlaybackStateText => IsPlaying ? "PLAYING" : HasSession ? "PAUSED" : "READY";

    public bool IsWallpaperBackground => Background == ShowBackgroundSource.Wallpaper;

    /// <summary>「不透出桌面底层」只对封面 / 玻璃背景有意义；选壁纸时本来就该透出桌面。</summary>
    public bool ShowsBlockDesktop => !IsWallpaperBackground;
    public bool IsArtworkBackground => Background == ShowBackgroundSource.Artwork;
    public bool IsGlassBackground => Background == ShowBackgroundSource.Glass;
    public bool IsArtworkBackdrop => IsArtworkBackground && HasCover;
    public bool IsGlassBackdrop => IsGlassBackground || (IsArtworkBackground && !HasCover);
    public bool IsBackdropVisible => IsArtworkBackdrop || IsGlassBackdrop;
    public bool IsCoverVisible => ShowCover;
    public GridLength CoverColumnWidth => ShowCover ? new GridLength(438) : new GridLength(0);
    public bool IsLyricVisible => ShowLyrics && HasLyric;
    public bool IsTranslationVisible => IsLyricVisible && ShowLyricsTranslation && !string.IsNullOrWhiteSpace(LyricTranslation);
    public bool IsRomanizationVisible => IsLyricVisible && ShowLyricsRomanization && !string.IsNullOrWhiteSpace(LyricRomanization);
    public bool IsProgressVisible => ShowProgress && HasSession;

    /// <summary>进入/离开演出页时告诉歌词板这一页要不要词。</summary>
    public void SetActive(bool active) => _lyricsBoard.SetPageWants(active);

    /// <summary>启动时如果上次开着演出，就把桌面舞台拉起来。</summary>
    public void StartIfEnabled()
    {
        if (!Enabled || _updateSuspended) return;

        EnsureStage();
        _lyricsBoard.SetStageWants(true);
    }

    public void Refresh()
    {
        Monitors = DimensionalRadio.Core.Wallpaper.Monitors.All();
        OnPropertyChanged(nameof(Monitors));
        OnPropertyChanged(nameof(SelectedMonitor));
        OnPropertyChanged(nameof(HasMultipleMonitors));

        if (Monitors.All(monitor => monitor.Index != MonitorIndex))
            MonitorIndex = 0;

        if (_host.LyricsPlugins.Count == 0)
        {
            LyricText = string.Empty;
            LyricTranslation = string.Empty;
            LyricRomanization = string.Empty;
            HasLyric = false;
        }

        var active = _show.Definition.Id;
        if (active != ActivePresetId)
        {
            ActivePresetId = active;
            ApplyPreset(Definition);
            _stageFx = (int)Definition.StageFx;
            OnPropertyChanged(nameof(Layout));
        }

        RebuildPresets();
    }

    private void RefreshEffectTitle()
    {
        var canonical = _canonicalTitle;
        EffectTitle = string.IsNullOrWhiteSpace(canonical) || string.Equals(canonical, Title, StringComparison.Ordinal)
            ? Title
            : $"{Title} {canonical}";
    }

    public void ApplyState(RadioState state)
    {
        var playback = state.Playback;

        Title = playback.HasSession && !string.IsNullOrWhiteSpace(playback.Title)
            ? playback.Title
            : "次元电台";
        _canonicalTitle = playback.CanonicalTitle ?? string.Empty;
        RefreshEffectTitle();
        Artist = string.IsNullOrWhiteSpace(playback.Artist)
            ? (playback.HasSession ? "未知歌手" : "等待音乐开始")
            : playback.Artist;
        Album = playback.Album ?? string.Empty;
        SourceName = playback.SourceName ?? string.Empty;
        HasSession = playback.HasSession;
        IsPlaying = playback.HasSession && playback.IsPlaying;
        SceneName = state.CurrentScene?.Name ?? "未应用场景";

        if (!ReferenceEquals(_lastArtworkBytes, playback.Artwork))
        {
            _lastArtworkBytes = playback.Artwork;
            if (playback.Artwork is { Length: > 0 })
            {
                _coverClearTimer.Stop();
                // 舞台封面 380px、背景虚化 640×360，统一按 640 解码。
                Cover = ArtworkImage.Create(playback.Artwork, 640);
                HasCover = Cover is not null;
                CoverAccentHex = CoverAccentExtractor.ExtractHex(playback.Artwork);
            }
            else if (!playback.HasSession)
            {
                _coverClearTimer.Stop();
                Cover = null;
                HasCover = false;
                CoverAccentHex = null;
            }
            else
            {
                // 切歌首帧常先报歌名后到封面，先保留上一张 1.5 秒避免闪空或跳背景
                _coverClearTimer.Stop();
                _coverClearTimer.Start();
            }
        }

        OnPropertyChanged(nameof(PlaybackStateText));
        OnPropertyChanged(nameof(IsProgressVisible));
    }

    private void OnLyricFrameUpdated(LyricFrame frame)
    {
        var hasLyricsPlugin = _host.LyricsPlugins.Count > 0;
        var playing = hasLyricsPlugin && frame.Playing;

        LyricText = playing ? frame.Text.Trim() : string.Empty;
        LyricTranslation = playing && !string.IsNullOrWhiteSpace(frame.Translation) ? frame.Translation.Trim() : string.Empty;
        LyricRomanization = playing && !string.IsNullOrWhiteSpace(frame.Romanization) ? frame.Romanization.Trim() : string.Empty;
        HasLyric = !string.IsNullOrWhiteSpace(LyricText);
        LyricsPanel = _lyricsBoard.CurrentPanelFrame;
        _lyricElapsed = playing ? frame.Elapsed : 0;
        _lyricDuration = playing ? frame.Duration : 0;
    }

    [RelayCommand]
    private void UseWallpaperBackground() => Background = ShowBackgroundSource.Wallpaper;

    [RelayCommand]
    private void UseArtworkBackground() => Background = ShowBackgroundSource.Artwork;

    [RelayCommand]
    private void UseGlassBackground() => Background = ShowBackgroundSource.Glass;

    [RelayCommand]
    private void SelectPreset(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || id == ActivePresetId) return;

        if (_savePending) SaveNow();

        var preset = _show.Select(id);
        ActivePresetId = preset.Id;
        ApplyPreset(preset);
        RebuildPresets();
        NotifyDefinition();
    }

    private void ApplyPreset(ShowPreset preset)
    {
        var loading = _loading;
        _loading = true;

        Background = preset.Background;
        ShowCover = preset.ShowCover;
        ShowLyrics = preset.ShowLyrics;
        ShowProgress = preset.ShowProgress;
        ContentScale = preset.ContentScale;
        StageOpacity = preset.Opacity;
        BackgroundOpacity = preset.BackgroundOpacity;

        _loading = loading;
    }

    private void RebuildPresets()
    {
        Presets.Clear();
        foreach (var preset in _show.Presets)
            Presets.Add(new ShowPresetCard(preset, preset.Id == ActivePresetId));
    }

    private void NotifyDefinition()
    {
        OnPropertyChanged(nameof(Definition));
        OnPropertyChanged(nameof(ShowName));
        OnPropertyChanged(nameof(ShowEnglishName));
        OnPropertyChanged(nameof(ShowDescription));
        OnPropertyChanged(nameof(IsVinyl));
        OnPropertyChanged(nameof(ProgressComponentName));
        OnPropertyChanged(nameof(IsVinylSpectrumVisible));
        OnPropertyChanged(nameof(ShowsSpectrumStyle));
        OnPropertyChanged(nameof(ShowsEffectOpacity));
        OnPropertyChanged(nameof(Layout));
        _stageFx = (int)Definition.StageFx;
        SyncShowHosted();
    }

    private void Persist()
    {
        if (_loading) return;

        _savePending = true;
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void SaveNow()
    {
        _savePending = false;

        _show.Save(new ShowOptions(
            ActivePresetId,
            Enabled,
            MonitorIndex,
            Background,
            ShowCover,
            ShowLyrics,
            ShowProgress,
            ContentScale,
            StageOpacity,
            BackgroundOpacity,
            SpectrumStyle,
            BlockDesktop,
            EffectOpacity,
            ShowLyricsTranslation,
            ShowLyricsRomanization,
            ShowStageHeader));
    }

    /// <summary>在调用线程创建插件内容。舞台线程和预览线程各自调用，不共享视觉树。</summary>
    internal IShowPanel? CreateShowPanel(string id)
    {
        try
        {
            return _host.Loaded.OfType<IShowPanelPlugin>()
                .FirstOrDefault(plugin => plugin.Id == id)?.CreateShowPanel();
        }
        catch (Exception exception)
        {
            RadioLog.Warn($"演出插件 {id} 创建嵌入内容失败", exception);
            return null;
        }
    }

    private void OnPluginsChanged() => SyncShowHosted();

    /// <summary>
    /// 唱片和警戒线都把插件面板嵌进舞台了，这两块的桌面窗口先收起；
    /// 换回星轨或关掉演出时恢复，插件的启用设置始终按用户自己的勾选。
    /// </summary>
    private void SyncShowHosted()
    {
        // 演出真正在屏上时才让插件面板接管；手动暂停、全屏避让、强更静默期间一律收起。
        var hosted = IsShowActive && (IsVinyl || Definition.Layout == Core.Show.StageLayout.Crime);
        foreach (var plugin in _host.Loaded.OfType<IShowPanelPlugin>()) plugin.ShowHosted = hosted;
    }

    private void EnsureStage()
    {
        _stage ??= new ShowStageHost(this);
        if (!_stage.Prepare())
        {
            RadioLog.Warn("演出层挂不上桌面，舞台先不显示");
            return;
        }

        _stage.PlaceToMonitor(MonitorIndex);
        if (!_stage.IsVisible) _stage.Show();

        // Show 之后 WPF 会把窗口再摆一次，重新插回图标层下面。
        _stage.PlaceToMonitor(MonitorIndex);
    }

    private void HideStage()
    {
        if (_stage is { IsVisible: true }) _stage.Hide();
    }

    public void Detach()
    {
        _saveTimer.Stop();
        _coverClearTimer.Stop();
        if (_savePending) SaveNow();

        _lyricsBoard.Updated -= OnLyricFrameUpdated;
        _host.Changed -= OnPluginsChanged;
        _lyricsBoard.SetStageWants(false);
        _lyricsBoard.SetPageWants(false);

        _stage?.Dispose();
        _stage = null;

        foreach (var plugin in _host.Loaded.OfType<IShowPanelPlugin>()) plugin.ShowHosted = false;
    }

    partial void OnEnabledChanged(bool value)
    {
        _manuallyPaused = false;
        OnPropertyChanged(nameof(StatusText));
        if (_loading) return;

        if (value)
        {
            if (!_updateSuspended)
            {
                EnsureStage();
                _lyricsBoard.SetStageWants(true);
            }
            if (_runtime.Settings.DesktopLyrics)
                (Application.Current.MainWindow as MainWindow)?.ShowToast("已开启桌面演出，桌面歌词已自动暂时隐藏");
        }
        else
        {
            HideStage();
            _lyricsBoard.SetStageWants(false);
        }

        SyncShowHosted();
        Persist();
    }

    partial void OnMonitorIndexChanged(int value)
    {
        OnPropertyChanged(nameof(SelectedMonitor));
        if (_stage is not null) _stage.PlaceToMonitor(value);
        Persist();
    }

    partial void OnBackgroundChanged(ShowBackgroundSource value)
    {
        OnPropertyChanged(nameof(IsWallpaperBackground));
        OnPropertyChanged(nameof(IsArtworkBackground));
        OnPropertyChanged(nameof(IsGlassBackground));
        OnPropertyChanged(nameof(IsArtworkBackdrop));
        OnPropertyChanged(nameof(IsGlassBackdrop));
        OnPropertyChanged(nameof(IsBackdropVisible));
        OnPropertyChanged(nameof(BackgroundHint));
        OnPropertyChanged(nameof(ShowsBlockDesktop));
        // 选壁纸就是要透出桌面：之前勾过的「不透出桌面底层」自动取消
        if (value == ShowBackgroundSource.Wallpaper && BlockDesktop) BlockDesktop = false;
        Persist();
    }

    partial void OnShowCoverChanged(bool value)
    {
        OnPropertyChanged(nameof(IsCoverVisible));
        OnPropertyChanged(nameof(CoverColumnWidth));
        Persist();
    }

    partial void OnShowLyricsChanged(bool value)
    {
        OnPropertyChanged(nameof(IsLyricVisible));
        OnPropertyChanged(nameof(IsTranslationVisible));
        OnPropertyChanged(nameof(IsRomanizationVisible));
        Persist();
    }

    partial void OnShowLyricsTranslationChanged(bool value)
    {
        OnPropertyChanged(nameof(IsTranslationVisible));
        Persist();
    }

    partial void OnShowLyricsRomanizationChanged(bool value)
    {
        OnPropertyChanged(nameof(IsRomanizationVisible));
        Persist();
    }

    partial void OnShowProgressChanged(bool value)
    {
        OnPropertyChanged(nameof(IsProgressVisible));
        OnPropertyChanged(nameof(IsVinylSpectrumVisible));
        Persist();
    }

    partial void OnShowStageHeaderChanged(bool value) => Persist();

    /// <summary>点频谱样式胶囊时调用；样式名直接取 <see cref="SpectrumStyleOptions"/> 里的名字。</summary>
    [RelayCommand]
    private void SelectSpectrumStyle(string? style)
    {
        if (!string.IsNullOrWhiteSpace(style)) SpectrumStyle = style;
    }

    [RelayCommand]
    private void ResetContentScale() => ContentScale = 1.0;

    [RelayCommand]
    private void ResetStageOpacity() => StageOpacity = 1.0;

    [RelayCommand]
    private void ResetBackgroundOpacity() => BackgroundOpacity = 1.0;

    [RelayCommand]
    private void ResetEffectOpacity() => EffectOpacity = 1.0;

    partial void OnSpectrumStyleChanged(string value)
    {
        SyncSpectrumStyleSelection();
        OnPropertyChanged(nameof(IsVinylSpectrumVisible));
        Persist();
    }

    /// <summary>胶囊的选中态跟着当前样式名走；构造时载入的样式恰好是默认值也要对一次。</summary>
    private void SyncSpectrumStyleSelection()
    {
        foreach (var option in SpectrumStyleOptions)
            option.IsSelected = string.Equals(option.Name, SpectrumStyle, StringComparison.Ordinal);
    }

    partial void OnContentScaleChanged(double value)
    {
        OnPropertyChanged(nameof(ScaleText));
        Persist();
    }

    partial void OnStageOpacityChanged(double value)
    {
        OnPropertyChanged(nameof(OpacityText));
        Persist();
    }

    partial void OnBackgroundOpacityChanged(double value)
    {
        OnPropertyChanged(nameof(BackgroundOpacityText));
        Persist();
    }

    partial void OnEffectOpacityChanged(double value)
    {
        OnPropertyChanged(nameof(EffectOpacityText));
        Persist();
    }

    partial void OnBlockDesktopChanged(bool value) => Persist();

    partial void OnHasCoverChanged(bool value)
    {
        OnPropertyChanged(nameof(IsArtworkBackdrop));
        OnPropertyChanged(nameof(IsGlassBackdrop));
        OnPropertyChanged(nameof(IsBackdropVisible));
    }

    partial void OnHasLyricChanged(bool value)
    {
        OnPropertyChanged(nameof(IsLyricVisible));
        OnPropertyChanged(nameof(IsTranslationVisible));
        OnPropertyChanged(nameof(IsRomanizationVisible));
    }

    partial void OnLyricTranslationChanged(string value) =>
        OnPropertyChanged(nameof(IsTranslationVisible));

    partial void OnLyricRomanizationChanged(string value) =>
        OnPropertyChanged(nameof(IsRomanizationVisible));

    partial void OnHasSessionChanged(bool value)
    {
        OnPropertyChanged(nameof(IsProgressVisible));
        OnPropertyChanged(nameof(IsVinylSpectrumVisible));
    }

    partial void OnIsPlayingChanged(bool value) =>
        OnPropertyChanged(nameof(PlaybackStateText));
}
