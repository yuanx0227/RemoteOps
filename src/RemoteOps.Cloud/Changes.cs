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

/// <summary>变更请求的记录：agent 提出、运维拒绝、过期，以及把这些结果在下一轮告诉 agent（docs/adr/0010）。</summary>
public sealed class ChangeStore(IDbContextFactory<AppDb> dbFactory, CaseEventWriter events, CloudOptions options)
{
    /// <summary>一个 case 里同时等待确认的请求上限，防止 agent 一口气提一堆。</summary>
    public const int MaxPendingPerCase = 3;

    /// <summary>
    /// agent 调用变更工具时：记一条待确认的请求，告诉 agent 等待。返回给 agent 的工具结果，新建了请求时带上它的 ID。
    /// announce 为 false 时先不在界面上显示确认框（调用方要马上自动确认它，docs/adr/0018）。
    /// </summary>
    public async Task<(string Status, string Output, long? Id)> RequestAsync(
        long caseId, Site site, int userId, string tool, JsonObject args, CancellationToken ct, bool announce = true)
    {
        string? reason = args["reason"] is JsonValue v && v.TryGetValue(out string? r) && !string.IsNullOrWhiteSpace(r) ? r.Trim() : null;
        if (reason is null)
        {
            return (ToolStatus.Error, "[error] 请在 reason 里写清为什么要做这个变更（依据什么证据），再重新提交。", null);
        }

        await ExpireStaleAsync(ct);
        await using AppDb db = await dbFactory.CreateDbContextAsync(ct);
        List<ChangeRequest> pending = await db.ChangeRequests
            .Where(c => c.CaseId == caseId && c.Status == ChangeStatus.Pending)
            .ToListAsync(ct);
        ChangeRequest? same = pending.FirstOrDefault(p => p.Tool == tool && SameTarget(p.Args, args));
        if (same is not null)
        {
            return (ToolStatus.Ok, $"变更请求 #{same.Id} 已经提交过，正在等待运维确认，不要重复提交。", null);
        }

        if (pending.Count >= MaxPendingPerCase)
        {
            return (ToolStatus.Denied, $"[denied] 已经有 {pending.Count} 个变更请求在等待确认，请等运维处理后再提。", null);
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
        if (announce)
        {
            await events.EmitAsync(caseId, CaseEventKind.Change, Dto(request, null));
        }

        return (ToolStatus.Ok,
            $"已提交变更请求 #{request.Id}，等待运维在界面上确认（{options.ChangeRequestTtlMinutes} 分钟内有效），现在还没有执行。" +
            "请在回答里用一两句话说明要做什么、为什么、对现场有什么影响，不要说已经执行。运维确认后你会收到执行结果。", request.Id);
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
    /// <remarks>
    /// 运维确认后正在现场执行的变更也说一声（不标记，每轮都说），免得 agent 以为还在等确认、又提一遍（docs/adr/0015）。
    /// </remarks>
    public async Task<string> TakeNoticesAsync(long caseId, CancellationToken ct)
    {
        await using AppDb db = await dbFactory.CreateDbContextAsync(ct);
        List<ChangeRequest> list = await db.ChangeRequests.Include(c => c.DecidedBy)
            .Where(c => c.CaseId == caseId
                        && ((!c.Notified && c.Status != ChangeStatus.Pending && c.Status != ChangeStatus.Approved)
                            || c.Status == ChangeStatus.Approved))
            .OrderBy(c => c.Id)
            .ToListAsync(ct);
        if (list.Count == 0)
        {
            return "";
        }

        foreach (ChangeRequest c in list.Where(c => c.Status != ChangeStatus.Approved))
        {
            c.Notified = true;
        }

        await db.SaveChangesAsync(ct);
        return string.Join("\n\n", list.Select(Notice)) + "\n\n";
    }

    /// <summary>
    /// 执行完、要 agent 马上去验证的结果（执行成功、失败、现场拒绝）。
    /// 中止的不在内：运维中止多半是要自己接着说，等下一次提问时再告诉 agent（docs/adr/0015）。
    /// </summary>
    public static readonly string[] ResultStatuses = [ChangeStatus.Executed, ChangeStatus.Failed, ChangeStatus.Denied];

    /// <summary>取出还没告诉 agent 的执行结果并标记为已告知。调用方要先拿到这个 case 的运行权（见 CaseService），免得同一个结果被两轮带上。</summary>
    public async Task<List<ChangeRequest>> TakeResultsAsync(long caseId, CancellationToken ct)
    {
        await using AppDb db = await dbFactory.CreateDbContextAsync(ct);
        List<ChangeRequest> list = await db.ChangeRequests.Include(c => c.DecidedBy)
            .Where(c => c.CaseId == caseId && !c.Notified && ResultStatuses.Contains(c.Status))
            .OrderBy(c => c.Id)
            .ToListAsync(ct);
        foreach (ChangeRequest c in list)
        {
            c.Notified = true;
        }

        await db.SaveChangesAsync(ct);
        return list;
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
            ChangeStatus.Approved => $"[系统消息] {by} 已确认{what}，正在现场执行，结果出来后会告诉你。" +
                                     "不要重复提交它；需要它的结果才能下结论时，告诉运维等它执行完。",
            ChangeStatus.Cancelled => $"[系统消息] {what}执行到一半被中止了，没有执行完：\n{c.Output}\n" +
                                      "它可能只做了一部分。如果它会改动现场，先用只读工具确认现场当前的状态；运维没要求就不要重新提交。",
            _ => $"[系统消息] {by} 确认了{what}，但执行失败：\n{c.Output}\n请分析失败原因，告诉运维接下来怎么办。",
        };
    }

    private static readonly Dictionary<string, string> ServiceActions = new()
    {
        ["start"] = "启动",
        ["stop"] = "停止",
        ["restart"] = "重启",
    };

    /// <summary>一句话描述变更，例如「重启服务 collector」。理由不算在内。</summary>
    public static string Describe(ChangeRequest c)
    {
        JsonObject args = JsonNode.Parse(c.Args) as JsonObject ?? new JsonObject();
        if (c.Tool == "service_control" && Str(args, "action") is { } action && Str(args, "name") is { } name)
        {
            return $"{ServiceActions.GetValueOrDefault(action, action)}服务 {name}";
        }

        if (c.Tool == "run_command" && Str(args, "command") is { } command)
        {
            return $"执行命令 {command}";
        }

        args.Remove("reason");
        string values = string.Join(" ", args.Select(kv => Str(args, kv.Key) ?? kv.Value?.ToJsonString()));
        return $"{c.Tool} {values}".Trim();
    }

    private static string? Str(JsonObject args, string name) =>
        args[name] is JsonValue v && v.TryGetValue(out string? s) ? s : null;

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
        c.AutoApproved,

        // 只读诊断命令可以在确认时勾选「本 case 内不再询问」（docs/adr/0018），这里是它的类别（ping、tracert……）。
        grantable = CommandGrantStore.KindOf(c),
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

/// <summary>
/// 运维确认变更后：下发、记录结果，再开一轮让 agent 验证（docs/adr/0010）。
/// 执行期间可以追问、可以确认别的变更（同时执行），也可以中止（docs/adr/0015）。
/// </summary>
public sealed class ChangeService(
    IDbContextFactory<AppDb> dbFactory,
    ExecutorHub hub,
    CloudOptions options,
    ChangeStore store,
    CaseService cases,
    CommandGrantStore grants,
    ILogger<ChangeService> logger)
{
    /// <summary>发出中止后等执行器回结果的时间。旧版执行器不认中止、或者消息丢了时，到时间就不再等，按已中止记录。</summary>
    public static readonly TimeSpan CancelGrace = TimeSpan.FromSeconds(10);

    private sealed class Execution(long caseId, string siteId, string callId)
    {
        public long CaseId { get; } = caseId;
        public string SiteId { get; } = siteId;
        public string CallId { get; } = callId;
        public CancellationTokenSource Cts { get; } = new();

        /// <summary>中止的人；没人中止时为 null。</summary>
        public string? CancelledBy;
    }

    /// <summary>正在执行的变更，按变更请求 ID。</summary>
    private readonly ConcurrentDictionary<long, Execution> _executing = new();

    /// <summary>这个 case 是否有变更正在执行。执行期间不能结案，否则执行结果没地方交代。</summary>
    public bool IsExecuting(long caseId) => _executing.Values.Any(e => e.CaseId == caseId);

    /// <summary>
    /// 确认并开始执行。返回 null 表示已开始执行，否则返回不能执行的原因。调用方负责检查站点权限。
    /// grant：同时允许这个 case 里同类的只读诊断命令不再询问（docs/adr/0018），只有 run_command 的诊断命令可以。
    /// </summary>
    public async Task<string?> ApproveAsync(long caseId, long id, User approver, bool grant = false)
    {
        (string? error, _) = await StartAsync(caseId, id, approver, auto: false, grant);
        return error;
    }

    /// <summary>
    /// agent 提出的命令属于运维已经允许「不再询问」的类别时（docs/adr/0018），以允许的人的名义自动确认，等它执行完，
    /// 把结果直接作为工具结果返回给 agent（不另开一轮）。不符合条件或者开始不了时返回 null，调用方照常让运维确认。
    /// </summary>
    public async Task<(string Status, string Output)?> TryAutoRunAsync(long caseId, long id, CancellationToken ct)
    {
        ChangeRequest? request;
        await using (AppDb db = await dbFactory.CreateDbContextAsync(ct))
        {
            request = await db.ChangeRequests.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id && c.CaseId == caseId, ct);
        }

        string? kind = request is null ? null : CommandGrantStore.KindOf(request);
        if (grants.Find(caseId, kind) is not { } g)
        {
            return null;
        }

        User? by;
        await using (AppDb db = await dbFactory.CreateDbContextAsync(ct))
        {
            by = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == g.UserId && !u.Disabled, ct);
        }

        if (by is null)
        {
            return null;
        }

        (string? error, Task<(string Status, string Output)>? done) = await StartAsync(caseId, id, by, auto: true, grant: false);
        if (error is not null || done is null)
        {
            return null;
        }

        (string status, string output) = await done.WaitAsync(ct);
        if (status == ChangeStatus.Denied)
        {
            // 现场关掉了自动确认（allowAutoApprovedCommands: false）：撤销「不再询问」，免得 agent 重新提交又被拒。
            grants.Revoke(caseId, kind!);
            return (ToolStatus.Denied, $"[denied] 现场执行器拒绝了自动确认的命令：{output}\n已取消「不再询问」。需要的话重新提交这条命令，由运维逐条确认。");
        }

        string head = $"[自动确认] {g.DisplayName} 已允许这个 case 里的 {kind} 命令不再询问，已直接执行（变更请求 #{id}）。";
        return status == ChangeStatus.Executed
            ? (ToolStatus.Ok, $"{head}\n{output}")
            : (ToolStatus.Error, $"{head}\n执行{(status == ChangeStatus.Cancelled ? "被中止" : "失败")}：\n{output}");
    }

