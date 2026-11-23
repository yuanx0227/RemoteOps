using System.Security.Cryptography;
using System.Text.Json.Nodes;
using RemoteOps.Executor;
using RemoteOps.Executor.Tools;
using RemoteOps.Protocol;

namespace RemoteOps.Executor.Tests;

/// <summary>
/// 变更确认的验证（docs/adr/0010）：只有云端私钥签过、和这次调用完全一致、在有效期内、没用过的确认才放行。
/// 云端被攻破之外的所有伪造方式（中间人、拿到令牌的人、截获重放、改参数）都要被拒绝。
/// </summary>
public sealed class ApprovalTests : IDisposable
{
    private const string Site = "site-a";
    private readonly ECDsa _cloudKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly TempDir _tmp = new();

    public void Dispose()
    {
        _cloudKey.Dispose();
        _tmp.Dispose();
    }

    private string PublicKey => ApprovalCrypto.ExportPublicKey(_cloudKey);

    private ApprovalVerifier Verifier() => new(PublicKey, Site);

    private sealed class FakeChange(Func<JsonObject, string>? run = null) : ToolBase("restart_service", "测试", Schema.Object(), RiskLevel.Change)
    {
        public int Calls { get; private set; }

        public override Task<string> ExecuteAsync(JsonObject args, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(run?.Invoke(args) ?? "done");
        }
    }

    private ToolRegistry Registry(ITool tool, ApprovalVerifier? verifier) =>
        new(new[] { tool }, new Redactor(Array.Empty<RedactionRule>()), 2000, new AuditLog(Path.Combine(_tmp.Path, "audit.log")), verifier);

    /// <summary>云端对一次调用的确认：默认签名有效、和调用一致。</summary>
    private Envelope SignedCall(
        JsonObject? args = null, ECDsa? key = null, string site = Site, DateTimeOffset? at = null, TimeSpan? validity = null,
        Action<Approval>? tamperBeforeSign = null)
    {
        args ??= new JsonObject { ["name"] = "collector", ["reason"] = "服务已退出" };
        string callId = Guid.NewGuid().ToString("N")[..12];
        DateTimeOffset when = at ?? DateTimeOffset.UtcNow;
        var approval = new Approval
        {
            SiteId = site,
            CallId = callId,
            CaseId = 7,
            Tool = "restart_service",
            Args = args.ToJsonString(),
            By = "zhangsan",
            At = when,
            ExpiresAt = when + (validity ?? TimeSpan.FromMinutes(5)),
        };
        tamperBeforeSign?.Invoke(approval);
        ApprovalCrypto.Sign(approval, key ?? _cloudKey);
        return new Envelope
        {
            Type = MessageTypes.ToolCall,
            CallId = callId,
            Tool = "restart_service",
            Args = (JsonObject)JsonNode.Parse(args.ToJsonString())!,
            Approval = approval,
        };
    }

    [Fact]
    public async Task Executes_with_valid_approval_and_audits_approver()
    {
        var tool = new FakeChange();
        Envelope result = await Registry(tool, Verifier()).ExecuteAsync(SignedCall(), default);
        Assert.Equal(ToolStatus.Ok, result.Status);
        Assert.Equal(1, tool.Calls);
        string audit = File.ReadAllText(Path.Combine(_tmp.Path, "audit.log"));
        Assert.Contains("zhangsan", audit);
    }

    [Fact]
    public async Task Denies_missing_approval()
    {
        var tool = new FakeChange();
        Envelope call = SignedCall();
        call.Approval = null;
        Assert.Equal(ToolStatus.Denied, (await Registry(tool, Verifier()).ExecuteAsync(call, default)).Status);
        Assert.Equal(0, tool.Calls);
    }

    [Fact]
    public async Task Denies_replay_of_same_approval()
    {
        var tool = new FakeChange();
        ToolRegistry registry = Registry(tool, Verifier());
        Envelope call = SignedCall();
        Assert.Equal(ToolStatus.Ok, (await registry.ExecuteAsync(call, default)).Status);
        Envelope again = await registry.ExecuteAsync(call, default);
        Assert.Equal(ToolStatus.Denied, again.Status);
        Assert.Contains("已经用过", again.Output);
        Assert.Equal(1, tool.Calls);
    }

