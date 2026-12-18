namespace DimensionalRadio.Core.Storage;

/// <summary>
/// 用户手动摆过的壁纸进度偏差。下次切到同一段视频就按这个偏差对位，
/// 以后做作品源导出时也是现成数据。
/// </summary>
public sealed record WallpaperOffset(
    string VideoKey,
    string SourceId,
    string VideoPath,
    double OffsetSeconds,
    DateTimeOffset UpdatedAt);

/// <summary>
/// 壁纸偏差记录的键：B 站下载的文件名是 {BV号}-{cid}.mp4，用 BV 号当键；
/// 本地视频用完整路径的小写形式。读写、导出和清理都必须走同一套规则。
/// </summary>
public static class WallpaperOffsetKeys
{
    public static string For(string resourcePath)
    {
        if (string.IsNullOrWhiteSpace(resourcePath)) return string.Empty;

        var name = Path.GetFileNameWithoutExtension(resourcePath);
        var dash = name.IndexOf('-');

        if (name.StartsWith("BV", StringComparison.OrdinalIgnoreCase) && dash > 2)
            return name[..dash];

        return resourcePath.ToLowerInvariant();
    }

    public static string BvIdOf(string resourcePath)
    {
        var key = For(resourcePath);
        return key.StartsWith("BV", StringComparison.OrdinalIgnoreCase) ? key : string.Empty;
    }
}

/// <summary>一次文件系统对账的结果：删掉多少失效记忆、迁移了多少条、清掉多少播放时间。</summary>
public sealed record VideoMemoryReconcileResult(int RemovedOffsets, int RemovedUsage, int RelocatedOffsets)
{
    public int Total => RemovedOffsets + RemovedUsage + RelocatedOffsets;
}

