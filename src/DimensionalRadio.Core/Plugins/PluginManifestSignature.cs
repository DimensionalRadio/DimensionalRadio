using System.Security.Cryptography;
using System.Text;

namespace DimensionalRadio.Core.Plugins;

/// <summary>
/// 插件仓库清单的签名验证。
///
/// 清单里锁着每个安装包和每个 DLL 的 SHA-256，整份 plugins.json 用维护者的私钥签名，
/// 签名放在同目录的 plugins.json.sig（Base64）。主程序只内置公钥：
/// 能改仓库但没私钥的人改不动清单，改了签名就对不上。
/// </summary>
public static class PluginManifestSignature
{
    /// <summary>签名文件和 plugins.json 放在一起，名字只多一个 .sig。</summary>
    public const string FileName = "plugins.json.sig";

    // 维护者公钥（SubjectPublicKeyInfo DER 的 Base64）。配套私钥在维护者本机
    // %USERPROFILE%\.dradio-signing\plugin-signing-key.pem，不进仓库；换密钥得重发主程序。
    private const string PublicKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE64D4LIx7m1YihKpcBmVxwGecrRULvDakpfgaKzMeIC5DAqja2ek3J+OZjc5GHQX4TGUYt1z5bxIOaDj8093DKQ==";

    /// <summary>
    /// 验证清单原文和签名是否配对。签名覆盖 plugins.json 的原始字节，
    /// 验签放在所有解析之前，别替伪造内容跑一遍反序列化。
    /// </summary>
    public static bool Verify(string manifest, string signature)
    {
        if (string.IsNullOrWhiteSpace(manifest) || string.IsNullOrWhiteSpace(signature)) return false;

        byte[] signatureBytes;
        try
        {
            signatureBytes = Convert.FromBase64String(signature.Trim());
        }
        catch (FormatException)
        {
            return false;
        }

        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(PublicKey), out _);
            // 换行统一成 LF 再验：仓库里存的是 LF，Windows 检出来可能是 CRLF，
            // 两边按同一份字节算，本地签的推到仓库才对得上。
            var payload = Encoding.UTF8.GetBytes(manifest.Replace("\r\n", "\n"));
            return key.VerifyData(
                payload,
                signatureBytes,
                HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }
}