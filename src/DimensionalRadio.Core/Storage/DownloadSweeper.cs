namespace DimensionalRadio.Core.Storage;

/// <summary>
/// 清掉下载目录里吃灰的视频。判定：三天内既没被摆上桌面、文件本身也没动过，
/// 又不是任何场景绑定的壁纸，才删。只认视频后缀，别的文件一律不碰。
/// 自动清理只动 B 站下载的视频；壁纸中心下的视频和网页壁纸都不在这里删。
/// </summary>
public static class DownloadSweeper
{
    private static readonly string[] VideoExtensions = [".mp4", ".flv", ".mkv", ".webm", ".mov"];

    /// <summary>B 站插件落盘文件名是 BVxxx-cid.mp4，旧缓存也可能是 BVxxx.mp4。</summary>
    public static bool IsBilibiliDownload(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        if (string.IsNullOrWhiteSpace(name) || !name.StartsWith("BV1", StringComparison.OrdinalIgnoreCase))
            return false;

        var dash = name.IndexOf('-');
        if (dash < 0)
            return name.Length is >= 7 and <= 15 && IsAsciiAlphaNumeric(name);

        var bvid = name[..dash];
        return bvid.Length is >= 7 and <= 15 &&
               IsAsciiAlphaNumeric(bvid) &&
               long.TryParse(name[(dash + 1)..], System.Globalization.NumberStyles.Integer,
                   System.Globalization.CultureInfo.InvariantCulture, out _);
    }

    private static bool IsAsciiAlphaNumeric(string text)
    {
        foreach (var ch in text)
        {
            if (!char.IsAsciiLetterOrDigit(ch)) return false;
        }
        return true;
    }

    /// <returns>删掉的文件完整路径，调用方拿它同步清理壁纸记忆。</returns>
    public static IReadOnlyList<string> Clean(string directory, IReadOnlyCollection<string> boundPaths,
        IReadOnlyDictionary<string, DateTime> lastPlayed, TimeSpan age, string? extraKeepPath = null,
        bool bilibiliOnly = false)
    {
        if (!Directory.Exists(directory)) return [];

        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in boundPaths)
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            try { keep.Add(Path.GetFullPath(path)); }
            catch { /* 脏路径直接忽略，别让整个清理任务中断 */ }
        }

        // 桌面默认场景不挂在任何作品上，不单独保下来的话会被当成吃灰视频清掉。
        if (!string.IsNullOrWhiteSpace(extraKeepPath))
        {
            try { keep.Add(Path.GetFullPath(extraKeepPath)); }
            catch { /* 路径坏了就交给后面的删除逻辑，别让清理任务整个挂掉 */ }
        }

        var cutoff = DateTime.UtcNow - age;
        var deleted = new List<string>();

        foreach (var file in Directory.EnumerateFiles(directory))
        {
            if (!VideoExtensions.Contains(Path.GetExtension(file).ToLowerInvariant())) continue;
            if (bilibiliOnly && !IsBilibiliDownload(file)) continue;

            var fullPath = Path.GetFullPath(file);
            if (keep.Contains(fullPath)) continue;

            // "最后一次用"取下载落盘和最近一次播放里更晚的那个：刚下完还没轮到播的不算吃灰。
            var lastUse = File.GetLastWriteTimeUtc(fullPath);
            if (lastPlayed.TryGetValue(fullPath, out var playedAt) && playedAt.ToUniversalTime() > lastUse)
                lastUse = playedAt.ToUniversalTime();
            if (lastUse > cutoff) continue;

            try
            {
                File.Delete(fullPath);
                deleted.Add(fullPath);
                RadioLog.Info($"清掉了没人用的下载视频：{Path.GetFileName(file)}");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // 还被播着/占着就先留，下次启动再试。
                RadioLog.Warn($"视频没删成：{Path.GetFileName(file)}", exception);
            }
        }

        return deleted;
    }
}
