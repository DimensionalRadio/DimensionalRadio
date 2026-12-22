using System.Text.Json;
using System.Text.Json.Serialization;

namespace DimensionalRadio.Core.Plugins;

/// <summary>插件安全策略里的一条：这个插件至少要用到哪个版本，为什么。</summary>
public sealed record PluginSecurityRule(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("minVersion")] string MinVersion,
    [property: JsonPropertyName("reason")] string? Reason);

/// <summary>
/// 插件最低安全版本。文件系统里装的是什么版本由宿主判断，
/// 策略只负责说清楚"低于这个版本不能继续用"。
/// </summary>
public sealed class PluginSecurityPolicy
{
    public static PluginSecurityPolicy Empty { get; } = new([]);

    private readonly Dictionary<string, PluginSecurityRule> _rules;

    public PluginSecurityPolicy(IEnumerable<PluginSecurityRule> rules)
    {
        _rules = new Dictionary<string, PluginSecurityRule>(StringComparer.OrdinalIgnoreCase);

        foreach (var rule in rules)
        {
            if (rule is null) continue;
            if (string.IsNullOrWhiteSpace(rule.Id) || string.IsNullOrWhiteSpace(rule.MinVersion)) continue;
            if (!PluginVersions.IsValid(rule.MinVersion)) continue;

            var id = rule.Id.Trim();
            _rules[id] = rule with
            {
                Id = id,
                MinVersion = rule.MinVersion.Trim(),
                Reason = rule.Reason?.Trim() ?? string.Empty
            };
        }
    }

    public IReadOnlyCollection<PluginSecurityRule> Rules => _rules.Values;

    /// <summary>两份策略内容是否完全相同（规则顺序无关）。</summary>
    public bool IsSameAs(PluginSecurityPolicy other) =>
        _rules.Count == other._rules.Count &&
        _rules.All(pair => other._rules.TryGetValue(pair.Key, out var rule) && rule == pair.Value);

    public bool TryGetRule(string pluginId, out PluginSecurityRule rule) =>
        _rules.TryGetValue(pluginId, out rule!);

    /// <summary>本地版本低于策略要求时返回 true；读不到本地版本也按需要更新处理。</summary>
    public bool IsBlocked(string pluginId, string? installedVersion) =>
        _rules.TryGetValue(pluginId, out var rule) &&
        PluginVersions.IsNewer(rule.MinVersion, installedVersion);

    public static PluginSecurityPolicy Parse(string json)
    {
        var document = JsonSerializer.Deserialize<PolicyDocument>(json, JsonOptions);
        return new PluginSecurityPolicy(document?.Plugins ?? []);
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private sealed class PolicyDocument
    {
        [JsonPropertyName("plugins")] public List<PluginSecurityRule>? Plugins { get; set; }
    }
}

/// <summary>
/// 从插件仓库拉取最低安全版本策略。拉不到就用上一次的策略（没有就按空策略），
/// 不让一次网络抖动把已经确认有漏洞的插件重新放出来。
/// </summary>
public static class PluginSecurityPolicyCatalog
{
    public const string FileName = "plugin-policy.json";

    private static string CachePath => Path.Combine(AppPaths.Root, "plugin-policy-cache.json");

    public static async Task<PluginSecurityPolicy?> FetchAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var json = await PluginCatalog.FetchUncachedRawAsync(
                PluginCatalog.Repository,
                "main",
                FileName,
                "DimensionalRadio",
                cancellationToken);

            if (string.IsNullOrWhiteSpace(json)) return null;

            var signature = await PluginCatalog.FetchUncachedRawAsync(
                PluginCatalog.Repository,
                "main",
                FileName + ".sig",
                "DimensionalRadio",
                cancellationToken);

            if (string.IsNullOrWhiteSpace(signature) || !PluginManifestSignature.Verify(json, signature))
            {
                RadioLog.Warn("插件安全策略签名缺失或校验失败，忽略本次拉取");
                return null;
            }

            var policy = PluginSecurityPolicy.Parse(json);
            SaveCached(json, signature);
            return policy;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            RadioLog.Warn("拉取插件安全策略失败，沿用当前策略", exception);
            return null;
        }
    }

    /// <summary>
    /// 上一次成功拉到的策略。断网时也要按它拦住已知有问题的插件，
    /// 不能因为这次没连上就把风险名单忘掉。
    /// </summary>
    public static PluginSecurityPolicy? LoadCached()
    {
        try
        {
            if (!File.Exists(CachePath)) return null;

            var raw = File.ReadAllText(CachePath);
            if (string.IsNullOrWhiteSpace(raw)) return null;

            var sigPath = CachePath + ".sig";
            if (File.Exists(sigPath))
            {
                var sig = File.ReadAllText(sigPath);
                if (!PluginManifestSignature.Verify(raw, sig))
                {
                    RadioLog.Warn("插件安全策略缓存签名校验失败，忽略本地缓存");
                    return null;
                }
            }

            return PluginSecurityPolicy.Parse(raw);
        }
        catch (Exception exception)
        {
            RadioLog.Warn("读取插件安全策略缓存失败", exception);
            return null;
        }
    }

    private static void SaveCached(string json, string signature)
    {
        try
        {
            System.IO.Directory.CreateDirectory(AppPaths.Root);

            var temp = CachePath + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, CachePath, overwrite: true);

            var sigPath = CachePath + ".sig";
            var sigTemp = sigPath + ".tmp";
            File.WriteAllText(sigTemp, signature);
            File.Move(sigTemp, sigPath, overwrite: true);
        }
        catch (Exception exception)
        {
            // 缓存失败不影响本次策略生效，下次联网还会再拉。
            RadioLog.Warn("写入插件安全策略缓存失败", exception);
        }
    }
}
