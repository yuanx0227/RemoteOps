using System.Collections.Concurrent;
using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using RemoteOps.Cloud.Code;
using RemoteOps.Cloud.Data;
using RemoteOps.Protocol;

namespace RemoteOps.Cloud;

/// <summary>通知 Web 端某个 case 有新事件。Web 端收到通知后再去数据库读事件，所以漏掉一次通知也只是晚一点刷新。</summary>
public sealed class CaseEventBus
{
    private readonly ConcurrentDictionary<long, TaskCompletionSource> _signals = new();

    /// <summary>先取得等待对象，再查数据库，最后等待：这样查完到等待之间产生的事件也不会漏掉。</summary>
    public Task Waiter(long caseId) =>
        _signals.GetOrAdd(caseId, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

    public void Publish(long caseId)
    {
        if (_signals.TryRemove(caseId, out TaskCompletionSource? tcs))
        {
            tcs.TrySetResult();
        }
    }
}

/// <summary>提交问题的结果。</summary>
public enum AskOutcome
{
    /// <summary>agent 空闲，已开始回答。</summary>
    Started,

    /// <summary>agent 正在回答，已排队或等待插话。</summary>
    Queued,

    /// <summary>待发的消息太多了。</summary>
    QueueFull,
}

public static class CaseQueries
{
    /// <summary>archived 为 false 时只要没归档的（默认列表），为 true 时只要已归档的。</summary>
    public static IQueryable<Case> WhereArchived(this IQueryable<Case> q, bool archived) =>
        archived ? q.Where(c => c.ArchivedAt != null) : q.Where(c => c.ArchivedAt == null);
}

/// <summary>case 的业务逻辑：提问（后台运行 agent）、停止、结案、归档、删除、超时自动关闭。</summary>
public sealed class CaseService(
    IDbContextFactory<AppDb> dbFactory,
    ExecutorHub hub,
    LlmClient llm,
    CloudOptions options,
    KnowledgeStore knowledge,
    CodeSnapshotService code,
    CaseEventBus bus,
    CaseEventWriter events,
    MemoryStore memory,
    ChangeStore changes,
    CommandGrantStore grants,
    CaseAttachmentStore attachments,
    // ChangeService 依赖 CaseService（执行完开下一轮），这里要用它自动确认命令，只能延后取，避免循环依赖。
    Func<ChangeService> changeService,
    ILogger<CaseService> logger)
{
    private readonly ConcurrentDictionary<long, CancellationTokenSource> _running = new();
    private readonly CaseInbox _inbox = new();

    public bool IsRunning(long caseId) => _running.ContainsKey(caseId);

    /// <summary>agent 回答期间运维发的、还没交给 agent 的消息（docs/adr/0016）。</summary>
    public IReadOnlyList<PendingInput> Pending(long caseId) => _inbox.List(caseId);

    /// <summary>这个 case 里允许「不再询问」的命令类别（docs/adr/0018）。</summary>
    public IReadOnlyList<CommandGrant> Grants(long caseId) => grants.List(caseId);

    /// <summary>撤销某类命令的「不再询问」，以后又要逐条确认。</summary>
    public bool RevokeGrant(long caseId, string kind) => grants.Revoke(caseId, kind);

    /// <summary>
    /// 提交一个问题。agent 空闲时马上开一轮；正在回答时按 mode 排队或插话（docs/adr/0016）。
    /// attached：附带的图片和文件，已经由 <see cref="CaseAttachmentStore"/> 存进这个 case（docs/adr/0020）。
    /// </summary>
    public async Task<AskOutcome> AskAsync(
        long caseId, int userId, string question, string mode = InputMode.Queue, Attachments? attached = null)
    {
        Attachments att = attached ?? Attachments.None;
        if (TryBeginTurn(caseId) is { } cts)
        {
            try
            {
                await EmitAsync(caseId, CaseEventKind.User, new { text = question, userId, images = att.Images, files = att.Files });
            }
            catch
            {
                AbandonTurn(caseId, cts);
                throw;
            }

            _ = Task.Run(() => RunTurnAsync(caseId, userId, question, att, cts));
            return AskOutcome.Started;
        }

        if (_inbox.Add(caseId, question, userId, InputMode.IsValid(mode) ? mode : InputMode.Queue, att) is null)
        {
            return AskOutcome.QueueFull;
        }

        bus.Publish(caseId);
        // 刚好在放进去之前那一轮结束了：没人会再来取，自己开下一轮。
        if (!IsRunning(caseId))
        {
            await StartNextAsync(caseId);
        }

        return AskOutcome.Queued;
    }

    /// <summary>撤回一条还没交给 agent 的消息，返回它（界面放回输入框）；已经交出去了返回 null。</summary>
    public PendingInput? Withdraw(long caseId, string pendingId)
    {
        PendingInput? removed = _inbox.Remove(caseId, pendingId);
        if (removed is not null)
        {
            bus.Publish(caseId);
        }

        return removed;
    }

    /// <summary>把一条排队的消息改成插话。已经交出去了返回 false。</summary>
    public bool Interject(long caseId, string pendingId)
    {
        bool changed = _inbox.Interject(caseId, pendingId);
        if (changed)
        {
            bus.Publish(caseId);
        }

        return changed;
    }

    /// <summary>
    /// agent 空闲时开下一轮：先发运维排队的消息（期间执行完的变更结果由 RunTurnAsync 一并带上）；
    /// 没有排队的消息，再把执行完的变更结果交给 agent 验证（docs/adr/0010、0015）。agent 正在回答时开不了，
    /// 这一轮答完时会再调用这里。返回是否开了新一轮。
    /// </summary>
    public async Task<bool> StartNextAsync(long caseId)
    {
        if (TryBeginTurn(caseId) is not { } cts)
        {
            return false;
        }

        string question;
        int userId;
        Attachments attached = Attachments.None;
        try
        {
            bool open;
            await using (AppDb db = await dbFactory.CreateDbContextAsync())
            {
                open = await db.Cases.AnyAsync(c => c.Id == caseId && c.Status == CaseStatus.Open);
            }

            List<PendingInput> inputs = _inbox.TakeAll(caseId);
            if (!open)
            {
                AbandonTurn(caseId, cts);
                return false;
            }

            if (inputs.Count > 0)
            {
                foreach (PendingInput input in inputs)
                {
                    await EmitAsync(caseId, CaseEventKind.User, new
                    {
                        text = input.Text, userId = input.UserId, images = input.Attachments.Images, files = input.Attachments.Files,
                    });
                }

                question = string.Join("\n\n", inputs.Select(i => i.Text).Where(t => t.Length > 0));
                userId = inputs[^1].UserId;
                attached = Attachments.Combine(inputs.Select(i => i.Attachments));
            }
            else
            {
                // 这一轮在界面上不显示成运维的提问（user 事件带 changeId）。
                List<ChangeRequest> results = await changes.TakeResultsAsync(caseId, CancellationToken.None);
                if (results.Count == 0)
                {
                    AbandonTurn(caseId, cts);
                    return false;
                }

                question = string.Join("\n\n", results.Select(ChangeStore.Notice));
                userId = results[^1].DecidedById ?? 0;
                await EmitAsync(caseId, CaseEventKind.User, new { text = question, userId, changeId = results[^1].Id });
            }
        }
        catch
        {
            AbandonTurn(caseId, cts);
            throw;
        }

        _ = Task.Run(() => RunTurnAsync(caseId, userId, question, attached, cts));
        return true;
    }

    private CancellationTokenSource? TryBeginTurn(long caseId)
    {
        var cts = new CancellationTokenSource();
        if (_running.TryAdd(caseId, cts))
        {
            return cts;
        }

        cts.Dispose();
        return null;
    }

    private void AbandonTurn(long caseId, CancellationTokenSource cts)
    {
        _running.TryRemove(new KeyValuePair<long, CancellationTokenSource>(caseId, cts));
        cts.Dispose();
    }

    /// <summary>
    /// 后台让模型根据第一个问题起一个简短标题，不阻塞建 case 和排查。
    /// 失败就保留建 case 时的临时标题（问题的前 40 个字），只记日志。
    /// </summary>
    public void GenerateTitleInBackground(long caseId, string question) => _ = Task.Run(async () =>
    {
        try
        {
            Site site;
            await using (AppDb db = await dbFactory.CreateDbContextAsync())
            {
                site = (await db.Cases.AsNoTracking().Include(c => c.Site).FirstAsync(c => c.Id == caseId)).Site!;
            }

            string? title = await TitleGenerator.GenerateAsync(llm, LlmFor(site).ForSmallTask(30), question, CancellationToken.None);
            if (title is null)
            {
                return;
            }

            await using (AppDb db = await dbFactory.CreateDbContextAsync())
            {
                await db.Cases.Where(c => c.Id == caseId).ExecuteUpdateAsync(s => s.SetProperty(c => c.Title, title));
            }

            await EmitAsync(caseId, CaseEventKind.Title, new { title });
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "为 case {CaseId} 生成标题失败，保留临时标题", caseId);
        }
    });

