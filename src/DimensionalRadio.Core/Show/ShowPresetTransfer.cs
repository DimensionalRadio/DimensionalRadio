using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DimensionalRadio.Core.Storage;

namespace DimensionalRadio.Core.Show;

/// <summary>
/// 自定义演出套装的导入导出（.drshow）。
/// 把版式配置和内嵌本地图片/GIF 打包为 AES-256-GCM 加密认证容器，方便换机或分享。
/// </summary>
public static class ShowPresetTransfer
{
    public const string FileExtension = ".drshow";
    public const string AssetPrefix = "asset://";

    private static readonly byte[] ShowMagic = "DRSH"u8.ToArray();
    private const byte ShowContainerVersion = 0x01;
    private static readonly byte[] ShowKey = SHA256.HashData("DimensionalRadio.DrShow.v1::AES-256-GCM::2026"u8);

    private const int CurrentFormatVersion = 1;
    private const long MaxSingleAssetBytes = 10L * 1024 * 1024;
    private const long MaxTotalAssetBytes = 30L * 1024 * 1024;
    private const long MaxImportFileBytes = 45L * 1024 * 1024;

    private static readonly HashSet<string> AllowedImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif"
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static void Export(ShowPreset preset, string filePath, string? author = null, string? version = null, string? nameOverride = null)
    {
        ArgumentNullException.ThrowIfNull(preset);
        if (string.IsNullOrWhiteSpace(filePath)) throw new ArgumentException("导出路径不能为空", nameof(filePath));

        var scene = (preset.Scene ?? new ShowScene()).Clone();
        var assets = new Dictionary<string, ShowAssetPayload>(StringComparer.OrdinalIgnoreCase);
        long totalBytes = 0;

        foreach (var element in scene.Elements)
        {
            if (element.Kind != ShowElementKind.Image || string.IsNullOrWhiteSpace(element.ImagePath))
                continue;

            var path = element.ImagePath;
            if (!File.Exists(path)) continue;

            var ext = Path.GetExtension(path);
            if (!AllowedImageExtensions.Contains(ext)) continue;

            var info = new FileInfo(path);
            if (info.Length <= 0 || info.Length > MaxSingleAssetBytes)
                throw new InvalidOperationException($"图片「{info.Name}」超过 10 MB 上限，无法内嵌导出");

            totalBytes += info.Length;
            if (totalBytes > MaxTotalAssetBytes)
                throw new InvalidOperationException("演出内嵌图片总体积超过 30 MB 上限");

            var bytes = File.ReadAllBytes(path);
            var key = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()[..16];
            if (!assets.ContainsKey(key))
            {
                assets[key] = new ShowAssetPayload
                {
                    Extension = ext.ToLowerInvariant(),
                    Data = Convert.ToBase64String(bytes)
                };
            }

            element.ImagePath = AssetPrefix + key;
        }

        var package = new ShowPresetPackage
        {
            FormatVersion = CurrentFormatVersion,
            Name = string.IsNullOrWhiteSpace(nameOverride) ? preset.Name : nameOverride.Trim(),
            Description = preset.Description,
            Author = string.IsNullOrWhiteSpace(author) ? null : author.Trim(),
            Version = string.IsNullOrWhiteSpace(version) ? null : version.Trim(),
            AccentHex = preset.Accent,
            Background = preset.Background,
            ShowCover = preset.ShowCover,
            ShowLyrics = preset.ShowLyrics,
            ShowProgress = preset.ShowProgress,
            ContentScale = preset.ContentScale,
            Opacity = preset.Opacity,
            BackgroundOpacity = preset.BackgroundOpacity,
            Scene = scene,
            Assets = assets
        };

        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(package, JsonOptions);
        DrPackageCrypto.WriteEncrypted(filePath, ShowMagic, ShowContainerVersion, ShowKey, jsonBytes);
    }

