using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace RemoteOps.Protocol;

/// <summary>工具风险等级。禁止级的能力不会在执行器里实现，所以这里没有对应的值。</summary>
public enum RiskLevel
{
    /// <summary>只读：agent 可以自行调用。</summary>
    ReadOnly,

    /// <summary>变更：必须带运维人员的确认（approval）才会执行。</summary>
    Change,
}

/// <summary>执行器向云端声明的一个工具。</summary>
public sealed class ToolDefinition
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";

    /// <summary>参数的 JSON Schema（与 OpenAI 兼容的 function calling 格式一致）。</summary>
    public JsonObject Parameters { get; set; } = new();

    public RiskLevel Risk { get; set; } = RiskLevel.ReadOnly;
}

/// <summary>运维对一次变更的确认（docs/adr/0010）。云端只在运维点了「执行」之后才附上；执行器要求它和这次调用对得上。</summary>
public sealed class Approval
{
    public string CallId { get; set; } = "";
    public string Tool { get; set; } = "";
    public long CaseId { get; set; }

    /// <summary>确认人的用户名，执行器写进本地审计。</summary>
    public string By { get; set; } = "";

    /// <summary>
    /// 不是这一条单独确认的：By 之前确认过同类的只读诊断命令，并允许这个 case 里不再询问（docs/adr/0018）。
    /// 执行器只对 DiagnosticCommands 认可的命令接受，现场也可以用 allowAutoApprovedCommands: false 关掉。
    /// </summary>
    public bool Auto { get; set; }

    public DateTimeOffset At { get; set; }
}

/// <summary>云端与执行器之间传递的所有消息都用这一个信封，按 Type 区分。</summary>
public sealed class Envelope
{
    public string Type { get; set; } = "";

    // hello（执行器 → 云端）。云端按 Token 识别站点；Token 为空表示还没接入，进入待接入（docs/adr/0014）。
    // hello_ack 和 enrolled 里，云端用 SiteId 告诉执行器它属于哪个站点。
    public string? SiteId { get; set; }
    public string? Token { get; set; }

    /// <summary>执行器所在机器的主机名，待接入时给管理员辨认是哪台机器。</summary>
    public string? Hostname { get; set; }
    public string? ExecutorVersion { get; set; }
    public string? Os { get; set; }
    public List<ToolDefinition>? Tools { get; set; }

    /// <summary>现场产品的版本号（现场版本），云端据此找到对应版本的源码。</summary>
    public string? ProductVersion { get; set; }

    // tool_call（云端 → 执行器）
    public string? CallId { get; set; }
    public string? Tool { get; set; }
    public JsonObject? Args { get; set; }
    public Approval? Approval { get; set; }

    // tool_result（执行器 → 云端）
    public string? Status { get; set; }
    public string? Output { get; set; }
    public long? DurationMs { get; set; }

    // enroll_pending（云端 → 执行器）：云端生成的配对码，执行器显示出来，管理员接入时要输入它。
    public string? PairingCode { get; set; }

    // error、hello_ack / enrolled 里的站点名称等
    public string? Message { get; set; }
}

public static class MessageTypes
{
    public const string Hello = "hello";
    public const string HelloAck = "hello_ack";
    public const string ToolCall = "tool_call";
    public const string ToolResult = "tool_result";

    /// <summary>运维中止一个正在执行的调用（云端 → 执行器，带 CallId）。执行器结束它，照常回一个 cancelled 的结果。</summary>
    public const string Cancel = "cancel";
    public const string Ping = "ping";
    public const string Pong = "pong";
    public const string Error = "error";

    /// <summary>令牌不对或站点不存在。用接入得到的令牌时，执行器据此回到待接入。</summary>
    public const string Unauthorized = "unauthorized";

    /// <summary>没有令牌的执行器已登记为待接入，等管理员在 Web 端接入。</summary>
    public const string EnrollPending = "enroll_pending";

    /// <summary>管理员已接入：带上站点和令牌，执行器保存后用令牌重连。</summary>
    public const string Enrolled = "enrolled";

    /// <summary>管理员拒绝了接入（或配对码错误次数过多）。</summary>
    public const string EnrollRejected = "enroll_rejected";
}

public static class ToolStatus
{
    public const string Ok = "ok";
    public const string Error = "error";
    public const string Denied = "denied";

    /// <summary>运维中止了这次调用。</summary>
    public const string Cancelled = "cancelled";
}

public static class ProtocolJson
{
    /// <summary>协议、配置文件、审计日志共用的 JSON 设置。</summary>
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };
}
