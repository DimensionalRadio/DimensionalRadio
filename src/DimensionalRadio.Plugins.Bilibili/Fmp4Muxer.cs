using System.Buffers.Binary;
using System.Text;

namespace DimensionalRadio.Plugins.Bilibili;

/// <summary>
/// 纯 C# 无损 DASH fMP4（video.m4s + audio.m4s）混流器：
/// 直接合并两个 fMP4 的 moov（分别分配 track_ID=1/2），并交错重排 moof/mdat 分片与 sequence_number，
/// 无需外挂 ffmpeg 即可产出带音轨的标准 mp4。
/// </summary>
internal static class Fmp4Muxer
{
    private readonly record struct BoxSpan(string Type, long Offset, long Size, int HeaderSize);

    public static bool TryMux(string videoPath, string audioPath, string outputPath)
    {
        try
        {
            if (!File.Exists(videoPath) || !File.Exists(audioPath)) return false;

            using var vfs = File.OpenRead(videoPath);
            using var afs = File.OpenRead(audioPath);

            var vBoxes = ReadBoxes(vfs, 0, vfs.Length);
            var aBoxes = ReadBoxes(afs, 0, afs.Length);

            var vFtyp = vBoxes.FirstOrDefault(b => b.Type == "ftyp");
            var vMoov = vBoxes.FirstOrDefault(b => b.Type == "moov");
            var aMoov = aBoxes.FirstOrDefault(b => b.Type == "moov");
            if (vMoov.Size == 0 || aMoov.Size == 0) return false;

            var vFrags = CollectFragments(vBoxes);
            var aFrags = CollectFragments(aBoxes);
            if (vFrags.Count == 0 || aFrags.Count == 0) return false;

            var mergedMoov = BuildMergedMoov(
                ReadBytes(vfs, vMoov.Offset + vMoov.HeaderSize, (int)(vMoov.Size - vMoov.HeaderSize)),
                ReadBytes(afs, aMoov.Offset + aMoov.HeaderSize, (int)(aMoov.Size - aMoov.HeaderSize)));
            if (mergedMoov is null) return false;

            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
            using var outFs = File.Create(outputPath);

            if (vFtyp.Size > 0) CopySpan(vfs, vFtyp.Offset, vFtyp.Size, outFs);
            WriteBox(outFs, "moov", mergedMoov);

            uint seq = 1;
            var maxCount = Math.Max(vFrags.Count, aFrags.Count);
            for (var i = 0; i < maxCount; i++)
            {
                if (i < vFrags.Count)
                    WriteFragment(vfs, vFrags[i].Moof, vFrags[i].Mdat, outFs, seq++, trackIdOverride: null);
                if (i < aFrags.Count)
                    WriteFragment(afs, aFrags[i].Moof, aFrags[i].Mdat, outFs, seq++, trackIdOverride: 2);
            }

            return true;
        }
        catch
        {
            try { if (File.Exists(outputPath)) File.Delete(outputPath); } catch { }
            return false;
        }
    }

    private static List<(BoxSpan Moof, BoxSpan Mdat)> CollectFragments(List<BoxSpan> boxes)
    {
        var list = new List<(BoxSpan, BoxSpan)>();
        for (var i = 0; i + 1 < boxes.Count; i++)
        {
            if (boxes[i].Type == "moof" && boxes[i + 1].Type == "mdat")
            {
                list.Add((boxes[i], boxes[i + 1]));
                i++;
            }
        }
        return list;
    }

