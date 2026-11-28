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
        // .NET 自带的主机名匹配（支持 SAN 里的 IP），不依赖系统的 CryptoAPI。
        try
        {
            if (cert.MatchesHostname(ip.ToString(), allowWildcards: false, allowCommonName: false))
            {
                return true;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or System.Security.Cryptography.CryptographicException)
        {
            // 落到下面自己解析 SAN。
        }

        return SanIpAddresses(cert).Any(a => a.Equals(ip));
    }

    private static IEnumerable<IPAddress> SanIpAddresses(X509Certificate2 cert)
    {
        foreach (X509Extension ext in cert.Extensions)
        {
            if (ext.Oid?.Value != "2.5.29.17")
            {
                continue;
            }

            List<IPAddress> ips;
            try
            {
                ips = new X509SubjectAlternativeNameExtension(ext.RawData, ext.Critical).EnumerateIPAddresses().ToList();
            }
            catch (System.Security.Cryptography.CryptographicException)
            {
                continue;
            }

            foreach (IPAddress a in ips)
            {
                yield return a;
            }
        }
    }

    /// <summary>证书被拒时说明原因，写进日志，方便在现场排查。</summary>
    public static string DescribeRejection(string host, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        var parts = new List<string> { $"错误={errors}", $"连接地址={host}" };
        if (certificate is not null)
        {
            using var cert = new X509Certificate2(certificate);
            parts.Add($"证书主题=\"{cert.Subject}\"");
            parts.Add($"颁发者=\"{cert.Issuer}\"");
            parts.Add($"有效期={cert.NotBefore:yyyy-MM-dd HH:mm}~{cert.NotAfter:yyyy-MM-dd HH:mm}");
            parts.Add($"SAN 中的 IP=[{string.Join(", ", SanIpAddresses(cert))}]");
        }

        if (chain is not null)
        {
            parts.Add("证书链=" + string.Join(" ← ", chain.ChainElements.Select(e => e.Certificate.GetNameInfo(X509NameType.SimpleName, false))));
            string statuses = string.Join("; ", chain.ChainStatus.Select(s => $"{s.Status}: {s.StatusInformation.Trim()}"));
            if (statuses.Length > 0)
            {
                parts.Add("链状态=" + statuses);
            }
        }

        return string.Join("，", parts);
    }
}
