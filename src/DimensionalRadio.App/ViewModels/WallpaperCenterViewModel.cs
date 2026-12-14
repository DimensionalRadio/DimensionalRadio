using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DimensionalRadio.App.Views;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Netdisk;
using DimensionalRadio.Core.Models;
using DimensionalRadio.Core.Plugins;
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

    /// <summary>视频文件 MD5；视频必填，下载完对不上就丢弃这次文件。</summary>
    [JsonPropertyName("md5")] public string Md5 { get; set; } = string.Empty;

    [JsonPropertyName("kind")] public string Kind { get; set; } = "video";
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
    public bool HasTags => Entry.Tags.Count > 0;

    public string SizeText => Entry.SizeBytes > 0 ? $"{Entry.SizeBytes / 1048576.0:0.#} MB" : string.Empty;

    public string KindText => Entry.Kind switch
    {
        "image" => "图片",
        "web" => "网页",
        _ => "视频"
    };

    [ObservableProperty] private ImageSource? _thumbnail;
    [ObservableProperty] private bool _isDownloading;
    [ObservableProperty] private bool _isDownloaded;
    [ObservableProperty] private bool _isDesktop;

    /// <summary>下载落盘的位置，重新下载时直接覆盖这一份。</summary>
    public string? LocalPath { get; set; }

    public bool CanDownload => !IsDownloading && !string.IsNullOrWhiteSpace(Entry.Download);
    public bool CanSetDesktop => !IsDownloading;

    public string DownloadText => IsDownloading ? "下载中" : IsDownloaded ? "重下" : "下载";

    public string DesktopText => IsDesktop ? "退出桌面" : "设为桌面";

    partial void OnIsDownloadingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanDownload));
        OnPropertyChanged(nameof(CanSetDesktop));
        OnPropertyChanged(nameof(DownloadText));
    }

    partial void OnIsDownloadedChanged(bool value) => OnPropertyChanged(nameof(DownloadText));

    partial void OnIsDesktopChanged(bool value) => OnPropertyChanged(nameof(DesktopText));
}

/// <summary>壁纸中心：在线仓库挑壁纸，本地地址看下载目录里已经落盘的视频和场景。</summary>
public sealed partial class WallpaperCenterViewModel : ObservableObject
{
    private const string FeedRepository = "Gorden-86/Dimensional-Radio-wallpaper";
    private const string FeedBranch = "main";
    private const string FeedPath = "wallpapers.json";

    private const string OnlineSection = "在线壁纸";
    private const string LocalSection = "本地壁纸";
    private const string AllTag = "全部";

    private static readonly HttpClient Http = CreateClient();
    private static readonly HttpClient DownloadHttp = CreateDownloadClient();
    private static readonly SemaphoreSlim ThumbnailGate = new(4, 4);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private sealed record DownloadedWallpaperRecord(string Path, string? Md5);

    private static string DownloadIndexPath => Path.Combine(AppPaths.Root, "wallpaper-downloads.json");

    private readonly RadioRuntime _runtime;
    private readonly DownloadCenter _downloads;
    private readonly PluginHost _plugins;
    private readonly QqShareClient _qq = new();
    private readonly List<WallpaperCard> _allWallpapers = [];
    private readonly object _indexLock = new();
    private readonly Dictionary<string, DownloadedWallpaperRecord> _downloadIndex = LoadDownloadIndex();
    private CancellationTokenSource _localCts = new();

    public WallpaperCenterViewModel(RadioRuntime runtime, DownloadCenter downloads, PluginHost plugins)
    {
        _runtime = runtime;
        _downloads = downloads;
        _plugins = plugins;
        _runtime.SettingsChanged += (_, _) => Application.Current?.Dispatcher.BeginInvoke(RefreshDesktopFlags);
        _ = LoadOnlineAsync();
    }

    public ObservableCollection<WallpaperCard> Wallpapers { get; } = [];
    public ObservableCollection<VideoItemVm> LocalVideos { get; } = [];
    public IReadOnlyList<string> Sections { get; } = [OnlineSection, LocalSection];
    public IReadOnlyList<string> TagFilters { get; } = [AllTag, "推荐", "4K", "经典"];

    [ObservableProperty] private string _selectedSection = OnlineSection;
    [ObservableProperty] private string _selectedTag = AllTag;
    [ObservableProperty] private string _statusText = string.Empty;
    [ObservableProperty] private string _localSummary = "下载目录为空";
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _isLocalLoading;

