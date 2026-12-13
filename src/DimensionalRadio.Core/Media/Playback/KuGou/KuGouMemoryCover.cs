using System.Runtime.InteropServices;
using System.Text;

namespace DimensionalRadio.Core.Media.Playback;

/// <summary>
/// 从酷狗播放引擎内存里取当前曲目的专辑封面。
///
/// 引擎进程里的歌曲详情带着 union_cover，值可能是 imge.kugou.com/stdmusic/{size}/...；
/// 找到当前歌名附近的那条，换成 4096 就是原图。
/// </summary>
internal sealed class KuGouMemoryCover
{
    private const int ChunkBytes = 2 * 1024 * 1024;
    private const int OverlapBytes = 64 * 1024;
    private const int WindowBytes = 4096;
    private const long MaxScanBytes = 768L * 1024 * 1024;
    private static readonly TimeSpan MaxScanTime = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(3);

    private readonly ProcessMemory _memory;
    private readonly object _gate = new();
    private string _key = string.Empty;
    private string? _cover;
    private bool _scanning;
    private DateTimeOffset _retryAfter = DateTimeOffset.MinValue;

    internal KuGouMemoryCover(ProcessMemory memory) => _memory = memory;

    /// <summary>当前曲目没缓存就起一次后台扫描，扫到之前返回 null；pending 表示还在扫。</summary>
    internal string? TryGet(string title, string artist, out bool pending)
    {
        pending = false;
        if (string.IsNullOrWhiteSpace(title)) return null;

        var key = $"{title.Trim()}\u0001{artist.Trim()}";
        lock (_gate)
        {
            if (!string.Equals(_key, key, StringComparison.Ordinal))
            {
                _key = key;
                _cover = null;
                _scanning = false;
                _retryAfter = DateTimeOffset.MinValue;
            }

            if (_cover is not null) return _cover;

            if (!_scanning && DateTimeOffset.UtcNow >= _retryAfter)
            {
                _scanning = true;
                _ = Task.Run(() => Scan(key, title, artist));
            }

            pending = _scanning;
            return null;
        }
    }

    private void Scan(string key, string title, string artist)
    {
        string? cover = null;
        try
        {
            cover = FindCover(title, artist);
            RadioLog.Info(cover is null
                ? $"酷狗内存封面未命中：{title} / {artist}"
                : $"酷狗内存封面命中：{title} / {artist} -> {cover}");
        }
        catch (Exception exception)
        {
            RadioLog.Info($"酷狗内存封面读取失败：{exception.Message}");
        }
        finally
        {
            lock (_gate)
            {
                if (string.Equals(_key, key, StringComparison.Ordinal))
                {
                    if (cover is not null) _cover = cover;
                    else _retryAfter = DateTimeOffset.UtcNow + RetryDelay;
                }

                _scanning = false;
            }
        }
    }

    private string? FindCover(string title, string artist)
    {
        var titleBytes = Encoding.UTF8.GetBytes(title.Trim());
        if (titleBytes.Length < 4) return null;
        var artistBytes = Encoding.UTF8.GetBytes(artist.Trim());

        var address = nint.Zero;
        long scanned = 0;
        byte[]? carry = null;
        var started = DateTime.UtcNow;

        while (scanned < MaxScanBytes && DateTime.UtcNow - started < MaxScanTime)
        {
            if (VirtualQueryEx(_memory.Handle, address, out var region,
                    (nuint)Marshal.SizeOf<MemoryBasicInformation>()) == 0)
            {
                break;
            }

            var regionBase = region.BaseAddress;
            var regionSize = (long)region.RegionSize;
            if (regionSize <= 0) break;
            var regionEnd = regionBase + (nint)regionSize;
            if (regionEnd <= address) break;

            if (region.State == 0x1000 && region.Type == 0x20000 && IsReadable(region.Protect) &&
                (region.Protect & 0x100) == 0)
            {
                var position = regionBase;
                while (position < regionEnd && scanned < MaxScanBytes &&
                       DateTime.UtcNow - started < MaxScanTime)
                {
                    var remaining = regionEnd - position;
                    var size = (int)Math.Min(ChunkBytes, (long)remaining);
                    if (_memory.TryReadBytes(position, size, out var chunk))
                    {
                        var combined = carry is { Length: > 0 } ? new byte[carry.Length + chunk.Length] : chunk;
                        if (carry is { Length: > 0 })
                        {
                            Buffer.BlockCopy(carry, 0, combined, 0, carry.Length);
                            Buffer.BlockCopy(chunk, 0, combined, carry.Length, chunk.Length);
                        }

                        var cover = FindCoverNearTitle(combined, titleBytes, artistBytes);
                        if (cover is not null) return cover;

                        var keep = Math.Min(OverlapBytes, combined.Length);
                        carry = combined[^keep..];
                    }

                    position += size;
                    scanned += size;
                }
            }

            address = regionEnd;
            carry = null;
        }

        return null;
    }

