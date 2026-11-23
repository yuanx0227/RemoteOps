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

/// <summary>
/// 运维人员对一次变更的确认，由云端签名（见 <see cref="ApprovalCrypto"/> 和 docs/adr/0010）。
/// 签名覆盖除 Signature 以外的所有字段；执行器验签后还要核对站点、调用 ID、工具和参数与这次调用一致。
/// </summary>
public sealed class Approval
{
    public string SiteId { get; set; } = "";
    public string CallId { get; set; } = "";
    public long CaseId { get; set; }
    public string Tool { get; set; } = "";

    /// <summary>批准的参数（JSON 文本）。执行器要求它和调用里的 args 完全一致。</summary>
    public string Args { get; set; } = "{}";

    /// <summary>批准人的用户名。</summary>
    public string By { get; set; } = "";

    public DateTimeOffset At { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>ECDSA P-256 / SHA-256 签名（IEEE P1363 格式），Base64。</summary>
    public string? Signature { get; set; }
}

/// <summary>云端与执行器之间传递的所有消息都用这一个信封，按 Type 区分。</summary>
public sealed class Envelope
{
    public string Type { get; set; } = "";

    // hello（执行器 → 云端）
    public string? SiteId { get; set; }
    public string? Token { get; set; }
    public string? ExecutorVersion { get; set; }
    public string? Os { get; set; }
    public List<ToolDefinition>? Tools { get; set; }

    /// <summary>现场产品的版本号（现场版本），云端据此找到对应版本的源码。</summary>
    public string? ProductVersion { get; set; }

    /// <summary>执行器配置的审批公钥指纹；没有配置时为 null（不接受任何变更）。云端据此判断两边的密钥是否一致。</summary>
    public string? ApprovalKeyFingerprint { get; set; }

    // tool_call（云端 → 执行器）
    public string? CallId { get; set; }
    public string? Tool { get; set; }
    public JsonObject? Args { get; set; }
    public Approval? Approval { get; set; }

    // tool_result（执行器 → 云端）
    public string? Status { get; set; }
    public string? Output { get; set; }
    public long? DurationMs { get; set; }

    // error 等
    public string? Message { get; set; }
}

public static class MessageTypes
{
    public const string Hello = "hello";
    public const string HelloAck = "hello_ack";
    public const string ToolCall = "tool_call";
    public const string ToolResult = "tool_result";
    public const string Ping = "ping";
    public const string Pong = "pong";
    public const string Error = "error";
}

public static class ToolStatus
{
    public const string Ok = "ok";
    public const string Error = "error";
    public const string Denied = "denied";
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
