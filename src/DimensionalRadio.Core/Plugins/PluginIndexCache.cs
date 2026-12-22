using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DimensionalRadio.Core.Plugins;

/// <summary>
/// 本地信任表：一份带维护者签名的清单快照（原文 + 签名），「文件名 → SHA-256」由它现算。
///
/// 启动时用它校验本地插件，不用等网络。想往表里塞文件或改哈希，就得改清单原文或签名，
/// 两头都要过维护者私钥那关 —— 验签不过就当被改过，回仓库重新拉一份重建。
/// 落盘做了混淆（异或密钥流 + 完整性校验），防的是拿记事本顺手改两下的情况。
/// </summary>
public static class PluginIndexCache
{
    /// <summary>混淆格式的标记头，带版本号。里面存的是签名清单快照。</summary>
    private const string Magic = "DimRadio2.";

    // 异或密钥流分两层，各自 SHA256 派生，加解密各跑一遍（异或自反，顺序无关）。
    // 第一层盐串就是给改表的人看的一句话。拿到任何单独一把都还原不出内容。
    // 故意不绑机器：绑了坑换机用户。
    private const string Key1Text = "Make-changes-on-your-own-and-bear-the-consequences";
    private const string Key2Text = "ZXC741-ASD852-QWE963";
    private static readonly byte[] Key1 = SHA256.HashData(Encoding.UTF8.GetBytes(Key1Text));
    private static readonly byte[] Key2 = SHA256.HashData(Encoding.UTF8.GetBytes(Key2Text));

    /// <summary>最多保留几份历史已验签清单快照，避免用户浏览扩展中心后未升级的旧插件被误拦。</summary>
    private const int MaxSnapshots = 8;

    private static readonly object FileLock = new();
    private static readonly JsonSerializerOptions JsonOptions = new();
    private static readonly JsonSerializerOptions ReadOptions = new() { PropertyNameCaseInsensitive = true };

    public static string FilePath => Path.Combine(AppPaths.Root, "plugin-index.json");

    /// <summary>
    /// 读出信任表。Tampered 为 true 表示文件在、但内容不是维护者签过的那份（校验不过或验签不过），
    /// 调用方该回仓库重建并告诉用户。文件不存在或还是旧格式只算没有表，不算被改。
    /// </summary>
    public static (bool Tampered, IReadOnlyDictionary<string, IReadOnlySet<string>> Files) Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return (false, Empty());

            var content = File.ReadAllText(FilePath);

            if (!content.StartsWith(Magic, StringComparison.Ordinal))
            {
                RadioLog.Warn("插件信任表格式过期或不是信任表，按没有信任表处理");
                return (false, Empty());
            }

            var cache = Decode(content);
            if (cache is null) return (true, Empty());

            var snapshots = ReadSnapshots(cache);
            if (snapshots.Count == 0) return (true, Empty());

            var merged = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            var validCount = 0;

            foreach (var snapshot in snapshots)
            {
                if (!PluginManifestSignature.Verify(snapshot.Manifest ?? string.Empty, snapshot.Signature ?? string.Empty))
                {
                    RadioLog.Warn("插件信任表里有签名对不上的快照，跳过");
                    continue;
                }

                try
                {
                    MergeInto(merged, PluginCatalog.ParseIndex(snapshot.Manifest!));
                    validCount++;
                }
                catch (PluginFeedException exception)
                {
                    RadioLog.Warn("插件信任表里的清单解析不出来", exception);
                }
            }

            if (validCount == 0)
            {
                RadioLog.Warn("插件信任表签名对不上，判定被篡改");
                return (true, Empty());
            }

