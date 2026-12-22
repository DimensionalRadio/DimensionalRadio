using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DimensionalRadio.App.Views;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Models;
using DimensionalRadio.Core.Storage;
using DimensionalRadio.Core.Wallpaper;
using DimensionalRadio.Plugins;

namespace DimensionalRadio.App.ViewModels;

public sealed partial class DesktopWidgetToggle : ObservableObject
{
    private readonly Action<string, bool> _onToggle;
    private bool _syncing;

    public DesktopWidgetToggle(string pluginId, string name, bool enabled, Action<string, bool> onToggle)
    {
        PluginId = pluginId;
        Name = name;
        _enabled = enabled;
        _onToggle = onToggle;
    }

    public string PluginId { get; }
    public string Name { get; }

    [ObservableProperty] private bool _enabled;

    partial void OnEnabledChanged(bool value)
    {
        if (_syncing) return;
        _onToggle(PluginId, value);
    }

    public void SyncEnabled(bool value)
    {
        _syncing = true;
        Enabled = value;
        _syncing = false;
    }
}

public sealed partial class QuickSceneCard(Scene scene) : ObservableObject
{
    public Scene Scene { get; } = scene;
    public int Id => Scene.Id;
    public string Name => Scene.Name;
    public string WorkName => Scene.WorkName;
    [ObservableProperty] private ImageSource? _thumbnail;
    [ObservableProperty] private bool _isCurrent;
}

/// <summary>
/// 首页：现在桌面上是什么场景、在放什么歌、认出了哪个作品、快捷控制台、快捷场景与概览。
/// 场景预览只是预览，不是真正的桌面渲染，两者不混为一谈。
/// </summary>
public partial class DashboardViewModel : ObservableObject, IRefreshable
{
    private readonly RadioRuntime _runtime;
    private readonly ShowViewModel _show;
    private readonly PluginHost _plugins;
    private bool _syncingControls;

    public DashboardViewModel(RadioRuntime runtime, ShowViewModel show, PluginHost plugins)
    {
        _runtime = runtime;
        _show = show;
        _plugins = plugins;
        _runtime.SettingsChanged += OnSettingsChanged;
        _show.PropertyChanged += OnShowPropertyChanged;
        _plugins.Changed += OnPluginsOrPanelStateChanged;
        _plugins.SettingChanged += OnPluginSettingChanged;
        _plugins.PanelStateChanged += OnPluginsOrPanelStateChanged;
        SyncQuickControls();
        RefreshOverviewAndScenes();
        RefreshDesktopWidgets();
    }

    public void Detach()
    {
        _runtime.SettingsChanged -= OnSettingsChanged;
        _show.PropertyChanged -= OnShowPropertyChanged;
        _plugins.Changed -= OnPluginsOrPanelStateChanged;
        _plugins.SettingChanged -= OnPluginSettingChanged;
        _plugins.PanelStateChanged -= OnPluginsOrPanelStateChanged;
    }

    public void Refresh()
    {
        RefreshOverviewAndScenes();
        RefreshDesktopWidgets();
    }

    public event EventHandler? SceneManagerRequested;
    public event EventHandler? LibraryRequested;
    public event EventHandler? NowPlayingRequested;
    public event EventHandler? ShowPageRequested;
    public event EventHandler? WallpaperCenterRequested;
    public event EventHandler? PluginCenterRequested;
    public event EventHandler<string>? SettingsSectionRequested;

    [ObservableProperty] private string _sceneName = "桌面上还没有次元场景";
    [ObservableProperty] private string _sceneWork = string.Empty;
    [ObservableProperty] private string _sceneBackend = string.Empty;
    [ObservableProperty] private string _sceneHint = "播放一首已识别的歌，这里会自动切换";
    [ObservableProperty] private ImageSource? _scenePreview;
    [ObservableProperty] private bool _hasScenePreview;