    private static string? FindCoverNearTitle(ReadOnlySpan<byte> data, ReadOnlySpan<byte> title,
        ReadOnlySpan<byte> artist)
    {
        string? best = null;
        var bestDistance = int.MaxValue;
        var search = 0;

        while (search < data.Length)
        {
            var at = data[search..].IndexOf(title);
            if (at < 0) return best;
            at += search;
            search = at + 1;

            var start = Math.Max(0, at - WindowBytes);
            var end = Math.Min(data.Length, at + title.Length + WindowBytes);
            var window = data[start..end];

            // 同一屏里可能同时缓存着播放列表和别的歌，歌手对不上的一律不算当前曲目。
            if (artist.Length > 0 && window.IndexOf(artist) < 0) continue;

            foreach (var candidate in FindCoverFields(window))
            {
                var distance = Math.Abs(at - (start + candidate.Offset));
                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    best = candidate.Url;
                }
            }
        }

        return best;
    }

    private static List<CoverCandidate> FindCoverFields(ReadOnlySpan<byte> window)
    {
        var result = new List<CoverCandidate>();

        // 只认歌曲详情里的字段，散落在播放列表里的裸 URL 不参与，避免串到相邻歌曲的封面。
        AddField(window, UnionCoverMarker, result);
        AddField(window, ImageMarker, result);
        return result;
    }

    private static void AddField(ReadOnlySpan<byte> window, ReadOnlySpan<byte> marker,
        List<CoverCandidate> result)
    {
        var search = 0;
        while (search < window.Length)
        {
            var at = window[search..].IndexOf(marker);
            if (at < 0) return;
            at += search;

            if (TryReadJsonString(window, at + marker.Length, out var url, out var offset))
            {
                result.Add(new CoverCandidate(url, offset));
            }

            search = at + 1;
        }
    }

    private static bool TryReadJsonString(ReadOnlySpan<byte> data, int index, out string value,
        out int offset)
    {
        value = string.Empty;
        offset = 0;

        while (index < data.Length && data[index] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
        {
            index++;
        }

        if (index >= data.Length || data[index] != (byte)':') return false;
        index++;
        while (index < data.Length && data[index] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
        {
            index++;
        }

        if (index >= data.Length || data[index] != (byte)'"') return false;
        index++;

        var start = index;
        var escaped = false;
        while (index < data.Length)
        {
            var current = data[index];
            if (escaped)
            {
                escaped = false;
            }
            else if (current == (byte)'\\')
            {
                escaped = true;
            }
            else if (current == (byte)'"')
            {
                break;
            }

            index++;
        }

        if (index >= data.Length) return false;

        var raw = Encoding.UTF8.GetString(data[start..index])
            .Replace("\\/", "/", StringComparison.Ordinal)
            .Replace("\\\"", "\"", StringComparison.Ordinal);
        var normalized = KuGouCover.Normalize(raw);
        if (normalized is null) return false;

        value = normalized;
        offset = start;
        return true;
    }

    private static readonly byte[] UnionCoverMarker = "\"union_cover\""u8.ToArray();
    private static readonly byte[] ImageMarker = "\"image\""u8.ToArray();

    private readonly record struct CoverCandidate(string Url, int Offset);

    private static bool IsReadable(uint protect)
    {
        var value = protect & 0xFF;
        return value is 0x02 or 0x04 or 0x08 or 0x20 or 0x40 or 0x80;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
    {
        public nint BaseAddress;
        public nint AllocationBase;
        public uint AllocationProtect;
        public ushort PartitionId;
        public nuint RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nuint VirtualQueryEx(
        nint process, nint address, out MemoryBasicInformation information, nuint length);
}
