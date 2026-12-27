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
using DimensionalRadio.Core.Show;
using DimensionalRadio.Core.Storage;

namespace DimensionalRadio.App.ViewModels;

public sealed class ShowPlazaFeed
{
    [JsonPropertyName("items")] public List<ShowPlazaEntry> Items { get; set; } = [];
}

public sealed class ShowPlazaEntry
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
    [JsonPropertyName("tags")] public List<string> Tags { get; set; } = [];
    [JsonPropertyName("requiresPlugins")] public List<string> RequiresPlugins { get; set; } = [];
}

public sealed record DetailInfoRow(string Label, string Value);

public sealed partial class ShowPlazaCard : ObservableObject
{
    public ShowPlazaCard(ShowPlazaEntry entry)
    {
        Entry = entry;
        Tags = entry.Tags.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).ToList();
        AuthorLine = BuildAuthorLine(entry.Author, entry.Version, entry.Date);
        DateText = entry.Date?.Trim() ?? "";
        SizeText = FormatSize(entry.Size);
        var reqList = entry.RequiresPlugins.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        RequiresText = reqList.Count > 0 ? $"需插件：{string.Join("、", reqList)}" : "";
        RequiresListText = reqList.Count > 0 ? string.Join("、", reqList) : "无需额外插件";
    }

    public ShowPlazaEntry Entry { get; }
    public string Id => Entry.Id;
    public string Name => string.IsNullOrWhiteSpace(Entry.Name) ? Entry.Id : Entry.Name;
    public string Description => Entry.Description?.Trim() ?? "";
    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);
    public string AuthorLine { get; }
    public bool HasAuthorLine => !string.IsNullOrWhiteSpace(AuthorLine);
    public string DateText { get; }
    public bool HasDate => !string.IsNullOrWhiteSpace(DateText);
    public string SizeText { get; }
    public bool HasSize => !string.IsNullOrWhiteSpace(SizeText);
    public string RequiresText { get; }
    public string RequiresListText { get; }
    public bool HasRequires => !string.IsNullOrWhiteSpace(RequiresText);
    public IReadOnlyList<string> Tags { get; }
    public bool HasTags => Tags.Count > 0;
    public string? InstalledPresetId { get; set; }

    [ObservableProperty] private BitmapImage? _cover;
    [ObservableProperty] private bool _hasCover;
    [ObservableProperty] private bool _isInstalling;
    [ObservableProperty] private bool _isInstalled;
    [ObservableProperty] private bool _hasUpdate;
    [ObservableProperty] private string _missingPluginsText = "";

    public bool HasMissingPlugins => !string.IsNullOrWhiteSpace(MissingPluginsText);
    public string PluginBadgeText => HasMissingPlugins ? $"缺插件：{MissingPluginsText}" : RequiresText;
    public bool HasPluginBadge => !string.IsNullOrWhiteSpace(PluginBadgeText);

    public string ActionText => IsInstalling ? "安装中" : HasUpdate ? "更新" : IsInstalled ? "使用" : "安装";
    public bool CanClickAction => !IsInstalling;

    partial void OnIsInstallingChanged(bool value)
    {
        OnPropertyChanged(nameof(ActionText));
        OnPropertyChanged(nameof(CanClickAction));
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
            rows.Add(new("配套插件", HasMissingPlugins ? $"{RequiresListText}（缺：{MissingPluginsText}）" : RequiresListText));
            if (HasSize)
                rows.Add(new("大小", SizeText));
            rows.Add(new("状态", HasUpdate ? "有可用更新" : IsInstalled ? "已安装" : "未安装"));
            rows.Add(new("编号", Id));
            return rows;
        }
    }

    partial void OnIsInstalledChanged(bool value)
    {
        OnPropertyChanged(nameof(ActionText));
        OnPropertyChanged(nameof(InfoRows));
    }

    partial void OnHasUpdateChanged(bool value)
    {
        OnPropertyChanged(nameof(ActionText));
        OnPropertyChanged(nameof(InfoRows));
    }

    partial void OnMissingPluginsTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasMissingPlugins));
        OnPropertyChanged(nameof(PluginBadgeText));
        OnPropertyChanged(nameof(HasPluginBadge));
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

    private static string FormatSize(long bytes)
    {
        if (bytes <= 0) return "";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.#} KB";
        return $"{bytes / (1024.0 * 1024.0):0.#} MB";
    }
}

