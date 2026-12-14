using System.Collections.ObjectModel;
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

namespace DimensionalRadio.App.ViewModels;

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

    private float _beatPrevLow;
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
        ShowProgress = options.ShowProgress;
        ContentScale = options.ContentScale;
        StageOpacity = options.Opacity;
        BackgroundOpacity = options.BackgroundOpacity;
        BlockDesktop = options.BlockDesktop;
        SpectrumStyle = options.SpectrumStyle;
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
        if (ok && destination.Length >= 5)
        {
            // 低频上升沿当鼓点，阈值压低一点，安静段落别乱跳
            var low = (destination[0] + destination[1] + destination[2] + destination[3] + destination[4]) / 5f;
            var rise = low - _beatPrevLow;
            _beatPrevLow = low;
            if (rise > 0.09f) _beatPulse = 1f;
        }

        return ok;
    }

    /// <summary>鼓点包络，0-1。打上来瞬间置 1，之后每帧往下掉，给封面这类要跟着节奏胀缩的元素用。</summary>
    public double BeatPulse => _beatPulse;
    public bool IsVinylSpectrumVisible => IsVinyl && IsProgressVisible;

    /// <summary>桌面舞台是不是正占着屏幕。桌面歌词看到这个就让位，别跟台上的词重影。</summary>
    public bool IsStageOnScreen => Enabled && _stage is { IsVisible: true };

    public bool IsShowManuallyPaused => _manuallyPaused;
    private bool _fullscreenSuspended;

    /// <summary>全屏应用遮挡桌面时自动挂起演出层，退出全屏后恢复。</summary>
    public void SetFullscreenSuspended(bool suspended)
    {
        if (_fullscreenSuspended == suspended) return;
        _fullscreenSuspended = suspended;
        if (!Enabled || _manuallyPaused) return;

        if (suspended)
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

    public bool IsShowActive => Enabled && !_manuallyPaused && !_fullscreenSuspended;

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
        else if (!_fullscreenSuspended)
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

    /// <summary>底部频谱的可选样式，值直接喂给频谱插件。</summary>
    public IReadOnlyList<string> SpectrumStyles { get; } =
        ["柱状", "对称柱状", "像素柱", "波形", "光点", "面积"];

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
    [ObservableProperty] private double _contentScale = 1.0;
    [ObservableProperty] private double _stageOpacity = 1.0;
    [ObservableProperty] private double _backgroundOpacity = 1.0;

    /// <summary>整层 D3D 的亮度，只有带这层的套装才露滑杆。</summary>
    [ObservableProperty] private double _effectOpacity = 1.0;
    [ObservableProperty] private bool _blockDesktop;
    [ObservableProperty] private string _spectrumStyle = "对称柱状";

    [ObservableProperty] private ImageSource? _cover;
    [ObservableProperty] private string? _coverAccentHex;
    [ObservableProperty] private bool _hasCover;
    [ObservableProperty] private string _title = "次元电台";
    [ObservableProperty] private string _artist = "等待音乐开始";
    [ObservableProperty] private string _album = string.Empty;
    [ObservableProperty] private string _sourceName = string.Empty;
    [ObservableProperty] private bool _hasSession;
    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private string _lyricText = string.Empty;
    [ObservableProperty] private LyricsPanelFrame? _lyricsPanel;
    [ObservableProperty] private string _lyricTranslation = string.Empty;
    [ObservableProperty] private string _lyricRomanization = string.Empty;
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
        if (!Enabled) return;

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

    public void ApplyState(RadioState state)
    {
        var playback = state.Playback;

        Title = playback.HasSession && !string.IsNullOrWhiteSpace(playback.Title)
            ? playback.Title
            : "次元电台";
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
                Cover = ArtworkImage.Create(playback.Artwork);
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
            ShowLyricsRomanization));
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
        var hosted = Enabled && (IsVinyl || Definition.Layout == Core.Show.StageLayout.Crime);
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
            EnsureStage();
            _lyricsBoard.SetStageWants(true);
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

    partial void OnSpectrumStyleChanged(string value)
    {
        OnPropertyChanged(nameof(IsVinylSpectrumVisible));
        Persist();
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