    /// <summary>只读出演出包的名称、作者和版本，不写入本地套装。</summary>
    public static ShowPresetPackageInfo Peek(string filePath)
    {
        var plainBytes = DrPackageCrypto.ReadDecrypted(
            filePath, ShowMagic, ShowContainerVersion, ShowKey, MaxImportFileBytes, FileExtension);
        var package = JsonSerializer.Deserialize<ShowPresetPackage>(Encoding.UTF8.GetString(plainBytes), JsonOptions)
                      ?? throw new InvalidDataException("演出包内容无效");
        if (package.FormatVersion is < 1 or > CurrentFormatVersion)
            throw new InvalidDataException($"不支持的演出包版本：v{package.FormatVersion}");

        return new ShowPresetPackageInfo(
            string.IsNullOrWhiteSpace(package.Name) ? Path.GetFileNameWithoutExtension(filePath) : package.Name.Trim(),
            string.IsNullOrWhiteSpace(package.Author) ? string.Empty : package.Author.Trim(),
            string.IsNullOrWhiteSpace(package.Version) ? string.Empty : package.Version.Trim(),
            string.IsNullOrWhiteSpace(package.Description) ? string.Empty : package.Description.Trim(),
            package.Scene?.Clone(),
            ReadPreviewAssets(package.Assets),
            string.IsNullOrWhiteSpace(package.AccentHex) ? null : package.AccentHex.Trim(),
            package.Background);
    }

    public sealed record ShowPreviewAsset(string Extension, byte[] Bytes);

    public sealed record ShowPresetPackageInfo(
        string Name,
        string Author,
        string Version,
        string Description,
        ShowScene? Scene = null,
        IReadOnlyDictionary<string, ShowPreviewAsset>? Assets = null,
        string? AccentHex = null,
        ShowBackgroundSource Background = ShowBackgroundSource.Glass);

    private static IReadOnlyDictionary<string, ShowPreviewAsset> ReadPreviewAssets(
        Dictionary<string, ShowAssetPayload>? assets)
    {
        var result = new Dictionary<string, ShowPreviewAsset>(StringComparer.OrdinalIgnoreCase);
        if (assets is null) return result;

        long totalBytes = 0;
        foreach (var (key, payload) in assets)
        {
            if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(payload.Data) ||
                string.IsNullOrWhiteSpace(payload.Extension))
                continue;

            var ext = payload.Extension.StartsWith('.') ? payload.Extension : "." + payload.Extension;
            if (!AllowedImageExtensions.Contains(ext)) continue;

            byte[] bytes;
            try { bytes = Convert.FromBase64String(payload.Data); }
            catch (FormatException) { continue; }

            if (bytes.Length == 0 || bytes.Length > MaxSingleAssetBytes) continue;
            if (!DrPackageCrypto.IsSafeImageHeader(bytes, ext)) continue;

            totalBytes += bytes.Length;
            if (totalBytes > MaxTotalAssetBytes) break;
            result[key] = new ShowPreviewAsset(ext.ToLowerInvariant(), bytes);
        }