    [ObservableProperty] private string _trackTitle = "没有正在播放的音乐";
    [ObservableProperty] private string _trackArtist = "次元电台会监听系统里的播放器";
    [ObservableProperty] private string _trackMeta = string.Empty;
    [ObservableProperty] private string _playbackText = "无媒体";
    [ObservableProperty] private ImageSource? _cover;
    [ObservableProperty] private bool _hasCover;

    [ObservableProperty] private string _workName = "还没有识别到作品";
    [ObservableProperty] private string _matchText = "未识别";
    [ObservableProperty] private string _confidenceText = string.Empty;
    [ObservableProperty] private string _contextArtist = string.Empty;

    [ObservableProperty] private bool _showEnabled;
    [ObservableProperty] private string _showSummary = string.Empty;
    [ObservableProperty] private bool _desktopLyricsEnabled;
    [ObservableProperty] private string _desktopLyricsSummary = string.Empty;
    [ObservableProperty] private bool _trackToastEnabled;
    [ObservableProperty] private string _trackToastSummary = string.Empty;
    [ObservableProperty] private bool _wallpaperAudioEnabled;
    [ObservableProperty] private string _wallpaperAudioSummary = string.Empty;
    [ObservableProperty] private bool _lightingTakeoverEnabled;
    [ObservableProperty] private string _lightingSummary = string.Empty;
    [ObservableProperty] private bool _taskbarControllerEnabled;
    [ObservableProperty] private string _taskbarControllerSummary = string.Empty;

