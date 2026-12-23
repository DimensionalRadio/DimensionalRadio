using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DimensionalRadio.Core.Storage;

namespace DimensionalRadio.Core.Wallpaper;

public sealed record WebWallpaperImportResult(
    string ProjectJsonPath,
    string Title,
    string Author,
    string Version);

public sealed record WebWallpaperPackageInfo(
    string Title,
    string Author,
    string Version,
    byte[]? PreviewBytes = null);

/// <summary>
/// 网页壁纸单文件加密包（.drweb）：AES-256-GCM 加密与完整性认证，
/// 导入时强制执行体积上限、条目数上限、扩展名白名单、音视频/图片魔数校验与路径穿越防护。
/// </summary>
public static class WebWallpaperPackager
{
    public const string FileExtension = ".drweb";

    private static readonly byte[] WebMagic = "DRWB"u8.ToArray();
    private const byte WebContainerVersion = 0x01;
    private static readonly byte[] WebKey = SHA256.HashData("DimensionalRadio.DrWeb.v1::AES-256-GCM::2026"u8);

    private const long MaxPackageFileBytes = 512L * 1024 * 1024;
    private const long MaxSingleFileBytes = 200L * 1024 * 1024;
    private const long MaxTotalExtractedBytes = 500L * 1024 * 1024;
    private const int MaxEntryCount = 512;