            return (false, ToReadOnly(merged));
        }
        catch (Exception exception) when (exception is IOException or FormatException or JsonException)
        {
            RadioLog.Warn("插件信任表读不出来，按没有信任表处理", exception);
            return (false, Empty());
        }
    }

    private static IReadOnlyDictionary<string, IReadOnlySet<string>> Empty() =>
        new Dictionary<string, IReadOnlySet<string>>(StringComparer.OrdinalIgnoreCase);

    /// <summary>清单里登记的文件名和 SHA-256 集合。</summary>
    public static IReadOnlyDictionary<string, IReadOnlySet<string>> FromEntries(IEnumerable<PluginEntry> plugins)
    {
        var files = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        MergeInto(files, plugins);
        return ToReadOnly(files);
    }

    private static void MergeInto(Dictionary<string, HashSet<string>> target, IEnumerable<PluginEntry> plugins)
    {
        foreach (var plugin in plugins)
        {
            if (plugin.HasFile) AddHash(target, plugin.File!, plugin.FileSha256!);

            // 依赖和插件本体一视同仁，都要有登记的 SHA-256。
            if (plugin.Deps is null) continue;

            foreach (var dep in plugin.Deps)
            {
                if (string.IsNullOrWhiteSpace(dep.File) || string.IsNullOrWhiteSpace(dep.Sha256)) continue;
                AddHash(target, dep.File, dep.Sha256);
            }
        }
    }

    private static void AddHash(Dictionary<string, HashSet<string>> target, string file, string sha256)
    {
        var normalized = sha256.Trim();
        if (normalized.Length == 0) return;

        if (!target.TryGetValue(file, out var hashes))
        {
            hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            target[file] = hashes;
        }

        hashes.Add(normalized);
    }

    private static IReadOnlyDictionary<string, IReadOnlySet<string>> ToReadOnly(Dictionary<string, HashSet<string>> source)
    {
        var result = new Dictionary<string, IReadOnlySet<string>>(source.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (file, hashes) in source) result[file] = hashes;
        return result;
    }

    /// <summary>把刚验过签名的清单合并进信任表（保留最近几份已验签历史快照），原子写盘。</summary>
    public static void Save(SignedManifest signed)
    {
        lock (FileLock)
        {
            try
            {
                var snapshots = new List<SignedSnapshot>
                {
                    new() { Manifest = signed.Manifest, Signature = signed.Signature }
                };

                // 保留已有合法快照，避免浏览扩展中心但未升级时把旧版已装插件误判损坏。
                if (File.Exists(FilePath))
                {
                    try
                    {
                        var existingText = File.ReadAllText(FilePath);
                        if (existingText.StartsWith(Magic, StringComparison.Ordinal))
                        {
                            var existingCache = Decode(existingText);
                            if (existingCache is not null)
                            {
                                foreach (var old in ReadSnapshots(existingCache))
                                {
                                    if (snapshots.Count >= MaxSnapshots) break;
                                    if (string.Equals(old.Signature, signed.Signature, StringComparison.Ordinal)) continue;
                                    if (!PluginManifestSignature.Verify(old.Manifest ?? string.Empty, old.Signature ?? string.Empty)) continue;
                                    snapshots.Add(old);
                                }
                            }
                        }
                    }
                    catch (Exception exception) when (exception is IOException or FormatException or JsonException)
                    {
                        RadioLog.Warn("读取旧插件信任表快照失败，仅保存当前快照", exception);
                    }
                }

                var json = JsonSerializer.Serialize(new CacheFile { Snapshots = snapshots }, JsonOptions);
                Directory.CreateDirectory(AppPaths.Root);

                var tempPath = FilePath + ".tmp";
                File.WriteAllText(tempPath, Encode(json));
                File.Move(tempPath, FilePath, overwrite: true);
            }
            catch (IOException exception)
            {
                RadioLog.Warn("插件信任表写不进去", exception);
            }
        }
    }

    private static List<SignedSnapshot> ReadSnapshots(CacheFile cache)
    {
        if (cache.Snapshots is { Count: > 0 }) return cache.Snapshots;
        if (!string.IsNullOrEmpty(cache.Manifest) && !string.IsNullOrEmpty(cache.Signature))
            return [new SignedSnapshot { Manifest = cache.Manifest, Signature = cache.Signature }];
        return [];
    }

    // —— 混淆格式：DimRadio2. + Base64(负载)，负载 = JSON 字节 XOR 密钥流，尾部附 SHA256 前 8 字节校验 ——

    private static string Encode(string json)
    {
        var payload = Encoding.UTF8.GetBytes(json);
        var checksum = SHA256.HashData(payload);

        var bytes = new byte[payload.Length + 8];
        Buffer.BlockCopy(payload, 0, bytes, 0, payload.Length);
        Buffer.BlockCopy(checksum, 0, bytes, payload.Length, 8);
        Xor(bytes);

        return Magic + Convert.ToBase64String(bytes);
    }

    /// <summary>解码混淆内容。校验不过或格式损坏都返回 null，调用方按被改过处理。</summary>
    private static CacheFile? Decode(string content)
    {
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(content[Magic.Length..]);
        }
        catch (FormatException)
        {
            RadioLog.Warn("插件信任表不是有效格式");
            return null;
        }

        Xor(bytes);

        if (bytes.Length < 8)
        {
            RadioLog.Warn("插件信任表不完整");
            return null;
        }

        var payload = bytes[..^8];
        var checksum = SHA256.HashData(payload);

        for (var i = 0; i < 8; i++)
        {
            if (checksum[i] == bytes[^(8 - i)]) continue;

            RadioLog.Warn("插件信任表校验不过（可能被手动改过）");
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<CacheFile>(Encoding.UTF8.GetString(payload), ReadOptions);
        }
        catch (JsonException exception)
        {
            RadioLog.Warn("插件信任表内容损坏", exception);
            return null;
        }
    }

    /// <summary>两层密钥流先后异或。异或自反，加解密同一函数。</summary>
    private static void Xor(byte[] bytes)
    {
        Apply(bytes, Key1);
        Apply(bytes, Key2);
    }

    private static void Apply(byte[] bytes, byte[] key)
    {
        for (var i = 0; i < bytes.Length; i++) bytes[i] ^= key[i % key.Length];
    }

    private sealed class CacheFile
    {
        [JsonPropertyName("snapshots")] public List<SignedSnapshot>? Snapshots { get; set; }
        [JsonPropertyName("manifest")] public string? Manifest { get; set; }
        [JsonPropertyName("signature")] public string? Signature { get; set; }
    }

    private sealed class SignedSnapshot
    {
        [JsonPropertyName("manifest")] public string? Manifest { get; set; }
        [JsonPropertyName("signature")] public string? Signature { get; set; }
    }
}