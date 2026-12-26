using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace DimensionalRadio.Core.Wallpaper;

public enum WeWallpaperKind
{
    Video,
    Web
}

/// <summary>本机 Wallpaper Engine 工坊目录里的一张可导入壁纸。</summary>
public sealed record WeDownloadedWallpaper(
    string WorkshopId,
    string Title,
    string Author,
    WeWallpaperKind Kind,
    string SourceDirectory,
    string EntryPath,
    string? PreviewPath,
    IReadOnlyList<string> Tags,
    long SizeBytes,
    DateTime DownloadedAtUtc)
{
    public string SearchText => $"{Title} {Author} {string.Join(' ', Tags)} {WorkshopId}";
}

public sealed record WallpaperEngineScanResult(
    IReadOnlyList<WeDownloadedWallpaper> Items,
    int SkippedCount);

/// <summary>
/// 找本机 Steam 工坊里 Wallpaper Engine（AppID 431960）已下载的壁纸。
/// 只收次元电台能播的 video / web 项目；scene、application 和缺文件的坏项目直接跳过。
/// </summary>
public static class WallpaperEngineLibrary
{
    private const string WeAppId = "431960";

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".flv", ".mkv", ".webm", ".mov"
    };

    private static readonly Regex VdfPathPattern = new(@"""path""\s+""([^""]+)""", RegexOptions.Compiled);

    private static readonly object ImportIndexLock = new();

    private static string ImportIndexPath => Path.Combine(AppPaths.Root, "wallpaper-engine-imports.json");

    public static WallpaperEngineScanResult Discover(CancellationToken cancellationToken = default)
    {
        var items = new List<WeDownloadedWallpaper>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var skipped = 0;

        foreach (var workshopDir in FindWorkshopDirectories())
        {
            cancellationToken.ThrowIfCancellationRequested();

            IEnumerable<string> projectDirs;
            try
            {
                projectDirs = Directory.EnumerateDirectories(workshopDir).ToArray();
            }
            catch
            {
                continue;
            }

            foreach (var projectDir in projectDirs)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var item = TryReadProject(projectDir, out var supported);
                if (item is not null)
                {
                    if (seen.Add(item.EntryPath)) items.Add(item);
                }
                else if (!supported)
                {
                    skipped++;
                }
            }
        }

        items.Sort((left, right) => right.DownloadedAtUtc.CompareTo(left.DownloadedAtUtc));
        return new WallpaperEngineScanResult(items, skipped);
    }

    /// <summary>复制到次元电台的本地壁纸目录；重名时自动加 (2)，不覆盖已有文件。</summary>
    public static async Task<string> ImportAsync(
        WeDownloadedWallpaper item,
        string destinationDirectory,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(destinationDirectory);
        var stem = AppPaths.SanitizeName(item.Title, $"we-{item.WorkshopId}");

        if (item.Kind == WeWallpaperKind.Video)
        {
            var extension = Path.GetExtension(item.EntryPath);
            var target = UniqueFilePath(destinationDirectory, stem, extension);
            var created = false;
            try
            {
                await CopyFileAsync(item.EntryPath, target, cancellationToken, () => created = true).ConfigureAwait(false);
            }
            catch
            {
                if (created) TryDeleteFile(target);
                throw;
            }

            SaveImportRecord(item.WorkshopId, target);
            return target;
        }

        var targetDirectory = UniqueDirectoryPath(destinationDirectory, stem);
        var createdDir = false;
        try
        {
            Directory.CreateDirectory(targetDirectory);
            createdDir = true;
            await CopyDirectoryAsync(item.SourceDirectory, targetDirectory, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            if (createdDir) TryDeleteDirectory(targetDirectory);
            throw;
        }

        var projectJson = Path.Combine(targetDirectory, "project.json");
        SaveImportRecord(item.WorkshopId, projectJson);
        return projectJson;
    }

    /// <summary>
    /// 删除次元电台本地目录里的网页壁纸副本：项目目录整目录删，单个 html 只删文件，
    /// 同时清掉写入时留下的工坊导入登记。Wallpaper Engine 工坊里的原文件不动。
    /// </summary>
    public static void DeleteLocalWebWallpaper(string resourcePath, string videoDirectory, string? webWallpapersDirectory = null)
    {
        lock (ImportIndexLock)
        {
            var full = Path.GetFullPath(resourcePath);
            var index = ReadImportIndexFile();
            var removedIds = index
                .Where(pair => IsSameOrInside(pair.Value, full))
                .Select(pair => pair.Key)
                .ToList();

            DeleteLocalCopy(full, videoDirectory, webWallpapersDirectory ?? AppPaths.WebWallpapersDirectory);

            if (removedIds.Count > 0)
            {
                foreach (var id in removedIds) index.Remove(id);
                WriteImportIndexFile(index);
            }
        }
    }

    /// <summary>本地文件被空间管理直接删掉后，把指向它的导入登记一并清掉。</summary>
    public static void ForgetImportedPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        lock (ImportIndexLock)
        {
            var index = ReadImportIndexFile();
            var removed = index
                .Where(pair => IsSameOrInside(pair.Value, path) || IsSameOrInside(path, pair.Value))
                .Select(pair => pair.Key)
                .ToList();
            if (removed.Count == 0) return;

            foreach (var id in removed) index.Remove(id);
            WriteImportIndexFile(index);
        }
    }

    /// <summary>工坊编号到本地落盘路径；只有路径真实存在才算已导入。</summary>
    public static Dictionary<string, string> LoadImportIndex()
    {
        lock (ImportIndexLock)
        {
            var loaded = ReadImportIndexFile();
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (id, path) in loaded)
            {
                if (File.Exists(path) || Directory.Exists(path))
                    result[id] = path;
            }
            return result;
        }
    }

    private static WeDownloadedWallpaper? TryReadProject(string projectDir, out bool supported)
    {
        supported = false;
        var projectJson = Path.Combine(projectDir, "project.json");
        if (!File.Exists(projectJson)) return null;

        var root = WeWebProject.ReadObject(projectJson);
        if (root is null) return null;

        var workshopId = Path.GetFileName(projectDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var type = WeWebProject.ReadString(root, "type")?.Trim().ToLowerInvariant() ?? string.Empty;
        var title = ReadTitle(root, workshopId);
        var tags = ReadTags(root);
        DateTime downloadedAt;
        try { downloadedAt = Directory.GetLastWriteTimeUtc(projectDir); }
        catch { downloadedAt = DateTime.MinValue; }

        if (type == "web")
        {
            var project = WeWebProject.TryLoad(projectJson);
            if (project is null) return null;

            supported = true;
            return new WeDownloadedWallpaper(
                workshopId,
                string.IsNullOrWhiteSpace(project.Title) ? title : project.Title.Trim(),
                project.Author,
                WeWallpaperKind.Web,
                project.RootDirectory,
                project.ProjectJsonPath,
                project.PreviewFullPath,
                tags,
                GetDirectorySize(project.RootDirectory),
                downloadedAt);
        }

        if (type == "video")
        {
            var entry = WeWebProject.ReadString(root, "file");
            if (string.IsNullOrWhiteSpace(entry)) return null;

            var videoPath = WeWebProject.CombineInside(projectDir, entry);
            if (videoPath is null || !File.Exists(videoPath)) return null;
            if (!VideoExtensions.Contains(Path.GetExtension(videoPath))) return null;

            supported = true;
            long size;
            try { size = new FileInfo(videoPath).Length; }
            catch { size = 0L; }

            return new WeDownloadedWallpaper(
                workshopId,
                title,
                WeWebProject.ReadString(root, "author") ?? string.Empty,
                WeWallpaperKind.Video,
                projectDir,
                videoPath,
                ResolvePreview(projectDir, WeWebProject.ReadString(root, "preview")),
                tags,
                size,
                downloadedAt);
        }

        return null;
    }

    private static string ReadTitle(JsonObject root, string fallback) =>
        string.IsNullOrWhiteSpace(WeWebProject.ReadString(root, "title"))
            ? fallback
            : WeWebProject.ReadString(root, "title")!.Trim();

    private static IReadOnlyList<string> ReadTags(JsonObject root)
    {
        if (root["tags"] is not JsonArray array) return [];
        var tags = new List<string>();
        foreach (var node in array)
        {
            if (node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text))
                tags.Add(text.Trim());
        }
        return tags;
    }

    private static string? ResolvePreview(string projectDir, string? declared)
    {
        if (!string.IsNullOrWhiteSpace(declared))
        {
            var full = WeWebProject.CombineInside(projectDir, declared);
            if (full is not null && File.Exists(full)) return full;
        }

        foreach (var name in new[] { "preview.jpg", "preview.png", "preview.gif", "preview.webp" })
        {
            var full = Path.Combine(projectDir, name);
            if (File.Exists(full)) return full;
        }
        return null;
    }

    private static long GetDirectorySize(string directory)
    {
        try
        {
            long total = 0;
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                try { total += new FileInfo(file).Length; }
                catch { }
            }
            return total;
        }
        catch
        {
            return 0L;
        }
    }

    private static List<string> FindWorkshopDirectories()
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var library in FindSteamLibraries())
        {
            var workshopDir = Path.Combine(library, "steamapps", "workshop", "content", WeAppId);
            if (!Directory.Exists(workshopDir)) continue;
            if (seen.Add(Path.GetFullPath(workshopDir))) result.Add(workshopDir);
        }

        return result;
    }

    private static List<string> FindSteamLibraries()
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddLibrary(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                var full = Path.GetFullPath(path.Replace(@"\\", @"\"));
                if (Directory.Exists(full) && seen.Add(full)) result.Add(full);
            }
            catch
            {
                // 坏路径跳过。
            }
        }

        var steamRoot = ReadSteamRoot();
        AddLibrary(steamRoot);
        if (string.IsNullOrWhiteSpace(steamRoot)) return result;

        try
        {
            var vdf = Path.Combine(steamRoot.Replace(@"\\", @"\"), "steamapps", "libraryfolders.vdf");
            if (File.Exists(vdf))
            {
                var text = File.ReadAllText(vdf);
                foreach (Match match in VdfPathPattern.Matches(text))
                    AddLibrary(match.Groups[1].Value);
            }
        }
        catch
        {
            // 读不到清单就只用主库。
        }

        return result;
    }

    private static string? ReadSteamRoot()
    {
        foreach (var (hive, key, valueName) in new[]
                 {
                     (RegistryHive.CurrentUser, @"Software\Valve\Steam", "SteamPath"),
                     (RegistryHive.LocalMachine, @"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath"),
                     (RegistryHive.LocalMachine, @"SOFTWARE\Valve\Steam", "InstallPath")
                 })
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
                using var steamKey = baseKey.OpenSubKey(key);
                if (steamKey?.GetValue(valueName) is string path && !string.IsNullOrWhiteSpace(path))
                    return path;
            }
            catch
            {
                // 注册表项不存在或不可读，继续试下一个。
            }
        }
        return null;
    }

    private static async Task CopyFileAsync(
        string source,
        string target,
        CancellationToken cancellationToken,
        Action? onCreated = null)
    {
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
            1024 * 1024, useAsync: true);
        await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            1024 * 1024, useAsync: true);
        onCreated?.Invoke();
        await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
    }

    private static async Task CopyDirectoryAsync(string source, string target, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(target);
        var stack = new Stack<string>();
        stack.Push(source);

        while (stack.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = stack.Pop();

            IEnumerable<string> subDirs;
            try { subDirs = Directory.EnumerateDirectories(current); }
            catch { continue; }

            foreach (var dir in subDirs)
            {
                try
                {
                    var dirInfo = new DirectoryInfo(dir);
                    if ((dirInfo.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    stack.Push(dir);
                }
                catch { continue; }
            }

            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(current); }
            catch { continue; }

            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var fileInfo = new FileInfo(file);
                    if ((fileInfo.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                }
                catch { continue; }

                var relative = Path.GetRelativePath(source, file);
                var destination = Path.Combine(target, relative);
                var parent = Path.GetDirectoryName(destination);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                await CopyFileAsync(file, destination, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static string UniqueFilePath(string folder, string stem, string extension)
    {
        var path = Path.Combine(folder, stem + extension);
        for (var index = 2; File.Exists(path) || Directory.Exists(path); index++)
            path = Path.Combine(folder, $"{stem} ({index}){extension}");
        return path;
    }

    private static string UniqueDirectoryPath(string folder, string stem)
    {
        var path = Path.Combine(folder, stem);
        for (var index = 2; File.Exists(path) || Directory.Exists(path); index++)
            path = Path.Combine(folder, $"{stem} ({index})");
        return path;
    }

    private static void SaveImportRecord(string workshopId, string path)
    {
        lock (ImportIndexLock)
        {
            try
            {
                var index = ReadImportIndexFile();
                foreach (var id in index.Keys.ToList())
                {
                    var existing = index[id];
                    if (!File.Exists(existing) && !Directory.Exists(existing)) index.Remove(id);
                }

                index[workshopId] = path;
                WriteImportIndexFile(index);
            }
            catch
            {
                // 索引写失败不影响已经复制好的壁纸，下次还能凭本地列表看到。
            }
        }
    }

    private static Dictionary<string, string> ReadImportIndexFile()
    {
        var index = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!File.Exists(ImportIndexPath)) return index;
            var loaded = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(ImportIndexPath));
            if (loaded is null) return index;
            foreach (var (id, path) in loaded)
            {
                if (!string.IsNullOrWhiteSpace(path)) index[id] = path;
            }
        }
        catch
        {
            // 读坏了就当空表，别挡住扫描。
        }
        return index;
    }

    private static void WriteImportIndexFile(Dictionary<string, string> index)
    {
        Directory.CreateDirectory(AppPaths.Root);
        var temp = ImportIndexPath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(index));
        File.Move(temp, ImportIndexPath, overwrite: true);
    }

    private static void DeleteLocalCopy(string resourcePath, params string[] allowedDirectories)
    {
        var full = Path.GetFullPath(resourcePath);
        var isProjectJson = string.Equals(Path.GetFileName(full), "project.json", StringComparison.OrdinalIgnoreCase);
        var target = isProjectJson ? Path.GetDirectoryName(full) ?? full : full;

        if (!allowedDirectories.Any(directory => IsStrictlyInside(target, directory)))
            throw new InvalidOperationException("只能删除次元电台本地壁纸目录里的副本");

        if (File.Exists(full))
        {
            if (isProjectJson)
            {
                var projectDirectory = Path.GetDirectoryName(full);
                if (!string.IsNullOrEmpty(projectDirectory) && Directory.Exists(projectDirectory))
                {
                    Directory.Delete(projectDirectory, recursive: true);
                    return;
                }
            }
            File.Delete(full);
            return;
        }

        if (Directory.Exists(target))
            Directory.Delete(target, recursive: true);
    }

    private static bool IsStrictlyInside(string path, string directory)
    {
        try
        {
            var root = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return !string.Equals(full, root, StringComparison.OrdinalIgnoreCase) &&
                   full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static bool IsSameOrInside(string candidate, string path)
    {
        try
        {
            var fullCandidate = Path.GetFullPath(candidate).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var fullPath = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return string.Equals(fullCandidate, fullPath, StringComparison.OrdinalIgnoreCase) ||
                   fullCandidate.StartsWith(fullPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                   fullPath.StartsWith(fullCandidate + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch { }
    }
}