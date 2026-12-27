using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using DimensionalRadio.App.ViewModels;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Storage;
using DimensionalRadio.Core.Wallpaper;
using DimensionalRadio.Plugins;

namespace DimensionalRadio.App.Views;

/// <summary>作品包全部场景详情列表窗：支持离线素材、B 站 BV 号与壁纸中心 wp: 三类来源的缩略图与逐条预览。</summary>
public partial class PackScenesDetailWindow : Window
{
    public sealed partial class SceneRowVm(
        string workName,
        string sceneName,
        string resourceType,
        IReadOnlyList<string> boundTrackTitles,
        string? assetEntry,
        string? sourceRef,
        double? offsetSeconds) : ObservableObject
    {
        public string WorkName { get; } = workName;
        public string SceneName { get; } = sceneName;
        public string ResourceType { get; } = resourceType;
        public string? AssetEntry { get; } = assetEntry;
        public string? SourceRef { get; } = sourceRef;

        public string ResourceTypeLabel => ResourceType.ToLowerInvariant() switch
        {
            "web" => "网页",
            "image" => "图片",
            _ => "视频"
        };

        public string BoundText => boundTrackTitles.Count > 0
            ? $"绑定：{string.Join("、", boundTrackTitles)}"
            : string.Empty;

        public bool HasBoundText => boundTrackTitles.Count > 0;

        public string Subtitle
        {
            get
            {
                var parts = new List<string> { ResourceTypeLabel };
                if (!string.IsNullOrWhiteSpace(AssetEntry))
                    parts.Add("离线素材");
                else if (!string.IsNullOrWhiteSpace(SourceRef))
                {
                    parts.Add(SourceRef.StartsWith(WorkPackService.WallpaperCenterRefPrefix, StringComparison.OrdinalIgnoreCase)
                        ? $"壁纸中心 {SourceRef[WorkPackService.WallpaperCenterRefPrefix.Length..]}"
                        : SourceRef.StartsWith("BV", StringComparison.OrdinalIgnoreCase)
                            ? $"B 站 {SourceRef}"
                            : SourceRef);
                }
                else
                    parts.Add("无来源引用");

                if (offsetSeconds is { } off) parts.Add($"偏移 {off:+0.0;-0.0;0.0}s");
                return string.Join(" · ", parts);
            }
        }

        [ObservableProperty] private ImageSource? _thumbnail;
        [ObservableProperty] private string? _extractedPath;
        [ObservableProperty] private string? _localPreviewPath;
        [ObservableProperty] private bool _canPreviewVideo;
        [ObservableProperty] private bool _isLoadingPreview;

        public IVideoPanelPlugin? MatchedPlugin { get; set; }
        public SourceVideo? MatchedVideo { get; set; }
        public WallpaperCard? MatchedWallpaperCard { get; set; }

        public string PreviewButtonText => IsLoadingPreview ? "加载中…" : "预览";
        public bool CanClickPreview => CanPreviewVideo && !IsLoadingPreview;

        partial void OnIsLoadingPreviewChanged(bool value) => OnPropertyChanged(nameof(CanClickPreview));
        partial void OnCanPreviewVideoChanged(bool value) => OnPropertyChanged(nameof(CanClickPreview));
    }

    private static readonly HttpClient CoverHttp = CreateCoverClient();

    private readonly string? _packFilePath;
    private readonly string _tempDir;
    private readonly WallpaperCenterViewModel? _wallpaperCenter;
    private readonly ObservableCollection<SceneRowVm> _rows = [];
    private readonly CancellationTokenSource _cts = new();

    public PackScenesDetailWindow(
        WorkPackManifest manifest,
        string? packFilePath,
        string tempDir,
        WallpaperCenterViewModel? wallpaperCenter = null)
    {
        InitializeComponent();
        _packFilePath = packFilePath;
        _tempDir = tempDir;
        _wallpaperCenter = wallpaperCenter;

        var title = string.IsNullOrWhiteSpace(manifest.Name)
            ? (manifest.Works.FirstOrDefault()?.Name ?? "作品包")
            : manifest.Name;
        HeaderTitle.Text = title;

        var trackCount = manifest.Works.Sum(w => w.Tracks.Count);
        foreach (var work in manifest.Works)
        {
            foreach (var scene in work.Scenes)
            {
                _rows.Add(new SceneRowVm(
                    work.Name,
                    scene.Name,
                    scene.ResourceType,
                    scene.BoundTrackTitles ?? [],
                    scene.AssetFile,
                    scene.SourceRef,
                    scene.OffsetSeconds));
            }
        }

        HeaderSubtitle.Text = trackCount > 0
            ? $"共 {manifest.Works.Count} 部作品 · {trackCount} 首歌 · {_rows.Count} 个场景"
            : $"共 {_rows.Count} 个场景";
        ScenesList.ItemsSource = _rows;

        Closed += (_, _) =>
        {
            _cts.Cancel();
            _cts.Dispose();
        };
        Loaded += (_, _) => _ = LoadPreviewsAsync();
    }

