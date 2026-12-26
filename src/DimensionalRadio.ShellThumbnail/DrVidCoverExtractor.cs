using System.Buffers.Binary;
using System.Security.Cryptography;

namespace DimensionalRadio.ShellThumbnail;

/// <summary>
/// 从 COM IStream 直接读取并解密 .drvid v3 内嵌封面字节。
/// 仅持有独立的公开预览密钥，不接触视频流私钥（DRADIO_DRVID_KEY），不解码视频体、不落盘、不解析 JSON。
/// </summary>
internal static unsafe class DrVidCoverExtractor
{
    private static readonly byte[] Magic = "DRVD"u8.ToArray();
    private const byte FormatVersionV3 = 0x03;
    private const int HeaderPrefixSizeV3 = 28; // magic(4) + ver(1) + flags(1) + chunkKiB(2) + plainLen(8) + noncePrefix(8) + metaLen(4)
    private const int TagSize = 16;
    private const int HeaderSizeV3 = HeaderPrefixSizeV3 + TagSize; // 44
    private const int NonceSize = 12;
    private const uint MetaNonceCounter = 0xFFFFFFFEu;
    private const uint MaxMetaSectionBytes = 24u * 1024 * 1024;

    private static readonly byte[] PreviewKey =
        SHA256.HashData("DimensionalRadio.DrVid.Preview.v3::AES-256-GCM::2026"u8);

    public static byte[]? ExtractCover(nint pStream)
    {
        if (pStream == 0) return null;

        try
        {
            Span<byte> prefix5 = stackalloc byte[5];
            if (!ReadExact(pStream, prefix5)) return null;
            if (!prefix5[..4].SequenceEqual(Magic) || prefix5[4] != FormatVersionV3)
                return null;

            Span<byte> header = stackalloc byte[HeaderSizeV3];
            prefix5.CopyTo(header);
            if (!ReadExact(pStream, header[5..])) return null;

            var chunkKiB = BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(6, 2));
            var plainLen = BinaryPrimitives.ReadInt64LittleEndian(header.Slice(8, 8));
            var metaLen = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(24, 4));
            if (chunkKiB is 0 or > 4096 || plainLen < 0 || metaLen < TagSize + 4 || metaLen > MaxMetaSectionBytes)
                return null;

            var cipherMeta = new byte[metaLen];
            if (!ReadExact(pStream, cipherMeta)) return null;

            Span<byte> nonce = stackalloc byte[NonceSize];
            header.Slice(16, 8).CopyTo(nonce[..8]);
            BinaryPrimitives.WriteUInt32LittleEndian(nonce[8..], MetaNonceCounter);

            using var aes = new AesGcm(PreviewKey, TagSize);
            var metaPlainLen = (int)metaLen - TagSize;
            var plainMeta = new byte[metaPlainLen];
            aes.Decrypt(
                nonce,
                cipherMeta.AsSpan(0, metaPlainLen),
                cipherMeta.AsSpan(metaPlainLen, TagSize),
                plainMeta,
                header[..HeaderPrefixSizeV3]);

            if (plainMeta.Length < 4) return null;
            var jsonLen = BinaryPrimitives.ReadInt32LittleEndian(plainMeta.AsSpan(0, 4));
            if (jsonLen < 0 || 4 + jsonLen >= plainMeta.Length) return null;

            var previewOffset = 4 + jsonLen;
            var candidate = plainMeta.AsSpan(previewOffset);
            if (!IsSupportedImageHeader(candidate)) return null;

            return candidate.ToArray();
        }
        catch
        {
            return null;
        }
    }

    private static bool IsSupportedImageHeader(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
            return true; // JPEG

        if (data.Length >= 8 &&
            data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47 &&
            data[4] == 0x0D && data[5] == 0x0A && data[6] == 0x1A && data[7] == 0x0A)
            return true; // PNG

        return false;
    }

    /// <summary>直接调用 COM ISequentialStream::Read (vtable 槽位 3)。</summary>
    private static bool ReadExact(nint pStream, Span<byte> destination)
    {
        var vtable = *(void***)pStream;
        var readFn = (delegate* unmanaged[Stdcall]<nint, void*, uint, uint*, int>)vtable[3];

        var total = 0;
        fixed (byte* basePtr = destination)
        {
            while (total < destination.Length)
            {
                uint read = 0;
                var remaining = (uint)(destination.Length - total);
                var hr = readFn(pStream, basePtr + total, remaining, &read);
                if (hr < 0 || read == 0) return false;
                total += (int)read;
            }
        }
        return true;
    }
}
