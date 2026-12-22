using System.Security.Cryptography;

namespace DimensionalRadio.Core.Storage;

/// <summary>
/// 次元电台自定义包（.drpack / .drshow / .drweb）共用的 AES-256-GCM 加密容器与媒体头校验。
/// 容器格式：[4B Magic] + [1B Version] + [12B Nonce] + [16B Auth Tag] + [Ciphertext]。
/// </summary>
public static class DrPackageCrypto
{
    public const int MagicSize = 4;
    public const int NonceSize = 12;
    public const int TagSize = 16;
    public const int HeaderSize = MagicSize + 1 + NonceSize + TagSize;

    public static void WriteEncrypted(
        string destinationPath,
        ReadOnlySpan<byte> magic,
        byte version,
        byte[] key,
        ReadOnlySpan<byte> plainBytes)
    {
        if (magic.Length != MagicSize)
            throw new ArgumentException($"魔数长度必须为 {MagicSize} 字节", nameof(magic));

        var dir = Path.GetDirectoryName(Path.GetFullPath(destinationPath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var tag = new byte[TagSize];
        var cipher = new byte[plainBytes.Length];
        using (var aes = new AesGcm(key, TagSize))
            aes.Encrypt(nonce, plainBytes, cipher, tag);

        using var fs = File.Create(destinationPath);
        fs.Write(magic);
        fs.WriteByte(version);
        fs.Write(nonce);
        fs.Write(tag);
        fs.Write(cipher);
    }

    public static byte[] ReadDecrypted(
        string filePath,
        ReadOnlySpan<byte> magic,
        byte version,
        byte[] key,
        long maxFileBytes,
        string formatDisplayName)
    {
        if (!File.Exists(filePath))
            throw new FileNotFoundException($"找不到 {formatDisplayName} 文件", filePath);

        var info = new FileInfo(filePath);
        if (info.Length > maxFileBytes)
            throw new InvalidOperationException($"{formatDisplayName} 文件体积超过上限，拒绝读取");

        if (info.Length < HeaderSize)
            throw new InvalidDataException($"{formatDisplayName} 文件内容不完整");

        var all = File.ReadAllBytes(filePath);
        if (!all.AsSpan(0, MagicSize).SequenceEqual(magic))
            throw new InvalidDataException($"该文件不是有效的 {formatDisplayName} 加密包");

        if (all[MagicSize] != version)
            throw new InvalidDataException($"不支持的 {formatDisplayName} 加密格式版本：{all[MagicSize]}");

        var offset = MagicSize + 1;
        var nonce = all.AsSpan(offset, NonceSize);
        offset += NonceSize;
        var tag = all.AsSpan(offset, TagSize);
        offset += TagSize;
        var cipher = all.AsSpan(offset);

        var plain = new byte[cipher.Length];
        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(nonce, cipher, tag, plain);
            return plain;
        }
        catch (CryptographicException ex)
        {
            throw new InvalidDataException($"该 {formatDisplayName} 文件已损坏或被篡改，拒绝读取", ex);
        }
    }

    /// <summary>校验常见图片的文件头魔数，防止伪装扩展名。</summary>
    public static bool IsSafeImageHeader(ReadOnlySpan<byte> head, string ext)
    {
        if (head.Length < 4) return false;
        return ext.ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF,
            ".png" => head[0] == 0x89 && head[1] == 0x50 && head[2] == 0x4E && head[3] == 0x47,
            ".gif" => head[0] == (byte)'G' && head[1] == (byte)'I' && head[2] == (byte)'F' && head[3] == (byte)'8',
            ".bmp" => head[0] == (byte)'B' && head[1] == (byte)'M',
            ".webp" => head.Length >= 12 &&
                       head[0] == (byte)'R' && head[1] == (byte)'I' && head[2] == (byte)'F' && head[3] == (byte)'F' &&
                       head[8] == (byte)'W' && head[9] == (byte)'E' && head[10] == (byte)'B' && head[11] == (byte)'P',
            _ => false
        };
    }

    /// <summary>校验常见视频容器的文件头魔数。</summary>
    public static bool IsSafeVideoHeader(ReadOnlySpan<byte> head, string ext)
    {
        if (head.Length < 4) return false;
        return ext.ToLowerInvariant() switch
        {
            ".mp4" or ".mov" => head.Length >= 8 &&
                                head[4] == (byte)'f' && head[5] == (byte)'t' &&
                                head[6] == (byte)'y' && head[7] == (byte)'p',
            ".mkv" or ".webm" => head[0] == 0x1A && head[1] == 0x45 && head[2] == 0xDF && head[3] == 0xA3,
            ".avi" => head[0] == (byte)'R' && head[1] == (byte)'I' && head[2] == (byte)'F' && head[3] == (byte)'F',
            ".wmv" => head[0] == 0x30 && head[1] == 0x26 && head[2] == 0xB2 && head[3] == 0x75,
            _ => false
        };
    }
}
