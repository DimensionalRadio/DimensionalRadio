using System.Text.Json;
using System.Text.Json.Serialization;
using DimensionalRadio.Core.Plugins;

namespace DimensionalRadio.Core.Themes;

/// <summary>独立样式包仓库清单中的一条记录。</summary>
public sealed record ThemeCatalogEntry(
    string Id,
    string Name,
    string Description,
    string Author,
    string Version,
    bool IsRichTheme = false,
    IReadOnlyDictionary<string, string>? Colors = null,
    string? PreviewUrl = null,
    string Homepage = "",
    string? DownloadUrl = null,
    string? Md5 = null,
    string? Sha256 = null,
    long Size = 0,
    string? Notes = null,
    string? TermsOfUse = null,
    string? PrivacyPolicy = null)
{
    public bool CanDownload => !string.IsNullOrWhiteSpace(DownloadUrl);

    public bool HasLegalNotice =>
        !string.IsNullOrWhiteSpace(TermsOfUse) || !string.IsNullOrWhiteSpace(PrivacyPolicy);

    /// <summary>转为 kind=theme 的 PluginEntry，复用现有下载校验与安装/卸载链路。</summary>
    public PluginEntry ToPluginEntry() => new(
        Id: Id,
        Name: Name,
        Description: Description,
        Author: Author,
        Version: Version,
        Kind: "theme",
        Homepage: Homepage,
        DownloadUrl: DownloadUrl,
        Md5: Md5,
        Sha256: Sha256,
        Notes: Notes,
        TermsOfUse: TermsOfUse,
        PrivacyPolicy: PrivacyPolicy);
}

/// <summary>
/// 从独立样式包仓库拉取清单与签名（DimensionalRadio/DimensionalRadio-Themes）。
/// 走与插件仓库相同的多镜像回退和维护者 ECDsa 验签规则。
/// </summary>
public sealed class ThemeCatalog
{
    public const string Repository = "DimensionalRadio/DimensionalRadio-Themes";
    public const string IndexPath = "themes.json";
    public const string SignaturePath = "themes.json.sig";
    private const string Branch = "main";
    private const string UserAgent = "DimensionalRadio/1.0";
    private const int MaxManifestBytes = 2 * 1024 * 1024;

    private static readonly HttpClient Http = CreateClient();
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly PluginMirror _mirror;

    public ThemeCatalog(PluginMirror mirror) => _mirror = mirror;

    public async Task<IReadOnlyList<ThemeCatalogEntry>> FetchAsync(CancellationToken cancellationToken = default)
    {
        var manifest = await FetchSignedManifestAsync(cancellationToken);
        return ParseIndex(manifest);
    }

    private async Task<string> FetchSignedManifestAsync(CancellationToken cancellationToken)
    {
        foreach (var mirror in FetchOrder())
        {
            var json = await TryFetchFromMirrorAsync(mirror, cancellationToken);
            if (json is not null) return json;
        }

        // 镜像全部不可用或签名没同步齐时，回退 GitHub Raw / gh-proxy 不缓存直连。
        var freshJson = await PluginCatalog.FetchUncachedRawAsync(Repository, Branch, IndexPath, UserAgent, cancellationToken);
        var freshSig = await PluginCatalog.FetchUncachedRawAsync(Repository, Branch, SignaturePath, UserAgent, cancellationToken);
        if (freshJson is not null && freshSig is not null)
        {
            if (PluginManifestSignature.Verify(freshJson, freshSig)) return freshJson;
            throw new ThemePackageException("样式包清单签名校验失败，已拒绝使用");
        }

        throw new ThemePackageException("连不上样式包仓库");
    }

    private IEnumerable<PluginMirror> FetchOrder()
    {
        yield return _mirror;
        foreach (var mirror in PluginCatalog.AllMirrors)
        {
            if (mirror != _mirror) yield return mirror;
        }
    }

    private static async Task<string?> TryFetchFromMirrorAsync(PluginMirror mirror, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));

        try
        {
            var manifestTask = GetTextAsync(PluginCatalog.BuildRawUrl(mirror, Repository, Branch, IndexPath), timeout.Token);
            var signatureTask = GetTextAsync(PluginCatalog.BuildRawUrl(mirror, Repository, Branch, SignaturePath), timeout.Token);
            await Task.WhenAll(manifestTask, signatureTask);

            var json = manifestTask.Result;
            var signature = signatureTask.Result;
            if (PluginManifestSignature.Verify(json, signature)) return json;

            RadioLog.Warn($"{PluginCatalog.GetDisplayName(mirror)}的样式包清单签名对不上，换下一条线路");
        }
        catch (ThemePackageException exception)
        {
            RadioLog.Warn($"从{PluginCatalog.GetDisplayName(mirror)}拉取样式包清单失败：{exception.Message}");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            RadioLog.Warn($"{PluginCatalog.GetDisplayName(mirror)}拉取样式包清单超时，换下一条线路");
        }

        return null;
    }

    private static async Task<string> GetTextAsync(string url, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ThemePackageException("连接样式包仓库超时");
        }
        catch (HttpRequestException exception)
        {
            throw new ThemePackageException($"连不上样式包仓库：{exception.Message}");
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var reason = string.IsNullOrWhiteSpace(response.ReasonPhrase) ? string.Empty : $" {response.ReasonPhrase}";
                throw new ThemePackageException($"HTTP {(int)response.StatusCode}{reason}");
            }

            if (response.Content.Headers.ContentLength is > MaxManifestBytes)
                throw new ThemePackageException("样式包清单体积异常");

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var memory = new MemoryStream();
            var buffer = new byte[16384];
            int total = 0;
            int read;

            while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
            {
                total += read;
                if (total > MaxManifestBytes)
                    throw new ThemePackageException("样式包清单体积异常");
                memory.Write(buffer, 0, read);
            }

            return System.Text.Encoding.UTF8.GetString(memory.GetBuffer(), 0, (int)memory.Length);
        }
    }

    internal static IReadOnlyList<ThemeCatalogEntry> ParseIndex(string json)
    {
        try
        {
            var index = JsonSerializer.Deserialize<ThemeIndex>(json, JsonOptions);
            return index?.Themes ?? [];
        }
        catch (JsonException)
        {
            throw new ThemePackageException("样式包清单不是有效的 JSON");
        }
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        return client;
    }

    private sealed class ThemeIndex
    {
        [JsonPropertyName("themes")] public List<ThemeCatalogEntry>? Themes { get; set; }
    }
}
