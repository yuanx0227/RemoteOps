using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using RemoteOps.Cloud.Data;
using RemoteOps.Protocol;

namespace RemoteOps.Cloud;

/// <summary>运维允许某类只读诊断命令在这个 case 里不再询问（docs/adr/0018）。</summary>
public sealed record CommandGrant(string Kind, int UserId, string DisplayName, DateTime At);

/// <summary>
/// 每个 case 的「不再询问」记录（docs/adr/0018）。只在内存里：云端重启、结案后就没了，宁可多问一次。
/// 类别由 <see cref="DiagnosticCommands.Classify"/> 决定（ping、tracert、nslookup……），只有只读诊断命令能加。
/// </summary>
public sealed class CommandGrantStore(CaseEventBus bus)
{
    private readonly ConcurrentDictionary<long, ConcurrentDictionary<string, CommandGrant>> _grants = new();

    /// <summary>run_command 的参数是只读诊断命令时返回类别，否则 null。</summary>
    public static string? KindOf(string tool, JsonObject? args) =>
        tool == "run_command" && args?["command"] is JsonValue v && v.TryGetValue(out string? command)
            ? DiagnosticCommands.Classify(command)
            : null;

    public static string? KindOf(ChangeRequest c) => KindOf(c.Tool, JsonNode.Parse(c.Args) as JsonObject);

    public void Grant(long caseId, string kind, User by)
    {
        _grants.GetOrAdd(caseId, _ => new())[kind] = new CommandGrant(kind, by.Id, by.DisplayName, DateTime.UtcNow);
        bus.Publish(caseId);
    }

    public bool Revoke(long caseId, string kind)
    {
        bool removed = _grants.TryGetValue(caseId, out var map) && map.TryRemove(kind, out _);
        if (removed)
        {
            bus.Publish(caseId);
        }

        return removed;
    }

    public CommandGrant? Find(long caseId, string? kind) =>
        kind is not null && _grants.TryGetValue(caseId, out var map) && map.TryGetValue(kind, out CommandGrant? g) ? g : null;

    public IReadOnlyList<CommandGrant> List(long caseId) =>
        _grants.TryGetValue(caseId, out var map) ? map.Values.OrderBy(g => g.At).ToList() : Array.Empty<CommandGrant>();

    public void Clear(long caseId) => _grants.TryRemove(caseId, out _);
}
