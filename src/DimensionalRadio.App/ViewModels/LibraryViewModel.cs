using System.Collections.ObjectModel;
using System.IO;
using System.Security.Cryptography;
using System.Text;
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
using DimensionalRadio.Core.Wallpaper;
using DimensionalRadio.Plugins;
using Microsoft.Win32;

namespace DimensionalRadio.App.ViewModels;

/// <summary>
/// 左栏作品条目：在 WorkSummary 基础上附带是否已配有效壁纸与微缩封面。
/// 缩略图只记路径，等这一行滚进列表可见范围再由界面解码，滚远了再放掉。
/// </summary>
public sealed partial class WorkListItem : ObservableObject
{
    public WorkListItem(WorkSummary summary, bool hasWallpaper, string? thumbnailPath)
    {
        Summary = summary;
        HasWallpaper = hasWallpaper;
        ThumbnailPath = thumbnailPath;
    }

    public WorkSummary Summary { get; }
    public bool HasWallpaper { get; }
    public string? ThumbnailPath { get; }
    public Work Work => Summary.Work;
    public int TrackCount => Summary.TrackCount;
    public int SceneCount => Summary.SceneCount;

    [ObservableProperty] private ImageSource? _thumbnail;

    public bool HasThumbnail => Thumbnail is not null;

    partial void OnThumbnailChanged(ImageSource? value) => OnPropertyChanged(nameof(HasThumbnail));
}

/// <summary>场景编辑里的一首歌，带一个"是否关联到本场景"的勾，勾选变化即时自动保存。</summary>
public partial class TrackChoice(LibraryTrack track, bool isSelected, Action? onChanged = null) : ObservableObject
{
    public LibraryTrack Track { get; } = track;

    [ObservableProperty] private bool _isSelected = isSelected;

    partial void OnIsSelectedChanged(bool value) => onChanged?.Invoke();
}

/// <summary>默认场景列表的单行显示项。</summary>
public sealed record DefaultSceneListItem(
    int Index,
    string Title,
    string Path,
    string TypeText,
    bool IsActive,
    bool FileExists)
{
    public bool FileMissing => !FileExists;
}

/// <summary>默认场景工作台顶部的目标屏幕切换项（MonitorIndex 为 null 表示全部共用）。</summary>
public sealed record DefaultSceneMonitorTab(
    int? MonitorIndex,
    string Label,
    string BadgeNumber,
    string ResolutionText,
    bool HasOverride,
    bool IsDisabled,
    bool IsSelected)
{
    public bool IsShared => MonitorIndex is null;
    public bool IsMonitor => MonitorIndex is not null;
}

/// <summary>作品场景工具栏的投屏目标芯片（MonitorIndex 为 null 表示全部屏幕）。</summary>
public sealed record SceneMonitorChip(
    int? MonitorIndex,
    string Label,
    bool IsSelected);

/// <summary>
/// 场景库：把原「作品库」和「场景管理」合一。
/// 左栏选作品（或合集），右栏直接切换管理该作品下的「场景」和「歌曲与作品信息」，不再两页来回跳。
/// </summary>
public partial class LibraryViewModel : ObservableObject, IRefreshable
{
    private readonly RadioRuntime _runtime;
    private readonly PluginHost _host;
    private readonly DownloadCenter _downloads;
    private readonly WallpaperCenterViewModel _wallpaperCenter;
    private readonly DispatcherTimer _nameSaveTimer;
    private readonly DispatcherTimer _workSaveTimer;
    private readonly DispatcherTimer _trackAliasSaveTimer;
    private IReadOnlyList<WorkListItem> _allWorks = [];
    private CancellationTokenSource? _previewCts;
    private string? _previewCacheKey;
    private bool _isLoadingScene;
    private bool _isLoadingWork;
    private bool _isLoadingTrack;

    public LibraryViewModel(RadioRuntime runtime, PluginHost host, DownloadCenter downloads, WallpaperCenterViewModel wallpaperCenter)
    {
        _runtime = runtime;
        _host = host;
        _downloads = downloads;
        _wallpaperCenter = wallpaperCenter;
        _runtime.StateChanged += OnRuntimeStateChanged;
        OnlinePacks = new ScenePackPlazaViewModel(runtime, this, wallpaperCenter);
        SyncPlayingTrack(_runtime.State.Playback);

        _nameSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _nameSaveTimer.Tick += (_, _) =>
        {
            _nameSaveTimer.Stop();
            if (!_isLoadingScene) TrySaveCurrentScene(showSavedToast: false);
        };

        _workSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _workSaveTimer.Tick += (_, _) =>
        {
            _workSaveTimer.Stop();
            if (!_isLoadingWork) SaveWorkQuietly();
        };

        _trackAliasSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _trackAliasSaveTimer.Tick += (_, _) =>
        {
            _trackAliasSaveTimer.Stop();
            if (!_isLoadingTrack) SaveTrackAliasesQuietly();
        };

        HasVideoSource = _host.VideoSources.Count > 0;
        host.Changed += () => HasVideoSource = _host.VideoSources.Count > 0;
    }