    private async Task<(string? Error, Task<(string Status, string Output)>? Done)> StartAsync(
        long caseId, long id, User approver, bool auto, bool grant)
    {
        await store.ExpireStaleAsync(CancellationToken.None);
        ChangeRequest? request;
        Site? site;
        await using (AppDb db = await dbFactory.CreateDbContextAsync())
        {
            request = await db.ChangeRequests.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id && c.CaseId == caseId);
            Case? @case = await db.Cases.AsNoTracking().Include(c => c.Site).FirstOrDefaultAsync(c => c.Id == caseId);
            if (request is null || @case is null)
            {
                return ("找不到这个变更请求。", null);
            }

            if (@case.Status == CaseStatus.Closed)
            {
                return ("case 已结案，不能再执行变更。", null);
            }

            site = @case.Site!;
        }

        if (request.Status != ChangeStatus.Pending)
        {
            return (request.Status == ChangeStatus.Expired ? "这个变更请求已经过期，请让 agent 重新提出。" : "这个变更请求已经处理过了。", null);
        }

        string? kind = grant ? CommandGrantStore.KindOf(request) : null;
        if (grant && kind is null)
        {
            return ("只有 ping、tracert、nslookup、ipconfig 这类只读诊断命令可以设为不再询问。", null);
        }

