using System.Text.Json.Nodes;
using RemoteOps.Executor;
using RemoteOps.Executor.Tools;
using RemoteOps.Protocol;

namespace RemoteOps.Executor.Tests;

/// <summary>
/// 变更类工具（docs/adr/0010）：必须带运维的确认才执行，确认要和这次调用对得上；
/// 服务名照样做字符校验，不能借变更工具注入命令。
/// </summary>
public sealed class ApprovalTests : IDisposable
{
    private readonly TempDir _tmp = new();

    public void Dispose() => _tmp.Dispose();

    private sealed class FakeChange(Func<JsonObject, string>? run = null) : ToolBase("service_control", "测试", Schema.Object(), RiskLevel.Change)
    {
        public int Calls { get; private set; }

        public override Task<string> ExecuteAsync(JsonObject args, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(run?.Invoke(args) ?? "done");
        }
    }

    private ToolRegistry Registry(params ITool[] tools) =>
        new(tools, new Redactor(Array.Empty<RedactionRule>()), 2000, new AuditLog(Path.Combine(_tmp.Path, "audit.log")));

    private static Envelope ApprovedCall(JsonObject? args = null, string tool = "service_control")
    {
        string callId = Guid.NewGuid().ToString("N")[..12];
        return new Envelope
        {
            Type = MessageTypes.ToolCall,
            CallId = callId,
            Tool = tool,
            Args = args ?? new JsonObject { ["name"] = "collector", ["action"] = "restart", ["reason"] = "服务已退出" },
            Approval = new Approval { CallId = callId, Tool = tool, CaseId = 7, By = "zhangsan", At = DateTimeOffset.UtcNow },
        };
    }

    private ToolRegistry Real(bool allowChanges = true, bool allowShell = true) => ToolFactory.Create(new ExecutorContext(
        new ExecutorOptions { AllowChanges = allowChanges, AllowShell = allowShell, AuditLogFile = Path.Combine(_tmp.Path, "audit.log") },
        new Inventory()));

    [Fact]
    public async Task Executes_with_approval_and_audits_approver()
    {
        var tool = new FakeChange();
        Envelope result = await Registry(tool).ExecuteAsync(ApprovedCall(), default);
        Assert.Equal(ToolStatus.Ok, result.Status);
        Assert.Equal(1, tool.Calls);
        Assert.Contains("zhangsan", File.ReadAllText(Path.Combine(_tmp.Path, "audit.log")));
    }

    [Fact]
    public async Task Denies_without_approval()
    {
        // agent 直接调用变更工具（没经过运维确认）时，云端不会附上确认。
        var tool = new FakeChange();
        Envelope call = ApprovedCall();
        call.Approval = null;
        Assert.Equal(ToolStatus.Denied, (await Registry(tool).ExecuteAsync(call, default)).Status);
        Assert.Equal(0, tool.Calls);
    }

    [Fact]
    public async Task Denies_approval_for_another_call_or_tool()
    {
        var tool = new FakeChange();
        Envelope otherCall = ApprovedCall();
        otherCall.Approval!.CallId = "different";
        Envelope otherTool = ApprovedCall();
        otherTool.Approval!.Tool = "read_file";

        Assert.Equal(ToolStatus.Denied, (await Registry(tool).ExecuteAsync(otherCall, default)).Status);
        Assert.Equal(ToolStatus.Denied, (await Registry(tool).ExecuteAsync(otherTool, default)).Status);
        Assert.Equal(0, tool.Calls);
    }

    [Fact]
    public async Task Read_only_tools_do_not_need_approval()
    {
        var tool = new FakeTool();
        Envelope result = await Registry(tool).ExecuteAsync(new Envelope { Type = MessageTypes.ToolCall, CallId = "c", Tool = "list_services" }, default);
        Assert.Equal(ToolStatus.Ok, result.Status);
    }

    private sealed class FakeTool() : ToolBase("list_services", "测试", Schema.Object())
    {
        public override Task<string> ExecuteAsync(JsonObject args, CancellationToken ct) => Task.FromResult("ok");
    }

    [Fact]
    public async Task Tool_denial_is_reported_as_denied()
    {
        var tool = new FakeChange(_ => throw new ToolDeniedException("另一个服务操作正在进行"));
        Envelope result = await Registry(tool).ExecuteAsync(ApprovedCall(), default);
        Assert.Equal(ToolStatus.Denied, result.Status);
    }

    [Fact]
    public void Change_tools_are_offered_unless_disabled()
    {
        string[] ChangeTools(ToolRegistry r) => r.Definitions.Where(d => d.Risk == RiskLevel.Change).Select(d => d.Name).Order().ToArray();

        Assert.Equal(new[] { "run_command", "service_control" }, ChangeTools(Real()));
        Assert.Equal(new[] { "service_control" }, ChangeTools(Real(allowShell: false)));
        Assert.Empty(ChangeTools(Real(allowChanges: false)));
        Assert.Empty(ChangeTools(Real(allowChanges: false, allowShell: true)));
    }

    [Fact]
    public async Task Run_command_needs_approval()
    {
        Envelope call = ApprovedCall(new JsonObject { ["command"] = "echo hi", ["reason"] = "x" }, "run_command");
        call.Approval = null;
        Envelope result = await Real().ExecuteAsync(call, default);
        Assert.Equal(ToolStatus.Denied, result.Status);
    }

    [Fact]
    public async Task Run_command_runs_the_approved_command_verbatim()
    {
        // 引号、换行原样传给 shell，不会被命令行解析改掉。
        string command = OperatingSystem.IsWindows()
            ? "$a = 'it''s \"ok\"'\nWrite-Output $a"
            : "a=\"it's \\\"ok\\\"\"\necho \"$a\"";
        Envelope result = await Real().ExecuteAsync(
            ApprovedCall(new JsonObject { ["command"] = command, ["reason"] = "x" }, "run_command"), default);
        Assert.Equal(ToolStatus.Ok, result.Status);
        Assert.Contains("it's \"ok\"", result.Output);
    }

    [Fact]
    public async Task Run_command_reports_failure()
    {
        string command = OperatingSystem.IsWindows() ? @"Get-Item 'C:\no\such\file'" : "ls /no/such/file";
        Envelope result = await Real().ExecuteAsync(
            ApprovedCall(new JsonObject { ["command"] = command, ["reason"] = "x" }, "run_command"), default);
        Assert.Equal(ToolStatus.Error, result.Status);
        Assert.Contains("命令执行失败", result.Output);
    }

    [Theory]
    [InlineData("-Hroot@host", "restart")]
    [InlineData("nginx'; Stop-Computer; '", "restart")]
    [InlineData("nginx\nreboot", "start")]
    [InlineData("nginx", "disable")]
    [InlineData("nginx", "")]
    public async Task Service_control_rejects_unsafe_names_and_unknown_actions(string name, string action)
    {
        ToolRegistry registry = ToolFactory.Create(new ExecutorContext(
            new ExecutorOptions { AuditLogFile = Path.Combine(_tmp.Path, "audit.log") }, new Inventory()));
        Envelope result = await registry.ExecuteAsync(ApprovedCall(new JsonObject { ["name"] = name, ["action"] = action, ["reason"] = "x" }), default);
        Assert.Equal(ToolStatus.Error, result.Status);
    }
}
