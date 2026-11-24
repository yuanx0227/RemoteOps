using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

namespace RemoteOps.Executor;

/// <summary>
/// 连接云端时的证书校验。
/// Windows Server 2012 R2 等老系统的 CryptoAPI 不认证书 SAN 里的 IP 地址条目：云端用 IP 地址加 IP 证书时，
/// 证书链明明受信任，也会报 RemoteCertificateNameMismatch。这种情况下由执行器自己比对 SAN 里的 IP。
/// 证书链仍由系统校验，链有任何问题都照样拒绝。
/// </summary>
public static class CloudTls
{
    public static bool Validate(string host, X509Certificate? certificate, SslPolicyErrors errors)
    {
        if (errors == SslPolicyErrors.None)
        {
            return true;
        }

        // 只放过“只有名称不匹配”这一种情况，并且连接地址必须是 IP。
        if (errors != SslPolicyErrors.RemoteCertificateNameMismatch
            || certificate is null
            || !IPAddress.TryParse(host.Trim('[', ']'), out IPAddress? ip))
        {
            return false;
        }

        using var cert = new X509Certificate2(certificate);
        return CertificateHasIp(cert, ip);
    }

    public static bool CertificateHasIp(X509Certificate2 cert, IPAddress ip)
    {
        foreach (X509Extension ext in cert.Extensions)
        {
            if (ext.Oid?.Value != "2.5.29.17")
            {
                continue;
            }

            var san = new X509SubjectAlternativeNameExtension(ext.RawData, ext.Critical);
            if (san.EnumerateIPAddresses().Any(a => a.Equals(ip)))
            {
                return true;
            }
        }

        return false;
    }
}