    private static byte[]? BuildMergedMoov(byte[] vPayload, byte[] aPayload)
    {
        var vChildren = ParseBufferBoxes(vPayload);
        var aChildren = ParseBufferBoxes(aPayload);

        var vMvhd = vChildren.FirstOrDefault(c => c.Type == "mvhd");
        var vTrak = vChildren.FirstOrDefault(c => c.Type == "trak");
        var aTrak = aChildren.FirstOrDefault(c => c.Type == "trak");
        if (vMvhd.Size == 0 || vTrak.Size == 0 || aTrak.Size == 0) return null;

        // 1. 更新 mvhd.next_track_ID 为 3
        var mvhdBytes = vPayload.AsSpan((int)vMvhd.Offset, (int)vMvhd.Size).ToArray();
        var mvhdBody = mvhdBytes.AsSpan(vMvhd.HeaderSize);
        if (mvhdBody.Length >= 100)
        {
            var version = mvhdBody[0];
            var nextIdOffset = version == 1 ? 108 : 96;
            if (mvhdBody.Length >= nextIdOffset + 4)
                BinaryPrimitives.WriteUInt32BigEndian(mvhdBody.Slice(nextIdOffset, 4), 3);
        }

        // 2. 视频 trak 保持 track_ID = 1，音频 trak 改为 track_ID = 2
        var vTrakBytes = vPayload.AsSpan((int)vTrak.Offset, (int)vTrak.Size).ToArray();
        var aTrakBytes = aPayload.AsSpan((int)aTrak.Offset, (int)aTrak.Size).ToArray();
        if (!PatchTrakId(aTrakBytes, 2)) return null;

        // 3. 合并 mvex（保留视频 trex 并附加 track_ID=2 的音频 trex）
        var vMvex = vChildren.FirstOrDefault(c => c.Type == "mvex");
        var aMvex = aChildren.FirstOrDefault(c => c.Type == "mvex");
        var mvexBytes = BuildMergedMvex(
            vMvex.Size > 0 ? vPayload.AsSpan((int)vMvex.Offset + vMvex.HeaderSize, (int)(vMvex.Size - vMvex.HeaderSize)) : ReadOnlySpan<byte>.Empty,
            aMvex.Size > 0 ? aPayload.AsSpan((int)aMvex.Offset + aMvex.HeaderSize, (int)(aMvex.Size - aMvex.HeaderSize)) : ReadOnlySpan<byte>.Empty);

        using var ms = new MemoryStream(vPayload.Length + aPayload.Length);
        ms.Write(mvhdBytes);
        ms.Write(vTrakBytes);
        ms.Write(aTrakBytes);
        ms.Write(mvexBytes);
        return ms.ToArray();
    }

    private static bool PatchTrakId(byte[] trakBox, uint newTrackId)
    {
        var header = GetHeaderSize(trakBox);
        var children = ParseBufferBoxes(trakBox.AsSpan(header));
        foreach (var child in children)
        {
            if (child.Type != "tkhd") continue;
            var body = trakBox.AsSpan(header + (int)child.Offset + child.HeaderSize, (int)child.Size - child.HeaderSize);
            if (body.Length < 24) return false;
            var version = body[0];
            var idOffset = version == 1 ? 20 : 12;
            if (body.Length < idOffset + 4) return false;
            BinaryPrimitives.WriteUInt32BigEndian(body.Slice(idOffset, 4), newTrackId);
            return true;
        }
        return false;
    }

    private static byte[] BuildMergedMvex(ReadOnlySpan<byte> vMvexBody, ReadOnlySpan<byte> aMvexBody)
    {
        using var inner = new MemoryStream();
        if (!vMvexBody.IsEmpty)
        {
            foreach (var box in ParseBufferBoxes(vMvexBody))
            {
                if (box.Type is "trex" or "mehd")
                    inner.Write(vMvexBody.Slice((int)box.Offset, (int)box.Size));
            }
        }
        else
        {
            inner.Write(CreateDefaultTrex(1));
        }

        byte[]? aTrexBytes = null;
        if (!aMvexBody.IsEmpty)
        {
            foreach (var box in ParseBufferBoxes(aMvexBody))
            {
                if (box.Type != "trex") continue;
                aTrexBytes = aMvexBody.Slice((int)box.Offset, (int)box.Size).ToArray();
                var body = aTrexBytes.AsSpan(box.HeaderSize);
                if (body.Length >= 8)
                    BinaryPrimitives.WriteUInt32BigEndian(body.Slice(4, 4), 2);
                break;
            }
        }
        inner.Write(aTrexBytes ?? CreateDefaultTrex(2));

        var payload = inner.ToArray();
        var result = new byte[8 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(0, 4), (uint)result.Length);
        Encoding.ASCII.GetBytes("mvex", result.AsSpan(4, 4));
        payload.CopyTo(result.AsSpan(8));
        return result;
    }

    private static byte[] CreateDefaultTrex(uint trackId)
    {
        var trex = new byte[32];
        BinaryPrimitives.WriteUInt32BigEndian(trex.AsSpan(0, 4), 32);
        Encoding.ASCII.GetBytes("trex", trex.AsSpan(4, 4));
        BinaryPrimitives.WriteUInt32BigEndian(trex.AsSpan(12, 4), trackId);
        BinaryPrimitives.WriteUInt32BigEndian(trex.AsSpan(16, 4), 1); // default_sample_description_index
        return trex;
    }

