using System.IO;
using System.Text.Json;
using DimensionalRadio.Core;

namespace DimensionalRadio.App;

/// <summary>
/// 记录视频源插件（如 B 站）下载或重下时的真实清晰度档位（用于区分同为 1920×1080 的 1080P / 1080P+ / 1080P60）。
/// 读取时校验文件字节大小一致，防止同名替换后误标旧档位。
/// </summary>
internal static class VideoQualityIndex
{
    private const string SuffixVideoOnly = "（仅画面）";

    private static readonly object Sync = new();
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly string StorePath = Path.Combine(AppPaths.Root, "video-quality-index.json");
    private static Dictionary<string, Entry>? _cache;

    private sealed record Entry(string Quality, long SizeBytes);

    public static void Record(string? filePath, string? quality)
    {
        if (string.IsNullOrWhiteSpace(filePath) || string.IsNullOrWhiteSpace(quality)) return;

        var normalized = NormalizeQuality(quality);
        if (string.IsNullOrEmpty(normalized)) return;

        long sizeBytes;
        try
        {
            if (!File.Exists(filePath)) return;
            sizeBytes = new FileInfo(filePath).Length;
        }
        catch
        {
            return;
        }

        var key = Path.GetFileName(filePath);
        if (string.IsNullOrWhiteSpace(key)) return;

        lock (Sync)
        {
            var map = LoadLocked();
            map[key] = new Entry(normalized, sizeBytes);
            SaveLocked(map);
        }
    }

    public static string? TryGet(string? filePath, long sizeBytes)
    {
        if (string.IsNullOrWhiteSpace(filePath) || sizeBytes <= 0) return null;

        var key = Path.GetFileName(filePath);
        if (string.IsNullOrWhiteSpace(key)) return null;

        lock (Sync)
        {
            var map = LoadLocked();
            if (map.TryGetValue(key, out var entry) && entry.SizeBytes == sizeBytes && !string.IsNullOrWhiteSpace(entry.Quality))
                return entry.Quality;
            return null;
        }
    }

    private static string NormalizeQuality(string raw)
    {
        var text = raw.Trim();
        if (text.EndsWith(SuffixVideoOnly, StringComparison.Ordinal))
            text = text[..^SuffixVideoOnly.Length].Trim();
        return text;
    }

    private static Dictionary<string, Entry> LoadLocked()
    {
        if (_cache is not null) return _cache;

        try
        {
            if (File.Exists(StorePath))
            {
                var json = File.ReadAllText(StorePath);
                var parsed = JsonSerializer.Deserialize<Dictionary<string, Entry>>(json);
                if (parsed is not null)
                {
                    _cache = new Dictionary<string, Entry>(parsed, StringComparer.OrdinalIgnoreCase);
                    return _cache;
                }
            }
        }
        catch (Exception ex)
        {
            RadioLog.Warn("读取视频清晰度记录失败，已忽略", ex);
        }

        _cache = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        return _cache;
    }

    private static void SaveLocked(Dictionary<string, Entry> map)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.Root);
            var json = JsonSerializer.Serialize(map, JsonOptions);
            var tmp = StorePath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, StorePath, overwrite: true);
        }
        catch (Exception ex)
        {
            RadioLog.Warn("保存视频清晰度记录失败", ex);
        }
    }
}
