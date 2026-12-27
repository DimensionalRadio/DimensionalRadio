using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using DimensionalRadio.Core.Models;
using DimensionalRadio.Core.Wallpaper;

namespace DimensionalRadio.Core.Storage;

/// <summary>作品与场景分享包的统一清单（经典曲库包、轻量分享 JSON、离线完整 .drpack 共用）。</summary>
public sealed class WorkPackManifest
{
    public int SchemaVersion { get; set; } = 1;
    public string Name { get; set; } = string.Empty;
    public string Author { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public DateTimeOffset ExportedAt { get; set; } = DateTimeOffset.Now;
    public List<WorkPackWork> Works { get; set; } = [];
}

public sealed class WorkPackWork
{
    public string Name { get; set; } = string.Empty;
    public string OriginalName { get; set; } = string.Empty;
    public List<string> Aliases { get; set; } = [];
    public List<WorkPackTrack> Tracks { get; set; } = [];
    public List<WorkPackScene> Scenes { get; set; } = [];
}

public sealed class WorkPackTrack
{
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public string Album { get; set; } = string.Empty;
    public List<string> Aliases { get; set; } = [];
}

public sealed class WorkPackScene
{
    public string Name { get; set; } = string.Empty;
    public string ResourceType { get; set; } = nameof(SceneResourceType.Video);
    public bool IsDefault { get; set; }
    public bool IsEnabled { get; set; } = true;

    /// <summary>离线完整包内的相对路径（例如 assets/scene-1.mp4）；轻量包为空。</summary>
    public string? AssetFile { get; set; }

    /// <summary>可选参考来源（如 B 站 BV 号，供轻量分享包提示来源）。</summary>
    public string? SourceRef { get; set; }

    /// <summary>调好的壁纸同步偏移（秒），导入并落盘视频后自动恢复。</summary>
    public double? OffsetSeconds { get; set; }

    /// <summary>该场景专属绑定的歌曲标题列表。</summary>
    public List<string> BoundTrackTitles { get; set; } = [];
}

public sealed record PendingSceneDownload(int SceneId, string SceneName, string SourceRef, double? OffsetSeconds = null);

public sealed record SceneConflictInfo(string WorkName, string SceneName, string ExistingPath, string? IncomingAssetFile);

public sealed record WorkPackImportResult(
    int WorksAdded,
    int WorksMerged,
    int TracksAdded,
    int ScenesAdded,
    int AssetsExtracted,
    IReadOnlyList<int>? AddedWorkIds = null,
    IReadOnlyList<PendingSceneDownload>? PendingDownloads = null,
    int ScenesOverwritten = 0);

public sealed record InstalledWorkPackRecord(
    string PackId,
    string Version,
    DateTimeOffset InstalledAt,
    List<int> AddedWorkIds,
    string? Name = null,
    string? Author = null);

public sealed record WorkPackUninstallResult(int RemovedWorks, int KeptWorksWithWallpaper);

/// <summary>
/// 作品库与壁纸场景分享包的导入导出服务。
/// 支持轻量元数据 JSON（.drscene.json / .json）和离线完整包（.drpack / .zip，内含本地视频或图片素材）。
/// </summary>
public static partial class WorkPackService
{
    public const string LightExtension = ".drscene.json";
    public const string FullExtension = ".drpack";
    public const string ShareCodePrefix = "DR1:";

    // .drpack 加密容器头：4 字节魔数 "DRPK" + 1 字节版本(0x01) + 12 字节随机 Nonce + 16 字节 GCM Auth Tag + 密文。
    private static readonly byte[] PackMagic = "DRPK"u8.ToArray();
    private const byte PackFormatVersion = 0x01;
    private const long MaxPackFileBytes = 1536L * 1024 * 1024;
    private static readonly byte[] PackKey = SHA256.HashData("DimensionalRadio.DrPack.v1::AES-256-GCM::2026"u8);

    private static readonly HashSet<string> AllowedAssetExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".webm", ".mov", ".avi", ".wmv",
        ".jpg", ".jpeg", ".png", ".webp", ".bmp", ".gif"
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly JsonSerializerOptions CompactJsonOptions = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    [GeneratedRegex(@"DR1:[A-Za-z0-9_-]{12,}", RegexOptions.CultureInvariant)]
    private static partial Regex ShareCodeRegex();

    /// <summary>生成单场景轻量分享口令（DR1:...），自动附带归属作品、绑定歌曲、BV 号与同步偏移。</summary>
    public static string ExportSceneShareCode(LibraryStore store, int sceneId, string? author = null)
    {
        var manifest = BuildSceneManifest(store, sceneId, includeAssets: false, out _, out var workName, out var sceneName);
        if (!string.IsNullOrWhiteSpace(author)) manifest.Author = author.Trim();
        return $"【次元电台】{workName} · {sceneName}{Environment.NewLine}{EncodeShareCode(manifest)}";
    }

    /// <summary>生成整部作品轻量分享口令（DR1:...），含全部歌曲与场景配置。</summary>
    public static string ExportWorkShareCode(LibraryStore store, int workId, string? author = null)
    {
        var manifest = BuildWorkManifest(store, workId, includeAssets: false, out _);
        if (!string.IsNullOrWhiteSpace(author)) manifest.Author = author.Trim();
        return $"【次元电台】{manifest.Name}（作品合集）{Environment.NewLine}{EncodeShareCode(manifest)}";
    }

