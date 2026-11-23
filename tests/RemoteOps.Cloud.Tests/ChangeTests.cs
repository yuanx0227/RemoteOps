using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using RemoteOps.Cloud;
using RemoteOps.Cloud.Data;
using RemoteOps.Protocol;

namespace RemoteOps.Cloud.Tests;

public sealed class ChangeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "remoteops-cloud-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, true);
        }
        catch
        {
            // 清理失败不影响结果。
        }
    }

    [Fact]
    public void Signer_creates_key_once_and_signatures_verify_with_exported_public_key()
    {
        string path = Path.Combine(_dir, "keys", "approval.pem");
        using ApprovalSigner first = ApprovalSigner.LoadOrCreate(path, NullLogger.Instance);
        using ApprovalSigner again = ApprovalSigner.LoadOrCreate(path, NullLogger.Instance);
        Assert.Equal(first.Fingerprint, again.Fingerprint); // 重启后还是同一把钥匙，执行器不用改配置

        var args = new JsonObject { ["name"] = "collector", ["reason"] = "服务退出" };
        Approval approval = first.Sign("site-a", "c1", 3, "restart_service", args, "zhangsan", DateTimeOffset.UtcNow);
        using ECDsa publicKey = ApprovalCrypto.ImportPublicKey(first.PublicKey);
        Assert.True(ApprovalCrypto.Verify(approval, publicKey));
        Assert.Equal(ApprovalSigner.Validity, approval.ExpiresAt - approval.At);

        approval.By = "lisi";
        Assert.False(ApprovalCrypto.Verify(approval, publicKey));
    }

    [Fact]
    public void Describe_omits_reason()
    {
        var c = new ChangeRequest { Tool = "restart_service", Args = """{"reason": "日志里 OOM", "name": "collector"}""" };
        Assert.Equal("restart_service collector", ChangeStore.Describe(c));
    }

    [Theory]
    [InlineData(ChangeStatus.Rejected, "拒绝")]
    [InlineData(ChangeStatus.Expired, "作废")]
    [InlineData(ChangeStatus.Executed, "验证")]
    [InlineData(ChangeStatus.Denied, "不要重复提交")]
    [InlineData(ChangeStatus.Failed, "失败")]
    public void Notice_tells_agent_what_happened(string status, string expected)
    {
        var c = new ChangeRequest
        {
            Id = 5,
            Tool = "restart_service",
            Args = """{"name": "collector"}""",
            Status = status,
            Output = "ok",
            DecidedBy = new User { DisplayName = "张三" },
        };
        string notice = ChangeStore.Notice(c);
        Assert.Contains("#5", notice);
        Assert.Contains(expected, notice);
    }

    [Fact]
    public void Availability_requires_matching_key_and_change_tools()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var signer = new ApprovalSigner(key);
        var restart = new ToolDefinition { Name = "restart_service", Risk = RiskLevel.Change };

        ExecutorConnection Conn(string? fp, params ToolDefinition[] tools) => new("site-a", null!, tools.ToList(), "", "", null, fp);

        Assert.Equal(ChangeAvailability.Offline, ChangeAvailability.Of(null, signer));
        Assert.Equal(ChangeAvailability.Off, ChangeAvailability.Of(Conn(null, restart), signer));
        Assert.Equal(ChangeAvailability.Off, ChangeAvailability.Of(Conn(signer.Fingerprint), signer));
        Assert.Equal(ChangeAvailability.Mismatch, ChangeAvailability.Of(Conn("0000000000000000", restart), signer));
        Assert.Equal(ChangeAvailability.Enabled, ChangeAvailability.Of(Conn(signer.Fingerprint, restart), signer));
    }
}
