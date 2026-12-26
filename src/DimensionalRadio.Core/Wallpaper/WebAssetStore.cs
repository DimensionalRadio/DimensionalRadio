using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace DimensionalRadio.Core.Wallpaper;

/// <summary>网页壁纸通过 dradio.pickFile 或属性面板选中的媒体文件信息。</summary>
public sealed record WebPickedFile(string Url, string Name, string Kind);

/// <summary>
/// 网页壁纸自定义媒体资产存储：把用户亲手选中的图片、视频或音频复制到独立沙盒目录，
/// 映射到虚拟域名 https://dradio-assets.local/，支持大文件 Range 流式播放且不暴露本地磁盘。
/// </summary>
public static class WebAssetStore
{
    public const string AssetsHost = "dradio-assets.local";
    public const string AssetsOriginPrefix = "https://dradio-assets.local/";
    private const long MaxAssetBytes = 2L * 1024 * 1024 * 1024; // 2 GB
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp", ".avif"
    };

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".webm", ".mkv", ".mov"
    };

    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".ogg", ".wav", ".m4a", ".flac"
    };

    // 资产库文件名固定是内容指纹 + 媒体后缀；只认这种 URL，避免把资产目录里的其他文件映射出去。
    // 指纹一般 16 位，撞名时会加长到 24、32……直到 64 位。
    private static readonly Regex AssetFileNamePattern = new(
        $"^[0-9a-f]{{16,64}}(?:{string.Join("|", ImageExtensions.Concat(VideoExtensions).Concat(AudioExtensions).Select(Regex.Escape))})$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex AssetUrlPattern = new(
        @"https://dradio-assets\.local/[0-9a-f]{16,64}\.(?:png|jpe?g|webp|gif|bmp|avif|mp4|webm|mkv|mov|mp3|ogg|wav|m4a|flac)(?![0-9a-z._/-])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static bool IsSupportedMediaFile(string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath)) return false;
        var ext = Path.GetExtension(sourcePath).ToLowerInvariant();
        return ImageExtensions.Contains(ext) || VideoExtensions.Contains(ext) || AudioExtensions.Contains(ext);
    }

    public static WebPickedFile? ImportFile(string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath)) return null;

        var ext = Path.GetExtension(sourcePath).ToLowerInvariant();
        string kind;
        if (ImageExtensions.Contains(ext)) kind = "image";
        else if (VideoExtensions.Contains(ext)) kind = "video";
        else if (AudioExtensions.Contains(ext)) kind = "audio";
        else return null;

        var info = new FileInfo(sourcePath);
        if (info.Length <= 0 || info.Length > MaxAssetBytes) return null;

        var fingerprint = ComputeFingerprint(sourcePath);

        Directory.CreateDirectory(AppPaths.WebAssetDirectory);
        // 指纹截成 16 位，理论上可能撞名。撞上时往后多取几位，不能直接复用别人的内容。
        for (var length = FingerprintChars; length <= fingerprint.Length; length += 8)
        {
            var fileName = $"{fingerprint[..length]}{ext}";
            var targetPath = Path.Combine(AppPaths.WebAssetDirectory, fileName);
            if (!AppPaths.IsInside(AppPaths.WebAssetDirectory, targetPath)) return null;

            if (File.Exists(targetPath))
            {
                if (SameContent(sourcePath, targetPath))
                    return new WebPickedFile(AssetsOriginPrefix + fileName, info.Name, kind);
                continue;
            }

            var tempPath = targetPath + $".{Guid.NewGuid():N}.tmp";
            try
            {
                File.Copy(sourcePath, tempPath, overwrite: true);
                try { File.SetAttributes(tempPath, FileAttributes.Normal); } catch { }
                File.Move(tempPath, targetPath, overwrite: false);
            }
            catch (IOException) when (File.Exists(targetPath))
            {
                try { File.Delete(tempPath); } catch { }
                if (!SameContent(sourcePath, targetPath)) continue;
            }
            catch
            {
                try { File.Delete(tempPath); } catch { }
                throw;
            }

            return new WebPickedFile(AssetsOriginPrefix + fileName, info.Name, kind);
        }

        return null;
    }

    /// <summary>只认资产库里生成出来的媒体资产 URL：源站、目标文件名和媒体后缀都必须对得上。</summary>
    public static bool IsAssetUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (url.Contains("..", StringComparison.Ordinal) || url.Contains('\\') ||
            url.Contains("%2e", StringComparison.OrdinalIgnoreCase) ||
            url.Contains("%2f", StringComparison.OrdinalIgnoreCase) ||
            url.Contains("%5c", StringComparison.OrdinalIgnoreCase) ||
            url.Contains("%00", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.Equals(uri.Host, AssetsHost, StringComparison.OrdinalIgnoreCase)) return false;
        if (!uri.IsDefaultPort || !string.IsNullOrEmpty(uri.UserInfo)) return false;

        string path;
        try { path = Uri.UnescapeDataString(uri.AbsolutePath); }
        catch (UriFormatException) { return false; }
        return path.Length > 1 && path[0] == '/' && AssetFileNamePattern.IsMatch(path[1..]);
    }

    public static bool IsVideoUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        var clean = url.Split(['?', '#'], 2)[0];
        var ext = Path.GetExtension(clean);
        return VideoExtensions.Contains(ext);
    }

    /// <summary>从存盘的属性 JSON 里挑出所有资产库素材，返回资产文件名；用于判断哪些内容还被引用。</summary>
    public static HashSet<string> CollectAssetFileNames(IEnumerable<string?> rawJsonValues)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in rawJsonValues)
        {
            if (string.IsNullOrEmpty(raw)) continue;
            foreach (Match match in AssetUrlPattern.Matches(raw))
            {
                if (TryGetAssetFileName(match.Value, out var fileName)) names.Add(fileName);
            }
        }

        return names;
    }

    public static bool TryGetAssetFileName(string? assetUrl, out string fileName)
    {
        fileName = string.Empty;
        if (!IsAssetUrl(assetUrl)) return false;

        string path;
        try { path = Uri.UnescapeDataString(new Uri(assetUrl!, UriKind.Absolute).AbsolutePath); }
        catch (UriFormatException) { return false; }
        if (path.Length <= 1 || path[0] != '/') return false;

        var candidate = path[1..];
        if (!AssetFileNamePattern.IsMatch(candidate)) return false;
        fileName = candidate;
        return true;
    }

    /// <summary>
    /// 候选素材里如果已经没有任何地方引用就删掉；多个壁纸共用同一份内容时只删引用全没了的那个。
    /// 只做删除，不扫描或清理其它文件，避免误伤页面正在用的目录随机图或临时选的文件。
    /// </summary>
    public static int DeleteUnreferencedAssets(IEnumerable<string> candidateFileNames, IEnumerable<string> referencedFileNames)
    {
        var keep = new HashSet<string>(referencedFileNames, StringComparer.OrdinalIgnoreCase);
        var deleted = 0;
        foreach (var fileName in candidateFileNames.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (keep.Contains(fileName) || !AssetFileNamePattern.IsMatch(fileName)) continue;
            var targetPath = Path.Combine(AppPaths.WebAssetDirectory, fileName);
            if (!AppPaths.IsInside(AppPaths.WebAssetDirectory, targetPath)) continue;

            try
            {
                if (!File.Exists(targetPath)) continue;
                try { File.SetAttributes(targetPath, FileAttributes.Normal); } catch { }
                File.Delete(targetPath);
                deleted++;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                RadioLog.Warn($"删除网页壁纸素材失败：{fileName}", exception);
            }
        }

        return deleted;
    }

    public static string BuildDialogFilter(string? accept) => accept switch
    {
        "image" => "图片文件|*.png;*.jpg;*.jpeg;*.webp;*.gif;*.bmp;*.avif",
        "video" => "视频文件|*.mp4;*.webm;*.mkv;*.mov",
        "audio" => "音频文件|*.mp3;*.ogg;*.wav;*.m4a;*.flac",
        _ => "图片、视频与音频|*.png;*.jpg;*.jpeg;*.webp;*.gif;*.bmp;*.avif;*.mp4;*.webm;*.mkv;*.mov;*.mp3;*.ogg;*.wav;*.m4a;*.flac|图片文件|*.png;*.jpg;*.jpeg;*.webp;*.gif;*.bmp;*.avif|视频文件|*.mp4;*.webm;*.mkv;*.mov|音频文件|*.mp3;*.ogg;*.wav;*.m4a;*.flac"
    };

    private const int FingerprintChars = 16;

    /// <summary>整个文件算 SHA-256。以前大文件只取头尾，中间不同的两个文件会得到同一个名字。</summary>
    private static string ComputeFingerprint(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    /// <summary>同名文件是不是同一份内容：先比大小，再逐段比字节。</summary>
    private static bool SameContent(string left, string right)
    {
        try
        {
            if (new FileInfo(left).Length != new FileInfo(right).Length) return false;

            using var a = File.OpenRead(left);
            using var b = File.OpenRead(right);
            var bufferA = new byte[81920];
            var bufferB = new byte[81920];
            while (true)
            {
                var readA = a.ReadAtLeast(bufferA, bufferA.Length, throwOnEndOfStream: false);
                var readB = b.ReadAtLeast(bufferB, bufferB.Length, throwOnEndOfStream: false);
                if (readA != readB) return false;
                if (readA == 0) return true;
                if (!bufferA.AsSpan(0, readA).SequenceEqual(bufferB.AsSpan(0, readB))) return false;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