    /// <summary>
    /// 停止正在运行的一轮。还没交给 agent 的消息一并取消并返回（界面放回输入框，docs/adr/0016）：
    /// 运维点停止多半是要重新说，不该停下来以后又自动接着发。
    /// </summary>
    public List<PendingInput> Cancel(long caseId)
    {
        List<PendingInput> withdrawn = _inbox.TakeAll(caseId);
        if (_running.TryGetValue(caseId, out CancellationTokenSource? cts))
        {
            cts.Cancel();
        }

        if (withdrawn.Count > 0)
        {
            bus.Publish(caseId);
        }

        return withdrawn;
    }

    public async Task CloseAsync(long caseId, int userId, string? rating, string? failureReason, string? rootCause, string? note)
    {
        Cancel(caseId);
        await using AppDb db = await dbFactory.CreateDbContextAsync();
        DateTime now = DateTime.UtcNow;
        await db.Cases.Where(c => c.Id == caseId).ExecuteUpdateAsync(s => s
            .SetProperty(c => c.Status, CaseStatus.Closed)
            .SetProperty(c => c.ClosedAt, now)
            .SetProperty(c => c.UpdatedAt, now)
            .SetProperty(c => c.Rating, rating)
            .SetProperty(c => c.FailureReason, rating == CaseRating.Correct ? null : failureReason)
            .SetProperty(c => c.RootCause, rootCause)
            .SetProperty(c => c.CloseNote, note));
        await changes.ExpireCaseAsync(caseId);
        grants.Clear(caseId);
        await EmitAsync(caseId, CaseEventKind.Closed, new { userId, rating, failureReason, rootCause, note });
        try
        {
            await memory.RateCaseAsync(caseId, rating, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "按 case {CaseId} 的结案评价给记忆计分失败", caseId);
        }

        if (rating is CaseRating.Wrong or CaseRating.Partial && !string.IsNullOrWhiteSpace(rootCause))
        {
            LearnFromRootCauseInBackground(caseId, userId, rootCause);
        }
    }

