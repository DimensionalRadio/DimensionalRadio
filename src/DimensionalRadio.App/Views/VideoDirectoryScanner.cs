using System.IO;
using DimensionalRadio.Core;
using DimensionalRadio.Plugins;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 扫下载目录里的视频，并标注它绑定到了哪个作品的哪个场景。
/// 设置页的空间管理和壁纸中心的本地地址共用这一份，不各扫各的。
/// </summary>
internal static class VideoDirectoryScanner
{
    private static readonly string[] VideoExtensions = [".mp4", ".flv", ".mkv", ".webm", ".mov"];

    public static List<VideoItemVm> Scan(RadioRuntime runtime, IReadOnlyList<IVideoPanelPlugin>? providers = null)
    {
        var dir = runtime.Settings.VideoDirectory;
        if (!Directory.Exists(dir)) return [];

        var works = runtime.Library.GetWorks().ToDictionary(w => w.Id, w => w.Name);
        var scenes = runtime.Library.GetScenes();

        var sceneMap = new Dictionary<string, (List<string> Names, int? FirstSceneId)>(StringComparer.OrdinalIgnoreCase);
        foreach (var scene in scenes)
        {
            if (string.IsNullOrWhiteSpace(scene.ResourcePath)) continue;
            string full;
            try { full = Path.GetFullPath(scene.ResourcePath); }
            catch { continue; }

            var workName = works.TryGetValue(scene.WorkId, out var name) ? name : "未归类";
            var label = $"{workName} / {scene.Name}";
            if (!sceneMap.TryGetValue(full, out var entry))
            {
                entry = ([], scene.Id);
                sceneMap[full] = entry;
            }
            entry.Names.Add(label);
        }

        // 默认场景不挂在作品下，单独标出来；它也算“在用”，不能被当成未绑定视频清掉。
        if (!string.IsNullOrWhiteSpace(runtime.Settings.DefaultScenePath))
        {
            try
            {
                var deskPath = Path.GetFullPath(runtime.Settings.DefaultScenePath);
                if (!sceneMap.TryGetValue(deskPath, out var desk))
                {
                    desk = ([], null);
                    sceneMap[deskPath] = desk;
                }
                desk.Names.Add("桌面默认场景");
            }
            catch
            {
                // 路径坏掉就当没设默认场景。
            }
        }

        var result = new List<VideoItemVm>();
        foreach (var file in Directory.EnumerateFiles(dir))
        {
            if (!VideoExtensions.Contains(Path.GetExtension(file).ToLowerInvariant())) continue;

            try
            {
                var info = new FileInfo(file);
                var full = Path.GetFullPath(file);
                sceneMap.TryGetValue(full, out var bound);
                var canRedownload = providers?.Any(p => p.CanRedownload(full)) ?? false;
                result.Add(new VideoItemVm(full, info.Length, info.LastWriteTime,
                    bound.Names ?? [], bound.FirstSceneId, canRedownload));
            }
            catch
            {
                // 跳过无法读取的文件。
            }
        }

        result.Sort((a, b) => b.Bytes.CompareTo(a.Bytes));
        return result;
    }
}