    /// <summary>判断单个场景是否支持轻量分享口令（无素材、B 站 BV 号或壁纸中心 wp: 来源均支持）。</summary>
    public static bool IsSceneShareCodeSupported(LibraryStore store, int sceneId)
    {
        var scene = store.GetScene(sceneId);
        if (scene is null || string.IsNullOrWhiteSpace(scene.ResourcePath)) return true;
        return !string.IsNullOrWhiteSpace(ResolveSceneSourceRef(scene.ResourcePath));
    }

    /// <summary>返回作品中带有本地素材、但既非 B 站也非壁纸中心来源的场景名列表。</summary>
    public static IReadOnlyList<string> FindNonOnlineScenesForWork(LibraryStore store, int workId)
    {
        var wallpaperIndex = LoadWallpaperDownloadPaths();
        var unsupported = new List<string>();
        foreach (var scene in store.GetScenes(workId))
        {
            if (string.IsNullOrWhiteSpace(scene.ResourcePath)) continue;
            if (string.IsNullOrWhiteSpace(ResolveSceneSourceRef(scene.ResourcePath, wallpaperIndex)))
                unsupported.Add(scene.Name);
        }

        return unsupported;
    }

    /// <summary>导出单场景离线完整包（.drpack）：只打当前这一条场景及其本地素材。</summary>
    public static int ExportSceneFullPack(LibraryStore store, int sceneId, string destinationPath, string? author = null, string? version = null, string? nameOverride = null)
    {
        var manifest = BuildSceneManifest(store, sceneId, includeAssets: true, out var assetFiles, out _, out _);
        if (!string.IsNullOrWhiteSpace(nameOverride)) manifest.Name = nameOverride.Trim();
        if (!string.IsNullOrWhiteSpace(author)) manifest.Author = author.Trim();
        if (!string.IsNullOrWhiteSpace(version)) manifest.Version = version.Trim();
        return WriteZipPack(manifest, assetFiles, destinationPath);
    }

    /// <summary>检查待导入清单元数据里，哪些场景会与本地已有且非空的同名场景冲突。</summary>
    public static IReadOnlyList<SceneConflictInfo> FindSceneConflicts(LibraryStore store, WorkPackManifest manifest)
    {
        var conflicts = new List<SceneConflictInfo>();
        var existingWorks = store.GetWorks().ToList();

        foreach (var item in manifest.Works)
        {
            if (string.IsNullOrWhiteSpace(item.Name)) continue;
            var existingWork = FindMatchingWork(existingWorks, item);
            if (existingWork is null) continue;

            var existingScenes = store.GetScenes(existingWork.Id);
            foreach (var packScene in item.Scenes)
            {
                if (string.IsNullOrWhiteSpace(packScene.Name)) continue;
                var matched = existingScenes.FirstOrDefault(s =>
                    string.Equals(s.Name, packScene.Name.Trim(), StringComparison.OrdinalIgnoreCase));
                if (matched is not null &&
                    !string.IsNullOrWhiteSpace(matched.ResourcePath) &&
                    File.Exists(matched.ResourcePath))
                {
                    conflicts.Add(new SceneConflictInfo(
                        existingWork.Name,
                        matched.Name,
                        matched.ResourcePath,
                        packScene.AssetFile));
                }
            }
        }

        return conflicts;
    }

