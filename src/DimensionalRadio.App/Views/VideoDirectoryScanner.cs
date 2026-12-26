using System.IO;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Models;
using DimensionalRadio.Core.Wallpaper;
using DimensionalRadio.Plugins;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 扫本地壁纸目录里的视频和网页壁纸，并标注它绑定到了哪个作品的哪个场景。
/// 空间管理和壁纸中心本地页共用这一份扫描，网页项目会顺带把桌面上正在用的外部项目收进来。
/// </summary>
internal static class VideoDirectoryScanner
{
    private static readonly string[] VideoExtensions = [".mp4", ".flv", ".mkv", ".webm", ".mov", ".drvid"];

    public static List<VideoItemVm> Scan(RadioRuntime runtime, IReadOnlyList<IVideoPanelPlugin>? providers = null, bool includeWeb = false)
    {
        var dir = runtime.Settings.VideoDirectory;
        var works = runtime.Library.GetWorks().ToDictionary(w => w.Id, w => w.Name);
        var scenes = runtime.Library.GetScenes();
        var importedCopies = includeWeb
            ? BuildImportedCopySet(WallpaperEngineLibrary.LoadImportIndex().Values)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var sceneMap = new Dictionary<string, (List<string> Names, int? FirstSceneId)>(StringComparer.OrdinalIgnoreCase);
        var webCandidates = new Dictionary<string, (string Path, WeWebProject? Project)>(StringComparer.OrdinalIgnoreCase);

        void RegisterWebCandidate(string fullPath)
        {
            var project = WeWebProject.TryLoad(fullPath);
            if (project is not null)
                webCandidates.TryAdd(project.RootDirectory, (fullPath, project));
            else if (WallpaperSource.DetectType(fullPath) == SceneResourceType.Web && File.Exists(fullPath))
                webCandidates.TryAdd(fullPath, (fullPath, null));
        }

        foreach (var scene in scenes)
        {
            if (string.IsNullOrWhiteSpace(scene.ResourcePath)) continue;
            string full;
            try { full = Path.GetFullPath(scene.ResourcePath); }
            catch { continue; }

            var key = SceneKey(full);
            if (includeWeb) RegisterWebCandidate(full);

            var workName = works.TryGetValue(scene.WorkId, out var name) ? name : "未归类";
            var label = $"{workName} / {scene.Name}";
            if (!sceneMap.TryGetValue(key, out var entry))
            {
                entry = ([], scene.Id);
                sceneMap[key] = entry;
            }
            entry.Names.Add(label);
        }

        // 默认场景不挂在作品下，单独标出来；它也算“在用”，不能被当成未绑定视频清掉。
        if (!string.IsNullOrWhiteSpace(runtime.Settings.DefaultScenePath))
        {
            try
            {
                var deskFull = Path.GetFullPath(runtime.Settings.DefaultScenePath);
                if (includeWeb) RegisterWebCandidate(deskFull);

                var deskKey = SceneKey(deskFull);
                if (!sceneMap.TryGetValue(deskKey, out var desk))
                {
                    desk = ([], null);
                    sceneMap[deskKey] = desk;
                }
                desk.Names.Add("桌面默认场景");
            }
            catch
            {
                // 路径坏掉就当没设默认场景。
            }
        }

        var result = new List<VideoItemVm>();
        var seenWebRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddWeb(string fullPath, WeWebProject? project, string boundKey)
        {
            var root = project?.RootDirectory ?? fullPath;
            if (!seenWebRoots.Add(root)) return;

            sceneMap.TryGetValue(boundKey, out var bound);
            DateTime modified;
            try { modified = File.GetLastWriteTime(fullPath); }
            catch { modified = DateTime.MinValue; }

            var displayName = project is null
                ? WallpaperSource.ResolveDisplayTitle(fullPath)
                : string.IsNullOrWhiteSpace(project.Title) ? null : project.Title;
            var copyRoot = project?.RootDirectory ?? fullPath;
            var inVideoDirectory = AppPaths.IsInside(dir, copyRoot);
            var canDelete = inVideoDirectory || AppPaths.IsInside(AppPaths.WebWallpapersDirectory, copyRoot);
            var bytes = project is not null ? GetDirectorySize(project.RootDirectory) : FileSize(fullPath);
            result.Add(new VideoItemVm(fullPath, bytes, modified,
                bound.Names ?? [], bound.FirstSceneId, false,
                displayName: displayName,
                resourceType: SceneResourceType.Web,
                webProject: project,
                canDelete: canDelete,
                isInVideoDirectory: inVideoDirectory,
                isWallpaperEngineCopy: IsWallpaperEngineCopy(fullPath, copyRoot, importedCopies)));
        }

        if (Directory.Exists(dir))
        {
            foreach (var file in SafeEnumerateFiles(dir))
            {
                if (!VideoExtensions.Contains(Path.GetExtension(file).ToLowerInvariant())) continue;

                try
                {
                    var info = new FileInfo(file);
                    var full = Path.GetFullPath(file);
                    sceneMap.TryGetValue(full, out var bound);
                    var canRedownload = providers?.Any(p => p.CanRedownload(full)) ?? false;
                    string? displayName = null;
                    DrVidPackageInfo? drVidInfo = null;
                    if (DrVidPackager.IsDrVidFile(full))
                    {
                        try
                        {
                            drVidInfo = DrVidPackager.Peek(full);
                            if (!string.IsNullOrWhiteSpace(drVidInfo.Title))
                                displayName = drVidInfo.Title;
                        }
                        catch
                        {
                        }
                    }
                    result.Add(new VideoItemVm(full, info.Length, info.LastWriteTime,
                        bound.Names ?? [], bound.FirstSceneId, canRedownload,
                        displayName: displayName,
                        drVidInfo: drVidInfo));
                }
                catch
                {
                    // 跳过无法读取的文件。
                }
            }

            if (includeWeb)
            {
                foreach (var file in SafeEnumerateFiles(dir))
                {
                    if (WallpaperSource.DetectType(file) != SceneResourceType.Web) continue;
                    try
                    {
                        var full = Path.GetFullPath(file);
                        var project = WeWebProject.TryLoad(full);
                        AddWeb(full, project, project?.RootDirectory ?? full);
                    }
                    catch
                    {
                        // 坏掉的 html 直接跳过。
                    }
                }

                foreach (var subDir in SafeEnumerateDirectories(dir))
                {
                    var projectJson = Path.Combine(subDir, "project.json");
                    if (!File.Exists(projectJson)) continue;

                    try
                    {
                        var full = Path.GetFullPath(projectJson);
                        var project = WeWebProject.TryLoad(full);
                        if (project is null) continue;
                        AddWeb(full, project, project.RootDirectory);
                    }
                    catch
                    {
                        // 坏项目跳过。
                    }
                }

                // 已经绑到场景或设为桌面的外部网页项目（比如工坊目录）也收进来，否则本地页看不到。
                foreach (var (key, candidate) in webCandidates)
                    AddWeb(candidate.Path, candidate.Project, key);
            }
        }
        else if (includeWeb)
        {
            foreach (var (key, candidate) in webCandidates)
                AddWeb(candidate.Path, candidate.Project, key);
        }

        if (includeWeb && Directory.Exists(AppPaths.WebWallpapersDirectory))
        {
            foreach (var subDir in SafeEnumerateDirectories(AppPaths.WebWallpapersDirectory))
            {
                var projectJson = Path.Combine(subDir, "project.json");
                if (!File.Exists(projectJson)) continue;
                try
                {
                    var full = Path.GetFullPath(projectJson);
                    var project = WeWebProject.TryLoad(full);
                    if (project is null) continue;
                    AddWeb(full, project, project.RootDirectory);
                }
                catch
                {
                    // 损坏的托管壁纸目录跳过。
                }
            }
        }

        result.Sort((a, b) =>
        {
            var byKind = b.IsWeb.CompareTo(a.IsWeb);
            if (byKind != 0) return byKind;
            if (a.IsWeb) return string.Compare(a.FileName, b.FileName, StringComparison.OrdinalIgnoreCase);
            return b.Bytes.CompareTo(a.Bytes);
        });
        return result;
    }

