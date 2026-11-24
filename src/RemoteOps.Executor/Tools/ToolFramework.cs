using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using RemoteOps.Protocol;

namespace RemoteOps.Executor.Tools;

public interface ITool
{
    ToolDefinition Definition { get; }
    Task<string> ExecuteAsync(JsonObject args, CancellationToken ct);
}

public abstract class ToolBase : ITool
{
    protected ToolBase(string name, string description, JsonObject parameters, RiskLevel risk = RiskLevel.ReadOnly) =>
        Definition = new ToolDefinition { Name = name, Description = description, Parameters = parameters, Risk = risk };

    public ToolDefinition Definition { get; }

    public abstract Task<string> ExecuteAsync(JsonObject args, CancellationToken ct);
}

/// <summary>工具参数的一项。</summary>
public sealed record Prop(string Name, string Type, string Description, bool Required = false, string[]? Enum = null);

/// <summary>生成 function calling 用的 JSON Schema。</summary>
public static class Schema
{
    public static JsonObject Object(params Prop[] props)
    {
        var properties = new JsonObject();
        var required = new JsonArray();
        foreach (Prop p in props)
        {
            var o = new JsonObject { ["type"] = p.Type, ["description"] = p.Description };
            if (p.Enum is { Length: > 0 })
            {
                var values = new JsonArray();
                foreach (string v in p.Enum)
                {
                    values.Add(v);
                }

                o["enum"] = values;
            }

            properties[p.Name] = o;
            if (p.Required)
            {
                required.Add(p.Name);
            }
        }

        return new JsonObject { ["type"] = "object", ["properties"] = properties, ["required"] = required };
    }
}

/// <summary>从 agent 传来的参数里取值。模型偶尔会把数字写成字符串，这里一并兼容。</summary>
public static class Args
{
    public static string? Str(JsonObject args, string name)
    {
        JsonNode? node = args[name];
        if (node is null)
        {
            return null;
        }

        if (node is JsonValue value && value.TryGetValue(out string? s))
        {
            return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        }

        return node.ToJsonString();
    }

    public static string Required(JsonObject args, string name) =>
        Str(args, name) ?? throw new ToolException($"缺少必填参数 {name}");

    public static int Int(JsonObject args, string name, int defaultValue, int min, int max)
    {
        int result = defaultValue;
        if (args[name] is JsonValue value)
        {
            if (value.TryGetValue(out int i))
            {
                result = i;
            }
            else if (value.TryGetValue(out double d))
            {
                result = (int)d;
            }
            else if (value.TryGetValue(out string? s) && int.TryParse(s, out int parsed))
            {
                result = parsed;
            }
        }

        return Math.Clamp(result, min, max);
    }

    public static int? OptionalInt(JsonObject args, string name, int min, int max) =>
        args[name] is null ? null : Int(args, name, min, min, max);

    public static string OneOf(JsonObject args, string name, string defaultValue, params string[] allowed)
    {
        string value = (Str(args, name) ?? defaultValue).ToLowerInvariant();
        return allowed.Contains(value) ? value : throw new ToolException($"参数 {name} 只能是：{string.Join("、", allowed)}");
    }
}

/// <summary>
/// 名称类参数的白名单校验，保证拼进命令或脚本时不可能注入。
/// 不允许以 - 开头：否则会被命令当成选项，例如服务名 "-Hroot@host" 会让 systemctl 通过 SSH 查询另一台主机。
/// 允许中间出现 $（SQL Server 命名实例的服务名是 MSSQL$实例名），它在 PowerShell 单引号字符串和参数列表里都没有特殊含义。
/// 结尾用 \z 而不是 $：$ 会匹配末尾换行符之前的位置，"nginx\n" 也能通过。
/// </summary>
public static class Validate
{
    private static readonly Regex NameRegex = new(@"^[A-Za-z0-9_.@][A-Za-z0-9_.@$\-]{0,127}\z", RegexOptions.Compiled);
    private static readonly Regex SourceRegex = new(@"^[A-Za-z0-9_.@][A-Za-z0-9_.@$\- ]{0,127}\z", RegexOptions.Compiled);

    public static string Name(string value, string what) =>
        NameRegex.IsMatch(value) ? value : throw new ToolException($"{what}包含不允许的字符：{value}");

    public static bool IsName(string? value) => value is not null && NameRegex.IsMatch(value);

    public static string Source(string value, string what) =>
        SourceRegex.IsMatch(value) ? value : throw new ToolException($"{what}包含不允许的字符：{value}");
}

/// <summary>
/// 工具注册表：检查工具是否存在、风险等级是否允许，执行后统一脱敏、截断、写审计。
/// 这是现场的安全边界，云端说什么都要先过这里。
/// </summary>
public sealed class ToolRegistry
{
    private readonly Dictionary<string, ITool> _tools;
    private readonly Redactor _redactor;
    private readonly int _maxOutputChars;
    private readonly AuditLog _audit;
    private readonly bool _allowAutoApproved;

