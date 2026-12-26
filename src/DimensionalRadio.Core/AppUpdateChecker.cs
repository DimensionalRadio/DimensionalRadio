using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using DimensionalRadio.Core.Plugins;
using DimensionalRadio.Core.Storage;

namespace DimensionalRadio.Core;

public enum AppUpdateStatus
{
    UpToDate,
    UpdateAvailable,
    Failed
}

public sealed record AppUpdateResult(
    AppUpdateStatus Status,
    string CurrentVersion,
    string? LatestVersion = null,
    string? Title = null,
    string? ReleaseNotes = null,
    string? DownloadUrl = null,
    string? ErrorMessage = null,
    string? AssetName = null,
    string? AssetDownloadUrl = null,
    string? ExpectedSha256 = null,
    string? ChecksumFileUrl = null,
    bool IsMandatory = false,
    string? MandatoryReason = null)
{
    public bool HasDirectAsset => !string.IsNullOrWhiteSpace(AssetDownloadUrl) && !string.IsNullOrWhiteSpace(AssetName);
}

/// <summary>
/// 主程序版本检查与在线更新日志拉取（复用全局「仓库线路」加速）。
/// </summary>
public static class AppUpdateChecker
{
    private const string Repo = "DimensionalRadio/DimensionalRadio";
    private const string LatestReleaseApi = $"https://api.github.com/repos/{Repo}/releases/latest";
    private const string ReleasesListApi = $"https://api.github.com/repos/{Repo}/releases?per_page=15";
    private const string ReleasesPageUrl = $"https://github.com/{Repo}/releases";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(8) };
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public static async Task<AppUpdateResult> CheckAsync(
        string currentVersion,
        PluginMirror mirror = PluginMirror.GitHub,
        CancellationToken cancellationToken = default)
    {
        if (string.Equals(Environment.GetEnvironmentVariable("DIMRADIO_PREVIEW_FORCE_UPDATE"), "1", StringComparison.Ordinal))
        {
            return new AppUpdateResult(
                AppUpdateStatus.UpdateAvailable,
                currentVersion,
                "9.9.9",
                "次元电台 v9.9.9（强制更新预览）",
                "### ✨ 重要更新\n- 包含关键兼容与接口调整，需要升级后继续使用。",
                ReleasesPageUrl,
                IsMandatory: true,
                MandatoryReason: "此版本包含重要更新，请升级后继续使用。");
        }

        if (string.Equals(Environment.GetEnvironmentVariable("DIMRADIO_PREVIEW_UPDATE"), "1", StringComparison.Ordinal))
        {
            return new AppUpdateResult(
                AppUpdateStatus.UpdateAvailable,
                currentVersion,
                "1.1.0",
                "次元电台 v1.1.0（预览示例）",
                "### ✨ 更新亮点\n- 新增样式包预览缩略图与一键本地导入。\n- 切歌灵动岛支持悬停原地切换曲目与播放/暂停。\n- 外观页新增「强调色跟随音乐封面主色」，桌面挂件实时同步换装。\n\n### 🛠️ 优化与修复\n- 修复较重页面切换动效偶发不明显的问题。\n- 优化部分场景切换时的内存占用。",
                ReleasesPageUrl);
        }

        UpdatePolicy? policy = null;

        try
        {
            // 先拿强更策略：它决定能不能继续用，不能因为 Release API 挂了就把人放过去。
            // 策略本身走不走缓存的直连线路，失败时返回 null，不影响普通更新检查。
            policy = await FetchUpdatePolicyAsync(currentVersion, cancellationToken);
            var isMandatory = IsMandatoryPolicy(policy, currentVersion);

            using var response = await SendApiWithMirrorAsync(LatestReleaseApi, currentVersion, mirror, cancellationToken);

            // 仓库刚建立尚未发布首个 Release 时返回 404，按已是最新处理；但命中强更策略时仍需拦截。
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                if (isMandatory) return MandatoryPolicyResult(policy!, currentVersion);
                return new AppUpdateResult(AppUpdateStatus.UpToDate, currentVersion, currentVersion);
            }

            if (!response.IsSuccessStatusCode)
            {
                if (isMandatory) return MandatoryPolicyResult(policy!, currentVersion);
                return new AppUpdateResult(AppUpdateStatus.Failed, currentVersion,
                    ErrorMessage: $"无法连接更新服务（HTTP {(int)response.StatusCode}）");
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            var release = JsonSerializer.Deserialize<GitHubRelease>(json, JsonOptions);
            if (release is null || string.IsNullOrWhiteSpace(release.TagName))
            {
                if (isMandatory) return MandatoryPolicyResult(policy!, currentVersion);
                return new AppUpdateResult(AppUpdateStatus.UpToDate, currentVersion, currentVersion);
            }

            var latestText = NormalizeVersionText(release.TagName);
            if (!isMandatory && !IsNewerVersion(currentVersion, latestText))
                return new AppUpdateResult(AppUpdateStatus.UpToDate, currentVersion, latestText);

            var notes = string.IsNullOrWhiteSpace(release.Body)
                ? "本次更新包含功能优化与问题修复。"
                : release.Body.Trim();

            // 优先选 .exe 安装程序，其次选 .zip 便携包。
            var asset = release.Assets?
                .Where(a => !string.IsNullOrWhiteSpace(a.BrowserDownloadUrl) && !string.IsNullOrWhiteSpace(a.Name))
                .OrderBy(a => a.Name!.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? 0
                            : a.Name!.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? 1 : 2)
                .FirstOrDefault(a =>
                    a.Name!.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                    a.Name!.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));

            var checksumAsset = release.Assets?.FirstOrDefault(a =>
                !string.IsNullOrWhiteSpace(a.BrowserDownloadUrl) &&
                string.Equals(a.Name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase));

            return new AppUpdateResult(
                AppUpdateStatus.UpdateAvailable,
                currentVersion,
                latestText,
                string.IsNullOrWhiteSpace(release.Name) ? $"v{latestText}" : release.Name.Trim(),
                notes,
                string.IsNullOrWhiteSpace(release.HtmlUrl) ? ReleasesPageUrl : release.HtmlUrl,
                AssetName: asset?.Name,
                AssetDownloadUrl: asset?.BrowserDownloadUrl,
                ExpectedSha256: ExtractSha256FromDigest(asset?.Digest),
                ChecksumFileUrl: checksumAsset?.BrowserDownloadUrl,
                IsMandatory: isMandatory,
                MandatoryReason: isMandatory ? policy!.Reason : null);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (IsMandatoryPolicy(policy, currentVersion)) return MandatoryPolicyResult(policy!, currentVersion);
            return new AppUpdateResult(AppUpdateStatus.Failed, currentVersion, ErrorMessage: "检查更新超时，请检查网络连接");
        }
        catch (Exception exception)
        {
            RadioLog.Warn("检查更新失败", exception);
            if (IsMandatoryPolicy(policy, currentVersion)) return MandatoryPolicyResult(policy!, currentVersion);
            return new AppUpdateResult(AppUpdateStatus.Failed, currentVersion, ErrorMessage: "检查更新失败，请稍后重试");
        }
    }

    /// <summary>
    /// 优先按「仓库线路」实时拉取 GitHub Releases 历史版本并拼成 Markdown；
    /// 尚无 Release 或 API 受限时，尝试按所选镜像拉取主仓 CHANGELOG.md，仍失败则返回 null 回退本地文件。
    /// </summary>
    public static async Task<string?> FetchChangelogMarkdownAsync(
        string currentVersion,
        PluginMirror mirror = PluginMirror.GitHub,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await SendApiWithMirrorAsync(ReleasesListApi, currentVersion, mirror, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                var json = await response.Content.ReadAsStringAsync(cancellationToken);
                var releases = JsonSerializer.Deserialize<List<GitHubRelease>>(json, JsonOptions);
                var published = releases?
                    .Where(r => !r.Draft && !string.IsNullOrWhiteSpace(r.TagName))
                    .ToArray();

                if (published is { Length: > 0 })
                {
                    var sections = new List<string>(published.Length);
                    foreach (var r in published)
                    {
                        var title = string.IsNullOrWhiteSpace(r.Name) ? r.TagName!.Trim() : r.Name.Trim();
                        var date = r.PublishedAt is { } dt ? $"（{dt.ToLocalTime():yyyy-MM-dd}）" : string.Empty;
                        var body = string.IsNullOrWhiteSpace(r.Body) ? "本次更新包含功能优化与问题修复。" : r.Body.Trim();
                        sections.Add($"## {title}{date}\n\n{body}");
                    }

                    return "# 更新日志\n\n" + string.Join("\n\n---\n\n", sections);
                }
            }
        }
        catch (Exception exception)
        {
            RadioLog.Warn("拉取 GitHub Releases 更新日志失败，尝试拉取远端 CHANGELOG.md", exception);
        }

        // 回退按当前仓库线路拉取主仓 CHANGELOG.md
        try
        {
            var rawUrl = PluginCatalog.BuildRawUrl(mirror, Repo, "main", "CHANGELOG.md");
            using var req = new HttpRequestMessage(HttpMethod.Get, rawUrl);
            req.Headers.UserAgent.Add(new ProductInfoHeaderValue("DimensionalRadio", NormalizeVersionText(currentVersion)));
            using var resp = await Http.SendAsync(req, cancellationToken);
            if (resp.IsSuccessStatusCode)
            {
                var md = await resp.Content.ReadAsStringAsync(cancellationToken);
                if (!string.IsNullOrWhiteSpace(md)) return md;
            }
        }
        catch (Exception exception)
        {
            RadioLog.Warn("拉取远端 CHANGELOG.md 失败，回退本地文件", exception);
        }

        return null;
    }

    private static readonly Regex PrivacyVersionRegex = new(
        @"最近更新[：:]\s*(\d{4}-\d{2}-\d{2})",
        RegexOptions.Compiled);

    /// <summary>远端隐私政策本地缓存路径（与随包 PRIVACY.md 取日期较新的一份）。</summary>
    public static string PrivacyCachePath => Path.Combine(AppPaths.Root, "PRIVACY.cache.md");

    /// <summary>从隐私政策正文提取「最近更新：YYYY-MM-DD」作为版本号；非法或超出明天（防伪造未来日期）时回退随包常量。</summary>
    public static string ExtractPrivacyPolicyVersion(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
            return RadioSettings.CurrentPrivacyPolicyVersion;

        var match = PrivacyVersionRegex.Match(markdown);
        if (!match.Success)
            return RadioSettings.CurrentPrivacyPolicyVersion;

        var raw = match.Groups[1].Value;
        if (!DateOnly.TryParseExact(raw, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            return RadioSettings.CurrentPrivacyPolicyVersion;

        var maxAllowed = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(1));
        return parsed <= maxAllowed ? raw : RadioSettings.CurrentPrivacyPolicyVersion;
    }

    /// <summary>比较随包 PRIVACY.md 与本地缓存 PRIVACY.cache.md，返回日期较新的一份正文。</summary>
    public static string LoadBestLocalPrivacyMarkdown()
    {
        var bundledPath = Path.Combine(AppContext.BaseDirectory, "PRIVACY.md");
        var bundled = File.Exists(bundledPath) ? File.ReadAllText(bundledPath) : null;
        var cached = File.Exists(PrivacyCachePath) ? File.ReadAllText(PrivacyCachePath) : null;

        if (!string.IsNullOrWhiteSpace(bundled) && !string.IsNullOrWhiteSpace(cached))
        {
            var bundledVer = ExtractPrivacyPolicyVersion(bundled);
            var cachedVer = ExtractPrivacyPolicyVersion(cached);
            return string.CompareOrdinal(cachedVer, bundledVer) > 0 ? cached : bundled;
        }

        if (!string.IsNullOrWhiteSpace(cached)) return cached;
        if (!string.IsNullOrWhiteSpace(bundled)) return bundled;
        return "# 隐私政策\n\n次元电台是一款本地运行的桌面程序，没有账号体系。";
    }

    /// <summary>按当前仓库线路拉取主仓最新 PRIVACY.md 并原子更新本地缓存；失败返回 null。</summary>
    public static async Task<string?> FetchPrivacyMarkdownAsync(
        string currentVersion,
        PluginMirror mirror,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(6));

            var rawUrl = PluginCatalog.BuildRawUrl(mirror, Repo, "main", "PRIVACY.md");
            using var req = new HttpRequestMessage(HttpMethod.Get, rawUrl);
            req.Headers.UserAgent.Add(new ProductInfoHeaderValue("DimensionalRadio", NormalizeVersionText(currentVersion)));
            using var resp = await Http.SendAsync(req, timeoutCts.Token);
            if (!resp.IsSuccessStatusCode) return null;

            var md = await resp.Content.ReadAsStringAsync(timeoutCts.Token);
            if (string.IsNullOrWhiteSpace(md) || !md.Contains("# 隐私政策", StringComparison.Ordinal))
                return null;

            Directory.CreateDirectory(AppPaths.Root);
            var tempPath = PrivacyCachePath + ".tmp";
            File.WriteAllText(tempPath, md);
            File.Move(tempPath, PrivacyCachePath, overwrite: true);
            return md;
        }
        catch (Exception exception)
        {
            RadioLog.Warn("拉取远端 PRIVACY.md 失败，回退本地文件", exception);
            return null;
        }
    }

    private static async Task<string?> TryFetchOptionalTextAsync(
        string rawUrl,
        PluginMirror mirror,
        CancellationToken cancellationToken)
    {
        var candidates = mirror switch
        {
            PluginMirror.GitHub => new[] { rawUrl },
            _ => new[] { $"https://gh-proxy.com/{rawUrl}", rawUrl }
        };

        foreach (var url in candidates)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.UserAgent.ParseAdd("DimensionalRadio/1.0");
                using var resp = await Http.SendAsync(req, cancellationToken);
                if (!resp.IsSuccessStatusCode) continue;
                return await resp.Content.ReadAsStringAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
            }
        }
        return null;
    }


    /// <summary>
    /// 按「仓库线路」内置流式下载新版安装包到本地 updates 目录，实时汇报进度，
    /// 落盘前自动校验 SHA-256（优先使用 Release 原生 digest，缺失时自动拉取 SHA256SUMS.txt）。
    /// </summary>
    public static async Task<string> DownloadUpdateAsync(
        string assetUrl,
        string fileName,
        PluginMirror mirror,
        IProgress<double>? progress = null,
        string? expectedSha256 = null,
        string? checksumFileUrl = null,
        CancellationToken cancellationToken = default)
    {
        var updatesDir = Path.Combine(AppPaths.Root, "updates");
        Directory.CreateDirectory(updatesDir);
        var safeName = Path.GetFileName(fileName);
        var targetPath = Path.Combine(updatesDir, safeName);
        // 每次下载使用独立临时文件，避免并行触发更新时互相覆盖或清理对方的进度。
        var tempPath = $"{targetPath}.{Guid.NewGuid():N}.downloading";

        var apiExpected = NormalizeSha256(expectedSha256);
        string? expected = null;
        if (!string.IsNullOrWhiteSpace(checksumFileUrl))
            expected = await TryFetchExpectedSha256Async(checksumFileUrl, safeName, mirror, cancellationToken);

        if (string.IsNullOrWhiteSpace(expected))
            throw new InvalidDataException("更新包缺少有效的官方签名或校验值，已取消安装");

        if (apiExpected is not null && !string.Equals(apiExpected, expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("更新包校验值与官方签名清单不一致，已取消安装");

        cancellationToken.ThrowIfCancellationRequested();

        var candidates = mirror switch
        {
            PluginMirror.GitHub => new[] { assetUrl },
            _ => new[] { $"https://gh-proxy.com/{assetUrl}", assetUrl }
        };

        using var downloadClient = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        downloadClient.DefaultRequestHeaders.UserAgent.ParseAdd("DimensionalRadio/1.0");

        Exception? lastError = null;
        try
        {
            foreach (var url in candidates)
            {
                try
                {
                    using var response = await downloadClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                    if (!response.IsSuccessStatusCode)
                    {
                        lastError = new HttpRequestException($"HTTP {(int)response.StatusCode}");
                        continue;
                    }

                    var total = response.Content.Headers.ContentLength ?? -1L;
                    await using (var remote = await response.Content.ReadAsStreamAsync(cancellationToken))
                    await using (var local = File.Create(tempPath))
                    {
                        var buffer = new byte[81920];
                        long copied = 0;
                        int read;
                        while ((read = await remote.ReadAsync(buffer, cancellationToken)) > 0)
                        {
                            await local.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                            copied += read;
                            if (total > 0) progress?.Report(Math.Clamp((double)copied / total, 0, 1));
                        }
                    }

                    if (string.IsNullOrWhiteSpace(expected))
                    {
                        if (File.Exists(tempPath)) File.Delete(tempPath);
                        throw new InvalidDataException("无法获取安装包 SHA-256 校验值，已取消安装");
                    }

                    var actual = await ComputeFileSha256Async(tempPath, cancellationToken);
                    if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                    {
                        if (File.Exists(tempPath)) File.Delete(tempPath);
                        throw new InvalidDataException($"安装包 SHA-256 校验未通过，已拦截（期望 {expected[..12]}…，实际 {actual[..12]}…）");
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    File.Move(tempPath, targetPath, overwrite: true);
                    progress?.Report(1.0);
                    return targetPath;
                }
                catch (InvalidDataException)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    if (File.Exists(tempPath)) try { File.Delete(tempPath); } catch { }
                }
            }

            throw lastError ?? new HttpRequestException("下载更新失败");
        }
        catch (OperationCanceledException)
        {
            if (File.Exists(tempPath)) try { File.Delete(tempPath); } catch { }
            throw;
        }
    }

    private static async Task<string?> TryFetchExpectedSha256Async(
        string checksumUrl,
        string targetFileName,
        PluginMirror mirror,
        CancellationToken cancellationToken)
    {
        var candidates = mirror switch
        {
            PluginMirror.GitHub => new[] { checksumUrl },
            _ => new[] { $"https://gh-proxy.com/{checksumUrl}", checksumUrl }
        };

        foreach (var url in candidates)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.UserAgent.ParseAdd("DimensionalRadio/1.0");
                using var resp = await Http.SendAsync(req, cancellationToken);
                if (!resp.IsSuccessStatusCode) continue;

                var text = await resp.Content.ReadAsStringAsync(cancellationToken);
                // 必须同时拉取并验证维护者 ECDSA P-256 签名，缺失或验签失败一律拒绝。
                var sigText = await TryFetchOptionalTextAsync(checksumUrl + ".sig", mirror, cancellationToken);
                if (string.IsNullOrWhiteSpace(sigText) || !PluginManifestSignature.Verify(text, sigText))
                {
                    RadioLog.Warn("SHA256SUMS.txt 签名缺失或校验失败，拒绝该来源");
                    continue;
                }
                var parsed = ParseSha256FromChecksumFile(text, targetFileName);
                if (parsed is not null) return parsed;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
            }
        }

        return null;
    }


    public static string? ExtractSha256FromDigest(string? digest)
    {
        if (string.IsNullOrWhiteSpace(digest)) return null;
        var trimmed = digest.Trim();
        const string prefix = "sha256:";
        if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[prefix.Length..];
        return NormalizeSha256(trimmed);
    }

    public static string? ParseSha256FromChecksumFile(string content, string fileName)
    {
        foreach (var rawLine in content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Length < 65) continue;

            var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;

            var hash = NormalizeSha256(parts[0]);
            var name = parts[^1].TrimStart('*');
            if (hash is not null && string.Equals(name, fileName, StringComparison.OrdinalIgnoreCase))
                return hash;
        }
        return null;
    }


    private static string? NormalizeSha256(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim().ToLowerInvariant();
        return s.Length == 64 && s.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f')) ? s : null;
    }

    private static async Task<string> ComputeFileSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static async Task<HttpResponseMessage> SendApiWithMirrorAsync(
        string apiUrl,
        string currentVersion,
        PluginMirror mirror,
        CancellationToken cancellationToken)
    {
        var candidates = mirror switch
        {
            PluginMirror.GhProxy => new[] { $"https://gh-proxy.com/{apiUrl}", apiUrl },
            PluginMirror.GitHub => new[] { apiUrl },
            _ => new[] { apiUrl, $"https://gh-proxy.com/{apiUrl}" }
        };

        Exception? lastError = null;
        HttpResponseMessage? lastResponse = null;

        foreach (var url in candidates)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.UserAgent.Add(new ProductInfoHeaderValue("DimensionalRadio", NormalizeVersionText(currentVersion)));
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

                var response = await Http.SendAsync(request, cancellationToken);
                if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotFound)
                {
                    lastResponse?.Dispose();
                    return response;
                }

                lastResponse?.Dispose();
                lastResponse = response;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
            {
                lastError = ex;
            }
        }

        if (lastResponse is not null) return lastResponse;
        throw lastError ?? new HttpRequestException("无法连接更新服务");
    }

    internal static string NormalizeVersionText(string raw)
    {
        var trimmed = raw.Trim().TrimStart('v', 'V');
        var cut = trimmed.IndexOfAny(['-', '+']);
        return cut > 0 ? trimmed[..cut] : trimmed;
    }

    public static bool IsNewerVersion(string current, string latest)
    {
        if (!Version.TryParse(NormalizeVersionText(current), out var cur)) return false;
        if (!Version.TryParse(NormalizeVersionText(latest), out var lat)) return false;
        return lat > cur;
    }

    private static bool IsMandatoryPolicy(UpdatePolicy? policy, string currentVersion) =>
        policy is not null &&
        !string.IsNullOrWhiteSpace(policy.MinVersion) &&
        IsNewerVersion(currentVersion, policy.MinVersion);

    /// <summary>Release API 不可用时也按策略拦住旧版本：只给发布页，用户仍能下载安装。</summary>
    private static AppUpdateResult MandatoryPolicyResult(UpdatePolicy policy, string currentVersion)
    {
        var minVer = NormalizeVersionText(policy.MinVersion!);
        return new AppUpdateResult(
            AppUpdateStatus.UpdateAvailable,
            currentVersion,
            minVer,
            $"v{minVer}",
            "当前版本过低，请前往发布页下载最新版本。",
            ReleasesPageUrl,
            IsMandatory: true,
            MandatoryReason: policy.Reason);
    }

    private static async Task<UpdatePolicy?> FetchUpdatePolicyAsync(
        string currentVersion,
        CancellationToken cancellationToken)
    {
        // 强制更新策略不能走 jsDelivr / jsdMirror / Bili33 这类可能缓存数小时的镜像：
        // 用户明明该被拦下，却因为读到旧策略继续用旧版，正是这套机制最需要避免的漏网。
        var userAgent = $"DimensionalRadio/{NormalizeVersionText(currentVersion)}";
        var json = await PluginCatalog.FetchUncachedRawAsync(Repo, "main", "update-policy.json", userAgent, cancellationToken);
        if (string.IsNullOrWhiteSpace(json)) return null;

        var signature = await PluginCatalog.FetchUncachedRawAsync(Repo, "main", "update-policy.json.sig", userAgent, cancellationToken);
        if (string.IsNullOrWhiteSpace(signature) || !PluginManifestSignature.Verify(json, signature))
        {
            RadioLog.Warn("update-policy.json 签名缺失或校验失败，本次忽略该策略");
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<UpdatePolicy>(json, JsonOptions);
        }
        catch (JsonException)
        {
            RadioLog.Warn("update-policy.json 不是有效的 JSON，本次按无强更策略处理");
            return null;
        }
    }

    private sealed class UpdatePolicy
    {
        [JsonPropertyName("minVersion")] public string? MinVersion { get; set; }
        [JsonPropertyName("reason")] public string? Reason { get; set; }
    }

    private sealed class GitHubRelease
    {
        [JsonPropertyName("tag_name")] public string? TagName { get; set; }
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("body")] public string? Body { get; set; }
        [JsonPropertyName("html_url")] public string? HtmlUrl { get; set; }
        [JsonPropertyName("draft")] public bool Draft { get; set; }
        [JsonPropertyName("published_at")] public DateTimeOffset? PublishedAt { get; set; }
        [JsonPropertyName("assets")] public List<GitHubReleaseAsset>? Assets { get; set; }
    }

    private sealed class GitHubReleaseAsset
    {
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("browser_download_url")] public string? BrowserDownloadUrl { get; set; }
        [JsonPropertyName("digest")] public string? Digest { get; set; }
    }
}
