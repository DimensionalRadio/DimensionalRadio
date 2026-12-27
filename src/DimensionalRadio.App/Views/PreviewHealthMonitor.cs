using DimensionalRadio.Core.Wallpaper;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 预览健康度监测（所有 libmpv 预览窗口共用）：
/// 识别网络缓冲卡顿、拉流持续低于 100 KB/s 以及持续丢帧，带防抖避免闪烁。
/// </summary>
internal sealed class PreviewHealthMonitor(bool isNetworkStream)
{
    private const double SlowSpeedThresholdBytes = 100 * 1024;
    private const int SlowSpeedTriggerTicks = 8; // 200ms * 8 = 1.6s
    private const long DropDeltaThresholdPerSec = 6;
    private const long HoldDurationMs = 2500;

    private bool _isNetworkStream = isNetworkStream;
    private int _slowSpeedTicks;
    private long _lastDropCount;
    private long _dropSampleTick;
    private long _ignoreDropUntilTick;
    private long _healthHoldUntilTick;
    private string? _activeMessage;

    public void Reset(bool? isNetworkStream = null)
    {
        if (isNetworkStream is { } flag) _isNetworkStream = flag;
        _slowSpeedTicks = 0;
        _lastDropCount = 0;
        _dropSampleTick = 0;
        _ignoreDropUntilTick = Environment.TickCount64 + 1500;
        _healthHoldUntilTick = 0;
        _activeMessage = null;
    }

    public void NotifySeek()
    {
        _ignoreDropUntilTick = Environment.TickCount64 + 2000;
    }

    public string? Sample(MpvPreviewPlayer player)
    {
        var now = Environment.TickCount64;
        string? message = null;

        if (_isNetworkStream && player.Buffering)
        {
            var speed = player.CacheSpeedBytesPerSec;
            message = speed is > 0
                ? $"网络缓冲中（{FormatSpeed(speed.Value)}）· 建议下载后预览"
                : "网络缓冲中 · 建议下载后预览";
            _slowSpeedTicks = 0;
        }
        else
        {
            if (_isNetworkStream && !player.IsPaused && !player.CacheIdle)
            {
                var speed = player.CacheSpeedBytesPerSec;
                if (speed is > 0 and < SlowSpeedThresholdBytes)
                {
                    _slowSpeedTicks++;
                    if (_slowSpeedTicks >= SlowSpeedTriggerTicks)
                        message = $"网速较慢（{FormatSpeed(speed.Value)}）· 建议下载后预览";
                }
                else
                {
                    _slowSpeedTicks = 0;
                }
            }
            else
            {
                _slowSpeedTicks = 0;
            }

            if (now - _dropSampleTick >= 1000)
            {
                var drops = player.DroppedFrames;
                if (_dropSampleTick > 0 && now >= _ignoreDropUntilTick)
                {
                    var delta = drops - _lastDropCount;
                    if (delta >= DropDeltaThresholdPerSec)
                    {
                        message = _isNetworkStream
                            ? $"画面丢帧（+{delta}）· 建议下载后预览"
                            : $"画面丢帧（+{delta}）";
                    }
                }

                _lastDropCount = drops;
                _dropSampleTick = now;
            }
        }

        if (message is not null)
        {
            _activeMessage = message;
            _healthHoldUntilTick = now + HoldDurationMs;
            return _activeMessage;
        }

        if (_activeMessage is not null && now < _healthHoldUntilTick)
            return _activeMessage;

        _activeMessage = null;
        return null;
    }

    private static string FormatSpeed(double bytesPerSec) =>
        bytesPerSec >= 1024 * 1024
            ? $"{bytesPerSec / (1024 * 1024):0.0} MB/s"
            : $"{Math.Max(1, bytesPerSec / 1024):0} KB/s";
}
