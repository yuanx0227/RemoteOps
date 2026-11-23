using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using RemoteOps.Cloud.Data;
using RemoteOps.Protocol;

namespace RemoteOps.Cloud;

/// <summary>写 case 事件并通知正在看这个 case 的 Web 端。事件同时是审计记录。</summary>
public sealed class CaseEventWriter(IDbContextFactory<AppDb> dbFactory, CaseEventBus bus)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public async Task EmitAsync(long caseId, string kind, object data)
    {
        await using (AppDb db = await dbFactory.CreateDbContextAsync())
        {
            db.CaseEvents.Add(new CaseEvent { CaseId = caseId, Kind = kind, Data = JsonSerializer.Serialize(data, Json) });
            await db.SaveChangesAsync();
        }

        bus.Publish(caseId);
    }
}

/// <summary>站点现在能不能做变更。</summary>
public static class ChangeAvailability
{
    public const string Enabled = "enabled";

    /// <summary>执行器不在线。</summary>
    public const string Offline = "offline";

    /// <summary>执行器没有配置审批公钥或可重启的服务。</summary>
    public const string Off = "off";

    /// <summary>执行器配置的公钥和云端的不一致，发过去也会被拒绝。</summary>
    public const string Mismatch = "mismatch";

    public static string Of(ExecutorConnection? connection, ApprovalSigner signer) =>
        connection is null ? Offline
        : connection.ApprovalKeyFingerprint is null || !connection.Tools.Any(t => t.Risk == RiskLevel.Change) ? Off
        : connection.ApprovalKeyFingerprint == signer.Fingerprint ? Enabled
        : Mismatch;

    public static string Explain(string state) => state switch
    {
        Offline => "站点执行器不在线。",
        Off => "这个站点的执行器没有启用变更（executor.json 里没有配置 changes）。",
        Mismatch => "执行器配置的审批公钥和云端不一致，请把「站点管理」里的审批公钥更新到执行器的 executor.json。",
        _ => "",
    };
}

/// <summary>变更请求的记录：agent 提出、运维拒绝、过期，以及把这些结果在下一轮告诉 agent（docs/adr/0010）。</summary>
public sealed class ChangeStore(IDbContextFactory<AppDb> dbFactory, CaseEventWriter events, CloudOptions options)
{
    /// <summary>一个 case 里同时等待确认的请求上限，防止 agent 一口气提一堆。</summary>
    public const int MaxPendingPerCase = 3;

    /// <summary>agent 调用变更工具时：记一条待确认的请求，告诉 agent 等待。返回给 agent 的工具结果。</summary>
    public async Task<(string Status, string Output)> RequestAsync(long caseId, Site site, int userId, string tool, JsonObject args, CancellationToken ct)
    {
        string? reason = args["reason"] is JsonValue v && v.TryGetValue(out string? r) && !string.IsNullOrWhiteSpace(r) ? r.Trim() : null;
        if (reason is null)
        {
            return (ToolStatus.Error, "[error] 请在 reason 里写清为什么要做这个变更（依据什么证据），再重新提交。");
        }

        await ExpireStaleAsync(ct);
        await using AppDb db = await dbFactory.CreateDbContextAsync(ct);
        List<ChangeRequest> pending = await db.ChangeRequests
            .Where(c => c.CaseId == caseId && c.Status == ChangeStatus.Pending)
            .ToListAsync(ct);
        ChangeRequest? same = pending.FirstOrDefault(p => p.Tool == tool && SameTarget(p.Args, args));
        if (same is not null)
        {
            return (ToolStatus.Ok, $"变更请求 #{same.Id} 已经提交过，正在等待运维确认，不要重复提交。");
        }

        if (pending.Count >= MaxPendingPerCase)
        {
            return (ToolStatus.Denied, $"[denied] 已经有 {pending.Count} 个变更请求在等待确认，请等运维处理后再提。");
        }

        var request = new ChangeRequest
        {
            CaseId = caseId,
            SiteId = site.Id,
            Tool = tool,
            Args = args.ToJsonString(),
            Reason = reason,
            RequestedById = userId,
        };
        db.ChangeRequests.Add(request);
        await db.SaveChangesAsync(ct);
        await events.EmitAsync(caseId, CaseEventKind.Change, Dto(request, null));

        return (ToolStatus.Ok,
            $"已提交变更请求 #{request.Id}，等待运维在界面上确认（{options.ChangeRequestTtlMinutes} 分钟内有效），现在还没有执行。" +
            "请在回答里用一两句话说明要做什么、为什么、对现场有什么影响，不要说已经执行。运维确认后你会收到执行结果。");
    }

