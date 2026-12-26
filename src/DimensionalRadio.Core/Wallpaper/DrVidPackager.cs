using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DimensionalRadio.Core.Storage;

namespace DimensionalRadio.Core.Wallpaper;

/// <summary>.drvid 视频壁纸包内嵌元信息与封面预览。</summary>
public sealed record DrVidPackageInfo(
    string Title,
    string Author,
    string Version,
    int Width,
    int Height,
    double Fps,
    double DurationSeconds,
    bool AiGenerated,
    byte[]? PreviewBytes = null);

/// <summary>
/// 次元电台专属全加密视频壁纸格式（.drvid）客户端只读解析器：
/// - v1：40 字节认证头 + 256 KiB 分块 AES-256-GCM 视频流；
/// - v2：44 字节认证头 + 加密元数据段 + 256 KiB 分块 AES-256-GCM 视频流；
/// - v3：44 字节认证头 + 独立预览密钥加密的元数据段（封面预览与视频流密钥隔离，AAD 绑定头部）+ 256 KiB 分块视频流。
/// 支持 O(1) 随机 Seek 与 libmpv 流式零落盘播放，全程兼容 v1/v2/v3 只读解码。
/// </summary>
public static class DrVidPackager
{
    public const string FileExtension = ".drvid";

    private static readonly byte[] Magic = "DRVD"u8.ToArray();
    private const byte FormatVersionV1 = 0x01;
    private const byte FormatVersionV2 = 0x02;
    private const byte FormatVersionV3 = 0x03;
    // 封面预览与视频流密钥隔离：资源管理器缩略图扩展仅持有该公开预览密钥，不接触 DRADIO_DRVID_KEY。
    private static readonly byte[] PreviewKey =
        SHA256.HashData("DimensionalRadio.DrVid.Preview.v3::AES-256-GCM::2026"u8);
    private const ushort DefaultChunkSizeKiB = 256;
    private const int HeaderPrefixSizeV1 = 24; // magic(4) + ver(1) + flags(1) + chunkKiB(2) + plainLen(8) + noncePrefix(8)
    private const int HeaderPrefixSizeV2 = 28; // + encryptedMetaLen(4)
    private const int TagSize = 16;
    private const int HeaderSizeV1 = HeaderPrefixSizeV1 + TagSize; // 40
    private const int HeaderSizeV2 = HeaderPrefixSizeV2 + TagSize; // 44
    private const int NonceSize = 12; // prefix(8) + counter(4)
    private const uint HeaderNonceCounter = 0xFFFFFFFFu;
    private const uint MetaNonceCounter = 0xFFFFFFFEu;
    private const uint MaxMetaSectionBytes = 24u * 1024 * 1024;
    private static readonly JsonSerializerOptions MetaJsonOptions = new(JsonSerializerDefaults.Web);

    private sealed class DrVidMetaJson
    {
        public string Title { get; set; } = string.Empty;
        public string Author { get; set; } = string.Empty;
        public string Version { get; set; } = string.Empty;
        public int Width { get; set; }
        public int Height { get; set; }
        public double Fps { get; set; }
        public double DurationSeconds { get; set; }
        public bool AiGenerated { get; set; }
    }

    public static bool IsDrVidFile(string? path) =>
        !string.IsNullOrWhiteSpace(path) &&
        path.EndsWith(FileExtension, StringComparison.OrdinalIgnoreCase);

