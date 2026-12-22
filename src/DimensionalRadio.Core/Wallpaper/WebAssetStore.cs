using System.Security.Cryptography;

namespace DimensionalRadio.Core.Wallpaper;

/// <summary>网页壁纸通过 dradio.pickFile 或属性面板选中的媒体文件信息。</summary>
public sealed record WebPickedFile(string Url, string Name, string Kind);

/// <summary>
/// 网页壁纸自定义媒体资产存储：把用户亲手选中的图片/视频复制到独立沙盒目录，
/// 映射到虚拟域名 https://dradio-assets.local/，支持大视频 Range 流式播放且不暴露本地磁盘。
/// </summary>
public static class WebAssetStore
{
    public const string AssetsHost = "dradio-assets.local";
    public const string AssetsOriginPrefix = "https://dradio-assets.local/";
    private const long MaxAssetBytes = 2L * 1024 * 1024 * 1024; // 2 GB
    private const long FullHashThresholdBytes = 64L * 1024 * 1024; // 64 MB
    private const int PartialHashSampleBytes = 256 * 1024;

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp", ".avif"
    };

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".webm", ".mkv", ".mov"
    };

    public static WebPickedFile? ImportFile(string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath)) return null;

        var ext = Path.GetExtension(sourcePath).ToLowerInvariant();
        string kind;
        if (ImageExtensions.Contains(ext)) kind = "image";
        else if (VideoExtensions.Contains(ext)) kind = "video";
        else return null;

        var info = new FileInfo(sourcePath);
        if (info.Length <= 0 || info.Length > MaxAssetBytes) return null;

        var hash = ComputeFingerprint(sourcePath, info.Length);
        var fileName = $"{hash}{ext}";

        Directory.CreateDirectory(AppPaths.WebAssetDirectory);
        var targetPath = Path.Combine(AppPaths.WebAssetDirectory, fileName);
        if (!AppPaths.IsInside(AppPaths.WebAssetDirectory, targetPath)) return null;

        if (!File.Exists(targetPath))
        {
            var tempPath = targetPath + $".{Guid.NewGuid():N}.tmp";
            try
            {
                File.Copy(sourcePath, tempPath, overwrite: true);
                File.Move(tempPath, targetPath, overwrite: false);
            }
            catch (IOException) when (File.Exists(targetPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
            catch
            {
                try { File.Delete(tempPath); } catch { }
                throw;
            }
        }

        return new WebPickedFile(AssetsOriginPrefix + fileName, info.Name, kind);
    }

    public static bool IsAssetUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!url.StartsWith(AssetsOriginPrefix, StringComparison.OrdinalIgnoreCase)) return false;
        var rest = url[AssetsOriginPrefix.Length..];
        if (rest.Length == 0 || rest.Contains("..", StringComparison.Ordinal) || rest.Contains('\\') || rest.Contains('/'))
            return false;
        return true;
    }

    public static bool IsVideoUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        var clean = url.Split(['?', '#'], 2)[0];
        var ext = Path.GetExtension(clean);
        return VideoExtensions.Contains(ext);
    }

    public static string BuildDialogFilter(string? accept) => accept switch
    {
        "image" => "图片文件|*.png;*.jpg;*.jpeg;*.webp;*.gif;*.bmp;*.avif",
        "video" => "视频文件|*.mp4;*.webm;*.mkv;*.mov",
        _ => "图片与视频文件|*.png;*.jpg;*.jpeg;*.webp;*.gif;*.bmp;*.avif;*.mp4;*.webm;*.mkv;*.mov|图片文件|*.png;*.jpg;*.jpeg;*.webp;*.gif;*.bmp;*.avif|视频文件|*.mp4;*.webm;*.mkv;*.mov"
    };

    private static string ComputeFingerprint(string path, long length)
    {
        using var stream = File.OpenRead(path);
        if (length <= FullHashThresholdBytes)
            return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant()[..16];

        // 大视频取头尾各 256KB + 文件总字节数，避免选大视频时卡界面。
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[PartialHashSampleBytes];
        hasher.AppendData(BitConverter.GetBytes(length));

        var headRead = stream.Read(buffer, 0, buffer.Length);
        if (headRead > 0) hasher.AppendData(buffer.AsSpan(0, headRead));

        if (length > PartialHashSampleBytes)
        {
            stream.Seek(Math.Max(0, length - PartialHashSampleBytes), SeekOrigin.Begin);
            var tailRead = stream.Read(buffer, 0, buffer.Length);
            if (tailRead > 0) hasher.AppendData(buffer.AsSpan(0, tailRead));
        }

        return Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant()[..16];
    }
}