    /// <summary>只有导入登记里的那份才是 Wallpaper Engine 本地副本。</summary>
    private static bool IsWallpaperEngineCopy(string fullPath, string root, HashSet<string> importedCopies)
    {
        if (importedCopies.Count == 0) return false;
        if (importedCopies.Contains(fullPath)) return true;
        try
        {
            var normalizedRoot = Path.GetFullPath(root);
            return importedCopies.Contains(normalizedRoot);
        }
        catch
        {
            return false;
        }
    }

    private static HashSet<string> BuildImportedCopySet(IEnumerable<string> importedPaths)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var imported in importedPaths)
        {
            if (string.IsNullOrWhiteSpace(imported)) continue;
            try
            {
                var importedFull = Path.GetFullPath(imported);
                set.Add(importedFull);
                var importedRoot = Directory.Exists(importedFull)
                    ? importedFull
                    : Path.GetDirectoryName(importedFull);
                if (!string.IsNullOrEmpty(importedRoot))
                    set.Add(Path.GetFullPath(importedRoot));
            }
            catch
            {
                // 坏路径不算导入副本。
            }
        }
        return set;
    }

    /// <summary>WE 网页项目按项目根目录归并：选 html 还是 project.json 都算同一个壁纸。</summary>
    private static string SceneKey(string fullPath) =>
        WeWebProject.TryLoad(fullPath)?.RootDirectory ?? fullPath;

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
            return 0;
        }
    }

    private static long FileSize(string path)
    {
        try { return File.Exists(path) ? new FileInfo(path).Length : 0; }
        catch { return 0; }
    }

    private static IEnumerable<string> SafeEnumerateFiles(string dir)
    {
        try { return Directory.EnumerateFiles(dir).ToArray(); }
        catch { return []; }
    }

    private static IEnumerable<string> SafeEnumerateDirectories(string dir)
    {
        try { return Directory.EnumerateDirectories(dir).ToArray(); }
        catch { return []; }
    }
}