    /// <summary>归档或取消归档。归档只影响列表显示，不改结案状态，也不影响评估统计。</summary>
    public async Task SetArchivedAsync(long caseId, bool archived)
    {
        await using AppDb db = await dbFactory.CreateDbContextAsync();
        DateTime? archivedAt = archived ? DateTime.UtcNow : null;
        await db.Cases.Where(c => c.Id == caseId).ExecuteUpdateAsync(s => s.SetProperty(c => c.ArchivedAt, archivedAt));
    }

    /// <summary>
    /// 不能删除的原因，可以删除时返回 null。
    /// agent 正在排查时要先停止；有变更已确认、正在现场执行时要等结果出来，否则执行结果就没地方记了。
    /// 等待确认的变更不挡删除，删除时会先作废。
    /// </summary>
    public static string? DeleteBlocker(bool running, IEnumerable<string> changeStatuses)
    {
        if (running)
        {
            return "agent 正在排查，请先停止再删除";
        }

        return changeStatuses.Contains(ChangeStatus.Approved) ? "有变更正在现场执行，先中止或等结果出来再删除" : null;
    }

    /// <summary>
    /// 彻底删除 case。事件和变更请求随 case 级联删除；从这个 case 记下的记忆保留，只是不再关联来源（外键 SetNull）。
    /// 返回 null 表示已删除（或本来就不存在），否则返回不能删除的原因。调用方负责检查站点权限。
    /// </summary>
    public async Task<string?> DeleteAsync(long caseId)
    {
        if (await DeleteBlockerAsync(caseId) is { } blocker)
        {
            return blocker;
        }

        // 先把等待确认的请求作废：作废是带条件的更新，之后就不会再有人确认成功，避免删到一半又开始执行变更。
        await changes.ExpireCaseAsync(caseId);
        if (await DeleteBlockerAsync(caseId) is { } raced)
        {
            return raced;
        }

        await using (AppDb db = await dbFactory.CreateDbContextAsync())
        {
            await db.Cases.Where(c => c.Id == caseId).ExecuteDeleteAsync();
        }

        try
        {
            attachments.DeleteCase(caseId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "删除 case {CaseId} 的附件失败", caseId);
        }

        bus.Publish(caseId);
        return null;
    }

