using System.Collections.ObjectModel;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DimensionalRadio.App.Views;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Plugins;
using DimensionalRadio.Core.Storage;

namespace DimensionalRadio.App.ViewModels;

public sealed class ScenePackFeed
{
    [JsonPropertyName("items")] public List<ScenePackEntry> Items { get; set; } = [];
}

public sealed class ScenePackEntry
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("description")] public string Description { get; set; } = "";
    [JsonPropertyName("author")] public string Author { get; set; } = "";
    [JsonPropertyName("version")] public string Version { get; set; } = "";
    [JsonPropertyName("date")] public string Date { get; set; } = "";
    [JsonPropertyName("cover")] public string Cover { get; set; } = "";
    [JsonPropertyName("download")] public string Download { get; set; } = "";
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("sha256")] public string Sha256 { get; set; } = "";
    [JsonPropertyName("workCount")] public int WorkCount { get; set; }
    [JsonPropertyName("sceneCount")] public int SceneCount { get; set; }
    [JsonPropertyName("tags")] public List<string> Tags { get; set; } = [];
}

public sealed partial class ScenePackCard : ObservableObject
{
    public ScenePackCard(ScenePackEntry entry)
    {
        Entry = entry;
        Tags = entry.Tags.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).ToList();
        AuthorLine = BuildAuthorLine(entry.Author, entry.Version, entry.Date);
        DateText = entry.Date?.Trim() ?? "";
        CountText = BuildCountText(entry.WorkCount, entry.SceneCount);
        SizeText = FormatSize(entry.Size);
        MetaText = JoinNonEmpty(" · ", CountText, SizeText);
    }

    public ScenePackEntry Entry { get; }
    public string Id => Entry.Id;
    public string Name => string.IsNullOrWhiteSpace(Entry.Name) ? Entry.Id : Entry.Name;
    public string Description => Entry.Description?.Trim() ?? "";
    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);
    public string AuthorLine { get; }
    public bool HasAuthorLine => !string.IsNullOrWhiteSpace(AuthorLine);
    public string DateText { get; }
    public bool HasDate => !string.IsNullOrWhiteSpace(DateText);
    public string CountText { get; }
    public string SizeText { get; }
    public bool HasSize => !string.IsNullOrWhiteSpace(SizeText);
    public string MetaText { get; }
    public IReadOnlyList<string> Tags { get; }
    public bool HasTags => Tags.Count > 0;

    [ObservableProperty] private BitmapImage? _cover;
    [ObservableProperty] private bool _hasCover;
    [ObservableProperty] private bool _isInstalling;
    [ObservableProperty] private bool _isInstalled;
    [ObservableProperty] private bool _hasUpdate;
    [ObservableProperty] private bool _isPreviewing;

    public string PrimaryActionText => IsInstalling ? "安装中" : HasUpdate ? "更新" : IsInstalled ? "查看" : "安装";
    public string DrawerPrimaryText => IsInstalling ? "安装中" : HasUpdate ? "更新" : IsInstalled ? "查看场景" : "安装";
    public bool ShowReinstallButton => IsInstalled && !HasUpdate && !IsInstalling;
    public bool ShowUninstallButton => IsInstalled && !IsInstalling;
    public bool CanClickAction => !IsInstalling;
    public string PreviewButtonText => IsPreviewing ? "加载中…" : "预览场景";
    public bool CanClickPreview => !IsPreviewing && !IsInstalling;

    partial void OnIsInstallingChanged(bool value)
    {
        OnPropertyChanged(nameof(PrimaryActionText));
        OnPropertyChanged(nameof(DrawerPrimaryText));
        OnPropertyChanged(nameof(ShowReinstallButton));
        OnPropertyChanged(nameof(ShowUninstallButton));
        OnPropertyChanged(nameof(CanClickAction));
        OnPropertyChanged(nameof(CanClickPreview));
    }

    partial void OnIsPreviewingChanged(bool value)
    {
        OnPropertyChanged(nameof(PreviewButtonText));
        OnPropertyChanged(nameof(CanClickPreview));
    }

    public IReadOnlyList<DetailInfoRow> InfoRows
    {
        get
        {
            var rows = new List<DetailInfoRow>(7);
            if (!string.IsNullOrWhiteSpace(Entry.Author))
                rows.Add(new("作者", Entry.Author.Trim()));
            if (!string.IsNullOrWhiteSpace(Entry.Version))
                rows.Add(new("版本", $"v{Entry.Version.Trim()}"));
            if (HasDate)
                rows.Add(new("日期", DateText));
            if (!string.IsNullOrWhiteSpace(CountText))
                rows.Add(new("内容", CountText));
            if (HasSize)
                rows.Add(new("大小", SizeText));
            rows.Add(new("状态", HasUpdate ? "有可用更新" : IsInstalled ? "已安装" : "未安装"));
            rows.Add(new("编号", Id));
            return rows;
        }
    }

    partial void OnIsInstalledChanged(bool value)
    {
        OnPropertyChanged(nameof(PrimaryActionText));
        OnPropertyChanged(nameof(DrawerPrimaryText));
        OnPropertyChanged(nameof(ShowReinstallButton));
        OnPropertyChanged(nameof(ShowUninstallButton));
        OnPropertyChanged(nameof(InfoRows));
    }

    partial void OnHasUpdateChanged(bool value)
    {
        OnPropertyChanged(nameof(PrimaryActionText));
        OnPropertyChanged(nameof(DrawerPrimaryText));
        OnPropertyChanged(nameof(ShowReinstallButton));
        OnPropertyChanged(nameof(InfoRows));
    }

    private static string BuildAuthorLine(string? author, string? version, string? date)
    {
        var a = author?.Trim() ?? "";
        var v = version?.Trim() ?? "";
        var d = date?.Trim() ?? "";
        var parts = new List<string>(3);
        if (!string.IsNullOrEmpty(a)) parts.Add(a);
        if (!string.IsNullOrEmpty(v)) parts.Add($"v{v}");
        if (!string.IsNullOrEmpty(d)) parts.Add(d);
        return string.Join(" · ", parts);
    }

    private static string BuildCountText(int workCount, int sceneCount)
    {
        if (workCount > 0 && sceneCount > 0) return $"{workCount} 部作品 · {sceneCount} 个场景";
        if (workCount > 0) return $"{workCount} 部作品";
        if (sceneCount > 0) return $"{sceneCount} 个场景";
        return "";
    }

    private static string FormatSize(long bytes)
    {
        if (bytes <= 0) return "";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.#} KB";
        return $"{bytes / (1024.0 * 1024.0):0.#} MB";
    }

    private static string JoinNonEmpty(string sep, params string[] parts) =>
        string.Join(sep, parts.Where(p => !string.IsNullOrWhiteSpace(p)));
}

