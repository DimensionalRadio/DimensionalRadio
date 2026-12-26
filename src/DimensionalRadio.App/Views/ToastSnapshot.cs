using System.Windows.Media;
using DimensionalRadio.Core.Storage;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 通知的显示配置快照。设置页一改就重算一份，活着的窗口当场套用；
/// 有了它，ShowTrack 那十三个散参数就收成一个入参。
/// </summary>
public sealed record ToastOptionsSnapshot(
    bool Enabled,
    ToastDisplayMode DisplayMode,
    LyricSubLineMode SubLineMode,
    TrackToastClickAction ClickAction,
    double DurationSeconds,
    TrackToastHoverMode HoverMode,
    TrackToastSeekStyle SeekStyle,
    TrackToastPosition Position,
    bool AvoidTopConsole,
    bool AvoidBottomConsole)
{
    /// <summary>停留时长夹到能正常走完动画的范围。</summary>
    public double ClampedDurationSeconds => Math.Clamp(DurationSeconds, 1.5, 15.0);
}

/// <summary>
/// 此刻的曲目与播放器状态。通知窗只读这份，不自己猜。
/// 进度条数值仍然走实时的 <see cref="ViewModels.PlaybackProgress"/>，这里的秒数只用于面板展开那一瞬的首帧。
/// </summary>
public sealed record ToastMediaState(
    string Title,
    string Artist,
    string? BadgeText,
    byte[]? Artwork,
    Color Accent,
    bool IsPlaying,
    double PositionSeconds,
    double DurationSeconds,
    bool CanSeek,
    bool CanSeekBackward,
    string SourceId,
    ImageSource? PlayerLogo);
