using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using RemoteOps.Executor;
using Xunit;

namespace RemoteOps.Executor.Tests;

public class CloudTlsTests
{
    private static X509Certificate2 Cert(Action<SubjectAlternativeNameBuilder> san)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest("", key, HashAlgorithmName.SHA256);
        var builder = new SubjectAlternativeNameBuilder();
        san(builder);
        req.CertificateExtensions.Add(builder.Build(critical: true));
        return req.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(1));
    }

    [Fact]
    public void No_errors_passes()
    {
        Assert.True(CloudTls.Validate("example.com", null, SslPolicyErrors.None));
    }

    [Fact]
    public void Name_mismatch_passes_when_ip_is_in_san()
    {
        using var cert = Cert(b => b.AddIpAddress(IPAddress.Parse("49.235.119.216")));
        Assert.True(CloudTls.Validate("49.235.119.216", cert, SslPolicyErrors.RemoteCertificateNameMismatch));
    }

    [Fact]
    public void Name_mismatch_fails_when_ip_differs()
    {
        using var cert = Cert(b => b.AddIpAddress(IPAddress.Parse("10.0.0.1")));
        Assert.False(CloudTls.Validate("49.235.119.216", cert, SslPolicyErrors.RemoteCertificateNameMismatch));
    }

    [Fact]
    public void Name_mismatch_fails_for_dns_host()
    {
        using var cert = Cert(b => b.AddDnsName("cloud.example.com"));
        Assert.False(CloudTls.Validate("other.example.com", cert, SslPolicyErrors.RemoteCertificateNameMismatch));
    }

    [Fact]
    public void Ip_in_dns_entry_does_not_count()
    {
        using var cert = Cert(b => b.AddDnsName("49.235.119.216"));
        Assert.False(CloudTls.Validate("49.235.119.216", cert, SslPolicyErrors.RemoteCertificateNameMismatch));
    }

    [Fact]
    public void Chain_errors_are_never_ignored()
    {
        using var cert = Cert(b => b.AddIpAddress(IPAddress.Parse("49.235.119.216")));
        Assert.False(CloudTls.Validate("49.235.119.216", cert,
            SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateChainErrors));
        Assert.False(CloudTls.Validate("49.235.119.216", cert, SslPolicyErrors.RemoteCertificateChainErrors));
    }

    [Fact]
    public void Ipv6_host_with_brackets_matches()
    {
        using var cert = Cert(b => b.AddIpAddress(IPAddress.Parse("2001:db8::1")));
        Assert.True(CloudTls.Validate("[2001:db8::1]", cert, SslPolicyErrors.RemoteCertificateNameMismatch));
    }
}
