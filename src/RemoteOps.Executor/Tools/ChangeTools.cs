using System.Text;
using System.Text.Json.Nodes;
using RemoteOps.Protocol;

namespace RemoteOps.Executor.Tools;

/// <summary>工具拒绝执行（例如另一个变更正在进行）。和执行出错区分开，结果状态是 denied。</summary>
public sealed class ToolDeniedException(string message) : Exception(message);

/// <summary>
/// 变更类调用必须带运维的确认（docs/adr/0010）：云端只有在运维点了「执行」之后才会附上，并且要和这次调用对得上。
/// 没有确认就是 agent 直接调用，一律拒绝。返回拒绝原因，通过时返回 null。
/// </summary>
public static class ApprovalCheck
{
    public static string? Check(Envelope call)
    {
        Approval? a = call.Approval;
        if (a is null || string.IsNullOrWhiteSpace(a.By))
        {
            return "变更必须由运维在界面上确认后才能执行。";
        }

        return a.CallId == call.CallId && a.Tool == call.Tool ? null : "运维确认的内容和这次调用对不上，拒绝执行。";
    }
}

/// <summary>启动、停止、重启服务器上的服务。运维确认后才会执行，执行后过几秒查一次状态。</summary>
public sealed class ServiceControlTool : ToolBase
{
    private static readonly Dictionary<string, string> ActionNames = new()
    {
        ["start"] = "启动",
        ["stop"] = "停止",
        ["restart"] = "重启",
    };

    private readonly ExecutorContext _ctx;
    private readonly CommandRunner _runner;
    private readonly SemaphoreSlim _busy = new(1, 1);

    public ServiceControlTool(ExecutorContext ctx)
        : base(
            "service_control",
            "启动、停止或重启服务器上的一个服务。调用后不会马上执行：运维在界面上确认后才执行，执行结果会再告诉你。" +
            "只在取证确认了原因、这个操作能直接解决问题时使用，不要用重启代替排查。",
            Schema.Object(
                new Prop("name", "string", "服务名（不是显示名称），可先用 list_services 查到", Required: true),
                new Prop("action", "string", "start 启动 / stop 停止 / restart 重启", Required: true, Enum: ActionNames.Keys.ToArray()),
                new Prop("reason", "string", "为什么要这样做：根据什么证据判断能解决问题。会显示给运维确认", Required: true)),
            RiskLevel.Change)
    {
        _ctx = ctx;
        _runner = new CommandRunner(TimeSpan.FromSeconds(ctx.Options.ChangeTimeoutSeconds));
    }

    /// <summary>执行器没有管理员 / root 权限时，失败原因多半就是权限不足，直接说出来，免得 agent 和运维再去查。</summary>
    public static string PrivilegeHint => Environment.IsPrivilegedProcess
        ? ""
        : OperatingSystem.IsWindows()
            ? "\n[提示] 执行器当前不是以管理员身份运行，Windows 上启停服务需要管理员权限。请用管理员身份重新启动执行器（发布版双击会弹出 UAC 确认）。"
            : "\n[提示] 执行器当前不是以 root 运行，启停服务需要 root 权限（或配置 polkit 授权）。";

    public override async Task<string> ExecuteAsync(JsonObject args, CancellationToken ct)
    {
        string name = Validate.Name(Args.Required(args, "name"), "服务名");
        string action = Args.OneOf(args, "action", "", ActionNames.Keys.ToArray());
        string verb = ActionNames[action];

        if (!await _busy.WaitAsync(0, ct))
        {
            throw new ToolDeniedException("另一个服务操作正在进行，请稍后再试。");
        }

        try
        {
            Log.Info($"{verb}服务 {name}");
            CommandResult result = OperatingSystem.IsWindows()
                // name 已通过白名单字符校验，不可能闭合单引号。不加 -Force：有依赖服务时宁可失败，也不连带停掉别的服务。
                ? await _runner.PowerShellAsync(
                    $"{char.ToUpperInvariant(action[0])}{action[1..]}-Service -Name '{name}' -ErrorAction Stop -WarningAction SilentlyContinue", ct)
                : await _runner.RunAsync("systemctl", new[] { action, "--no-ask-password", "--", name }, ct);
            if (result.TimedOut || result.ExitCode != 0)
            {
                throw new ToolException($"{verb}服务 {name} 失败：\n{result.Combined()}{PrivilegeHint}");
            }

            await Task.Delay(TimeSpan.FromSeconds(3), ct);
            CommandResult status = OperatingSystem.IsWindows()
                ? await _ctx.Runner.PowerShellAsync($"Get-Service -Name '{name}' | Format-List Name, Status, StartType | Out-String -Width 200", ct)
                : await _ctx.Runner.RunAsync("systemctl", new[] { "status", "--no-pager", "-l", "-n", "15", "--", name }, ct);

            return new StringBuilder($"已{verb}服务 {name}。\n3 秒后的状态：\n").Append(status.Combined()).ToString();
        }
        finally
        {
            _busy.Release();
        }
    }
}