    public bool IsOnlineTab => SelectedSection == OnlineSection;
    public bool IsLocalTab => SelectedSection == LocalSection;
    public bool IsEmpty => Wallpapers.Count == 0 && !IsLoading;
    public bool IsLocalEmpty => LocalVideos.Count == 0 && !IsLocalLoading;
    public string EmptyText => _allWallpapers.Count == 0 ? "暂无壁纸" : "这个标签下暂无壁纸";
    public string LocalFolder => _runtime.Settings.VideoDirectory;

    partial void OnSelectedSectionChanged(string value)
    {
        OnPropertyChanged(nameof(IsOnlineTab));
        OnPropertyChanged(nameof(IsLocalTab));
        StatusText = IsLocalTab ? LocalSummary : OnlineSummary;
        if (IsLocalTab) _ = RefreshLocalAsync();
    }

    partial void OnSelectedTagChanged(string value) => ApplyFilter();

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
    private Task RefreshAsync() => IsLocalTab ? RefreshLocalAsync() : LoadOnlineAsync();

    [RelayCommand]
    private void OpenSubmit()
    {
        var win = new WallpaperSubmitWindow { Owner = Application.Current?.MainWindow };
        win.ShowDialog();
    }

    /// <summary>不在下载目录里的视频、图片，直接挑一个设成桌面。</summary>
    [RelayCommand]
    private async Task PickDefaultSceneAsync()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选桌面壁纸",
            Filter = "视频|*.mp4;*.webm;*.mkv;*.mov;*.avi;*.wmv|图片|*.jpg;*.jpeg;*.png;*.webp;*.bmp;*.gif|网页|*.html;*.htm|所有文件|*.*"
        };

        if (dialog.ShowDialog() != true) return;

        var type = Path.GetExtension(dialog.FileName).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" or ".png" or ".webp" or ".bmp" or ".gif" => SceneResourceType.Image,
            ".html" or ".htm" => SceneResourceType.Web,
            _ => SceneResourceType.Video
        };

        var title = Path.GetFileNameWithoutExtension(dialog.FileName);
        var error = await _runtime.SetDefaultSceneAsync(dialog.FileName, type, title);
        StatusText = error ?? $"已把「{title}」设为桌面";
        RefreshDesktopFlags();
    }

    private async Task LoadOnlineAsync()
    {
        if (IsLoading) return;

        IsLoading = true;
        StatusText = "正在拉取…";
        OnPropertyChanged(nameof(IsEmpty));

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, FeedUrl);
            request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
            using var response = await Http.SendAsync(request);
            response.EnsureSuccessStatusCode();

            var json = await response.Content.ReadAsStringAsync();
            var document = JsonSerializer.Deserialize<WallpaperFeedDocument>(json, JsonOptions);
            var items = document?.Items ?? [];

            var activeDownloads = _allWallpapers
                .Where(card => card.IsDownloading)
                .ToDictionary(card => IndexKey(card.Entry), StringComparer.OrdinalIgnoreCase);

            _allWallpapers.Clear();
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

            foreach (var card in _allWallpapers) _ = LoadThumbnailAsync(card);
        }
        catch (Exception exception)
        {
            RadioLog.Warn($"拉取壁纸仓库失败：{FeedUrl}", exception);
            StatusText = exception switch
            {
                TaskCanceledException => "连接超时",
                HttpRequestException => "连不上仓库",
                JsonException => "仓库 JSON 格式不对",
                _ => exception.Message
            };
        }
        finally
        {
            IsLoading = false;
            OnPropertyChanged(nameof(IsEmpty));
        }
    }

    /// <summary>标签只做筛选，不改仓库里的原始顺序；4K 没打标签时按分辨率兜底。</summary>
    private void ApplyFilter()
    {
        Wallpapers.Clear();
        foreach (var card in _allWallpapers.Where(card => MatchesTag(card.Entry, SelectedTag)))
            Wallpapers.Add(card);

        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(EmptyText));
    }

    private static bool MatchesTag(WallpaperEntry entry, string tag)
    {
        if (tag == AllTag) return true;
        if (entry.Tags.Any(value => string.Equals(value, tag, StringComparison.OrdinalIgnoreCase))) return true;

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

        OnPropertyChanged(nameof(LocalFolder));
        IsLocalLoading = true;
        StatusText = "正在扫描下载目录…";
        OnPropertyChanged(nameof(IsLocalEmpty));

        try
        {
            var list = await Task.Run(() => VideoDirectoryScanner.Scan(_runtime), token);
            if (token.IsCancellationRequested) return;

            LocalVideos.Clear();
            foreach (var item in list) LocalVideos.Add(item);
            RestoreDownloadedStates();
            RefreshDesktopFlags();

            LocalSummary = list.Count == 0
                ? "下载目录里还没有视频"
                : $"共 {list.Count} 个视频 · 总占用 {FormatBytes(list.Sum(item => item.Bytes))}";
            StatusText = LocalSummary;

            VideoDirectoryScanner.LoadMetadata(LocalVideos, Application.Current?.Dispatcher, token);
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

    /// <summary>点封面看动态壁纸。视频优先播正片，QQ 分享先换直链。</summary>
    [RelayCommand]
    private async Task OpenPreviewAsync(WallpaperCard? card)
    {
        if (card is null) return;

        var entry = card.Entry;
        var isVideo = !string.Equals(entry.Kind, "image", StringComparison.OrdinalIgnoreCase) &&
                      !string.Equals(entry.Kind, "web", StringComparison.OrdinalIgnoreCase);

        var url = string.IsNullOrWhiteSpace(entry.Preview) ? entry.Cover : entry.Preview;
        if (isVideo && string.IsNullOrWhiteSpace(entry.Preview)) url = entry.Download;
        if (string.IsNullOrWhiteSpace(url)) return;

        string? cookie = null;
        if (QqShareClient.IsSupported(url))
        {
            try
            {
                var file = await _qq.ParseAsync(url);
                url = file.Url;
                cookie = file.Cookie;
            }
            catch (Exception exception)
            {
                StatusText = exception.Message;
                return;
            }
        }

        if (!MpvLibrary.IsAvailable())
        {
            StatusText = "预览要 libmpv，去扩展中心装";
            return;
        }

        var window = new VideoPreviewWindow(url, null, _runtime, card.Title, loop: true, cookie: cookie)
        {
            Owner = Application.Current?.MainWindow
        };
        window.Show();
    }

    /// <summary>本地地址里的视频直接播磁盘文件，不再走网络解析。</summary>
    [RelayCommand]
    private void OpenLocalPreview(VideoItemVm? item)
    {
        if (item is null || item.IsBusy) return;

        if (!File.Exists(item.FullPath))
        {
            StatusText = "文件不存在";
            return;
        }

        if (!MpvLibrary.IsAvailable())
        {
            StatusText = "预览要 libmpv，去扩展中心装";
            return;
        }

        var window = new VideoPreviewWindow(item.FullPath, item.Resolution, _runtime, item.FileName, loop: true)
        {
            Owner = Application.Current?.MainWindow
        };
        window.Show();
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

        if (card.LocalPath is null || !File.Exists(card.LocalPath))
            await DownloadAsync(card);

        if (card.LocalPath is null || !File.Exists(card.LocalPath))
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

        var error = await _runtime.SetDefaultSceneAsync(card.LocalPath, type, card.Title);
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

        if (!File.Exists(item.FullPath))
        {
            StatusText = "文件不存在";
            return;
        }

        var title = item.BoundScenes.FirstOrDefault() ?? Path.GetFileNameWithoutExtension(item.FileName);
        var error = await _runtime.SetDefaultSceneAsync(item.FullPath, SceneResourceType.Video, title);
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
            var workName = await _runtime.AssignWallpaperToCurrentTrackAsync(item.FullPath, SceneResourceType.Video);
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

        _runtime.Library.UpdateScene(scene with { ResourcePath = item.FullPath, ResourceType = SceneResourceType.Video });
        StatusText = $"已绑定到「{scene.WorkName} · {scene.Name}」";
        await RefreshLocalAsync();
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
            card.IsDesktop = card.LocalPath is not null &&
                             string.Equals(card.LocalPath, path, StringComparison.OrdinalIgnoreCase);

        foreach (var item in LocalVideos)
            item.IsDesktop = string.Equals(item.FullPath, path, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>下载到壁纸目录。链接是 QQ 分享就先换成直链，再流式落盘。</summary>
    [RelayCommand]
    private async Task DownloadAsync(WallpaperCard? card)
    {
        if (card is null || card.IsDownloading) return;

        var entry = card.Entry;
        if (string.IsNullOrWhiteSpace(entry.Download))
        {
            StatusText = "这条没有下载地址";
            return;
        }

        var task = _downloads.Begin($"下载「{card.Title}」");
        var previousPath = card.LocalPath;
        card.IsDownloading = true;

        try
        {
            var source = await ResolveSourceAsync(entry);
            var folder = _runtime.Settings.VideoDirectory;
            Directory.CreateDirectory(folder);

            var progress = new Progress<double>(value => task.Progress = value);
            var path = await DownloadFileAsync(
                source.Url,
                source.FileName,
                source.Cookie,
                entry,
                folder,
                card.LocalPath,
                progress);

            if (previousPath is not null && !string.Equals(path, previousPath, StringComparison.OrdinalIgnoreCase))
                StatusText = $"原文件被占用，已另存为 {Path.GetFileName(path)}";

            card.LocalPath = path;
            card.IsDownloaded = true;
            var key = IndexKey(entry);
            if (!string.IsNullOrEmpty(key))
            {
                lock (_indexLock)
                {
                    _downloadIndex[key] = new DownloadedWallpaperRecord(path, NormalizeMd5(entry.Md5 ?? string.Empty));
                    SaveDownloadIndex();
                }
            }
            RefreshDesktopFlags();
            _downloads.Finish(task, "完成");
        }
        catch (QqShareException exception)
        {
            StatusText = exception.Message;
            _downloads.Finish(task, "失败", failed: true);
        }
        catch (TaskCanceledException)
        {
            StatusText = "下载超时";
            _downloads.Finish(task, "失败", failed: true);
        }
        catch (HttpRequestException)
        {
            StatusText = "下载失败，连接断了";
            _downloads.Finish(task, "失败", failed: true);
        }
        catch (Exception exception)
        {
            RadioLog.Warn($"壁纸下载失败：{entry.Title}", exception);
            StatusText = exception.Message;
            _downloads.Finish(task, "失败", failed: true);
        }
        finally
        {
            card.IsDownloading = false;
        }
    }

    /// <summary>QQ 分享先解析成直链和 Cookie，普通链接原样返回。</summary>
    private async Task<(string Url, string? FileName, string? Cookie)> ResolveSourceAsync(WallpaperEntry entry)
    {
        if (!QqShareClient.IsSupported(entry.Download)) return (entry.Download, null, null);

        var file = await _qq.ParseAsync(entry.Download);
        return (file.Url, file.FileName, file.Cookie);
    }

    private static async Task<string> DownloadFileAsync(
        string url,
        string? suggestedName,
        string? cookie,
        WallpaperEntry entry,
        string folder,
        string? existingPath,
        IProgress<double> progress)
    {
        var isVideo = !string.Equals(entry.Kind, "image", StringComparison.OrdinalIgnoreCase) &&
                      !string.Equals(entry.Kind, "web", StringComparison.OrdinalIgnoreCase);
        if (isVideo && string.IsNullOrWhiteSpace(entry.Md5))
        {
            RadioLog.Warn($"壁纸 {entry.Id} 缺少 MD5");
            throw new InvalidDataException("壁纸核验失败，请尝试重新下载");
        }

        var expectedMd5 = NormalizeMd5(entry.Md5 ?? string.Empty);
        if (!string.IsNullOrWhiteSpace(entry.Md5) && expectedMd5 is null)
        {
            RadioLog.Warn($"壁纸 {entry.Id} 的 MD5 格式不对：{entry.Md5}");
            throw new InvalidDataException("壁纸核验失败，请尝试重新下载");
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrWhiteSpace(cookie))
            request.Headers.TryAddWithoutValidation("Cookie", cookie);

        using var response = await DownloadHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"HTTP {(int)response.StatusCode}");

        const long MaxWallpaperBytes = 4L * 1024 * 1024 * 1024;
        if (response.Content.Headers.ContentLength is > MaxWallpaperBytes)
            throw new InvalidDataException("壁纸文件体积异常过大，已取消下载");

        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (entry.Kind != "web" && mediaType?.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) == true)
            throw new InvalidDataException("下载到的不是文件");

        var fileName = PickFileName(response, suggestedName, entry, url, response.RequestMessage?.RequestUri?.ToString() ?? url);
        var target = existingPath is not null && File.Exists(existingPath)
            ? existingPath
            : UniquePath(folder, fileName);
        var temp = target + "." + Guid.NewGuid().ToString("N")[..8] + ".part";

        try
        {
            var total = response.Content.Headers.ContentLength ?? entry.SizeBytes;
            await using var remote = await response.Content.ReadAsStreamAsync();
            using var md5 = expectedMd5 is null ? null : IncrementalHash.CreateHash(HashAlgorithmName.MD5);

            var buffer = new byte[81920];
            long copied = 0;

            // 先把手里的文件流关掉再 Move，Windows 不允许移动自己还开着的文件
            await using (var local = File.Create(temp))
            {
                int read;
                while ((read = await remote.ReadAsync(buffer.AsMemory())) > 0)
                {
                    copied += read;
                    if (copied > MaxWallpaperBytes)
                        throw new InvalidDataException("壁纸文件体积异常过大，已取消下载");

                    await local.WriteAsync(buffer.AsMemory(0, read));
                    md5?.AppendData(buffer, 0, read);
                    if (total > 0) progress.Report(Math.Clamp((double)copied / total, 0, 1));
                }
            }

            progress.Report(1);
            if (copied == 0) throw new InvalidDataException("下载内容为空");

            if (md5 is not null)
            {
                var actual = Convert.ToHexString(md5.GetHashAndReset()).ToLowerInvariant();
                if (!string.Equals(actual, expectedMd5, StringComparison.Ordinal))
                {
                    RadioLog.Warn($"壁纸 {entry.Id} MD5 不匹配：仓库 {expectedMd5}，实际 {actual}");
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

    private static bool IsValidMediaExtension(string? ext) =>
        !string.IsNullOrWhiteSpace(ext) &&
        ext.Length is >= 2 and <= 6 &&
        ext[0] == '.' &&
        ext.Skip(1).All(char.IsAsciiLetterOrDigit);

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

    /// <summary>从持久化索引和本地视频目录还原在线壁纸的「已下载」状态，同时认领历史版本留下的老文件。</summary>
    private void RestoreDownloadedStates()
    {
        if (_allWallpapers.Count == 0) return;

        var existingFiles = EnumerateVideoFiles();
        var dirty = false;

        lock (_indexLock)
        {
            foreach (var card in _allWallpapers)
            {
                if (card.IsDownloading) continue;

                var entry = card.Entry;
                var key = IndexKey(entry);
                var expectedMd5 = NormalizeMd5(entry.Md5 ?? string.Empty);

                if (!string.IsNullOrEmpty(key) && _downloadIndex.TryGetValue(key, out var rec))
                {
                    if (File.Exists(rec.Path))
                    {
                        var md5Matches = expectedMd5 is null || string.IsNullOrEmpty(rec.Md5) ||
                                         string.Equals(expectedMd5, rec.Md5, StringComparison.OrdinalIgnoreCase);
                        if (md5Matches)
                        {
                            card.LocalPath = rec.Path;
                            card.IsDownloaded = true;
                            continue;
                        }
                    }
                    else
                    {
                        _downloadIndex.Remove(key);
                        dirty = true;
                    }
                }

                var matched = FindExistingMatch(entry, existingFiles);
                if (matched is not null)
                {
                    card.LocalPath = matched;
                    card.IsDownloaded = true;
                    if (!string.IsNullOrEmpty(key))
                    {
                        _downloadIndex[key] = new DownloadedWallpaperRecord(matched, expectedMd5);
                        dirty = true;
                    }
                }
                else
                {
                    card.LocalPath = null;
                    card.IsDownloaded = false;
                }
            }

            if (dirty) SaveDownloadIndex();
        }
    }

    private List<(string FullPath, string Stem, long Size)> EnumerateVideoFiles()
    {
        var folder = _runtime.Settings.VideoDirectory;
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return [];

        try
        {
            return Directory.EnumerateFiles(folder)
                .Select(path =>
                {
                    try
                    {
                        var info = new FileInfo(path);
                        return (path, Path.GetFileNameWithoutExtension(path), info.Length);
                    }
                    catch
                    {
                        return (string.Empty, string.Empty, 0L);
                    }
                })
                .Where(item => !string.IsNullOrEmpty(item.Item1))
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    private static string? FindExistingMatch(WallpaperEntry entry, List<(string FullPath, string Stem, long Size)> files)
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
            if (entry.SizeBytes > 0 && file.Size != entry.SizeBytes) continue;
            if (MatchesStem(file.Stem, titleStem) || (!string.IsNullOrEmpty(idStem) && MatchesStem(file.Stem, idStem)))
                return file.FullPath;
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

    /// <summary>允许仓库里写大写、空格或连字符，最后都收成 32 位小写十六进制。</summary>
    private static string? NormalizeMd5(string value)
    {
        var compact = new string(value.Where(char.IsAsciiHexDigit).ToArray()).ToLowerInvariant();
        return compact.Length == 32 ? compact : null;
    }

    /// <summary>封面下到内存再解，别让 Image 自己拉 URL —— 换源和缓存都不受控。</summary>
    private static async Task LoadThumbnailAsync(WallpaperCard card)
    {
        if (string.IsNullOrWhiteSpace(card.Entry.Cover)) return;

        await ThumbnailGate.WaitAsync();
        try
        {
            var bytes = await Http.GetByteArrayAsync(card.Entry.Cover);

            using var stream = new MemoryStream(bytes);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 720;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();

            // 属性通知会直接摸到 Image 控件，必须回 UI 线程
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null) return;
            await dispatcher.InvokeAsync(() => card.Thumbnail = image);
        }
        catch
        {
            // 单张封面挂了就空着，别的照常显示
        }
        finally
        {
            ThumbnailGate.Release();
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
