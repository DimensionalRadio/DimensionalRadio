using DimensionalRadio.Core.Wallpaper;

namespace DimensionalRadio.Core.Storage;

/// <summary>
/// 清掉吃灰的 Wallpaper Engine 网页壁纸副本。只动导入登记里的本地副本，
/// 壁纸中心下载的网页壁纸、工坊原件、已绑定场景和当前桌面都留下。
/// </summary>
public static class WebWallpaperSweeper
{
    /// <returns>实际删掉的入口路径，调用方拿它清属性存档。</returns>
    public static IReadOnlyList<string> Clean(
        string videoDirectory,
        IReadOnlyCollection<string> weImportPaths,
        IReadOnlyCollection<string> boundPaths,
        IReadOnlyDictionary<string, DateTime> lastPlayed,
        TimeSpan age,
        string? extraKeepPath = null,
        string? webWallpapersDirectory = null)
    {
        var keep = boundPaths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(TryFullPath)
            .Where(path => path is not null)
            .Cast<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(extraKeepPath))
        {
            var keepPath = TryFullPath(extraKeepPath);
            if (keepPath is not null) keep.Add(keepPath);
        }

        var catalogRoot = TryFullPath(webWallpapersDirectory ?? AppPaths.WebWallpapersDirectory);
        var cutoff = DateTime.UtcNow - age;
        var deleted = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var importPath in weImportPaths)
        {
            var project = TryReadImportedProject(importPath, videoDirectory, catalogRoot);
            if (project is null || !seen.Add(project.EntryPath)) continue;
            if (IsKept(project, keep)) continue;
            if (LastUseUtc(project, lastPlayed) > cutoff) continue;

            try
            {
                WallpaperEngineLibrary.DeleteLocalWebWallpaper(project.EntryPath, videoDirectory);
                deleted.Add(project.EntryPath);
                RadioLog.Info($"清掉了没人用的 WE 网页壁纸：{Path.GetFileName(project.RootDirectory)}");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                RadioLog.Warn($"WE 网页壁纸没删成：{project.RootDirectory}", exception);
            }
        }

        return deleted;
    }

    private sealed record ManagedWebProject(string EntryPath, string RootDirectory, bool IsDirectory);

    private static ManagedWebProject? TryReadImportedProject(string importPath, string videoDirectory, string? catalogRoot)
    {
        var full = TryFullPath(importPath);
        if (full is null) return null;
        if (catalogRoot is not null && IsInside(full, catalogRoot)) return null;
        if (!IsInside(full, videoDirectory) && !string.Equals(full, TryFullPath(videoDirectory), StringComparison.OrdinalIgnoreCase))
            return null;

        var project = WeWebProject.TryLoad(full);
        if (project is null) return null;

        var entry = TryFullPath(project.ProjectJsonPath) ?? full;
        var root = TryFullPath(project.RootDirectory);
        if (root is null) return null;
        if (catalogRoot is not null && IsInside(root, catalogRoot)) return null;
        if (!IsInside(root, videoDirectory)) return null;

        return new ManagedWebProject(entry, root, true);
    }

    private static bool IsInside(string path, string directory)
    {
        try
        {
            var root = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                       + Path.DirectorySeparatorChar;
            var full = Path.GetFullPath(path);
            return full.StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsKept(ManagedWebProject project, HashSet<string> keep)
    {
        if (keep.Contains(project.EntryPath)) return true;
        if (!project.IsDirectory) return false;

        var root = project.RootDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                   + Path.DirectorySeparatorChar;
        foreach (var bound in keep)
        {
            if (bound.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return true;
            if (string.Equals(bound, project.RootDirectory, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    private static DateTime LastUseUtc(ManagedWebProject project, IReadOnlyDictionary<string, DateTime> lastPlayed)
    {
        var lastUse = DateTime.MinValue;
        try { lastUse = File.GetLastWriteTimeUtc(project.EntryPath); }
        catch { /* 读不到时间就只看播放记录 */ }

        if (project.IsDirectory)
        {
            try
            {
                var directoryTime = Directory.GetLastWriteTimeUtc(project.RootDirectory);
                if (directoryTime > lastUse) lastUse = directoryTime;
            }
            catch { /* 目录时间读失败不影响按入口文件判断 */ }
        }

        foreach (var key in new[] { project.EntryPath, project.RootDirectory })
        {
            if (lastPlayed.TryGetValue(key, out var playedAt) && playedAt.ToUniversalTime() > lastUse)
                lastUse = playedAt.ToUniversalTime();
        }

        return lastUse;
    }

    private static string? TryFullPath(string path)
    {
        try { return Path.GetFullPath(path); }
        catch { return null; }
    }
}
