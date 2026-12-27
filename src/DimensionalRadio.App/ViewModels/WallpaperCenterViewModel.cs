using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DimensionalRadio.App.Views;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Netdisk;
using DimensionalRadio.Core.Models;
using DimensionalRadio.Core.Plugins;
using DimensionalRadio.Core.Storage;
using DimensionalRadio.Core.Wallpaper;

namespace DimensionalRadio.App.ViewModels;

/// <summary>自营壁纸仓库里的一条，键名跟仓库里的 JSON 一一对应。</summary>
public sealed class WallpaperEntry
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("title")] public string Title { get; set; } = string.Empty;
    [JsonPropertyName("description")] public string Description { get; set; } = string.Empty;
    [JsonPropertyName("author")] public string Author { get; set; } = string.Empty;
    [JsonPropertyName("date")] public string Date { get; set; } = string.Empty;
    [JsonPropertyName("cover")] public string Cover { get; set; } = string.Empty;
    [JsonPropertyName("preview")] public string Preview { get; set; } = string.Empty;

    /// <summary>直链、QQ闪传或 QQ邮箱分享链接；下之前再决定要不要走解析器。</summary>
    [JsonPropertyName("download")] public string Download { get; set; } = string.Empty;

    [JsonPropertyName("resolution")] public string Resolution { get; set; } = string.Empty;
    [JsonPropertyName("size")] public long SizeBytes { get; set; }

    /// <summary>视频文件 SHA-256；视频必填，下载完对不上就丢弃这次文件。</summary>
    [JsonPropertyName("sha256")] public string Sha256 { get; set; } = string.Empty;

    [JsonPropertyName("kind")] public string Kind { get; set; } = "video";
    [JsonPropertyName("exclusive")] public bool Exclusive { get; set; }
    [JsonPropertyName("aiGenerated")] public bool AiGenerated { get; set; }
    [JsonPropertyName("tags")] public List<string> Tags { get; set; } = [];
}

/// <summary>一张壁纸卡片。封面异步拉，拉不到就留空，不挡列表。</summary>
public sealed partial class WallpaperCard(WallpaperEntry entry) : ObservableObject
{
    public WallpaperEntry Entry { get; } = entry;

    public string Title => Entry.Title;
    public string Description => Entry.Description;
    public string Resolution => Entry.Resolution;
    public IReadOnlyList<string> Tags => Entry.Tags;

    public string AuthorLine => string.Join(" · ", new[] { Entry.Author, Entry.Date }
        .Where(part => !string.IsNullOrWhiteSpace(part)));

    public bool HasAuthorLine => !string.IsNullOrWhiteSpace(AuthorLine);
    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);
    public bool HasTags => Entry.Tags.Count > 0;

    /// <summary>是否为次元电台特供壁纸（支持 JSON 字段、标签或 .drvid 直链）。</summary>
    public bool IsExclusive =>
        Entry.Exclusive ||
        Entry.Tags.Any(t => string.Equals(t, "特供", StringComparison.OrdinalIgnoreCase)) ||
        Entry.Download.Contains(DrVidPackager.FileExtension, StringComparison.OrdinalIgnoreCase);

    /// <summary>是否为 AI 辅助生成壁纸（支持 JSON 字段或 AI 标签）。</summary>
    public bool IsAiGenerated =>
        Entry.AiGenerated ||
        Entry.Tags.Any(t => string.Equals(t, "AI", StringComparison.OrdinalIgnoreCase));

    public string SizeText => Entry.SizeBytes > 0 ? $"{Entry.SizeBytes / 1048576.0:0.#} MB" : string.Empty;

    public string KindText => Entry.Kind switch
    {
        "image" => "图片",
        "web" => "网页",
        _ => "视频"
    };

    [ObservableProperty] private ImageSource? _thumbnail;
    [ObservableProperty] private bool _isDownloading;
    [ObservableProperty] private bool _isDesktop;

    /// <summary>视口加载器用：离屏后递增，旧请求的结果按代号丢弃。</summary>
    internal int ThumbnailGeneration;
    internal bool ThumbnailLoading;
    internal bool ThumbnailAttempted;
    internal CancellationTokenSource? ThumbnailCts;

    private string? _localPath;

    /// <summary>下载落盘的位置，重新下载时直接覆盖这一份。</summary>
    public string? LocalPath
    {
        get => _localPath;
        set
        {
            _localPath = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasLocalFile));
            OnPropertyChanged(nameof(HasWallpaperSettings));
            OnPropertyChanged(nameof(CanOpenSettings));
            OnPropertyChanged(nameof(DownloadText));
        }
    }

    /// <summary>
    /// 是否已下载只认磁盘上的文件。索引和场景记录只是元信息，文件被用户删了就是没有。
    /// </summary>
    public bool HasLocalFile => !string.IsNullOrWhiteSpace(_localPath) && File.Exists(_localPath);

    /// <summary>已经下载到本地、并且项目里有可调属性的网页壁纸，在线卡片也能直接打开设置。</summary>
    public bool HasWallpaperSettings =>
        HasLocalFile &&
        string.Equals(Entry.Kind, "web", StringComparison.OrdinalIgnoreCase) &&
        WeWebProject.TryLoad(_localPath!)?.HasEditableProperties == true;

    public bool CanOpenSettings => HasWallpaperSettings && !IsDownloading;

    public bool IsBuiltIn { get; init; }

    public bool CanDownload => !IsBuiltIn && !IsDownloading && !string.IsNullOrWhiteSpace(Entry.Download);
    public bool CanSetDesktop => !IsDownloading;

    public string DownloadText => IsBuiltIn ? "内置" : IsDownloading ? "下载中" : HasLocalFile ? "重下" : "下载";
    public string DesktopText => IsDesktop ? "退出桌面" : "设为桌面";

    partial void OnIsDownloadingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanDownload));
        OnPropertyChanged(nameof(CanSetDesktop));
        OnPropertyChanged(nameof(CanOpenSettings));
        OnPropertyChanged(nameof(DownloadText));
    }

    partial void OnIsDesktopChanged(bool value) => OnPropertyChanged(nameof(DesktopText));
}

/// <summary>壁纸中心：在线仓库挑壁纸，本地地址看下载目录里已经落盘的视频和场景。</summary>
public sealed partial class WallpaperCenterViewModel : ObservableObject
{
    private const string FeedRepository = "DimensionalRadio/Dimensional-Radio-wallpaper";
    private const string FeedBranch = "main";
    private const string FeedPath = "wallpapers.json";

    private const string OnlineSection = "在线壁纸";
    private const string LocalSection = "本地壁纸";
    private const string AllTag = "全部";

    private static readonly HttpClient Http = CreateClient();
    private static readonly HttpClient DownloadHttp = CreateDownloadClient();
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private sealed record DownloadedWallpaperRecord(string Path, string? Sha256);

    private static string DownloadIndexPath => Path.Combine(AppPaths.Root, "wallpaper-downloads.json");

    private readonly RadioRuntime _runtime;
    private readonly DownloadCenter _downloads;
    private readonly PluginHost _plugins;
    private readonly QqShareClient _qq = new();
    private readonly List<WallpaperCard> _allWallpapers = [];
    private readonly List<VideoItemVm> _allLocalVideos = [];
    private readonly HashSet<WallpaperCard> _onlineActive = [];
    private readonly VideoMetadataViewportLoader _localMetadata;
    private readonly object _indexLock = new();
    private readonly Dictionary<string, DownloadedWallpaperRecord> _downloadIndex = LoadDownloadIndex();
    private readonly DispatcherTimer _reconcileTimer;
    private CancellationTokenSource _localCts = new();
    private FileSystemWatcher? _videoWatcher;
    private string? _watchedFolder;
    private Task _onlineLoadTask = Task.CompletedTask;
    private bool _onlineLoaded;

    public WallpaperCenterViewModel(RadioRuntime runtime, DownloadCenter downloads, PluginHost plugins)
    {
        _runtime = runtime;
        _downloads = downloads;
        _plugins = plugins;
        _localMetadata = new VideoMetadataViewportLoader(Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher);

        // 资源管理器里删、移、改名不会经过程序，盯住下载目录后延迟一拍再对账，避开连续事件和写了一半的文件。
        _reconcileTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(300)
        };
        _reconcileTimer.Tick += (_, _) => ReconcileFromDisk(refreshLocal: true);