/// <summary>场景库「在线场景」：拉取在线 .drpack / .json 场景套装，支持筛选、搜索与一键导入。</summary>
public sealed partial class ScenePackPlazaViewModel : ObservableObject
{
    private const string FeedRepository = "DimensionalRadio/DimensionalRadio-ScenePacks";
    private const string FeedBranch = "main";
    private const string FeedPath = "packs.json";
    private const string FeedSigPath = "packs.json.sig";
    private const string AllTag = "全部";
    private const int MaxFilterTags = 6;
    private const long MaxPackageBytes = 512L * 1024 * 1024;
    private const string SubmitIssueUrl =
        "https://github.com/DimensionalRadio/DimensionalRadio-ScenePacks/issues/new?title=%5B%E5%9C%BA%E6%99%AF%E5%A5%97%E8%A3%85%E6%8A%95%E7%A8%BF%5D%20&body=%E8%AF%B7%E9%99%84%E4%B8%8A%20.drpack%20%E6%88%96%20.json%20%E5%A5%97%E8%A3%85%E9%93%BE%E6%8E%A5%E3%80%81%E5%B0%81%E9%9D%A2%E4%B8%8E%E7%AE%80%E4%BB%8B%E3%80%82";

    private sealed record InstalledRecord(
        string Version,
        string Sha256,
        List<int>? WorkIds = null,
        List<string>? WorkNames = null);