    public async Task<string?> RejectAsync(long caseId, long id, int userId)
    {
        await using AppDb db = await dbFactory.CreateDbContextAsync();
        DateTime now = DateTime.UtcNow;
        int changed = await db.ChangeRequests
            .Where(c => c.Id == id && c.CaseId == caseId && c.Status == ChangeStatus.Pending)
            .ExecuteUpdateAsync(s => s
                .SetProperty(c => c.Status, ChangeStatus.Rejected)
                .SetProperty(c => c.DecidedById, userId)
                .SetProperty(c => c.DecidedAt, now)
                .SetProperty(c => c.FinishedAt, now));
        if (changed == 0)
        {
            return "这个变更请求已经处理过了，或者已经过期。";
        }

        await EmitLatestAsync(id);
        return null;
    }

    /// <summary>超过有效期没人确认的请求作废。</summary>
    public Task ExpireStaleAsync(CancellationToken ct)
    {
        DateTime threshold = DateTime.UtcNow.AddMinutes(-options.ChangeRequestTtlMinutes);
        return ExpireWhereAsync(c => c.Status == ChangeStatus.Pending && c.RequestedAt < threshold, ct);
    }

    /// <summary>结案时作废这个 case 里所有待确认的请求。</summary>
    public Task ExpireCaseAsync(long caseId) =>
        ExpireWhereAsync(c => c.CaseId == caseId && c.Status == ChangeStatus.Pending, CancellationToken.None);

    private async Task ExpireWhereAsync(System.Linq.Expressions.Expression<Func<ChangeRequest, bool>> filter, CancellationToken ct)
    {
        List<long> ids;
        await using (AppDb db = await dbFactory.CreateDbContextAsync(ct))
        {
            ids = await db.ChangeRequests.Where(filter).Select(c => c.Id).ToListAsync(ct);
        }

        foreach (long id in ids)
        {
            await using AppDb db = await dbFactory.CreateDbContextAsync(ct);
            DateTime now = DateTime.UtcNow;
            int changed = await db.ChangeRequests.Where(c => c.Id == id && c.Status == ChangeStatus.Pending)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, ChangeStatus.Expired).SetProperty(c => c.FinishedAt, now), ct);
            if (changed > 0)
            {
                await EmitLatestAsync(id);
            }
        }
    }

    /// <summary>
    /// 还没告诉 agent 的结果（被拒绝、过期、执行完但没能自动开一轮验证的），拼成一段说明放在下一轮问题的前面，并标记为已告知。
    /// </summary>
    public async Task<string> TakeNoticesAsync(long caseId, CancellationToken ct)
    {
        await using AppDb db = await dbFactory.CreateDbContextAsync(ct);
        List<ChangeRequest> list = await db.ChangeRequests.Include(c => c.DecidedBy)
            .Where(c => c.CaseId == caseId && !c.Notified
                        && c.Status != ChangeStatus.Pending && c.Status != ChangeStatus.Approved)
            .OrderBy(c => c.Id)
            .ToListAsync(ct);
        if (list.Count == 0)
        {
            return "";
        }

        foreach (ChangeRequest c in list)
        {
            c.Notified = true;
        }

        await db.SaveChangesAsync(ct);
        return string.Join("\n\n", list.Select(Notice)) + "\n\n";
    }

    /// <summary>给 agent 看的结果说明。</summary>
    public static string Notice(ChangeRequest c)
    {
        string what = $"变更请求 #{c.Id}（{Describe(c)}）";
        string by = c.DecidedBy?.DisplayName ?? "运维";
        return c.Status switch
        {
            ChangeStatus.Rejected => $"[系统消息] {by} 拒绝了{what}，没有执行。",
            ChangeStatus.Expired => $"[系统消息] {what}没有人确认，已作废，没有执行。",
            ChangeStatus.Executed => $"[系统消息] {by} 确认后执行了{what}。执行器返回：\n{c.Output}\n" +
                                     "请用只读工具验证问题是否已经解决（服务状态、日志、数据是否恢复），用一两句话告诉运维结果；没有恢复就继续排查。",
            ChangeStatus.Denied => $"[系统消息] {by} 确认了{what}，但现场执行器拒绝执行：\n{c.Output}\n" +
                                   "请根据原因告诉运维接下来怎么办，不要重复提交同样的变更。",
            _ => $"[系统消息] {by} 确认了{what}，但执行失败：\n{c.Output}\n请分析失败原因，告诉运维接下来怎么办。",
        };
    }

    /// <summary>一句话描述变更，例如「restart_service collector」。理由不算在内。</summary>
    public static string Describe(ChangeRequest c)
    {
        JsonObject args = JsonNode.Parse(c.Args) as JsonObject ?? new JsonObject();
        args.Remove("reason");
        string values = string.Join(" ", args.Select(kv => kv.Value is JsonValue v && v.TryGetValue(out string? s) ? s : kv.Value?.ToJsonString()));
        return $"{c.Tool} {values}".Trim();
    }

    /// <summary>把请求的当前状态记成一条 case 事件，Web 端据此刷新确认卡片。</summary>
    public async Task EmitLatestAsync(long id)
    {
        ChangeRequest c;
        await using (AppDb db = await dbFactory.CreateDbContextAsync())
        {
            c = await db.ChangeRequests.AsNoTracking().Include(x => x.DecidedBy).FirstAsync(x => x.Id == id);
        }

        await events.EmitAsync(c.CaseId, CaseEventKind.Change, Dto(c, c.DecidedBy?.DisplayName));
    }

    public object Dto(ChangeRequest c, string? decidedBy) => new
    {
        c.Id,
        c.Tool,
        args = JsonNode.Parse(c.Args),
        summary = Describe(c),
        c.Reason,
        c.Status,
        c.RequestedAt,
        expiresAt = c.RequestedAt.AddMinutes(options.ChangeRequestTtlMinutes),
        decidedBy,
        c.DecidedAt,
        c.CallId,
        c.Output,
        c.FinishedAt,
    };

    /// <summary>除了理由以外参数都相同，就是同一个变更。</summary>
    private static bool SameTarget(string storedArgs, JsonObject args)
    {
        JsonObject a = JsonNode.Parse(storedArgs) as JsonObject ?? new JsonObject();
        var b = (JsonObject)args.DeepClone();
        a.Remove("reason");
        b.Remove("reason");
        return JsonNode.DeepEquals(a, b);
    }
}

