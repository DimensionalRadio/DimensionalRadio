using System.Security.Cryptography;
using System.Text;

namespace DimensionalRadio.Core.Wallpaper;

/// <summary>
/// 壁纸加密密钥派生入口。
/// - <see cref="GetDrVidKey"/>：.drvid 全加密视频壁纸专用密钥（正式值不进开源仓，由编译期注入）；
/// - <see cref="GetDrWebExclusiveKey"/>：.drweb v2 独占加密网页壁纸专用密钥（与 .drvid 完全独立）；
/// - <see cref="GetDrWebPublicKey"/>：兼容旧版 .drweb v1 公开格式的历史固定密钥。
/// </summary>
internal static partial class MediaCryptoKeys
{
    private const byte DrVidMask = 0x5A;
    private const byte DrWebMask = 0xA7;

    private static readonly byte[] PublicWebV1Key =
        SHA256.HashData("DimensionalRadio.DrWeb.v1::AES-256-GCM::2026"u8);

    private static readonly byte[] DrVidKey = DeriveKey(GetDrVidSecretBytes(), DrVidMask, "DRVD::v1::");
    private static readonly byte[] DrWebExclusiveKey = DeriveKey(GetDrWebExclusiveSecretBytes(), DrWebMask, "DRWB::v2::");

    /// <summary>.drvid 全加密视频专用 32 字节密钥。</summary>
    public static byte[] GetDrVidKey() => DrVidKey;

    /// <summary>.drweb v2 独占加密专用 32 字节密钥（与 .drvid 严格域分离）。</summary>
    public static byte[] GetDrWebExclusiveKey() => DrWebExclusiveKey;

    /// <summary>兼容旧版 .drweb v1 容器的 32 字节密钥。</summary>
    public static byte[] GetDrWebPublicKey() => PublicWebV1Key;

    // 由 MSBuild 在 obj/ 生成的 MediaCryptoKeys.g.cs 实现。
    private static partial byte[] GetDrVidSecretBytes();
    private static partial byte[] GetDrWebExclusiveSecretBytes();

    private static byte[] DeriveKey(byte[] masked, byte mask, string domainPrefix)
    {
        var prefixBytes = Encoding.UTF8.GetBytes(domainPrefix);
        var buffer = new byte[prefixBytes.Length + masked.Length];
        try
        {
            Buffer.BlockCopy(prefixBytes, 0, buffer, 0, prefixBytes.Length);
            for (var i = 0; i < masked.Length; i++)
                buffer[prefixBytes.Length + i] = (byte)(masked[i] ^ mask);

            return SHA256.HashData(buffer);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
        }
    }
}
