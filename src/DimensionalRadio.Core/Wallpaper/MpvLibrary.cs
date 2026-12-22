namespace DimensionalRadio.Core.Wallpaper;

/// <summary>
/// 随安装包内置的 libmpv 在哪。DLL 是程序目录下单独的 loose 文件，
/// 替换成兼容的 LGPL 构建即可，不走扩展中心，也不校验哈希。
/// </summary>
public static class MpvLibrary
{
    public static string BundledPath => Path.Combine(AppContext.BaseDirectory, "mpv", "libmpv-2.dll");

    public static string ResolvePath() => BundledPath;

    /// <summary>有没有可用的 DLL。界面拿它决定视频相关入口要不要灰掉。</summary>
    public static bool IsAvailable() => File.Exists(BundledPath);
}