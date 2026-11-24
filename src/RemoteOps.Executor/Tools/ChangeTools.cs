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
    /// <param name="allowAuto">现场是否接受「本 case 内不再询问」自动确认的诊断命令（executor.json 的 allowAutoApprovedCommands）。</param>
    public static string? Check(Envelope call, bool allowAuto = true)
    {
        Approval? a = call.Approval;
        if (a is null || string.IsNullOrWhiteSpace(a.By))
        {
            return "变更必须由运维在界面上确认后才能执行。";
        }

        if (a.CallId != call.CallId || a.Tool != call.Tool)
        {
            return "运维确认的内容和这次调用对不上，拒绝执行。";
        }

        if (!a.Auto)
        {
            return null;
        }

        // 自动确认（docs/adr/0018）：只接受只读诊断命令，现场也可以关掉。
        if (!allowAuto)
        {
            return "现场不接受自动确认的命令（executor.json 里 allowAutoApprovedCommands 是 false），需要运维逐条确认。";
        }

        string? command = call.Args?["command"] is System.Text.Json.Nodes.JsonValue v && v.TryGetValue(out string? s) ? s : null;
        return call.Tool == "run_command" && DiagnosticCommands.Classify(command) is not null
            ? null
            : "只有只读的诊断命令（ping、tracert、nslookup、ipconfig 等）可以自动确认，这条需要运维单独确认。";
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

/// <summary>
/// 在服务器上执行一条 agent 写的命令（Windows 用 PowerShell，Linux 用 /bin/sh）。运维在确认框里看到完整命令、确认后才会执行（docs/adr/0012）。
/// 用来兜底专用工具覆盖不到的变更，例如结束并重新拉起一个不是服务的程序。命令内容不做任何校验：关卡只有运维的确认。
/// </summary>
public sealed class RunCommandTool : ToolBase
{
    public const int MaxCommandChars = 4000;

    /// <summary>同时执行的命令上限（docs/adr/0015）：允许并行（例如同时 ping 两个地址），但不能无限多。</summary>
    public const int MaxConcurrent = 3;

    private readonly CommandRunner _runner;
    private readonly SemaphoreSlim _busy = new(MaxConcurrent, MaxConcurrent);

    public RunCommandTool(ExecutorContext ctx)
        : base(
            "run_command",
            $"在服务器上执行一条命令（{(OperatingSystem.IsWindows() ? "Windows PowerShell，出错即停止" : "/bin/sh")}）。" +
            "调用后不会马上执行：运维在界面上看到完整命令并确认后才执行，执行结果会再告诉你。" +
            "用来做专用工具做不到的事：变更（例如结束并重新拉起一个不是服务的程序），或者查看只读工具查不到的信息（例如 ipconfig、route print、netstat）。" +
            "启停服务用 service_control；只读工具能查到的信息用只读工具查，它们不需要确认。运维让你执行某条命令时，直接用它提出来。" +
            "命令要一次写完整、不能等待交互输入，多步操作写在同一条命令里，" +
            $"超过 {ctx.Options.ChangeTimeoutSeconds} 秒会被终止。" +
            (OperatingSystem.IsWindows()
                ? "启动常驻程序用 Start-Process（带 -WorkingDirectory），不要直接运行它，否则命令会一直等到超时。"
                : "启动常驻程序用 setsid nohup 程序 >/dev/null 2>&1 &，否则命令会一直等到超时。"),
            Schema.Object(
                new Prop("command", "string", "要执行的完整命令。会原样显示给运维确认", Required: true),
                new Prop("reason", "string", "为什么要这样做：根据什么证据判断能解决问题，对现场有什么影响。会显示给运维确认", Required: true)),
            RiskLevel.Change)
    {
        _runner = new CommandRunner(TimeSpan.FromSeconds(ctx.Options.ChangeTimeoutSeconds));
    }

    public override async Task<string> ExecuteAsync(JsonObject args, CancellationToken ct)
    {
        string command = Args.Required(args, "command");
        if (command.Length > MaxCommandChars)
        {
            throw new ToolException($"命令太长（超过 {MaxCommandChars} 个字符），请拆小或写得更精简。");
        }

        if (command.Contains('\0'))
        {
            throw new ToolException("命令里不能有空字符。");
        }

        if (!await _busy.WaitAsync(0, ct))
        {
            throw new ToolDeniedException($"已经有 {MaxConcurrent} 条命令正在执行，请等其中一条结束或中止后再试。");
        }

        try
        {
            Log.Info($"执行运维确认的命令：{command}");
            CommandResult result = OperatingSystem.IsWindows()
                ? await _runner.PowerShellScriptAsync("$ErrorActionPreference='Stop'\n" + command, ct)
                : await _runner.RunAsync("/bin/sh", new[] { "-c", command }, ct);
            if (result.TimedOut || result.ExitCode != 0)
            {
                string hint = Environment.IsPrivilegedProcess
                    ? ""
                    : "\n[提示] 执行器当前不是以" + (OperatingSystem.IsWindows() ? "管理员身份" : " root ") + "运行，失败可能是权限不足。";
                throw new ToolException($"命令执行失败：\n{result.Combined()}{hint}");
            }

            return "命令执行完毕：\n" + result.Combined();
        }
        finally
        {
            _busy.Release();
        }
    }
}
