using System.Collections.Concurrent;
using NAudio.Wave;

namespace DimensionalRadio.Core.Wallpaper;

/// <summary>
/// 检测视频音轨的首个持续有声时间点（用于把「片头静音/黑场 → 正式音乐开始」自动对齐到歌曲 0s）。
/// 纯 Windows Media Foundation 原生解码，零外部工具依赖，结果按文件与修改时间缓存。
/// </summary>
internal static class VideoAudioOnsetDetector
{
    private const double MaxScanSeconds = 45.0;
    private const double FrameSeconds = 0.02;        // 20ms 一帧
    private const float RmsThreshold = 0.012f;       // 约 -38.4 dBFS
    private const int MinConsecutiveFrames = 4;      // 连续 80ms 有声，过滤片头爆音/杂音
    private const double SnapZeroThreshold = 0.15;   // 低于 0.15s 视作无静音片头
    private const int MaxCacheEntries = 256;

    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".mov", ".webm", ".avi", ".wmv", ".m4v"
    };

    private static readonly ConcurrentDictionary<string, double?> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static bool TryGetCached(string videoPath, out double? onsetSeconds)
    {
        onsetSeconds = null;
        if (!TryBuildCacheKey(videoPath, out var key)) return false;
        return Cache.TryGetValue(key, out onsetSeconds);
    }

    public static double? Detect(string videoPath)
    {
        if (!TryBuildCacheKey(videoPath, out var key)) return null;
        if (Cache.TryGetValue(key, out var cached)) return cached;

        double? result = null;
        try
        {
            result = ScanOnsetSeconds(videoPath);
        }
        catch (Exception ex)
        {
            RadioLog.Info($"视频起声检测跳过：{Path.GetFileName(videoPath)}（{ex.Message}）");
            result = null;
        }

        if (Cache.Count >= MaxCacheEntries)
            Cache.Clear();
        Cache[key] = result;
        return result;
    }

    private static bool TryBuildCacheKey(string videoPath, out string key)
    {
        key = string.Empty;
        if (string.IsNullOrWhiteSpace(videoPath)) return false;

        var ext = Path.GetExtension(videoPath);
        if (!SupportedExtensions.Contains(ext)) return false;
        if (!File.Exists(videoPath)) return false;

        var ticks = File.GetLastWriteTimeUtc(videoPath).Ticks;
        key = $"{videoPath}|{ticks}";
        return true;
    }

    private static double? ScanOnsetSeconds(string videoPath)
    {
        using var reader = new MediaFoundationReader(videoPath);
        var provider = reader.ToSampleProvider();
        var waveFormat = provider.WaveFormat;
        var sampleRate = waveFormat.SampleRate;
        var channels = Math.Max(1, waveFormat.Channels);
        if (sampleRate <= 0) return null;

        var frameSamples = Math.Max(1, (int)Math.Round(sampleRate * FrameSeconds)) * channels;
        var maxFrames = (int)Math.Ceiling(MaxScanSeconds / FrameSeconds);
        var buffer = new float[frameSamples];

        var consecutive = 0;
        var candidateStartFrame = 0;

        for (var frame = 0; frame < maxFrames; frame++)
        {
            var read = ReadFrame(provider, buffer);
            if (read <= 0) break;

            double sumSq = 0;
            for (var i = 0; i < read; i++)
            {
                var sample = buffer[i];
                sumSq += sample * sample;
            }
            var rms = (float)Math.Sqrt(sumSq / read);

            if (rms >= RmsThreshold)
            {
                if (consecutive == 0) candidateStartFrame = frame;
                consecutive++;
                if (consecutive >= MinConsecutiveFrames)
                {
                    var seconds = candidateStartFrame * FrameSeconds;
                    return seconds < SnapZeroThreshold ? 0.0 : seconds;
                }
            }
            else
            {
                consecutive = 0;
            }
        }

        // 前 45 秒内未检测到持续有声（如纯静音氛围循环壁纸）
        return null;
    }

    private static int ReadFrame(ISampleProvider provider, float[] buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = provider.Read(buffer.AsSpan(total, buffer.Length - total));
            if (read <= 0) break;
            total += read;
        }
        return total;
    }
}