        return result;
    }

    public static ShowPreset Import(string filePath, ShowRuntime showRuntime, string? replacePresetId = null) =>
        ImportWithMeta(filePath, showRuntime, replacePresetId).Preset;

    public static ShowPresetImportResult ImportWithMeta(string filePath, ShowRuntime showRuntime, string? replacePresetId = null)
    {
        ArgumentNullException.ThrowIfNull(showRuntime);
        var plainBytes = DrPackageCrypto.ReadDecrypted(
            filePath, ShowMagic, ShowContainerVersion, ShowKey, MaxImportFileBytes, FileExtension);

        var json = Encoding.UTF8.GetString(plainBytes);
        var package = JsonSerializer.Deserialize<ShowPresetPackage>(json, JsonOptions)
                      ?? throw new InvalidDataException("演出包内容无效");

        if (package.FormatVersion is < 1 or > CurrentFormatVersion)
            throw new InvalidDataException($"不支持的演出包版本：v{package.FormatVersion}");

        var scene = (package.Scene ?? new ShowScene()).Clone();
        var extractedPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (package.Assets is { Count: > 0 })
        {
            Directory.CreateDirectory(AppPaths.ShowAssetDirectory);
            var assetRoot = Path.GetFullPath(AppPaths.ShowAssetDirectory);
            long totalBytes = 0;

            foreach (var (key, payload) in package.Assets)
            {
                if (string.IsNullOrWhiteSpace(payload.Data) || string.IsNullOrWhiteSpace(payload.Extension))
                    continue;

                var ext = payload.Extension.StartsWith('.') ? payload.Extension : "." + payload.Extension;
                if (!AllowedImageExtensions.Contains(ext)) continue;

                byte[] bytes;
                try { bytes = Convert.FromBase64String(payload.Data); }
                catch (FormatException) { continue; }

                if (bytes.Length == 0 || bytes.Length > MaxSingleAssetBytes) continue;
                if (!DrPackageCrypto.IsSafeImageHeader(bytes, ext))
                {
                    RadioLog.Warn($"[演出包安全] 图片文件头与扩展名不符，已跳过：{key}{ext}");
                    continue;
                }
                totalBytes += bytes.Length;
                if (totalBytes > MaxTotalAssetBytes)
                    throw new InvalidOperationException("演出包内图片总体积超过上限");

                var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()[..16];
                var target = Path.GetFullPath(Path.Combine(assetRoot, hash + ext.ToLowerInvariant()));
                if (!AppPaths.IsInside(assetRoot, target)) continue;

                if (!File.Exists(target)) File.WriteAllBytes(target, bytes);
                extractedPaths[key] = target;
            }
        }

        foreach (var element in scene.Elements)
        {
            if (element.Kind != ShowElementKind.Image || string.IsNullOrWhiteSpace(element.ImagePath))
                continue;

            if (element.ImagePath.StartsWith(AssetPrefix, StringComparison.OrdinalIgnoreCase))
            {
                var key = element.ImagePath[AssetPrefix.Length..];
                element.ImagePath = extractedPaths.TryGetValue(key, out var path) ? path : string.Empty;
            }
            else
            {
                // 安全边界：共享演出包不允许携带任意本机/UNC 图片路径，避免触发 SMB 外联泄露凭据。
                element.ImagePath = string.Empty;
            }
        }

        var existing = !string.IsNullOrWhiteSpace(replacePresetId)
            ? showRuntime.Presets.FirstOrDefault(p => p.Id == replacePresetId && !p.IsBuiltIn)
            : null;
        var created = existing ?? showRuntime.CreateCustom(package.Name, scene);
        var updated = created with
        {
            Name = string.IsNullOrWhiteSpace(package.Name) ? created.Name : package.Name.Trim(),
            Scene = scene,
            Accent = string.IsNullOrWhiteSpace(package.AccentHex) ? created.Accent : package.AccentHex,
            Background = package.Background,
            ShowCover = package.ShowCover,
            ShowLyrics = package.ShowLyrics,
            ShowProgress = package.ShowProgress,
            ContentScale = Math.Clamp(package.ContentScale, 0.7, 1.3),
            Opacity = Math.Clamp(package.Opacity, 0.35, 1.0),
            BackgroundOpacity = Math.Clamp(package.BackgroundOpacity, 0.0, 1.0),
            Author = string.IsNullOrWhiteSpace(package.Author) ? null : package.Author.Trim(),
            Version = string.IsNullOrWhiteSpace(package.Version) ? null : package.Version.Trim()
        };
        showRuntime.UpdateCustom(updated);
        return new ShowPresetImportResult(updated, package.Author, package.Version);
    }

    public sealed record ShowPresetImportResult(ShowPreset Preset, string? Author, string? Version);

    private sealed class ShowPresetPackage
    {
        [JsonPropertyName("formatVersion")] public int FormatVersion { get; set; } = CurrentFormatVersion;
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("description")] public string? Description { get; set; }
        [JsonPropertyName("author")] public string? Author { get; set; }
        [JsonPropertyName("version")] public string? Version { get; set; }
        [JsonPropertyName("accentHex")] public string? AccentHex { get; set; }
        [JsonPropertyName("background")] public ShowBackgroundSource Background { get; set; } = ShowBackgroundSource.Glass;
        [JsonPropertyName("showCover")] public bool ShowCover { get; set; } = true;
        [JsonPropertyName("showLyrics")] public bool ShowLyrics { get; set; } = true;
        [JsonPropertyName("showProgress")] public bool ShowProgress { get; set; } = true;
        [JsonPropertyName("contentScale")] public double ContentScale { get; set; } = 1.0;
        [JsonPropertyName("opacity")] public double Opacity { get; set; } = 1.0;
        [JsonPropertyName("backgroundOpacity")] public double BackgroundOpacity { get; set; } = 1.0;
        [JsonPropertyName("scene")] public ShowScene? Scene { get; set; }
        [JsonPropertyName("assets")] public Dictionary<string, ShowAssetPayload>? Assets { get; set; }
    }

    private sealed class ShowAssetPayload
    {
        [JsonPropertyName("ext")] public string Extension { get; set; } = ".png";
        [JsonPropertyName("data")] public string Data { get; set; } = string.Empty;
    }
}
