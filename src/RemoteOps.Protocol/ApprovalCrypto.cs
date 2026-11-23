using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RemoteOps.Protocol;

/// <summary>
/// 变更确认的签名和验签：云端用私钥签，执行器用本地配置的公钥验（docs/adr/0010）。
/// 算法是 ECDSA P-256 + SHA-256，.NET 自带，不引入第三方依赖。
/// </summary>
public static class ApprovalCrypto
{
    private const string Domain = "remoteops-approval-v1";

    /// <summary>
    /// 被签名的内容：所有字段按固定顺序放进一个 JSON 数组。用 JSON 而不是拼接字符串，字段里有什么字符都不会产生歧义。
    /// 时间用 Unix 毫秒，避免时区和格式差异。
    /// </summary>
    public static byte[] Payload(Approval a) => JsonSerializer.SerializeToUtf8Bytes(new object[]
    {
        Domain, a.SiteId, a.CallId, a.CaseId, a.Tool, a.Args, a.By,
        a.At.ToUnixTimeMilliseconds(), a.ExpiresAt.ToUnixTimeMilliseconds(),
    });

    public static void Sign(Approval approval, ECDsa privateKey) =>
        approval.Signature = Convert.ToBase64String(privateKey.SignData(Payload(approval), HashAlgorithmName.SHA256));

    public static bool Verify(Approval approval, ECDsa publicKey)
    {
        if (string.IsNullOrEmpty(approval.Signature))
        {
            return false;
        }

        byte[] signature;
        try
        {
            signature = Convert.FromBase64String(approval.Signature);
        }
        catch (FormatException)
        {
            return false;
        }

        return publicKey.VerifyData(Payload(approval), signature, HashAlgorithmName.SHA256);
    }

    /// <summary>公钥的文本形式（SubjectPublicKeyInfo 的 Base64），写进执行器配置。</summary>
    public static string ExportPublicKey(ECDsa key) => Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());

    /// <summary>从 Base64 文本导入公钥；只接受 P-256 曲线。格式不对时抛 <see cref="FormatException"/>。</summary>
    public static ECDsa ImportPublicKey(string base64)
    {
        var key = ECDsa.Create();
        try
        {
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(base64.Trim()), out _);
            if (key.KeySize != 256)
            {
                throw new FormatException("审批公钥必须是 ECDSA P-256");
            }

            return key;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            key.Dispose();
            throw new FormatException("审批公钥格式不正确：" + ex.Message);
        }
    }

    /// <summary>公钥指纹：SHA-256 的前 8 字节，十六进制，用来核对两边配置的是不是同一把钥匙。</summary>
    public static string Fingerprint(ECDsa key) =>
        Convert.ToHexString(SHA256.HashData(key.ExportSubjectPublicKeyInfo()))[..16].ToLowerInvariant();
}