    private static readonly HttpClient Http = CreateClient();
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static string InstalledIndexPath => Path.Combine(AppPaths.Root, "scene-pack-installed.json");

    private readonly RadioRuntime _runtime;
    private readonly LibraryViewModel _library;
    private readonly WallpaperCenterViewModel? _wallpaperCenter;
    private readonly List<ScenePackCard> _allCards = [];
    private readonly Dictionary<string, InstalledRecord> _installedIndex = LoadInstalledIndex();
    private readonly HashSet<string> _loadingCovers = new(StringComparer.OrdinalIgnoreCase);
    private bool _loaded;
    private Task _loadTask = Task.CompletedTask;

    public ScenePackPlazaViewModel(
        RadioRuntime runtime,
        LibraryViewModel library,
        WallpaperCenterViewModel? wallpaperCenter = null)
    {
        _runtime = runtime;
        _library = library;
        _wallpaperCenter = wallpaperCenter;
        TagFilters.Add(AllTag);
    }

    public ObservableCollection<ScenePackCard> Cards { get; } = [];
    public ObservableCollection<string> TagFilters { get; } = [];

    [ObservableProperty] private string _selectedTag = AllTag;
    [ObservableProperty] private string _searchQuery = "";
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _hasError;
    [ObservableProperty] private string _errorText = "";
    [ObservableProperty] private bool _isEmpty;
    [ObservableProperty] private string _emptyText = "暂无在线场景";
    [ObservableProperty] private ScenePackCard? _selectedCard;
    [ObservableProperty] private bool _isDrawerOpen;

    public bool HasSearchQuery => !string.IsNullOrEmpty(SearchQuery);

    partial void OnSelectedTagChanged(string value) => ApplyFilter();

    partial void OnSearchQueryChanged(string value)
    {
        OnPropertyChanged(nameof(HasSearchQuery));
        ApplyFilter();
    }

    public void EnsureLoaded()
    {
        if (_loaded || IsLoading) return;
        _loadTask = LoadAsync();
    }

    [RelayCommand]
    private void OpenDrawer(ScenePackCard? card)
    {
        if (card is null) return;
        SelectedCard = card;
        IsDrawerOpen = true;
    }

    [RelayCommand]
    private void CloseDrawer() => IsDrawerOpen = false;

    [RelayCommand]
    private Task PrimaryActionAsync(ScenePackCard? card)
    {
        if (card is null || card.IsInstalling) return Task.CompletedTask;
        if (card.IsInstalled && !card.HasUpdate)
        {
            OpenInstalledPack(card);
            return Task.CompletedTask;
        }
        return InstallAsync(card);
    }