/// <summary>运维确认变更后：签名、下发、记录结果，再开一轮让 agent 验证（docs/adr/0010）。</summary>
public sealed class ChangeService(
    IDbContextFactory<AppDb> dbFactory,
    ExecutorHub hub,
    ApprovalSigner signer,
    CloudOptions options,
    ChangeStore store,
    CaseService cases,
    ILogger<ChangeService> logger)
{
    private readonly ConcurrentDictionary<long, byte> _executing = new();

    /// <summary>这个 case 是否有变更正在执行。执行期间不能追问，免得 agent 在结果出来之前又做别的判断。</summary>
    public bool IsExecuting(long caseId) => _executing.ContainsKey(caseId);

    /// <summary>确认并开始执行。返回 null 表示已开始执行，否则返回不能执行的原因。调用方负责检查站点权限和审批权限。</summary>
    public async Task<string?> ApproveAsync(long caseId, long id, User approver)
    {
        if (cases.IsRunning(caseId))
        {
            return "agent 正在排查，请等它答完再确认。";
        }

        await store.ExpireStaleAsync(CancellationToken.None);
        ChangeRequest? request;
        Site? site;
        await using (AppDb db = await dbFactory.CreateDbContextAsync())
        {
            request = await db.ChangeRequests.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id && c.CaseId == caseId);
            Case? @case = await db.Cases.AsNoTracking().Include(c => c.Site).FirstOrDefaultAsync(c => c.Id == caseId);
            if (request is null || @case is null)
            {
                return "找不到这个变更请求。";
            }

            if (@case.Status == CaseStatus.Closed)
            {
                return "case 已结案，不能再执行变更。";
            }

            site = @case.Site!;
        }

        if (request.Status != ChangeStatus.Pending)
        {
            return request.Status == ChangeStatus.Expired ? "这个变更请求已经过期，请让 agent 重新提出。" : "这个变更请求已经处理过了。";
        }

        ExecutorConnection? connection = hub.Get(site.SiteId);
        string state = ChangeAvailability.Of(connection, signer);
        if (state != ChangeAvailability.Enabled)
        {
            return ChangeAvailability.Explain(state);
        }

        if (!connection!.Tools.Any(t => t.Name == request.Tool && t.Risk == RiskLevel.Change))
        {
            return $"执行器现在不提供 {request.Tool}（现场的本地策略可能改过），不能执行。";
        }

        if (!_executing.TryAdd(caseId, 0))
        {
            return "这个 case 里已经有一个变更正在执行。";
        }

        string callId = ExecutorHub.NewCallId();
        try
        {
            await using AppDb db = await dbFactory.CreateDbContextAsync();
            DateTime now = DateTime.UtcNow;
            int changed = await db.ChangeRequests.Where(c => c.Id == id && c.Status == ChangeStatus.Pending)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(c => c.Status, ChangeStatus.Approved)
                    .SetProperty(c => c.DecidedById, approver.Id)
                    .SetProperty(c => c.DecidedAt, now)
                    .SetProperty(c => c.CallId, callId));
            if (changed == 0)
            {
                _executing.TryRemove(caseId, out _);
                return "这个变更请求已经处理过了。";
            }
        }
        catch
        {
            _executing.TryRemove(caseId, out _);
            throw;
        }

        await store.EmitLatestAsync(id);
        logger.LogInformation("{User} 确认了变更 #{Id}：站点 {Site} {Tool} {Args}", approver.Username, id, site.SiteId, request.Tool, request.Args);
        _ = Task.Run(() => ExecuteAsync(request, site, callId, approver));
        return null;
    }

    private async Task ExecuteAsync(ChangeRequest request, Site site, string callId, User approver)
    {
        string status;
        string output;
        try
        {
            var args = (JsonObject)JsonNode.Parse(request.Args)!;
            Approval approval = signer.Sign(site.SiteId, callId, request.CaseId, request.Tool, args, approver.Username, DateTimeOffset.UtcNow);
            Envelope result = await hub.CallToolAsync(
                site.SiteId, callId, request.Tool, args, approval, TimeSpan.FromSeconds(options.ChangeToolTimeoutSeconds), CancellationToken.None);
            status = result.Status switch
            {
                ToolStatus.Ok => ChangeStatus.Executed,
                ToolStatus.Denied => ChangeStatus.Denied,
                _ => ChangeStatus.Failed,
            };
            output = result.Output ?? "";
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "执行变更 #{Id} 出错", request.Id);
            status = ChangeStatus.Failed;
            output = "云端出错：" + ex.Message;
        }

        try
        {
            await using (AppDb db = await dbFactory.CreateDbContextAsync())
            {
                DateTime now = DateTime.UtcNow;
                // 先标记为已告知，免得下面开的那一轮又把它当成未告知的结果重复带上。
                await db.ChangeRequests.Where(c => c.Id == request.Id).ExecuteUpdateAsync(s => s
                    .SetProperty(c => c.Status, status)
                    .SetProperty(c => c.Output, output)
                    .SetProperty(c => c.FinishedAt, now)
                    .SetProperty(c => c.Notified, true));
            }

            logger.LogInformation("变更 #{Id} 执行结果：{Status}", request.Id, status);
            await store.EmitLatestAsync(request.Id);
        }
        finally
        {
            _executing.TryRemove(request.CaseId, out _);
        }

        // 把结果交给 agent 验证。agent 恰好在跑（运维刚好追问了）时开不了新一轮，就留到下一次提问时告诉它。
        ChangeRequest done;
        await using (AppDb db = await dbFactory.CreateDbContextAsync())
        {
            done = await db.ChangeRequests.AsNoTracking().Include(c => c.DecidedBy).FirstAsync(c => c.Id == request.Id);
        }

        bool started = false;
        try
        {
            started = await cases.AskAsync(request.CaseId, approver.Id, ChangeStore.Notice(done), changeId: request.Id);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "变更 #{Id} 执行后开始验证失败", request.Id);
        }

        if (!started)
        {
            await using AppDb db = await dbFactory.CreateDbContextAsync();
            await db.ChangeRequests.Where(c => c.Id == request.Id).ExecuteUpdateAsync(s => s.SetProperty(c => c.Notified, false));
        }
    }
}
