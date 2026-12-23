namespace DimensionalRadio.Core.Wallpaper;

/// <summary>
/// 宿主 ↔ 网页壁纸消息通道的大小边界。超限统一显式报 bridgeError，
/// 不能静默丢——页面要知道自己为什么没收到响应。
/// </summary>
public static class WebBridgeLimits
{
    public const int MaxHostMessageChars = 8 * 1024 * 1024;
    public const int MaxPageMessageChars = 8 * 1024 * 1024;
    public const int MaxPropertyCount = 64;
    public const int MaxPropertyValueChars = 4096;
    public const int MaxLedImageChars = 400000;
    public const int MaxCueArgsChars = 600000;

    /// <summary>每块屏每秒最多收多少条页面消息。频谱、歌词这类订阅一秒钟也就几条，正常壁纸远用不到。</summary>
    public const int MaxPageMessagesPerSecond = 120;

    /// <summary>每块屏每秒最多收多少字符的页面消息，挡住「条数不多但每条都很大」的刷法。</summary>
    public const int MaxPageCharsPerSecond = 32 * 1024 * 1024;

    /// <summary>randomFile 每块屏每秒最多调几次。幻灯片式壁纸几秒换一张，够用。</summary>
    public const int MaxRandomFileCallsPerSecond = 4;

    /// <summary>一次加载里 randomFile 最多往素材目录复制多少个新文件，防止把整个文件夹搬进来占满磁盘。</summary>
    public const int MaxRandomFileImportsPerLoad = 300;

    public static bool IsHostMessageAllowed(int length) => length >= 0 && length <= MaxHostMessageChars;
    public static bool IsPageMessageAllowed(int length) => length >= 0 && length <= MaxPageMessageChars;
}

/// <summary>一秒一个窗口的计数器：窗口过了就清零，超过上限就拒绝。</summary>
internal sealed class WebRateWindow(int maxCount, long maxAmount = long.MaxValue)
{
    private long _windowStart = Environment.TickCount64;
    private int _count;
    private long _amount;

    public bool TryTake(long amount = 1)
    {
        var now = Environment.TickCount64;
        if (now - _windowStart >= 1000)
        {
            _windowStart = now;
            _count = 0;
            _amount = 0;
        }

        if (_count + 1 > maxCount || _amount + amount > maxAmount) return false;
        _count++;
        _amount += amount;
        return true;
    }

    public void Reset()
    {
        _windowStart = Environment.TickCount64;
        _count = 0;
        _amount = 0;
    }
}