    public ObservableCollection<DesktopWidgetToggle> DesktopWidgets { get; } = [];
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NoDesktopWidgets))]
    private bool _hasDesktopWidgets;
    public bool NoDesktopWidgets => !HasDesktopWidgets;
    [ObservableProperty] private string _widgetsSummary = string.Empty;
    [ObservableProperty] private bool _panelsHidden;
    [ObservableProperty] private bool _canToggleWidgetsLock;
    [ObservableProperty] private bool _allWidgetsLocked;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowOverviewTab))]
    private bool _showWidgetsTab = true;
    public bool ShowOverviewTab => !ShowWidgetsTab;

    [RelayCommand]
    private void SelectWidgetsTab() => ShowWidgetsTab = true;

    [RelayCommand]
    private void SelectOverviewTab() => ShowWidgetsTab = false;

    public ObservableCollection<QuickSceneCard> QuickScenes { get; } = [];
    [ObservableProperty] private bool _hasQuickScenes;
    [ObservableProperty] private bool _noQuickScenes = true;
    [ObservableProperty] private string _libraryCountText = "0 作品 · 0 场景";
    [ObservableProperty] private string _pluginCountText = "0 个已装";
    [ObservableProperty] private string _enhanceModeText = "原画";

    [RelayCommand]
    private void OpenScenes() => SceneManagerRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private void OpenLibrary() => LibraryRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private void OpenNowPlaying() => NowPlayingRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private void OpenShowPage() => ShowPageRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private void OpenWallpaperCenter() => WallpaperCenterRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private void OpenPluginCenter() => PluginCenterRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private void OpenSettingsSection(string? section)
    {
        if (!string.IsNullOrWhiteSpace(section))
            SettingsSectionRequested?.Invoke(this, section);
    }

    [RelayCommand]
    private void OpenListeningStats()
    {
        var window = new Views.ListeningStatsWindow(_runtime.Library, Cover);
        if (Application.Current.MainWindow is { } owner) window.Owner = owner;
        else window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        window.ShowDialog();
    }

    [RelayCommand]
    private void OpenVideoManager()
    {
        var window = new VideoManagerWindow(_runtime, _plugins)
        {
            Owner = Application.Current?.MainWindow
        };
        window.ShowDialog();
        if (window.HasChanges) RefreshOverviewAndScenes();
    }

    [RelayCommand]
    private async Task ApplyQuickSceneAsync(QuickSceneCard? card)
    {
        if (card is null) return;
        await _runtime.ApplySceneAsync(card.Id);
    }

    [RelayCommand]
    private void ToggleHideAllWidgets() => _plugins.ToggleAllPanelsHidden();

    [RelayCommand]
    private void ToggleLockAllWidgets()
    {
        var snapshots = _plugins.PanelWindowSnapshots();
        if (snapshots.Count > 0)
            _plugins.SetAllPanelsLocked(!snapshots.All(s => s.Locked));
    }

    partial void OnShowEnabledChanged(bool value)
    {
        if (_syncingControls) return;
        _show.Enabled = value;
        SyncQuickControls();
    }

    partial void OnDesktopLyricsEnabledChanged(bool value)
    {
        if (_syncingControls) return;
        var updated = _runtime.Settings.Clone();
        updated.DesktopLyrics = value;
        _runtime.UpdateSettings(updated);
    }

    partial void OnTrackToastEnabledChanged(bool value)
    {
        if (_syncingControls) return;
        var updated = _runtime.Settings.Clone();
        updated.TrackToastEnabled = value;
        _runtime.UpdateSettings(updated);
    }

    partial void OnWallpaperAudioEnabledChanged(bool value)
    {
        if (_syncingControls) return;
        var updated = _runtime.Settings.Clone();
        updated.WallpaperAudioEnabled = value;
        _runtime.UpdateSettings(updated);
    }

    partial void OnLightingTakeoverEnabledChanged(bool value)
    {
        if (_syncingControls) return;
        var updated = _runtime.Settings.Clone();
        updated.LightingTakeoverEnabled = value;
        _runtime.UpdateSettings(updated);
    }

    partial void OnTaskbarControllerEnabledChanged(bool value)
    {
        if (_syncingControls) return;
        var updated = _runtime.Settings.Clone();
        updated.TaskbarControllerEnabled = value;
        _runtime.UpdateSettings(updated);
    }

    private void OnSettingsChanged(object? sender, RadioSettings settings) =>
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            SyncQuickControls();
            RefreshOverviewAndScenes();
        });

    private void OnShowPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ShowViewModel.Enabled) or nameof(ShowViewModel.ShowName))
            SyncQuickControls();
    }

    private void OnPluginSettingChanged(string pluginId, string key, string value) => OnPluginsOrPanelStateChanged();

    private void OnPluginsOrPanelStateChanged() =>
        Application.Current?.Dispatcher.BeginInvoke(RefreshDesktopWidgets);

    private void RefreshDesktopWidgets()
    {
        var panels = _plugins.DesktopPanels
            .Where(p => p.Settings.Any(s => string.Equals(s.Key, "enabled", StringComparison.Ordinal)))
            .ToList();

        var existing = DesktopWidgets.ToDictionary(w => w.PluginId, StringComparer.OrdinalIgnoreCase);
        var needsRebuild = DesktopWidgets.Count != panels.Count ||
                           panels.Any(p => !existing.ContainsKey(p.Id));

        if (needsRebuild)
        {
            DesktopWidgets.Clear();
            foreach (var panel in panels)
            {
                var enabled = IsEnabledFlag(_plugins.GetSetting(panel.Id, "enabled"));
                DesktopWidgets.Add(new DesktopWidgetToggle(panel.Id, panel.Name, enabled, OnWidgetToggled));
            }
        }
        else
        {
            foreach (var panel in panels)
            {
                var enabled = IsEnabledFlag(_plugins.GetSetting(panel.Id, "enabled"));
                existing[panel.Id].SyncEnabled(enabled);
            }
        }

        HasDesktopWidgets = DesktopWidgets.Count > 0;
        PanelsHidden = _plugins.PanelsTemporarilyHidden;
        var snapshots = _plugins.PanelWindowSnapshots();
        CanToggleWidgetsLock = snapshots.Count > 0;
        AllWidgetsLocked = snapshots.Count > 0 && snapshots.All(s => s.Locked);

        WidgetsSummary = PanelsHidden
            ? "已全部隐藏"
            : snapshots.Count > 0
                ? $"{snapshots.Count} 个显示中"
                : "未开启挂件";
    }

    private void OnWidgetToggled(string pluginId, bool enabled) =>
        _plugins.SetSetting(pluginId, "enabled", enabled ? "true" : "false");

    private static bool IsEnabledFlag(string value) => value is "1" or "true" or "True";

    private void SyncQuickControls()
    {
        var settings = _runtime.Settings;
        _syncingControls = true;
        try
        {
            ShowEnabled = _show.Enabled;
            ShowSummary = $"套装：{_show.ShowName}";

            DesktopLyricsEnabled = settings.DesktopLyrics;
            DesktopLyricsSummary = settings.DesktopLyrics ? "已开启" : "已关闭";

            TrackToastEnabled = settings.TrackToastEnabled;
            TrackToastSummary = !settings.TrackToastEnabled
                ? "已关闭"
                : settings.TrackToastDisplayMode == ToastDisplayMode.PersistentLyrics
                    ? "常驻歌词条"
                    : "切歌弹窗";

            WallpaperAudioEnabled = settings.WallpaperAudioEnabled;
            WallpaperAudioSummary = settings.WallpaperAudioEnabled
                ? $"音量 {settings.WallpaperVolume:0}%"
                : "已静音";

            LightingTakeoverEnabled = settings.LightingTakeoverEnabled;
            LightingSummary = !settings.LightingTakeoverEnabled
                ? "已关闭"
                : settings.WallpaperLightingAutoOff ? "已开启 · 自动息灯" : "已开启";

            TaskbarControllerEnabled = settings.TaskbarControllerEnabled;
            TaskbarControllerSummary = !settings.TaskbarControllerEnabled
                ? "已关闭"
                : settings.TaskbarControllerShowLyrics ? "歌词与播控" : "迷你播控";
        }
        finally
        {
            _syncingControls = false;
        }
    }

    public void ApplyState(RadioState state)
    {
        var playback = state.Playback;
        var scene = state.CurrentScene;

        SceneName = scene?.Name ?? "桌面上还没有次元场景";
        SceneWork = scene is null ? string.Empty : scene.WorkName;
        SceneBackend = _runtime.Wallpaper.IsAvailable ? _runtime.Wallpaper.ProviderName : "壁纸后端未就绪";
        SceneHint = BuildSceneHint(state);
        UpdatePreview(scene);

        TrackTitle = playback.HasSession && !string.IsNullOrWhiteSpace(playback.Title)
            ? playback.Title
            : "没有正在播放的音乐";
        TrackArtist = playback.HasSession
            ? string.IsNullOrWhiteSpace(playback.Artist) ? "未知歌手" : playback.Artist
            : "正在等待播放器";
        TrackMeta = string.Join(" · ", new[] { playback.Album, playback.SourceName }
            .Where(part => !string.IsNullOrWhiteSpace(part)));
        PlaybackText = !playback.HasSession ? "无媒体" : playback.IsPlaying ? "播放中" : "已暂停";

        // 仪表盘封面只显示 76px，按 2 倍 DPI 解码即可，避免为小图保留整张 4096 封面。
        Cover = ArtworkImage.Create(playback.Artwork, 160);
        HasCover = Cover is not null;

        WorkName = state.Match.Work?.Name ?? "还没有识别到作品";
        MatchText = state.Match.Kind switch
        {
            MatchKind.Manual => "手动关联",
            MatchKind.Exact => "曲库命中",
            MatchKind.Alias => "别名命中",
            _ => "未识别"
        };
        ConfidenceText = state.Match.Matched ? $"{state.Match.Confidence:P0}" : string.Empty;
        ContextArtist = playback.HasSession && !string.IsNullOrWhiteSpace(playback.Artist)
            ? $"演唱者：{playback.Artist}"
            : string.Empty;

        var currentId = scene?.Id;
        foreach (var card in QuickScenes)
            card.IsCurrent = card.Id == currentId;
    }

    private static string BuildSceneHint(RadioState state)
    {
        if (!string.IsNullOrWhiteSpace(state.WallpaperError)) return state.WallpaperError;
        if (state.CurrentScene is null) return state.DecisionReason;
        if (RadioRuntime.IsDesktopScene(state.CurrentScene)) return "默认桌面壁纸";
        if (string.IsNullOrWhiteSpace(state.CurrentScene.ResourcePath)) return "场景没有壁纸文件";

        return state.DecisionReason;
    }

    private void RefreshOverviewAndScenes()
    {
        var works = _runtime.Library.GetWorks();
        var scenes = _runtime.Library.GetScenes();
        LibraryCountText = $"{works.Count} 作品 · {scenes.Count} 场景";
        PluginCountText = $"{_plugins.Loaded.Count} 个已装";
        EnhanceModeText = DescribeEnhanceMode(_runtime.Settings);

        var currentId = _runtime.State.CurrentScene?.Id;
        var candidates = scenes
            .Where(s => !string.IsNullOrWhiteSpace(s.ResourcePath) && File.Exists(s.ResourcePath))
            .Take(3)
            .ToList();

        QuickScenes.Clear();
        foreach (var s in candidates)
        {
            var card = new QuickSceneCard(s) { IsCurrent = s.Id == currentId };
            QuickScenes.Add(card);
            LoadQuickSceneThumbnail(card);
        }

        HasQuickScenes = QuickScenes.Count > 0;
        NoQuickScenes = !HasQuickScenes;
    }

    private static string DescribeEnhanceMode(RadioSettings s)
    {
        var active = new List<string>(3);
        if (s.EnableVsr) active.Add("VSR");
        if (s.EnableIntelVsr) active.Add("Intel VSR");
        if (s.EnableFsr) active.Add("FSR");
        if (s.EnableAnime4K) active.Add("Anime4K");
        if (s.EnableNis) active.Add("NIS");
        if (s.EnableRtxHdr) active.Add("HDR");
        return active.Count == 0 ? "原画" : string.Join(" + ", active);
    }

    private static void LoadQuickSceneThumbnail(QuickSceneCard card)
    {
        var scene = card.Scene;
        if (scene.ResourceType == SceneResourceType.Image)
        {
            if (TryLoadBitmap(scene.ResourcePath) is { } img) card.Thumbnail = img;
            return;
        }

        if (scene.ResourceType == SceneResourceType.Web)
        {
            // 快捷场景里的网页壁纸先用已截好的图或项目自带预览图顶着；
            // 真正跑起来后首页预览会被桌面实时截图覆盖。
            var webThumbPath = ThumbnailCachePath(scene.ResourcePath);
            if (File.Exists(webThumbPath) && TryLoadBitmap(webThumbPath) is { } webShot)
            {
                card.Thumbnail = webShot;
                return;
            }
            var previewPath = WeWebProject.TryLoad(scene.ResourcePath)?.PreviewFullPath;
            if (previewPath is not null && TryLoadBitmap(previewPath) is { } webPreview) card.Thumbnail = webPreview;
            return;
        }

        if (scene.ResourceType != SceneResourceType.Video) return;

        var thumbPath = ThumbnailCachePath(scene.ResourcePath);
        if (File.Exists(thumbPath) && TryLoadBitmap(thumbPath) is { } cached)
        {
            card.Thumbnail = cached;
            return;
        }

        var thread = new Thread(() =>
        {
            var thumb = ShellVideoInfo.TryGetThumbnail(scene.ResourcePath, 320, 180);
            if (thumb is null) return;
            SaveThumbnailCache(thumb, thumbPath);
            Application.Current?.Dispatcher.BeginInvoke(() => card.Thumbnail = thumb);
        })
        {
            IsBackground = true
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    private static ImageSource? TryLoadBitmap(string path)
    {
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.UriSource = new Uri(path);
            image.DecodePixelWidth = 320;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch
        {
            return null;
        }
    }

    private int _previewToken;
    private string? _previewKey;

    private void UpdatePreview(Scene? scene)
    {
        var previewKey = scene is null
            ? null
            : $"{scene.Id}|{scene.ResourceType}|{scene.ResourcePath}";
        if (previewKey == _previewKey) return;
        _previewKey = previewKey;

        _previewToken++;
        var token = _previewToken;

        ScenePreview = null;
        HasScenePreview = false;

        var resourcePath = scene?.ResourcePath;
        if (scene is null || string.IsNullOrWhiteSpace(resourcePath)) return;

        // 图片直接读；视频和网页趁正在桌面播的时候抓画面，存下来以后一直复用。
        if (scene.ResourceType == SceneResourceType.Image)
        {
            LoadPreview(resourcePath, token);
            return;
        }

        if (scene.ResourceType == SceneResourceType.Web)
        {
            UpdateWebPreview(resourcePath, token);
            return;
        }

        if (scene.ResourceType != SceneResourceType.Video) return;

        var thumbPath = ThumbnailCachePath(resourcePath);
        if (File.Exists(thumbPath))
        {
            LoadPreview(thumbPath, token);
            return;
        }

        // 用 Windows 资源管理器原生接口提取高清视频缩略图（不依赖 libmpv 正在播放），并写入缓存。
        var thread = new Thread(() =>
        {
            var thumb = ShellVideoInfo.TryGetThumbnail(resourcePath, 640, 360);
            if (thumb is null) return;

            SaveThumbnailCache(thumb, thumbPath);
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                if (token != _previewToken) return;
                ScenePreview = thumb;
                HasScenePreview = true;
            });
        })
        {
            IsBackground = true
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    private void UpdateWebPreview(string resourcePath, int token)
    {
        var thumbPath = ThumbnailCachePath(resourcePath);
        var hadCache = File.Exists(thumbPath);
        if (hadCache) LoadPreview(thumbPath, token);
        else
        {
            // 截图出来之前先用项目自带预览图占位，别让首页空一块。
            var placeholder = WeWebProject.TryLoad(resourcePath)?.PreviewFullPath;
            if (placeholder is not null) LoadPreview(placeholder, token);
        }

        _ = Task.Run(async () =>
        {
            // 刚切过去页面还没铺出第一帧，等一会儿再截，避免截到白屏；失败再补一次。
            await Task.Delay(1100);
            if (token != _previewToken) return;

            var captured = _runtime.TryCaptureWallpaperFrame(resourcePath, thumbPath);
            if (!captured)
            {
                await Task.Delay(1200);
                if (token != _previewToken) return;
                captured = _runtime.TryCaptureWallpaperFrame(resourcePath, thumbPath);
            }

            if (captured)
            {
                Application.Current?.Dispatcher.BeginInvoke(() =>
                {
                    if (token != _previewToken) return;
                    LoadPreview(thumbPath, token);
                });
                return;
            }

            if (hadCache) return;
            var previewPath = WeWebProject.TryLoad(resourcePath)?.PreviewFullPath;
            if (string.IsNullOrEmpty(previewPath)) return;
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                if (token != _previewToken) return;
                LoadPreview(previewPath, token);
            });
        });
    }

    private static string ThumbnailCachePath(string resourcePath)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(resourcePath.ToLowerInvariant()));
        return Path.Combine(AppPaths.ThumbnailDirectory, $"video-{Convert.ToHexString(hash, 0, 8).ToLowerInvariant()}.jpg");
    }

    private static void SaveThumbnailCache(ImageSource source, string thumbPath)
    {
        if (source is not BitmapSource bitmap) return;
        try
        {
            Directory.CreateDirectory(AppPaths.ThumbnailDirectory);
            var encoder = new JpegBitmapEncoder { QualityLevel = 88 };
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = File.Create(thumbPath);
            encoder.Save(stream);
        }
        catch
        {
            // 缓存落盘失败不影响本次直接显示。
        }
    }

    private void LoadPreview(string path, int token)
    {
        // 截图是异步的，回来时可能已经切到别的场景了。
        if (token != _previewToken || !File.Exists(path)) return;

        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            // 场景预览只铺在卡片里，按 640 宽解码，避免 4K 预览图整张常驻。
            image.DecodePixelWidth = 640;
            image.UriSource = new Uri(path);
            image.EndInit();
            image.Freeze();

            ScenePreview = image;
            HasScenePreview = true;
        }
        catch (Exception exception)
        {
            RadioLog.Warn($"场景预览图加载失败：{path}", exception);
        }
    }
}
