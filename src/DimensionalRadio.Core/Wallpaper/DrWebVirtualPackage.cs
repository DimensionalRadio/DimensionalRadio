using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace DimensionalRadio.Core.Wallpaper;

/// <summary>
/// 内存中挂载的 .drweb 虚拟网页壁纸包：
/// 直接从内存解密并按条目索引响应 WebView2 请求，全程不把 HTML/JS/图片/视频明文写入磁盘。
/// </summary>
internal sealed class DrWebVirtualPackage : IDisposable
{
    private const long MaxSingleFileBytes = 200L * 1024 * 1024;
    private const long MaxTotalBytes = 500L * 1024 * 1024;
    private const int MaxEntryCount = 512;

    private readonly Dictionary<string, byte[]> _entries;
    private bool _disposed;

    public string PackagePath { get; }
    public bool IsExclusiveEncrypted { get; }
    public WeWebProject Project { get; }

    private DrWebVirtualPackage(
        string packagePath,
        bool isExclusiveEncrypted,
        WeWebProject project,
        Dictionary<string, byte[]> entries)
    {
        PackagePath = packagePath;
        IsExclusiveEncrypted = isExclusiveEncrypted;
        Project = project;
        _entries = entries;
    }

    /// <summary>仅读取 .drweb 的 project.json 元数据与可调属性定义，不驻留大媒体文件。</summary>
    public static WeWebProject? TryLoadProjectMetadata(string drwebPath)
    {
        try
        {
            if (!WebWallpaperPackager.IsDrWebFile(drwebPath) || !File.Exists(drwebPath)) return null;

            var plainZip = WebWallpaperPackager.ReadZipBytes(drwebPath, out _);
            using var archive = new ZipArchive(new MemoryStream(plainZip, writable: false), ZipArchiveMode.Read, leaveOpen: false);
            var projectEntry = FindProjectJsonEntry(archive);
            if (projectEntry is null) return null;

            var jsonBytes = ReadEntryLimited(projectEntry, 4L * 1024 * 1024);
            if (jsonBytes is null) return null;

            var root = JsonNode.Parse(Encoding.UTF8.GetString(jsonBytes)) as JsonObject;
            if (root is null) return null;

            return WeWebProject.ParseFromJsonObject(Path.GetFullPath(drwebPath), root, entryExistsCheck: null);
        }
        catch (Exception ex)
        {
            RadioLog.Warn($"读取 .drweb 元数据失败：{drwebPath}", ex);
            return null;
        }
    }

    /// <summary>将 .drweb 完整加载进内存字典，供 WebView2 虚拟域名直接流式响应。</summary>
    public static DrWebVirtualPackage Open(string drwebPath)
    {
        var fullPath = Path.GetFullPath(drwebPath);
        var plainZip = WebWallpaperPackager.ReadZipBytes(fullPath, out var isExclusive);
        var entries = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        long totalBytes = 0;

        using (var archive = new ZipArchive(new MemoryStream(plainZip, writable: false), ZipArchiveMode.Read, leaveOpen: false))
        {
            var count = 0;
            foreach (var entry in archive.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name)) continue;
                var normalized = WebWallpaperPackager.NormalizeSafeRelativePath(entry.FullName);
                if (normalized is null) continue;
                if (!WebWallpaperPackager.IsAllowedAssetExtension(Path.GetExtension(normalized))) continue;

                count++;
                if (count > MaxEntryCount)
                    throw new InvalidOperationException($".drweb 内文件数量超过 {MaxEntryCount} 个上限");

                if (entries.ContainsKey(normalized))
                    throw new InvalidDataException($".drweb 内包含重复文件：{normalized}");

                var bytes = ReadEntryLimited(entry, MaxSingleFileBytes)
                    ?? throw new InvalidOperationException($"文件「{normalized}」超过 200 MB 上限");

                totalBytes += bytes.Length;
                if (totalBytes > MaxTotalBytes)
                    throw new InvalidOperationException(".drweb 解压总体积超过 500 MB 上限");

                entries[normalized] = bytes;
            }
        }

        if (!entries.TryGetValue("project.json", out var projectBytes))
            throw new InvalidDataException(".drweb 缺少 project.json");

        var root = JsonNode.Parse(Encoding.UTF8.GetString(projectBytes)) as JsonObject
            ?? throw new InvalidDataException(".drweb 的 project.json 无效");

        var project = WeWebProject.ParseFromJsonObject(
            fullPath,
            root,
            entryExistsCheck: rel => entries.ContainsKey(rel.Replace('\\', '/').TrimStart('/')))
            ?? throw new InvalidDataException(".drweb 不是有效的网页壁纸项目");

        return new DrWebVirtualPackage(fullPath, isExclusive, project, entries);
    }

    public bool TryGetEntry(string relativePath, out byte[] data, out string contentType)
    {
        data = [];
        contentType = "application/octet-stream";
        if (_disposed || string.IsNullOrWhiteSpace(relativePath)) return false;

        var normalized = WebWallpaperPackager.NormalizeSafeRelativePath(relativePath);
        if (normalized is null || !_entries.TryGetValue(normalized, out var found)) return false;

        data = found;
        contentType = ResolveContentType(Path.GetExtension(normalized));
        return true;
    }

    private static ZipArchiveEntry? FindProjectJsonEntry(ZipArchive archive) =>
        archive.Entries.FirstOrDefault(e =>
            !string.IsNullOrEmpty(e.Name) &&
            string.Equals(WebWallpaperPackager.NormalizeSafeRelativePath(e.FullName), "project.json", StringComparison.OrdinalIgnoreCase));

    private static byte[]? ReadEntryLimited(ZipArchiveEntry entry, long maxBytes)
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

    private static string ResolveContentType(string ext) => ext.ToLowerInvariant() switch
    {
        ".html" or ".htm" => "text/html; charset=utf-8",
        ".js" or ".mjs" => "application/javascript; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".json" => "application/json; charset=utf-8",
        ".svg" => "image/svg+xml",
        ".xml" => "application/xml; charset=utf-8",
        ".txt" or ".glsl" or ".vert" or ".frag" => "text/plain; charset=utf-8",
        ".wasm" => "application/wasm",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        ".bmp" => "image/bmp",
        ".ico" => "image/x-icon",
        ".avif" => "image/avif",
        ".woff" => "font/woff",
        ".woff2" => "font/woff2",
        ".ttf" => "font/ttf",
        ".otf" => "font/otf",
        ".mp4" => "video/mp4",
        ".webm" => "video/webm",
        ".mkv" => "video/x-matroska",
        ".mov" => "video/quicktime",
        ".mp3" => "audio/mpeg",
        ".ogg" => "audio/ogg",
        ".wav" => "audio/wav",
        ".m4a" => "audio/mp4",
        ".flac" => "audio/flac",
        _ => "application/octet-stream"
    };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var data in _entries.Values)
            CryptographicOperations.ZeroMemory(data);
        _entries.Clear();
    }
}