    /// <summary>
    /// 删除站点，连同它的所有 case（事件、变更请求随 case 级联删除）、站点记忆及修订记录、整理记录和用户授权。
    /// 先检查所有 case，任何一个不能删（agent 在排查、变更在执行）就整体不删，返回原因；成功返回 null。
    /// 调用方负责断开该站点的执行器连接。
    /// </summary>
    public async Task<string?> DeleteSiteAsync(int siteId)
    {
        List<(long Id, string Title)> list;
        await using (AppDb db = await dbFactory.CreateDbContextAsync())
        {
            list = (await db.Cases.Where(c => c.SiteId == siteId).Select(c => new { c.Id, c.Title }).ToListAsync())
                .Select(c => (c.Id, c.Title)).ToList();
        }

        foreach ((long id, string title) in list)
        {
            if (await DeleteBlockerAsync(id) is { } blocker)
            {
                return $"case #{id}「{title}」：{blocker}";
            }
        }

        foreach ((long id, string title) in list)
        {
            if (await DeleteAsync(id) is { } error)
            {
                return $"case #{id}「{title}」：{error}";
            }
        }

        await using (AppDb db = await dbFactory.CreateDbContextAsync())
        {
            // 记忆修订记录只存了站点编号、没有外键，手工删掉；记忆、整理记录、用户授权由外键级联删除。
            await db.MemoryRevisions.Where(r => r.SiteId == siteId).ExecuteDeleteAsync();
            try
            {
                await db.Sites.Where(s => s.Id == siteId).ExecuteDeleteAsync();
            }
            catch (DbException ex)
            {
                // 删 case 的同时有人在这个站点新开了排查，外键挡住了删除。
                logger.LogWarning(ex, "删除站点 {SiteId} 失败", siteId);
                return "删除期间站点下又有新的排查，请重试";
            }
        }

        return null;
    }

    private async Task<string?> DeleteBlockerAsync(long caseId)
    {
        await using AppDb db = await dbFactory.CreateDbContextAsync();
        List<string> statuses = await db.ChangeRequests.Where(c => c.CaseId == caseId).Select(c => c.Status).Distinct().ToListAsync();
        return DeleteBlocker(IsRunning(caseId), statuses);
    }