    /// <summary>判断文件是否为有效的 .drvid 容器头（兼容 v1/v2/v3，仅读前 5 字节）。</summary>
    public static bool IsDrVid(string? path)
    {
        if (!IsDrVidFile(path) || !File.Exists(path)) return false;
        try
        {
            Span<byte> prefix = stackalloc byte[5];
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return stream.Read(prefix) == 5 &&
                   prefix[..4].SequenceEqual(Magic) &&
                   prefix[4] is FormatVersionV1 or FormatVersionV2 or FormatVersionV3;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>仅读取头部与加密元数据段，不解码视频体（v1 返回基于文件名的基础信息）。</summary>
    public static DrVidPackageInfo Peek(string drvidPath)
    {
        if (string.IsNullOrWhiteSpace(drvidPath) || !File.Exists(drvidPath))
            throw new FileNotFoundException("找不到 .drvid 文件", drvidPath);

        var fallbackTitle = Path.GetFileNameWithoutExtension(drvidPath);
        var key = MediaCryptoKeys.GetDrVidKey();
        using var stream = new FileStream(drvidPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var aes = new AesGcm(key, TagSize);

        var (version, _, _, noncePrefix, encryptedMetaLen, headerPrefix) = ReadAndVerifyHeader(stream, aes);
        if (version == FormatVersionV1 || encryptedMetaLen == 0)
            return new DrVidPackageInfo(fallbackTitle, string.Empty, string.Empty, 0, 0, 0, 0, false, null);

        var cipherMeta = new byte[encryptedMetaLen];
        if (ReadExact(stream, cipherMeta) != encryptedMetaLen)
            throw new InvalidDataException(".drvid 元数据段不完整");

        var nonce = new byte[NonceSize];
        noncePrefix.CopyTo(nonce.AsSpan(0, 8));
        BinaryPrimitives.WriteUInt32LittleEndian(nonce.AsSpan(8, 4), MetaNonceCounter);

        var plainLen = encryptedMetaLen - TagSize;
        var plainMeta = new byte[plainLen];
        if (version == FormatVersionV3)
        {
            using var previewAes = new AesGcm(PreviewKey, TagSize);
            previewAes.Decrypt(nonce, cipherMeta.AsSpan(0, plainLen), cipherMeta.AsSpan(plainLen, TagSize), plainMeta, headerPrefix);
        }
        else
        {
            aes.Decrypt(nonce, cipherMeta.AsSpan(0, plainLen), cipherMeta.AsSpan(plainLen, TagSize), plainMeta);
        }

        if (plainMeta.Length < 4)
            throw new InvalidDataException(".drvid 元数据格式无效");

        var jsonLen = BinaryPrimitives.ReadInt32LittleEndian(plainMeta.AsSpan(0, 4));
        if (jsonLen < 0 || 4 + jsonLen > plainMeta.Length)
            throw new InvalidDataException(".drvid 元数据长度异常");

        var meta = JsonSerializer.Deserialize<DrVidMetaJson>(plainMeta.AsSpan(4, jsonLen), MetaJsonOptions) ?? new DrVidMetaJson();
        byte[]? preview = null;
        var previewOffset = 4 + jsonLen;
        if (previewOffset < plainMeta.Length)
        {
            var candidate = plainMeta[previewOffset..];
            if (DrPackageCrypto.IsSafeImageHeader(candidate, ".jpg"))
                preview = candidate;
        }

        return new DrVidPackageInfo(
            string.IsNullOrWhiteSpace(meta.Title) ? fallbackTitle : meta.Title.Trim(),
            meta.Author?.Trim() ?? string.Empty,
            meta.Version?.Trim() ?? string.Empty,
            meta.Width,
            meta.Height,
            meta.Fps,
            meta.DurationSeconds,
            meta.AiGenerated,
            preview);
    }

    private static (byte Version, int ChunkSize, long PlainLength, byte[] NoncePrefix, int EncryptedMetaLen, byte[] HeaderPrefix) ReadAndVerifyHeader(
        FileStream stream,
        AesGcm aes)
    {
        Span<byte> prefix5 = stackalloc byte[5];
        if (ReadExact(stream, prefix5) != 5)
            throw new InvalidDataException(".drvid 文件头不完整");

        if (!prefix5[..4].SequenceEqual(Magic))
            throw new InvalidDataException("不是有效的 .drvid 文件格式");

        var version = prefix5[4];
        if (version == FormatVersionV1)
        {
            var header = new byte[HeaderSizeV1];
            prefix5.CopyTo(header);
            if (ReadExact(stream, header.AsSpan(5)) != HeaderSizeV1 - 5)
                throw new InvalidDataException(".drvid v1 文件头不完整");

            var chunkKiB = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(6, 2));
            var plainLen = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(8, 8));
            if (chunkKiB is 0 or > 4096 || plainLen < 0)
                throw new InvalidDataException(".drvid 文件头参数无效");

            var noncePrefix = header.AsSpan(16, 8).ToArray();
            var nonce = new byte[NonceSize];
            noncePrefix.CopyTo(nonce.AsSpan(0, 8));
            BinaryPrimitives.WriteUInt32LittleEndian(nonce.AsSpan(8, 4), HeaderNonceCounter);

            Span<byte> dummyCipher = [];
            Span<byte> dummyPlain = [];
            aes.Decrypt(nonce, dummyCipher, header.AsSpan(HeaderPrefixSizeV1, TagSize), dummyPlain, header.AsSpan(0, HeaderPrefixSizeV1));
            return (version, chunkKiB * 1024, plainLen, noncePrefix, 0, []);
        }

        if (version is FormatVersionV2 or FormatVersionV3)
        {
            var header = new byte[HeaderSizeV2];
            prefix5.CopyTo(header);
            if (ReadExact(stream, header.AsSpan(5)) != HeaderSizeV2 - 5)
                throw new InvalidDataException($".drvid v{version} 文件头不完整");

            var chunkKiB = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(6, 2));
            var plainLen = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(8, 8));
            var metaLen = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(24, 4));
            if (chunkKiB is 0 or > 4096 || plainLen < 0 || metaLen > MaxMetaSectionBytes || (metaLen > 0 && metaLen < TagSize + 4))
                throw new InvalidDataException($".drvid v{version} 文件头参数无效");

            var noncePrefix = header.AsSpan(16, 8).ToArray();
            var nonce = new byte[NonceSize];
            noncePrefix.CopyTo(nonce.AsSpan(0, 8));
            BinaryPrimitives.WriteUInt32LittleEndian(nonce.AsSpan(8, 4), HeaderNonceCounter);