    private async Task LoadPreviewsAsync()
    {
        var token = _cts.Token;
        var plugins = App.Host?.Loaded.OfType<IVideoPanelPlugin>().ToArray() ?? [];
        IReadOnlyList<WallpaperCard>? onlineCards = null;
        var hasWpRef = _rows.Any(r =>
            !string.IsNullOrWhiteSpace(r.SourceRef) &&
            r.SourceRef.StartsWith(WorkPackService.WallpaperCenterRefPrefix, StringComparison.OrdinalIgnoreCase));

        if (hasWpRef && _wallpaperCenter is not null)
        {
            try
            {
                onlineCards = await _wallpaperCenter.GetOnlineCardsAsync();
            }
            catch (Exception ex)
            {
                RadioLog.Info($"场景预览拉取壁纸中心清单跳过：{ex.Message}");
            }
        }

        var videoDir = App.Runtime?.Settings.VideoDirectory;
        using var gate = new SemaphoreSlim(4, 4);

        var tasks = _rows.Select(row => LoadSingleRowPreviewAsync(row, plugins, onlineCards, videoDir, gate, token)).ToArray();
        await Task.WhenAll(tasks);
    }

    private async Task LoadSingleRowPreviewAsync(
        SceneRowVm row,
        IVideoPanelPlugin[] plugins,
        IReadOnlyList<WallpaperCard>? onlineCards,
        string? videoDir,
        SemaphoreSlim gate,
        CancellationToken token)
    {
        var acquired = false;
        try
        {
            await gate.WaitAsync(token);
            acquired = true;
            if (token.IsCancellationRequested) return;

            if (!string.IsNullOrWhiteSpace(row.AssetEntry) &&
                !string.IsNullOrWhiteSpace(_packFilePath) &&
                File.Exists(_packFilePath))
            {
                var extracted = await Task.Run(
                    () => WorkPackService.ExtractAssetToTemp(_packFilePath, row.AssetEntry, _tempDir), token);
                if (token.IsCancellationRequested || string.IsNullOrWhiteSpace(extracted) || !File.Exists(extracted))
                    return;

                var thumb = await Task.Run(() => BuildThumbnail(extracted), token);
                if (token.IsCancellationRequested) return;

                var isVideo = IsVideoFile(extracted);
                await Dispatcher.InvokeAsync(() =>
                {
                    if (token.IsCancellationRequested) return;
                    row.ExtractedPath = extracted;
                    row.LocalPreviewPath = isVideo ? extracted : null;
                    row.CanPreviewVideo = isVideo;
                    if (thumb is not null) row.Thumbnail = thumb;
                });
                return;
            }

            if (string.IsNullOrWhiteSpace(row.SourceRef)) return;

            if (row.SourceRef.StartsWith(WorkPackService.WallpaperCenterRefPrefix, StringComparison.OrdinalIgnoreCase))
            {
                var wpId = row.SourceRef[WorkPackService.WallpaperCenterRefPrefix.Length..].Trim();
                var card = onlineCards?.FirstOrDefault(c =>
                    string.Equals(c.Entry.Id, wpId, StringComparison.OrdinalIgnoreCase));
                if (card is null) return;

                ImageSource? thumb = card.Thumbnail;
                if (thumb is null && !string.IsNullOrWhiteSpace(card.Entry.Cover))
                {
                    thumb = await DownloadCoverBitmapAsync(card.Entry.Cover, referer: null, token);
                    if (token.IsCancellationRequested) return;
                }

                var hasLocalVideo = card.HasLocalFile &&
                                    !string.IsNullOrWhiteSpace(card.LocalPath) &&
                                    IsVideoFile(card.LocalPath);
                var entry = card.Entry;
                var hasOnlinePreview = !string.IsNullOrWhiteSpace(entry.Preview) ||
                                       !string.IsNullOrWhiteSpace(entry.Cover) ||
                                       !string.IsNullOrWhiteSpace(entry.Download);

                await Dispatcher.InvokeAsync(() =>
                {
                    if (token.IsCancellationRequested) return;
                    if (thumb is not null) row.Thumbnail = thumb;
                    row.MatchedWallpaperCard = card;
                    if (hasLocalVideo) row.LocalPreviewPath = card.LocalPath;
                    if (hasLocalVideo || hasOnlinePreview) row.CanPreviewVideo = true;
                });
                return;
            }

            ImageSource? localThumb = null;
            string? localVideo = null;
            if (!string.IsNullOrWhiteSpace(videoDir))
            {
                localVideo = FindExistingVideoByRef(videoDir, row.SourceRef);
                if (!string.IsNullOrWhiteSpace(localVideo))
                {
                    localThumb = await Task.Run(() => BuildThumbnail(localVideo), token);
                    if (token.IsCancellationRequested) return;
                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (token.IsCancellationRequested) return;
                        row.LocalPreviewPath = localVideo;
                        row.CanPreviewVideo = true;
                        if (localThumb is not null) row.Thumbnail = localThumb;
                    });
                }
            }

