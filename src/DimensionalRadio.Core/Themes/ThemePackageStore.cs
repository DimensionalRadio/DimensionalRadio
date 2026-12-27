using System.Buffers.Binary;
using System.IO.Compression;
using DimensionalRadio.Core.Storage;

namespace DimensionalRadio.Core.Themes;

/// <summary>
/// 已安装的样式包。都放在 <c>%LocalAppData%\DimensionalRadio\themes\{id}\</c> 下，
/// 一个目录一个包，装和删都是整目录操作。
/// </summary>
public sealed class ThemePackageStore
{
    public const long MaxArchiveBytes = 50L * 1024 * 1024;
    public const long MaxTotalExtractedBytes = 80L * 1024 * 1024;
    public const int MaxEntryCount = 64;
    public const long MaxManifestBytes = 256 * 1024;
    public const long MaxBackgroundBytes = 20L * 1024 * 1024;
    public const long MaxIconBytes = 2L * 1024 * 1024;
    public const int MaxBackgroundDimension = 8192;
    public const int MaxIconDimension = 1024;

    private static readonly HashSet<string> AllowedImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp"
    };

    public string Root => AppPaths.ThemeDirectory;

    public IReadOnlyList<ThemePackage> LoadAll()
    {
        if (!Directory.Exists(Root)) return [];

        var result = new List<ThemePackage>();

        foreach (var directory in Directory.EnumerateDirectories(Root))
        {
            if (ThemePackageLoader.Load(directory) is { } package) result.Add(package);
        }

        return result;
    }

    /// <summary>
    /// 把下载好的样式包 zip 解开并登记。解压前逐项校验路径穿越、文件白名单、流式体积上限、
    /// 图片文件头魔数和像素分辨率上限，防止 zip 炸弹或超大图撑爆内存/磁盘。
    /// </summary>
    public ThemePackage Install(string archivePath, string packageId)
    {
        if (!File.Exists(archivePath))
            throw new ThemePackageException("找不到样式包文件");

        var archiveSize = new FileInfo(archivePath).Length;
        if (archiveSize > MaxArchiveBytes)
            throw new ThemePackageException($"样式包体积超过 {MaxArchiveBytes / (1024 * 1024)} MB 上限");

        var target = Path.GetFullPath(Path.Combine(Root, AppPaths.SanitizeName(packageId, "theme")));
        if (!AppPaths.IsInside(Root, target))
            throw new ThemePackageException("样式包目录越界");
        var staging = target + ".installing";

        if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        Directory.CreateDirectory(staging);

        try
        {
            using (var archive = ZipFile.OpenRead(archivePath))
            {
                var stagingPrefix = Path.GetFullPath(staging + Path.DirectorySeparatorChar);
                var fileCount = 0;
                long totalBytes = 0;
                Span<byte> head = stackalloc byte[12];

                foreach (var entry in archive.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name)) continue;

                    var normalized = entry.FullName.Replace('\\', '/');
                    if (normalized.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase)) continue;

                    fileCount++;
                    if (fileCount > MaxEntryCount)
                        throw new ThemePackageException($"样式包内文件数超过 {MaxEntryCount} 个上限");

                    var destination = Path.GetFullPath(Path.Combine(staging, entry.FullName));
                    if (!destination.StartsWith(stagingPrefix, StringComparison.OrdinalIgnoreCase) ||
                        !AppPaths.IsInside(staging, destination))
                        throw new ThemePackageException($"样式包里有越界路径：{entry.FullName}");

                    var isRootManifest = string.Equals(normalized, ThemePackageLoader.ManifestName, StringComparison.OrdinalIgnoreCase);
                    var ext = Path.GetExtension(entry.Name);
                    if (!isRootManifest && !AllowedImageExtensions.Contains(ext))
                        throw new ThemePackageException($"样式包包含不允许的文件类型：{entry.FullName}");

                    var perFileLimit = isRootManifest ? MaxManifestBytes : MaxBackgroundBytes;
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);

                    var written = CopyEntryWithLimit(entry, destination, perFileLimit, ref totalBytes, MaxTotalExtractedBytes);

                    if (!isRootManifest)
                    {
                        var headLen = (int)Math.Min(12, written);
                        using (var fs = File.OpenRead(destination))
                        {
                            var read = fs.Read(head[..headLen]);
                            if (!DrPackageCrypto.IsSafeImageHeader(head[..read], ext))
                                throw new ThemePackageException($"图片文件头无效或与扩展名不匹配：{entry.FullName}");
                        }
                    }
                }
            }

            var loaded = ThemePackageLoader.Load(staging)
                ?? throw new ThemePackageException("样式包里没有可用的 theme.json");

            ValidateImageAsset(loaded.BackgroundPath, MaxBackgroundBytes, MaxBackgroundDimension, "背景图");
            ValidateImageAsset(loaded.PreviewPath, MaxBackgroundBytes, MaxBackgroundDimension, "预览图");
            foreach (var (key, iconPath) in loaded.Icons)
                ValidateImageAsset(iconPath, MaxIconBytes, MaxIconDimension, $"导航图标「{key}」");

            if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
            Directory.Move(staging, target);
        }
        catch (Exception exception)
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
            if (exception is ThemePackageException) throw;
            throw new ThemePackageException($"样式包解压失败：{exception.Message}");
        }

        return ThemePackageLoader.Load(target)
            ?? throw new ThemePackageException("样式包里没有可用的 theme.json");
    }

    public void Remove(string packageId)
    {
        var target = Path.GetFullPath(Path.Combine(Root, AppPaths.SanitizeName(packageId, "theme")));
        if (!AppPaths.IsInside(Root, target)) return;
        if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
    }

    private static long CopyEntryWithLimit(
        ZipArchiveEntry entry,
        string destination,
        long maxFileBytes,
        ref long totalBytes,
        long maxTotalBytes)
    {
        var buffer = new byte[81920];
        long fileBytes = 0;

        using var input = entry.Open();
        using var output = File.Create(destination);
        while (true)
        {
            var read = input.Read(buffer, 0, buffer.Length);
            if (read <= 0) break;

            fileBytes += read;
            if (fileBytes > maxFileBytes)
                throw new ThemePackageException($"文件「{entry.FullName}」超出单文件大小上限（{FormatLimit(maxFileBytes)}）");

            totalBytes += read;
            if (totalBytes > maxTotalBytes)
                throw new ThemePackageException($"样式包解压后总大小超过 {FormatLimit(maxTotalBytes)} 上限");

            output.Write(buffer, 0, read);
        }

        return fileBytes;
    }

    private static void ValidateImageAsset(string? path, long maxBytes, int maxDimension, string label)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;

        var size = new FileInfo(path).Length;
        if (size > maxBytes)
            throw new ThemePackageException($"{label}体积超过 {FormatLimit(maxBytes)} 上限");

        if (!TryReadImageDimensions(path, out var width, out var height) || width <= 0 || height <= 0)
            throw new ThemePackageException($"{label}尺寸信息读取失败或文件已损坏");

        if (width > maxDimension || height > maxDimension)
            throw new ThemePackageException($"{label}分辨率过高（{width}×{height}），上限为 {maxDimension}×{maxDimension}");
    }

    private static string FormatLimit(long bytes) =>
        bytes >= 1024 * 1024 ? $"{bytes / (1024 * 1024)} MB" : $"{bytes / 1024} KB";

    /// <summary>
    /// 零解码读取 PNG / JPEG / WebP 的原始像素宽高，避免超高分辨率“图片炸弹”在 WIC 解码阶段吃爆内存。
    /// </summary>
    public static bool TryReadImageDimensions(string path, out int width, out int height)
    {
        width = 0;
        height = 0;

        try
        {
            using var fs = File.OpenRead(path);
            Span<byte> header = stackalloc byte[30];
            var read = fs.Read(header);
            if (read < 10) return false;

            // PNG: 8B signature + 4B len + "IHDR" + 4B width + 4B height (BE)
            if (read >= 24 &&
                header[0] == 0x89 && header[1] == 0x50 && header[2] == 0x4E && header[3] == 0x47 &&
                header[12] == (byte)'I' && header[13] == (byte)'H' && header[14] == (byte)'D' && header[15] == (byte)'R')
            {
                width = BinaryPrimitives.ReadInt32BigEndian(header.Slice(16, 4));
                height = BinaryPrimitives.ReadInt32BigEndian(header.Slice(20, 4));
                return width > 0 && height > 0;
            }

            // WebP: RIFF....WEBP + VP8X / VP8 / VP8L
            if (read >= 30 &&
                header[0] == (byte)'R' && header[1] == (byte)'I' && header[2] == (byte)'F' && header[3] == (byte)'F' &&
                header[8] == (byte)'W' && header[9] == (byte)'E' && header[10] == (byte)'B' && header[11] == (byte)'P')
            {
                var chunk = header.Slice(12, 4);
                if (chunk.SequenceEqual("VP8X"u8))
                {
                    width = 1 + (header[24] | (header[25] << 8) | (header[26] << 16));
                    height = 1 + (header[27] | (header[28] << 8) | (header[29] << 16));
                    return width > 0 && height > 0;
                }
                if (chunk.SequenceEqual("VP8L"u8) && header[20] == 0x2F)
                {
                    var bits = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(21, 4));
                    width = 1 + (int)(bits & 0x3FFF);
                    height = 1 + (int)((bits >> 14) & 0x3FFF);
                    return width > 0 && height > 0;
                }
                if (chunk.SequenceEqual("VP8 "u8) && header[23] == 0x9D && header[24] == 0x01 && header[25] == 0x2A)
                {
                    width = BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(26, 2)) & 0x3FFF;
                    height = BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(28, 2)) & 0x3FFF;
                    return width > 0 && height > 0;
                }
                return false;
            }

            // JPEG: scan SOF markers within the first 256 KB
            if (header[0] == 0xFF && header[1] == 0xD8)
            {
                fs.Position = 2;
                const long scanLimit = 256 * 1024;
                Span<byte> seg = stackalloc byte[9];

                while (fs.Position < scanLimit && fs.Position < fs.Length)
                {
                    var b = fs.ReadByte();
                    if (b < 0) return false;
                    if (b != 0xFF) continue;

                    int marker;
                    do
                    {
                        marker = fs.ReadByte();
                        if (marker < 0) return false;
                    } while (marker == 0xFF);

                    if (marker is 0xD8 or 0xD9 or 0x01 || (marker >= 0xD0 && marker <= 0xD7))
                        continue;

                    if (marker == 0xDA) return false; // Start of Scan before SOF

                    var segLenByte1 = fs.ReadByte();
                    var segLenByte2 = fs.ReadByte();
                    if (segLenByte1 < 0 || segLenByte2 < 0) return false;
                    var segLen = (segLenByte1 << 8) | segLenByte2;
                    if (segLen < 2) return false;

                    var isSof = marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC;
                    if (isSof)
                    {
                        if (segLen < 7) return false;
                        if (fs.Read(seg[..5]) < 5) return false;
                        height = BinaryPrimitives.ReadUInt16BigEndian(seg.Slice(1, 2));
                        width = BinaryPrimitives.ReadUInt16BigEndian(seg.Slice(3, 2));
                        return width > 0 && height > 0;
                    }

                    fs.Position += segLen - 2;
                }
            }
        }
        catch
        {
            // 文件不可读或结构异常统一按失败处理。
        }

        return false;
    }
}