            Span<byte> dummyCipher = [];
            Span<byte> dummyPlain = [];
            aes.Decrypt(nonce, dummyCipher, header.AsSpan(HeaderPrefixSizeV2, TagSize), dummyPlain, header.AsSpan(0, HeaderPrefixSizeV2));
            return (version, chunkKiB * 1024, plainLen, noncePrefix, (int)metaLen, header.AsSpan(0, HeaderPrefixSizeV2).ToArray());
        }

        throw new InvalidDataException($"不支持的 .drvid 版本：{version}");
    }

    private static int ReadExact(Stream stream, Span<byte> buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = stream.Read(buffer[total..]);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    /// <summary>支持 O(1) 随机 Seek 与单块解密缓存的 .drvid 只读流（兼容 v1/v2/v3）。</summary>
    internal sealed class DrVidReader : IDisposable
    {
        private readonly FileStream _stream;
        private readonly AesGcm _aes;
        private readonly int _chunkSize;
        private readonly long _plainLength;
        private readonly long _videoDataOffset;
        private readonly byte[] _noncePrefix;
        private readonly byte[] _cipherBuffer;
        private readonly byte[] _plainBuffer;
        private readonly byte[] _tagBuffer = new byte[TagSize];
        private readonly byte[] _nonce = new byte[NonceSize];
        private readonly byte[] _aad = new byte[8];

        private long _position;
        private long _cachedChunkIndex = -1;
        private int _cachedChunkLength;
        private bool _disposed;

        public DrVidReader(string path)
        {
            var key = MediaCryptoKeys.GetDrVidKey();
            _stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            _aes = new AesGcm(key, TagSize);

            try
            {
                var (version, chunkSize, plainLen, noncePrefix, encryptedMetaLen, _) = ReadAndVerifyHeader(_stream, _aes);
                _chunkSize = chunkSize;
                _plainLength = plainLen;
                _noncePrefix = noncePrefix;
                _videoDataOffset = (version == FormatVersionV1 ? HeaderSizeV1 : HeaderSizeV2) + encryptedMetaLen;
                _noncePrefix.CopyTo(_nonce.AsSpan(0, 8));
                _cipherBuffer = new byte[_chunkSize];
                _plainBuffer = new byte[_chunkSize];
            }
            catch
            {
                _aes.Dispose();
                _stream.Dispose();
                throw;
            }
        }

        public long Length => _plainLength;

        public long Position => _position;

        public long Seek(long offset)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _position = Math.Clamp(offset, 0, _plainLength);
            return _position;
        }

        public int Read(Span<byte> destination)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (destination.IsEmpty || _position >= _plainLength) return 0;

            var totalRead = 0;
            while (totalRead < destination.Length && _position < _plainLength)
            {
                var chunkIndex = _position / _chunkSize;
                var offsetInChunk = (int)(_position % _chunkSize);
                if (chunkIndex != _cachedChunkIndex)
                    LoadChunk(chunkIndex);

                var available = _cachedChunkLength - offsetInChunk;
                if (available <= 0) break;

                var toCopy = Math.Min(available, destination.Length - totalRead);
                _plainBuffer.AsSpan(offsetInChunk, toCopy).CopyTo(destination.Slice(totalRead, toCopy));
                _position += toCopy;
                totalRead += toCopy;
            }

            return totalRead;
        }

        private void LoadChunk(long chunkIndex)
        {
            var expectedPlain = (int)Math.Min(_chunkSize, _plainLength - chunkIndex * _chunkSize);
            if (expectedPlain <= 0)
            {
                _cachedChunkIndex = chunkIndex;
                _cachedChunkLength = 0;
                return;
            }

            var fileOffset = _videoDataOffset + chunkIndex * ((long)_chunkSize + TagSize);
            _stream.Seek(fileOffset, SeekOrigin.Begin);

            if (ReadExact(_stream, _cipherBuffer.AsSpan(0, expectedPlain)) != expectedPlain ||
                ReadExact(_stream, _tagBuffer) != TagSize)
            {
                throw new InvalidDataException($".drvid 分块数据损坏（chunk={chunkIndex}）");
            }

            BinaryPrimitives.WriteUInt32LittleEndian(_nonce.AsSpan(8, 4), (uint)chunkIndex);
            BinaryPrimitives.WriteUInt32LittleEndian(_aad.AsSpan(0, 4), (uint)chunkIndex);
            BinaryPrimitives.WriteUInt32LittleEndian(_aad.AsSpan(4, 4), (uint)expectedPlain);

            _aes.Decrypt(
                _nonce,
                _cipherBuffer.AsSpan(0, expectedPlain),
                _tagBuffer,
                _plainBuffer.AsSpan(0, expectedPlain),
                _aad);

            _cachedChunkIndex = chunkIndex;
            _cachedChunkLength = expectedPlain;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            CryptographicOperations.ZeroMemory(_plainBuffer);
            _aes.Dispose();
            _stream.Dispose();
        }
    }
}
