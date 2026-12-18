using System.Text.Json;
using System.Text.Json.Serialization;

namespace DimensionalRadio.Core.Media.Notes;

/// <summary>«献给麻枝准先生的光玉»里的一条寄语：原文、署名、语种，以及接口给的中/日/英译文（没有就是 null）。</summary>
public sealed record KeyWishItem(string Content, string Author, string Language, string? TranslationZh,
    string? TranslationJa = null, string? TranslationEn = null);

/// <summary>
/// 拉«献给麻枝准先生的光玉»的播放器接入接口（v1）。服务端随机给一批，客户端不传参；
/// 成功的整批写本地缓存并按返回的 cacheSeconds 算有效期（12 小时），过期后停止展示旧内容、下次需要时再刷新。
/// 429/503 按 Retry-After 退避，其他失败按 1 分钟起翻倍、最多 1 小时退避。
/// </summary>
public sealed class KeyWishes
{
    private const string Endpoint = "https://key.richardliuda.top/api/wish/player/v1";

    // 接口没给 cacheSeconds 时的兜底有效期（文档当前是 43200 秒）。
    private const int DefaultCacheSeconds = 43200;
    private static readonly TimeSpan MinNetworkBackoff = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan MaxNetworkBackoff = TimeSpan.FromHours(1);

    private static readonly HttpClient Http = CreateHttp();
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly object _cacheGate = new();
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private WishCache? _cache;
    // 退避到期前不再发请求；只在内存里记，重启后最多多发一次。
    private DateTimeOffset _retryAfter;
    private TimeSpan _networkBackoff = MinNetworkBackoff;

    /// <summary>本地缓存文件，和设置、插件索引一起放在程序数据目录。</summary>
    public static string CachePath => Path.Combine(AppPaths.Root, "key-wishes-cache.json");

    /// <summary>随机取一段寄语：先用本地缓存（没过有效期就直接用），过期或没有才去接口拉一批新的存下来。</summary>
    public async Task<IReadOnlyList<KeyWishItem>> GetRandomAsync(int count, CancellationToken cancellationToken = default)
    {
        if (count <= 0) return [];

        var cache = await EnsureCacheAsync(cancellationToken).ConfigureAwait(false);
        var items = cache?.Items;
        if (items is not { Count: > 0 }) return [];
        if (items.Count <= count) return items;

        var pool = items.ToArray();
        Random.Shared.Shuffle(pool);
        return pool[..count];
    }

