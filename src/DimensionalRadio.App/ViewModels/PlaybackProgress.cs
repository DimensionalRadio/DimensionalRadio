using CommunityToolkit.Mvvm.ComponentModel;
using DimensionalRadio.Core.Models;

namespace DimensionalRadio.App.ViewModels;

/// <summary>
/// 界面上的播放进度。一个播放器只有一个进度，所以整个程序共用一份，底部条和正在播放页绑的是同一个对象。
/// </summary>
public sealed partial class PlaybackProgress : ObservableObject
{
    [ObservableProperty] private double _fraction;
    [ObservableProperty] private string _positionText = "0:00";
    [ObservableProperty] private string _durationText = "0:00";
    [ObservableProperty] private string _remainingText = "0:00";
    [ObservableProperty] private bool _isVisible;

    /// <summary>秒数原值，给需要算跳转目标的界面用（比如通知面板拖进度条）。</summary>
    [ObservableProperty] private double _positionSeconds;
    [ObservableProperty] private double _durationSeconds;

    /// <summary>播放器报的跳转能力：能不能跳、能不能往回跳（部分播放器只能往前）。</summary>
    [ObservableProperty] private bool _canSeek;
    [ObservableProperty] private bool _canSeekBackward;

    /// <summary>按当前时刻重算一次。播放器没报时长就整个隐藏，不显示一个永远满格的假进度。</summary>
    public void Update(PlaybackSnapshot playback, DateTimeOffset now)
    {
        if (!playback.HasSession || playback.DurationSeconds <= 0)
        {
            Clear();
            return;
        }

        // 只算一次：Fraction 内部也是拿这个位置去除时长，重复调用等于白算一遍。
        var position = PlaybackClock.EstimatePosition(playback, now);

        PositionSeconds = position;
        DurationSeconds = playback.DurationSeconds;
        Fraction = playback.DurationSeconds > 0 ? position / playback.DurationSeconds : 0;
        PositionText = Format(position);
        DurationText = Format(playback.DurationSeconds);
        RemainingText = Format(Math.Max(0, playback.DurationSeconds - position));
        CanSeek = playback.CanSeek;
        CanSeekBackward = playback.CanSeekBackward;
        IsVisible = true;
    }

    public void Clear()
    {
        Fraction = 0;
        PositionSeconds = 0;
        DurationSeconds = 0;
        PositionText = "0:00";
        DurationText = "0:00";
        RemainingText = "0:00";
        CanSeek = false;
        CanSeekBackward = false;
        IsVisible = false;
    }

    private static string Format(double seconds)
    {
        var time = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return time.TotalHours >= 1 ? time.ToString(@"h\:mm\:ss") : time.ToString(@"m\:ss");
    }
}
