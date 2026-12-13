using DimensionalRadio.Core.Models;

namespace DimensionalRadio.Core.Media.Playback;

/// <summary>
/// 酷狗的进度和封面补充。
///
/// 进度、时长和封面都从播放引擎的同一份内存里读；读取器自己会找进程并附加，
/// 这里只负责在失败时退避，别每半秒去枚举一次进程列表。
/// </summary>
public sealed class KuGouPlaybackSupplement : IPlaybackSupplement, IDisposable
{
    private const string SourceMarker = "kugou";

    // 找不到酷狗进程才值得等；切歌瞬间读空只是过渡，别跟着罚站 20 秒。
    private static readonly TimeSpan AttachRetryDelay = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ReadRetryDelay = TimeSpan.FromMilliseconds(500);

    private KuGou? _reader;
    private KuGouMemoryCover? _coverReader;
    private int _emptyReads;
    private DateTimeOffset _retryAfter = DateTimeOffset.MinValue;
    private bool _disposed;

    public bool Matches(string sourceId) => sourceId.Contains(SourceMarker, StringComparison.OrdinalIgnoreCase);

    public TrackProgress? TryRead(PlaybackSnapshot smtc)
    {
        if (_disposed || DateTimeOffset.Now < _retryAfter) return null;

        try
        {
            _reader ??= KuGou.Attach();
            if (_reader is null)
            {
                Backoff(AttachRetryDelay);
                return null;
            }

            _coverReader ??= new KuGouMemoryCover(_reader.Memory);

            if (_reader.TryReadPlayback(out var info) && info is not null)
            {
                _emptyReads = 0;

                // 窗口标题解析出来的歌名要和 SMTC 对得上，否则多半是读到了别的窗口。
                if (!SameTitle(info.Title, smtc.Title)) return null;

                var coverUrl = _coverReader.TryGet(info.Title, info.Artist, out var coverPending);
                return new TrackProgress(info.Position, info.Duration, info.IsPlaying,
                    CoverUrl: coverUrl, CoverPending: coverPending);
            }

            // 连续读空多半是切歌那一下：丢掉旧读取器，半秒后重找，别把整首歌开头晾着。
            if (++_emptyReads >= 3)
            {
                Detach();
                _emptyReads = 0;
                Backoff(ReadRetryDelay);
            }

            return null;
        }
        catch (Exception exception)
        {
            RadioLog.Warn($"酷狗内存读取中断，改用 SMTC 进度：{exception.Message}");
            Detach();
            Backoff(ReadRetryDelay);
            return null;
        }
    }

    private static bool SameTitle(string memoryTitle, string smtcTitle)
    {
        if (string.IsNullOrWhiteSpace(memoryTitle) || string.IsNullOrWhiteSpace(smtcTitle)) return true;

        return string.Equals(SongTitleNormalizer.Key(memoryTitle), SongTitleNormalizer.Key(smtcTitle), StringComparison.Ordinal);
    }

    private void Backoff(TimeSpan delay) => _retryAfter = DateTimeOffset.Now + delay;

    private void Detach()
    {
        _reader?.Dispose();
        _reader = null;
        _coverReader = null;
    }

    public void Dispose()
    {
        _disposed = true;
        Detach();
    }
}