        ExecutorConnection? connection = hub.Get(site.SiteId);
        if (connection is null)
        {
            return ("站点执行器不在线，暂时不能执行。", null);
        }

        if (!connection.Tools.Any(t => t.Name == request.Tool && t.Risk == RiskLevel.Change))
        {
            return ("这个站点的执行器不允许这个变更（executor.json 里 allowChanges 或 allowShell 是 false），不能执行。", null);
        }

        var execution = new Execution(caseId, site.SiteId, ExecutorHub.NewCallId());
        if (!_executing.TryAdd(id, execution))
        {
            execution.Cts.Dispose();
            return ("这个变更请求已经处理过了。", null);
        }

        try
        {
            await using AppDb db = await dbFactory.CreateDbContextAsync();
            DateTime now = DateTime.UtcNow;
            int changed = await db.ChangeRequests.Where(c => c.Id == id && c.Status == ChangeStatus.Pending)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(c => c.Status, ChangeStatus.Approved)
                    .SetProperty(c => c.DecidedById, approver.Id)
                    .SetProperty(c => c.DecidedAt, now)
                    .SetProperty(c => c.CallId, execution.CallId)
                    .SetProperty(c => c.AutoApproved, auto));
            if (changed == 0)
            {
                Forget(id, execution);
                return ("这个变更请求已经处理过了。", null);
            }
        }
        catch
        {
            Forget(id, execution);
            throw;
        }

        if (kind is not null)
        {
            grants.Grant(caseId, kind, approver);
            logger.LogInformation("{User} 允许 case {CaseId} 里的 {Kind} 命令不再询问", approver.Username, caseId, kind);
        }

        await store.EmitLatestAsync(id);
        logger.LogInformation("{User} {How}了变更 #{Id}：站点 {Site} {Tool} {Args}",
            approver.Username, auto ? "自动确认" : "确认", id, site.SiteId, request.Tool, request.Args);
        Task<(string Status, string Output)> done = Task.Run(() => ExecuteAsync(request, execution, approver, auto));
        return (null, done);
    }

    /// <summary>
    /// 中止一个正在执行的变更：请执行器结束它（连同子进程），结果照常记录并显示。返回 null 表示已发出中止，否则返回原因。
    /// 调用方负责检查站点权限；能确认的人都能中止。
    /// </summary>
    public async Task<string?> CancelAsync(long caseId, long id, User by)
    {
        if (!_executing.TryGetValue(id, out Execution? execution) || execution.CaseId != caseId)
        {
            return "这个变更已经执行完了。";
        }

        if (Interlocked.CompareExchange(ref execution.CancelledBy, by.DisplayName, null) is not null)
        {
            return null; // 已经在中止了
        }

        logger.LogInformation("{User} 中止了变更 #{Id}（调用 {CallId}）", by.Username, id, execution.CallId);
        bool sent = await hub.CancelCallAsync(execution.SiteId, execution.CallId);
        // 执行器正常会马上回结果；不在线、或者是不认中止的旧版本时，过一会儿就不再等了。
        try
        {
            execution.Cts.CancelAfter(sent ? CancelGrace : TimeSpan.Zero);
        }
        catch (ObjectDisposedException)
        {
            // 恰好执行完了。
        }

        return null;
    }

    private void Forget(long id, Execution execution)
    {
        _executing.TryRemove(new KeyValuePair<long, Execution>(id, execution));
        execution.Cts.Dispose();
    }

    /// <summary>
    /// 下发、等结果、记录。auto：自动确认的（docs/adr/0018），结果由 TryAutoRunAsync 直接返回给 agent，
    /// 所以记成已告知，也不另开一轮。返回最终状态和输出。
    /// </summary>
    private async Task<(string Status, string Output)> ExecuteAsync(ChangeRequest request, Execution execution, User approver, bool auto)
    {
        string status;
        string output;
        try
        {
            var args = (JsonObject)JsonNode.Parse(request.Args)!;
            var approval = new Approval
            {
                CallId = execution.CallId, Tool = request.Tool, CaseId = request.CaseId, By = approver.Username, At = DateTimeOffset.UtcNow, Auto = auto,
            };
            Envelope result = await hub.CallToolAsync(
                execution.SiteId, execution.CallId, request.Tool, args, approval,
                TimeSpan.FromSeconds(options.ChangeToolTimeoutSeconds), execution.Cts.Token);
            status = result.Status switch
            {
                ToolStatus.Ok => ChangeStatus.Executed,
                ToolStatus.Denied => ChangeStatus.Denied,
                ToolStatus.Cancelled => ChangeStatus.Cancelled,
                _ => ChangeStatus.Failed,
            };
            output = result.Output ?? "";
        }
        catch (OperationCanceledException) when (execution.Cts.IsCancellationRequested)
        {
            status = ChangeStatus.Cancelled;
            output = $"执行器没有在 {CancelGrace.TotalSeconds:F0} 秒内确认中止（可能不在线，或者是不支持中止的旧版本），命令可能仍在现场执行，请到现场确认。";
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "执行变更 #{Id} 出错", request.Id);
            status = ChangeStatus.Failed;
            output = "云端出错：" + ex.Message;
        }

        if (status == ChangeStatus.Cancelled)
        {
            output = $"{execution.CancelledBy ?? "运维"} 中止了执行。\n{output}";
        }

        try
        {
            await using (AppDb db = await dbFactory.CreateDbContextAsync())
            {
                DateTime now = DateTime.UtcNow;
                await db.ChangeRequests.Where(c => c.Id == request.Id).ExecuteUpdateAsync(s => s
                    .SetProperty(c => c.Status, status)
                    .SetProperty(c => c.Output, output)
                    .SetProperty(c => c.FinishedAt, now)
                    .SetProperty(c => c.Notified, auto));
            }

            logger.LogInformation("变更 #{Id} 执行结果：{Status}", request.Id, status);
            await store.EmitLatestAsync(request.Id);
        }
        finally
        {
            Forget(request.Id, execution);
        }

        if (auto)
        {
            return (status, output);
        }

        // 把结果交给 agent 验证。agent 正在回答（运维在执行期间追问了）时，等它这一轮答完再交（见 CaseService）。
        try
        {
            await cases.StartNextAsync(request.CaseId);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "变更 #{Id} 执行后开始验证失败", request.Id);
        }

        return (status, output);
    }
}