    public ToolRegistry(IEnumerable<ITool> tools, Redactor redactor, int maxOutputChars, AuditLog audit, bool allowAutoApproved = true)
    {
        _tools = tools.ToDictionary(t => t.Definition.Name, StringComparer.Ordinal);
        _redactor = redactor;
        _maxOutputChars = maxOutputChars;
        _audit = audit;
        _allowAutoApproved = allowAutoApproved;
    }

    public List<ToolDefinition> Definitions => _tools.Values.Select(t => t.Definition).ToList();

    /// <summary>是不是变更类工具。变更不占只读调用的并发名额，各自限制并发（见 ExecutorClient）。</summary>
    public bool IsChange(string? tool) =>
        tool is not null && _tools.TryGetValue(tool, out ITool? t) && t.Definition.Risk != RiskLevel.ReadOnly;

    public async Task<Envelope> ExecuteAsync(Envelope call, CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        string status;
        string output;

        if (call.Tool is null || !_tools.TryGetValue(call.Tool, out ITool? tool))
        {
            status = ToolStatus.Denied;
            output = $"未知工具：{call.Tool}";
        }
        else if (tool.Definition.Risk != RiskLevel.ReadOnly && ApprovalCheck.Check(call, _allowAutoApproved) is { } rejected)
        {
            // 变更必须带运维的确认（docs/adr/0010）：agent 自己调用时没有确认，一律拒绝。
            status = ToolStatus.Denied;
            output = rejected;
        }
        else
        {
            try
            {
                output = await tool.ExecuteAsync(call.Args ?? new JsonObject(), ct);
                status = ToolStatus.Ok;
            }
            catch (ToolDeniedException ex)
            {
                status = ToolStatus.Denied;
                output = ex.Message;
            }
            catch (ToolException ex)
            {
                status = ToolStatus.Error;
                output = ex.Message;
            }
            catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
            {
                // 运维中止（或连接断开）。命令已经结束，带回中止前的输出，方便判断做到了哪一步。
                status = ToolStatus.Cancelled;
                output = "已中止，进程已结束。";
                if (ex is CommandCancelledException { Partial: var partial }
                    && (partial.StdOut.Trim().Length > 0 || partial.StdErr.Trim().Length > 0))
                {
                    output += "中止前的输出：\n" + partial.StdOut.TrimEnd()
                              + (partial.StdErr.Trim().Length > 0 ? "\n[stderr] " + partial.StdErr.TrimEnd() : "");
                }
            }
            catch (Exception ex)
            {
                status = ToolStatus.Error;
                output = $"{ex.GetType().Name}: {ex.Message}";
            }
        }

        try
        {
            output = Redactor.Truncate(_redactor.Apply(output), _maxOutputChars);
        }
        catch (Exception ex)
        {
            Log.Warn($"脱敏失败，丢弃输出：{ex.Message}");
            status = ToolStatus.Error;
            output = "[脱敏处理失败，为安全起见已丢弃本次输出]";
        }

        stopwatch.Stop();
        _audit.Write(new
        {
            time = DateTimeOffset.Now,
            callId = call.CallId,
            tool = call.Tool,
            args = call.Args,
            approvedBy = call.Approval?.By,
            autoApproved = call.Approval?.Auto == true ? true : (bool?)null,
            caseId = call.Approval?.CaseId,
            status,
            durationMs = stopwatch.ElapsedMilliseconds,
            outputChars = output.Length,
        });

        return new Envelope
        {
            Type = MessageTypes.ToolResult,
            CallId = call.CallId,
            Status = status,
            Output = output,
            DurationMs = stopwatch.ElapsedMilliseconds,
        };
    }
}

public static class ToolFactory
{
    public static ToolRegistry Create(ExecutorContext ctx)
    {
        var tools = new List<ITool>
        {
            new SystemOverviewTool(ctx),
            new ListServicesTool(ctx),
            new ServiceStatusTool(ctx),
            new TopProcessesTool(),
            new SystemEventsTool(ctx),
            new ListFilesTool(ctx),
            new ReadFileTool(ctx),
            new SearchLogsTool(ctx),
            new ListDevicesTool(ctx),
            new PingTool(ctx),
            new CheckPortTool(ctx),
            new ModbusReadTool(ctx),
            // 数据库工具始终提供：没有可用的库时，db_list 会告诉 agent 该怎么配置，而不是让 agent 以为自己没有查库的能力。
            new DbListTool(ctx),
            new DbSchemaTool(ctx),
            new DbQueryTool(ctx),
            new DbTemplateTool(ctx),
        };

        // 变更工具默认提供（运维确认后才执行）；现场不允许任何变更时用 allowChanges: false 关掉，agent 就看不到它。
        if (ctx.Options.AllowChanges)
        {
            tools.Add(new ServiceControlTool(ctx));

            // 任意命令（docs/adr/0012）：同样要运维确认，可以用 allowShell: false 单独关掉。
            if (ctx.Options.AllowShell)
            {
                tools.Add(new RunCommandTool(ctx));
            }
        }

        return new ToolRegistry(
            tools,
            new Redactor(ctx.Options.ExtraRedactions),
            ctx.Options.MaxOutputChars,
            new AuditLog(ctx.Options.Resolve(ctx.Options.AuditLogFile)),
            ctx.Options.AllowAutoApprovedCommands);
    }
}