/// <summary>演出广场：拉取在线 .drshow 演出套装清单，支持筛选、搜索与一键安装/启用。</summary>
public sealed partial class ShowPlazaViewModel : ObservableObject
{
    private const string FeedRepository = "DimensionalRadio/DimensionalRadio-Shows";
    private const string FeedBranch = "main";
    private const string FeedPath = "shows.json";
    private const string FeedSigPath = "shows.json.sig";
    private const string AllTag = "全部";
    private const int MaxFilterTags = 6;
    private const long MaxPackageBytes = 128L * 1024 * 1024;
    private const string SubmitIssueUrl =
        "https://github.com/DimensionalRadio/DimensionalRadio-Shows/issues/new?title=%5B%E6%BC%94%E5%87%BA%E6%8A%95%E7%A8%BF%5D%20&body=%E8%AF%B7%E9%99%84%E4%B8%8A%20.drshow%20%E6%96%87%E4%BB%B6%E9%93%BE%E6%8E%A5%E3%80%81%E9%A2%84%E8%A7%88%E5%B0%81%E9%9D%A2%E4%B8%8E%E7%AE%80%E4%BB%8B%E3%80%82";

    private sealed record InstalledRecord(string PresetId, string Version, string Sha256);

    private static readonly HttpClient Http = CreateClient();
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static string InstalledIndexPath => Path.Combine(AppPaths.Root, "show-plaza-installed.json");

    private readonly RadioRuntime _runtime;
    private readonly ShowViewModel _show;
    private readonly List<ShowPlazaCard> _allCards = [];
    private readonly Dictionary<string, InstalledRecord> _installedIndex = LoadInstalledIndex();
    private readonly HashSet<string> _loadingCovers = new(StringComparer.OrdinalIgnoreCase);
    private bool _loaded;
    private Task _loadTask = Task.CompletedTask;

    public ShowPlazaViewModel(RadioRuntime runtime, ShowViewModel show)
    {
        _runtime = runtime;
        _show = show;
        TagFilters.Add(AllTag);
    }

    public ObservableCollection<ShowPlazaCard> Cards { get; } = [];
    public ObservableCollection<string> TagFilters { get; } = [];

    [ObservableProperty] private string _selectedTag = AllTag;
    [ObservableProperty] private string _searchQuery = "";
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _hasError;
    [ObservableProperty] private string _errorText = "";
    [ObservableProperty] private bool _isEmpty;
    [ObservableProperty] private string _emptyText = "暂无在线演出套装";
    [ObservableProperty] private ShowPlazaCard? _selectedCard;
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
    private void OpenDrawer(ShowPlazaCard? card)
    {
        if (card is null) return;
        SelectedCard = card;
        IsDrawerOpen = true;
    }

    [RelayCommand]
    private void CloseDrawer() => IsDrawerOpen = false;

    [RelayCommand]
    private Task InstallOrUseSelectedAsync() => InstallOrUseAsync(SelectedCard);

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
    private async Task InstallOrUseAsync(ShowPlazaCard? card)
    {
        if (card is null || card.IsInstalling) return;

        // 已安装且无更新时直接切回「我的演出」并启用该套装
        if (card.IsInstalled && !card.HasUpdate && !string.IsNullOrWhiteSpace(card.InstalledPresetId))
        {
            _show.ActivateInstalledPresetFromPlaza(card.InstalledPresetId);
            (Application.Current.MainWindow as MainWindow)?.ShowToast($"已切换至「{card.Name}」");
            return;
        }

        var url = card.Entry.Download?.Trim() ?? "";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            StatusText = "下载地址无效";
            return;
        }