    /// <summary>
    /// 答错或部分对时，运维填的真实根因最有价值：后台让模型从中提炼一条以后用得上的规则存成记忆。
    /// 只是这一次的偶发故障（某个网关断电之类）提炼不出规则时不记。
    /// 有相近的已有记忆时，再让模型决定新增、并进已有的、替换已有的还是放弃。失败只记日志。
    /// </summary>
    private void LearnFromRootCauseInBackground(long caseId, int userId, string rootCause) => _ = Task.Run(async () =>
    {
        try
        {
            Case @case;
            await using (AppDb db = await dbFactory.CreateDbContextAsync())
            {
                @case = await db.Cases.AsNoTracking().Include(c => c.Site).FirstAsync(c => c.Id == caseId);
            }

            string? conclusion = await LastAnswerAsync(caseId);
            LessonDraft? lesson = await LessonExtractor.ExtractAsync(
                llm, LlmFor(@case.Site!).ForSmallTask(60), @case.Title, conclusion, rootCause,
                await memory.LoadAllTextAsync(@case.SiteId, CancellationToken.None), CancellationToken.None);
            if (lesson is null)
            {
                return;
            }

            List<Memory> similar = await memory.FindSimilarAsync(lesson.Title, lesson.Content, @case.SiteId, 3, CancellationToken.None);
            LessonDecision decision = similar.Count == 0
                ? new LessonDecision(LessonAction.Add)
                : await LessonExtractor.DecideAsync(llm, LlmFor(@case.Site!).ForSmallTask(60), lesson, similar, CancellationToken.None);
            if (decision.Action == LessonAction.Skip)
            {
                return;
            }

            Memory m;
            if (decision.Action == LessonAction.Add)
            {
                m = await memory.AddAsync(lesson.Title, lesson.Content, lesson.SiteOnly ? @case.SiteId : null,
                    new MemoryActor(MemorySource.RootCause, caseId, userId, "结案时从真实根因提炼"), CancellationToken.None);
            }
            else
            {
                Memory target = similar.First(x => x.Id == decision.TargetId);
                string reason = decision.Action == LessonAction.Merge ? "结案时从真实根因提炼，补充进已有记忆" : "结案时从真实根因提炼，更正已有记忆";
                m = await memory.UpdateAsync(target.Id, decision.Title, decision.Content, target.SiteId,
                    new MemoryActor(MemorySource.RootCause, caseId, userId, reason), null, CancellationToken.None);
            }

            await EmitAsync(caseId, CaseEventKind.Memory, new
            {
                id = m.Id,
                content = m.Content,
                siteOnly = m.SiteId is not null,
                updated = decision.Action != LessonAction.Add,
            });
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "从 case {CaseId} 的真实根因提炼记忆失败", caseId);
        }
    });

    private async Task<string?> LastAnswerAsync(long caseId)
    {
        await using AppDb db = await dbFactory.CreateDbContextAsync();
        string? data = await db.CaseEvents.Where(e => e.CaseId == caseId && e.Kind == CaseEventKind.Answer)
            .OrderByDescending(e => e.Id).Select(e => e.Data).FirstOrDefaultAsync();
        return data is null ? null : JsonNode.Parse(data)?["text"]?.GetValue<string>();
    }

    /// <summary>关闭长时间没有活动的 case（不算评价）。</summary>
    public async Task CloseIdleAsync(CancellationToken ct)
    {
        DateTime threshold = DateTime.UtcNow.AddHours(-options.CaseIdleHours);
        await using AppDb db = await dbFactory.CreateDbContextAsync(ct);
        List<long> idle = await db.Cases
            .Where(c => c.Status == CaseStatus.Open && c.UpdatedAt < threshold)
            .Select(c => c.Id)
            .ToListAsync(ct);
        foreach (long id in idle.Where(id => !IsRunning(id)))
        {
            await CloseAsync(id, 0, null, null, null, $"{options.CaseIdleHours} 小时无活动，自动关闭");
        }
    }

    private async Task RunTurnAsync(long caseId, int userId, string question, Attachments attached, CancellationTokenSource cts)
    {
        JsonArray history = new();
        TurnStats stats = new(0, 0);
        string? productVersion = null;
        try
        {
            Case @case;
            await using (AppDb db = await dbFactory.CreateDbContextAsync())
            {
                @case = await db.Cases.AsNoTracking().Include(c => c.Site).FirstAsync(c => c.Id == caseId);
            }

            history = JsonNode.Parse(@case.Messages) as JsonArray ?? new JsonArray();
            Site site = @case.Site!;
            ExecutorConnection? connection = hub.Get(site.SiteId);
            productVersion = connection?.ProductVersion ?? @case.ProductVersion;

            List<ToolDefinition> executorTools = connection?.Tools ?? new();
            bool canChange = executorTools.Any(t => t.Risk == RiskLevel.Change);

            // 上次提问以后变更请求有了结果（被拒绝、过期等），先告诉 agent。
            question = await changes.TakeNoticesAsync(caseId, cts.Token) + question;
            var cloudTools = new List<ICloudTool>();
            if (!string.IsNullOrWhiteSpace(site.RepoUrl))
            {
                cloudTools.AddRange(new CodeWorkspace(code, site, productVersion).CreateTools());
            }

            if (executorTools.Count == 0 && cloudTools.Count == 0)
            {
                string offline = $"站点 {site.Name} 的执行器当前不在线，这个站点也没有配置产品代码仓库，暂时无法排查。请确认现场执行器是否在运行、网络是否正常。";
                history.Add(new JsonObject { ["role"] = "user", ["content"] = MessageAttachments.UserContent(question, attached) });
                history.Add(new JsonObject { ["role"] = "assistant", ["content"] = offline });
                await EmitAsync(caseId, CaseEventKind.Answer, new { text = offline });
                return;
            }

            bool hasCodeTools = cloudTools.Count > 0;
            cloudTools.AddRange(MemoryTools.Create(memory, site, caseId, userId));
            string prompt = PromptBuilder.Build(new PromptContext(
                site,
                knowledge.Load(site.SiteId),
                ExecutorOnline: connection is not null,
                HasDatabaseTools: executorTools.Any(t => t.Name == "db_query"),
                productVersion,
                HasCodeTools: hasCodeTools,
                Memories: await memory.LoadForPromptAsync(site.Id, cts.Token),
                HasChangeTools: canChange));

            var agent = new AgentSession(
                hub, llm, LlmFor(site), site, prompt, executorTools, cloudTools,
                (kind, data) => EmitAsync(caseId, kind, data),
                (tool, args, ct) => RequestChangeAsync(caseId, site, userId, tool, args, ct),
                () => _inbox.TakeInterjections(caseId),
                new CaseAttachmentResolver(attachments, llm, LlmFor(site), caseId,
                    text => EmitAsync(caseId, CaseEventKind.Progress, new { text })));
            stats = await agent.RunAsync(history, question, attached, cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            AgentSession.RepairHistory(history);
            await SafeEmitAsync(caseId, CaseEventKind.Error, new { text = "已停止。" });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "case {CaseId} 排查出错", caseId);
            AgentSession.RepairHistory(history);
            await SafeEmitAsync(caseId, CaseEventKind.Error, new { text = ex is LlmException ? ex.Message : $"出错了：{ex.Message}" });
        }
        finally
        {
            try
            {
                await using AppDb db = await dbFactory.CreateDbContextAsync();
                string messages = history.ToJsonString();
                DateTime now = DateTime.UtcNow;
                await db.Cases.Where(c => c.Id == caseId).ExecuteUpdateAsync(s => s
                    .SetProperty(c => c.Messages, messages)
                    .SetProperty(c => c.ToolCalls, c => c.ToolCalls + stats.ToolCalls)
                    .SetProperty(c => c.AgentSeconds, c => c.AgentSeconds + stats.Seconds)
                    .SetProperty(c => c.ProductVersion, c => productVersion ?? c.ProductVersion)
                    .SetProperty(c => c.UpdatedAt, now));
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "保存 case {CaseId} 的对话历史失败", caseId);
            }

            bool stopped = cts.IsCancellationRequested;
            _running.TryRemove(caseId, out _);
            cts.Dispose();
            bus.Publish(caseId);

            // 这一轮期间运维排了消息、或者有变更执行完了，接着开下一轮（docs/adr/0015、0016）。
            // 运维点了停止（或结案）就不自动接着跑：排队的消息已经退回输入框，变更结果留到下一次提问时再带上。
            if (!stopped)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await StartNextAsync(caseId);
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "case {CaseId} 开始下一轮失败", caseId);
                    }
                });
            }
        }
    }

    /// <summary>
    /// agent 提出变更：记成待确认的请求。属于运维已经允许「不再询问」的只读诊断命令时（docs/adr/0018），
    /// 自动确认并等它执行完，结果直接作为工具结果返回，agent 不用等这一轮结束。
    /// </summary>
    private async Task<(string Status, string Output)> RequestChangeAsync(
        long caseId, Site site, int userId, string tool, JsonObject args, CancellationToken ct)
    {
        bool auto = grants.Find(caseId, CommandGrantStore.KindOf(tool, args)) is not null;
        (string status, string output, long? id) = await changes.RequestAsync(caseId, site, userId, tool, args, ct, announce: !auto);
        if (!auto || id is not long requestId)
        {
            return (status, output);
        }

        if (await changeService().TryAutoRunAsync(caseId, requestId, ct) is { } result)
        {
            return result;
        }

        // 自动确认不了（执行器离线、现场关掉了自动确认的开关等），照常让运维确认。
        await changes.EmitLatestAsync(requestId);
        return (status, output);
    }

    private LlmOptions LlmFor(Site site) => options.LlmFor(site);

    private Task EmitAsync(long caseId, string kind, object data) => events.EmitAsync(caseId, kind, data);

    private async Task SafeEmitAsync(long caseId, string kind, object data)
    {
        try
        {
            await EmitAsync(caseId, kind, data);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "记录 case {CaseId} 的事件失败", caseId);
        }
    }
}

/// <summary>定时作废过期的变更请求、关闭长时间没有活动的 case。</summary>
public sealed class CaseIdleCloser(CaseService cases, ChangeStore changes, ILogger<CaseIdleCloser> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // 每 5 分钟作废一次过期的变更请求（界面上及时显示「已过期」），每小时关闭一次长时间没有活动的 case。
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        DateTime nextIdleCheck = DateTime.MinValue;
        do
        {
            try
            {
                await changes.ExpireStaleAsync(stoppingToken);
                if (DateTime.UtcNow < nextIdleCheck)
                {
                    continue;
                }

                nextIdleCheck = DateTime.UtcNow.AddHours(1);
                await cases.CloseIdleAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "自动关闭 case 失败");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
