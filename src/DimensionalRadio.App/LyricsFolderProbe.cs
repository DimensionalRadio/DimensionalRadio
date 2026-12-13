using System.IO;

namespace DimensionalRadio.App;

/// <summary>
/// 探测本机现成的歌词缓存目录。只在用户点「探测」时跑一次，按固定候选路径挨个看，不递归全盘。
/// </summary>
internal static class LyricsFolderProbe
{
    public static IReadOnlyList<string> Find()
    {
        var found = new List<string>();

        foreach (var drive in DriveInfo.GetDrives())
        {
            if (!drive.IsReady || drive.DriveType is not (DriveType.Fixed or DriveType.Removable)) continue;

            var root = drive.RootDirectory.FullName;
            TryAdd(found, Path.Combine(root, "QQMusicCache", "QQMusicLyricNew"));
            TryAdd(found, Path.Combine(root, "KuGou", "Lyric"));
            TryAdd(found, Path.Combine(root, "QQMusic", "QQMusicCache", "QQMusicLyricNew"));
        }

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        TryAdd(found, Path.Combine(profile, "Music", "QQMusicCache", "QQMusicLyricNew"));
        TryAdd(found, Path.Combine(profile, "Music", "KuGou", "Lyric"));

        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        TryAdd(found, Path.Combine(roaming, "KuGou", "Lyric"));
        TryAdd(found, Path.Combine(roaming, "KuGou8", "Lyric"));

        return found;
    }

    private static void TryAdd(List<string> found, string path)
    {
        if (!Directory.Exists(path)) return;
        if (found.Any(item => string.Equals(item, path, StringComparison.OrdinalIgnoreCase))) return;

        found.Add(path);
    }
}