    /// <summary>从 .drpack 中解压单个素材到指定临时目录，供导入前预览缩略图与视频播放。</summary>
    public static string? ExtractAssetToTemp(string packagePath, string assetRelativePath, string tempDirectory)
    {
        if (string.IsNullOrWhiteSpace(packagePath) || !File.Exists(packagePath)) return null;
        if (string.IsNullOrWhiteSpace(assetRelativePath)) return null;

        try
        {
            var normalized = assetRelativePath.Replace('\\', '/').TrimStart('/');
            using var archive = OpenPackArchive(packagePath);
            var entry = archive.GetEntry(normalized);
            if (entry is null) return null;

            var fileName = Path.GetFileName(normalized);
            if (string.IsNullOrWhiteSpace(fileName) || !IsSafeMediaAsset(entry, fileName)) return null;

            Directory.CreateDirectory(tempDirectory);
            var target = Path.GetFullPath(Path.Combine(tempDirectory, fileName));
            if (!AppPaths.IsInside(Path.GetFullPath(tempDirectory), target)) return null;
            if (!File.Exists(target))
                ExtractEntryWithLimit(entry, target, overwrite: true, MaxPackAssetBytes);
            return target;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>仅预读 .drpack 或 .json 里的清单元数据（不解压素材），供导入确认窗预览。</summary>
    public static bool TryInspectPackFile(string filePath, out WorkPackManifest? manifest, out string? error)
    {
        manifest = null;
        error = null;
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            error = "找不到目标文件";
            return false;
        }

        try
        {
            string json;
            var isZip = filePath.EndsWith(FullExtension, StringComparison.OrdinalIgnoreCase)
                || filePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
            if (isZip)
            {
                using var archive = OpenPackArchive(filePath);
                var entry = archive.GetEntry("manifest.json");
                if (entry is null)
                {
                    error = "作品包里缺少 manifest.json";
                    return false;
                }
                var jsonBytes = ReadEntryBytesWithLimit(entry, MaxManifestBytes);
                if (jsonBytes is null)
                {
                    error = "作品包里的 manifest.json 体积超过上限";
                    return false;
                }
                json = Encoding.UTF8.GetString(jsonBytes);
            }
            else
            {
                if (new FileInfo(filePath).Length > MaxManifestBytes)
                {
                    error = "该 JSON 文件体积超过上限，拒绝读取";
                    return false;
                }
                json = File.ReadAllText(filePath, Encoding.UTF8);
            }

            manifest = JsonSerializer.Deserialize<WorkPackManifest>(json, JsonOptions);
            if (manifest is null || manifest.Works.Count == 0)
            {
                error = "这不是有效的次元电台作品包（未包含任何作品数据）";
                return false;
            }

            return true;
        }
        catch (CryptographicException)
        {
            error = "该 .drpack 文件已损坏或被篡改，拒绝读取";
            return false;
        }
        catch (JsonException)
        {
            error = "该 JSON 文件不是有效的次元电台作品包格式";
            return false;
        }
        catch (InvalidDataException)
        {
            error = "该文件已损坏或不是有效的 .drpack 作品包";
            return false;
        }
        catch (Exception ex)
        {
            error = $"无法读取该文件：{ex.Message}";
            return false;
        }
    }

    /// <summary>从粘贴文本（支持整条聊天消息）中提取并解析 DR1 口令。</summary>
    public static bool TryParseShareCode(string? text, out WorkPackManifest? manifest, out string? error)
    {
        manifest = null;
        error = null;
        if (string.IsNullOrWhiteSpace(text)) return false;

        var match = ShareCodeRegex().Match(text);
        if (!match.Success)
        {
            error = "未检测到有效的 DR1 分享口令";
            return false;
        }

        try
        {
            var payload = match.Value[ShareCodePrefix.Length..];
            var compressed = FromBase64Url(payload);
            using var input = new MemoryStream(compressed);
            using var deflate = new DeflateStream(input, CompressionMode.Decompress);
            var json = ReadUtf8WithLimit(deflate, MaxShareCodeExpandedBytes);
            manifest = JsonSerializer.Deserialize<WorkPackManifest>(json, CompactJsonOptions);
            if (manifest is null || manifest.Works.Count == 0)
            {
                error = "口令内容为空或格式损坏";
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            error = $"口令解析失败：{ex.Message}";
            return false;
        }
    }

    /// <summary>直接合并已解析的口令或内存清单。</summary>
    public static WorkPackImportResult ImportManifest(LibraryStore store, WorkPackManifest manifest, bool overwriteConflicts = false) =>
        MergeManifest(store, manifest, assetResolver: null, overwriteConflicts);

    private static string EncodeShareCode(WorkPackManifest manifest)
    {
        var jsonBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifest, CompactJsonOptions));
        using var output = new MemoryStream();
        using (var deflate = new DeflateStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
            deflate.Write(jsonBytes, 0, jsonBytes.Length);
        return ShareCodePrefix + ToBase64Url(output.ToArray());
    }

    private static string ToBase64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private const int MaxShareCodeExpandedBytes = 1 * 1024 * 1024;
    private const long MaxPackAssetBytes = 1024L * 1024 * 1024;

    private static string ReadUtf8WithLimit(Stream source, int maxBytes)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        var total = 0;
        int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
            if (total > maxBytes)
                throw new InvalidDataException("分享口令内容超过安全大小上限");
            ms.Write(buffer, 0, read);
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private const long MaxManifestBytes = 8L * 1024 * 1024;

    private static byte[]? ReadEntryBytesWithLimit(ZipArchiveEntry entry, long maxBytes)
    {
        using var stream = entry.Open();
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        long total = 0;
        int read;
        while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
        {
            total += read;
            if (total > maxBytes) return null;
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    private static void ExtractEntryWithLimit(ZipArchiveEntry entry, string targetPath, bool overwrite, long maxBytes)
    {
        if (entry.Length > maxBytes)
            throw new InvalidDataException($"素材「{entry.Name}」超过安全大小上限");

        var mode = overwrite ? FileMode.Create : FileMode.CreateNew;
        try
        {
            using var source = entry.Open();
            using var dest = new FileStream(targetPath, mode, FileAccess.Write, FileShare.None);
            var buffer = new byte[81920];
            long total = 0;
            int read;
            while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
            {
                total += read;
                if (total > maxBytes)
                    throw new InvalidDataException($"素材「{entry.Name}」解压后超过安全大小上限");
                dest.Write(buffer, 0, read);
            }
        }
        catch (InvalidDataException)
        {
            if (File.Exists(targetPath)) try { File.Delete(targetPath); } catch { }
            throw;
        }
    }

    private static byte[] FromBase64Url(string value)
    {
        var s = value.Replace('-', '+').Replace('_', '/');
        var pad = (4 - s.Length % 4) % 4;
        if (pad > 0) s += new string('=', pad);
        return Convert.FromBase64String(s);
    }

    /// <summary>导出单作品轻量 JSON：只含作品、歌曲、场景定义、BV 参考号与壁纸偏移，体积仅几 KB。</summary>
    public static void ExportLightJson(LibraryStore store, int workId, string destinationPath)
    {
        var manifest = BuildWorkManifest(store, workId, includeAssets: false, out _);
        var json = JsonSerializer.Serialize(manifest, JsonOptions);
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        File.WriteAllText(destinationPath, json);
    }

    /// <summary>导出离线完整包（.drpack）：manifest.json + 本地存在的视频/图片素材打包，导入即落盘可用。</summary>
    public static int ExportFullPack(LibraryStore store, int workId, string destinationPath, string? author = null, string? version = null, string? nameOverride = null)
    {
        var manifest = BuildWorkManifest(store, workId, includeAssets: true, out var assetFiles);
        if (!string.IsNullOrWhiteSpace(nameOverride)) manifest.Name = nameOverride.Trim();
        if (!string.IsNullOrWhiteSpace(author)) manifest.Author = author.Trim();
        if (!string.IsNullOrWhiteSpace(version)) manifest.Version = version.Trim();
        return WriteZipPack(manifest, assetFiles, destinationPath);
    }

    private static int WriteZipPack(
        WorkPackManifest manifest,
        List<(string EntryName, string LocalPath)> assetFiles,
        string destinationPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        if (File.Exists(destinationPath)) File.Delete(destinationPath);

        byte[] plainZip;
        using (var zipBuffer = new MemoryStream())
        {
            using (var archive = new ZipArchive(zipBuffer, ZipArchiveMode.Create, leaveOpen: true))
            {
                var manifestEntry = archive.CreateEntry("manifest.json", CompressionLevel.Optimal);
                using (var writer = new StreamWriter(manifestEntry.Open()))
                    writer.Write(JsonSerializer.Serialize(manifest, JsonOptions));

                // 视频/图片本身已经压缩过，用 NoCompression 打包速度极快且不吃 CPU。
                foreach (var (entryName, localPath) in assetFiles)
                    archive.CreateEntryFromFile(localPath, entryName, CompressionLevel.NoCompression);
            }

            plainZip = zipBuffer.ToArray();
        }

        // .drpack 走 AES-256-GCM 加密与完整性认证（防篡改、防随意拆改），.zip 仍保留标准格式。
        if (destinationPath.EndsWith(FullExtension, StringComparison.OrdinalIgnoreCase))
            DrPackageCrypto.WriteEncrypted(destinationPath, PackMagic, PackFormatVersion, PackKey, plainZip);
        else
            File.WriteAllBytes(destinationPath, plainZip);

        return assetFiles.Count;
    }

    /// <summary>打开 .drpack / .zip 归档：自动识别新版 AES-256-GCM 加密容器并向后兼容旧版明文 ZIP。</summary>
    private static ZipArchive OpenPackArchive(string packagePath)
    {
        var fileInfo = new FileInfo(packagePath);
        if (fileInfo.Length > MaxPackFileBytes)
            throw new InvalidOperationException(".drpack 文件体积超过上限，拒绝读取");

        var header = new byte[PackMagic.Length + 1];
        using (var probe = File.OpenRead(packagePath))
        {
            var read = probe.Read(header, 0, header.Length);
            if (read < header.Length || !header.AsSpan(0, PackMagic.Length).SequenceEqual(PackMagic))
                return ZipFile.OpenRead(packagePath);
        }

        var plain = DrPackageCrypto.ReadDecrypted(
            packagePath, PackMagic, PackFormatVersion, PackKey, MaxPackFileBytes, FullExtension);
        return new ZipArchive(new MemoryStream(plain, writable: false), ZipArchiveMode.Read, leaveOpen: false);
    }

    /// <summary>校验压缩包内素材的扩展名白名单与文件头魔数，拦住伪装成视频的播放列表/脚本/可执行文件。</summary>
    private static bool IsSafeMediaAsset(ZipArchiveEntry entry, string fileName)
    {
        var ext = Path.GetExtension(fileName);
        if (!AllowedAssetExtensions.Contains(ext))
        {
            RadioLog.Warn($"[作品包安全] 跳过不在媒体白名单内的文件：{fileName}");
            return false;
        }

        Span<byte> head = stackalloc byte[16];
        int read;
        using (var stream = entry.Open())
            read = stream.Read(head);

        if (read < 4) return false;

        var ok = ext.ToLowerInvariant() switch
        {
            // ISO BMFF (MP4 / MOV): offset 4 == "ftyp"
            ".mp4" or ".mov" => read >= 8 && head[4] == (byte)'f' && head[5] == (byte)'t' && head[6] == (byte)'y' && head[7] == (byte)'p',
            // EBML (MKV / WebM): 1A 45 DF A3
            ".mkv" or ".webm" => head[0] == 0x1A && head[1] == 0x45 && head[2] == 0xDF && head[3] == 0xA3,
            // RIFF (AVI / WebP): "RIFF"
            ".avi" or ".webp" => head[0] == (byte)'R' && head[1] == (byte)'I' && head[2] == (byte)'F' && head[3] == (byte)'F',
            // ASF (WMV): 30 26 B2 75
            ".wmv" => head[0] == 0x30 && head[1] == 0x26 && head[2] == 0xB2 && head[3] == 0x75,
            // JPEG: FF D8 FF
            ".jpg" or ".jpeg" => head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF,
            // PNG: 89 50 4E 47
            ".png" => head[0] == 0x89 && head[1] == 0x50 && head[2] == 0x4E && head[3] == 0x47,
            // GIF: "GIF8"
            ".gif" => head[0] == (byte)'G' && head[1] == (byte)'I' && head[2] == (byte)'F' && head[3] == (byte)'8',
            // BMP: "BM"
            ".bmp" => head[0] == (byte)'B' && head[1] == (byte)'M',
            _ => false
        };

        if (!ok)
            RadioLog.Warn($"[作品包安全] 文件头魔数与扩展名不符，已拒绝落盘：{fileName}");

        return ok;
    }

    private static WorkPackManifest BuildSceneManifest(
        LibraryStore store,
        int sceneId,
        bool includeAssets,
        out List<(string EntryName, string LocalPath)> assetFiles,
        out string workName,
        out string sceneName)
    {
        assetFiles = [];
        var scene = store.GetScene(sceneId) ?? throw new InvalidOperationException("找不到要导出的场景");
        var work = store.GetWork(scene.WorkId) ?? throw new InvalidOperationException("找不到场景所属的作品");
        workName = work.Name;
        sceneName = scene.Name;

        var boundTracks = store.GetSceneTracks(scene.Id);
        var packWork = new WorkPackWork
        {
            Name = work.Name,
            OriginalName = work.OriginalName,
            Aliases = [.. work.Aliases],
            Tracks = boundTracks.Select(track => new WorkPackTrack
            {
                Title = track.Title,
                Artist = track.Artist,
                Album = track.Album,
                Aliases = [.. store.GetTrackAliases(track.Id)]
            }).ToList()
        };

        string? assetEntry = null;
        string? sourceRef = null;
        double? offsetSeconds = null;

        if (!string.IsNullOrWhiteSpace(scene.ResourcePath))
        {
            var offsetKey = WallpaperOffsetKeys.For(scene.ResourcePath);
            sourceRef = ResolveSceneSourceRef(scene.ResourcePath);

            if (store.GetWallpaperOffset(offsetKey) is { } offset)
                offsetSeconds = offset.OffsetSeconds;

            if (includeAssets && File.Exists(scene.ResourcePath))
            {
                var fileName = Path.GetFileName(scene.ResourcePath);
                assetEntry = $"assets/{fileName}";
                assetFiles.Add((assetEntry, scene.ResourcePath));
            }
        }

        packWork.Scenes.Add(new WorkPackScene
        {
            Name = scene.Name,
            ResourceType = scene.ResourceType.ToString(),
            IsDefault = scene.IsDefault,
            IsEnabled = scene.IsEnabled,
            AssetFile = assetEntry,
            SourceRef = sourceRef,
            OffsetSeconds = offsetSeconds,
            BoundTrackTitles = boundTracks.Select(t => t.Title).ToList()
        });

        return new WorkPackManifest
        {
            Name = $"{work.Name} · {scene.Name}",
            Description = includeAssets ? "次元电台离线单场景包" : "次元电台单场景分享口令",
            Works = [packWork]
        };
    }

    /// <summary>导入轻量 JSON 包、经典曲库包或离线完整 .drpack 包（默认不冲突合并；overwriteConflicts=true 时覆盖冲突同名场景）。</summary>
    public static WorkPackImportResult ImportPack(
        LibraryStore store,
        string packagePath,
        string videoDirectory,
        bool overwriteConflicts = false)
    {
        if (!File.Exists(packagePath))
            throw new FileNotFoundException("找不到指定的作品包文件", packagePath);

        var ext = Path.GetExtension(packagePath);
        if (string.Equals(ext, ".json", StringComparison.OrdinalIgnoreCase))
        {
            if (new FileInfo(packagePath).Length > MaxManifestBytes)
                throw new InvalidDataException("作品包 JSON 体积超过上限，拒绝读取");
            var manifest = JsonSerializer.Deserialize<WorkPackManifest>(File.ReadAllText(packagePath), JsonOptions)
                ?? throw new InvalidDataException("作品包 JSON 格式无效");
            return MergeManifest(store, manifest, assetResolver: null, overwriteConflicts);
        }

        if (string.Equals(ext, FullExtension, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(ext, ".zip", StringComparison.OrdinalIgnoreCase))
        {
            using var archive = OpenPackArchive(packagePath);
            var manifestEntry = archive.GetEntry("manifest.json")
                ?? throw new InvalidDataException("压缩包内缺少 manifest.json");

            var manifestBytes = ReadEntryBytesWithLimit(manifestEntry, MaxManifestBytes)
                ?? throw new InvalidDataException("manifest.json 体积超过上限");
            var manifest = JsonSerializer.Deserialize<WorkPackManifest>(manifestBytes, JsonOptions)
                ?? throw new InvalidDataException("manifest.json 格式无效");

            Directory.CreateDirectory(videoDirectory);
            var extractedCount = 0;

            string? ResolveAsset(string assetRelativePath)
            {
                var normalized = assetRelativePath.Replace('\\', '/').TrimStart('/');
                var entry = archive.GetEntry(normalized);
                if (entry is null) return null;

                var fileName = Path.GetFileName(normalized);
                if (string.IsNullOrWhiteSpace(fileName) || !IsSafeMediaAsset(entry, fileName)) return null;

                var videoDirFull = Path.GetFullPath(videoDirectory);
                var targetPath = Path.GetFullPath(Path.Combine(videoDirFull, fileName));
                if (!AppPaths.IsInside(videoDirFull, targetPath)) return null;
                if (!File.Exists(targetPath))
                {
                    ExtractEntryWithLimit(entry, targetPath, overwrite: false, MaxPackAssetBytes);
                    extractedCount++;
                }
                else if (overwriteConflicts)
                {
                    try
                    {
                        ExtractEntryWithLimit(entry, targetPath, overwrite: true, MaxPackAssetBytes);
                        extractedCount++;
                    }
                    catch (IOException)
                    {
                        // 旧文件正被壁纸占用时另存新文件名，避免覆盖失败。
                        var stem = Path.GetFileNameWithoutExtension(fileName);
                        var fileExt = Path.GetExtension(fileName);
                        targetPath = Path.Combine(videoDirectory, $"{stem}-{DateTimeOffset.Now:HHmmss}{fileExt}");
                        ExtractEntryWithLimit(entry, targetPath, overwrite: true, MaxPackAssetBytes);
                        extractedCount++;
                    }
                }

                return targetPath;
            }

            var merged = MergeManifest(store, manifest, ResolveAsset, overwriteConflicts);
            return merged with { AssetsExtracted = extractedCount };
        }

        throw new NotSupportedException($"不支持的作品包格式：{ext}");
    }

    private static WorkPackManifest BuildWorkManifest(
        LibraryStore store,
        int workId,
        bool includeAssets,
        out List<(string EntryName, string LocalPath)> assetFiles)
    {
        assetFiles = [];
        var work = store.GetWork(workId) ?? throw new InvalidOperationException("找不到要导出的作品");
        var tracks = store.GetTracksOfWork(workId);
        var scenes = store.GetScenes(workId);

        var packWork = new WorkPackWork
        {
            Name = work.Name,
            OriginalName = work.OriginalName,
            Aliases = [.. work.Aliases],
            Tracks = tracks.Select(track => new WorkPackTrack
            {
                Title = track.Title,
                Artist = track.Artist,
                Album = track.Album,
                Aliases = [.. store.GetTrackAliases(track.Id)]
            }).ToList()
        };

        var usedEntryNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var wallpaperIndex = LoadWallpaperDownloadPaths();

        foreach (var scene in scenes)
        {
            string? assetEntry = null;
            string? sourceRef = null;
            double? offsetSeconds = null;

            if (!string.IsNullOrWhiteSpace(scene.ResourcePath))
            {
                var offsetKey = WallpaperOffsetKeys.For(scene.ResourcePath);
                sourceRef = ResolveSceneSourceRef(scene.ResourcePath, wallpaperIndex);

                if (store.GetWallpaperOffset(offsetKey) is { } offset)
                    offsetSeconds = offset.OffsetSeconds;

                if (includeAssets && File.Exists(scene.ResourcePath))
                {
                    var fileName = Path.GetFileName(scene.ResourcePath);
                    var entryName = $"assets/{fileName}";
                    var suffix = 1;
                    while (!usedEntryNames.Add(entryName))
                    {
                        var stem = Path.GetFileNameWithoutExtension(fileName);
                        var ext = Path.GetExtension(fileName);
                        entryName = $"assets/{stem}-{suffix++}{ext}";
                    }

                    assetFiles.Add((entryName, scene.ResourcePath));
                    assetEntry = entryName;
                }
            }

            var boundTitles = store.GetSceneTracks(scene.Id).Select(t => t.Title).ToList();

            packWork.Scenes.Add(new WorkPackScene
            {
                Name = scene.Name,
                ResourceType = scene.ResourceType.ToString(),
                IsDefault = scene.IsDefault,
                IsEnabled = scene.IsEnabled,
                AssetFile = assetEntry,
                SourceRef = sourceRef,
                OffsetSeconds = offsetSeconds,
                BoundTrackTitles = boundTitles
            });
        }

        return new WorkPackManifest
        {
            Name = work.Name,
            Description = includeAssets ? "次元电台离线完整作品包" : "次元电台轻量作品分享包",
            Works = [packWork]
        };
    }

    private static WorkPackImportResult MergeManifest(
        LibraryStore store,
        WorkPackManifest manifest,
        Func<string, string?>? assetResolver,
        bool overwriteConflicts = false)
    {
        var worksAdded = 0;
        var worksMerged = 0;
        var tracksAdded = 0;
        var scenesAdded = 0;
        var scenesOverwritten = 0;
        var addedWorkIds = new List<int>();
        var pendingDownloads = new List<PendingSceneDownload>();

        var existingWorks = store.GetWorks().ToList();

        foreach (var item in manifest.Works)
        {
            if (string.IsNullOrWhiteSpace(item.Name)) continue;

            var existing = FindMatchingWork(existingWorks, item);
            int workId;

            if (existing is null)
            {
                workId = store.CreateWork(item.Name.Trim(), item.OriginalName.Trim(), item.Aliases);
                var created = store.GetWork(workId);
                if (created is not null) existingWorks.Add(created);
                addedWorkIds.Add(workId);
                worksAdded++;
            }
            else
            {
                workId = existing.Id;
                worksMerged++;

                // 合并新别名，保留用户原有名称和别名不覆盖。
                var mergedAliases = existing.Aliases
                    .Concat(item.Aliases)
                    .Where(a => !string.IsNullOrWhiteSpace(a))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                var nextOriginal = string.IsNullOrWhiteSpace(existing.OriginalName)
                    ? item.OriginalName.Trim()
                    : existing.OriginalName;

                if (mergedAliases.Length != existing.Aliases.Count || nextOriginal != existing.OriginalName)
                    store.UpdateWork(workId, existing.Name, nextOriginal, mergedAliases);
            }

            var existingTracks = store.GetTracksOfWork(workId);
            var trackByTitle = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in existingTracks)
                trackByTitle.TryAdd(t.Title, t.Id);

            foreach (var packTrack in item.Tracks)
            {
                if (string.IsNullOrWhiteSpace(packTrack.Title)) continue;

                var track = store.AddTrack(packTrack.Title.Trim(), packTrack.Artist.Trim(), packTrack.Album.Trim());

                var wasLinked = existingTracks.Any(t => t.Id == track.Id);
                if (!wasLinked)
                {
                    store.LinkTrackToWork(track.Id, workId, 1.0, manual: true);
                    tracksAdded++;
                }

                if (packTrack.Aliases.Count > 0)
                {
                    var mergedTrackAliases = store.GetTrackAliases(track.Id)
                        .Concat(packTrack.Aliases)
                        .Where(a => !string.IsNullOrWhiteSpace(a))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray();
                    store.SetTrackAliases(track.Id, mergedTrackAliases);
                }

                trackByTitle[packTrack.Title.Trim()] = track.Id;
            }

            var existingScenes = store.GetScenes(workId);
            var hasDefaultScene = existingScenes.Any(s => s.IsDefault);

            foreach (var packScene in item.Scenes)
            {
                if (string.IsNullOrWhiteSpace(packScene.Name)) continue;

                var resourcePath = string.Empty;
                if (!string.IsNullOrWhiteSpace(packScene.AssetFile) && assetResolver is not null)
                    resourcePath = assetResolver(packScene.AssetFile) ?? string.Empty;

                var type = Enum.TryParse<SceneResourceType>(packScene.ResourceType, ignoreCase: true, out var parsed)
                    ? parsed
                    : SceneResourceType.Video;

                var matchedScene = existingScenes.FirstOrDefault(s =>
                    string.Equals(s.Name, packScene.Name.Trim(), StringComparison.OrdinalIgnoreCase));

                int sceneId;
                var effectivePath = resourcePath;
                if (matchedScene is null)
                {
                    var isDefault = packScene.IsDefault && !hasDefaultScene;
                    sceneId = store.CreateScene(workId, packScene.Name.Trim(), resourcePath, type, isDefault);
                    if (isDefault) hasDefaultScene = true;
                    scenesAdded++;
                }
                else
                {
                    sceneId = matchedScene.Id;
                    effectivePath = matchedScene.ResourcePath;
                    // 若已有场景没有本地文件（或旧文件已被删除），或用户明确选择覆盖冲突场景，则更新素材路径。
                    var missingLocal = string.IsNullOrWhiteSpace(matchedScene.ResourcePath) || !File.Exists(matchedScene.ResourcePath);
                    if ((missingLocal || overwriteConflicts) && !string.IsNullOrWhiteSpace(resourcePath))
                    {
                        store.UpdateScene(matchedScene with { ResourcePath = resourcePath, ResourceType = type });
                        effectivePath = resourcePath;
                        // 删掉该场景旧缩略图缓存，保证场景库切到它时立刻按新视频重新抓帧。
                        try
                        {
                            var staleThumb = Path.Combine(AppPaths.ThumbnailDirectory, $"scene-{matchedScene.Id}.jpg");
                            if (File.Exists(staleThumb)) File.Delete(staleThumb);
                        }
                        catch { }
                        if (!missingLocal && overwriteConflicts) scenesOverwritten++;
                    }
                    else if (missingLocal || overwriteConflicts)
                    {
                        effectivePath = string.Empty;
                    }
                }

                // 口令 / 轻量包带了视频源引用但本地尚无文件，记录待下载列表交给应用层通过视频源插件自动拉取。
                if (string.IsNullOrWhiteSpace(effectivePath) && !string.IsNullOrWhiteSpace(packScene.SourceRef))
                {
                    pendingDownloads.Add(new PendingSceneDownload(
                        sceneId, packScene.Name.Trim(), packScene.SourceRef.Trim(), packScene.OffsetSeconds));
                }

                if (packScene.BoundTrackTitles.Count > 0)
                {
                    var boundIds = packScene.BoundTrackTitles
                        .Where(title => trackByTitle.ContainsKey(title))
                        .Select(title => trackByTitle[title])
                        .Distinct()
                        .ToArray();
                    if (boundIds.Length > 0) store.SetSceneTracks(sceneId, boundIds);
                }

                if (packScene.OffsetSeconds is { } offsetSec && !string.IsNullOrWhiteSpace(resourcePath))
                {
                    var key = WallpaperOffsetKeys.For(resourcePath);
                    var bvId = WallpaperOffsetKeys.BvIdOf(resourcePath);
                    if (string.IsNullOrEmpty(bvId)) bvId = packScene.SourceRef ?? string.Empty;
                    store.SaveWallpaperOffset(new WallpaperOffset(key, bvId, resourcePath, offsetSec, DateTimeOffset.Now));
                }
                else if (packScene.OffsetSeconds is { } lightOffset
                         && !string.IsNullOrWhiteSpace(packScene.SourceRef)
                         && !packScene.SourceRef.StartsWith(WallpaperCenterRefPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    // 轻量包带了 BV 号和偏移：提前写进偏移表，之后用户下载同 BV 号视频直接生效。
                    store.SaveWallpaperOffset(new WallpaperOffset(
                        packScene.SourceRef, packScene.SourceRef, string.Empty, lightOffset, DateTimeOffset.Now));
                }
            }
        }

        return new WorkPackImportResult(worksAdded, worksMerged, tracksAdded, scenesAdded, 0, addedWorkIds, pendingDownloads, scenesOverwritten);
    }

    public const string WallpaperCenterRefPrefix = "wp:";
    private const string OfficialSampleWallpaperId = "official-album-stage";

    /// <summary>
    /// 解析场景素材的可移植引用：
    /// 1. B 站视频沿用 BV 号；
    /// 2. 壁纸中心内置官方网页壁纸返回 wp:official-album-stage；
    /// 3. 壁纸中心已下载资源（Web/视频/特供 .drvid）返回 wp:&lt;wallpaperId&gt;。
    /// </summary>
    private static string? ResolveSceneSourceRef(
        string resourcePath,
        IReadOnlyDictionary<string, string>? wallpaperIndex = null)
    {
        var offsetKey = WallpaperOffsetKeys.For(resourcePath);
        if (offsetKey.StartsWith("BV", StringComparison.OrdinalIgnoreCase))
            return offsetKey;

        var normalizedPath = NormalizePathOrWebRoot(resourcePath);
        if (string.IsNullOrEmpty(normalizedPath)) return null;

        var officialDir = Path.Combine(AppContext.BaseDirectory, "Assets", "samples", "album-stage");
        if (string.Equals(normalizedPath, NormalizePathOrWebRoot(officialDir), StringComparison.OrdinalIgnoreCase))
            return WallpaperCenterRefPrefix + OfficialSampleWallpaperId;

        wallpaperIndex ??= LoadWallpaperDownloadPaths();
        foreach (var (id, indexedPath) in wallpaperIndex)
        {
            if (string.Equals(normalizedPath, indexedPath, StringComparison.OrdinalIgnoreCase))
                return WallpaperCenterRefPrefix + id;
        }

        return null;
    }

    private static Dictionary<string, string> LoadWallpaperDownloadPaths()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var indexPath = Path.Combine(AppPaths.Root, "wallpaper-downloads.json");
        if (!File.Exists(indexPath)) return map;

        try
        {
            var json = File.ReadAllText(indexPath);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return map;

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                if (!prop.Value.TryGetProperty("path", out var pathProp) || pathProp.ValueKind != JsonValueKind.String)
                    continue;
                var rawPath = pathProp.GetString();
                if (string.IsNullOrWhiteSpace(rawPath)) continue;

                var normalized = NormalizePathOrWebRoot(rawPath);
                if (!string.IsNullOrEmpty(normalized))
                    map[prop.Name] = normalized;
            }
        }
        catch (Exception ex)
        {
            RadioLog.Warn("读取壁纸下载索引失败，跳过 wp: 引用解析", ex);
        }

        return map;
    }

    private static string NormalizePathOrWebRoot(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        try
        {
            var web = WeWebProject.TryLoad(path);
            var target = web is not null ? web.RootDirectory : path;
            return Path.GetFullPath(target).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return path.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }

    private static string InstalledPackRecordPath(string packId) =>
        Path.Combine(AppPaths.Root, "work-packs", $"{packId}.json");

    /// <summary>读取某个作品源包的本地安装记录，未安装返回 null。</summary>
    public static InstalledWorkPackRecord? ReadInstalledPack(string packId)
    {
        var path = InstalledPackRecordPath(packId);
        if (!File.Exists(path)) return null;

        try
        {
            return JsonSerializer.Deserialize<InstalledWorkPackRecord>(File.ReadAllText(path), JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>读取全部已安装作品包记录（用于作品详情显示来源包名称、作者与版本）。</summary>
    public static IReadOnlyList<InstalledWorkPackRecord> ReadAllInstalledPacks()
    {
        var dir = Path.Combine(AppPaths.Root, "work-packs");
        if (!Directory.Exists(dir)) return [];
        var list = new List<InstalledWorkPackRecord>();
        foreach (var file in Directory.EnumerateFiles(dir, "*.json"))
        {
            try
            {
                var record = JsonSerializer.Deserialize<InstalledWorkPackRecord>(File.ReadAllText(file), JsonOptions);
                if (record is not null) list.Add(record);
            }
            catch
            {
                // 跳过损坏记录。
            }
        }
        return list;
    }

    /// <summary>保存或更新作品源包的安装记录（累积记录该包新增的作品 ID，供安全卸载与来源展示使用）。</summary>
    public static void SaveInstalledPack(string packId, string version, IReadOnlyList<int>? addedWorkIds, string? name = null, string? author = null)
    {
        var existing = ReadInstalledPack(packId);
        var mergedIds = (existing?.AddedWorkIds ?? [])
            .Concat(addedWorkIds ?? [])
            .Distinct()
            .ToList();

        var record = new InstalledWorkPackRecord(
            packId,
            version,
            DateTimeOffset.Now,
            mergedIds,
            string.IsNullOrWhiteSpace(name) ? existing?.Name : name.Trim(),
            string.IsNullOrWhiteSpace(author) ? existing?.Author : author.Trim());
        var path = InstalledPackRecordPath(packId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(record, JsonOptions));
    }

    /// <summary>
    /// 安全卸载作品源包：删除该包新增且尚未绑定本地壁纸素材的作品，保留用户已自配壁纸的作品。
    /// </summary>
    public static WorkPackUninstallResult UninstallPack(LibraryStore store, string packId)
    {
        var record = ReadInstalledPack(packId);
        var removed = 0;
        var kept = 0;

        if (record is not null)
        {
            foreach (var workId in record.AddedWorkIds)
            {
                if (store.GetWork(workId) is null) continue;

                var hasUserWallpaper = store.GetScenes(workId)
                    .Any(s => !string.IsNullOrWhiteSpace(s.ResourcePath));
                if (hasUserWallpaper)
                {
                    kept++;
                    continue;
                }

                store.DeleteWork(workId);
                removed++;
            }
        }

        var path = InstalledPackRecordPath(packId);
        if (File.Exists(path)) File.Delete(path);

        return new WorkPackUninstallResult(removed, kept);
    }

    private static Work? FindMatchingWork(IEnumerable<Work> works, WorkPackWork target)
    {
        foreach (var work in works)
        {
            if (string.Equals(work.Name, target.Name, StringComparison.OrdinalIgnoreCase)) return work;
            if (!string.IsNullOrWhiteSpace(target.OriginalName) &&
                string.Equals(work.OriginalName, target.OriginalName, StringComparison.OrdinalIgnoreCase)) return work;
            if (work.Aliases.Any(a => string.Equals(a, target.Name, StringComparison.OrdinalIgnoreCase))) return work;
        }
        return null;
    }
}