    [ObservableProperty] private bool _hasVideoSource;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedWorkPackMeta))]
    private string _selectedWorkPackMeta = string.Empty;
    public bool HasSelectedWorkPackMeta => !string.IsNullOrWhiteSpace(SelectedWorkPackMeta);

    // 右栏两个标签：场景（默认） / 歌曲与作品信息
    [ObservableProperty] private bool _showScenesTab = true;
    [ObservableProperty] private bool _showWorkTab;

    // 桌面默认场景独立工作台（从设置页迁入场景库，置顶于左栏作品列表上方）
    private CancellationTokenSource? _defaultPreviewCts;
    private string? _defaultPreviewCacheKey;
    [ObservableProperty] private bool _showDefaultScenePanel;
    [ObservableProperty] private string _defaultScenePath = string.Empty;
    [ObservableProperty] private string _defaultSceneTitle = string.Empty;
    [ObservableProperty] private string _defaultSceneTypeText = string.Empty;
    [ObservableProperty] private string _defaultSceneNotice = string.Empty;
    [ObservableProperty] private ImageSource? _defaultScenePreview;

    // 多屏目标标签 & 共用轮播列表
    [ObservableProperty] private ObservableCollection<DefaultSceneMonitorTab> _defaultSceneMonitorTabs = [];
    [ObservableProperty] private int? _selectedDefaultMonitorIndex;
    [ObservableProperty] private ObservableCollection<DefaultSceneListItem> _defaultSceneItems = [];
    [ObservableProperty] private int _defaultSceneIntervalMinutes;
    [ObservableProperty] private DefaultScenePlaylistOrder _defaultSceneOrder = DefaultScenePlaylistOrder.Sequential;
    [ObservableProperty] private bool _hasSelectedMonitorOverride;
    [ObservableProperty] private bool _isSelectedMonitorDisabled;
    [ObservableProperty] private bool _hasMultipleMonitors;
    [ObservableProperty] private string _selectedMonitorTitle = string.Empty;
    [ObservableProperty] private string _selectedMonitorPath = string.Empty;
    [ObservableProperty] private string _selectedMonitorTypeText = string.Empty;
    [ObservableProperty] private ObservableCollection<SceneMonitorChip> _sceneMonitorOptions = [];
    [ObservableProperty] private string _editSceneTargetMonitors = string.Empty;

    public bool ShowWorkDetailPanel => !ShowDefaultScenePanel;
    public bool IsSharedDefaultMode => SelectedDefaultMonitorIndex is null;
    public bool IsMonitorOverrideMode => SelectedDefaultMonitorIndex is not null;
    public bool IsMonitorModeFollow => !IsSelectedMonitorDisabled && !HasSelectedMonitorOverride;
    public bool IsMonitorModeOverride => !IsSelectedMonitorDisabled && HasSelectedMonitorOverride;
    public bool IsMonitorModeDisabled => IsSelectedMonitorDisabled;
    public bool HasDefaultScene => !string.IsNullOrWhiteSpace(DefaultScenePath) || DefaultSceneItems.Count > 0;
    public bool HasDefaultSceneItems => DefaultSceneItems.Count > 0;
    public bool HasMultipleDefaultScenes => DefaultSceneItems.Count > 1;
    public bool HasDefaultSceneNotice => !string.IsNullOrWhiteSpace(DefaultSceneNotice);
    public bool HasDefaultScenePreview => DefaultScenePreview is not null;
    public string DefaultSceneActionText => HasDefaultScene ? "添加场景" : "选择场景";
    public string SelectedMonitorActionText => HasSelectedMonitorOverride ? "更换" : "选择独立壁纸";

    // 轮播直铺单选高亮状态
    public bool IsIntervalOff => DefaultSceneIntervalMinutes == 0;
    public bool IsInterval5 => DefaultSceneIntervalMinutes == 5;
    public bool IsInterval15 => DefaultSceneIntervalMinutes == 15;
    public bool IsInterval30 => DefaultSceneIntervalMinutes == 30;
    public bool IsInterval60 => DefaultSceneIntervalMinutes == 60;
    public bool IsOrderSequential => DefaultSceneOrder == DefaultScenePlaylistOrder.Sequential;
    public bool IsOrderShuffle => DefaultSceneOrder == DefaultScenePlaylistOrder.Shuffle;

    public string DefaultSceneText
    {
        get
        {
            if (DefaultSceneItems.Count == 0 && string.IsNullOrWhiteSpace(DefaultScenePath)) return "未设置";
            var title = string.IsNullOrWhiteSpace(DefaultSceneTitle)
                ? Path.GetFileNameWithoutExtension(DefaultScenePath)
                : DefaultSceneTitle;
            return File.Exists(DefaultScenePath) ? title : $"{title}（文件不存在）";
        }
    }

    public string DefaultSceneSummaryText => DefaultSceneItems.Count > 1
        ? $"{DefaultSceneText}（共 {DefaultSceneItems.Count} 项）"
        : DefaultSceneText;

    partial void OnShowDefaultScenePanelChanged(bool value) => OnPropertyChanged(nameof(ShowWorkDetailPanel));
    partial void OnDefaultScenePathChanged(string value) => NotifyDefaultScene();
    partial void OnDefaultSceneTitleChanged(string value) => NotifyDefaultScene();
    partial void OnDefaultSceneNoticeChanged(string value) => OnPropertyChanged(nameof(HasDefaultSceneNotice));
    partial void OnDefaultScenePreviewChanged(ImageSource? value) => OnPropertyChanged(nameof(HasDefaultScenePreview));
    partial void OnHasSelectedMonitorOverrideChanged(bool value)
    {
        OnPropertyChanged(nameof(SelectedMonitorActionText));
        OnPropertyChanged(nameof(IsMonitorModeFollow));
        OnPropertyChanged(nameof(IsMonitorModeOverride));
    }

    partial void OnIsSelectedMonitorDisabledChanged(bool value)
    {
        OnPropertyChanged(nameof(IsMonitorModeFollow));
        OnPropertyChanged(nameof(IsMonitorModeOverride));
        OnPropertyChanged(nameof(IsMonitorModeDisabled));
    }

    partial void OnSelectedDefaultMonitorIndexChanged(int? value)
    {
        OnPropertyChanged(nameof(IsSharedDefaultMode));
        OnPropertyChanged(nameof(IsMonitorOverrideMode));
    }

    partial void OnDefaultSceneIntervalMinutesChanged(int value)
    {
        OnPropertyChanged(nameof(IsIntervalOff));
        OnPropertyChanged(nameof(IsInterval5));
        OnPropertyChanged(nameof(IsInterval15));
        OnPropertyChanged(nameof(IsInterval30));
        OnPropertyChanged(nameof(IsInterval60));
    }

    partial void OnDefaultSceneOrderChanged(DefaultScenePlaylistOrder value)
    {
        OnPropertyChanged(nameof(IsOrderSequential));
        OnPropertyChanged(nameof(IsOrderShuffle));
    }

    private void NotifyDefaultScene()
    {
        OnPropertyChanged(nameof(HasDefaultScene));
        OnPropertyChanged(nameof(HasDefaultSceneItems));
        OnPropertyChanged(nameof(HasMultipleDefaultScenes));
        OnPropertyChanged(nameof(DefaultSceneText));
        OnPropertyChanged(nameof(DefaultSceneSummaryText));
        OnPropertyChanged(nameof(DefaultSceneActionText));
    }

    // 左栏：作品列表（已配壁纸置顶，支持「全部 / 有壁纸」筛选）
    [ObservableProperty] private ObservableCollection<WorkListItem> _works = [];
    [ObservableProperty] private WorkListItem? _selectedWork;
    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty] private bool _onlyWithWallpaper;
    [ObservableProperty] private string _newWorkName = string.Empty;
    [ObservableProperty] private bool _hasWorkSelection;

    [RelayCommand]
    private void ShowAllWorks() => OnlyWithWallpaper = false;

    [RelayCommand]
    private void ShowWallpaperWorks() => OnlyWithWallpaper = true;

    partial void OnOnlyWithWallpaperChanged(bool value) => ApplyFilter();

    // 作品与歌曲编辑
    [ObservableProperty] private string _editWorkName = string.Empty;
    [ObservableProperty] private string _editWorkOriginal = string.Empty;
    [ObservableProperty] private string _editWorkAliases = string.Empty;
    [ObservableProperty] private ObservableCollection<LibraryTrack> _tracks = [];
    [ObservableProperty] private LibraryTrack? _selectedTrack;
    [ObservableProperty] private bool _hasTrackSelection;
    [ObservableProperty] private string _trackAliases = string.Empty;
    [ObservableProperty] private string _newTrackTitle = string.Empty;
    [ObservableProperty] private string _newTrackArtist = string.Empty;
    [ObservableProperty] private bool _hasPlayingTrack;
    [ObservableProperty] private string _importCurrentTrackToolTip = "当前没有正在播放的歌曲";

    // 场景列表与编辑
    [ObservableProperty] private ObservableCollection<Scene> _scenes = [];
    [ObservableProperty] private Scene? _selectedScene;
    [ObservableProperty] private ObservableCollection<TrackChoice> _choices = [];
    [ObservableProperty] private string _editSceneName = string.Empty;
    [ObservableProperty] private string _editScenePath = string.Empty;
    [ObservableProperty] private SceneResourceType _editSceneType = SceneResourceType.Video;
    [ObservableProperty] private bool _editSceneEnabled = true;
    [ObservableProperty] private bool _editSceneDefault;
    [ObservableProperty] private bool _hasSceneSelection;
    [ObservableProperty] private bool _hasResource;
    [ObservableProperty] private ImageSource? _scenePreview;
    [ObservableProperty] private bool _hasScenePreview;
    [ObservableProperty] private string _resourceDisplayName = "尚未选择画面";

    [RelayCommand]
    private void SwitchToScenes()
    {
        ShowScenesTab = true;
        ShowWorkTab = false;
    }

    [RelayCommand]
    private void SwitchToWork()
    {
        ShowScenesTab = false;
        ShowWorkTab = true;
    }

    // —— 作品与歌曲 ——

    [RelayCommand]
    private void CreateWork()
    {
        if (string.IsNullOrWhiteSpace(NewWorkName))
        {
            ShowFeedback("作品名不能为空");
            return;
        }

        var id = _runtime.Library.CreateWork(NewWorkName, string.Empty, []);
        NewWorkName = string.Empty;
        Refresh();
        FocusWork(id);
        ShowFeedback("作品已创建");
    }

    private void SaveWorkQuietly()
    {
        if (SelectedWork is null || string.IsNullOrWhiteSpace(EditWorkName)) return;

        var trimmedName = EditWorkName.Trim();
        var trimmedOriginal = EditWorkOriginal.Trim();
        var aliases = EditWorkAliases
            .Split(['\r', '\n', ';', '；'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToArray();

        var workId = SelectedWork.Work.Id;
        _runtime.Library.UpdateWork(workId, trimmedName, trimmedOriginal, aliases);

        // 原地更新当前条目名称，避免重建列表打断输入框光标。
        var updatedWork = SelectedWork.Work with { Name = trimmedName, OriginalName = trimmedOriginal, Aliases = aliases };
        var updatedItem = new WorkListItem(SelectedWork.Summary with { Work = updatedWork }, SelectedWork.HasWallpaper, SelectedWork.ThumbnailPath)
        {
            Thumbnail = SelectedWork.Thumbnail
        };
        _allWorks = _allWorks.Select(w => w.Work.Id == workId ? updatedItem : w).ToArray();
        var idx = Works.IndexOf(SelectedWork);
        if (idx >= 0)
        {
            _isLoadingWork = true;
            try
            {
                Works[idx] = updatedItem;
                SelectedWork = updatedItem;
            }
            finally
            {
                _isLoadingWork = false;
            }
        }
    }

    [RelayCommand]
    private void DeleteWork()
    {
        if (SelectedWork is null) return;

        if (!ConfirmWindow.Show(Application.Current.MainWindow, "删除作品",
            $"删除「{SelectedWork.Work.Name}」？它的场景和歌曲关联会一起删掉。", "删除"))
            return;

        _runtime.Library.DeleteWork(SelectedWork.Work.Id);
        SelectedWork = null;
        Refresh();
        ShowFeedback("作品已删除");
    }

    [RelayCommand]
    private void AddCurrentPlayingTrack()
    {
        if (SelectedWork is null)
        {
            ShowFeedback("先选一个作品");
            return;
        }

        var playback = _runtime.State.Playback;
        if (!playback.HasSession || string.IsNullOrWhiteSpace(playback.Title))
        {
            ShowFeedback("当前没有正在播放的歌曲");
            return;
        }

        var workId = SelectedWork.Work.Id;
        var workName = SelectedWork.Work.Name;
        var sceneId = SelectedScene?.Id;
        var track = _runtime.Library.AddTrack(playback.Title, playback.Artist ?? string.Empty, playback.Album ?? string.Empty);
        _runtime.Library.LinkTrackToWork(track.Id, workId, 1.0, manual: true);
        var autoScene = _runtime.Library.TryAutoBindTrackToMatchingScene(workId, track);

        Refresh();
        FocusWork(workId);
        ReloadScenes(sceneId);
        _ = _runtime.RefreshAsync();
        ShowFeedback(autoScene is not null
            ? $"已将「{track.Title}」关联到「{workName}」，并自动绑定同名场景「{autoScene.Name}」"
            : $"已将「{track.Title}」关联到「{workName}」");
    }

    private void SyncPlayingTrack(PlaybackSnapshot playback)
    {
        var hasTrack = playback.HasSession && !string.IsNullOrWhiteSpace(playback.Title);
        HasPlayingTrack = hasTrack;
        if (!hasTrack)
        {
            ImportCurrentTrackToolTip = "当前没有正在播放的歌曲";
            return;
        }

        var display = string.IsNullOrWhiteSpace(playback.Artist)
            ? playback.Title
            : $"{playback.Title} · {playback.Artist}";
        ImportCurrentTrackToolTip = $"将「{display}」关联到当前作品";
    }

    [RelayCommand]
    private void AddTrack()
    {
        if (SelectedWork is null)
        {
            ShowFeedback("先选一个作品");
            return;
        }

        if (string.IsNullOrWhiteSpace(NewTrackTitle))
        {
            ShowFeedback("歌曲名不能为空");
            return;
        }

        var workId = SelectedWork.Work.Id;
        var track = _runtime.Library.AddTrack(NewTrackTitle, NewTrackArtist, string.Empty);
        _runtime.Library.LinkTrackToWork(track.Id, workId, 1.0, manual: true);
        var autoScene = _runtime.Library.TryAutoBindTrackToMatchingScene(workId, track);

        NewTrackTitle = string.Empty;
        NewTrackArtist = string.Empty;

        var sceneId = SelectedScene?.Id;
        Refresh();
        FocusWork(workId);
        ReloadScenes(sceneId);
        if (autoScene is not null) _ = _runtime.RefreshAsync();
        ShowFeedback(autoScene is not null
            ? $"已添加「{track.Title}」，并自动绑定同名场景「{autoScene.Name}」"
            : $"已添加「{track.Title}」");
    }

    [RelayCommand]
    private void RemoveTrack()
    {
        if (SelectedTrack is null || SelectedWork is null) return;

        _runtime.Library.UnlinkTrack(SelectedTrack.Id);
        var workId = SelectedWork.Work.Id;
        var sceneId = SelectedScene?.Id;
        Refresh();
        FocusWork(workId);
        ReloadScenes(sceneId);
        ShowFeedback("已从作品移除");
    }

    private void SaveTrackAliasesQuietly()
    {
        if (SelectedTrack is null) return;

        var aliases = TrackAliases
            .Split(['\r', '\n', ';', '；'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToArray();

        _runtime.Library.SetTrackAliases(SelectedTrack.Id, aliases);
    }

    // —— 场景 ——

    [RelayCommand]
    private void CreateScene()
    {
        if (SelectedWork is null)
        {
            ShowFeedback("先选一个作品");
            return;
        }

        var name = NextAvailableSceneName();
        var id = _runtime.Library.CreateScene(SelectedWork.Work.Id, name, string.Empty, SceneResourceType.Video, isDefault: Scenes.Count == 0);

        var workId = SelectedWork.Work.Id;
        Refresh();
        FocusWork(workId);
        ReloadScenes(id);
        SwitchToScenes();
        ShowFeedback("场景已创建");
    }

    [RelayCommand]
    private void SaveScene() => TrySaveCurrentScene(showSavedToast: true);

    [ObservableProperty] private bool _hasWallpaperProperties;

    [RelayCommand]
    private void OpenWallpaperProperties()
    {
        if (!HasWallpaperProperties) return;
        WallpaperPropertiesWindow.Show(Application.Current.MainWindow, _runtime, EditScenePath.Trim());
    }

    private void UpdateWallpaperPropertiesAvailability()
    {
        var project = EditSceneType == SceneResourceType.Web ? WeWebProject.TryLoad(EditScenePath) : null;
        HasWallpaperProperties = project?.HasEditableProperties == true;
    }

    private bool TrySaveCurrentScene(bool showSavedToast)
    {
        if (SelectedScene is null) return false;

        var trimmedName = EditSceneName.Trim();
        if (trimmedName.Length == 0)
        {
            ShowFeedback("场景名不能为空");
            return false;
        }

        if (Scenes.Any(s => s.Id != SelectedScene.Id &&
                            string.Equals(s.Name.Trim(), trimmedName, StringComparison.OrdinalIgnoreCase)))
        {
            ShowFeedback($"已存在名为「{trimmedName}」的场景，请换一个名称");
            return false;
        }

        var updated = SelectedScene with
        {
            Name = trimmedName,
            ResourcePath = EditScenePath.Trim(),
            ResourceType = EditSceneType,
            IsEnabled = EditSceneEnabled,
            IsDefault = EditSceneDefault,
            TargetMonitors = string.IsNullOrWhiteSpace(EditSceneTargetMonitors) ? null : EditSceneTargetMonitors
        };

        _runtime.Library.UpdateScene(updated);
        _runtime.Library.SetSceneTracks(updated.Id, Choices.Where(choice => choice.IsSelected).Select(choice => choice.Track.Id).ToArray());

        ReloadScenes(updated.Id);
        if (showSavedToast) ShowFeedback("场景已保存");
        return true;
    }

    [RelayCommand]
    private void DeleteScene()
    {
        if (SelectedScene is null || SelectedWork is null) return;

        if (!ConfirmWindow.Show(Application.Current.MainWindow, "删除场景",
            $"删除场景「{SelectedScene.Name}」？", "删除"))
            return;

        _runtime.Library.DeleteScene(SelectedScene.Id);
        var workId = SelectedWork.Work.Id;
        SelectedScene = null;
        Refresh();
        FocusWork(workId);
        ReloadScenes(null);
        ShowFeedback("场景已删除");
    }

    [ObservableProperty] private int? _previewingSceneId;

    public bool IsCurrentScenePreviewing => SelectedScene is not null && PreviewingSceneId == SelectedScene.Id;

    public string DesktopPreviewButtonText => IsCurrentScenePreviewing ? "退出预览" : "桌面预览";

    partial void OnPreviewingSceneIdChanged(int? value)
    {
        OnPropertyChanged(nameof(IsCurrentScenePreviewing));
        OnPropertyChanged(nameof(DesktopPreviewButtonText));
    }

    private void OnRuntimeStateChanged(object? sender, RadioState state)
    {
        var playback = state.Playback;
        Application.Current?.Dispatcher.InvokeAsync(() =>
        {
            SyncPlayingTrack(playback);
            if (PreviewingSceneId is int id && _runtime.State.CurrentScene?.Id != id)
                PreviewingSceneId = null;
        });
    }

    [RelayCommand]
    private async Task ApplySceneAsync()
    {
        if (SelectedScene is null) return;

        if (IsCurrentScenePreviewing)
        {
            await _runtime.ExitScenePreviewAsync();
            PreviewingSceneId = null;
            ShowFeedback("已退出桌面预览");
            return;
        }

        if (!TrySaveCurrentScene(showSavedToast: false)) return;

        var error = await _runtime.ApplySceneAsync(SelectedScene.Id, previewOnly: true);
        if (error is null)
        {
            PreviewingSceneId = SelectedScene.Id;
            ShowFeedback($"正在桌面预览「{SelectedScene.Name}」");
        }
        else
        {
            ShowFeedback(error);
        }
    }

    [RelayCommand]
    private void BrowseResource()
    {
        if (EditSceneType == SceneResourceType.Video && !MpvLibrary.IsAvailable())
        {
            ShowFeedback("视频引擎缺失，请重新安装次元电台");
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = "选择壁纸文件",
            Filter = WallpaperSource.BuildDialogFilter()
        };

        if (dialog.ShowDialog() == true)
        {
            var selectedPath = dialog.FileName;
            if (selectedPath.EndsWith(WebWallpaperPackager.FileExtension, StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var imported = PackageImportConfirm.PrepareUserWebPack(Application.Current.MainWindow, selectedPath);
                    if (imported is null) return;
                    selectedPath = imported;
                }
                catch (Exception exception)
                {
                    ShowFeedback($"导入 .drweb 失败：{FriendlyError.Format(exception)}");
                    return;
                }
            }
            else if (DrVidPackager.IsDrVidFile(selectedPath))
            {
                try
                {
                    var imported = PackageImportConfirm.PrepareUserDrVid(Application.Current.MainWindow, selectedPath);
                    if (imported is null) return;
                    selectedPath = imported;
                }
                catch (Exception exception)
                {
                    ShowFeedback($"导入 .drvid 失败：{FriendlyError.Format(exception)}");
                    return;
                }
            }

            var (resolvedType, resolvedPath, _) = WallpaperSource.ResolveSelection(selectedPath);
            EditScenePath = resolvedPath;
            EditSceneType = resolvedType;
            if (TrySaveCurrentScene(showSavedToast: false))
            {
                RefreshCurrentWorkWallpaperFlag();
                if (SelectedScene is not null) LoadScenePreview(SelectedScene, forceRefreshThumb: true);
                ShowFeedback("已绑定本地画面并保存");
            }
        }
    }

    public bool CanPreviewResource => !string.IsNullOrWhiteSpace(EditScenePath);

    [RelayCommand]
    private void PreviewResource()
    {
        var path = EditScenePath.Trim();
        if (path.Length == 0) return;

        if (EditSceneType != SceneResourceType.Web &&
            EditSceneType != SceneResourceType.Video &&
            (path.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || path.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
        {
            Shell.OpenUrl(path);
            return;
        }

        PreviewLauncher.ShowLocal(
            Application.Current.MainWindow,
            _runtime,
            path,
            EditSceneType,
            title: EditSceneName.Trim(),
            qualityLabel: EditSceneName.Trim(),
            modal: EditSceneType == SceneResourceType.Video,
            onError: ShowFeedback);
    }

    private string NextAvailableSceneName()
    {
        const string baseName = "新场景";
        if (!Scenes.Any(s => string.Equals(s.Name.Trim(), baseName, StringComparison.OrdinalIgnoreCase)))
            return baseName;
        for (var i = 2; ; i++)
        {
            var candidate = $"{baseName} {i}";
            if (!Scenes.Any(s => string.Equals(s.Name.Trim(), candidate, StringComparison.OrdinalIgnoreCase)))
                return candidate;
        }
    }

    [RelayCommand]
    private async Task OpenBiliPickerAsync()
    {
        var owner = Application.Current.MainWindow;
        var choiceWindow = new VideoSourceChoiceWindow(HasVideoSource);
        if (owner is not null) choiceWindow.Owner = owner;
        else choiceWindow.WindowStartupLocation = WindowStartupLocation.CenterScreen;

        if (choiceWindow.ShowDialog() != true) return;

        if (choiceWindow.Choice == VideoSourceChoice.WallpaperCenter)
        {
            var picker = new WallpaperPickerWindow(_runtime, _host, _wallpaperCenter);
            if (owner is not null) picker.Owner = owner;
            else picker.WindowStartupLocation = WindowStartupLocation.CenterScreen;

            if (picker.ShowDialog() == true && !string.IsNullOrEmpty(picker.SelectedPath))
            {
                var (type, resolvedPath, _) = WallpaperSource.ResolveSelection(picker.SelectedPath);
                EditScenePath = resolvedPath;
                EditSceneType = type;
                HasResource = true;
                if (TrySaveCurrentScene(showSavedToast: false))
                {
                    RefreshCurrentWorkWallpaperFlag();
                    if (SelectedScene is not null) LoadScenePreview(SelectedScene, forceRefreshThumb: true);
                    ShowFeedback("已绑定并保存为当前场景壁纸");
                }
            }
            return;
        }

        if (choiceWindow.Choice != VideoSourceChoice.Bili) return;

        var source = _host.VideoSources.FirstOrDefault();
        if (source is null)
        {
            ShowFeedback("未安装视频源插件");
            return;
        }

        if (!MpvLibrary.IsAvailable())
        {
            ShowFeedback("视频引擎缺失，请重新安装次元电台");
            return;
        }

        var initialQuery = !string.IsNullOrWhiteSpace(SelectedScene?.Name)
            ? SelectedScene.Name.Trim()
            : SelectedWork?.Work.Name?.Trim() ?? string.Empty;
        var window = new BiliVideoPickerWindow(source, MpvLibrary.ResolvePath(), _runtime,
            initialQuery, _runtime.State.Playback.Title);
        if (owner is not null) window.Owner = owner;

        if (window.ShowDialog() == true && !string.IsNullOrEmpty(window.SelectedPath))
        {
            EditScenePath = window.SelectedPath;
            EditSceneType = SceneResourceType.Video;
            HasResource = true;
            if (TrySaveCurrentScene(showSavedToast: false))
            {
                RefreshCurrentWorkWallpaperFlag();
                if (SelectedScene is not null) LoadScenePreview(SelectedScene, forceRefreshThumb: true);
                ShowFeedback("已绑定并保存为当前场景壁纸");
            }
        }
    }

    // —— 刷新与联动 ——

    public void Refresh()
    {
        SyncDefaultScene();

        var stayOnDefault = ShowDefaultScenePanel;
        var selectedWorkId = SelectedWork?.Work.Id;
        var selectedTrackId = SelectedTrack?.Id;
        var selectedSceneId = SelectedScene?.Id;

        _allWorks = BuildWorkListItems();
        ApplyFilter();

        if (!stayOnDefault)
        {
            if (selectedWorkId is not null) FocusWork(selectedWorkId.Value);
            else if (Works.Count > 0) SelectedWork = Works[0];
        }

        if (selectedTrackId is not null)
            SelectedTrack = Tracks.FirstOrDefault(track => track.Id == selectedTrackId);

        ReloadScenes(selectedSceneId);
    }

    /// <summary>同步桌面默认场景配置、轮播列表、多屏标签并按需刷新 16:9 预览图。</summary>
    public void SyncDefaultScene(string? notice = null)
    {
        var settings = _runtime.Settings;
        var list = settings.EffectiveDefaultSceneList();
        var activeIdx = list.Count > 0 ? Math.Clamp(_runtime.CurrentDefaultSceneIndex, 0, list.Count - 1) : 0;

        var items = new ObservableCollection<DefaultSceneListItem>();
        for (var i = 0; i < list.Count; i++)
        {
            var entry = list[i];
            var entryType = Enum.TryParse<SceneResourceType>(entry.Type, true, out var parsed) ? parsed : SceneResourceType.Video;
            var displayTitle = WallpaperSource.ResolveDisplayTitle(entry.Path, entry.Title);
            if (string.IsNullOrWhiteSpace(displayTitle)) displayTitle = Path.GetFileNameWithoutExtension(entry.Path);
            items.Add(new DefaultSceneListItem(
                i,
                displayTitle,
                entry.Path,
                FormatSceneType(entryType),
                i == activeIdx,
                !string.IsNullOrWhiteSpace(entry.Path) && File.Exists(entry.Path)));
        }

        DefaultSceneItems = items;
        DefaultSceneIntervalMinutes = settings.DefaultScenePlaylistIntervalMinutes;
        DefaultSceneOrder = settings.DefaultScenePlaylistOrder;

        var path = settings.DefaultScenePath ?? string.Empty;
        var title = settings.DefaultSceneTitle ?? string.Empty;
        var parsedMainType = Enum.TryParse<SceneResourceType>(settings.DefaultSceneType, true, out var mt) ? mt : SceneResourceType.Video;

        DefaultScenePath = path;
        DefaultSceneTitle = title;
        DefaultSceneTypeText = string.IsNullOrWhiteSpace(path) ? string.Empty : FormatSceneType(parsedMainType);

        // 刷新目标屏幕切换胶囊（首位固定「全部共用」，其后按当前系统显示器顺序排列）
        var monitors = Monitors.All();
        HasMultipleMonitors = monitors.Count > 1;
        var disabledSet = settings.DisabledWallpaperMonitors?.ToHashSet() ?? [];
        var tabs = new ObservableCollection<DefaultSceneMonitorTab>
        {
            new(null, "全部共用", "全", string.Empty, list.Count > 0, false, SelectedDefaultMonitorIndex is null)
        };
        for (var i = 0; i < monitors.Count; i++)
        {
            var m = monitors[i];
            var isDisabled = disabledSet.Contains(i);
            var hasOv = !isDisabled && settings.DefaultSceneMonitorOverrides.TryGetValue(i, out var ov)
                && !string.IsNullOrWhiteSpace(ov.Path);
            var label = m.Index == 0 ? $"显示器 {i + 1}（主屏）" : $"显示器 {i + 1}";
            tabs.Add(new DefaultSceneMonitorTab(i, label, (i + 1).ToString(), $"{m.Width}×{m.Height}", hasOv, isDisabled, SelectedDefaultMonitorIndex == i));
        }
        DefaultSceneMonitorTabs = tabs;

        if (!HasMultipleMonitors || (SelectedDefaultMonitorIndex is { } monIdx && monIdx >= monitors.Count))
            SelectedDefaultMonitorIndex = null;

        if (SelectedDefaultMonitorIndex is { } activeMon)
        {
            if (disabledSet.Contains(activeMon))
            {
                IsSelectedMonitorDisabled = true;
                HasSelectedMonitorOverride = false;
                SelectedMonitorTitle = "不显示壁纸（保留系统桌面）";
                SelectedMonitorPath = string.Empty;
                SelectedMonitorTypeText = string.Empty;
                LoadDefaultScenePreview(string.Empty, SceneResourceType.Video);
            }
            else if (settings.DefaultSceneMonitorOverrides.TryGetValue(activeMon, out var ov) && !string.IsNullOrWhiteSpace(ov.Path))
            {
                var ovType = Enum.TryParse<SceneResourceType>(ov.Type, true, out var ot) ? ot : SceneResourceType.Video;
                IsSelectedMonitorDisabled = false;
                HasSelectedMonitorOverride = true;
                SelectedMonitorTitle = WallpaperSource.ResolveDisplayTitle(ov.Path, ov.Title);
                SelectedMonitorPath = ov.Path;
                SelectedMonitorTypeText = FormatSceneType(ovType);
                LoadDefaultScenePreview(ov.Path, ovType);
            }
            else
            {
                IsSelectedMonitorDisabled = false;
                HasSelectedMonitorOverride = false;
                SelectedMonitorTitle = HasDefaultScene ? $"跟随共用 · {DefaultSceneText}" : "跟随共用（未设置）";
                SelectedMonitorPath = string.Empty;
                SelectedMonitorTypeText = string.Empty;
                LoadDefaultScenePreview(path, parsedMainType);
            }
        }
        else
        {
            IsSelectedMonitorDisabled = false;
            HasSelectedMonitorOverride = false;
            LoadDefaultScenePreview(path, parsedMainType);
        }

        if (notice is not null) DefaultSceneNotice = notice;
        NotifyDefaultScene();
    }

    private static string FormatSceneType(SceneResourceType type) => type switch
    {
        SceneResourceType.Image => "图片",
        SceneResourceType.Web => "网页",
        _ => "视频"
    };

    private string? PickDefaultMediaFile(string dialogTitle)
    {
        var dialog = new OpenFileDialog
        {
            Title = dialogTitle,
            Filter = WallpaperSource.BuildDialogFilter()
        };
        if (dialog.ShowDialog() != true) return null;

        var selectedPath = dialog.FileName;
        if (selectedPath.EndsWith(WebWallpaperPackager.FileExtension, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                return PackageImportConfirm.PrepareUserWebPack(Application.Current.MainWindow, selectedPath);
            }
            catch (Exception exception)
            {
                DefaultSceneNotice = $"导入 .drweb 失败：{FriendlyError.Format(exception)}";
                return null;
            }
        }
        if (DrVidPackager.IsDrVidFile(selectedPath))
        {
            try
            {
                return PackageImportConfirm.PrepareUserDrVid(Application.Current.MainWindow, selectedPath);
            }
            catch (Exception exception)
            {
                DefaultSceneNotice = $"导入 .drvid 失败：{FriendlyError.Format(exception)}";
                return null;
            }
        }
        return selectedPath;
    }

    [RelayCommand]
    private void SelectDefaultScene()
    {
        ShowDefaultScenePanel = true;
        SelectedWork = null;
        SyncDefaultScene();
    }

    [RelayCommand]
    private void SelectDefaultMonitorTab(DefaultSceneMonitorTab tab)
    {
        SelectedDefaultMonitorIndex = tab.MonitorIndex;
        SyncDefaultScene();
    }

    [RelayCommand]
    private async Task BrowseDefaultSceneAsync()
    {
        var selectedPath = PickDefaultMediaFile("添加桌面默认场景");
        if (selectedPath is null) return;

        var (type, resolvedPath, projectTitle) = WallpaperSource.ResolveSelection(selectedPath);
        var title = string.IsNullOrWhiteSpace(projectTitle) ? Path.GetFileNameWithoutExtension(resolvedPath) : projectTitle;
        var error = await _runtime.AddDefaultSceneAsync(resolvedPath, type, title, applyNow: true);
        if (error is not null)
        {
            DefaultSceneNotice = error;
            return;
        }

        SyncDefaultScene($"已添加并设为「{title}」");
    }

    [RelayCommand]
    private async Task ActivateDefaultSceneItemAsync(DefaultSceneListItem item)
    {
        var error = await _runtime.ActivateDefaultSceneAtAsync(item.Index);
        if (error is not null)
        {
            DefaultSceneNotice = error;
            return;
        }
        SyncDefaultScene($"已切换到「{item.Title}」");
    }

    [RelayCommand]
    private async Task NextDefaultSceneAsync()
    {
        var error = await _runtime.NextDefaultSceneAsync();
        if (error is not null)
        {
            DefaultSceneNotice = error;
            return;
        }
        SyncDefaultScene($"已切换到「{DefaultSceneText}」");
    }

    [RelayCommand]
    private void MoveDefaultSceneUp(DefaultSceneListItem item)
    {
        if (item.Index <= 0) return;
        _runtime.MoveDefaultScene(item.Index, item.Index - 1);
        SyncDefaultScene();
    }

    [RelayCommand]
    private void MoveDefaultSceneDown(DefaultSceneListItem item)
    {
        if (item.Index >= DefaultSceneItems.Count - 1) return;
        _runtime.MoveDefaultScene(item.Index, item.Index + 1);
        SyncDefaultScene();
    }

    [RelayCommand]
    private async Task RemoveDefaultSceneItemAsync(DefaultSceneListItem item)
    {
        await _runtime.RemoveDefaultSceneAtAsync(item.Index);
        SyncDefaultScene($"已移除「{item.Title}」");
    }

    [RelayCommand]
    private void SelectDefaultInterval(object? parameter)
    {
        var minutes = parameter switch
        {
            int v => v,
            string s when int.TryParse(s, out var parsed) => parsed,
            _ => 0
        };
        _runtime.UpdateDefaultScenePlaylistOptions(minutes, DefaultSceneOrder);
        SyncDefaultScene(minutes > 0 ? $"已开启每 {minutes} 分钟自动轮播" : "已关闭自动轮播");
    }

    [RelayCommand]
    private void SelectDefaultOrder(object? parameter)
    {
        var order = parameter switch
        {
            DefaultScenePlaylistOrder o => o,
            string s when Enum.TryParse<DefaultScenePlaylistOrder>(s, true, out var parsed) => parsed,
            _ => DefaultScenePlaylistOrder.Sequential
        };
        _runtime.UpdateDefaultScenePlaylistOptions(DefaultSceneIntervalMinutes, order);
        SyncDefaultScene(order == DefaultScenePlaylistOrder.Shuffle ? "已切换为随机轮播" : "已切换为顺序轮播");
    }

    [RelayCommand]
    private void IdentifyMonitors() => MonitorIdentifyOverlay.ShowAll();

    [RelayCommand]
    private async Task SetMonitorFollowAsync()
    {
        if (SelectedDefaultMonitorIndex is not { } monitorIndex) return;
        await _runtime.SetMonitorDisabledAsync(monitorIndex, false);
        await _runtime.ClearMonitorDefaultSceneAsync(monitorIndex);
        SyncDefaultScene($"显示器 {monitorIndex + 1} 已恢复跟随共用");
    }

    [RelayCommand]
    private async Task SetMonitorDisabledAsync()
    {
        if (SelectedDefaultMonitorIndex is not { } monitorIndex) return;
        await _runtime.SetMonitorDisabledAsync(monitorIndex, true);
        SyncDefaultScene($"显示器 {monitorIndex + 1} 已设为不显示壁纸");
    }

    [RelayCommand]
    private async Task BrowseMonitorDefaultSceneAsync()
    {
        if (SelectedDefaultMonitorIndex is not { } monitorIndex) return;
        var selectedPath = PickDefaultMediaFile($"选择显示器 {monitorIndex + 1} 独立壁纸");
        if (selectedPath is null) return;

        var (type, resolvedPath, projectTitle) = WallpaperSource.ResolveSelection(selectedPath);
        var title = string.IsNullOrWhiteSpace(projectTitle) ? Path.GetFileNameWithoutExtension(resolvedPath) : projectTitle;
        await _runtime.SetMonitorDisabledAsync(monitorIndex, false);
        var error = await _runtime.SetMonitorDefaultSceneAsync(monitorIndex, resolvedPath, type, title);
        if (error is not null)
        {
            DefaultSceneNotice = error;
            return;
        }
        SyncDefaultScene($"已为显示器 {monitorIndex + 1} 设置「{title}」");
    }

    [RelayCommand]
    private void ToggleSceneMonitor(SceneMonitorChip chip)
    {
        if (SelectedScene is null) return;
        if (chip.MonitorIndex is null)
        {
            EditSceneTargetMonitors = string.Empty;
        }
        else
        {
            var current = Scene.ParseTargetMonitors(EditSceneTargetMonitors)?.ToHashSet() ?? [];
            if (!current.Add(chip.MonitorIndex.Value))
                current.Remove(chip.MonitorIndex.Value);

            var allCount = Monitors.All().Count;
            EditSceneTargetMonitors = (current.Count == 0 || current.Count >= allCount)
                ? string.Empty
                : string.Join(',', current.Order());
        }

        RebuildSceneMonitorOptions();
        if (!_isLoadingScene) TrySaveCurrentScene(showSavedToast: false);
    }

    private void RebuildSceneMonitorOptions()
    {
        var monitors = Monitors.All();
        HasMultipleMonitors = monitors.Count > 1;
        if (!HasMultipleMonitors)
        {
            SceneMonitorOptions = [];
            return;
        }

        var selected = Scene.ParseTargetMonitors(EditSceneTargetMonitors)?.ToHashSet();
        var options = new ObservableCollection<SceneMonitorChip>
        {
            new(null, "全部", selected is null || selected.Count == 0)
        };
        for (var i = 0; i < monitors.Count; i++)
        {
            options.Add(new SceneMonitorChip(i, $"屏 {i + 1}", selected?.Contains(i) == true));
        }
        SceneMonitorOptions = options;
    }

    [RelayCommand]
    private async Task ClearMonitorDefaultSceneAsync()
    {
        if (SelectedDefaultMonitorIndex is not { } monitorIndex) return;
        var error = await _runtime.ClearMonitorDefaultSceneAsync(monitorIndex);
        if (error is not null)
        {
            DefaultSceneNotice = error;
            return;
        }
        SyncDefaultScene($"显示器 {monitorIndex + 1} 已恢复跟随共用默认场景");
    }

    [RelayCommand]
    private async Task ApplyDefaultSceneAsync()
    {
        if (!HasDefaultScene && !HasSelectedMonitorOverride) return;
        await _runtime.RestoreDefaultSceneAsync(force: true);
        DefaultSceneNotice = "已将默认场景应用到桌面";
    }

    [RelayCommand]
    private async Task ClearDefaultSceneAsync()
    {
        var error = await _runtime.ClearDefaultSceneAsync();
        if (error is not null)
        {
            DefaultSceneNotice = error;
            return;
        }

        SyncDefaultScene("已清空共用默认场景列表");
    }

    private void LoadDefaultScenePreview(string path, SceneResourceType type)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            _defaultPreviewCts?.Cancel();
            _defaultPreviewCts = null;
            _defaultPreviewCacheKey = null;
            DefaultScenePreview = null;
            return;
        }

        var cacheKey = $"{type}|{path}";
        if (HasDefaultScenePreview && string.Equals(_defaultPreviewCacheKey, cacheKey, StringComparison.Ordinal))
            return;

        _defaultPreviewCts?.Cancel();
        _defaultPreviewCacheKey = cacheKey;
        DefaultScenePreview = null;

        var cts = new CancellationTokenSource();
        _defaultPreviewCts = cts;
        var token = cts.Token;

        _ = Task.Run(() =>
        {
            try
            {
                ImageSource? image = null;
                if (type == SceneResourceType.Image)
                {
                    image = LoadBitmapImage(path, 480);
                }
                else if (type == SceneResourceType.Web)
                {
                    var hash = SHA256.HashData(Encoding.UTF8.GetBytes(path.ToLowerInvariant()));
                    var shotPath = Path.Combine(AppPaths.ThumbnailDirectory, $"video-{Convert.ToHexString(hash, 0, 8).ToLowerInvariant()}.jpg");
                    if (File.Exists(shotPath)) image = LoadBitmapImage(shotPath, 480);
                    if (image is null)
                    {
                        var previewPath = WeWebProject.TryLoad(path)?.PreviewFullPath;
                        if (previewPath is not null) image = LoadBitmapImage(previewPath, 480);
                    }
                }
                else
                {
                    image = ShellVideoInfo.TryGetThumbnail(path, 480, 270);
                }

                if (token.IsCancellationRequested || image is null) return;
                Application.Current?.Dispatcher.InvokeAsync(() =>
                {
                    if (token.IsCancellationRequested) return;
                    DefaultScenePreview = image;
                });
            }
            catch
            {
                // 缩略图加载失败保持占位图标即可。
            }
        }, token);
    }

    public void FocusWork(int workId, bool openScenes = false)
    {
        if (_allWorks.Count == 0) _allWorks = BuildWorkListItems();

        var item = _allWorks.FirstOrDefault(entry => entry.Work.Id == workId);
        if (item is null) return;

        if (!Works.Contains(item))
        {
            SearchText = string.Empty;
            OnlyWithWallpaper = false;
            ApplyFilter();
        }

        SelectedWork = Works.FirstOrDefault(entry => entry.Work.Id == workId);
        if (openScenes) SwitchToScenes();
    }

    private IReadOnlyList<WorkListItem> BuildWorkListItems()
    {
        var summaries = _runtime.Library.GetWorkSummaries();
        var items = new List<WorkListItem>(summaries.Count);
        foreach (var summary in summaries)
        {
            var firstScene = summary.SceneCount > 0
                ? _runtime.Library.GetScenes(summary.Work.Id)
                    .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s.ResourcePath) && File.Exists(s.ResourcePath))
                : null;
            var hasWallpaper = firstScene is not null;
            var thumbPath = firstScene is null ? null : FindWorkThumbPath(firstScene);
            items.Add(new WorkListItem(summary, hasWallpaper, thumbPath));
        }

        return items;
    }

    /// <summary>只找缩略图文件在哪，不解码；解码留给列表可见行按需做。</summary>
    private static string? FindWorkThumbPath(Scene scene)
    {
        string? imagePath = null;
        if (scene.ResourceType == SceneResourceType.Image)
        {
            imagePath = scene.ResourcePath;
        }
        else if (scene.ResourceType is SceneResourceType.Video or SceneResourceType.Web)
        {
            var byId = Path.Combine(AppPaths.ThumbnailDirectory, $"scene-{scene.Id}.jpg");
            if (scene.ResourceType == SceneResourceType.Video && File.Exists(byId))
            {
                imagePath = byId;
            }
            else
            {
                var hash = SHA256.HashData(Encoding.UTF8.GetBytes(scene.ResourcePath.ToLowerInvariant()));
                var byHash = Path.Combine(AppPaths.ThumbnailDirectory, $"video-{Convert.ToHexString(hash, 0, 8).ToLowerInvariant()}.jpg");
                if (File.Exists(byHash)) imagePath = byHash;
                else if (scene.ResourceType == SceneResourceType.Web)
                    imagePath = WeWebProject.TryLoad(scene.ResourcePath)?.PreviewFullPath;
            }
        }

        return imagePath is not null && File.Exists(imagePath) ? imagePath : null;
    }

    /// <summary>列表可见行调用：按 120 宽解码作品缩略图，失败就留空。</summary>
    internal static ImageSource? LoadWorkThumbnail(string path)
    {
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.UriSource = new Uri(path);
            image.DecodePixelWidth = 120;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch
        {
            return null;
        }
    }

    private void RefreshCurrentWorkWallpaperFlag()
    {
        if (SelectedWork is null) return;
        var workId = SelectedWork.Work.Id;
        var selectedSceneId = SelectedScene?.Id;
        _allWorks = BuildWorkListItems();
        ApplyFilter();
        SelectedWork = Works.FirstOrDefault(w => w.Work.Id == workId) ?? Works.FirstOrDefault();
        if (selectedSceneId is not null)
            SelectedScene = Scenes.FirstOrDefault(s => s.Id == selectedSceneId);
    }

    partial void OnSearchTextChanged(string value) => ApplyFilter();

    partial void OnSelectedWorkChanged(WorkListItem? value)
    {
        if (_isLoadingWork) return;
        if (value is not null) ShowDefaultScenePanel = false;
        _workSaveTimer.Stop();
        _isLoadingWork = true;
        try
        {
            HasWorkSelection = value is not null;
            SelectedWorkPackMeta = ResolveWorkPackMeta(value?.Work.Id);
            Tracks = [];
            SelectedTrack = null;
            EditWorkName = value?.Work.Name ?? string.Empty;
            EditWorkOriginal = value?.Work.OriginalName ?? string.Empty;
            EditWorkAliases = value is null ? string.Empty : string.Join(Environment.NewLine, value.Work.Aliases);

            if (value is null)
            {
                Scenes = [];
                SelectedScene = null;
                return;
            }

            var work = _runtime.Library.GetWork(value.Work.Id);
            if (work is not null)
            {
                EditWorkAliases = string.Join(Environment.NewLine, work.Aliases);
                Tracks = new ObservableCollection<LibraryTrack>(_runtime.Library.GetTracksOfWork(work.Id));
            }

            ReloadScenes(null);
        }
        finally
        {
            _isLoadingWork = false;
        }
    }

    partial void OnEditWorkNameChanged(string value) => ScheduleWorkAutoSave();
    partial void OnEditWorkOriginalChanged(string value) => ScheduleWorkAutoSave();
    partial void OnEditWorkAliasesChanged(string value) => ScheduleWorkAutoSave();

    private void ScheduleWorkAutoSave()
    {
        if (_isLoadingWork || SelectedWork is null) return;
        _workSaveTimer.Stop();
        _workSaveTimer.Start();
    }

    partial void OnSelectedTrackChanged(LibraryTrack? value)
    {
        _trackAliasSaveTimer.Stop();
        _isLoadingTrack = true;
        try
        {
            HasTrackSelection = value is not null;
            TrackAliases = value is null
                ? string.Empty
                : string.Join(Environment.NewLine, _runtime.Library.GetTrackAliases(value.Id));
        }
        finally
        {
            _isLoadingTrack = false;
        }
    }

    partial void OnTrackAliasesChanged(string value)
    {
        if (_isLoadingTrack || SelectedTrack is null) return;
        _trackAliasSaveTimer.Stop();
        _trackAliasSaveTimer.Start();
    }

    partial void OnSelectedSceneChanged(Scene? value)
    {
        _nameSaveTimer.Stop();
        _isLoadingScene = true;
        try
        {
            HasSceneSelection = value is not null;
            if (value is null)
            {
                EditSceneName = string.Empty;
                EditScenePath = string.Empty;
                Choices = [];
                HasResource = false;
                HasWallpaperProperties = false;
                ResourceDisplayName = "尚未选择画面";
                ClearScenePreview();
                return;
            }

            EditSceneName = value.Name;
            EditScenePath = value.ResourcePath;
            EditSceneType = value.ResourceType;
            EditSceneEnabled = value.IsEnabled;
            EditSceneDefault = value.IsDefault;
            EditSceneTargetMonitors = value.TargetMonitors ?? string.Empty;
            RebuildSceneMonitorOptions();
            HasResource = File.Exists(value.ResourcePath);
            ResourceDisplayName = ResolveResourceLabel(value.ResourcePath);
            UpdateWallpaperPropertiesAvailability();

            var linked = _runtime.Library.GetSceneTracks(value.Id).Select(track => track.Id).ToHashSet();
            Choices = new ObservableCollection<TrackChoice>(
                _runtime.Library.GetTracksOfWork(value.WorkId)
                    .Select(track => new TrackChoice(track, linked.Contains(track.Id), OnSceneFieldChanged)));

            LoadScenePreview(value, forceRefreshThumb: false);
            OnPropertyChanged(nameof(IsCurrentScenePreviewing));
            OnPropertyChanged(nameof(DesktopPreviewButtonText));
        }
        finally
        {
            _isLoadingScene = false;
        }
    }

    partial void OnEditSceneNameChanged(string value)
    {
        if (_isLoadingScene) return;
        _nameSaveTimer.Stop();
        _nameSaveTimer.Start();
    }

    partial void OnEditSceneTypeChanged(SceneResourceType value)
    {
        UpdateWallpaperPropertiesAvailability();
        OnSceneFieldChanged();
    }

    partial void OnEditSceneEnabledChanged(bool value) => OnSceneFieldChanged();
    partial void OnEditSceneDefaultChanged(bool value) => OnSceneFieldChanged();

    private void OnSceneFieldChanged()
    {
        if (_isLoadingScene || SelectedScene is null) return;
        TrySaveCurrentScene(showSavedToast: false);
    }

    partial void OnEditScenePathChanged(string value)
    {
        HasResource = File.Exists(value);
        ResourceDisplayName = ResolveResourceLabel(value);
        UpdateWallpaperPropertiesAvailability();
        OnPropertyChanged(nameof(CanPreviewResource));
    }

    private static string ResolveResourceLabel(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "尚未选择画面";
        var trimmed = path.Trim();
        var name = Path.GetFileNameWithoutExtension(trimmed);
        if (string.IsNullOrWhiteSpace(name)) name = Path.GetFileName(trimmed);
        return File.Exists(trimmed) ? name : $"{name}（文件不存在）";
    }

    private void ClearScenePreview()
    {
        _previewCts?.Cancel();
        _previewCts?.Dispose();
        _previewCts = null;
        _previewCacheKey = null;
        ScenePreview = null;
        HasScenePreview = false;
    }

    /// <summary>异步加载当前场景的 16:9 缩略图预览（复用 thumbs 缓存与 ShellVideoInfo 抓帧）。</summary>
    private void LoadScenePreview(Scene scene, bool forceRefreshThumb)
    {
        var path = scene.ResourcePath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            ClearScenePreview();
            return;
        }

        var cacheKey = $"{scene.Id}|{path}";
        if (!forceRefreshThumb && HasScenePreview && string.Equals(_previewCacheKey, cacheKey, StringComparison.Ordinal))
            return;

        ClearScenePreview();
        _previewCacheKey = cacheKey;

        var cts = new CancellationTokenSource();
        _previewCts = cts;
        var token = cts.Token;

        _ = Task.Run(() =>
        {
            try
            {
                ImageSource? image = null;
                if (scene.ResourceType == SceneResourceType.Image)
                {
                    image = LoadBitmapImage(path, 480);
                }
                else if (scene.ResourceType == SceneResourceType.Web)
                {
                    // 优先用桌面运行时的实拍截图，没有就退回项目自带预览图。
                    var hash = SHA256.HashData(Encoding.UTF8.GetBytes(path.ToLowerInvariant()));
                    var shotPath = Path.Combine(AppPaths.ThumbnailDirectory, $"video-{Convert.ToHexString(hash, 0, 8).ToLowerInvariant()}.jpg");
                    if (File.Exists(shotPath)) image = LoadBitmapImage(shotPath, 480);
                    if (image is null)
                    {
                        var previewPath = WeWebProject.TryLoad(path)?.PreviewFullPath;
                        if (previewPath is not null) image = LoadBitmapImage(previewPath, 480);
                    }
                }
                else if (scene.ResourceType == SceneResourceType.Video)
                {
                    var thumbPath = Path.Combine(AppPaths.ThumbnailDirectory, $"scene-{scene.Id}.jpg");
                    if (!forceRefreshThumb && File.Exists(thumbPath)
                        && File.GetLastWriteTimeUtc(thumbPath) >= File.GetLastWriteTimeUtc(path))
                    {
                        image = LoadBitmapImage(thumbPath, 480);
                    }

                    if (image is null)
                    {
                        image = ShellVideoInfo.TryGetThumbnail(path, 480, 270);
                        if (image is not null) SaveThumbnailCache(image, thumbPath);
                    }
                }

                if (token.IsCancellationRequested || image is null) return;
                Application.Current?.Dispatcher.InvokeAsync(() =>
                {
                    if (token.IsCancellationRequested) return;
                    ScenePreview = image;
                    HasScenePreview = true;
                });
            }
            catch
            {
                // 缩略图失败保持占位即可，不影响编辑。
            }
        }, token);
    }

    private static BitmapImage? LoadBitmapImage(string path, int decodeWidth)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = decodeWidth;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private static void SaveThumbnailCache(ImageSource source, string thumbPath)
    {
        try
        {
            if (source is not BitmapSource bmp) return;
            Directory.CreateDirectory(AppPaths.ThumbnailDirectory);
            var encoder = new JpegBitmapEncoder { QualityLevel = 86 };
            encoder.Frames.Add(BitmapFrame.Create(bmp));
            using var stream = File.Create(thumbPath);
            encoder.Save(stream);
        }
        catch
        {
        }
    }

    private void ReloadScenes(int? selectSceneId)
    {
        if (SelectedWork is null)
        {
            Scenes = [];
            SelectedScene = null;
            return;
        }

        Scenes = new ObservableCollection<Scene>(_runtime.Library.GetScenes(SelectedWork.Work.Id));

        if (selectSceneId is not null) SelectedScene = Scenes.FirstOrDefault(scene => scene.Id == selectSceneId);
        else if (SelectedScene is not null && !Scenes.Any(scene => scene.Id == SelectedScene.Id)) SelectedScene = null;

        if (SelectedScene is null && Scenes.Count > 0) SelectedScene = Scenes[0];
    }

    private void ApplyFilter()
    {
        var query = SearchText.Trim();
        IEnumerable<WorkListItem> filtered = _allWorks;

        if (OnlyWithWallpaper)
            filtered = filtered.Where(item => item.HasWallpaper);

        if (!string.IsNullOrEmpty(query))
        {
            filtered = filtered.Where(item =>
                item.Work.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                item.Work.OriginalName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                item.Work.Aliases.Any(alias => alias.Contains(query, StringComparison.OrdinalIgnoreCase)));
        }

        // 有壁纸的作品始终排在前面，常用作品不会被大曲库淹没。
        Works = new ObservableCollection<WorkListItem>(
            filtered.OrderByDescending(item => item.HasWallpaper));
    }

    // —— 场景与作品分享（口令 / 离线完整包）及统一导入 ——

    [RelayCommand]
    private Task OpenImportDialogAsync() => RunImportDialogAsync(detectedShareCode: null);

    /// <summary>剪贴板自动识别到 DR1 口令时，直接弹出精简确认窗。</summary>
    public Task OpenDetectedShareCodeAsync(string shareCode) => RunImportDialogAsync(shareCode);

    public ScenePackPlazaViewModel OnlinePacks { get; }

    public IReadOnlyList<string> Sections { get; } = ["我的场景", "在线场景"];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMyLibraryTab))]
    [NotifyPropertyChangedFor(nameof(IsOnlinePacksTab))]
    private string _selectedSection = "我的场景";

    public bool IsMyLibraryTab => SelectedSection == "我的场景";
    public bool IsOnlinePacksTab => SelectedSection == "在线场景";

    partial void OnSelectedSectionChanged(string value)
    {
        if (value == "在线场景")
        {
            OnlinePacks.SyncInstalledStates();
            OnlinePacks.EnsureLoaded();
        }
    }

    public void SwitchToMyLibraryTab() => SelectedSection = "我的场景";

    public Task<WorkPackImportResult?> ImportOnlinePackAsync(string path, string label, bool overwriteConflicts) =>
        ImportPackFileAsync(path, label, overwriteConflicts);

    /// <summary>切回「我的场景」并自动定位到目标作品。</summary>
    public void FocusAndOpenWork(IReadOnlyList<int>? workIds, string? fallbackWorkName)
    {
        Refresh();
        SwitchToMyLibraryTab();

        int? targetId = null;
        if (workIds is { Count: > 0 })
        {
            targetId = workIds.FirstOrDefault(id => _runtime.Library.GetWork(id) is not null);
            if (targetId == 0) targetId = null;
        }

        if (targetId is null && !string.IsNullOrWhiteSpace(fallbackWorkName))
        {
            targetId = _runtime.Library.GetWorks()
                .FirstOrDefault(w => string.Equals(w.Name.Trim(), fallbackWorkName.Trim(), StringComparison.OrdinalIgnoreCase))
                ?.Id;
        }

        if (targetId is { } id)
            FocusWork(id, openScenes: true);
    }

    /// <summary>按作品 ID 批量删除作品（用于卸载在线场景套装），不删硬盘壁纸文件。</summary>
    public int DeleteWorksByIds(IReadOnlyList<int> workIds)
    {
        var deleted = 0;
        foreach (var id in workIds.Distinct())
        {
            if (_runtime.Library.GetWork(id) is null) continue;
            _runtime.Library.DeleteWork(id);
            deleted++;
        }

        if (deleted > 0)
        {
            Refresh();
            _ = _runtime.RefreshAsync();
        }
        return deleted;
    }

    /// <summary>主窗口拖入 .drpack 或 .json 文件时，先弹出预览确认窗再决定是否导入。</summary>
    public async Task ImportDroppedPackFileAsync(string path)
    {
        var window = new ImportWorkPackWindow(detectedPackFilePath: path, wallpaperCenter: _wallpaperCenter);
        if (Application.Current.MainWindow is { } owner) window.Owner = owner;

        if (window.ShowDialog() != true || string.IsNullOrWhiteSpace(window.SelectedFilePath)) return;
        await ImportPackFileAsync(window.SelectedFilePath, Path.GetFileName(window.SelectedFilePath), window.OverwriteConflicts);
    }

    /// <summary>在场景库页拖入视频/图片/网页文件时，直接绑定到当前选中场景或为当前作品新建场景。</summary>
    public void AssignDroppedMedia(string path, SceneResourceType type)
    {
        if (SelectedWork is null) return;

        // 切回「场景」子页让用户立刻看到预览卡变化。
        ShowScenesTab = true;

        if (SelectedScene is not null)
        {
            EditScenePath = path;
            EditSceneType = type;
            HasResource = true;
            if (TrySaveCurrentScene(showSavedToast: false))
            {
                RefreshCurrentWorkWallpaperFlag();
                if (SelectedScene is not null) LoadScenePreview(SelectedScene, forceRefreshThumb: true);
                ShowFeedback($"已设为场景「{SelectedScene?.Name}」素材");
            }
            return;
        }

        var sceneName = Path.GetFileNameWithoutExtension(path);
        if (string.IsNullOrWhiteSpace(sceneName)) sceneName = "新场景";
        var isDefault = Scenes.Count == 0;
        var newId = _runtime.Library.CreateScene(SelectedWork.Work.Id, sceneName, path, type, isDefault);
        ReloadScenes(newId);
        RefreshCurrentWorkWallpaperFlag();
        ShowFeedback($"已为「{SelectedWork.Work.Name}」新建场景「{sceneName}」");
    }

    private async Task RunImportDialogAsync(string? detectedShareCode)
    {
        var window = new ImportWorkPackWindow(detectedShareCode, wallpaperCenter: _wallpaperCenter);
        if (Application.Current.MainWindow is { } owner) window.Owner = owner;

        if (window.ShowDialog() != true) return;

        if (window.ParsedManifest is { } manifest)
        {
            try
            {
                var overwrite = window.OverwriteConflicts;
                var result = await Task.Run(() => WorkPackService.ImportManifest(_runtime.Library, manifest, overwrite));
                Refresh();
                _ = _runtime.RefreshAsync();
                ShowImportSummary(result);

                if (result.PendingDownloads is { Count: > 0 } pending)
                    _ = DownloadPendingScenesAsync(pending);
            }
            catch (Exception ex)
            {
                RadioLog.Warn("导入分享口令失败", ex);
                ShowFeedback($"导入失败：{FriendlyError.Format(ex)}");
            }
            return;
        }

        if (!string.IsNullOrWhiteSpace(window.SelectedFilePath))
            await ImportPackFileAsync(window.SelectedFilePath, Path.GetFileName(window.SelectedFilePath), window.OverwriteConflicts);
    }

    private async Task<WorkPackImportResult?> ImportPackFileAsync(string path, string label, bool overwriteConflicts = false)
    {
        try
        {
            ShowFeedback($"正在导入 {label}…");
            var videoDir = _runtime.Settings.VideoDirectory;
            var result = await Task.Run(() =>
            {
                var imported = WorkPackService.ImportPack(_runtime.Library, path, videoDir, overwriteConflicts);
                if (imported.AddedWorkIds is { Count: > 0 } &&
                    WorkPackService.TryInspectPackFile(path, out var manifest, out _) &&
                    manifest is not null)
                {
                    var packId = AppPaths.SanitizeName(
                        string.IsNullOrWhiteSpace(manifest.Name) ? Path.GetFileNameWithoutExtension(path) : manifest.Name,
                        "local-pack");
                    WorkPackService.SaveInstalledPack(
                        packId,
                        manifest.Version ?? string.Empty,
                        imported.AddedWorkIds,
                        manifest.Name,
                        manifest.Author);
                }
                return imported;
            });
            Refresh();
            if (SelectedScene is not null)
                LoadScenePreview(SelectedScene, forceRefreshThumb: true);
            _ = _runtime.RefreshAsync();
            ShowImportSummary(result);

            if (result.PendingDownloads is { Count: > 0 } pending)
                _ = DownloadPendingScenesAsync(pending);
            return result;
        }
        catch (Exception ex)
        {
            RadioLog.Warn($"导入作品包失败：{path}", ex);
            ShowFeedback($"导入失败：{FriendlyError.Format(ex)}");
            return null;
        }
    }

    /// <summary>口令或轻量包导入后，按 SourceRef 去重并以 3 路并发下载对应素材并回填到场景。</summary>
    private async Task DownloadPendingScenesAsync(IReadOnlyList<PendingSceneDownload> pending)
    {
        var task = _downloads.Begin($"下载导入素材（{pending.Count} 个）");
        try
        {
            var plugins = _host.Loaded.OfType<IVideoPanelPlugin>().ToArray();
            var videoDir = _runtime.Settings.VideoDirectory;
            Directory.CreateDirectory(videoDir);

            var groups = pending
                .GroupBy(p => p.SourceRef, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            var dispatcher = Application.Current?.Dispatcher;
            using var gate = new SemaphoreSlim(3, 3);

            var completedGroups = 0;
            var succeeded = 0;
            var failed = 0;
            var noPluginCount = 0;

            var tasks = groups.Select(async group =>
            {
                var items = group.ToArray();
                var sourceRef = items[0].SourceRef;
                var displayName = items[0].SceneName;
                var isWallpaperCenterRef = sourceRef.StartsWith(
                    WorkPackService.WallpaperCenterRefPrefix, StringComparison.OrdinalIgnoreCase);

                var acquired = false;
                try
                {
                    await gate.WaitAsync(task.Token);
                    acquired = true;
                    if (task.Token.IsCancellationRequested) return;

                    (string Path, SceneResourceType Type) resolved;
                    if (isWallpaperCenterRef)
                    {
                        var wallpaperId = sourceRef[WorkPackService.WallpaperCenterRefPrefix.Length..].Trim();
                        if (dispatcher is not null)
                            await dispatcher.InvokeAsync(() => ShowFeedback($"正在获取壁纸中心素材：{displayName}…"));
                        var ensured = dispatcher is not null
                            ? await await dispatcher.InvokeAsync(() => _wallpaperCenter.EnsureWallpaperByIdAsync(wallpaperId, task.Token))
                            : await _wallpaperCenter.EnsureWallpaperByIdAsync(wallpaperId, task.Token);
                        if (ensured is null)
                        {
                            Interlocked.Add(ref failed, items.Length);
                            return;
                        }

                        resolved = ensured.Value;
                    }
                    else
                    {
                        // 本地视频目录已存在同视频源编号的文件，直接复用无需重下。
                        var existingPath = FindExistingVideoByRef(videoDir, sourceRef);
                        if (string.IsNullOrWhiteSpace(existingPath))
                        {
                            if (plugins.Length == 0)
                            {
                                Interlocked.Add(ref noPluginCount, items.Length);
                                return;
                            }

                            if (dispatcher is not null)
                                await dispatcher.InvokeAsync(() => ShowFeedback($"正在并发下载素材：{displayName}…"));
                            existingPath = await TryDownloadByRefAsync(plugins, sourceRef, videoDir, task.Token);
                        }

                        if (string.IsNullOrWhiteSpace(existingPath) || !File.Exists(existingPath))
                        {
                            Interlocked.Add(ref failed, items.Length);
                            return;
                        }

                        resolved = (existingPath, SceneResourceType.Video);
                    }

                    if (string.IsNullOrWhiteSpace(resolved.Path) || !File.Exists(resolved.Path))
                    {
                        Interlocked.Add(ref failed, items.Length);
                        return;
                    }

                    foreach (var item in items)
                    {
                        var scene = _runtime.Library.GetScene(item.SceneId);
                        if (scene is not null && string.IsNullOrWhiteSpace(scene.ResourcePath))
                        {
                            _runtime.Library.UpdateScene(scene with { ResourcePath = resolved.Path, ResourceType = resolved.Type });
                        }

                        if (item.OffsetSeconds is { } offsetSec)
                        {
                            var key = isWallpaperCenterRef ? WallpaperOffsetKeys.For(resolved.Path) : sourceRef;
                            var bvId = isWallpaperCenterRef ? WallpaperOffsetKeys.BvIdOf(resolved.Path) : sourceRef;
                            _runtime.Library.SaveWallpaperOffset(new WallpaperOffset(
                                key, bvId, resolved.Path, offsetSec, DateTimeOffset.Now));
                        }
                    }

                    Interlocked.Add(ref succeeded, items.Length);
                    if (dispatcher is not null)
                    {
                        await dispatcher.InvokeAsync(() =>
                        {
                            Refresh();
                            _ = _runtime.RefreshAsync();
                        });
                    }
                }
                catch (OperationCanceledException) when (task.Token.IsCancellationRequested)
                {
                }
                catch (Exception ex)
                {
                    Interlocked.Add(ref failed, items.Length);
                    RadioLog.Warn($"[口令导入] 自动下载素材失败（{sourceRef} / {displayName}）", ex);
                }
                finally
                {
                    if (acquired) gate.Release();
                    var done = Interlocked.Increment(ref completedGroups);
                    if (!task.Token.IsCancellationRequested && !task.IsFinished)
                    {
                        var progress = (double)done / Math.Max(1, groups.Length);
                        if (dispatcher is not null)
                            await dispatcher.InvokeAsync(() => { if (!task.IsFinished) task.Progress = progress; });
                        else
                            task.Progress = progress;
                    }
                }
            }).ToArray();

            await Task.WhenAll(tasks);

            if (task.Token.IsCancellationRequested)
            {
                ShowFeedback($"已取消素材下载：已完成 {succeeded} 个，其余素材可稍后重试");
                _downloads.Finish(task, "已取消", cancelled: true);
                return;
            }

            if (noPluginCount > 0 && succeeded == 0 && failed == 0)
                ShowFeedback($"已导入场景，未安装视频源插件（跳过 {noPluginCount} 个视频场景），安装插件后可在详情页点「重装」补下");
            else if (noPluginCount > 0)
            {
                var summary = failed == 0
                    ? $"场景素材已就绪（成功 {succeeded} 个）"
                    : $"素材下载完成：成功 {succeeded} 个，失败 {failed} 个";
                ShowFeedback($"{summary}，未安装视频源插件跳过 {noPluginCount} 个");
            }
            else if (failed == 0 && succeeded > 0)
                ShowFeedback($"场景素材已就绪（共 {succeeded} 个）");
            else if (succeeded > 0 || failed > 0)
                ShowFeedback($"素材下载完成：成功 {succeeded} 个，失败 {failed} 个");

            _downloads.Finish(task, "完成");
        }
        catch (OperationCanceledException) when (task.Token.IsCancellationRequested)
        {
            ShowFeedback("已取消素材下载，其余素材可稍后重试");
            _downloads.Finish(task, "已取消", cancelled: true);
        }
        catch (Exception exception)
        {
            RadioLog.Warn("[口令导入] 自动下载素材任务异常", exception);
            _downloads.Finish(task, "失败", failed: true);
        }
    }

    /// <summary>当前是否已加载至少一个视频源插件（如哔哩哔哩视频源）。</summary>
    public bool HasVideoPanelPlugin => _host.Loaded.OfType<IVideoPanelPlugin>().Any();

    private static string? FindExistingVideoByRef(string videoDir, string sourceRef)
    {
        if (!Directory.Exists(videoDir)) return null;
        try
        {
            return Directory.EnumerateFiles(videoDir, $"{sourceRef}*")
                .FirstOrDefault(path =>
                {
                    var ext = Path.GetExtension(path);
                    return ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".mkv", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".webm", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".mov", StringComparison.OrdinalIgnoreCase);
                });
        }
        catch
        {
            return null;
        }
    }

    private static async Task<string?> TryDownloadByRefAsync(
        IVideoPanelPlugin[] plugins,
        string sourceRef,
        string targetDirectory,
        CancellationToken cancellationToken)
    {
        foreach (var plugin in plugins)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var results = await plugin.SearchAsync(sourceRef, cancellationToken);
                var matched = results.FirstOrDefault(v =>
                    string.Equals(v.Id, sourceRef, StringComparison.OrdinalIgnoreCase));
                if (matched is null) continue;

                var parts = await plugin.GetPartsAsync(matched, cancellationToken);
                if (parts.Count == 0) continue;

                var downloaded = await plugin.DownloadPartAsync(
                    matched, parts[0], targetDirectory, cancellationToken: cancellationToken);
                if (!string.IsNullOrWhiteSpace(downloaded.Path) && File.Exists(downloaded.Path))
                {
                    VideoQualityIndex.Record(downloaded.Path, downloaded.Quality);
                    return downloaded.Path;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                RadioLog.Warn($"[口令导入] 通过插件 {plugin.Name} 下载 {sourceRef} 失败", ex);
            }
        }
        return null;
    }

    private void ShowImportSummary(WorkPackImportResult result)
    {
        var parts = new List<string>();
        if (result.WorksAdded > 0) parts.Add($"新增 {result.WorksAdded} 部作品");
        if (result.WorksMerged > 0) parts.Add($"合并 {result.WorksMerged} 部");
        if (result.TracksAdded > 0) parts.Add($"新增 {result.TracksAdded} 首歌");
        if (result.ScenesAdded > 0) parts.Add($"新增 {result.ScenesAdded} 个场景");
        if (result.ScenesOverwritten > 0) parts.Add($"覆盖 {result.ScenesOverwritten} 个场景");
        if (result.AssetsExtracted > 0) parts.Add($"落盘 {result.AssetsExtracted} 个素材");

        if (parts.Count > 0)
            ShowFeedback($"导入完成：{string.Join("，", parts)}");
        else if (result.PendingDownloads is not { Count: > 0 })
            ShowFeedback("已是最新，无需重复导入");
    }

    [RelayCommand]
    private void CopySceneShareCode()
    {
        if (SelectedScene is null) return;

        if (!WorkPackService.IsSceneShareCodeSupported(_runtime.Library, SelectedScene.Id))
        {
            var export = ConfirmWindow.Show(
                Application.Current.MainWindow,
                "仅支持离线包分享",
                $"场景「{SelectedScene.Name}」使用的是本地素材，不是 B 站或壁纸中心来源，无法生成轻量分享口令。\n请改用离线完整包（.drpack）分享。",
                "导出离线包",
                "取消");
            if (export) _ = ExportSceneFullPackAsync();
            return;
        }

        try
        {
            var code = WorkPackService.ExportSceneShareCode(_runtime.Library, SelectedScene.Id);
            Clipboard.SetText(code);
            MainWindow.MarkSelfCopiedShareCode(code);
            ShowFeedback("已复制单场景分享口令");
        }
        catch (Exception ex)
        {
            RadioLog.Warn("复制单场景口令失败", ex);
            ShowFeedback($"生成口令失败：{FriendlyError.Format(ex)}");
        }
    }

    [RelayCommand]
    private async Task ExportSceneFullPackAsync()
    {
        if (SelectedScene is null) return;

        var sceneId = SelectedScene.Id;
        var initialName = $"{SelectedWork?.Work.Name ?? "scene"} · {SelectedScene.Name}";
        if (!TryPromptPackMeta("导出场景包", "场景包名称：", initialName, out var packName, out var author, out var version)) return;

        var safeName = SanitizeFileName(string.IsNullOrWhiteSpace(packName) ? initialName : packName);
        var dialog = new SaveFileDialog
        {
            Title = "导出单场景离线完整包（含本地壁纸素材）",
            Filter = "次元电台离线包 (*.drpack)|*.drpack",
            FileName = $"{safeName}{WorkPackService.FullExtension}"
        };

        if (dialog.ShowDialog() != true) return;

        try
        {
            ShowFeedback("正在打包单场景离线包…");
            var assetCount = await Task.Run(() => WorkPackService.ExportSceneFullPack(_runtime.Library, sceneId, dialog.FileName, author, version, packName));
            ShowFeedback($"已导出场景包（含 {assetCount} 个本地素材）");
        }
        catch (Exception ex)
        {
            RadioLog.Warn("导出单场景离线包失败", ex);
            ShowFeedback($"打包失败：{FriendlyError.Format(ex)}");
        }
    }

    private string ResolveWorkPackMeta(int? workId)
    {
        if (workId is null) return string.Empty;
        var pack = WorkPackService.ReadAllInstalledPacks()
            .FirstOrDefault(p => p.AddedWorkIds.Contains(workId.Value));
        if (pack is null) return string.Empty;

        var parts = new List<string>(3);
        var displayName = !string.IsNullOrWhiteSpace(pack.Name) ? pack.Name : pack.PackId;
        parts.Add($"来自作品包「{displayName}」");
        if (!string.IsNullOrWhiteSpace(pack.Author)) parts.Add(pack.Author);
        if (!string.IsNullOrWhiteSpace(pack.Version))
        {
            var ver = pack.Version.Trim();
            parts.Add(ver.StartsWith('v') || ver.StartsWith('V') ? ver : $"v{ver}");
        }
        return string.Join(" · ", parts);
    }

    private bool TryPromptPackMeta(string dialogTitle, string nameLabel, string initialName, out string name, out string author, out string version)
    {
        var initial = _runtime.Settings.PackAuthor;
        if (!ConfirmWindow.TryPromptPackageExportMeta(
            Application.Current.MainWindow,
            dialogTitle,
            nameLabel,
            initialName,
            initial,
            "1.0",
            null,
            out name,
            out author,
            out version,
            out _))
        {
            return false;
        }

        if (!string.Equals(author, initial, StringComparison.Ordinal))
        {
            var updated = _runtime.Settings.Clone();
            updated.PackAuthor = author;
            _runtime.UpdateSettings(updated);
        }

        return true;
    }

    [RelayCommand]
    private void CopyWorkShareCode()
    {
        if (SelectedWork is null) return;

        var nonOnline = WorkPackService.FindNonOnlineScenesForWork(_runtime.Library, SelectedWork.Work.Id);
        if (nonOnline.Count > 0)
        {
            var preview = string.Join("、", nonOnline.Take(5));
            var suffix = nonOnline.Count > 5 ? $" 等 {nonOnline.Count} 个场景" : string.Empty;
            var export = ConfirmWindow.Show(
                Application.Current.MainWindow,
                "仅支持离线包分享",
                $"作品中包含非在线素材（{preview}{suffix}），不是 B 站或壁纸中心来源，无法生成轻量分享口令。\n请改用离线完整包（.drpack）分享。",
                "导出离线包",
                "取消");
            if (export) _ = ExportFullPackAsync();
            return;
        }

        try
        {
            var code = WorkPackService.ExportWorkShareCode(_runtime.Library, SelectedWork.Work.Id);
            Clipboard.SetText(code);
            MainWindow.MarkSelfCopiedShareCode(code);
            ShowFeedback("已复制整部作品分享口令");
        }
        catch (Exception ex)
        {
            RadioLog.Warn("复制作品口令失败", ex);
            ShowFeedback($"生成口令失败：{FriendlyError.Format(ex)}");
        }
    }

    [RelayCommand]
    private async Task ExportFullPackAsync()
    {
        if (SelectedWork is null) return;

        var workId = SelectedWork.Work.Id;
        if (!TryPromptPackMeta("导出作品包", "作品包名称：", SelectedWork.Work.Name, out var packName, out var author, out var version)) return;

        var safeName = SanitizeFileName(string.IsNullOrWhiteSpace(packName) ? SelectedWork.Work.Name : packName);
        var dialog = new SaveFileDialog
        {
            Title = "导出整部作品离线完整包（含本地壁纸素材）",
            Filter = "次元电台离线包 (*.drpack)|*.drpack",
            FileName = $"{safeName}{WorkPackService.FullExtension}"
        };

        if (dialog.ShowDialog() != true) return;

        try
        {
            ShowFeedback("正在打包离线完整包…");
            var assetCount = await Task.Run(() => WorkPackService.ExportFullPack(_runtime.Library, workId, dialog.FileName, author, version, packName));
            ShowFeedback($"已导出作品包（含 {assetCount} 个本地素材）");
        }
        catch (Exception ex)
        {
            RadioLog.Warn("导出离线完整包失败", ex);
            ShowFeedback($"打包失败：{FriendlyError.Format(ex)}");
        }
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray()).Trim();
        return string.IsNullOrEmpty(cleaned) ? "work" : cleaned;
    }

    private static void ShowFeedback(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        Application.Current?.Dispatcher.InvokeAsync(() =>
            (Application.Current.MainWindow as MainWindow)?.ShowToast(message));
    }
}