        _runtime.SettingsChanged += OnSettingsChanged;
        EnsureVideoWatcher();
        _onlineLoadTask = LoadOnlineAsync();
    }

    /// <summary>窗口关闭时断开目录监听和设置订阅。</summary>
    public void Detach()
    {
        _runtime.SettingsChanged -= OnSettingsChanged;
        _reconcileTimer.Stop();
        _videoWatcher?.Dispose();
        _videoWatcher = null;
        _localCts.Cancel();
        ResetOnlineThumbnails();
        SetSelectedWallpaper(null);
        _localMetadata.Dispose();
    }

    public ObservableCollection<WallpaperCard> Wallpapers { get; } = [];
    public ObservableCollection<VideoItemVm> LocalVideos { get; } = [];
    public IReadOnlyList<string> Sections { get; } = [OnlineSection, LocalSection];
    public IReadOnlyList<string> TagFilters { get; } = [AllTag, "特供", "推荐", "网页", "4K"];

    [ObservableProperty] private string _selectedSection = OnlineSection;
    [ObservableProperty] private string _selectedTag = AllTag;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSearchQuery))]
    [NotifyPropertyChangedFor(nameof(EmptyText))]
    [NotifyPropertyChangedFor(nameof(LocalEmptyText))]
    private string _searchQuery = string.Empty;
    public bool HasSearchQuery => !string.IsNullOrWhiteSpace(SearchQuery);
    [RelayCommand] private void ClearSearch() => SearchQuery = string.Empty;
    [ObservableProperty] private string _statusText = string.Empty;
    [ObservableProperty] private string _localSummary = "下载目录为空";
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _isLocalLoading;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOnlineError))]
    private string _onlineErrorText = string.Empty;
    public bool HasOnlineError => !string.IsNullOrWhiteSpace(OnlineErrorText);

    /// <summary>右侧详情抽屉正在看的壁纸；null 时抽屉收起。</summary>
    [ObservableProperty] private WallpaperDetailVm? _selectedWallpaper;
    private bool _drawerOpen;

    public bool IsDrawerOpen => SelectedWallpaper is not null;

    partial void OnSelectedWallpaperChanged(WallpaperDetailVm? value)
    {
        var open = value is not null;
        if (open == _drawerOpen) return;
        _drawerOpen = open;
        OnPropertyChanged(nameof(IsDrawerOpen));
    }

    private void SetSelectedWallpaper(WallpaperDetailVm? detail)
    {
        if (ReferenceEquals(SelectedWallpaper, detail)) return;
        var previous = SelectedWallpaper;
        SelectedWallpaper = detail;
        previous?.Dispose();
    }

    public bool IsOnlineTab => SelectedSection == OnlineSection;
    public bool IsLocalTab => SelectedSection == LocalSection;
    public bool IsEmpty => Wallpapers.Count == 0 && !IsLoading;
    public bool IsLocalEmpty => LocalVideos.Count == 0 && !IsLocalLoading;
    public string EmptyText => _allWallpapers.Count == 0
        ? "暂无壁纸"
        : HasSearchQuery ? "没有找到匹配的壁纸" : "这个标签下暂无壁纸";
    public string LocalEmptyText => _allLocalVideos.Count == 0
        ? "下载目录里还没有壁纸"
        : HasSearchQuery ? "没有找到匹配的本地壁纸" : "下载目录里还没有壁纸";
    public string LocalFolder => _runtime.Settings.VideoDirectory;

    partial void OnSelectedSectionChanged(string value)
    {
        OnPropertyChanged(nameof(IsOnlineTab));
        OnPropertyChanged(nameof(IsLocalTab));
        StatusText = IsLocalTab ? LocalSummary : OnlineSummary;
        SetSelectedWallpaper(null);
        if (IsLocalTab) _ = RefreshLocalAsync();
    }

    partial void OnSelectedTagChanged(string value) => ApplyFilter();

    partial void OnSearchQueryChanged(string value)
    {
        ApplyFilter();
        ApplyLocalFilter();
    }

    partial void OnIsLoadingChanged(bool value)
    {
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(EmptyText));
    }

    partial void OnIsLocalLoadingChanged(bool value) => OnPropertyChanged(nameof(IsLocalEmpty));

    private string OnlineSummary => _allWallpapers.Count == 0 ? "仓库里还没有壁纸" : $"共 {_allWallpapers.Count} 张";

    /// <summary>清单走 GitHub 直链。镜像会缓存旧清单，作者、日期和新壁纸都容易被吞。</summary>
    private string FeedUrl
    {
        get
        {
            var url = PluginCatalog.BuildRawUrl(PluginMirror.GitHub, FeedRepository, FeedBranch, FeedPath);
            var separator = url.Contains('?') ? '&' : '?';
            return $"{url}{separator}v={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
        }
    }

    [RelayCommand]
    private Task RefreshAsync() => IsLocalTab ? RefreshLocalAsync() : StartOnlineLoadAsync();

    [RelayCommand]
    private void OpenWebSdkDocs()
    {
        var choice = WallpaperMakeChoiceWindow.Show(Application.Current?.MainWindow);
        if (choice == WallpaperMakeChoice.Web)
        {
            Shell.OpenUrl("https://github.com/DimensionalRadio/Dimensional-Radio-wallpaper/blob/main/web-sdk/README.md");
            return;
        }

        if (choice == WallpaperMakeChoice.Video)
            WallpaperMakeChoiceWindow.ShowVideoGuide(Application.Current?.MainWindow);
    }

    [RelayCommand]
    private void OpenSubmit()
    {
        var win = new WallpaperSubmitWindow { Owner = Application.Current?.MainWindow };
        win.ShowDialog();
    }

    /// <summary>选一个本地壁纸设成桌面；不在下载目录里的网页项目也会被本地页收进去。</summary>
    [RelayCommand]
    private async Task PickDefaultSceneAsync()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选桌面壁纸",
            Filter = WallpaperSource.BuildDialogFilter()
        };

        if (dialog.ShowDialog() != true) return;

        var selectedPath = dialog.FileName;
        if (selectedPath.EndsWith(WebWallpaperPackager.FileExtension, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var imported = PackageImportConfirm.PrepareUserWebPack(Application.Current?.MainWindow, selectedPath);
                if (imported is null) return;
                selectedPath = imported;
            }
            catch (Exception ex)
            {
                StatusText = $"导入 .drweb 失败：{ex.Message}";
                return;
            }
        }
        else if (DrVidPackager.IsDrVidFile(selectedPath))
        {
            try
            {
                var imported = PackageImportConfirm.PrepareUserDrVid(Application.Current?.MainWindow, selectedPath);
                if (imported is null) return;
                selectedPath = imported;
            }
            catch (Exception ex)
            {
                StatusText = $"导入 .drvid 失败：{ex.Message}";
                return;
            }
        }

        var (type, resolvedPath, projectTitle) = WallpaperSource.ResolveSelection(selectedPath);
        var title = string.IsNullOrWhiteSpace(projectTitle) ? Path.GetFileNameWithoutExtension(resolvedPath) : projectTitle;
        var error = await _runtime.SetDefaultSceneAsync(resolvedPath, type, title);
        var message = error ?? $"已把「{title}」设为桌面";
        if (IsLocalTab) await RefreshLocalAsync();
        StatusText = message;
        RefreshDesktopFlags();
    }

    /// <summary>把本地网页壁纸（含 project.json）导出为加密认证的 .drweb 包。</summary>
    [RelayCommand]
    private void ExportLocalWeb(VideoItemVm? item)
    {
        if (item is not { CanExportDrweb: true }) return;

        var owner = Application.Current.MainWindow;
        var initialAuthor = !string.IsNullOrWhiteSpace(item.WebAuthor) ? item.WebAuthor : _runtime.Settings.PackAuthor;
        var initialVersion = !string.IsNullOrWhiteSpace(item.WebVersion) ? item.WebVersion : "1.0";
        if (!ConfirmWindow.TryPromptPackageExportMeta(
            owner,
            "导出网页壁纸包",
            "壁纸名称：",
            item.FileName,
            initialAuthor,
            initialVersion,
            null,
            out var name,
            out var author,
            out var version,
            out _))
        {
            return;
        }

        if (!string.Equals(author, _runtime.Settings.PackAuthor, StringComparison.Ordinal))
        {
            var updated = _runtime.Settings.Clone();
            updated.PackAuthor = author;
            _runtime.UpdateSettings(updated);
        }

        var safeName = AppPaths.SanitizeName(string.IsNullOrWhiteSpace(name) ? item.FileName : name, "web-wallpaper");
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "导出网页壁纸包",
            Filter = $"次元电台网页壁纸包 (*{WebWallpaperPackager.FileExtension})|*{WebWallpaperPackager.FileExtension}",
            DefaultExt = WebWallpaperPackager.FileExtension,
            FileName = $"{safeName}{WebWallpaperPackager.FileExtension}"
        };
        if (dialog.ShowDialog(owner) != true) return;

        try
        {
            var count = WebWallpaperPackager.Export(item.FullPath, dialog.FileName, name, author, version);
            StatusText = $"已导出网页壁纸包「{safeName}.drweb」（共 {count} 个文件）";
        }
        catch (Exception ex)
        {
            StatusText = $"导出 .drweb 失败：{ex.Message}";
        }
    }

    private async Task LoadOnlineAsync()
    {
        if (IsLoading) return;

        IsLoading = true;
        OnlineErrorText = string.Empty;
        StatusText = "正在拉取…";
        OnPropertyChanged(nameof(IsEmpty));

        try
        {
            var mirrors = new[] { _runtime.Settings.PluginMirror, PluginMirror.JsDelivr, PluginMirror.GhProxy, PluginMirror.GitHub }
                .Distinct()
                .ToArray();

            string? json = null;
            Exception? lastError = null;
            foreach (var mirror in mirrors)
            {
                var url = PluginCatalog.BuildRawUrl(mirror, FeedRepository, FeedBranch, FeedPath);
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, url);
                    request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
                    using var response = await Http.SendAsync(request);
                    response.EnsureSuccessStatusCode();
                    json = await response.Content.ReadAsStringAsync();
                    break;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    RadioLog.Warn($"壁纸仓库线路 {mirror} 拉取失败，尝试下一线路：{url}", ex);
                }
            }

            if (json is null)
                throw lastError ?? new HttpRequestException("所有壁纸仓库线路均不可用");

            var document = JsonSerializer.Deserialize<WallpaperFeedDocument>(json, JsonOptions);
            var items = document?.Items ?? [];
            _onlineLoaded = true;

            var activeDownloads = _allWallpapers
                .Where(card => card.IsDownloading)
                .ToDictionary(card => IndexKey(card.Entry), StringComparer.OrdinalIgnoreCase);

            ResetOnlineThumbnails();
            SetSelectedWallpaper(null);
            _allWallpapers.Clear();
            var officialCard = CreateBuiltInOfficialWebCard();
            if (officialCard is not null && !items.Any(item => string.Equals(item.Id, officialCard.Entry.Id, StringComparison.OrdinalIgnoreCase)))
                _allWallpapers.Add(officialCard);

            foreach (var item in items)
            {
                item.Tags ??= [];
                var key = IndexKey(item);
                if (!string.IsNullOrEmpty(key) && activeDownloads.TryGetValue(key, out var downloadingCard))
                {
                    _allWallpapers.Add(downloadingCard);
                    continue;
                }

                _allWallpapers.Add(new WallpaperCard(item));
            }

            RestoreDownloadedStates();
            ApplyFilter();
            RefreshDesktopFlags();
            StatusText = OnlineSummary;
            OnPropertyChanged(nameof(EmptyText));
        }
        catch (Exception exception)
        {
            RadioLog.Warn($"拉取壁纸仓库失败：{FeedUrl}", exception);
            if (_allWallpapers.Count == 0 && CreateBuiltInOfficialWebCard() is { } fallbackCard)
            {
                _allWallpapers.Add(fallbackCard);
                ApplyFilter();
                RefreshDesktopFlags();
            }
            StatusText = exception switch
            {
                TaskCanceledException => "连接超时",
                HttpRequestException => "连不上仓库",
                JsonException => "仓库 JSON 格式不对",
                _ => exception.Message
            };
            OnlineErrorText = $"在线壁纸仓库加载失败：{StatusText}（可检查网络或切换仓库线路后重试）";
        }
        finally
        {
            IsLoading = false;
            OnPropertyChanged(nameof(IsEmpty));
        }
    }

    private Task StartOnlineLoadAsync()
    {
        if (IsLoading) return _onlineLoadTask;
        _onlineLoadTask = LoadOnlineAsync();
        return _onlineLoadTask;
    }

    /// <summary>在线清单有没有拉成功过；没成功时选壁纸弹窗只能列本地壁纸。</summary>
    public bool OnlineLoaded => _onlineLoaded;

    /// <summary>选壁纸弹窗用：确保在线清单拉到过，返回当前在线卡片（含内置官方卡）。</summary>
    public async Task<IReadOnlyList<WallpaperCard>> GetOnlineCardsAsync()
    {
        await _onlineLoadTask;
        if (!_onlineLoaded && !IsLoading) await StartOnlineLoadAsync();
        return [.. _allWallpapers];
    }

    /// <summary>按壁纸中心 ID 确保素材已就绪（本地已有或内置直接复用，未下载则自动拉取并物化）。</summary>
    public async Task<(string Path, SceneResourceType Type)?> EnsureWallpaperByIdAsync(
        string wallpaperId,
        CancellationToken cancel = default)
    {
        if (string.IsNullOrWhiteSpace(wallpaperId)) return null;

        var cards = await GetOnlineCardsAsync();
        var card = cards.FirstOrDefault(c =>
            string.Equals(c.Entry.Id, wallpaperId.Trim(), StringComparison.OrdinalIgnoreCase));
        if (card is null) return null;

        var path = card.HasLocalFile
            ? card.LocalPath
            : await DownloadCardAsync(card, cancel: cancel);
        if (string.IsNullOrWhiteSpace(path)) return null;

        var (type, resolvedPath, _) = WallpaperSource.ResolveSelection(path);
        return string.IsNullOrWhiteSpace(resolvedPath) ? null : (resolvedPath, type);
    }

    private static WallpaperCard? CreateBuiltInOfficialWebCard()
    {
        var sampleDir = Path.Combine(AppContext.BaseDirectory, "Assets", "samples", "album-stage");
        var sampleProject = Path.Combine(sampleDir, "project.json");
        if (!File.Exists(sampleProject)) return null;

        var (_, resolvedPath, _) = WallpaperSource.ResolveSelection(sampleProject);
        var project = WeWebProject.TryLoad(sampleProject);
        var previewPath = Path.Combine(sampleDir, "preview.png");
        var versionText = project is not null && !string.IsNullOrWhiteSpace(project.Version)
            ? $"v{project.Version}"
            : string.Empty;
        var dateLine = string.Join(" · ", new[] { versionText, project?.Date ?? string.Empty }
            .Where(part => !string.IsNullOrWhiteSpace(part)));
        var card = new WallpaperCard(new WallpaperEntry
        {
            Id = "official-album-stage",
            Title = !string.IsNullOrWhiteSpace(project?.Title) ? project.Title : "次元电台 · 专辑律动台",
            Description = !string.IsNullOrWhiteSpace(project?.Description)
                ? project.Description
                : "官方网页引擎示例：专辑封面取色流光背景、旋转黑胶唱片卡片、实时音频频谱、桌面时钟、悬浮设置面板与外设灯效联动。",
            Author = !string.IsNullOrWhiteSpace(project?.Author) ? project.Author : "次元电台官方",
            Date = !string.IsNullOrWhiteSpace(dateLine) ? dateLine : "内置示例",
            Cover = File.Exists(previewPath) ? previewPath : string.Empty,
            Download = string.Empty,
            Resolution = "自适应",
            Kind = "web",
            Tags = ["推荐", "网页"]
        })
        {
            IsBuiltIn = true,
            LocalPath = resolvedPath
        };
        return card;
    }

    /// <summary>标签与搜索词只做筛选，不改仓库里的原始顺序；4K 没打标签时按分辨率兜底。</summary>
    private void ApplyFilter()
    {
        ResetOnlineThumbnails();
        Wallpapers.Clear();
        var terms = SplitSearchTerms(SearchQuery);
        foreach (var card in _allWallpapers.Where(card => MatchesTag(card.Entry, SelectedTag) && MatchesSearch(card.Entry, terms)))
            Wallpapers.Add(card);

        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(EmptyText));
        if (SelectedWallpaper is { IsOnline: true, Online: { } selected } && !Wallpapers.Contains(selected))
            SetSelectedWallpaper(null);
    }

    private void ApplyLocalFilter()
    {
        LocalVideos.Clear();
        var terms = SplitSearchTerms(SearchQuery);
        foreach (var item in _allLocalVideos.Where(item => MatchesLocalSearch(item, terms)))
            LocalVideos.Add(item);

        _localMetadata.Reset();
        OnPropertyChanged(nameof(IsLocalEmpty));
        OnPropertyChanged(nameof(LocalEmptyText));
        if (SelectedWallpaper is { IsLocal: true, Local: { } selected } && !LocalVideos.Contains(selected))
            SetSelectedWallpaper(null);
    }

    private static string[] SplitSearchTerms(string? query) =>
        string.IsNullOrWhiteSpace(query)
            ? []
            : query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static bool MatchesSearch(WallpaperEntry entry, string[] terms)
    {
        if (terms.Length == 0) return true;
        foreach (var term in terms)
        {
            var hit = entry.Title.Contains(term, StringComparison.OrdinalIgnoreCase)
                || entry.Author.Contains(term, StringComparison.OrdinalIgnoreCase)
                || entry.Description.Contains(term, StringComparison.OrdinalIgnoreCase)
                || entry.Resolution.Contains(term, StringComparison.OrdinalIgnoreCase)
                || (string.Equals(term, "特供", StringComparison.OrdinalIgnoreCase) &&
                    (entry.Exclusive || entry.Download.Contains(DrVidPackager.FileExtension, StringComparison.OrdinalIgnoreCase)))
                || (string.Equals(term, "AI", StringComparison.OrdinalIgnoreCase) && entry.AiGenerated)
                || entry.Tags.Any(t => t.Contains(term, StringComparison.OrdinalIgnoreCase));
            if (!hit) return false;
        }
        return true;
    }

    private static bool MatchesLocalSearch(VideoItemVm item, string[] terms)
    {
        if (terms.Length == 0) return true;
        foreach (var term in terms)
        {
            var hit = item.FileName.Contains(term, StringComparison.OrdinalIgnoreCase)
                || item.BindingText.Contains(term, StringComparison.OrdinalIgnoreCase)
                || item.WebAuthor.Contains(term, StringComparison.OrdinalIgnoreCase)
                || item.WebDescription.Contains(term, StringComparison.OrdinalIgnoreCase)
                || item.FullPath.Contains(term, StringComparison.OrdinalIgnoreCase);
            if (!hit) return false;
        }
        return true;
    }

    /// <summary>壁纸中心视图回调：只加载并保留当前在线列表视口附近的封面。</summary>
    public void UpdateOnlineVisibleRange(int first, int last)
    {
        if (first < 0) first = 0;
        if (last >= Wallpapers.Count) last = Wallpapers.Count - 1;
        if (first > last)
        {
            first = 0;
            last = -1;
        }

        var next = new HashSet<WallpaperCard>();
        for (var i = first; i <= last; i++) next.Add(Wallpapers[i]);

        foreach (var card in _onlineActive)
        {
            if (!next.Contains(card)) ReleaseThumbnail(card);
        }

        _onlineActive.Clear();
        foreach (var card in next)
        {
            _onlineActive.Add(card);
            if (card.Thumbnail is null && !card.ThumbnailLoading && !card.ThumbnailAttempted)
                StartThumbnailLoad(card);
        }
    }

    /// <summary>壁纸中心视图回调：本地视频缩略图同样按视口加载、离屏释放。</summary>
    public void UpdateLocalVisibleRange(int first, int last) =>
        _localMetadata.UpdateVisibleRange(LocalVideos, first, last);

    /// <summary>主窗口收进托盘时释放全部在线与本地壁纸卡片缩略图缓存。</summary>
    public void ReleaseIdleThumbnails()
    {
        UpdateOnlineVisibleRange(0, -1);
        UpdateLocalVisibleRange(0, -1);
    }

    private static bool MatchesTag(WallpaperEntry entry, string tag)
    {
        if (tag == AllTag) return true;
        if (entry.Tags.Any(value => string.Equals(value, tag, StringComparison.OrdinalIgnoreCase))) return true;

        if (tag == "特供")
            return entry.Exclusive || entry.Download.Contains(DrVidPackager.FileExtension, StringComparison.OrdinalIgnoreCase);

        return tag == "4K" &&
               (entry.Resolution.Contains("2160", StringComparison.OrdinalIgnoreCase) ||
                entry.Resolution.Contains("4K", StringComparison.OrdinalIgnoreCase));
    }

    [RelayCommand]
    private async Task RefreshLocalAsync()
    {
        if (IsLocalLoading) return;

        _localCts.Cancel();
        _localCts.Dispose();
        _localCts = new CancellationTokenSource();
        var token = _localCts.Token;
        EnsureVideoWatcher();

        OnPropertyChanged(nameof(LocalFolder));
        IsLocalLoading = true;
        StatusText = "正在扫描下载目录…";
        OnPropertyChanged(nameof(IsLocalEmpty));

        try
        {
            // 用户可能在资源管理器里直接删了视频：先按真实文件对账，再列本地壁纸。
            await _runtime.ReconcileVideoMemoriesAsync();
            if (token.IsCancellationRequested) return;

            var list = await Task.Run(() => VideoDirectoryScanner.Scan(_runtime, includeWeb: true), token);
            if (token.IsCancellationRequested) return;

            var selectedLocalPath = SelectedWallpaper?.Local?.FullPath;
            _allLocalVideos.Clear();
            _allLocalVideos.AddRange(list);
            ApplyLocalFilter();
            RestoreDownloadedStates();
            RefreshDesktopFlags();

            if (selectedLocalPath is not null)
            {
                var match = LocalVideos.FirstOrDefault(item =>
                    string.Equals(item.FullPath, selectedLocalPath, StringComparison.OrdinalIgnoreCase));
                if (match is not null)
                {
                    if (!ReferenceEquals(SelectedWallpaper?.Local, match))
                        SetSelectedWallpaper(new WallpaperDetailVm(match));
                }
                else if (SelectedWallpaper?.IsLocal == true)
                {
                    SetSelectedWallpaper(null);
                }
            }

            var videoCount = list.Count(item => !item.IsWeb);
            var webCount = list.Count(item => item.IsWeb);
            LocalSummary = list.Count == 0
                ? "下载目录里还没有壁纸"
                : webCount == 0
                    ? $"共 {videoCount} 个视频 · 总占用 {FormatBytes(list.Sum(item => item.Bytes))}"
                    : videoCount == 0
                        ? $"共 {webCount} 个网页壁纸"
                        : $"共 {list.Count} 个壁纸 · 视频 {videoCount} · 网页 {webCount}";
            StatusText = LocalSummary;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            RadioLog.Warn($"扫描壁纸本地目录失败：{LocalFolder}", exception);
            LocalSummary = "扫描下载目录失败";
            StatusText = exception.Message;
        }
        finally
        {
            IsLocalLoading = false;
            OnPropertyChanged(nameof(IsLocalEmpty));
        }
    }

    private void OnSettingsChanged(object? sender, RadioSettings settings)
    {
        Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
        {
            var folderChanged = EnsureVideoWatcher();
            if (folderChanged) ReconcileFromDisk(refreshLocal: true);
            else
            {
                RefreshDesktopFlags();
                if (IsLocalTab) _ = RefreshLocalAsync();
            }
        }));
    }

    /// <summary>下载目录或默认场景变了：重新认领文件，并把「下载 / 重下」按真实文件重算。</summary>
    private void ReconcileFromDisk(bool refreshLocal)
    {
        _reconcileTimer.Stop();
        _ = _runtime.ReconcileVideoMemoriesAsync();
        RestoreDownloadedStates();
        RefreshDesktopFlags();
        if (refreshLocal && IsLocalTab) _ = RefreshLocalAsync();
    }

    /// <summary>盯住下载目录。目录不存在或换了位置就重建监听，返回是否发生了切换。</summary>
    private bool EnsureVideoWatcher()
    {
        var folder = _runtime.Settings.VideoDirectory;
        if (_videoWatcher is not null && string.Equals(_watchedFolder, folder, StringComparison.OrdinalIgnoreCase))
            return false;

        _videoWatcher?.Dispose();
        _videoWatcher = null;
        _watchedFolder = folder;

        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return true;

        FileSystemWatcher? watcher = null;
        try
        {
            watcher = new FileSystemWatcher(folder)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName,
                InternalBufferSize = 32 * 1024
            };
            watcher.Created += OnVideoDirectoryChanged;
            watcher.Deleted += OnVideoDirectoryChanged;
            watcher.Renamed += OnVideoDirectoryRenamed;
            watcher.EnableRaisingEvents = true;
            _videoWatcher = watcher;
        }
        catch (Exception exception)
        {
            watcher?.Dispose();
            RadioLog.Warn($"监听壁纸目录失败：{folder}", exception);
        }

        return true;
    }

    private void OnVideoDirectoryChanged(object sender, FileSystemEventArgs e)
    {
        if (IsTemporaryPart(e.Name)) return;
        ScheduleReconcile();
    }

    private void OnVideoDirectoryRenamed(object sender, RenamedEventArgs e)
    {
        if (IsTemporaryPart(e.Name) && IsTemporaryPart(e.OldName)) return;
        ScheduleReconcile();
    }

    private static bool IsTemporaryPart(string? name) =>
        name is not null && name.EndsWith(".part", StringComparison.OrdinalIgnoreCase);

    private void ScheduleReconcile()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted) return;

        dispatcher.BeginInvoke(new Action(() =>
        {
            if (dispatcher.HasShutdownStarted) return;
            _reconcileTimer.Stop();
            _reconcileTimer.Start();
        }));
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double size = bytes;
        var unit = 0;
        while (size >= 1024 && unit < units.Length - 1)
        {
            size /= 1024;
            unit++;
        }

        return $"{size:0.#} {units[unit]}";
    }

    [RelayCommand]
    private void OpenOnlineDrawer(WallpaperCard? card)
    {
        if (card is not null) SetSelectedWallpaper(new WallpaperDetailVm(card));
    }

    [RelayCommand]
    private void OpenLocalDrawer(VideoItemVm? item)
    {
        if (item is not null) SetSelectedWallpaper(new WallpaperDetailVm(item));
    }

    [RelayCommand]
    private void CloseDrawer() => SetSelectedWallpaper(null);

    [RelayCommand]
    private async Task PreviewSelectedAsync()
    {
        var detail = SelectedWallpaper;
        if (detail?.Online is { } card) await OpenPreviewAsync(card);
        else if (detail?.Local is { } item) OpenLocalPreview(item);
    }

    [RelayCommand]
    private async Task SetSelectedDesktopAsync()
    {
        var detail = SelectedWallpaper;
        if (detail?.Online is { } card) await SetAsDesktopAsync(card);
        else if (detail?.Local is { } item) await SetLocalAsDesktopAsync(item);
    }

    [RelayCommand]
    private async Task DownloadSelectedAsync()
    {
        if (SelectedWallpaper?.Online is { } card) await DownloadAsync(card);
    }

    [RelayCommand]
    private void OpenSelectedSettings()
    {
        if (SelectedWallpaper?.Local is { } item) OpenLocalWallpaperSettings(item);
        else if (SelectedWallpaper?.Online is { } card) OpenOnlineWallpaperSettings(card);
    }

    [RelayCommand]
    private void RevealSelected()
    {
        var path = SelectedWallpaper?.RevealPath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            StatusText = "文件不存在";
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception exception)
        {
            StatusText = exception.Message;
        }
    }

    /// <summary>点封面看动态壁纸。视频优先播正片，QQ 分享先换直链。</summary>
    [RelayCommand]
    private async Task OpenPreviewAsync(WallpaperCard? card)
    {
        if (card is null) return;
        await PreviewCardAsync(card, Application.Current?.MainWindow);
    }

    /// <summary>供在线场景预览窗与壁纸中心共用的预览入口：统一走 PreviewLauncher，QQ 闪传与在线 .drweb 秒弹窗异步加载。</summary>
    public Task PreviewCardAsync(WallpaperCard card, Window? owner = null)
    {
        var ownerWindow = owner ?? Application.Current?.MainWindow;
        var entry = card.Entry;
        var isWeb = string.Equals(entry.Kind, "web", StringComparison.OrdinalIgnoreCase);
        var isVideo = !string.Equals(entry.Kind, "image", StringComparison.OrdinalIgnoreCase) && !isWeb;

        if (isWeb)
        {
            if (card.HasLocalFile && !string.IsNullOrWhiteSpace(card.LocalPath))
            {
                PreviewLauncher.ShowLocal(ownerWindow, _runtime, card.LocalPath, SceneResourceType.Web,
                    title: card.Title, onError: msg => StatusText = msg);
                return Task.CompletedTask;
            }

            if (string.IsNullOrWhiteSpace(entry.Download))
            {
                StatusText = "暂无可预览的网页壁纸文件";
                return Task.CompletedTask;
            }

            if (card.IsExclusive && !PackageImportConfirm.EnsureExclusiveWallpaperTermsAccepted(ownerWindow))
                return Task.CompletedTask;

            new WebPreviewWindow(async ct =>
            {
                var source = await ResolveSourceAsync(entry, ct);
                var tempRoot = Path.Combine(Path.GetTempPath(), $"drweb-preview-{Guid.NewGuid():N}");
                Directory.CreateDirectory(tempRoot);
                try
                {
                    var tempDrweb = Path.Combine(tempRoot, "preview.drweb");
                    using var req = new HttpRequestMessage(HttpMethod.Get, source.Url);
                    if (!string.IsNullOrWhiteSpace(source.Cookie))
                        req.Headers.TryAddWithoutValidation("Cookie", source.Cookie);
                    using var resp = await DownloadHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                    resp.EnsureSuccessStatusCode();
                    await using (var remote = await resp.Content.ReadAsStreamAsync(ct))
                    await using (var local = File.Create(tempDrweb))
                    {
                        await remote.CopyToAsync(local, ct);
                    }

                    var projectPath = await Task.Run(() =>
                        WebWallpaperPackager.ExtractForPreview(tempDrweb, Path.Combine(tempRoot, "site")), ct);
                    return (projectPath, tempRoot);
                }
                catch
                {
                    if (Directory.Exists(tempRoot))
                        try { Directory.Delete(tempRoot, recursive: true); } catch { }
                    throw;
                }
            }, _runtime, card.Title)
            { Owner = ownerWindow }.Show();
            return Task.CompletedTask;
        }

        if (card.HasLocalFile && !string.IsNullOrWhiteSpace(card.LocalPath) && isVideo)
        {
            PreviewLauncher.ShowLocal(ownerWindow, _runtime, card.LocalPath, SceneResourceType.Video,
                title: card.Title, loop: true, onError: msg => StatusText = msg);
            return Task.CompletedTask;
        }

        var url = !string.IsNullOrWhiteSpace(entry.Preview)
            ? entry.Preview
            : isVideo &&
              !string.IsNullOrWhiteSpace(entry.Download) &&
              !entry.Download.Contains(DrVidPackager.FileExtension, StringComparison.OrdinalIgnoreCase)
                ? entry.Download
                : entry.Cover;

        if (string.IsNullOrWhiteSpace(url)) return Task.CompletedTask;

        if (QqShareClient.IsSupported(url))
        {
            PreviewLauncher.ShowStream(
                ownerWindow,
                _runtime,
                card.Title,
                async ct =>
                {
                    var file = await _qq.ParseAsync(url, ct);
                    return (file.Url, file.Cookie);
                },
                loop: true,
                onError: msg => StatusText = msg);
            return Task.CompletedTask;
        }

        PreviewLauncher.ShowDirectUrl(
            ownerWindow, _runtime, url, card.Title, loop: true, onError: msg => StatusText = msg);
        return Task.CompletedTask;
    }

    /// <summary>本地壁纸预览统一交给 PreviewLauncher。</summary>
    [RelayCommand]
    private void OpenLocalPreview(VideoItemVm? item)
    {
        if (item is null || item.IsBusy) return;
        PreviewLauncher.ShowLocal(
            Application.Current?.MainWindow,
            _runtime,
            item.FullPath,
            item.ResourceType,
            title: item.FileName,
            qualityLabel: item.Resolution,
            loop: true,
            onError: msg => StatusText = msg);
    }

    /// <summary>直接打开这张本地壁纸的属性面板，省得先切桌面再去场景库找入口。</summary>
    [RelayCommand]
    private void OpenLocalWallpaperSettings(VideoItemVm? item)
    {
        if (item is null || !item.IsWeb) return;
        if (!File.Exists(item.FullPath))
        {
            StatusText = "文件不存在";
            return;
        }
        if (_runtime.TryLoadWeProject(item.FullPath)?.HasEditableProperties != true)
        {
            StatusText = "这个壁纸没有可调设置";
            return;
        }

        WallpaperPropertiesWindow.Show(Application.Current?.MainWindow, _runtime, item.FullPath);
    }

    /// <summary>在线页里已经下载的网页壁纸，直接打开本地那份的属性面板。</summary>
    [RelayCommand]
    private void OpenOnlineWallpaperSettings(WallpaperCard? card)
    {
        if (card is null || !card.HasLocalFile) return;
        if (!card.HasWallpaperSettings)
        {
            StatusText = "这个壁纸没有可调设置";
            return;
        }

        WallpaperPropertiesWindow.Show(Application.Current?.MainWindow, _runtime, card.LocalPath!);
    }

    /// <summary>在线卡片直接设成默认场景，没下过就先下；已是当前桌面则退出。</summary>
    [RelayCommand]
    private async Task SetAsDesktopAsync(WallpaperCard? card)
    {
        if (card is null || card.IsDownloading) return;

        if (card.IsDesktop)
        {
            var err = await _runtime.ClearDefaultSceneAsync();
            StatusText = err ?? "已退出当前桌面壁纸";
            RefreshDesktopFlags();
            return;
        }

        if (card.IsExclusive && !PackageImportConfirm.EnsureExclusiveWallpaperTermsAccepted(Application.Current?.MainWindow))
            return;

        if (!card.HasLocalFile)
            await DownloadAsync(card);

        var localPath = MaterializeDownloadedWeb(card.Entry, card.LocalPath);
        if (!string.IsNullOrWhiteSpace(localPath))
            card.LocalPath = localPath;
        if (!card.HasLocalFile || string.IsNullOrWhiteSpace(localPath))
        {
            if (string.IsNullOrWhiteSpace(StatusText)) StatusText = "先下载完再设桌面";
            return;
        }

        var type = card.Entry.Kind switch
        {
            "image" => SceneResourceType.Image,
            "web" => SceneResourceType.Web,
            _ => SceneResourceType.Video
        };

        var error = await _runtime.SetDefaultSceneAsync(localPath, type, card.Title);
        StatusText = error ?? $"已把「{card.Title}」设为桌面";
        RefreshDesktopFlags();
    }

    /// <summary>本地视频直接设默认场景，标题优先用绑定场景名；已是当前桌面则退出。</summary>
    [RelayCommand]
    private async Task SetLocalAsDesktopAsync(VideoItemVm? item)
    {
        if (item is null || item.IsBusy) return;

        if (item.IsDesktop)
        {
            var err = await _runtime.ClearDefaultSceneAsync();
            StatusText = err ?? "已退出当前桌面壁纸";
            RefreshDesktopFlags();
            return;
        }

        if (item.IsExclusive && !PackageImportConfirm.EnsureExclusiveWallpaperTermsAccepted(Application.Current?.MainWindow))
            return;

        if (!File.Exists(item.FullPath))
        {
            StatusText = "文件不存在";
            return;
        }

        var (type, resolvedPath, projectTitle) = WallpaperSource.ResolveSelection(item.FullPath);
        var title = item.BoundScenes.FirstOrDefault()
                    ?? (string.IsNullOrWhiteSpace(projectTitle) ? Path.GetFileNameWithoutExtension(resolvedPath) : projectTitle);
        var error = await _runtime.SetDefaultSceneAsync(resolvedPath, type, title);
        StatusText = error ?? $"已把「{title}」设为桌面";
        RefreshDesktopFlags();
    }

    public string? CurrentPlayingTitle =>
        _runtime.State.TrackId is not null && !string.IsNullOrWhiteSpace(_runtime.State.Playback.Title)
            ? _runtime.State.Playback.Title
            : null;

    public IReadOnlyList<Scene> GetAvailableScenes() => _runtime.Library.GetScenes();

    /// <summary>把本地视频快速绑定到当前正在播放的歌曲。</summary>
    public async Task BindLocalToCurrentTrackAsync(VideoItemVm item)
    {
        if (!File.Exists(item.FullPath))
        {
            StatusText = "文件不存在";
            return;
        }

        try
        {
            var (type, resolvedPath, _) = WallpaperSource.ResolveSelection(item.FullPath);
            var workName = await _runtime.AssignWallpaperToCurrentTrackAsync(resolvedPath, type);
            StatusText = $"已绑定到「{workName}」";
            await RefreshLocalAsync();
        }
        catch (Exception exception)
        {
            StatusText = exception.Message;
        }
    }

    /// <summary>把本地视频绑定到场景库中的指定场景。</summary>
    public async Task BindLocalToSceneAsync(VideoItemVm item, Scene scene)
    {
        if (!File.Exists(item.FullPath))
        {
            StatusText = "文件不存在";
            return;
        }

        var (type, resolvedPath, _) = WallpaperSource.ResolveSelection(item.FullPath);
        _runtime.Library.UpdateScene(scene with { ResourcePath = resolvedPath, ResourceType = type });
        StatusText = $"已绑定到「{scene.WorkName} · {scene.Name}」";
        await RefreshLocalAsync();
    }

    [RelayCommand]
    private async Task ImportWeWallpapersAsync()
    {
        var window = new WallpaperEngineImportWindow(_runtime, _runtime.Settings.VideoDirectory)
        {
            Owner = Application.Current?.MainWindow
        };
        var accepted = window.ShowDialog() == true;
        if (!accepted && !window.HasChanges) return;

        await RefreshLocalAsync();
        var parts = new List<string>(2);
        if (window.ImportedCount > 0) parts.Add($"已导入 {window.ImportedCount} 个 Wallpaper Engine 壁纸");
        if (window.FailedCount > 0) parts.Add($"{window.FailedCount} 个失败");
        StatusText = parts.Count > 0 ? string.Join("，", parts) : "已更新本地壁纸";
    }

    [RelayCommand]
    private async Task OpenVideoManagerAsync()
    {
        var window = new VideoManagerWindow(_runtime, _plugins)
        {
            Owner = Application.Current?.MainWindow
        };
        window.ShowDialog();
        if (window.HasChanges) await RefreshLocalAsync();
    }

    [RelayCommand]
    private void OpenLocalFolder()
    {
        try
        {
            Directory.CreateDirectory(LocalFolder);
            EnsureVideoWatcher();
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(LocalFolder) { UseShellExecute = true });
        }
        catch (Exception exception)
        {
            StatusText = exception.Message;
        }
    }

    /// <summary>把“当前桌面”标记同步到在线卡片和本地列表。</summary>
    private void RefreshDesktopFlags()
    {
        var path = _runtime.Settings.DefaultScenePath;
        foreach (var card in _allWallpapers)
            card.IsDesktop = card.HasLocalFile &&
                             string.Equals(card.LocalPath, path, StringComparison.OrdinalIgnoreCase);

        foreach (var item in LocalVideos)
            item.IsDesktop = SameWallpaperPath(item.FullPath, path);
    }

    /// <summary>网页项目可能一个记的是 project.json、一个记的是 index.html，按项目根目录算同一个壁纸。</summary>
    private static bool SameWallpaperPath(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        if (string.Equals(left, right, StringComparison.OrdinalIgnoreCase)) return true;

        var leftProject = WeWebProject.TryLoad(left);
        var rightProject = WeWebProject.TryLoad(right);
        return leftProject is not null && rightProject is not null &&
               string.Equals(leftProject.RootDirectory, rightProject.RootDirectory, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>下载到壁纸目录。链接是 QQ 分享就先换成直链，再流式落盘。</summary>
    [RelayCommand]
    private async Task DownloadAsync(WallpaperCard? card) => await DownloadCardAsync(card);

    /// <summary>把在线壁纸下到下载目录并登记索引；成功返回本地路径，失败返回 null 并把原因写到 StatusText。</summary>
    public async Task<string?> DownloadCardAsync(WallpaperCard? card, IProgress<double>? progress = null, CancellationToken cancel = default)
    {
        if (card is null) return null;

        if (card.IsExclusive && !PackageImportConfirm.EnsureExclusiveWallpaperTermsAccepted(Application.Current?.MainWindow))
            return null;

        // 别处已经在下同一张，等它结束直接看结果，别再开一份。
        if (card.IsDownloading)
        {
            try
            {
                while (card.IsDownloading) await Task.Delay(150, cancel);
            }
            catch (OperationCanceledException)
            {
                return null;
            }

            return card.HasLocalFile ? card.LocalPath : null;
        }

        var entry = card.Entry;
        if (string.IsNullOrWhiteSpace(entry.Download))
        {
            StatusText = "这条没有下载地址";
            return null;
        }

        var task = _downloads.Begin($"下载「{card.Title}」");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(task.Token, cancel);
        var token = linked.Token;
        var previousPath = card.LocalPath;
        card.IsDownloading = true;

        try
        {
            var source = await ResolveSourceAsync(entry, token);
            var folder = _runtime.Settings.VideoDirectory;
            Directory.CreateDirectory(folder);
            EnsureVideoWatcher();

            var report = new Progress<double>(value =>
            {
                if (task.IsFinished || token.IsCancellationRequested) return;
                task.Progress = value;
                progress?.Report(value);
            });
            var path = await DownloadFileAsync(
                source.Url,
                source.FileName,
                source.Cookie,
                entry,
                folder,
                card.LocalPath,
                report,
                token);

            if (previousPath is not null && !string.Equals(path, previousPath, StringComparison.OrdinalIgnoreCase))
                StatusText = $"原文件被占用，已另存为 {Path.GetFileName(path)}";

            card.LocalPath = MaterializeDownloadedWeb(entry, path);
            path = card.LocalPath ?? path;
            var key = IndexKey(entry);
            if (!string.IsNullOrEmpty(key))
            {
                lock (_indexLock)
                {
                    _downloadIndex[key] = new DownloadedWallpaperRecord(path, NormalizeSha256(entry.Sha256 ?? string.Empty));
                    SaveDownloadIndex();
                }
            }
            RefreshDesktopFlags();
            _downloads.Finish(task, "完成");
            return path;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            StatusText = "已取消";
            _downloads.Finish(task, "已取消", cancelled: true);
            return null;
        }
        catch (QqShareException exception)
        {
            StatusText = exception.Message;
            _downloads.Finish(task, "失败", failed: true);
            return null;
        }
        catch (TaskCanceledException)
        {
            StatusText = "下载超时";
            _downloads.Finish(task, "失败", failed: true);
            return null;
        }
        catch (HttpRequestException)
        {
            StatusText = "下载失败，连接断了";
            _downloads.Finish(task, "失败", failed: true);
            return null;
        }
        catch (Exception exception)
        {
            RadioLog.Warn($"壁纸下载失败：{entry.Title}", exception);
            StatusText = exception.Message;
            _downloads.Finish(task, "失败", failed: true);
            return null;
        }
        finally
        {
            card.IsDownloading = false;
        }
    }

    /// <summary>在线网页壁纸如果下下来的是 v1/普通 .drweb，先解开再交给桌面引擎；v2 独占加密 .drweb 保留原包走内存直读。</summary>
    private string? MaterializeDownloadedWeb(WallpaperEntry entry, string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return path;
        if (!string.Equals(entry.Kind, "web", StringComparison.OrdinalIgnoreCase)) return path;
        if (!path.EndsWith(WebWallpaperPackager.FileExtension, StringComparison.OrdinalIgnoreCase)) return path;
        if (WebWallpaperPackager.IsExclusiveEncrypted(path)) return path;
        var projectPath = WebWallpaperPackager.Import(path).ProjectJsonPath;
        WebWallpaperPackager.TryDeleteInstalledPackage(path, _runtime.Settings.VideoDirectory);
        return projectPath;
    }

    private string? TryMaterializeDownloadedWeb(WallpaperEntry entry, string? path)
    {
        try
        {
            return MaterializeDownloadedWeb(entry, path);
        }
        catch (Exception exception)
        {
            RadioLog.Warn($"解开网页壁纸包失败：{path}", exception);
            return path;
        }
    }

    /// <summary>QQ 分享先解析成直链和 Cookie，普通链接原样返回。</summary>
    private async Task<(string Url, string? FileName, string? Cookie)> ResolveSourceAsync(
        WallpaperEntry entry,
        CancellationToken cancellationToken)
    {
        if (!QqShareClient.IsSupported(entry.Download)) return (entry.Download, null, null);

        var file = await _qq.ParseAsync(entry.Download, cancellationToken);
        return (file.Url, file.FileName, file.Cookie);
    }

    private static async Task<string> DownloadFileAsync(
        string url,
        string? suggestedName,
        string? cookie,
        WallpaperEntry entry,
        string folder,
        string? existingPath,
        IProgress<double> progress,
        CancellationToken cancellationToken)
    {
        var isVideo = !string.Equals(entry.Kind, "image", StringComparison.OrdinalIgnoreCase) &&
                      !string.Equals(entry.Kind, "web", StringComparison.OrdinalIgnoreCase);
        if (isVideo && string.IsNullOrWhiteSpace(entry.Sha256))
        {
            RadioLog.Warn($"壁纸 {entry.Id} 缺少 SHA-256");
            throw new InvalidDataException("壁纸核验失败，请尝试重新下载");
        }

        var expectedSha256 = NormalizeSha256(entry.Sha256 ?? string.Empty);
        if (!string.IsNullOrWhiteSpace(entry.Sha256) && expectedSha256 is null)
        {
            RadioLog.Warn($"壁纸 {entry.Id} 的 SHA-256 格式不对：{entry.Sha256}");
            throw new InvalidDataException("壁纸核验失败，请尝试重新下载");
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrWhiteSpace(cookie))
            request.Headers.TryAddWithoutValidation("Cookie", cookie);

        const long MaxWallpaperBytes = 4L * 1024 * 1024 * 1024;
        const long MultiPartMinBytes = 8L * 1024 * 1024;
        const int MultiPartThreads = 4;

        var response = await DownloadHttp.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        var disposeResponse = true;
        try
        {
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"HTTP {(int)response.StatusCode}");

            if (response.Content.Headers.ContentLength is > MaxWallpaperBytes)
                throw new InvalidDataException("壁纸文件体积异常过大，已取消下载");

            var mediaType = response.Content.Headers.ContentType?.MediaType;
            if (entry.Kind != "web" && mediaType?.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) == true)
                throw new InvalidDataException("下载到的不是文件");

            var effectiveUrl = response.RequestMessage?.RequestUri?.ToString() ?? url;
            var fileName = PickFileName(response, suggestedName, entry, url, effectiveUrl);
            var safeExisting = existingPath is not null &&
                               AppPaths.IsInside(folder, existingPath) &&
                               File.Exists(existingPath)
                ? existingPath
                : null;
            var target = safeExisting ?? UniquePath(folder, fileName);
            if (!AppPaths.IsInside(folder, target))
                throw new InvalidDataException("壁纸保存路径越界，已拒绝下载");
            var temp = target + "." + Guid.NewGuid().ToString("N")[..8] + ".part";

            try
            {
                var contentLength = response.Content.Headers.ContentLength;
                var supportsRanges = response.Headers.AcceptRanges.Any(v =>
                    string.Equals(v, "bytes", StringComparison.OrdinalIgnoreCase));

                if (contentLength is >= MultiPartMinBytes && supportsRanges)
                {
                    response.Dispose();
                    disposeResponse = false;

                    var ok = await TryDownloadMultiPartAsync(
                        effectiveUrl, cookie, temp, contentLength.Value, MultiPartThreads, progress, cancellationToken);
                    if (ok)
                    {
                        progress.Report(1);
                        if (expectedSha256 is not null)
                        {
                            var actual = await ComputeFileSha256Async(temp, cancellationToken);
                            if (!string.Equals(actual, expectedSha256, StringComparison.Ordinal))
                            {
                                RadioLog.Warn($"壁纸 {entry.Id} SHA-256 不匹配：仓库 {expectedSha256}，实际 {actual}");
                                throw new InvalidDataException("壁纸核验失败，请尝试重新下载");
                            }
                        }

                        return MoveIntoPlace(temp, target, folder, fileName);
                    }

                    // 服务端声明支持 Range 但未返回 206，回退单线程下载。
                    using var fallbackReq = new HttpRequestMessage(HttpMethod.Get, effectiveUrl);
                    if (!string.IsNullOrWhiteSpace(cookie))
                        fallbackReq.Headers.TryAddWithoutValidation("Cookie", cookie);
                    response = await DownloadHttp.SendAsync(
                        fallbackReq, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                    disposeResponse = true;
                    if (!response.IsSuccessStatusCode)
                        throw new HttpRequestException($"HTTP {(int)response.StatusCode}");
                }

                var total = response.Content.Headers.ContentLength ?? entry.SizeBytes;
                await using var remote = await response.Content.ReadAsStreamAsync(cancellationToken);
                using var sha256 = expectedSha256 is null ? null : IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

                var buffer = new byte[81920];
                long copied = 0;

                // 先把手里的文件流关掉再 Move，Windows 不允许移动自己还开着的文件
                await using (var local = File.Create(temp))
                {
                    int read;
                    while ((read = await remote.ReadAsync(buffer.AsMemory(), cancellationToken)) > 0)
                    {
                        copied += read;
                        if (copied > MaxWallpaperBytes)
                            throw new InvalidDataException("壁纸文件体积异常过大，已取消下载");

                        await local.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                        sha256?.AppendData(buffer, 0, read);
                        if (total > 0) progress.Report(Math.Clamp((double)copied / total, 0, 1));
                    }
                }

                progress.Report(1);
                if (copied == 0) throw new InvalidDataException("下载内容为空");

                if (sha256 is not null)
                {
                    var actual = Convert.ToHexString(sha256.GetHashAndReset()).ToLowerInvariant();
                    if (!string.Equals(actual, expectedSha256, StringComparison.Ordinal))
                    {
                        RadioLog.Warn($"壁纸 {entry.Id} SHA-256 不匹配：仓库 {expectedSha256}，实际 {actual}");
                        throw new InvalidDataException("壁纸核验失败，请尝试重新下载");
                    }
                }

                return MoveIntoPlace(temp, target, folder, fileName);
            }
            catch
            {
                if (File.Exists(temp)) try { File.Delete(temp); } catch { }
                throw;
            }
        }
        finally
        {
            if (disposeResponse) response.Dispose();
        }
    }

    private static async Task<bool> TryDownloadMultiPartAsync(
        string url,
        string? cookie,
        string tempPath,
        long totalBytes,
        int threads,
        IProgress<double> progress,
        CancellationToken cancellationToken)
    {
        if (totalBytes <= 0 || totalBytes > 4L * 1024 * 1024 * 1024 || threads <= 0)
            return false;

        using var rangeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = rangeCts.Token;
        var chunkSize = (totalBytes + threads - 1) / threads;
        long totalCopied = 0;
        var fallbackNeeded = 0;

        try
        {
            using var handle = File.OpenHandle(
                tempPath, FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite, FileOptions.Asynchronous);
            RandomAccess.SetLength(handle, totalBytes);

            var partTasks = new List<Task>(threads);
            for (var i = 0; i < threads; i++)
            {
                var start = i * chunkSize;
                if (start >= totalBytes) break;
                var end = Math.Min(totalBytes - 1, start + chunkSize - 1);

                partTasks.Add(Task.Run(async () =>
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, url);
                    req.Headers.Range = new RangeHeaderValue(start, end);
                    if (!string.IsNullOrWhiteSpace(cookie))
                        req.Headers.TryAddWithoutValidation("Cookie", cookie);

                    using var resp = await DownloadHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, token);
                    if (resp.StatusCode != System.Net.HttpStatusCode.PartialContent)
                    {
                        Interlocked.Exchange(ref fallbackNeeded, 1);
                        rangeCts.Cancel();
                        return;
                    }

                    var contentRange = resp.Content.Headers.ContentRange;
                    if (contentRange is not null && (contentRange.From != start || contentRange.To != end))
                    {
                        Interlocked.Exchange(ref fallbackNeeded, 1);
                        rangeCts.Cancel();
                        return;
                    }

                    await using var stream = await resp.Content.ReadAsStreamAsync(token);
                    var buffer = new byte[81920];
                    var offset = start;
                    int read;
                    while ((read = await stream.ReadAsync(buffer.AsMemory(), token)) > 0)
                    {
                        if (offset + read > end + 1)
                        {
                            Interlocked.Exchange(ref fallbackNeeded, 1);
                            rangeCts.Cancel();
                            return;
                        }

                        await RandomAccess.WriteAsync(handle, buffer.AsMemory(0, read), offset, token);
                        offset += read;
                        var now = Interlocked.Add(ref totalCopied, read);
                        progress.Report(Math.Clamp((double)now / totalBytes, 0, 1));
                    }
                }, token));
            }

            await Task.WhenAll(partTasks);
            return fallbackNeeded == 0 && Interlocked.Read(ref totalCopied) == totalBytes;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && fallbackNeeded != 0)
        {
            return false;
        }
    }

    private static async Task<string> ComputeFileSha256Async(string path, CancellationToken cancellationToken)
    {
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        await using var stream = File.OpenRead(path);
        int read;
        while ((read = await stream.ReadAsync(buffer.AsMemory(), cancellationToken)) > 0)
            sha256.AppendData(buffer, 0, read);
        return Convert.ToHexString(sha256.GetHashAndReset()).ToLowerInvariant();
    }

    /// <summary>旧文件被播放器占着就换个名字落盘，别让整次下载白费。</summary>
    private static string MoveIntoPlace(string temp, string target, string folder, string fileName)
    {
        try
        {
            File.Move(temp, target, overwrite: true);
            return target;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            var alternate = UniquePath(folder, fileName);
            if (!AppPaths.IsInside(folder, alternate))
                throw new InvalidDataException("壁纸保存路径越界");
            File.Move(temp, alternate, overwrite: false);
            return alternate;
        }
    }

    private static string PickFileName(
        HttpResponseMessage response,
        string? suggestedName,
        WallpaperEntry entry,
        string url,
        string finalUrl)
    {
        var hintedName = ContentDispositionName(response) ?? FileNameFromUrl(finalUrl) ?? suggestedName;
        var hasTitle = !string.IsNullOrWhiteSpace(entry.Title);
        var raw = hasTitle ? entry.Title : hintedName;
        if (string.IsNullOrWhiteSpace(raw)) raw = entry.Id;
        if (string.IsNullOrWhiteSpace(raw)) raw = "wallpaper";

        raw = Path.GetFileName(raw.Replace('\\', '/'));

        // 标题里可能带版本号（如「崩坏3 2.0壁纸」），不能对标题直接切扩展名，只从真实文件名/URL/ContentType 提取
        string? extension = null;
        if (!hasTitle)
        {
            var rawExt = Path.GetExtension(raw);
            if (IsValidMediaExtension(rawExt)) extension = rawExt;
        }
        if (string.IsNullOrWhiteSpace(extension) && !string.IsNullOrWhiteSpace(hintedName))
        {
            var hintedExt = Path.GetExtension(Path.GetFileName(hintedName.Replace('\\', '/')));
            if (IsValidMediaExtension(hintedExt)) extension = hintedExt;
        }
        if (string.IsNullOrWhiteSpace(extension) && Uri.TryCreate(url, UriKind.Absolute, out var parsedUri))
        {
            var uriExt = Path.GetExtension(parsedUri.AbsolutePath);
            if (IsValidMediaExtension(uriExt)) extension = uriExt;
        }
        if (string.IsNullOrWhiteSpace(extension))
            extension = ExtensionFromContentType(response.Content.Headers.ContentType?.MediaType);
        if (string.IsNullOrWhiteSpace(extension))
        {
            extension = entry.Kind switch
            {
                "image" => ".jpg",
                "web" => ".html",
                _ => ".mp4"
            };
        }

        var fallback = string.IsNullOrWhiteSpace(entry.Id) ? "wallpaper" : entry.Id;
        var stemRaw = hasTitle ? raw : Path.GetFileNameWithoutExtension(raw);
        var stem = AppPaths.SanitizeName(stemRaw, fallback);
        return stem + extension.ToLowerInvariant();
    }

    private static readonly HashSet<string> AllowedDownloadExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".webm", ".mkv", ".mov", ".flv", ".m4v", ".drvid",
        ".jpg", ".jpeg", ".png", ".webp", ".gif", ".bmp", ".avif",
        ".drweb", ".html", ".htm"
    };

    private static bool IsValidMediaExtension(string? ext) =>
        !string.IsNullOrWhiteSpace(ext) && AllowedDownloadExtensions.Contains(ext);

    private static string? ContentDispositionName(HttpResponseMessage response)
    {
        var disposition = response.Content.Headers.ContentDisposition;
        var name = disposition?.FileNameStar ?? disposition?.FileName;
        if (string.IsNullOrWhiteSpace(name)) return null;

        name = name.Trim('"');
        if (name.StartsWith("UTF-8''", StringComparison.OrdinalIgnoreCase)) name = name[7..];

        return Uri.UnescapeDataString(name);
    }

    /// <summary>QQ 邮箱跳转后的地址把真实文件名放在 fname，别把 mkv 存成 mp4。</summary>
    private static string? FileNameFromUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;

        var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
        foreach (var key in new[] { "fname", "filename", "name" })
        {
            var value = query[key];
            if (!string.IsNullOrWhiteSpace(value)) return value;
        }

        return null;
    }

    private static string? ExtensionFromContentType(string? mediaType) => mediaType?.ToLowerInvariant() switch
    {
        "video/mp4" => ".mp4",
        "video/webm" => ".webm",
        "video/quicktime" => ".mov",
        "image/jpeg" => ".jpg",
        "image/png" => ".png",
        "image/webp" => ".webp",
        "image/gif" => ".gif",
        "text/html" => ".html",
        _ => null
    };

    private static string UniquePath(string folder, string fileName)
    {
        var path = Path.Combine(folder, fileName);
        if (!File.Exists(path)) return path;

        var stem = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        for (var index = 2; ; index++)
        {
            path = Path.Combine(folder, $"{stem} ({index}){extension}");
            if (!File.Exists(path)) return path;
        }
    }

    private static string IndexKey(WallpaperEntry entry) =>
        !string.IsNullOrWhiteSpace(entry.Id) ? entry.Id.Trim() : entry.Title.Trim();

    /// <summary>
    /// 以磁盘上真实存在的文件为准对账在线壁纸：索引只负责认出文件对应哪条壁纸，
    /// 索引里的路径没了就按文件名、大小和仓库 SHA-256 从现有文件里把它找回来。
    /// </summary>
    private void RestoreDownloadedStates()
    {
        if (_allWallpapers.Count == 0) return;

        var files = EnumerateLocalFiles();
        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dirty = false;

        lock (_indexLock)
        {
            // 先把索引记录里路径仍然存在的文件认领掉，避免后面按名字匹配时被别的条目抢走。
            foreach (var card in _allWallpapers)
            {
                if (card.IsBuiltIn || card.IsDownloading) continue;

                var entry = card.Entry;
                var key = IndexKey(entry);
                var expectedSha256 = NormalizeSha256(entry.Sha256 ?? string.Empty);
                string? matched = null;

                if (!string.IsNullOrEmpty(key) && _downloadIndex.TryGetValue(key, out var record))
                {
                    if (File.Exists(record.Path) && Sha256MatchesExpected(expectedSha256, record.Sha256))
                    {
                        matched = record.Path;
                        claimed.Add(matched);
                    }
                    else
                    {
                        _downloadIndex.Remove(key);
                        dirty = true;
                    }
                }

                var ready = TryMaterializeDownloadedWeb(entry, matched);
                card.LocalPath = ready;
                if (!string.IsNullOrEmpty(key) && ready is not null &&
                    !string.Equals(ready, matched, StringComparison.OrdinalIgnoreCase))
                {
                    _downloadIndex[key] = new DownloadedWallpaperRecord(ready, expectedSha256);
                    dirty = true;
                }
            }

            // 再处理没有可用索引的条目：只从真实存在且尚未被认领的文件里找。
            foreach (var card in _allWallpapers)
            {
                if (card.IsBuiltIn || card.IsDownloading || card.LocalPath is not null) continue;

                var entry = card.Entry;
                var expectedSha256 = NormalizeSha256(entry.Sha256 ?? string.Empty);
                var matched = FindExistingMatch(entry, files, claimed, expectedSha256);
                card.LocalPath = TryMaterializeDownloadedWeb(entry, matched);

                if (card.LocalPath is null) continue;

                var key = IndexKey(entry);
                if (!string.IsNullOrEmpty(key))
                {
                    _downloadIndex[key] = new DownloadedWallpaperRecord(card.LocalPath, expectedSha256);
                    dirty = true;
                }
            }

            if (dirty) SaveDownloadIndex();
        }

        DeleteInstalledDownloadPackages();
    }

    /// <summary>已经解开并登记的网页壁纸，下载目录里不该再留着原来的 .drweb。</summary>
    private void DeleteInstalledDownloadPackages()
    {
        List<string> installedSha256s;
        lock (_indexLock)
        {
            installedSha256s = _downloadIndex.Values
                .Where(record =>
                    !string.IsNullOrWhiteSpace(record.Path) &&
                    File.Exists(record.Path) &&
                    AppPaths.IsInside(AppPaths.WebWallpapersDirectory, record.Path))
                .Select(record => record.Sha256)
                .Where(hash => !string.IsNullOrWhiteSpace(hash))
                .Select(hash => hash!)
                .ToList();
        }

        WebWallpaperPackager.DeleteInstalledPackages(_runtime.Settings.VideoDirectory, installedSha256s);
    }

    private static bool Sha256MatchesExpected(string? expectedSha256, string? recordedSha256) =>
        expectedSha256 is null || string.IsNullOrEmpty(recordedSha256) ||
        string.Equals(expectedSha256, recordedSha256, StringComparison.OrdinalIgnoreCase);

    private sealed class LocalWallpaperFile(string fullPath, long size)
    {
        private bool _sha256Read;
        private string? _sha256;

        public string FullPath { get; } = fullPath;
        public string Stem { get; } = Path.GetFileNameWithoutExtension(fullPath);
        public long Size { get; } = size;

        /// <summary>只有文件名对不上时才读内容算 SHA-256，同一轮对账里每份文件最多算一次。</summary>
        public string? ReadSha256()
        {
            if (_sha256Read) return _sha256;
            _sha256Read = true;

            try
            {
                using var stream = File.OpenRead(FullPath);
                _sha256 = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            }
            catch
            {
                _sha256 = null;
            }

            return _sha256;
        }
    }

    private List<LocalWallpaperFile> EnumerateLocalFiles()
    {
        var folder = _runtime.Settings.VideoDirectory;
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return [];

        var files = new List<LocalWallpaperFile>();
        try
        {
            foreach (var path in Directory.EnumerateFiles(folder))
            {
                if (path.EndsWith(".part", StringComparison.OrdinalIgnoreCase)) continue;

                try
                {
                    files.Add(new LocalWallpaperFile(path, new FileInfo(path).Length));
                }
                catch
                {
                    // 枚举时文件刚好被删或移走，跳过即可。
                }
            }
        }
        catch
        {
            return [];
        }

        return files;
    }

    private static string? FindExistingMatch(
        WallpaperEntry entry,
        List<LocalWallpaperFile> files,
        HashSet<string> claimed,
        string? expectedSha256)
    {
        if (files.Count == 0) return null;

        var fallback = string.IsNullOrWhiteSpace(entry.Id) ? "wallpaper" : entry.Id;
        var titleStem = !string.IsNullOrWhiteSpace(entry.Title)
            ? AppPaths.SanitizeName(entry.Title, fallback)
            : fallback;
        var idStem = !string.IsNullOrWhiteSpace(entry.Id)
            ? AppPaths.SanitizeName(entry.Id, fallback)
            : string.Empty;

        foreach (var file in files)
        {
            if (claimed.Contains(file.FullPath)) continue;
            if (entry.SizeBytes > 0 && file.Size != entry.SizeBytes) continue;
            if (MatchesStem(file.Stem, titleStem) || (!string.IsNullOrEmpty(idStem) && MatchesStem(file.Stem, idStem)))
            {
                claimed.Add(file.FullPath);
                return file.FullPath;
            }
        }

        // 用户可能给文件改过名：名字对不上时，用仓库登记的大小和 SHA-256 确认身份。
        if (expectedSha256 is null) return null;

        foreach (var file in files)
        {
            if (claimed.Contains(file.FullPath) || file.Size <= 0) continue;
            if (entry.SizeBytes > 0 && file.Size != entry.SizeBytes) continue;
            if (string.Equals(file.ReadSha256(), expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                claimed.Add(file.FullPath);
                return file.FullPath;
            }
        }

        return null;
    }

    private static bool MatchesStem(string actualStem, string expectedStem)
    {
        if (string.Equals(actualStem, expectedStem, StringComparison.OrdinalIgnoreCase)) return true;
        if (!actualStem.StartsWith(expectedStem + " (", StringComparison.OrdinalIgnoreCase) || !actualStem.EndsWith(')'))
            return false;
        var inside = actualStem.AsSpan(expectedStem.Length + 2, actualStem.Length - expectedStem.Length - 3);
        return inside.Length > 0 && int.TryParse(inside, out _);
    }

    private static Dictionary<string, DownloadedWallpaperRecord> LoadDownloadIndex()
    {
        try
        {
            if (!File.Exists(DownloadIndexPath)) return new(StringComparer.OrdinalIgnoreCase);
            var json = File.ReadAllText(DownloadIndexPath);
            var loaded = JsonSerializer.Deserialize<Dictionary<string, DownloadedWallpaperRecord>>(json, JsonOptions);
            return loaded is null
                ? new(StringComparer.OrdinalIgnoreCase)
                : new(loaded, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception exception)
        {
            RadioLog.Warn("读取壁纸下载索引失败，按空索引处理", exception);
            return new(StringComparer.OrdinalIgnoreCase);
        }
    }

    private void SaveDownloadIndex()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.Root);
            var tempPath = DownloadIndexPath + ".tmp";
            File.WriteAllText(tempPath, JsonSerializer.Serialize(_downloadIndex, JsonOptions));
            File.Move(tempPath, DownloadIndexPath, overwrite: true);
        }
        catch (Exception exception)
        {
            RadioLog.Warn("保存壁纸下载索引失败", exception);
        }
    }

    /// <summary>允许仓库里写大写、空格或连字符，最后都收成 64 位小写十六进制 SHA-256。</summary>
    private static string? NormalizeSha256(string value)
    {
        var compact = new string(value.Where(char.IsAsciiHexDigit).ToArray()).ToLowerInvariant();
        return compact.Length == 64 ? compact : null;
    }

    /// <summary>封面按视口需要才下到内存再解，别让 Image 自己拉 URL —— 换源和缓存都不受控。</summary>
    private void StartThumbnailLoad(WallpaperCard card)
    {
        var cover = card.Entry.Cover;
        if (string.IsNullOrWhiteSpace(cover)) return;

        card.ThumbnailGeneration++;
        var cts = new CancellationTokenSource();
        card.ThumbnailCts = cts;
        card.ThumbnailLoading = true;
        card.ThumbnailAttempted = true;
        _ = LoadThumbnailAsync(card, cover, card.ThumbnailGeneration, cts);
    }

    private static void ReleaseThumbnail(WallpaperCard card)
    {
        card.ThumbnailGeneration++;
        var cts = card.ThumbnailCts;
        card.ThumbnailCts = null;
        card.ThumbnailLoading = false;
        card.ThumbnailAttempted = false;
        if (cts is not null)
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        if (card.Thumbnail is not null) card.Thumbnail = null;
    }

    private void ResetOnlineThumbnails()
    {
        foreach (var card in _onlineActive) ReleaseThumbnail(card);
        _onlineActive.Clear();
    }

    private static async Task LoadThumbnailAsync(WallpaperCard card, string cover, int generation, CancellationTokenSource cts)
    {
        var token = cts.Token;
        try
        {
            var image = await WallpaperCoverLoader.LoadAsync(cover, token).ConfigureAwait(false);
            if (image is null) return;
            token.ThrowIfCancellationRequested();

            // 属性通知会直接摸到 Image 控件，必须回 UI 线程；代号对不上说明已经离屏或被新请求取代。
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null || dispatcher.HasShutdownStarted) return;
            await dispatcher.InvokeAsync(() =>
            {
                if (card.ThumbnailGeneration == generation && !token.IsCancellationRequested)
                    card.Thumbnail = image;
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            // 单张封面挂了就空着，别的照常显示
        }
        finally
        {
            var dispatcher = Application.Current?.Dispatcher;
            var released = false;
            try
            {
                if (dispatcher is not null && !dispatcher.HasShutdownStarted)
                {
                    await dispatcher.InvokeAsync(() =>
                    {
                        if (ReferenceEquals(card.ThumbnailCts, cts))
                        {
                            card.ThumbnailCts = null;
                            card.ThumbnailLoading = false;
                        }
                        cts.Dispose();
                    });
                    released = true;
                }
            }
            catch
            {
                // 窗口关闭时 Dispatcher 可能已经停了，直接收尾即可。
            }

            if (!released) cts.Dispose();
        }
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("DimensionalRadio/0.2");
        return client;
    }

    private static HttpClient CreateDownloadClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("DimensionalRadio/1.0");
        return client;
    }

    private sealed class WallpaperFeedDocument
    {
        [JsonPropertyName("items")] public List<WallpaperEntry>? Items { get; set; }
    }
}