            if (plugins.Length == 0) return;

            foreach (var plugin in plugins)
            {
                if (token.IsCancellationRequested) return;
                var results = await plugin.SearchAsync(row.SourceRef, token);
                var matched = results.FirstOrDefault(v =>
                    string.Equals(v.Id, row.SourceRef, StringComparison.OrdinalIgnoreCase));
                if (matched is null) continue;

                ImageSource? cover = null;
                if (!string.IsNullOrWhiteSpace(matched.CoverUrl))
                {
                    cover = await DownloadCoverBitmapAsync(matched.CoverUrl, "https://www.bilibili.com/", token);
                    if (token.IsCancellationRequested) return;
                }

                await Dispatcher.InvokeAsync(() =>
                {
                    if (token.IsCancellationRequested) return;
                    row.MatchedPlugin = plugin;
                    row.MatchedVideo = matched;
                    row.CanPreviewVideo = true;
                    // B 站官方封面优先覆盖本地视频首帧（避免白屏/淡入帧），没拉到时保留本地缩略图兜底。
                    if (cover is not null) row.Thumbnail = cover;
                });
                break;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
        finally
        {
            if (acquired) gate.Release();
        }
    }

    private static string? FindExistingVideoByRef(string videoDir, string sourceRef)
    {
        if (!Directory.Exists(videoDir)) return null;
        try
        {
            return Directory.EnumerateFiles(videoDir, $"{sourceRef}*")
                .FirstOrDefault(IsVideoFile);
        }
        catch
        {
            return null;
        }
    }

    private static async Task<BitmapImage?> DownloadCoverBitmapAsync(
        string url,
        string? referer,
        CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)) return null;

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (!string.IsNullOrWhiteSpace(referer))
            request.Headers.TryAddWithoutValidation("Referer", referer);

        using var response = await CoverHttp.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode) return null;

        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        if (bytes.Length == 0) return null;

        using var ms = new MemoryStream(bytes);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.DecodePixelWidth = 256;
        image.StreamSource = ms;
        image.EndInit();
        image.Freeze();
        return image;
    }

    private static ImageSource? BuildThumbnail(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is ".jpg" or ".jpeg" or ".png" or ".webp" or ".bmp" or ".gif")
        {
            try
            {
                var bytes = File.ReadAllBytes(path);
                using var ms = new MemoryStream(bytes);
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.DecodePixelWidth = 256;
                image.StreamSource = ms;
                image.EndInit();
                image.Freeze();
                return image;
            }
            catch
            {
                return null;
            }
        }

        return ShellVideoInfo.TryGetThumbnail(path, 320, 180);
    }

    private static bool IsVideoFile(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext is ".mp4" or ".webm" or ".mkv" or ".mov" or ".avi" or ".wmv" or ".drvid";
    }

    private static HttpClient CreateCoverClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        return client;
    }

    private void PreviewRowClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: SceneRowVm row }) return;
        if (App.Runtime is not { } runtime) return;

        if (!string.IsNullOrWhiteSpace(row.LocalPreviewPath) && File.Exists(row.LocalPreviewPath))
        {
            PreviewLauncher.ShowLocal(
                this,
                runtime,
                row.LocalPreviewPath,
                DimensionalRadio.Core.Models.SceneResourceType.Video,
                title: row.SceneName,
                qualityLabel: row.ResourceTypeLabel,
                modal: true,
                onError: msg => StatusText.Text = msg);
            return;
        }

        if (row.MatchedWallpaperCard is { } card && _wallpaperCenter is not null)
        {
            StatusText.Text = string.Empty;
            _ = _wallpaperCenter.PreviewCardAsync(card, this);
            return;
        }

        if (row.MatchedPlugin is not { } plugin || row.MatchedVideo is not { } video) return;

        PreviewLauncher.ShowStream(
            this,
            runtime,
            row.SceneName,
            async ct =>
            {
                var parts = await plugin.GetPartsAsync(video, ct);
                if (parts.Count == 0) return null;
                var streamUrl = await plugin.GetPreviewUrlAsync(video, parts[0], ct);
                if (string.IsNullOrWhiteSpace(streamUrl)) return null;
                var cookie = App.Host?.GetSetting(plugin.Id, "cookie");
                return (streamUrl, cookie);
            },
            qualityLabel: "在线预览",
            modal: true,
            onError: msg => StatusText.Text = msg);
    }

    private void CloseClicked(object sender, RoutedEventArgs e) => Close();
}
