namespace DimensionalRadio.Plugins.Bilibili;

/// <summary>搜索结果里的一条视频。</summary>
public sealed record BilibiliVideo(
    string Bvid,
    string Title,
    string Author,
    string? Cover,
    string Duration,
    long Play,
    int Pages);

/// <summary>一条可直接下载的流；DASH 场景下附带独立的音频流地址用于混流。</summary>
public sealed record BilibiliStream(string Url, string Quality, long Size, string? AudioUrl = null, long AudioSize = 0);