    private static void WriteFragment(Stream source, BoxSpan moof, BoxSpan mdat, Stream dest, uint sequenceNumber, uint? trackIdOverride)
    {
        var moofBytes = ReadBytes(source, moof.Offset, (int)moof.Size);
        var header = GetHeaderSize(moofBytes);
        var children = ParseBufferBoxes(moofBytes.AsSpan(header));

        foreach (var child in children)
        {
            var body = moofBytes.AsSpan(header + (int)child.Offset + child.HeaderSize, (int)child.Size - child.HeaderSize);
            if (child.Type == "mfhd" && body.Length >= 8)
            {
                BinaryPrimitives.WriteUInt32BigEndian(body.Slice(4, 4), sequenceNumber);
            }
            else if (child.Type == "traf" && trackIdOverride is { } tid)
            {
                foreach (var tc in ParseBufferBoxes(body))
                {
                    if (tc.Type != "tfhd") continue;
                    var tfhdBody = body.Slice((int)tc.Offset + tc.HeaderSize, (int)tc.Size - tc.HeaderSize);
                    if (tfhdBody.Length >= 8)
                        BinaryPrimitives.WriteUInt32BigEndian(tfhdBody.Slice(4, 4), tid);
                }
            }
        }

        dest.Write(moofBytes);
        CopySpan(source, mdat.Offset, mdat.Size, dest);
    }

    private static int GetHeaderSize(ReadOnlySpan<byte> box)
    {
        var size32 = BinaryPrimitives.ReadUInt32BigEndian(box.Slice(0, 4));
        return size32 == 1 ? 16 : 8;
    }

    private static List<BoxSpan> ParseBufferBoxes(ReadOnlySpan<byte> data)
    {
        var list = new List<BoxSpan>();
        var pos = 0;
        while (pos + 8 <= data.Length)
        {
            var size32 = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4));
            var type = Encoding.ASCII.GetString(data.Slice(pos + 4, 4));
            var headerSize = 8;
            long size = size32;
            if (size32 == 1)
            {
                if (pos + 16 > data.Length) break;
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(data.Slice(pos + 8, 8));
                headerSize = 16;
            }
            else if (size32 == 0)
            {
                size = data.Length - pos;
            }

            if (size < headerSize || pos + size > data.Length) break;
            list.Add(new BoxSpan(type, pos, size, headerSize));
            pos += (int)size;
        }
        return list;
    }

    private static List<BoxSpan> ReadBoxes(Stream stream, long start, long end)
    {
        var list = new List<BoxSpan>();
        var headerBuf = new byte[16];
        var pos = start;

        while (pos + 8 <= end)
        {
            stream.Position = pos;
            if (stream.Read(headerBuf, 0, 8) < 8) break;

            var size32 = BinaryPrimitives.ReadUInt32BigEndian(headerBuf.AsSpan(0, 4));
            var type = Encoding.ASCII.GetString(headerBuf, 4, 4);
            var headerSize = 8;
            long size = size32;

            if (size32 == 1)
            {
                if (pos + 16 > end || stream.Read(headerBuf, 8, 8) < 8) break;
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(headerBuf.AsSpan(8, 8));
                headerSize = 16;
            }
            else if (size32 == 0)
            {
                size = end - pos;
            }

            if (size < headerSize || pos + size > end) break;
            list.Add(new BoxSpan(type, pos, size, headerSize));
            pos += size;
        }
        return list;
    }

    private static byte[] ReadBytes(Stream stream, long offset, int count)
    {
        var buffer = new byte[count];
        stream.Position = offset;
        stream.ReadExactly(buffer);
        return buffer;
    }

    private static void CopySpan(Stream source, long offset, long count, Stream dest)
    {
        source.Position = offset;
        var buffer = new byte[81920];
        var remaining = count;
        while (remaining > 0)
        {
            var read = source.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
            if (read <= 0) break;
            dest.Write(buffer, 0, read);
            remaining -= read;
        }
    }

    private static void WriteBox(Stream dest, string type, byte[] payload)
    {
        Span<byte> header = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(header[..4], (uint)(8 + payload.Length));
        Encoding.ASCII.GetBytes(type, header[4..8]);
        dest.Write(header);
        dest.Write(payload);
    }
}