    [Fact]
    public async Task Denies_approval_signed_by_another_key()
    {
        using var attacker = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var tool = new FakeChange();
        Envelope result = await Registry(tool, Verifier()).ExecuteAsync(SignedCall(key: attacker), default);
        Assert.Equal(ToolStatus.Denied, result.Status);
        Assert.Equal(0, tool.Calls);
    }

    [Fact]
    public async Task Denies_args_changed_after_approval()
    {
        // 运维确认的是重启 collector，中间人把调用里的参数改成别的服务。
        var tool = new FakeChange();
        Envelope call = SignedCall();
        call.Args!["name"] = "sshd";
        Assert.Equal(ToolStatus.Denied, (await Registry(tool, Verifier()).ExecuteAsync(call, default)).Status);
        Assert.Equal(0, tool.Calls);
    }

    [Fact]
    public async Task Denies_extra_args_not_in_approval()
    {
        var tool = new FakeChange();
        Envelope call = SignedCall();
        call.Args!["force"] = true;
        Assert.Equal(ToolStatus.Denied, (await Registry(tool, Verifier()).ExecuteAsync(call, default)).Status);
    }

    [Fact]
    public async Task Denies_signed_fields_tampered_after_signing()
    {
        var tool = new FakeChange();
        Envelope call = SignedCall();
        call.Approval!.ExpiresAt = call.Approval.ExpiresAt.AddDays(1); // 改有效期，签名就对不上了
        Assert.Equal(ToolStatus.Denied, (await Registry(tool, Verifier()).ExecuteAsync(call, default)).Status);
    }

    [Fact]
    public async Task Denies_approval_for_another_site()
    {
        // 同一把云端密钥签给 B 厂的确认，不能拿到 A 厂用。
        var tool = new FakeChange();
        Assert.Equal(ToolStatus.Denied, (await Registry(tool, Verifier()).ExecuteAsync(SignedCall(site: "site-b"), default)).Status);
    }

    [Fact]
    public async Task Denies_approval_for_another_call_id()
    {
        var tool = new FakeChange();
        Envelope call = SignedCall();
        call.CallId = "different";
        Assert.Equal(ToolStatus.Denied, (await Registry(tool, Verifier()).ExecuteAsync(call, default)).Status);
    }

    [Fact]
    public async Task Denies_approval_for_another_tool()
    {
        var tool = new FakeChange();
        Envelope call = SignedCall(tamperBeforeSign: a => a.Tool = "clean_dir");
        Assert.Equal(ToolStatus.Denied, (await Registry(tool, Verifier()).ExecuteAsync(call, default)).Status);
    }

    [Fact]
    public void Denies_expired_approval_but_tolerates_small_clock_skew()
    {
        DateTimeOffset at = DateTimeOffset.UtcNow.AddMinutes(-20);
        Assert.Contains("过期", Verifier().Check(SignedCall(at: at), DateTimeOffset.UtcNow));

        // 确认 5 分钟有效，执行器时钟快了 1 分钟（在 2 分钟误差内）仍然放行。
        Envelope call = SignedCall();
        Assert.Null(Verifier().Check(call, call.Approval!.ExpiresAt.AddMinutes(1)));
    }

    [Fact]
    public void Denies_approval_from_the_future()
    {
        Envelope call = SignedCall(at: DateTimeOffset.UtcNow.AddMinutes(30));
        Assert.Contains("时钟", Verifier().Check(call, DateTimeOffset.UtcNow));
    }