    private static readonly HashSet<string> SkipDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".vs", ".vscode", "node_modules", "__pycache__"
    };

    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".html", ".htm", ".css", ".js", ".mjs", ".json", ".svg", ".txt", ".xml", ".glsl", ".vert", ".frag", ".wasm",
        ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif", ".ico", ".avif",
        ".woff", ".woff2", ".ttf", ".otf",
        ".mp4", ".webm", ".mkv", ".mov", ".mp3", ".ogg", ".wav", ".m4a", ".flac"
    };

    private static readonly HashSet<string> ImageHeaderExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif"
    };

    private static readonly HashSet<string> VideoHeaderExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".webm", ".mkv", ".mov"
    };

    public static int Export(
        string projectJsonOrDir,
        string destinationPath,
        string? titleOverride = null,
        string? authorOverride = null,
        string? versionOverride = null)
    {
        if (string.IsNullOrWhiteSpace(projectJsonOrDir))
            throw new ArgumentException("网页壁纸路径不能为空", nameof(projectJsonOrDir));
        if (string.IsNullOrWhiteSpace(destinationPath))
            throw new ArgumentException("导出路径不能为空", nameof(destinationPath));

        var resolvedInput = Directory.Exists(projectJsonOrDir)
            ? Path.Combine(projectJsonOrDir, "project.json")
            : projectJsonOrDir;

        var project = WeWebProject.TryLoad(resolvedInput)
            ?? throw new InvalidDataException("所选目录缺少有效的网页壁纸 project.json");

        var rootDir = Path.GetFullPath(project.RootDirectory);
        var filesToPack = new List<(string EntryName, string LocalPath)>();
        long totalBytes = 0;

        foreach (var file in EnumerateSafeFiles(rootDir))
        {
            var full = Path.GetFullPath(file);
            if (!AppPaths.IsInside(rootDir, full)) continue;

            var ext = Path.GetExtension(full);
            if (!AllowedExtensions.Contains(ext)) continue;

            var info = new FileInfo(full);
            if (info.Length > MaxSingleFileBytes)
                throw new InvalidOperationException($"文件「{info.Name}」超过 200 MB 上限，无法打包");

            totalBytes += info.Length;
            if (totalBytes > MaxTotalExtractedBytes)
                throw new InvalidOperationException("网页壁纸总体积超过 500 MB 上限，无法打包");

            if (filesToPack.Count >= MaxEntryCount)
                throw new InvalidOperationException($"网页壁纸文件数量超过 {MaxEntryCount} 个上限，无法打包");

            var relative = Path.GetRelativePath(rootDir, full).Replace('\\', '/');
            filesToPack.Add((relative, full));
        }

        if (filesToPack.Count == 0 ||
            !filesToPack.Any(f => string.Equals(f.EntryName, "project.json", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidDataException("网页壁纸包中缺少 project.json");
        }

        byte[] plainZip;
        using (var zipBuffer = new MemoryStream())
        {
            using (var archive = new ZipArchive(zipBuffer, ZipArchiveMode.Create, leaveOpen: true))
            {
                var hasOverrides = !string.IsNullOrWhiteSpace(titleOverride) ||
                                   !string.IsNullOrWhiteSpace(authorOverride) ||
                                   !string.IsNullOrWhiteSpace(versionOverride);
                foreach (var (entryName, localPath) in filesToPack)
                {
                    if (hasOverrides && string.Equals(entryName, "project.json", StringComparison.OrdinalIgnoreCase))
                    {
                        var node = JsonNode.Parse(File.ReadAllText(localPath)) as JsonObject ?? new JsonObject();
                        if (!string.IsNullOrWhiteSpace(titleOverride)) node["title"] = titleOverride.Trim();
                        if (!string.IsNullOrWhiteSpace(authorOverride)) node["author"] = authorOverride.Trim();
                        if (!string.IsNullOrWhiteSpace(versionOverride)) node["version"] = versionOverride.Trim();
                        var entry = archive.CreateEntry(entryName, CompressionLevel.Fastest);
                        using var stream = entry.Open();
                        var bytes = Encoding.UTF8.GetBytes(node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                        stream.Write(bytes, 0, bytes.Length);
                        continue;
                    }

                    var ext = Path.GetExtension(localPath);
                    var level = VideoHeaderExtensions.Contains(ext) || ImageHeaderExtensions.Contains(ext)
                        ? CompressionLevel.NoCompression
                        : CompressionLevel.Fastest;
                    archive.CreateEntryFromFile(localPath, entryName, level);
                }
            }
            plainZip = zipBuffer.ToArray();
        }

        if (plainZip.Length > MaxPackageFileBytes)
            throw new InvalidOperationException("打包后的 .drweb 文件超过 512 MB 上限");

        DrPackageCrypto.WriteEncrypted(destinationPath, WebMagic, WebContainerVersion, WebKey, plainZip);
        return filesToPack.Count;
    }

    /// <summary>下载目录里已经解开的 .drweb 可以删掉。用户自己放在别处的包不动。</summary>
    public static bool TryDeleteInstalledPackage(string packagePath, string managedDirectory)
    {
        if (string.IsNullOrWhiteSpace(packagePath) || string.IsNullOrWhiteSpace(managedDirectory)) return false;
        if (!packagePath.EndsWith(FileExtension, StringComparison.OrdinalIgnoreCase)) return false;

        try
        {
            var full = Path.GetFullPath(packagePath);
            if (!AppPaths.IsInside(managedDirectory, full) || !File.Exists(full)) return false;
            File.Delete(full);
            RadioLog.Info($"已删除安装完成的网页壁纸包：{Path.GetFileName(full)}");
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            RadioLog.Warn($"安装完成的网页壁纸包没删成：{packagePath}", exception);
            return false;
        }
    }

    /// <summary>
    /// 下载目录里如果还留着已经装好的 .drweb，按 MD5 对上已安装记录后删掉。
    /// </summary>
    public static int DeleteInstalledPackages(string videoDirectory, IEnumerable<string> installedMd5s)
    {
        if (string.IsNullOrWhiteSpace(videoDirectory) || !Directory.Exists(videoDirectory)) return 0;

        var wanted = installedMd5s
            .Where(md5 => !string.IsNullOrWhiteSpace(md5))
            .Select(md5 => md5.Trim().ToLowerInvariant())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (wanted.Count == 0) return 0;

        var removed = 0;
        foreach (var file in Directory.EnumerateFiles(videoDirectory, "*" + FileExtension))
        {
            try
            {
                using var stream = File.OpenRead(file);
                var md5 = Convert.ToHexString(MD5.HashData(stream)).ToLowerInvariant();
                if (!wanted.Contains(md5)) continue;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            if (TryDeleteInstalledPackage(file, videoDirectory)) removed++;
        }

        return removed;
    }

    /// <summary>只读出包里的名称、作者和版本，不解开安装。</summary>
    public static WebWallpaperPackageInfo Peek(string drwebPath)
    {
        var plainZip = DrPackageCrypto.ReadDecrypted(
            drwebPath, WebMagic, WebContainerVersion, WebKey, MaxPackageFileBytes, FileExtension);

        using var archive = new ZipArchive(new MemoryStream(plainZip, writable: false), ZipArchiveMode.Read, leaveOpen: false);
        var projectEntry = archive.Entries.FirstOrDefault(entry =>
            string.Equals(entry.FullName.Replace('\\', '/'), "project.json", StringComparison.OrdinalIgnoreCase));
        if (projectEntry is null)
            throw new InvalidDataException("壁纸包缺少 project.json");

        using var stream = projectEntry.Open();
        using var document = JsonDocument.Parse(stream);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("壁纸包里的 project.json 无效");

        var type = ReadJsonString(root, "type");
        if (!string.Equals(type, "web", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("这个包不是网页壁纸");

        var title = ReadJsonString(root, "title");
        var author = ReadJsonString(root, "author");
        var version = ReadJsonString(root, "version");
        if (string.IsNullOrWhiteSpace(author) &&
            root.TryGetProperty("general", out var general) &&
            general.ValueKind == JsonValueKind.Object)
            author = ReadJsonString(general, "author");

        return new WebWallpaperPackageInfo(
            string.IsNullOrWhiteSpace(title) ? Path.GetFileNameWithoutExtension(drwebPath) : title.Trim(),
            author.Trim(),
            version.Trim(),
            ReadPreviewBytes(archive, ReadJsonString(root, "preview")));
    }

    private static readonly string[] PreviewFallbackNames = ["preview.jpg", "preview.png", "preview.gif", "preview.webp"];
    private const long MaxPreviewBytes = 20L * 1024 * 1024;

    private static byte[]? ReadPreviewBytes(ZipArchive archive, string declared)
    {
        var entry = FindPreviewEntry(archive, declared);
        if (entry is null)
        {
            foreach (var name in PreviewFallbackNames)
            {
                entry = FindPreviewEntry(archive, name);
                if (entry is not null) break;
            }
        }

        if (entry is null || entry.Length <= 0 || entry.Length > MaxPreviewBytes) return null;

        var ext = Path.GetExtension(entry.FullName);
        if (!ImageHeaderExtensions.Contains(ext)) return null;

        using var stream = entry.Open();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static ZipArchiveEntry? FindPreviewEntry(ZipArchive archive, string relativePath)
    {
        var normalized = NormalizeSafeRelativePath(relativePath);
        if (normalized is null) return null;
        return archive.Entries.FirstOrDefault(entry =>
            string.Equals(NormalizeSafeRelativePath(entry.FullName), normalized, StringComparison.OrdinalIgnoreCase));
    }

    private static string ReadJsonString(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)) return string.Empty;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? string.Empty,
            JsonValueKind.Number => value.ToString(),
            _ => string.Empty
        };
    }

    public static WebWallpaperImportResult Import(string drwebPath)
    {
        var plainZip = DrPackageCrypto.ReadDecrypted(
            drwebPath, WebMagic, WebContainerVersion, WebKey, MaxPackageFileBytes, FileExtension);

        var hash = Convert.ToHexString(SHA256.HashData(plainZip)).ToLowerInvariant()[..8];
        Directory.CreateDirectory(AppPaths.WebWallpapersDirectory);
        var stagingDir = Path.Combine(AppPaths.WebWallpapersDirectory, $".tmp-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingDir);

        try
        {
            var stagingFull = Path.GetFullPath(stagingDir);
            var stagingPrefix = Path.GetFullPath(stagingFull + Path.DirectorySeparatorChar);
            using var archive = new ZipArchive(new MemoryStream(plainZip, writable: false), ZipArchiveMode.Read, leaveOpen: false);

            var fileCount = 0;
            long totalExtracted = 0;
            foreach (var entry in archive.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name)) continue; // 跳过目录项

                var normalized = NormalizeSafeRelativePath(entry.FullName);
                if (normalized is null)
                    throw new InvalidDataException($"壁纸包内包含非法路径：{entry.FullName}");

                var ext = Path.GetExtension(normalized);
                if (!AllowedExtensions.Contains(ext))
                {
                    RadioLog.Warn($"[网页壁纸安全] 跳过不在白名单内的文件：{normalized}");
                    continue;
                }

                fileCount++;
                if (fileCount > MaxEntryCount)
                    throw new InvalidOperationException($"壁纸包内文件数量超过 {MaxEntryCount} 个上限，拒绝导入");

                if (entry.Length > MaxSingleFileBytes)
                    throw new InvalidOperationException($"文件「{normalized}」超过 200 MB 上限，拒绝导入");

                // 解开后的绝对路径必须落在安装目录里，包内的 .. 不能把文件写到目录外面。
                var targetPath = Path.GetFullPath(Path.Combine(stagingFull, entry.FullName));
                if (!targetPath.StartsWith(stagingPrefix, StringComparison.OrdinalIgnoreCase) ||
                    !AppPaths.IsInside(stagingFull, targetPath))
                    throw new InvalidDataException($"检测到越界路径，拒绝导入：{entry.FullName}");

                ValidateMediaHeader(entry, ext, normalized);

                var parent = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrEmpty(parent))
                {
                    var parentFull = Path.GetFullPath(parent);
                    if (!parentFull.StartsWith(stagingPrefix, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(parentFull, stagingFull, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"检测到越界路径，拒绝导入：{entry.FullName}");
                    Directory.CreateDirectory(parentFull);
                }

                totalExtracted += ExtractEntryWithLimit(
                    entry, targetPath, stagingPrefix, MaxSingleFileBytes, MaxTotalExtractedBytes - totalExtracted);
            }

            var stagingProjectJson = Path.Combine(stagingFull, "project.json");
            var project = WeWebProject.TryLoad(stagingProjectJson)
                ?? throw new InvalidDataException("解压后的壁纸包缺少有效的 project.json");

            var safeTitle = AppPaths.SanitizeName(string.IsNullOrWhiteSpace(project.Title) ? "web-wallpaper" : project.Title, "web-wallpaper");
            if (safeTitle.Length > 48) safeTitle = safeTitle[..48].Trim('.');
            var finalDir = Path.GetFullPath(Path.Combine(AppPaths.WebWallpapersDirectory, $"{safeTitle}-{hash}"));
            if (!AppPaths.IsInside(AppPaths.WebWallpapersDirectory, finalDir))
                throw new InvalidDataException("目标目录校验失败");

            if (Directory.Exists(finalDir))
                Directory.Delete(finalDir, recursive: true);

            Directory.Move(stagingFull, finalDir);
            return new WebWallpaperImportResult(
                Path.Combine(finalDir, "project.json"),
                project.Title,
                project.Author,
                project.Version);
        }
        catch
        {
            try { if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, recursive: true); } catch { }
            throw;
        }
    }

    private static IEnumerable<string> EnumerateSafeFiles(string rootDir)
    {
        var stack = new Stack<string>();
        stack.Push(rootDir);

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            IEnumerable<string> subDirs;
            try { subDirs = Directory.EnumerateDirectories(current); }
            catch { continue; }

            foreach (var dir in subDirs)
            {
                var info = new DirectoryInfo(dir);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                if (SkipDirectoryNames.Contains(info.Name)) continue;
                stack.Push(dir);
            }

            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(current); }
            catch { continue; }

            foreach (var file in files)
            {
                var info = new FileInfo(file);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                yield return file;
            }
        }
    }

    private static string? NormalizeSafeRelativePath(string rawEntryName)
    {
        if (string.IsNullOrWhiteSpace(rawEntryName)) return null;
        var unified = rawEntryName.Replace('\\', '/');
        if (unified.StartsWith('/') || unified.Contains(':') || unified.Contains('\0')) return null;

        var parts = unified.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return null;
        foreach (var part in parts)
        {
            if (part is "." or "..") return null;
        }
        return string.Join('/', parts);
    }

    private static void ValidateMediaHeader(ZipArchiveEntry entry, string ext, string entryName)
    {
        var checkImage = ImageHeaderExtensions.Contains(ext);
        var checkVideo = VideoHeaderExtensions.Contains(ext);
        if (!checkImage && !checkVideo) return;

        Span<byte> head = stackalloc byte[16];
        int read;
        using (var stream = entry.Open())
            read = stream.Read(head);

        var ok = checkImage
            ? DrPackageCrypto.IsSafeImageHeader(head[..read], ext)
            : DrPackageCrypto.IsSafeVideoHeader(head[..read], ext);

        if (!ok)
            throw new InvalidDataException($"壁纸包内媒体文件头与扩展名不符，拒绝导入：{entryName}");
    }

    private static long ExtractEntryWithLimit(
        ZipArchiveEntry entry,
        string targetPath,
        string stagingPrefix,
        long maxSingleBytes,
        long remainingTotalBytes)
    {
        var fullTarget = Path.GetFullPath(targetPath);
        if (!fullTarget.StartsWith(stagingPrefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"检测到越界路径，拒绝导入：{entry.FullName}");

        using var source = entry.Open();
        using var target = File.Create(fullTarget);
        var buffer = new byte[81920];
        long written = 0;
        int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            written += read;
            if (written > maxSingleBytes)
                throw new InvalidOperationException($"文件「{entry.FullName}」实际解压体积超过 200 MB 上限");
            if (written > remainingTotalBytes)
                throw new InvalidOperationException("壁纸包实际解压总体积超过 500 MB 上限");
            target.Write(buffer, 0, read);
        }
        return written;
    }
}