        var missingBefore = _show.GetMissingShowPlugins(card.Entry.RequiresPlugins);
        if (missingBefore.Count > 0)
        {
            var proceed = ConfirmWindow.Show(
                Application.Current.MainWindow,
                "缺少配套插件",
                $"「{card.Name}」包含 {string.Join("、", missingBefore)} 模块，当前尚未安装或启用。仍可继续安装，缺失模块会先显示占位提示，在插件中心安装对应插件后自动生效。",
                "继续安装");
            if (!proceed) return;
        }

        var isUpgrade = card.IsInstalled && card.HasUpdate && !string.IsNullOrWhiteSpace(card.InstalledPresetId);
        card.IsInstalling = true;
        string? tempPath = null;
        try
        {
            StatusText = isUpgrade ? $"正在更新「{card.Name}」…" : $"正在下载「{card.Name}」…";
            tempPath = Path.Combine(Path.GetTempPath(), $"drshow-plaza-{Guid.NewGuid():N}.drshow");

            var expectedSha256 = card.Entry.Sha256?.Trim().ToLowerInvariant() ?? "";
            var bytes = await DownloadPackageWithFallbackAsync(url, expectedSha256, MaxPackageBytes);
            await File.WriteAllBytesAsync(tempPath, bytes);

            var presetName = _show.ImportCustomPresetFromFile(tempPath, isUpgrade ? card.InstalledPresetId : null);
            var presetId = _show.ActivePresetId;
            _installedIndex[card.Id] = new InstalledRecord(presetId, card.Entry.Version ?? "", expectedSha256);
            SaveInstalledIndex(_installedIndex);
            SyncInstalledStates();
            IsDrawerOpen = false;
            _show.SwitchToMyShowsTab();

            var verb = isUpgrade ? "已更新" : "已安装";
            StatusText = $"{verb}「{presetName}」";
            var missingAfter = missingBefore.Count == 0 ? _show.GetMissingShowPlugins(_show.Scene) : [];
            if (missingAfter.Count > 0)
                (Application.Current.MainWindow as MainWindow)?.ShowToast($"{verb}「{presetName}」，缺少插件：{string.Join("、", missingAfter)}");
            else
                (Application.Current.MainWindow as MainWindow)?.ShowToast($"{verb}并启用「{presetName}」");
        }
        catch (Exception ex)
        {
            RadioLog.Warn($"演出广场安装失败：{card.Name}", ex);
            StatusText = $"安装失败：{FriendlyError.Format(ex)}";
            (Application.Current.MainWindow as MainWindow)?.ShowToast(StatusText);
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

    /// <summary>同步在线卡片的配套插件缺失提示。</summary>
    public void SyncPluginStates()
    {
        foreach (var card in _allCards)
        {
            var missing = _show.GetMissingShowPlugins(card.Entry.RequiresPlugins);
            card.MissingPluginsText = missing.Count > 0 ? string.Join("、", missing) : "";
        }
    }

    /// <summary>同步在线卡片与本地自定义套装的安装状态（删除本地演出后自动复位）。</summary>
    public void SyncInstalledStates()
    {
        var presetIds = _show.Presets.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        var dirty = false;

        foreach (var card in _allCards)
        {
            if (_installedIndex.TryGetValue(card.Id, out var rec) && presetIds.Contains(rec.PresetId))
            {
                card.InstalledPresetId = rec.PresetId;
                card.IsInstalled = true;
                card.HasUpdate = !string.IsNullOrWhiteSpace(card.Entry.Sha256) && !string.IsNullOrWhiteSpace(rec.Sha256)
                    ? !string.Equals(card.Entry.Sha256.Trim(), rec.Sha256.Trim(), StringComparison.OrdinalIgnoreCase)
                    : !string.IsNullOrWhiteSpace(card.Entry.Version) &&
                      !string.Equals(card.Entry.Version.Trim(), rec.Version.Trim(), StringComparison.OrdinalIgnoreCase);
            }
            else
            {
                if (_installedIndex.Remove(card.Id)) dirty = true;
                card.InstalledPresetId = null;
                card.IsInstalled = false;
                card.HasUpdate = false;
            }
        }

        if (dirty) SaveInstalledIndex(_installedIndex);
    }

    private async Task LoadAsync()
    {
        IsLoading = true;
        HasError = false;
        ErrorText = "";
        StatusText = "正在加载演出广场…";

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
                        lastError = new InvalidDataException("缺少演出广场清单签名");
                        RadioLog.Warn($"演出广场线路 {mirror} 缺少签名文件：{sigUrl}");
                        continue;
                    }
                    var sigText = await sigResponse.Content.ReadAsStringAsync();
                    if (!PluginManifestSignature.Verify(candidateJson, sigText))
                    {
                        lastError = new InvalidDataException("演出广场清单签名验证失败");
                        RadioLog.Warn($"演出广场线路 {mirror} 清单签名验证失败：{url}");
                        continue;
                    }

                    json = candidateJson;
                    break;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    RadioLog.Warn($"演出广场线路 {mirror} 拉取失败，尝试下一线路：{url}", ex);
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
                throw lastError ?? new HttpRequestException("所有演出广场线路均不可用");
            }