    [Fact]
    public void Denies_approval_with_overlong_validity()
    {
        // 即使签名有效，也不认超过 10 分钟的有效期，限制截获后可以重放的时间。
        Envelope call = SignedCall(validity: TimeSpan.FromDays(30));
        Assert.NotNull(Verifier().Check(call, DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task Tool_denial_is_reported_as_denied()
    {
        var tool = new FakeChange(_ => throw new ToolDeniedException("前置条件不满足：秤上有车"));
        Envelope result = await Registry(tool, Verifier()).ExecuteAsync(SignedCall(), default);
        Assert.Equal(ToolStatus.Denied, result.Status);
        Assert.Contains("秤上有车", result.Output);
    }

    [Fact]
    public void Rejects_bad_public_key_in_config()
    {
        var bad = new ChangeOptions { ApprovalPublicKey = "bm90LWEta2V5" };
        Assert.Throws<InvalidDataException>(bad.Validate);

        // P-384 的公钥也不接受。
        using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        Assert.Throws<InvalidDataException>(new ChangeOptions { ApprovalPublicKey = ApprovalCrypto.ExportPublicKey(p384) }.Validate);
    }

    [Theory]
    [InlineData("-Hroot@host")]
    [InlineData("nginx; reboot")]
    [InlineData("")]
    public void Rejects_unsafe_service_names_in_config(string name)
    {
        var options = new ChangeOptions { RestartableServices = { new RestartableService { Name = name } } };
        Assert.Throws<InvalidDataException>(options.Validate);
    }

    [Fact]
    public void Restart_tool_is_declared_only_when_key_and_services_are_configured()
    {
        static ToolRegistry Build(ChangeOptions changes, string dir)
        {
            var options = new ExecutorOptions { SiteId = Site, Changes = changes, AuditLogFile = Path.Combine(dir, "audit.log") };
            return ToolFactory.Create(new ExecutorContext(options, new Inventory()));
        }

        var services = new List<RestartableService> { new() { Name = "collector" } };
        Assert.DoesNotContain(Build(new ChangeOptions { RestartableServices = services }, _tmp.Path).Definitions, d => d.Risk == RiskLevel.Change);
        Assert.DoesNotContain(Build(new ChangeOptions { ApprovalPublicKey = PublicKey }, _tmp.Path).Definitions, d => d.Risk == RiskLevel.Change);

        ToolRegistry enabled = Build(new ChangeOptions { ApprovalPublicKey = PublicKey, RestartableServices = services }, _tmp.Path);
        ToolDefinition restart = Assert.Single(enabled.Definitions, d => d.Risk == RiskLevel.Change);
        Assert.Equal("restart_service", restart.Name);
        Assert.Equal(ApprovalCrypto.Fingerprint(_cloudKey), enabled.ApprovalKeyFingerprint);
    }

    [Fact]
    public async Task Restart_tool_refuses_service_not_in_local_policy()
    {
        // 签名有效也没用：本地策略里没有的服务，云端签什么都不重启。
        ToolRegistry registry = RestartRegistry(new RestartableService { Name = "collector" });
        Envelope result = await registry.ExecuteAsync(SignedCall(new JsonObject { ["name"] = "sshd", ["reason"] = "x" }), default);
        Assert.Equal(ToolStatus.Denied, result.Status);
        Assert.Contains("不在本地策略", result.Output);
    }

    [Fact]
    public async Task Restart_tool_refuses_when_guard_cannot_be_checked()
    {
        // 前置条件查不了（库不存在、连不上）时按不满足处理，绝不跳过检查直接重启。
        ToolRegistry registry = RestartRegistry(new RestartableService
        {
            Name = "remoteops-test-nonexistent",
            Guards = { new ChangeGuard { Description = "秤上无车", Database = "no-such-db", Sql = "SELECT 1" } },
        });
        Envelope result = await registry.ExecuteAsync(
            SignedCall(new JsonObject { ["name"] = "remoteops-test-nonexistent", ["reason"] = "x" }), default);
        Assert.Equal(ToolStatus.Denied, result.Status);
        Assert.Contains("秤上无车", result.Output);
    }

    private ToolRegistry RestartRegistry(RestartableService service)
    {
        var options = new ExecutorOptions
        {
            SiteId = Site,
            AutoDiscoverDatabases = false,
            AuditLogFile = Path.Combine(_tmp.Path, "audit.log"),
            Changes = new ChangeOptions { ApprovalPublicKey = PublicKey, RestartableServices = { service } },
        };
        return ToolFactory.Create(new ExecutorContext(options, new Inventory()));
    }
}

public class RestartLimiterTests
{
    [Fact]
    public void Allows_up_to_limit_per_hour_then_recovers()
    {
        var limiter = new RestartLimiter(2);
        DateTimeOffset t = DateTimeOffset.UtcNow;
        Assert.True(limiter.TryAcquire("collector", t));
        Assert.True(limiter.TryAcquire("collector", t.AddMinutes(1)));
        Assert.False(limiter.TryAcquire("collector", t.AddMinutes(2)));
        Assert.True(limiter.TryAcquire("other", t.AddMinutes(2)));
        Assert.True(limiter.TryAcquire("collector", t.AddMinutes(61)));
    }
}
