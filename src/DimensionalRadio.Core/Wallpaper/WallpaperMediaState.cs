namespace DimensionalRadio.Core.Wallpaper;

/// <summary>读当前音频频谱的入口，最多写 64 个 0~1 的频段能量；没在放歌返回 false。</summary>
public delegate bool WallpaperSpectrumReader(Span<float> destination);

/// <summary>网页壁纸拿到的当前播放信息。字段少但够 WE 媒体接口用。</summary>
public sealed record WallpaperMediaState(
    bool Enabled,
    bool IsPlaying,
    string Title,
    string Artist,
    string Album,
    string AlbumArtist,
    double PositionSeconds,
    double DurationSeconds,
    byte[]? Artwork,
    string? WorkName = null,
    string? WorkKind = null,
    bool CanSeek = false,
    bool CanSeekBackward = false);

/// <summary>单行歌词时间轴数据，供网页壁纸构建整首滚动歌词。</summary>
public sealed record WallpaperLyricLine(
    double TimeSeconds,
    string Text,
    string? Translation,
    string? Romanization);

/// <summary>逐字歌词时间戳，供网页壁纸做卡拉 OK 逐字高亮。</summary>
public sealed record WallpaperLyricWord(
    double StartSeconds,
    double DurationSeconds,
    string Text);

/// <summary>推给网页壁纸的实时歌词快照；Lines 引用不变时宿主不会重复序列化发送。</summary>
public sealed record WallpaperLyricsState(
    bool HasLyrics,
    bool Playing,
    string Text,
    string Translation,
    string Romanization,
    double LineElapsed,
    double LineDuration,
    int ActiveIndex,
    IReadOnlyList<WallpaperLyricLine>? Lines,
    IReadOnlyList<WallpaperLyricWord>? Words = null,
    double PositionSeconds = 0);

/// <summary>网页壁纸发起的双向播控命令。</summary>
public sealed record WebPlaybackCommand(string Action, double Value = 0);

/// <summary>网页壁纸发起的系统文件选择请求（Accept 为 image / video / media）。</summary>
public sealed record WebPickFileRequest(int RequestId, string Accept);