            var feed = JsonSerializer.Deserialize<ShowPlazaFeed>(json, JsonOptions);
            _allCards.Clear();
            foreach (var entry in (feed?.Items ?? []).Where(e => !string.IsNullOrWhiteSpace(e.Id)))
                _allCards.Add(new ShowPlazaCard(entry));

            SyncInstalledStates();
            SyncPluginStates();
            RebuildTagFilters();
            ApplyFilter();
            _loaded = true;
            StatusText = $"共 {_allCards.Count} 套";
        }
        catch (Exception ex)
        {
            HasError = true;
            ErrorText = $"加载演出广场失败：{FriendlyError.Format(ex)}";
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
            ? "暂无在线演出套装"
            : tag != AllTag && terms.Length == 0
                ? $"暂无「{tag}」分类演出"
                : "没有找到匹配的演出套装";
    }

    private async Task LoadCoverAsync(ShowPlazaCard card)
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
            RadioLog.Info($"演出广场封面加载跳过：{card.Name}（{ex.Message}）");
        }
        finally
        {
            _loadingCovers.Remove(card.Id);
        }
    }

    private async Task<byte[]> DownloadPackageWithFallbackAsync(string url, string expectedSha256, long maxBytes)
    {
        var candidates = PluginCatalog.BuildMirrorCandidateUrls(url, _runtime.Settings.PluginMirror);
        Exception? lastError = null;

        foreach (var candidate in candidates)
        {
            if (!Uri.TryCreate(candidate, UriKind.Absolute, out var candidateUri)) continue;
            try
            {
                var bytes = await DownloadBytesWithLimitAsync(candidateUri, maxBytes);
                if (!string.IsNullOrEmpty(expectedSha256))
                {
                    var actualSha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
                    if (!string.Equals(actualSha256, expectedSha256, StringComparison.Ordinal))
                    {
                        lastError = new InvalidDataException("演出包校验未通过（SHA-256 不一致）");
                        RadioLog.Warn($"演出包线路 SHA-256 不一致，尝试下一线路：{candidate}");
                        continue;
                    }
                }
                return bytes;
            }
            catch (Exception ex)
            {
                lastError = ex;
                RadioLog.Warn($"演出包下载失败，尝试下一线路：{candidate}", ex);
            }
        }

        throw lastError ?? new HttpRequestException("所有演出包下载线路均不可用");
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
            RadioLog.Warn("保存演出广场安装记录失败", ex);
        }
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("DimensionalRadio/1.4");
        return client;
    }
}
