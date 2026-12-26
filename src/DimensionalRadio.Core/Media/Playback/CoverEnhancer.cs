using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using DimensionalRadio.Core.Models;

namespace DimensionalRadio.Core.Media.Playback;

/// <summary>
/// 高清封面就这一个入口：拿到播放器给的原图地址（网易云内存、酷狗引擎内存里带出来的）就直接用，
/// QQ 音乐和汽水没有地址，就拿歌名 + 主歌手去各自的公开搜索接口找专辑图。
/// 酷狗引擎内存读不到时也会回到公开搜索接口；汽水先读本机 LunaCacheV2 缓存，缓存里没有当前曲目再走免登录搜索。
/// 下载、缓存、在途请求合并都放这里，外面只拿 URL 和字节，不再各写一套。
/// 查不到返回 null，界面继续用 SMTC 的缩略图。
/// </summary>
public sealed partial class CoverEnhancer
{
    private const string QQMusic = "qq";
    private const string KuGou = "kugou";
    private const string Soda = "soda";
    private const string Apple = "apple";
    private const string Generic = "generic";
    private const int CacheLimit = 8;
    private static readonly TimeSpan NoArtworkGrace = TimeSpan.FromMilliseconds(1500);

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(6) };
    private static readonly HttpClient SodaHttp = new() { Timeout = TimeSpan.FromSeconds(15) };

    // 曲库接口走代理时首连能拖到七八秒，6 秒必超时，给它单独的宽超时
    private static readonly HttpClient AppleHttp = new() { Timeout = TimeSpan.FromSeconds(20) };
    private static readonly string[] SodaApis =
    [
        "https://itapi.top/api/qsyy",
        "https://api.sk89.cn/api/qsyy.php"
    ];

    // 曲库区域。日区同时收着日系、华语（歌手是罗马字但专辑名照原样）和西方曲目，先它再美区兜底
    private static readonly string[] AppleRegions = ["jp", "us"];

    private const string SodaImageBase = "https://p3-luna.douyinpic.com/img/";
    private static readonly byte[] SodaLocalMarker = Encoding.UTF8.GetBytes("disabled\u00b3");
    private static readonly byte[] SodaLocalTrackMarker = [0xA5, (byte)'t', (byte)'r', (byte)'a', (byte)'c', (byte)'k'];
    private static readonly byte[] SodaLocalCoverPrefix = Encoding.UTF8.GetBytes("tos-cn-");

    private readonly Dictionary<string, string?> _lookups = new(StringComparer.Ordinal);
    // 和 _lookups 同键：那次查询命中的专辑 ID，只有 Apple 有，供开发者核对用的是哪张碟
    private readonly Dictionary<string, string> _albumIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _pending = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private string? _noArtworkKey;
    private DateTimeOffset _noArtworkSinceUtc;

    private readonly ConcurrentDictionary<string, byte[]> _cache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task<byte[]?>> _inflight = new(StringComparer.Ordinal);

    private readonly object _sodaLocalGate = new();
    private SodaLocalTrack[]? _sodaLocalTracks;
    private long _sodaLocalLength;
    private DateTime _sodaLocalWrite;

    /// <summary>
    /// 给当前这首找高清封面地址。播放器自己带了地址就直接返回；
    /// QQ 音乐 / 酷狗没有地址时按歌名查，没查完就先返回 null，下次再取。
    /// </summary>
    public string? ResolveUrl(PlaybackSnapshot playback)
    {
        if (!string.IsNullOrWhiteSpace(playback.CoverUrl)) return NormalizeUrl(playback.CoverUrl);
        if (playback.CoverPending || string.IsNullOrWhiteSpace(playback.Title)) return null;

        var hasReference = (playback.SourceArtwork ?? playback.Artwork) is { Length: >= 256 };
        var detectedProvider = ProviderOf(playback);
        if (hasReference && detectedProvider is null) return null;

        var provider = detectedProvider ?? Generic;
        var baseKey = CacheKey(playback);
        var key = $"{provider}\u0001{(hasReference ? "ref" : "noref")}\u0001{baseKey}";
        string? url;
        var search = false;

        lock (_gate)
        {
            if (hasReference)
            {
                if (string.Equals(_noArtworkKey, baseKey, StringComparison.Ordinal))
                    _noArtworkKey = null;
            }
            else
            {
                // 给播放器 1.5 秒宽限期下发 SMTC 缩略图；超时确认确实没图再走无校验自主补齐。
                if (!string.Equals(_noArtworkKey, baseKey, StringComparison.Ordinal))
                {
                    _noArtworkKey = baseKey;
                    _noArtworkSinceUtc = DateTimeOffset.UtcNow;
                    return null;
                }
                if (DateTimeOffset.UtcNow - _noArtworkSinceUtc < NoArtworkGrace)
                    return null;
            }

            if (!_lookups.TryGetValue(key, out url))
            {
                url = null;
                if (_pending.Add(key)) search = true;
            }
        }

        if (search) _ = SearchAsync(key, provider, playback, hasReference);

        return url;
    }

    public byte[]? Cached(string url) => _cache.TryGetValue(url, out var bytes) ? bytes : null;

    /// <summary>
    /// 这次增强用的专辑 ID。QQ 的 albummid 和酷狗的专辑 ID 都直接压在封面地址里，从地址反解；
    /// Apple 的 collectionId 不在地址上，用搜索时存下的那份。汽水的地址里没有专辑 ID。
    /// </summary>
    public string? AlbumIdOf(PlaybackSnapshot playback)
    {
        var url = playback.CoverUrl;
        if (string.IsNullOrWhiteSpace(url)) return null;

        if (QQMusicAlbumId().Match(url) is { Success: true } qq) return qq.Groups[1].Value;
        if (KuGouAlbumId().Match(url) is { Success: true } kugou) return kugou.Groups[1].Value;

        var provider = ProviderOf(playback) ?? Generic;
        var baseKey = CacheKey(playback);

        lock (_gate)
        {
            if (_albumIds.TryGetValue($"{provider}\u0001ref\u0001{baseKey}", out var refId)) return refId;
            if (_albumIds.TryGetValue($"{provider}\u0001noref\u0001{baseKey}", out var noRefId)) return noRefId;
            if (provider != Generic && _albumIds.TryGetValue($"{Generic}\u0001noref\u0001{baseKey}", out var genericId)) return genericId;
            return null;
        }
    }

    // 构造地址时固定拼了 M000，只吃这三个 0，albummid 自己的前导 0 要留住
    [System.Text.RegularExpressions.GeneratedRegex(@"y\.gtimg\.cn/.+/T\d+R\d+x\d+M000([A-Za-z0-9]+)\.jpg")]
    private static partial System.Text.RegularExpressions.Regex QQMusicAlbumId();

    // https://imge.kugou.com/stdmusic/4096/{专辑ID}.jpg
    [System.Text.RegularExpressions.GeneratedRegex(@"imge\.kugou\.com/stdmusic/\d+/(\d+)\.jpg")]
    private static partial System.Text.RegularExpressions.Regex KuGouAlbumId();

    /// <summary>下载并缓存；同一地址同时只会有一个请求。</summary>
    public Task<byte[]?> DownloadAsync(string url)
    {
        if (_cache.TryGetValue(url, out var cached)) return Task.FromResult<byte[]?>(cached);
        return _inflight.GetOrAdd(url, FetchAsync);
    }

    private Task<byte[]?> FetchAsync(string url) => FetchCoreAsync(url, CancellationToken.None, trackInflight: true);

    private async Task<byte[]?> FetchForVerifyAsync(string url, CancellationToken ct)
    {
        if (_cache.TryGetValue(url, out var cached)) return cached;
        return await FetchCoreAsync(url, ct, trackInflight: false).ConfigureAwait(false);
    }

    private async Task<byte[]?> FetchCoreAsync(string url, CancellationToken ct, bool trackInflight)
    {
        try
        {
            using var response = await Http.GetAsync(url, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;

            var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (bytes.Length < 1024) return null;

            if (_cache.Count >= CacheLimit) _cache.Clear();
            _cache[url] = bytes;
            return bytes;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception exception)
        {
            RadioLog.Info($"高清封面拉取失败，保留 SMTC 封面：{exception.Message}");
            return null;
        }
        finally
        {
            if (trackInflight) _inflight.TryRemove(url, out _);
        }
    }

    private static string? ProviderOf(PlaybackSnapshot playback)
    {
        if (playback.SourceId.Contains(QQMusic, StringComparison.OrdinalIgnoreCase)) return QQMusic;
        if (playback.SourceId.Contains(KuGou, StringComparison.OrdinalIgnoreCase)) return KuGou;
        // Apple 走系统媒体会话，只有缩略图流没有地址，得去曲库按歌名再找一遍
        if (AppleMusicOriginalResolver.IsAppleMusic(playback.SourceId)) return Apple;
        if (playback.SourceId.Contains(Soda, StringComparison.OrdinalIgnoreCase) ||
            playback.SourceId.Contains("luna", StringComparison.OrdinalIgnoreCase) ||
            playback.SourceId.Contains("qishui", StringComparison.OrdinalIgnoreCase) ||
            playback.SourceName.Contains("汽水", StringComparison.Ordinal))
        {
            return Soda;
        }

        return null;
    }

    private static string CacheKey(PlaybackSnapshot playback) =>
        $"{SongTitleNormalizer.Key(playback.Title)}|{SongTitleNormalizer.ArtistKey(playback.Artist)}|{SongTitleNormalizer.Key(playback.Album)}";

    private sealed record CoverCandidate(string Url, string? AlbumId = null);

    private async Task SearchAsync(string key, string provider, PlaybackSnapshot playback, bool requireVisualVerify)
    {
        string? url = null;
        string? albumId = null;
        var failed = false;

        try
        {
            if (requireVisualVerify && (playback.SourceArtwork ?? playback.Artwork) is { Length: >= 256 } reference)
            {
                if (provider is QQMusic or Soda)
                {
                    (url, albumId) = await RaceCrossPlatformAsync(provider, playback, reference).ConfigureAwait(false);
                }
                else
                {
                    IReadOnlyList<CoverCandidate> candidates = provider switch
                    {
                        KuGou => ToSingle(await FindKuGouCoverAsync(playback.Title, playback.Artist, playback.Album).ConfigureAwait(false)),
                        Apple => ToSingle(await FindAppleCoverAsync(playback.Title, playback.Artist, playback.Album).ConfigureAwait(false)),
                        _ => []
                    };
                    if (candidates.Count > 0)
                        (url, albumId) = await VerifyCandidatesAsync(candidates, reference, playback.Title).ConfigureAwait(false);
                }
            }
            else if (!requireVisualVerify)
            {
                (url, albumId) = await SearchWithoutReferenceAsync(provider, playback).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            var label = provider switch
            {
                QQMusic => "QQ 音乐",
                KuGou => "酷狗",
                Apple => "Apple Music",
                Soda => "汽水",
                Generic => "通用封面",
                _ => provider
            };
            RadioLog.Info($"{label}封面没查到：{exception.Message}");
            failed = true;
        }

        if (!failed && url is null)
        {
            RadioLog.Info(requireVisualVerify
                ? $"封面：没搜到通过校验的地址，回退播放器缩略图（{playback.Title} / {playback.Artist} / {playback.Album}）"
                : $"封面：播放器无封面且未搜到可补齐地址（{playback.Title} / {playback.Artist} / {playback.Album}）");
        }

        lock (_gate)
        {
            if (_lookups.Count >= 32)
            {
                _lookups.Clear();
                _albumIds.Clear();
            }

            _lookups[key] = url;

            if (albumId is null) _albumIds.Remove(key);
            else _albumIds[key] = albumId;

            _pending.Remove(key);
        }
    }

    /// <summary>播放器确认无封面时按平台优先级自主补齐，确认图片有效可下载即采纳并缓存。</summary>
    private async Task<(string? Url, string? AlbumId)> SearchWithoutReferenceAsync(
        string provider, PlaybackSnapshot playback)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);

        async Task<(string? Url, string? AlbumId)?> TryPickAsync(IReadOnlyList<CoverCandidate> candidates)
        {
            foreach (var candidate in candidates)
            {
                if (!seen.Add(candidate.Url)) continue;
                var bytes = await FetchForVerifyAsync(candidate.Url, CancellationToken.None).ConfigureAwait(false);
                if (bytes is not { Length: >= 1024 }) continue;

                _cache[candidate.Url] = bytes;
                RadioLog.Info($"封面[{playback.Title}]：{candidate.Url}（播放器无封面，已自主补齐）");
                return (candidate.Url, candidate.AlbumId);
            }
            return null;
        }

        if (provider == Apple &&
            await TryPickAsync(ToSingle(await FindAppleCoverAsync(playback.Title, playback.Artist, playback.Album).ConfigureAwait(false))).ConfigureAwait(false) is { } appleHit)
            return appleHit;

        if (provider == Soda &&
            await TryPickAsync(ToSingle(await FindSodaAsync(playback).ConfigureAwait(false))).ConfigureAwait(false) is { } sodaHit)
            return sodaHit;

        if (provider == KuGou &&
            await TryPickAsync(ToSingle(await FindKuGouCoverAsync(playback.Title, playback.Artist, playback.Album).ConfigureAwait(false))).ConfigureAwait(false) is { } kgFirstHit)
            return kgFirstHit;

        if (await TryPickAsync(await FindQQMusicCoverCandidatesAsync(playback.Title, playback.Artist, playback.Album).ConfigureAwait(false)).ConfigureAwait(false) is { } qqHit)
            return qqHit;

        if (await TryPickAsync(await FindNetEaseCoverCandidatesAsync(playback.Title, playback.Artist, playback.Album).ConfigureAwait(false)).ConfigureAwait(false) is { } neHit)
            return neHit;

        if (provider != KuGou &&
            await TryPickAsync(ToSingle(await FindKuGouCoverAsync(playback.Title, playback.Artist, playback.Album).ConfigureAwait(false))).ConfigureAwait(false) is { } kgHit)
            return kgHit;

        return (null, null);
    }

    /// <summary>
    /// 全异步多平台竞速：同时发起各平台搜索，哪个源先返回候选就立刻并发验真，
    /// 任意一张候选通过视觉指纹立刻取消其余在途任务并返回。
    /// </summary>
    private async Task<(string? Url, string? AlbumId)> RaceCrossPlatformAsync(
        string provider, PlaybackSnapshot playback, byte[] reference)
    {
        var sourceTasks = new List<Task<IReadOnlyList<CoverCandidate>>>();
        if (provider == Soda)
            sourceTasks.Add(WrapSingleAsync(FindSodaAsync(playback)));

        sourceTasks.Add(FindQQMusicCoverCandidatesAsync(playback.Title, playback.Artist, playback.Album));
        sourceTasks.Add(FindNetEaseCoverCandidatesAsync(playback.Title, playback.Artist, playback.Album));
        sourceTasks.Add(WrapSingleAsync(FindKuGouCoverAsync(playback.Title, playback.Artist, playback.Album)));

        using var cts = new CancellationTokenSource();
        var verifyTasks = new List<Task<(CoverCandidate Candidate, byte[]? Bytes, CoverMatchScore? Score)>>();
        var seenUrls = new HashSet<string>(StringComparer.Ordinal);

        while (sourceTasks.Count > 0 || verifyTasks.Count > 0)
        {
            var finished = await Task.WhenAny(
                sourceTasks.Cast<Task>().Concat(verifyTasks)).ConfigureAwait(false);

            if (finished is Task<IReadOnlyList<CoverCandidate>> srcTask)
            {
                sourceTasks.Remove(srcTask);
                IReadOnlyList<CoverCandidate> list = [];
                try { list = await srcTask.ConfigureAwait(false); }
                catch { /* 单平台异常不影响其他源继续竞速 */ }

                foreach (var candidate in list)
                {
                    if (seenUrls.Add(candidate.Url))
                        verifyTasks.Add(VerifyCandidateAsync(candidate, reference, cts.Token));
                }
                continue;
            }

            if (finished is Task<(CoverCandidate Candidate, byte[]? Bytes, CoverMatchScore? Score)> verTask)
            {
                verifyTasks.Remove(verTask);
                var (candidate, bytes, score) = await verTask.ConfigureAwait(false);
                if (score is { IsMatch: true } matched && bytes is not null)
                {
                    cts.Cancel();
                    _cache[candidate.Url] = bytes;
                    RadioLog.Info($"封面[{playback.Title}]：{candidate.Url}（视觉校验通过 diff={matched.MeanAbsDiff:0.0} corr={matched.Pearson:0.00}）");
                    return (candidate.Url, candidate.AlbumId);
                }

                if (score is { } rejected)
                {
                    _cache.TryRemove(candidate.Url, out _);
                    RadioLog.Info($"封面候选未通过视觉校验[{playback.Title}]，跳过：{candidate.Url}（diff={rejected.MeanAbsDiff:0.0} corr={rejected.Pearson:0.00}）");
                }
            }
        }

        return (null, null);

        static async Task<IReadOnlyList<CoverCandidate>> WrapSingleAsync(Task<string?> task) =>
            ToSingle(await task.ConfigureAwait(false));
    }

    private async Task<(string? Url, string? AlbumId)> VerifyCandidatesAsync(
        IReadOnlyList<CoverCandidate> candidates, byte[] reference, string title)
    {
        using var cts = new CancellationTokenSource();
        var verifyTasks = candidates
            .Select(c => VerifyCandidateAsync(c, reference, cts.Token))
            .ToList();

        while (verifyTasks.Count > 0)
        {
            var finished = await Task.WhenAny(verifyTasks).ConfigureAwait(false);
            verifyTasks.Remove(finished);

            var (candidate, bytes, score) = await finished.ConfigureAwait(false);
            if (score is { IsMatch: true } matched && bytes is not null)
            {
                cts.Cancel();
                _cache[candidate.Url] = bytes;
                RadioLog.Info($"封面[{title}]：{candidate.Url}（视觉校验通过 diff={matched.MeanAbsDiff:0.0} corr={matched.Pearson:0.00}）");
                return (candidate.Url, candidate.AlbumId);
            }

            if (score is { } rejected)
            {
                _cache.TryRemove(candidate.Url, out _);
                RadioLog.Info($"封面候选未通过视觉校验[{title}]，跳过：{candidate.Url}（diff={rejected.MeanAbsDiff:0.0} corr={rejected.Pearson:0.00}）");
            }
        }

        return (null, null);
    }

    private async Task<(CoverCandidate Candidate, byte[]? Bytes, CoverMatchScore? Score)> VerifyCandidateAsync(
        CoverCandidate candidate, byte[] reference, CancellationToken ct)
    {
        var bytes = await FetchForVerifyAsync(candidate.Url, ct).ConfigureAwait(false);
        if (bytes is null || ct.IsCancellationRequested) return (candidate, null, null);

        var score = await CoverVisualVerifier.CompareAsync(reference, bytes).ConfigureAwait(false);
        return (candidate, bytes, score);
    }

    private static IReadOnlyList<CoverCandidate> ToSingle(string? url) =>
        string.IsNullOrWhiteSpace(url) ? [] : [new CoverCandidate(url)];

    private static IReadOnlyList<CoverCandidate> ToSingle((string? Cover, string? AlbumId) hit) =>
        string.IsNullOrWhiteSpace(hit.Cover) ? [] : [new CoverCandidate(hit.Cover, hit.AlbumId)];

    /// <summary>统一补参数：网易云拼 800，QQ 音乐把缩略尺寸抬到 1500，其他平台只把 http 换成 https。</summary>
    private static string? NormalizeUrl(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)) return null;
        var trimmed = rawUrl.Trim();
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            trimmed = "https://" + trimmed[7..];
        if (!trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return null;

        // 网易云原图常达数 MB，拼 ?param=800y800 兼顾 800×800 高清画质与百毫秒级加载速度。
        if (trimmed.Contains("music.126.net", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.Contains("param=", StringComparison.OrdinalIgnoreCase))
        {
            var sep = trimmed.Contains('?') ? '&' : '?';
            return $"{trimmed}{sep}param=800y800";
        }

        // QQ 音乐的 SMTC 缩略图是 T002R300x300M，同一个 albummid 换个尺寸就是原图。
        if (trimmed.Contains("y.gtimg.cn/music/photo", StringComparison.OrdinalIgnoreCase))
            return GtimgSizePattern().Replace(trimmed, "R1500x1500M");

        // Apple 的地址自带尺寸段，抬到 1500 才配得上 320 的封面和桌面舞台。
        // 源图本来就小的老专辑会自然停在原尺寸，不会被拉糊
        if (trimmed.Contains("mzstatic.com/image/thumb/", StringComparison.OrdinalIgnoreCase))
            return RaiseAppleCover(trimmed);

        return trimmed;
    }

    /// <summary>把 Apple 封面路径里的尺寸段换成大号；已经是大的就不动。</summary>
    private static string RaiseAppleCover(string url)
    {
        var match = AppleSizePattern().Match(url);
        if (!match.Success) return url;
        if (!int.TryParse(match.Groups[1].Value, out var size) || size >= AppleCoverSize) return url;

        return url[..match.Index] +
               $"/{AppleCoverSize}x{AppleCoverSize}bb" + match.Groups[3].Value + match.Groups[4].Value;
    }

    // 曲库原图给多大要多大：新碟能到 3000，老碟服务器自己退回 1500，不需要先拿小图再换
    private const int AppleCoverSize = 3000;

    [System.Text.RegularExpressions.GeneratedRegex(@"/(\d+)x(\d+)bb(\.[A-Za-z0-9]+)(\?.*)?$")]
    private static partial System.Text.RegularExpressions.Regex AppleSizePattern();

    /// <summary>
    /// 按专辑名去曲库找那张碟。播放器给的专辑名就是曲库里的名字，靠它定位不会跑到现场版或合辑上。
    /// 顺带把 collectionId 带回去，出问题时拿它一查就知道对应的哪张碟。
    /// </summary>
    private static async Task<(string? Cover, string? AlbumId)> FindAppleAlbumCoverAsync(
        string album, string albumKey, string artistKey, string region)
    {
        var url = $"https://itunes.apple.com/search?entity=album&limit=8&country={region}" +
                  $"&attribute=albumTerm&term={Uri.EscapeDataString(album)}";

        using var response = await AppleHttp.GetAsync(url).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return (null, null);

        await using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
        using var json = await JsonDocument.ParseAsync(stream).ConfigureAwait(false);

        if (!json.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            return (null, null);

        (string? Cover, string? AlbumId)? fallback = null;

        foreach (var item in results.EnumerateArray())
        {
            var artwork = StringProperty(item, "artworkUrl100");
            if (string.IsNullOrEmpty(artwork)) continue;

            var nameKey = SongTitleNormalizer.Key(StringProperty(item, "collectionName"));
            if (!string.Equals(nameKey, albumKey, StringComparison.Ordinal)) continue;

            var singer = StringProperty(item, "artistName") ?? string.Empty;
            var singerHit = artistKey.Length > 0 && SongTitleNormalizer.SplitArtists(singer)
                .Any(part => string.Equals(SongTitleNormalizer.ArtistKey(part), artistKey, StringComparison.Ordinal));

            if (singerHit) return (RaiseAppleCover(artwork), AppleAlbumIdOf(item));
            fallback ??= (RaiseAppleCover(artwork), AppleAlbumIdOf(item));
        }

        return fallback ?? (null, null);
    }

    /// <summary>曲库返回的 collectionId 就是这张碟的 ID，没有就返回 null。</summary>
    private static string? AppleAlbumIdOf(JsonElement item) =>
        item.TryGetProperty("collectionId", out var id) && id.ValueKind == JsonValueKind.Number
            ? id.ToString()
            : null;

    /// <summary>专辑名差个引号或后缀算同一张，完全不着边的不算。</summary>
    private static bool AlbumNear(string left, string right)
    {
        if (left.Length < 4 || right.Length < 4) return false;
        return left.Contains(right, StringComparison.Ordinal) || right.Contains(left, StringComparison.Ordinal);
    }

    /// <summary>
    /// Apple Music 的 SMTC 把专辑名接在歌手后面（"歌手 — 专辑"），AlbumTitle 字段留空。
    /// 不拆出来的话专辑判断等于没有，只能靠歌手硬凑，一凑就凑到演唱会合辑上。
    /// </summary>
    private static (string Artist, string Album) SplitAppleArtist(string artist, string album)
    {
        if (album.Length > 0) return (artist, album);

        var emDash = artist.IndexOf(" — ", StringComparison.Ordinal);
        if (emDash <= 0) return (artist, album);

        return (artist[..emDash].Trim(), artist[(emDash + 3)..].Trim());
    }

    /// <summary>
    /// Apple Music 封面：播放器只给缩略图，这里去曲库按专辑和歌名各找一遍。
    /// 同名歌一堆现场版和重制版，专辑名对不上就不认，宁可不换也不串封面。
    /// </summary>
    private static async Task<(string? Cover, string? AlbumId)> FindAppleCoverAsync(string title, string artist, string album)
    {
        if (string.IsNullOrWhiteSpace(title)) return (null, null);

        var (cleanArtist, cleanAlbum) = SplitAppleArtist(artist, album);

        var primaryArtist = SongTitleNormalizer.SplitArtists(cleanArtist).FirstOrDefault() ?? string.Empty;
        var searchTitle = SongTitleNormalizer.SearchTitle(title);
        if (searchTitle.Length == 0) searchTitle = title.Trim();

        var query = primaryArtist.Length > 0 ? $"{searchTitle} {primaryArtist}" : searchTitle;
        var stemKey = SongTitleNormalizer.StemKey(title);
        var albumKey = SongTitleNormalizer.Key(cleanAlbum);
        var artistKey = SongTitleNormalizer.ArtistKey(cleanArtist);
        var albumIsTitle = albumKey.Length > 0 && string.Equals(albumKey, stemKey, StringComparison.Ordinal);
        (string? Cover, string? AlbumId)? fallback = null;

        foreach (var region in AppleRegions)
        {
            var url = $"https://itunes.apple.com/search?entity=song&limit=10&country={region}" +
                      $"&term={Uri.EscapeDataString(query)}";

            var songTask = ReadAppleSearchAsync(url, title, cleanArtist, cleanAlbum);
            if (albumKey.Length >= 4 && !albumIsTitle)
            {
                var albumTask = FindAppleAlbumCoverAsync(cleanAlbum, albumKey, artistKey, region);
                await Task.WhenAll(albumTask, songTask).ConfigureAwait(false);

                var albumHit = await albumTask.ConfigureAwait(false);
                if (albumHit.Cover is not null) return albumHit;
            }
            else
            {
                await songTask.ConfigureAwait(false);
            }

            var songHit = await songTask.ConfigureAwait(false);
            if (songHit.Exact && songHit.Cover is not null) return (songHit.Cover, songHit.AlbumId);

            // 翻到别的区域才命中精确结果时，优先用精确的那份，别拿上一区的近似图顶着
            if (songHit.Cover is not null) fallback ??= (songHit.Cover, songHit.AlbumId);
        }

        return fallback ?? (null, null);
    }

    private static async Task<(string? Cover, bool Exact, string? AlbumId)> ReadAppleSearchAsync(
        string url, string title, string artist, string album)
    {
        using var response = await AppleHttp.GetAsync(url).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return (null, false, null);

        await using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
        using var json = await JsonDocument.ParseAsync(stream).ConfigureAwait(false);

        if (!json.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            return (null, false, null);

        var stemKey = SongTitleNormalizer.StemKey(title);
        var artistKey = SongTitleNormalizer.ArtistKey(artist);
        var albumKey = SongTitleNormalizer.Key(album);

        // 单曲碟的专辑名就是歌名，拿它当证据等于没判断
        var albumIsTitle = albumKey.Length > 0 && string.Equals(albumKey, stemKey, StringComparison.Ordinal);
        string? fallback = null;
        string? fallbackAlbumId = null;

        foreach (var item in results.EnumerateArray())
        {
            var name = StringProperty(item, "trackName");
            if (string.IsNullOrEmpty(name)) continue;
            if (!string.Equals(SongTitleNormalizer.StemKey(name), stemKey, StringComparison.Ordinal)) continue;

            var artwork = StringProperty(item, "artworkUrl100");
            if (string.IsNullOrEmpty(artwork)) continue;

            // 曲库会把歌手名翻成当地语言，歌手不能当硬门槛，专辑名反而更靠得住
            var albumHit = albumKey.Length > 0 && !albumIsTitle &&
                           string.Equals(SongTitleNormalizer.Key(StringProperty(item, "collectionName")), albumKey, StringComparison.Ordinal);
            if (albumHit) return (RaiseAppleCover(artwork), true, AppleAlbumIdOf(item));

            if (artistKey.Length == 0) continue;

            var singer = StringProperty(item, "artistName") ?? string.Empty;
            var singerHit = SongTitleNormalizer.SplitArtists(singer)
                .Any(part => string.Equals(SongTitleNormalizer.ArtistKey(part), artistKey, StringComparison.Ordinal));
            if (!singerHit) continue;

            // 专辑名对不上就是别的碟。拿不到专辑名的时候干脆不认，只靠歌手同名同曲一定会撞上合辑
            var diskKey = SongTitleNormalizer.Key(StringProperty(item, "collectionName"));
            if (albumKey.Length > 0 && AlbumNear(diskKey, albumKey))
            {
                if (fallback is null)
                {
                    fallback = RaiseAppleCover(artwork);
                    fallbackAlbumId = AppleAlbumIdOf(item);
                }
            }
        }

        return (fallback, false, fallbackAlbumId);
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"R\d+x\d+M")]
    private static partial System.Text.RegularExpressions.Regex GtimgSizePattern();

    /// <summary>
    /// QQ 音乐封面候选列表：按精确度分桶排序（同专辑同歌手 > 同专辑 > 同歌名同版本同歌手），
    /// 最多取前 4 个交由视觉指纹验真，彻底杜绝提前截胡或无歌手校验兜底造成的串盘。
    /// </summary>
    private static async Task<IReadOnlyList<CoverCandidate>> FindQQMusicCoverCandidatesAsync(string title, string artist, string album)
    {
        if (string.IsNullOrWhiteSpace(title)) return [];

        var primaryArtist = SongTitleNormalizer.SplitArtists(artist).FirstOrDefault() ?? string.Empty;
        var searchTitle = SongTitleNormalizer.SearchTitle(title);
        var stemKey = SongTitleNormalizer.StemKey(title);
        var versionKey = SongTitleNormalizer.VersionKey(title);
        var artistKey = SongTitleNormalizer.ArtistKey(artist);
        var albumKey = SongTitleNormalizer.Key(album);
        var albumIsTitle = albumKey.Length > 0 && string.Equals(albumKey, stemKey, StringComparison.Ordinal);
        var cleanAlbum = SongTitleNormalizer.SearchTitle(album);
        if (cleanAlbum.Length == 0) cleanAlbum = album.Trim();

        var tier1 = new List<string>(); // 专辑匹配 + 歌手匹配（或精确专辑条目）
        var tier2 = new List<string>(); // 专辑匹配（非单曲复读）
        var tier3 = new List<string>(); // 歌名 + 版本 + 歌手匹配，或相关专辑候选
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void Collect(QQMusicSong song)
        {
            if (song.AlbumMid.Length == 0 || !seen.Add(song.AlbumMid)) return;
            if (!string.Equals(SongTitleNormalizer.StemKey(song.Name), stemKey, StringComparison.Ordinal)) return;

            var albumHit = albumKey.Length > 0 && !albumIsTitle &&
                           string.Equals(SongTitleNormalizer.Key(song.AlbumName), albumKey, StringComparison.Ordinal);
            var versionHit = string.Equals(SongTitleNormalizer.VersionKey(song.Name), versionKey, StringComparison.Ordinal);

            if (albumHit && song.ArtistHit) tier1.Add(song.AlbumMid);
            else if (albumHit) tier2.Add(song.AlbumMid);
            else if (versionHit && song.ArtistHit) tier3.Add(song.AlbumMid);
        }

        IEnumerable<string> BuildQueries()
        {
            if (cleanAlbum.Length >= 2 && !albumIsTitle) yield return $"{searchTitle} {cleanAlbum}";
            if (primaryArtist.Length > 0) yield return $"{searchTitle} {primaryArtist}";
            yield return searchTitle;
        }

        // musicu.fcg 单次批量上限 3 个子请求（4 个会触发 code=2001 限流全空）：有专辑时 req_alb + 2 条单曲；无专辑时 2 条单曲
        var queries = BuildQueries().Distinct(StringComparer.Ordinal).Take(2).ToArray();
        var batch = new Dictionary<string, object>
        {
            ["comm"] = new { ct = 19, cv = 1859, uin = "0" }
        };

        var checkAlbum = albumKey.Length >= 4 && !albumIsTitle;
        if (checkAlbum)
        {
            batch["req_alb"] = new
            {
                module = "music.search.SearchCgiService",
                method = "DoSearchForQQMusicDesktop",
                param = new { grp = 1, num_per_page = 6, page_num = 1, query = cleanAlbum, search_type = 2 }
            };
        }

        for (var i = 0; i < queries.Length; i++)
        {
            batch[$"req_s{i}"] = new
            {
                module = "music.search.SearchCgiService",
                method = "DoSearchForQQMusicDesktop",
                param = new { grp = 1, num_per_page = 12, page_num = 1, query = queries[i], search_type = 0 }
            };
        }

        try
        {
            var body = JsonSerializer.Serialize(batch);
            using var request = new HttpRequestMessage(HttpMethod.Post, "https://u.y.qq.com/cgi-bin/musicu.fcg");
            request.Headers.TryAddWithoutValidation("Referer", "https://y.qq.com/");
            request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");

            using var response = await Http.SendAsync(request).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                await using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                using var json = await JsonDocument.ParseAsync(stream).ConfigureAwait(false);
                var root = json.RootElement;
                var loggedLimit = false;

                void CheckSubCode(JsonElement reqNode)
                {
                    if (!loggedLimit && reqNode.TryGetProperty("code", out var c) && c.GetInt32() != 0)
                    {
                        loggedLimit = true;
                        RadioLog.Info($"QQ 音乐 musicu 返回异常 code={c.GetInt32()}（{title}）");
                    }
                }

                if (checkAlbum && root.TryGetProperty("req_alb", out var albReq))
                {
                    CheckSubCode(albReq);
                    if (albReq.TryGetProperty("data", out var albData) &&
                        albData.TryGetProperty("body", out var albBody) &&
                        albBody.TryGetProperty("album", out var albNode) &&
                        albNode.TryGetProperty("list", out var albList) &&
                        albList.ValueKind == JsonValueKind.Array)
                    {
                        var extraAlbums = 0;
                        foreach (var item in albList.EnumerateArray())
                        {
                            var mid = item.TryGetProperty("albumMID", out var m) ? m.GetString() : null;
                            if (string.IsNullOrWhiteSpace(mid) || !seen.Add(mid)) continue;

                            var name = item.TryGetProperty("albumName", out var n) ? n.GetString() : null;
                            if (string.Equals(SongTitleNormalizer.Key(name), albumKey, StringComparison.Ordinal))
                                tier1.Add(mid);
                            else if (extraAlbums++ < 2)
                                tier3.Add(mid);
                        }
                    }
                }

                for (var i = 0; i < queries.Length; i++)
                {
                    if (!root.TryGetProperty($"req_s{i}", out var sReq)) continue;
                    CheckSubCode(sReq);
                    if (!sReq.TryGetProperty("data", out var sData) ||
                        !sData.TryGetProperty("body", out var sBody) ||
                        !sBody.TryGetProperty("song", out var sSong) ||
                        !sSong.TryGetProperty("list", out var sList) ||
                        sList.ValueKind != JsonValueKind.Array)
                    {
                        continue;
                    }

                    foreach (var item in sList.EnumerateArray())
                    {
                        if (!item.TryGetProperty("album", out var alb)) continue;
                        var name = item.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty;
                        if (name.Length == 0) continue;

                        var albName = alb.TryGetProperty("name", out var an) ? an.GetString() ?? string.Empty : string.Empty;
                        var albMid = alb.TryGetProperty("mid", out var am) ? am.GetString() ?? string.Empty : string.Empty;
                        var artistHit = artistKey.Length > 0 && ArtistMatches(item, "singer", artistKey);
                        Collect(new QQMusicSong(name, albName, albMid, artistHit));
                    }
                }
            }
        }
        catch (Exception exception)
        {
            RadioLog.Info($"QQ 音乐 musicu 批量搜索失败：{exception.Message}");
        }

        if (tier1.Count == 0 && tier2.Count == 0 && tier3.Count == 0)
        {
            var midLists = await Task.WhenAll(queries.Select(SearchQQMusicSongAsync)).ConfigureAwait(false);
            var uniqueMids = midLists.SelectMany(x => x).Distinct(StringComparer.Ordinal).ToArray();
            var details = await Task.WhenAll(uniqueMids.Select(mid => LoadQQMusicSongAsync(mid, artistKey))).ConfigureAwait(false);
            foreach (var song in details)
            {
                if (song is { } valid) Collect(valid);
            }
        }

        return tier1.Concat(tier2).Concat(tier3)
            .Take(6)
            .Select(mid => new CoverCandidate(QQMusicCoverUrl(mid)))
            .ToArray();
    }

    private static string SmartboxUrl(string query) =>
        "https://c.y.qq.com/splcloud/fcgi-bin/smartbox_new.fcg?format=json&g_tk=5381" +
        "&inCharset=utf-8&outCharset=utf-8&notice=0&platform=yqq&needNewCode=0&key=" +
        Uri.EscapeDataString(query);

    /// <summary>
    /// 网易云公开搜索兜底：优先按专辑搜，同时查单曲，输出归一化为 800×800 的候选封面供视觉校验。
    /// </summary>
    private static async Task<IReadOnlyList<CoverCandidate>> FindNetEaseCoverCandidatesAsync(string title, string artist, string album)
    {
        if (string.IsNullOrWhiteSpace(title)) return [];

        var searchTitle = SongTitleNormalizer.SearchTitle(title);
        if (searchTitle.Length == 0) searchTitle = title.Trim();
        var primaryArtist = SongTitleNormalizer.SplitArtists(artist).FirstOrDefault() ?? string.Empty;
        var stemKey = SongTitleNormalizer.StemKey(title);
        var artistKey = SongTitleNormalizer.ArtistKey(artist);
        var albumKey = SongTitleNormalizer.Key(album);
        var albumIsTitle = albumKey.Length > 0 && string.Equals(albumKey, stemKey, StringComparison.Ordinal);
        var cleanAlbum = SongTitleNormalizer.SearchTitle(album);
        if (cleanAlbum.Length == 0) cleanAlbum = album.Trim();

        var tier1 = new List<(string Url, string? AlbumId)>();
        var tier2 = new List<(string Url, string? AlbumId)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void Push(List<(string Url, string? AlbumId)> bucket, string? rawUrl, string? albumId)
        {
            var url = NormalizeUrl(rawUrl);
            if (url is not null && seen.Add(url)) bucket.Add((url, albumId));
        }

        static string? NetEaseIdOf(JsonElement obj) =>
            obj.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number
                ? id.ToString()
                : null;

        var songQuery = primaryArtist.Length > 0 ? $"{searchTitle} {primaryArtist}" : searchTitle;
        var songTask = SearchNetEaseAsync(songQuery, type: 1, limit: 8);
        var albumTask = albumKey.Length >= 4 && !albumIsTitle
            ? SearchNetEaseAsync(cleanAlbum, type: 10, limit: 5)
            : null;

        if (albumTask is not null) await Task.WhenAll(songTask, albumTask).ConfigureAwait(false);
        else await songTask.ConfigureAwait(false);

        if (albumTask is not null)
        {
            using var albumDoc = await albumTask.ConfigureAwait(false);
            if (albumDoc is not null &&
                albumDoc.RootElement.TryGetProperty("result", out var res) &&
                res.TryGetProperty("albums", out var albums) &&
                albums.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in albums.EnumerateArray())
                {
                    var name = StringProperty(item, "name");
                    var pic = StringProperty(item, "picUrl");
                    if (string.IsNullOrWhiteSpace(pic)) continue;

                    var albumId = NetEaseIdOf(item);
                    if (string.Equals(SongTitleNormalizer.Key(name), albumKey, StringComparison.Ordinal))
                        Push(tier1, pic, albumId);
                    else
                        Push(tier2, pic, albumId);
                }
            }
        }

        using (var songDoc = await songTask.ConfigureAwait(false))
        {
            if (songDoc is not null &&
                songDoc.RootElement.TryGetProperty("result", out var res) &&
                res.TryGetProperty("songs", out var songs) &&
                songs.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in songs.EnumerateArray())
                {
                    var name = StringProperty(item, "name");
                    if (!string.Equals(SongTitleNormalizer.StemKey(name), stemKey, StringComparison.Ordinal)) continue;

                    if (!item.TryGetProperty("al", out var al)) continue;
                    var pic = StringProperty(al, "picUrl");
                    if (string.IsNullOrWhiteSpace(pic)) continue;

                    var albumId = NetEaseIdOf(al);
                    var albumHit = albumKey.Length > 0 && !albumIsTitle &&
                                   string.Equals(SongTitleNormalizer.Key(StringProperty(al, "name")), albumKey, StringComparison.Ordinal);
                    var artistHit = artistKey.Length > 0 && ArtistMatches(item, "ar", artistKey);

                    if (albumHit || artistHit) Push(tier1, pic, albumId);
                    else Push(tier2, pic, albumId);
                }
            }
        }

        return tier1.Concat(tier2)
            .Take(4)
            .Select(x => new CoverCandidate(x.Url, x.AlbumId))
            .ToArray();
    }

    private static async Task<JsonDocument?> SearchNetEaseAsync(string query, int type, int limit)
    {
        if (string.IsNullOrWhiteSpace(query)) return null;

        try
        {
            var url = $"https://music.163.com/api/cloudsearch/pc?s={Uri.EscapeDataString(query)}&type={type}&limit={limit}";
            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            request.Headers.TryAddWithoutValidation("Referer", "https://music.163.com/");
            using var response = await Http.SendAsync(request).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;

            await using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            return await JsonDocument.ParseAsync(stream).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            RadioLog.Info($"网易云封面兜底搜索失败：{exception.Message}");
            return null;
        }
    }

    /// <summary>
    /// smartbox 搜歌名，最多取前六条 songmid。同名翻唱一堆，取太少容易漏掉真正的版本。
    /// </summary>
    private static async Task<List<string>> SearchQQMusicSongAsync(string query)
    {
        var mids = new List<string>();

        using var response = await Http.GetAsync(SmartboxUrl(query)).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return mids;

        await using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
        using var json = await JsonDocument.ParseAsync(stream).ConfigureAwait(false);

        if (!json.RootElement.TryGetProperty("data", out var data) ||
            !data.TryGetProperty("song", out var song) ||
            !song.TryGetProperty("itemlist", out var list) ||
            list.ValueKind != JsonValueKind.Array)
        {
            return mids;
        }

        foreach (var item in list.EnumerateArray())
        {
            if (mids.Count >= 6) break;
            if (item.TryGetProperty("mid", out var mid) && mid.GetString() is { Length: > 0 } value) mids.Add(value);
        }

        return mids;
    }

    /// <summary>单曲详情：要 albummid 和专辑名，顺便把歌手是否对得上算好带出来。</summary>
    private static async Task<QQMusicSong?> LoadQQMusicSongAsync(string songMid, string artistKey)
    {
        var url = "https://c.y.qq.com/v8/fcg-bin/fcg_play_single_song.fcg?tpl=yqq_song_detail&format=json" +
                  "&platform=yqq&needNewCode=1&songmid=" + Uri.EscapeDataString(songMid);

        using var response = await Http.GetAsync(url).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return null;

        await using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
        using var json = await JsonDocument.ParseAsync(stream).ConfigureAwait(false);

        if (!json.RootElement.TryGetProperty("data", out var data) ||
            data.ValueKind != JsonValueKind.Array ||
            data.GetArrayLength() == 0 ||
            !data[0].TryGetProperty("album", out var albumElement))
        {
            return null;
        }

        var song = data[0];
        return new QQMusicSong(
            Text(song, "name"),
            Text(albumElement, "name"),
            Text(albumElement, "mid"),
            artistKey.Length > 0 && ArtistMatches(song, "singer", artistKey));

        static string Text(JsonElement element, string property) =>
            element.TryGetProperty(property, out var value) ? value.GetString() ?? string.Empty : string.Empty;
    }

    private readonly record struct QQMusicSong(string Name, string AlbumName, string AlbumMid, bool ArtistHit);

    private static string QQMusicCoverUrl(string albumMid) =>
        $"https://y.gtimg.cn/music/photo_new/T002R1500x1500M000{albumMid}.jpg";

    private static async Task<string?> FindKuGouCoverAsync(string title, string artist, string album)
    {
        var primaryArtist = SongTitleNormalizer.SplitArtists(artist).FirstOrDefault() ?? string.Empty;
        var query = string.IsNullOrWhiteSpace(primaryArtist) ? title : $"{title} {primaryArtist}";
        var url = "https://songsearch.kugou.com/song_search_v2?keyword=" + Uri.EscapeDataString(query) +
                  "&page=1&pagesize=5&platform=WebFilter&userid=0&clientver=2000&filter=2&iscorrection=1&privilege_filter=0";

        using var response = await Http.GetAsync(url).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return null;

        await using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
        using var json = await JsonDocument.ParseAsync(stream).ConfigureAwait(false);

        if (!json.RootElement.TryGetProperty("status", out var status) || status.GetInt32() != 1 ||
            !json.RootElement.TryGetProperty("data", out var data) ||
            !data.TryGetProperty("lists", out var list) ||
            list.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var titleKey = SongTitleNormalizer.Key(title);
        var artistKey = SongTitleNormalizer.ArtistKey(artist);
        var albumKey = SongTitleNormalizer.Key(album);
        string? fallback = null;

        foreach (var item in list.EnumerateArray())
        {
            var name = item.TryGetProperty("SongName", out var nameValue) ? nameValue.GetString() : null;
            if (!string.Equals(SongTitleNormalizer.Key(name), titleKey, StringComparison.Ordinal)) continue;

            var image = KuGouCover.Normalize(item.TryGetProperty("Image", out var imageValue) ? imageValue.GetString() : null);
            if (image is null) continue;

            if (artistKey.Length > 0 && !KuGouArtistMatches(item, artistKey)) continue;

            var albumName = item.TryGetProperty("AlbumName", out var albumValue) ? albumValue.GetString() : null;
            if (albumKey.Length > 0 &&
                string.Equals(SongTitleNormalizer.Key(albumName), albumKey, StringComparison.Ordinal))
            {
                return image;
            }

            fallback ??= image;
        }

        return fallback;
    }

    /// <summary>汽水先读本地缓存，没有再走免登录搜索。</summary>
    private async Task<string?> FindSodaAsync(PlaybackSnapshot playback)
    {
        // 先翻汽水自己的缓存，当前曲目的标题、歌手、专辑图和 CDN 前缀都在里面，不用发请求。
        var local = await FindSodaLocalCoverAsync(playback).ConfigureAwait(false);
        if (local is not null) return local;

        return await FindSodaCoverAsync(playback.Title, playback.Artist).ConfigureAwait(false);
    }

    private async Task<string?> FindSodaLocalCoverAsync(PlaybackSnapshot playback)
    {
        try
        {
            return await Task.Run(() => FindSodaLocalCover(playback)).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            RadioLog.Info($"汽水本地封面缓存读取失败：{exception.Message}");
            return null;
        }
    }

    private string? FindSodaLocalCover(PlaybackSnapshot playback)
    {
        var title = playback.Title.Trim();
        if (title.Length == 0) return null;

        var artists = SongTitleNormalizer.SplitArtists(playback.Artist)
            .Select(name => name.Trim())
            .Where(name => name.Length > 0)
            .ToArray();

        SodaLocalTrack? best = null;
        foreach (var track in GetSodaLocalTracks())
        {
            if (!SodaTitleMatches(title, track.Title)) continue;

            // 缓存里同一首歌会有多个版本，歌手必须能在这条记录的文本里找到。
            if (artists.Length > 0 &&
                !artists.Any(name => track.Raw.Contains(name, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (best is null || track.RequestTime > best.RequestTime) best = track;
        }

        if (best is null) return null;

        RadioLog.Info($"汽水本地封面命中：{best.Title}");
        return SodaLocalCoverUrl(best.BaseUrl, best.CoverUri);
    }

    private SodaLocalTrack[] GetSodaLocalTracks()
    {
        var path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "SodaMusic",
            "LunaCacheV2",
            "entries.db");

        try
        {
            if (!File.Exists(path)) return [];

            var info = new FileInfo(path);
            lock (_sodaLocalGate)
            {
                if (_sodaLocalTracks is not null &&
                    _sodaLocalLength == info.Length &&
                    _sodaLocalWrite == info.LastWriteTimeUtc)
                {
                    return _sodaLocalTracks;
                }

                var bytes = ReadSodaLocalFile(path);
                var tracks = ParseSodaLocalTracks(bytes);
                _sodaLocalTracks = tracks;
                _sodaLocalLength = bytes.Length;
                _sodaLocalWrite = info.LastWriteTimeUtc;
                return tracks;
            }
        }
        catch (Exception exception)
        {
            RadioLog.Info($"汽水本地封面缓存读取失败：{exception.Message}");
            return [];
        }
    }

    private static byte[] ReadSodaLocalFile(string path)
    {
        // 汽水自己开着这个文件，普通 File.ReadAllBytes 会报“被另一个进程占用”，这里允许共享读写删除。
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static SodaLocalTrack[] ParseSodaLocalTracks(byte[] bytes)
    {
        var tracks = new List<SodaLocalTrack>();
        var search = 0;

        while (true)
        {
            var markerAt = bytes.AsSpan(search).IndexOf(SodaLocalMarker);
            if (markerAt < 0) break;
            markerAt += search;

            var idAt = markerAt + SodaLocalMarker.Length;
            if (!IsAsciiDigits(bytes, idAt, 19))
            {
                search = markerAt + 1;
                continue;
            }

            var titleAt = idAt + 19;
            if (titleAt >= bytes.Length)
            {
                search = titleAt;
                continue;
            }

            // 标题前的字段头会随标题长度变长，0xAB/0xAF 是一位，0xD9 0x23 这种是两位。
            var titlePrefix = bytes[titleAt];
            titleAt += titlePrefix is >= 0xC0 and <= 0xDF ? 2
                : titlePrefix is >= 0xE0 and <= 0xEF ? 3
                : 1;

            var trackAt = bytes.AsSpan(titleAt).IndexOf(SodaLocalTrackMarker);
            if (trackAt < 0) break;
            trackAt += titleAt;

            if (trackAt - titleAt > 200)
            {
                search = trackAt;
                continue;
            }

            var title = Encoding.UTF8.GetString(bytes, titleAt, trackAt - titleAt);
            var coverAt = trackAt + SodaLocalTrackMarker.Length;
            var coverWindowEnd = Math.Min(bytes.Length, coverAt + 96);
            var uriAt = bytes.AsSpan(coverAt, coverWindowEnd - coverAt).IndexOf(SodaLocalCoverPrefix);
            if (uriAt < 0)
            {
                search = coverAt;
                continue;
            }
            uriAt += coverAt;

            var uriEnd = uriAt;
            while (uriEnd < bytes.Length && IsSodaUriChar(bytes[uriEnd])) uriEnd++;
            if (uriEnd - uriAt < 10)
            {
                search = coverAt;
                continue;
            }

            var uri = Encoding.UTF8.GetString(bytes, uriAt, uriEnd - uriAt);
            var baseUrl = FindSodaBaseUrl(bytes, uriEnd) ?? SodaImageBase;

            var next = bytes.AsSpan(markerAt + 1).IndexOf(SodaLocalMarker);
            var recordEnd = next < 0 ? Math.Min(bytes.Length, markerAt + 20000) : markerAt + 1 + next;
            var raw = Encoding.UTF8.GetString(bytes, markerAt, recordEnd - markerAt);

            tracks.Add(new SodaLocalTrack(
                title,
                raw,
                uri,
                baseUrl,
                SodaRequestTime(raw)));

            search = recordEnd;
        }

        return tracks.ToArray();
    }

    private static string? FindSodaBaseUrl(byte[] bytes, int start)
    {
        var end = Math.Min(bytes.Length, start + 64);
        var at = bytes.AsSpan(start, end - start).IndexOf("https://"u8);
        if (at < 0) return null;

        at += start;
        var baseEnd = at;
        while (baseEnd < bytes.Length && bytes[baseEnd] != (byte)'"' && bytes[baseEnd] >= 0x20) baseEnd++;

        var value = Encoding.UTF8.GetString(bytes, at, baseEnd - at);
        return value.EndsWith("/img/", StringComparison.Ordinal) ? value : null;
    }

    private static long SodaRequestTime(string raw)
    {
        var at = raw.IndexOf("\"req_time\":", StringComparison.Ordinal);
        if (at < 0) return 0;

        at += 11;
        var end = at;
        while (end < raw.Length && raw[end] is >= '0' and <= '9') end++;
        return long.TryParse(raw.AsSpan(at, end - at), out var value) ? value : 0;
    }

    private static bool IsAsciiDigits(byte[] bytes, int start, int count)
    {
        if (start < 0 || start + count > bytes.Length) return false;
        for (var index = start; index < start + count; index++)
        {
            if (bytes[index] is < (byte)'0' or > (byte)'9') return false;
        }

        return true;
    }

    private static bool IsSodaUriChar(byte value) =>
        value is >= (byte)'a' and <= (byte)'z' or >= (byte)'A' and <= (byte)'Z' or >= (byte)'0' and <= (byte)'9'
        || value is (byte)'/' or (byte)'-' or (byte)'_' or (byte)'.';

    private static string? SodaLocalCoverUrl(string baseUrl, string uri)
    {
        if (!uri.StartsWith("tos-cn-", StringComparison.Ordinal)) return null;

        var url = baseUrl.EndsWith('/') ? $"{baseUrl}{uri}~c5.jpg" : $"{baseUrl}/{uri}~c5.jpg";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed) ||
            parsed.Scheme != Uri.UriSchemeHttps ||
            !parsed.Host.EndsWith(".douyinpic.com", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return url;
    }

    private async Task<string?> FindSodaCoverAsync(string title, string artist)
    {
        foreach (var endpoint in SodaApis)
        {
            try
            {
                var cover = await TryFindSodaCoverAsync(endpoint, title, artist).ConfigureAwait(false);
                if (cover is not null) return cover;
            }
            catch (Exception exception)
            {
                RadioLog.Info($"汽水封面接口失败（{endpoint}）：{exception.Message}");
            }
        }

        return null;
    }

    private static async Task<string?> TryFindSodaCoverAsync(string endpoint, string title, string artist)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;

        var artistKey = SongTitleNormalizer.ArtistKey(artist);

        // 汽水搜索按歌名返回一列结果，n 是第几个；同名翻唱和版本曲不少，
        // 逐个对标题和主歌手，别拿 (Live)/(TV ver.) 的图凑数。
        for (var index = 1; index <= 8; index++)
        {
            var request = $"{endpoint}?msg={Uri.EscapeDataString(title.Trim())}&n={index}&type=json";
            using var response = await SodaHttp.GetAsync(request).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) continue;

            using var document = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync().ConfigureAwait(false));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) continue;

            if (!SodaTitleMatches(title, StringProperty(root, "title"))) continue;
            if (artistKey.Length > 0 && !SodaArtistMatches(StringProperty(root, "singer"), artistKey)) continue;

            var cover = SodaOriginalCover(StringProperty(root, "cover"));
            if (cover is not null) return cover;
        }

        return null;
    }

    private static bool SodaTitleMatches(string source, string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return false;

        var sourceTitle = source.Trim();
        var candidateTitle = candidate.Trim();
        if (string.Equals(sourceTitle, candidateTitle, StringComparison.OrdinalIgnoreCase)) return true;
        if (!string.Equals(
                SongTitleNormalizer.Key(sourceTitle),
                SongTitleNormalizer.Key(candidateTitle),
                StringComparison.Ordinal)) return false;

        // Key 会把括号后缀抹掉，这里再把后缀补回来，避免把 Live / TV ver. 当成原曲。
        return string.Equals(TitleSuffix(sourceTitle), TitleSuffix(candidateTitle), StringComparison.Ordinal);
    }

    private static string TitleSuffix(string title)
    {
        var index = title.IndexOfAny(new[] { '(', '（' });
        return index < 0 ? string.Empty : title[index..].Trim();
    }

    private static bool SodaArtistMatches(string? singer, string artistKey)
    {
        if (string.IsNullOrWhiteSpace(singer)) return false;

        return SongTitleNormalizer.SplitArtists(singer)
            .Any(name => string.Equals(SongTitleNormalizer.ArtistKey(name), artistKey, StringComparison.Ordinal));
    }

    /// <summary>接口给的是 375 缩略图，去掉尺寸后缀就是汽水原图。</summary>
    private static string? SodaOriginalCover(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return null;
        if (!uri.Host.EndsWith(".douyinpic.com", StringComparison.OrdinalIgnoreCase)) return null;

        var marker = raw.IndexOf("~c5_", StringComparison.OrdinalIgnoreCase);
        if (marker < 0) return raw;

        var dot = raw.LastIndexOf('.');
        return dot > marker ? raw[..marker] + "~c5" + raw[dot..] : raw;
    }

    private static string? StringProperty(JsonElement element, string name)
    {
        return element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static bool KuGouArtistMatches(JsonElement item, string artistKey)
    {
        if (item.TryGetProperty("Singers", out var singers) && singers.ValueKind == JsonValueKind.Array)
        {
            foreach (var singer in singers.EnumerateArray())
            {
                if (NameMatches(singer, "name", artistKey) || NameMatches(singer, "hl", artistKey)) return true;
            }
        }

        var singerName = item.TryGetProperty("SingerName", out var singerValue) ? singerValue.GetString() : null;
        if (string.IsNullOrWhiteSpace(singerName)) return false;

        return SongTitleNormalizer.SplitArtists(singerName)
            .Any(name => string.Equals(SongTitleNormalizer.ArtistKey(name), artistKey, StringComparison.Ordinal));
    }

    private static bool ArtistMatches(JsonElement item, string property, string artistKey)
    {
        if (!item.TryGetProperty(property, out var singers) || singers.ValueKind != JsonValueKind.Array) return false;

        foreach (var singer in singers.EnumerateArray())
        {
            if (NameMatches(singer, "name", artistKey)) return true;
        }

        return false;
    }

    private static bool NameMatches(JsonElement item, string property, string artistKey)
    {
        var name = item.TryGetProperty(property, out var value) ? value.GetString() : null;
        return !string.IsNullOrWhiteSpace(name) &&
               string.Equals(SongTitleNormalizer.ArtistKey(name), artistKey, StringComparison.Ordinal);
    }

    private sealed record SodaLocalTrack(
        string Title,
        string Raw,
        string CoverUri,
        string BaseUrl,
        long RequestTime);
}