    /// <summary>有效期内直接用缓存；过期了串行拉一次（多窗口/连续切歌只发一个请求），拉不到就空着不展示旧内容。</summary>
    private async Task<WishCache?> EnsureCacheAsync(CancellationToken cancellationToken)
    {
        var cached = LoadCache();
        if (IsFresh(cached)) return cached;

        await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cached = LoadCache();
            if (IsFresh(cached)) return cached;

            if (DateTimeOffset.Now < _retryAfter) return null;

            var fetched = await FetchAsync(cancellationToken).ConfigureAwait(false);
            if (fetched is null) return null;

            SaveCache(fetched);
            return fetched;
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    /// <summary>从首次成功获取起算有效期，读取缓存不续期；接口确认空批次也算有效缓存。</summary>
    private static bool IsFresh(WishCache? cache)
    {
        if (cache is null) return false;
        var seconds = cache.CacheSeconds > 0 ? cache.CacheSeconds : DefaultCacheSeconds;
        return DateTimeOffset.Now - cache.FetchedAt < TimeSpan.FromSeconds(seconds);
    }

    private WishCache? LoadCache()
    {
        lock (_cacheGate)
        {
            if (_cache is not null) return _cache;

            try
            {
                if (File.Exists(CachePath))
                {
                    var cache = JsonSerializer.Deserialize<WishCache>(File.ReadAllText(CachePath), JsonOptions);
                    if (cache is not null) _cache = cache;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
                RadioLog.Info($"光玉寄语缓存读不出来，按没有缓存处理：{exception.Message}");
            }

            return _cache;
        }
    }

    private void SaveCache(WishCache cache)
    {
        lock (_cacheGate) _cache = cache;

        try
        {
            AppPaths.EnsureCreated();
            var temp = CachePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(cache, JsonOptions));
            File.Move(temp, CachePath, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            RadioLog.Info($"光玉寄语缓存写不进去：{exception.Message}");
        }
    }

    /// <summary>不带参数请求整批寄语；成功返回整批（可能是空数组），失败返回 null 并安排下一次可请求时间。</summary>
    private async Task<WishCache?> FetchAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var response = await Http.GetAsync(Endpoint, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var status = (int)response.StatusCode;
                var wait = status is 429 or 503
                    ? RetryAfter(response, status == 503 ? 900 : 60)
                    : NextNetworkBackoff();
                ScheduleRetry(wait);
                RadioLog.Info($"光玉寄语接口返回 {status}，{Math.Ceiling(wait.TotalSeconds)} 秒后再试");
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("items", out var items) ||
                items.ValueKind != JsonValueKind.Array)
            {
                ScheduleRetry(NextNetworkBackoff());
                RadioLog.Info("光玉寄语返回格式不对，先不用");
                return null;
            }

            _retryAfter = default;
            _networkBackoff = MinNetworkBackoff;
            return new WishCache
            {
                FetchedAt = DateTimeOffset.Now,
                CacheSeconds = ParseCacheSeconds(root),
                Items = Parse(root).ToList()
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            ScheduleRetry(NextNetworkBackoff());
            RadioLog.Info($"光玉寄语获取失败：{exception.Message}");
            return null;
        }
    }

    private void ScheduleRetry(TimeSpan wait)
    {
        // 文档要求等待期结束后加一点随机延迟。
        _retryAfter = DateTimeOffset.Now + wait + TimeSpan.FromMilliseconds(Random.Shared.Next(0, 5000));
    }

    private TimeSpan NextNetworkBackoff()
    {
        var current = _networkBackoff;
        _networkBackoff = TimeSpan.FromTicks(Math.Min(current.Ticks * 2, MaxNetworkBackoff.Ticks));
        return current;
    }

    /// <summary>429/503 的 Retry-After（秒）；没有就按文档给的下限，且不低于下限。</summary>
    private static TimeSpan RetryAfter(HttpResponseMessage response, int minSeconds)
    {
        var minimum = TimeSpan.FromSeconds(minSeconds);
        var header = response.Headers.RetryAfter;
        TimeSpan? wait = header?.Delta;
        if (wait is null && header?.Date is { } date) wait = date - DateTimeOffset.Now;
        return wait is { } value && value > minimum ? value : minimum;
    }

    /// <summary>接口给的缓存秒数；没有、不是数字或不是正数就按默认 12 小时。</summary>
    public static int ParseCacheSeconds(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("cacheSeconds", out var value) &&
            value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt32(out var seconds) &&
            seconds > 0)
            return seconds;

        return DefaultCacheSeconds;
    }

    /// <summary>解析接口返回的 items；字段按接口的中文键名原样读，缺内容或格式不对的条目直接跳过。</summary>
    public static IReadOnlyList<KeyWishItem> Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return [];
        if (!root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return [];

        var wishes = new List<KeyWishItem>(items.GetArrayLength());
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;

            var content = ReadString(item, "内容")?.Trim();
            if (string.IsNullOrEmpty(content)) continue;

            var author = ReadString(item, "署名")?.Trim() ?? string.Empty;
            var language = ReadString(item, "语种")?.Trim() ?? string.Empty;
            var translations = item.TryGetProperty("译文", out var value) && value.ValueKind == JsonValueKind.Object
                ? value
                : default;

            wishes.Add(new KeyWishItem(content, author, language,
                CleanText(ReadString(translations, "zh")),
                CleanText(ReadString(translations, "ja")),
                CleanText(ReadString(translations, "en"))));
        }

        return wishes;
    }

    private static string? CleanText(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? ReadString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static HttpClient CreateHttp()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "DimensionalRadio");
        return client;
    }

    private sealed class WishCache
    {
        [JsonPropertyName("fetchedAt")] public DateTimeOffset FetchedAt { get; set; }
        [JsonPropertyName("cacheSeconds")] public int CacheSeconds { get; set; }
        [JsonPropertyName("items")] public List<KeyWishItem> Items { get; set; } = [];
    }
}