    [RelayCommand]
    private Task PrimaryActionSelectedAsync() => PrimaryActionAsync(SelectedCard);

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (IsLoading) return;
        _loaded = false;
        _loadTask = LoadAsync();
        await _loadTask;
    }

    [RelayCommand]
    private void ClearSearch() => SearchQuery = "";

    [RelayCommand]
    private void OpenSubmit() => Shell.OpenUrl(SubmitIssueUrl);

    [RelayCommand]
    private Task ReinstallSelectedAsync() => InstallAsync(SelectedCard);

    [RelayCommand]
    private void UninstallSelected()
    {
        var card = SelectedCard;
        if (card is null || !card.IsInstalled || card.IsInstalling) return;

        var owner = Application.Current?.MainWindow;
        var confirmed = ConfirmWindow.Show(
            owner,
            "卸载场景套装",
            $"确定卸载「{card.Name}」吗？\n将移除该套装导入的作品记录，已下载到本地硬盘的壁纸文件会保留。",
            "确认卸载",
            "取消");
        if (!confirmed) return;

        var workIds = ResolveInstalledWorkIds(card);
        var removed = workIds.Count > 0 ? _library.DeleteWorksByIds(workIds) : 0;

        _installedIndex.Remove(card.Id);
        SaveInstalledIndex(_installedIndex);
        SyncInstalledStates();
        IsDrawerOpen = false;

        var message = removed > 0
            ? $"已卸载「{card.Name}」（移除 {removed} 部作品）"
            : $"已卸载「{card.Name}」";
        StatusText = message;
        (owner as MainWindow)?.ShowToast(message);
    }

    [RelayCommand]
    private async Task PreviewSelectedAsync()
    {
        var card = SelectedCard;
        if (card is null || card.IsPreviewing || card.IsInstalling) return;

        var url = card.Entry.Download?.Trim() ?? "";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            StatusText = "下载地址无效";
            return;
        }

        var ext = ResolvePackExtension(uri.AbsolutePath);
        if (ext is null)
        {
            StatusText = "不支持的套装格式";
            return;
        }

        card.IsPreviewing = true;
        string? tempPath = null;
        string? tempExtractDir = null;
        try
        {
            StatusText = $"正在读取「{card.Name}」场景列表…";
            tempPath = Path.Combine(Path.GetTempPath(), $"drpack-preview-{Guid.NewGuid():N}{ext}");
            var expectedSha256 = card.Entry.Sha256?.Trim().ToLowerInvariant() ?? "";
            await DownloadPackageWithFallbackAsync(url, tempPath, expectedSha256, MaxPackageBytes);

            if (!WorkPackService.TryInspectPackFile(tempPath, out var manifest, out var error) || manifest is null)
            {
                StatusText = error ?? "无法解析套装内容";
                (Application.Current.MainWindow as MainWindow)?.ShowToast(StatusText);
                return;
            }

            tempExtractDir = Path.Combine(Path.GetTempPath(), $"drpack-extract-{Guid.NewGuid():N}");
            StatusText = $"共 {_allCards.Count} 套";

            var detail = new PackScenesDetailWindow(manifest, tempPath, tempExtractDir, _wallpaperCenter);
            if (Application.Current?.MainWindow is { } owner) detail.Owner = owner;
            detail.ShowDialog();
        }
        catch (Exception ex)
        {
            RadioLog.Warn($"预览在线场景套装失败：{card.Name}", ex);
            StatusText = $"预览失败：{FriendlyError.Format(ex)}";
            (Application.Current.MainWindow as MainWindow)?.ShowToast(StatusText);
        }
        finally
        {
            card.IsPreviewing = false;
            if (tempPath is not null)
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch (IOException) { }
            }
            if (tempExtractDir is not null && Directory.Exists(tempExtractDir))
            {
                try { Directory.Delete(tempExtractDir, recursive: true); } catch { }
            }
        }
    }

    private void OpenInstalledPack(ScenePackCard card)
    {
        var workIds = ResolveInstalledWorkIds(card);
        string? fallbackName = null;
        if (_installedIndex.TryGetValue(card.Id, out var rec) && rec.WorkNames is { Count: > 0 })
            fallbackName = rec.WorkNames[0];
        fallbackName ??= card.Name;

        IsDrawerOpen = false;
        _library.FocusAndOpenWork(workIds, fallbackName);
    }

    private List<int> ResolveInstalledWorkIds(ScenePackCard card)
    {
        var existingWorks = _runtime.Library.GetWorks();
        if (_installedIndex.TryGetValue(card.Id, out var rec))
        {
            if (rec.WorkIds is { Count: > 0 })
            {
                var alive = rec.WorkIds.Where(id => existingWorks.Any(w => w.Id == id)).Distinct().ToList();
                if (alive.Count > 0) return alive;
            }

            if (rec.WorkNames is { Count: > 0 })
            {
                var byNames = existingWorks
                    .Where(w => rec.WorkNames.Any(n => string.Equals(n.Trim(), w.Name.Trim(), StringComparison.OrdinalIgnoreCase)))
                    .Select(w => w.Id)
                    .Distinct()
                    .ToList();
                if (byNames.Count > 0) return byNames;
            }
        }

        // 兼容旧版安装记录：回退按套装名称匹配作品。
        return existingWorks
            .Where(w => string.Equals(w.Name.Trim(), card.Name.Trim(), StringComparison.OrdinalIgnoreCase))
            .Select(w => w.Id)
            .ToList();
    }

    private static string? ResolvePackExtension(string absolutePath) =>
        absolutePath.EndsWith(WorkPackService.FullExtension, StringComparison.OrdinalIgnoreCase)
            ? WorkPackService.FullExtension
            : absolutePath.EndsWith(WorkPackService.LightExtension, StringComparison.OrdinalIgnoreCase)
                ? WorkPackService.LightExtension
                : absolutePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                    ? ".json"
                    : null;

    [RelayCommand]
    private async Task InstallAsync(ScenePackCard? card)
    {
        if (card is null || card.IsInstalling) return;

        var url = card.Entry.Download?.Trim() ?? "";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            StatusText = "下载地址无效";
            return;
        }

        var ext = ResolvePackExtension(uri.AbsolutePath);
        if (ext is null)
        {
            StatusText = "不支持的套装格式";
            return;
        }

        card.IsInstalling = true;
        string? tempPath = null;
        try
        {
            var isUpgrade = card.IsInstalled && card.HasUpdate;
            StatusText = isUpgrade ? $"正在更新「{card.Name}」…" : $"正在下载「{card.Name}」…";
            tempPath = Path.Combine(Path.GetTempPath(), $"drpack-online-{Guid.NewGuid():N}{ext}");

            var expectedSha256 = card.Entry.Sha256?.Trim().ToLowerInvariant() ?? "";
            await DownloadPackageWithFallbackAsync(url, tempPath, expectedSha256, MaxPackageBytes);

            List<string>? workNames = null;
            if (WorkPackService.TryInspectPackFile(tempPath, out var manifest, out _) && manifest is not null)
            {
                workNames = manifest.Works.Select(w => w.Name.Trim()).Where(n => n.Length > 0).Distinct().ToList();

                var videoSourceCount = manifest.Works
                    .SelectMany(w => w.Scenes)
                    .Count(s => string.IsNullOrWhiteSpace(s.AssetFile) &&
                                !string.IsNullOrWhiteSpace(s.SourceRef) &&
                                !s.SourceRef.Trim().StartsWith("wp:", StringComparison.OrdinalIgnoreCase));
                if (videoSourceCount > 0 && !_library.HasVideoPanelPlugin)
                {
                    var proceed = ConfirmWindow.Show(
                        Application.Current?.MainWindow,
                        "缺少视频源插件",
                        $"「{card.Name}」包含 {videoSourceCount} 个 B 站视频场景，当前尚未安装或启用「哔哩哔哩视频源」插件。\n继续安装仅导入作品与歌曲关联，不会下载视频；安装插件后可在详情页点「重装」补下素材。",
                        "继续安装",
                        "取消");
                    if (!proceed)
                    {
                        StatusText = "已取消安装";
                        return;
                    }
                }
            }

            var result = await _library.ImportOnlinePackAsync(tempPath, card.Name, overwriteConflicts: card.IsInstalled);
            if (result is null)
            {
                StatusText = $"导入「{card.Name}」失败";
                return;
            }

            var workIds = result.AddedWorkIds?.Distinct().ToList();
            if (workIds is not { Count: > 0 } && workNames is { Count: > 0 })
            {
                workIds = _runtime.Library.GetWorks()
                    .Where(w => workNames.Any(n => string.Equals(n, w.Name.Trim(), StringComparison.OrdinalIgnoreCase)))
                    .Select(w => w.Id)
                    .Distinct()
                    .ToList();
            }

            _installedIndex[card.Id] = new InstalledRecord(card.Entry.Version ?? "", expectedSha256, workIds, workNames);
            SaveInstalledIndex(_installedIndex);
            SyncInstalledStates();
            IsDrawerOpen = false;
            _library.FocusAndOpenWork(workIds, workNames?.FirstOrDefault() ?? card.Name);

            var verb = isUpgrade ? "已更新" : "已安装";
            StatusText = $"{verb}「{card.Name}」";
            (Application.Current?.MainWindow as MainWindow)?.ShowToast($"{verb}场景套装「{card.Name}」");
        }
        catch (Exception ex)
        {
            RadioLog.Warn($"在线场景套装安装失败：{card.Name}", ex);
            StatusText = $"安装失败：{FriendlyError.Format(ex)}";
            (Application.Current?.MainWindow as MainWindow)?.ShowToast(StatusText);
        }
        finally
        {
            card.IsInstalling = false;
            if (tempPath is not null)
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch (IOException) { }
            }
        }
    }

    public void SyncInstalledStates()
    {
        var existingWorks = _runtime.Library.GetWorks();
        var indexChanged = false;

        foreach (var card in _allCards)
        {
            if (_installedIndex.TryGetValue(card.Id, out var rec))
            {
                var stillExists = ResolveInstalledWorkIds(card).Count > 0;
                if (!stillExists && existingWorks.Count >= 0)
                {
                    _installedIndex.Remove(card.Id);
                    indexChanged = true;
                    card.IsInstalled = false;
                    card.HasUpdate = false;
                    continue;
                }

                card.IsInstalled = true;
                card.HasUpdate = !string.IsNullOrWhiteSpace(card.Entry.Sha256) && !string.IsNullOrWhiteSpace(rec.Sha256)
                    ? !string.Equals(card.Entry.Sha256.Trim(), rec.Sha256.Trim(), StringComparison.OrdinalIgnoreCase)
                    : !string.IsNullOrWhiteSpace(card.Entry.Version) &&
                      !string.Equals(card.Entry.Version.Trim(), rec.Version.Trim(), StringComparison.OrdinalIgnoreCase);
            }
            else
            {
                card.IsInstalled = false;
                card.HasUpdate = false;
            }
        }

        if (indexChanged)
            SaveInstalledIndex(_installedIndex);
    }

    private async Task LoadAsync()
    {
        IsLoading = true;
        HasError = false;
        ErrorText = "";
        StatusText = "正在加载在线场景…";

        try
        {
            var mirrors = new[] { _runtime.Settings.PluginMirror, PluginMirror.JsDelivr, PluginMirror.GhProxy, PluginMirror.GitHub }
                .Distinct()
                .ToArray();

            string? json = null;
            var gotNotFound = false;
            Exception? lastError = null;

            foreach (var mirror in mirrors)
            {
                var url = PluginCatalog.BuildRawUrl(mirror, FeedRepository, FeedBranch, FeedPath);
                var sigUrl = PluginCatalog.BuildRawUrl(mirror, FeedRepository, FeedBranch, FeedSigPath);
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, url);
                    request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
                    using var response = await Http.SendAsync(request);
                    if (response.StatusCode == HttpStatusCode.NotFound)
                    {
                        gotNotFound = true;
                        continue;
                    }
                    response.EnsureSuccessStatusCode();
                    var candidateJson = await response.Content.ReadAsStringAsync();

                    using var sigRequest = new HttpRequestMessage(HttpMethod.Get, sigUrl);
                    sigRequest.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
                    using var sigResponse = await Http.SendAsync(sigRequest);
                    if (!sigResponse.IsSuccessStatusCode)
                    {
                        lastError = new InvalidDataException("缺少在线场景清单签名");
                        RadioLog.Warn($"在线场景线路 {mirror} 缺少签名文件：{sigUrl}");
                        continue;
                    }
                    var sigText = await sigResponse.Content.ReadAsStringAsync();
                    if (!PluginManifestSignature.Verify(candidateJson, sigText))
                    {
                        lastError = new InvalidDataException("在线场景清单签名验证失败");
                        RadioLog.Warn($"在线场景线路 {mirror} 清单签名验证失败：{url}");
                        continue;
                    }

                    json = candidateJson;
                    break;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    RadioLog.Warn($"在线场景套装线路 {mirror} 拉取失败，尝试下一线路：{url}", ex);
                }
            }

            if (json is null)
            {
                if (gotNotFound && lastError is null)
                {
                    _allCards.Clear();
                    RebuildTagFilters();
                    ApplyFilter();
                    _loaded = true;
                    StatusText = "共 0 套";
                    return;
                }
                throw lastError ?? new HttpRequestException("所有在线场景套装线路均不可用");
            }

            var feed = JsonSerializer.Deserialize<ScenePackFeed>(json, JsonOptions);
            _allCards.Clear();
            foreach (var entry in (feed?.Items ?? []).Where(e => !string.IsNullOrWhiteSpace(e.Id)))
                _allCards.Add(new ScenePackCard(entry));

            SyncInstalledStates();
            RebuildTagFilters();
            ApplyFilter();
            _loaded = true;
            StatusText = $"共 {_allCards.Count} 套";
        }
        catch (Exception ex)
        {
            HasError = true;
            ErrorText = $"加载在线场景失败：{FriendlyError.Format(ex)}";
            StatusText = "加载失败";
            ApplyFilter();
        }
        finally
        {
            IsLoading = false;
        }
    }

    private void RebuildTagFilters()
    {
        var previous = SelectedTag;
        TagFilters.Clear();
        TagFilters.Add(AllTag);
        var topTags = _allCards
            .SelectMany(c => c.Tags)
            .GroupBy(t => t, StringComparer.OrdinalIgnoreCase)
            .Where(g => _allCards.Count <= 1 || g.Count() < _allCards.Count)
            .OrderByDescending(g => g.Count())
            .Take(MaxFilterTags)
            .Select(g => g.First());
        foreach (var tag in topTags)
            TagFilters.Add(tag);

        SelectedTag = TagFilters.Contains(previous) ? previous : AllTag;
    }

    private void ApplyFilter()
    {
        var tag = string.IsNullOrWhiteSpace(SelectedTag) ? AllTag : SelectedTag;
        var terms = (SearchQuery ?? "")
            .Split([' ', '\t', '　'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var filtered = _allCards.Where(card =>
        {
            if (tag != AllTag && !card.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase))
                return false;

            if (terms.Length == 0) return true;
            foreach (var term in terms)
            {
                var hit =
                    card.Name.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    card.Description.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    card.AuthorLine.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    card.Tags.Any(t => t.Contains(term, StringComparison.OrdinalIgnoreCase));
                if (!hit) return false;
            }
            return true;
        }).ToList();

        Cards.Clear();
        foreach (var card in filtered)
        {
            Cards.Add(card);
            _ = LoadCoverAsync(card);
        }

        IsEmpty = Cards.Count == 0 && !IsLoading && !HasError;
        EmptyText = _allCards.Count == 0
            ? "暂无在线场景"
            : tag != AllTag && terms.Length == 0
                ? $"暂无「{tag}」分类场景"
                : "没有找到匹配的在线场景";
    }

    private async Task LoadCoverAsync(ScenePackCard card)
    {
        if (card.HasCover) return;
        var coverUrl = card.Entry.Cover?.Trim();
        if (string.IsNullOrWhiteSpace(coverUrl)) return;
        if (!Uri.TryCreate(coverUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)) return;
        if (!_loadingCovers.Add(card.Id)) return;

        try
        {
            var bytes = await DownloadBytesWithFallbackAsync(coverUrl, 8L * 1024 * 1024);
            using var ms = new MemoryStream(bytes);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = 420;
            bitmap.StreamSource = ms;
            bitmap.EndInit();
            bitmap.Freeze();

            card.Cover = bitmap;
            card.HasCover = true;
        }
        catch (Exception ex)
        {
            RadioLog.Info($"场景套装封面加载跳过：{card.Name}（{ex.Message}）");
        }
        finally
        {
            _loadingCovers.Remove(card.Id);
        }
    }

    private async Task DownloadPackageWithFallbackAsync(string url, string destinationPath, string expectedSha256, long maxBytes)
    {
        var candidates = PluginCatalog.BuildMirrorCandidateUrls(url, _runtime.Settings.PluginMirror);
        Exception? lastError = null;

        foreach (var candidate in candidates)
        {
            if (!Uri.TryCreate(candidate, UriKind.Absolute, out var candidateUri)) continue;
            try
            {
                var actualSha256 = await DownloadFileWithLimitAndSha256Async(candidateUri, destinationPath, maxBytes);
                if (!string.IsNullOrEmpty(expectedSha256) &&
                    !string.Equals(actualSha256, expectedSha256, StringComparison.Ordinal))
                {
                    lastError = new InvalidDataException("套装校验未通过（SHA-256 不一致）");
                    RadioLog.Warn($"场景套装线路 SHA-256 不一致，尝试下一线路：{candidate}");
                    continue;
                }
                return;
            }
            catch (Exception ex)
            {
                lastError = ex;
                RadioLog.Warn($"场景套装下载失败，尝试下一线路：{candidate}", ex);
            }
        }

        throw lastError ?? new HttpRequestException("所有场景套装下载线路均不可用");
    }

    private async Task<byte[]> DownloadBytesWithFallbackAsync(string url, long maxBytes)
    {
        var candidates = PluginCatalog.BuildMirrorCandidateUrls(url, _runtime.Settings.PluginMirror);
        Exception? lastError = null;

        foreach (var candidate in candidates)
        {
            if (!Uri.TryCreate(candidate, UriKind.Absolute, out var candidateUri)) continue;
            try
            {
                return await DownloadBytesWithLimitAsync(candidateUri, maxBytes);
            }
            catch (Exception ex)
            {
                lastError = ex;
            }
        }

        throw lastError ?? new HttpRequestException("所有下载线路均不可用");
    }

    private static async Task<string> DownloadFileWithLimitAndSha256Async(Uri uri, string destinationPath, long maxBytes)
    {
        using var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is { } len && len > maxBytes)
            throw new InvalidOperationException("文件体积超过限制");

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var stream = await response.Content.ReadAsStreamAsync();
        await using var output = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None);
        var buffer = new byte[64 * 1024];
        long total = 0;
        while (true)
        {
            var read = await stream.ReadAsync(buffer);
            if (read <= 0) break;
            total += read;
            if (total > maxBytes) throw new InvalidOperationException("文件体积超过限制");
            hasher.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read));
        }
        return Convert.ToHexStringLower(hasher.GetHashAndReset());
    }

    private static async Task<byte[]> DownloadBytesWithLimitAsync(Uri uri, long maxBytes)
    {
        using var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is { } len && len > maxBytes)
            throw new InvalidOperationException("文件体积超过限制");

        await using var stream = await response.Content.ReadAsStreamAsync();
        using var ms = new MemoryStream();
        var buffer = new byte[64 * 1024];
        long total = 0;
        while (true)
        {
            var read = await stream.ReadAsync(buffer);
            if (read <= 0) break;
            total += read;
            if (total > maxBytes) throw new InvalidOperationException("文件体积超过限制");
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }

    private static Dictionary<string, InstalledRecord> LoadInstalledIndex()
    {
        try
        {
            if (!File.Exists(InstalledIndexPath)) return new(StringComparer.OrdinalIgnoreCase);
            var json = File.ReadAllText(InstalledIndexPath);
            return JsonSerializer.Deserialize<Dictionary<string, InstalledRecord>>(json, JsonOptions)
                   ?? new(StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static void SaveInstalledIndex(Dictionary<string, InstalledRecord> index)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.Root);
            File.WriteAllText(InstalledIndexPath, JsonSerializer.Serialize(index, JsonOptions));
        }
        catch (Exception ex)
        {
            RadioLog.Warn("保存场景套装安装记录失败", ex);
        }
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("DimensionalRadio/1.4");
        return client;
    }
}
