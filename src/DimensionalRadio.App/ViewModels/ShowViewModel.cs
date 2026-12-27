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
public readonly record struct ToastLyricState(string Text, string Translation, string Romanization, double Elapsed, double Duration);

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
    /// <summary>每块勾选的显示器各一台舞台，按显示器编号索引。</summary>
    private readonly SortedDictionary<int, ShowStageHost> _stages = [];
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
        RebuildMonitorOptions(options.MonitorIndexes);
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
        VinylColor = ShowVinylColors.Normalize(options.VinylColor);
        EffectOpacity = options.EffectOpacity;
        ActivePresetId = _show.Definition.Id;
        if (Definition.Layout == StageLayout.Custom)
            SyncFromCustomScene(Definition.Scene);
        _loading = false;
        _host.Changed += OnPluginsChanged;
        SyncShowHosted();
        RebuildPresets();
        Plaza = new ShowPlazaViewModel(runtime, this);
        _stageFx = (int)Definition.StageFx;
    }

    public bool IsVinyl => Definition.Id == "vinyl-session";
    public string ProgressComponentName => IsVinyl ? "频谱" : "进度";

    /// <summary>唱片、警戒线和带频谱元素的自定义演出都露频谱样式胶囊。</summary>
    public bool ShowsSpectrumStyle => IsVinyl || Definition.Layout == StageLayout.Crime || HasCustomSpectrum;

    public Brush VinylColorBrush
    {
        get
        {
            try
            {
                var color = (Color)ColorConverter.ConvertFromString(ShowVinylColors.Normalize(VinylColor));
                var brush = new SolidColorBrush(color);
                brush.Freeze();
                return brush;
            }
            catch
            {
                var brush = new SolidColorBrush(Color.FromRgb(0xF1, 0xED, 0xF6));
                brush.Freeze();
                return brush;
            }
        }
    }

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
    public bool IsStageOnScreen => Enabled && !_updateSuspended && _stages.Values.Any(stage => stage.IsVisible);

    public bool IsShowManuallyPaused => _manuallyPaused;
    private bool _fullscreenSuspended;
    private bool IsSuppressedByMediaIdle => _runtime.Settings.ShowOnlyWhenMediaActive && !HasSession;

    /// <summary>全屏应用遮挡桌面时自动挂起演出层，退出全屏后恢复。</summary>
    public void SetFullscreenSuspended(bool suspended)
    {
        if (_fullscreenSuspended == suspended) return;
        _fullscreenSuspended = suspended;
        SyncAutoPowerState();
    }

    /// <summary>
    /// 按当前演出开关、媒体源状态（仅在歌曲播放时启动演出）、手动暂停与全屏/更新挂起状态，
    /// 统一决定桌面演出层是释放、隐藏还是加载显示。
    /// </summary>
    public void SyncAutoPowerState()
    {
        if (!Enabled) return;

        if (IsSuppressedByMediaIdle)
        {
            ReleaseStage();
            _lyricsBoard.SetStageWants(false);
        }
        else if (_manuallyPaused || _fullscreenSuspended || _updateSuspended)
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

        SyncAutoPowerState();
    }

    public bool IsShowActive => Enabled && !_manuallyPaused && !_fullscreenSuspended && !_updateSuspended && !IsSuppressedByMediaIdle;

    public bool IsShowPaused => _manuallyPaused;

    /// <summary>托盘菜单临时暂停 / 恢复桌面演出，不改动持久化的“桌面演出”开关。</summary>
    public void ToggleShowPaused()
    {
        if (!Enabled) return;

        _manuallyPaused = !_manuallyPaused;
        SyncAutoPowerState();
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
    public bool IsCustom => Definition.Layout == StageLayout.Custom && Definition.Scene is not null;
    public ShowScene? Scene => Definition.Scene;
    public string EditorButtonText => IsCustom ? "编辑版式" : "新建自定义演出";

    private bool HasCustomCover => IsCustom && Scene?.Elements.Any(e => e.Kind == ShowElementKind.Cover) == true;
    private bool HasCustomLyrics => IsCustom && Scene?.Elements.Any(e => e.Kind is ShowElementKind.Lyrics or ShowElementKind.LyricsPanel) == true;
    private bool HasCustomProgress => IsCustom && Scene?.Elements.Any(e => e.Kind == ShowElementKind.Progress) == true;
    private bool HasCustomHeader => IsCustom && Scene?.Elements.Any(e => e.Kind is ShowElementKind.Header or ShowElementKind.ShowTitle or ShowElementKind.PlaybackStatus) == true;
    private bool HasCustomSpectrum => IsCustom && Scene?.Elements.Any(e => e.Kind == ShowElementKind.Spectrum) == true;

    public bool ShowsCoverToggle => !IsCustom || HasCustomCover;
    public bool ShowsLyricsToggle => !IsCustom || HasCustomLyrics;
    public bool ShowsProgressToggle => !IsCustom || HasCustomProgress;
    public bool ShowsStageHeaderToggle => !IsCustom || HasCustomHeader;
    public bool ShowsContentPillsRow => !IsCustom || HasCustomCover || HasCustomLyrics || HasCustomProgress || HasCustomHeader;
    public bool ShowsContentOptions => !IsCustom || HasCustomCover || HasCustomLyrics || HasCustomProgress || HasCustomHeader || HasCustomSpectrum;

    /// <summary>点了“编辑版式 / 新建自定义”后交给主窗口开编辑器。</summary>
    public event EventHandler? EditorRequested;

    public ShowPlazaViewModel Plaza { get; }

    public IReadOnlyList<string> Sections { get; } = ["我的演出", "演出广场"];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMyShowsTab))]
    [NotifyPropertyChangedFor(nameof(IsPlazaTab))]
    private string _selectedSection = "我的演出";

    public bool IsMyShowsTab => SelectedSection == "我的演出";
    public bool IsPlazaTab => SelectedSection == "演出广场";

    partial void OnSelectedSectionChanged(string value)
    {
        if (value == "演出广场")
            Plaza.EnsureLoaded();
    }

    public void SwitchToMyShowsTab() => SelectedSection = "我的演出";

    public void ActivateInstalledPresetFromPlaza(string presetId)
    {
        SelectPreset(presetId);
        SelectedSection = "我的演出";
    }

    public ObservableCollection<ShowPresetCard> Presets { get; } = new();

    [ObservableProperty] private string _activePresetId = ShowCatalog.Default.Id;

    public PlaybackProgress Progress => _progress;
    public IReadOnlyList<MonitorBounds> Monitors { get; private set; }

    /// <summary>演出页的显示器勾选项，可以同时勾多块。</summary>
    public ObservableCollection<MonitorOption> MonitorOptions { get; } = [];

    [ObservableProperty] private bool _enabled;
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
    [ObservableProperty] private string _vinylColor = ShowVinylColors.Default;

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
    internal ToastLyricState ToastLyric => new(LyricText, LyricTranslation, LyricRomanization, _lyricElapsed, _lyricDuration);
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

        // 重建勾选项时别把「补选主屏」当成用户操作触发一次保存。
        var wasLoading = _loading;
        _loading = true;
        RebuildMonitorOptions();
        _loading = wasLoading;
        OnPropertyChanged(nameof(Monitors));

        if (IsShowActive) EnsureStage();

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
        var wasHasSession = HasSession;
        HasSession = playback.HasSession;
        IsPlaying = playback.HasSession && playback.IsPlaying;
        SceneName = state.CurrentScene?.Name ?? "未应用场景";
        if (Enabled && (wasHasSession != HasSession || (_stages.Count == 0 && !IsSuppressedByMediaIdle && !_manuallyPaused && !_fullscreenSuspended && !_updateSuspended)))
            SyncAutoPowerState();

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
    private void OpenEditor() => EditorRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private void ExportCustomPreset()
    {
        if (!IsCustom) return;
        if (_savePending) SaveNow();

        var preset = _show.Definition;
        var owner = System.Windows.Application.Current.MainWindow;
        var initialAuthor = !string.IsNullOrWhiteSpace(preset.Author) ? preset.Author : (_runtime.Settings.PackAuthor ?? string.Empty);
        var initialVersion = !string.IsNullOrWhiteSpace(preset.Version) ? preset.Version : "1.0";
        if (!ConfirmWindow.TryPromptPackageExportMeta(
            owner,
            "导出演出信息",
            "演出名称：",
            preset.Name,
            initialAuthor,
            initialVersion,
            "导出后打开投稿页面（提交收录）",
            out var name,
            out var author,
            out var version,
            out var submitForListing))
            return;

        if (!string.Equals(author, _runtime.Settings.PackAuthor, StringComparison.Ordinal))
        {
            var updated = _runtime.Settings.Clone();
            updated.PackAuthor = author;
            _runtime.UpdateSettings(updated);
        }

        var displayName = string.IsNullOrWhiteSpace(name) ? preset.Name : name;
        var safeName = AppPaths.SanitizeName(displayName, "custom-show");
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "导出自定义演出",
            Filter = $"次元电台演出包 (*{Core.Show.ShowPresetTransfer.FileExtension})|*{Core.Show.ShowPresetTransfer.FileExtension}",
            DefaultExt = Core.Show.ShowPresetTransfer.FileExtension,
            FileName = $"{safeName}{Core.Show.ShowPresetTransfer.FileExtension}"
        };
        if (dialog.ShowDialog(owner) != true) return;

        try
        {
            Core.Show.ShowPresetTransfer.Export(preset, dialog.FileName, author, version, displayName);
            if (submitForListing)
            {
                var displayAuthor = string.IsNullOrWhiteSpace(author) ? "匿名" : author;
                var displayVersion = string.IsNullOrWhiteSpace(version) ? "1.0" : version;
                var title = Uri.EscapeDataString($"[演出投稿] {displayName}");
                var body = Uri.EscapeDataString(
                    $"### 演出名称\n{displayName}\n\n" +
                    $"### 作者署名\n{displayAuthor}\n\n" +
                    $"### 版本\n{displayVersion}\n\n" +
                    $"### 演出文件\n请把刚导出的 `{System.IO.Path.GetFileName(dialog.FileName)}` 拖入此 Issue 上传，并附一张预览截图。\n");
                Shell.OpenUrl($"https://github.com/DimensionalRadio/DimensionalRadio-Shows/issues/new?title={title}&body={body}");
                try
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{dialog.FileName}\"") { UseShellExecute = true });
                }
                catch (Exception ex)
                {
                    RadioLog.Warn("定位导出演出文件失败", ex);
                }
            }
            else
            {
                (owner as MainWindow)?.ShowToast($"已导出演出「{preset.Name}」");
            }
        }
        catch (Exception exception)
        {
            RadioLog.Warn("导出自定义演出失败", exception);
            ConfirmWindow.Alert(owner, "导出失败", exception.Message);
        }
    }

    [RelayCommand]
    private void ImportCustomPreset()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "导入自定义演出",
            Filter = $"次元电台演出包 (*{Core.Show.ShowPresetTransfer.FileExtension})|*{Core.Show.ShowPresetTransfer.FileExtension}"
        };
        if (dialog.ShowDialog() != true) return;

        try
        {
            if (!PackageImportConfirm.ConfirmShow(Application.Current.MainWindow, dialog.FileName)) return;
            var name = ImportCustomPresetFromFile(dialog.FileName);
            (Application.Current.MainWindow as MainWindow)?.ShowToast($"已导入演出「{name}」");
        }
        catch (Exception exception)
        {
            RadioLog.Warn("导入自定义演出失败", exception);
            ConfirmWindow.Alert(Application.Current.MainWindow, "导入失败", exception.Message);
        }
    }

    /// <summary>确认之后把演出包写进本地套装并切过去；传入 replacePresetId 时原地覆盖升级旧版。</summary>
    public string ImportCustomPresetFromFile(string path, string? replacePresetId = null)
    {
        var imported = Core.Show.ShowPresetTransfer.Import(path, _show, replacePresetId);
        ActivePresetId = imported.Id;
        var selected = _show.Select(imported.Id);
        ApplyPreset(selected);
        RebuildPresets();
        NotifyDefinition();
        return imported.Name;
    }

    /// <summary>以默认构图新建一套自定义演出并切过去，供编辑器接手。</summary>
    public ShowPreset CreateCustomPreset()
    {
        if (_savePending) SaveNow();

        var preset = _show.CreateCustom(null, ShowScene.CreateDefault());
        ActivePresetId = preset.Id;
        var selected = _show.Select(preset.Id);
        ApplyPreset(selected);
        RebuildPresets();
        NotifyDefinition();
        return selected;
    }

    /// <summary>编辑器自动保存时回写自定义套装的名称和版式，显示参数以设置里的当前值为准。</summary>
    public void UpdateCustomPreset(string id, string name, ShowScene scene)
    {
        // 背景开关这些参数走另一条防抖保存链，先把没落盘的改动写掉再合并，免得旧背景覆盖回去。
        if (_savePending) SaveNow();

        var existing = _show.Presets.FirstOrDefault(preset => preset.Id == id);
        if (existing is null || existing.IsBuiltIn) return;

        var trimmed = string.IsNullOrWhiteSpace(name) ? existing.Name : name.Trim();
        var updated = existing with { Name = trimmed, Scene = scene.Clone() };
        if (!_show.UpdateCustom(updated)) return;

        RebuildPresets();
        if (id == ActivePresetId)
        {
            SyncFromCustomScene(updated.Scene);
            NotifyDefinition();
        }
    }

    [RelayCommand(CanExecute = nameof(IsCustom))]
    private void DeleteCustom()
    {
        if (!IsCustom) return;
        DeleteCustomPreset(ActivePresetId);
    }

    private void DeleteCustomPreset(string id)
    {
        var presetName = Presets.FirstOrDefault(p => p.Id == id)?.Name ?? "该自定义演出";
        if (!ConfirmWindow.Show(
                Application.Current.MainWindow,
                "删除自定义演出",
                $"确定要删除「{presetName}」吗？删除后无法恢复。",
                "删除"))
            return;

        if (_savePending) SaveNow();
        if (!_show.DeleteCustom(id)) return;
        if (ActivePresetId == id)
        {
            ActivePresetId = Definition.Id;
            ApplyPreset(Definition);
        }
        RebuildPresets();
        NotifyDefinition();
        Plaza.SyncInstalledStates();
        (Application.Current.MainWindow as MainWindow)?.ShowToast($"已删除演出「{presetName}」");
    }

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

        if (preset.Layout == StageLayout.Custom && preset.Scene is not null)
        {
            SyncFromCustomScene(preset.Scene);
        }
        else
        {
            var options = _show.Options;
            ShowLyricsTranslation = options.ShowLyricsTranslation;
            ShowLyricsRomanization = options.ShowLyricsRomanization;
            ShowStageHeader = options.ShowStageHeader;
            SpectrumStyle = SpectrumStyleCatalog.NormalizeName(options.SpectrumStyle);
            SyncSpectrumStyleSelection();
        }

        _loading = loading;
    }

    /// <summary>从自定义版式元素同步演出页快捷开关与频谱样式状态。</summary>
    private void SyncFromCustomScene(ShowScene? scene)
    {
        if (scene is null) return;

        var loading = _loading;
        _loading = true;

        var covers = scene.Elements.Where(e => e.Kind == ShowElementKind.Cover).ToList();
        if (covers.Count > 0)
            ShowCover = covers.Any(e => e.IsVisible);

        var lyrics = scene.Elements.Where(e => e.Kind is ShowElementKind.Lyrics or ShowElementKind.LyricsPanel).ToList();
        if (lyrics.Count > 0)
        {
            ShowLyrics = lyrics.Any(e => e.IsVisible);
            ShowLyricsTranslation = lyrics.Any(e => e.ShowTranslation);
            ShowLyricsRomanization = lyrics.Any(e => e.ShowRomanization);
        }

        var progresses = scene.Elements.Where(e => e.Kind == ShowElementKind.Progress).ToList();
        if (progresses.Count > 0)
            ShowProgress = progresses.Any(e => e.IsVisible);

        var headers = scene.Elements.Where(e => e.Kind is ShowElementKind.Header or ShowElementKind.ShowTitle or ShowElementKind.PlaybackStatus).ToList();
        if (headers.Count > 0)
            ShowStageHeader = headers.Any(e => e.IsVisible);

        var spectrum = scene.Elements.FirstOrDefault(e => e.Kind == ShowElementKind.Spectrum);
        if (spectrum is not null)
        {
            SpectrumStyle = SpectrumStyleCatalog.NormalizeName(spectrum.SpectrumStyle);
            SyncSpectrumStyleSelection();
        }

        _loading = loading;
    }

    /// <summary>把演出页快捷开关的改动写回当前自定义演出版式，不动内置套装全局选项。</summary>
    private void ApplyCustomSceneOption(Action<ShowScene> mutate)
    {
        if (!IsCustom || _loading || Definition.Scene is null) return;

        var scene = Definition.Scene.Clone();
        mutate(scene);
        if (!_show.UpdateCustom(Definition with { Scene = scene })) return;

        OnPropertyChanged(nameof(Definition));
        OnPropertyChanged(nameof(Scene));
        SyncShowHosted();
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
        OnPropertyChanged(nameof(IsCustom));
        DeleteCustomCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(Scene));
        OnPropertyChanged(nameof(EditorButtonText));
        OnPropertyChanged(nameof(ShowsCoverToggle));
        OnPropertyChanged(nameof(ShowsLyricsToggle));
        OnPropertyChanged(nameof(ShowsProgressToggle));
        OnPropertyChanged(nameof(ShowsStageHeaderToggle));
        OnPropertyChanged(nameof(ShowsContentPillsRow));
        OnPropertyChanged(nameof(ShowsContentOptions));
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
            SelectedMonitorIndexes(),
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
            ShowStageHeader,
            VinylColor));
    }

    /// <summary>在调用线程创建插件内容。舞台线程和预览线程各自调用，不共享视觉树。</summary>
    internal IShowPanel? CreateShowPanel(string id)
    {
        var plugin = _host.Loaded.OfType<IShowPanelPlugin>()
            .FirstOrDefault(plugin => plugin.Id == id);
        if (plugin is null) return null;

        try
        {
            return plugin.CreateShowPanel();
        }
        catch (Exception exception)
        {
            if (!_host.ReportPluginException(plugin, exception, "创建演出面板"))
                RadioLog.Warn($"演出插件 {id} 创建嵌入内容失败", exception);
            return null;
        }
    }

    /// <summary>按清单里的中文插件名检查当前是否缺少对应演出插件。</summary>
    internal IReadOnlyList<string> GetMissingShowPlugins(IEnumerable<string>? requiredNames)
    {
        if (requiredNames is null) return [];

        var plugins = _host.Loaded.OfType<IShowPanelPlugin>().ToList();
        var hasLyrics = plugins.Any(p => p.Id.Contains("lyric", StringComparison.OrdinalIgnoreCase));
        var hasSpectrum = plugins.Any(p => p.Id.Contains("spectrum", StringComparison.OrdinalIgnoreCase));
        var missing = new List<string>();

        foreach (var raw in requiredNames)
        {
            var name = raw?.Trim() ?? "";
            if (string.IsNullOrEmpty(name)) continue;

            var needLyrics = name.Contains("歌词", StringComparison.OrdinalIgnoreCase) || name.Contains("lyric", StringComparison.OrdinalIgnoreCase);
            var needSpectrum = name.Contains("频谱", StringComparison.OrdinalIgnoreCase) || name.Contains("spectrum", StringComparison.OrdinalIgnoreCase);

            if (needLyrics && !hasLyrics && !missing.Contains(name))
                missing.Add(name);
            else if (needSpectrum && !hasSpectrum && !missing.Contains(name))
                missing.Add(name);
        }

        return missing;
    }

    /// <summary>按实际版式元素检查当前是否缺少对应演出插件。</summary>
    internal IReadOnlyList<string> GetMissingShowPlugins(ShowScene? scene)
    {
        if (scene is null) return [];

        var required = new List<string>();
        if (scene.Elements.Any(e => e.IsVisible && e.Kind == ShowElementKind.LyricsPanel))
            required.Add("歌词面板");
        if (scene.Elements.Any(e => e.IsVisible && e.Kind == ShowElementKind.Spectrum))
            required.Add("桌面频谱");
        return GetMissingShowPlugins(required);
    }

    private void OnPluginsChanged()
    {
        SyncShowHosted();
        Plaza?.SyncPluginStates();
        // 装卸频谱或歌词面板插件后，舞台和编辑器要重新决定嵌面板还是显示缺插件提示。
        ShowPanelsRevision++;
        OnPropertyChanged(nameof(ShowPanelsRevision));
    }

    /// <summary>插件装卸一次就变一次，舞台和编辑器靠它知道要重新挂插件面板。</summary>
    public int ShowPanelsRevision { get; private set; }

    /// <summary>
    /// 唱片和警戒线都把插件面板嵌进舞台了，这两块的桌面窗口先收起；
    /// 换回星轨或关掉演出时恢复，插件的启用设置始终按用户自己的勾选。
    /// </summary>
    private void SyncShowHosted()
    {
        // 演出真正在屏上时才让插件面板接管；手动暂停、全屏避让、强更静默期间一律收起。
        var builtInHosted = IsShowActive && (IsVinyl || Definition.Layout == Core.Show.StageLayout.Crime);
        var customScene = IsShowActive && IsCustom ? Scene : null;
        var hasCustomSpectrum = customScene?.Elements.Any(e => e.IsVisible && e.Kind == Core.Show.ShowElementKind.Spectrum) == true;
        var hasCustomLyrics = customScene?.Elements.Any(e => e.IsVisible && e.Kind == Core.Show.ShowElementKind.LyricsPanel) == true;

        foreach (var plugin in _host.Loaded.OfType<IShowPanelPlugin>())
        {
            var hosted = builtInHosted || (customScene is not null && (
                (hasCustomSpectrum && plugin.Id.Contains("spectrum", StringComparison.OrdinalIgnoreCase)) ||
                (hasCustomLyrics && plugin.Id.Contains("lyric", StringComparison.OrdinalIgnoreCase))));
            try
            {
                plugin.ShowHosted = hosted;
            }
            catch (Exception exception)
            {
                _host.ReportPluginException(plugin, exception, "切换演出内嵌状态");
            }
        }
    }

    /// <summary>演出当前勾选的显示器编号，至少一块（主屏）。</summary>
    private IReadOnlyList<int> SelectedMonitorIndexes()
    {
        var selected = MonitorOptions.Where(option => option.IsSelected).Select(option => option.Index).Order().ToList();
        if (selected.Count == 0) selected.Add(0);
        return selected;
    }

    /// <summary>按勾选状态重建显示器选项；不传就沿用当前勾选，一块都没勾时落到第一块屏。</summary>
    private void RebuildMonitorOptions(IEnumerable<int>? selectedIndexes = null)
    {
        var selected = (selectedIndexes ?? SelectedMonitorIndexes()).ToHashSet();
        var items = Monitors
            .Select(monitor => new MonitorOption(monitor.Index, monitor.Label, selected.Contains(monitor.Index), OnMonitorToggled))
            .ToList();
        if (items.Count > 0 && items.All(item => !item.IsSelected)) items[0].IsSelected = true;

        MonitorOptions.Clear();
        foreach (var item in items) MonitorOptions.Add(item);
    }

    private void OnMonitorToggled()
    {
        if (_loading) return;

        // 至少保留一块屏；全取消就把第一块勾回去，这次勾选会再回调进来走完保存。
        if (MonitorOptions.Count > 0 && MonitorOptions.All(option => !option.IsSelected))
        {
            MonitorOptions[0].IsSelected = true;
            return;
        }

        if (IsShowActive) EnsureStage();
        Persist();
    }

    private void EnsureStage()
    {
        var wanted = SelectedMonitorIndexes();

        foreach (var index in _stages.Keys.Where(index => !wanted.Contains(index)).ToList())
        {
            _stages[index].Dispose();
            _stages.Remove(index);
        }

        foreach (var index in wanted)
        {
            if (!_stages.TryGetValue(index, out var stage))
            {
                stage = new ShowStageHost(this, index);
                _stages[index] = stage;
            }

            if (!stage.Prepare())
            {
                RadioLog.Warn($"演出层挂不上桌面（显示器 {index}），这块屏先不显示舞台");
                continue;
            }

            stage.PlaceToMonitor(index);
            if (!stage.IsVisible) stage.Show();

            // Show 之后 WPF 会把窗口再摆一次，重新插回图标层下面。
            stage.PlaceToMonitor(index);
        }
    }

    private void HideStage()
    {
        foreach (var stage in _stages.Values)
            if (stage.IsVisible)
                stage.Hide();
    }

    private void ReleaseStage()
    {
        if (_stages.Count == 0) return;
        foreach (var stage in _stages.Values) stage.Dispose();
        _stages.Clear();
    }

    public void Detach()
    {
        _beatTimer.Stop();
        _saveTimer.Stop();
        _coverClearTimer.Stop();
        if (_savePending) SaveNow();

        _lyricsBoard.Updated -= OnLyricFrameUpdated;
        _host.Changed -= OnPluginsChanged;
        _lyricsBoard.SetStageWants(false);
        _lyricsBoard.SetPageWants(false);

        foreach (var stage in _stages.Values) stage.Dispose();
        _stages.Clear();

        foreach (var plugin in _host.Loaded.OfType<IShowPanelPlugin>())
            try { plugin.ShowHosted = false; } catch { /* 收尾阶段不让插件异常拦住退出 */ }
    }

    partial void OnEnabledChanged(bool value)
    {
        _manuallyPaused = false;
        OnPropertyChanged(nameof(StatusText));
        if (_loading) return;

        if (value)
        {
            SyncAutoPowerState();
            if (_runtime.Settings.DesktopLyrics && !IsSuppressedByMediaIdle)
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
        if (IsCustom)
            ApplyCustomSceneOption(s =>
            {
                foreach (var e in s.Elements.Where(e => e.Kind == ShowElementKind.Cover))
                    e.IsVisible = value;
            });
        else
            Persist();
    }

    partial void OnShowLyricsChanged(bool value)
    {
        OnPropertyChanged(nameof(IsLyricVisible));
        OnPropertyChanged(nameof(IsTranslationVisible));
        OnPropertyChanged(nameof(IsRomanizationVisible));
        if (IsCustom)
            ApplyCustomSceneOption(s =>
            {
                foreach (var e in s.Elements.Where(e => e.Kind is ShowElementKind.Lyrics or ShowElementKind.LyricsPanel))
                    e.IsVisible = value;
            });
        else
            Persist();
    }

    partial void OnShowLyricsTranslationChanged(bool value)
    {
        OnPropertyChanged(nameof(IsTranslationVisible));
        if (IsCustom)
            ApplyCustomSceneOption(s =>
            {
                foreach (var e in s.Elements.Where(e => e.Kind is ShowElementKind.Lyrics or ShowElementKind.LyricsPanel))
                    e.ShowTranslation = value;
            });
        else
            Persist();
    }

    partial void OnShowLyricsRomanizationChanged(bool value)
    {
        OnPropertyChanged(nameof(IsRomanizationVisible));
        if (IsCustom)
            ApplyCustomSceneOption(s =>
            {
                foreach (var e in s.Elements.Where(e => e.Kind is ShowElementKind.Lyrics or ShowElementKind.LyricsPanel))
                    e.ShowRomanization = value;
            });
        else
            Persist();
    }

    partial void OnShowProgressChanged(bool value)
    {
        OnPropertyChanged(nameof(IsProgressVisible));
        OnPropertyChanged(nameof(IsVinylSpectrumVisible));
        if (IsCustom)
            ApplyCustomSceneOption(s =>
            {
                foreach (var e in s.Elements.Where(e => e.Kind == ShowElementKind.Progress))
                    e.IsVisible = value;
            });
        else
            Persist();
    }

    private static bool IsTopHeaderDivider(ShowSceneElement e) =>
        e.Kind == ShowElementKind.Rectangle && e.Height <= 4 && e.Width >= 200 && e.Y <= 120;

    partial void OnShowStageHeaderChanged(bool value)
    {
        if (IsCustom)
            ApplyCustomSceneOption(s =>
            {
                foreach (var e in s.Elements.Where(e =>
                             e.Kind is ShowElementKind.Header or ShowElementKind.ShowTitle or ShowElementKind.PlaybackStatus
                             || IsTopHeaderDivider(e)))
                    e.IsVisible = value;
            });
        else
            Persist();
    }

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
        if (IsCustom)
            ApplyCustomSceneOption(s =>
            {
                foreach (var e in s.Elements.Where(e => e.Kind == ShowElementKind.Spectrum))
                    e.SpectrumStyle = value;
            });
        else
            Persist();
    }

    partial void OnVinylColorChanged(string value)
    {
        var normalized = ShowVinylColors.Normalize(value);
        if (!string.Equals(normalized, value, StringComparison.Ordinal))
        {
            VinylColor = normalized;
            return;
        }

        OnPropertyChanged(nameof(VinylColorBrush));
        Persist();
    }

    [RelayCommand]
    private void SetVinylColor(string? hex) => VinylColor = ShowVinylColors.Normalize(hex);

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
