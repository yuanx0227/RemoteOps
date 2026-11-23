using System.Collections.Concurrent;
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

/// <summary>case 的业务逻辑：提问（后台运行 agent）、停止、结案、超时自动关闭。</summary>
public sealed class CaseService(
    IDbContextFactory<AppDb> dbFactory,
    ExecutorHub hub,
    LlmClient llm,
    CloudOptions options,
    KnowledgeStore knowledge,
    CodeSnapshotService code,
    CaseEventBus bus,
    ILogger<CaseService> logger)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly ConcurrentDictionary<long, CancellationTokenSource> _running = new();

    public bool IsRunning(long caseId) => _running.ContainsKey(caseId);

    /// <summary>提交一个问题，agent 在后台运行。同一个 case 同时只能有一轮在跑，返回 false 表示正在运行。</summary>
    public async Task<bool> AskAsync(long caseId, int userId, string question)
    {
        var cts = new CancellationTokenSource();
        if (!_running.TryAdd(caseId, cts))
        {
            cts.Dispose();
            return false;
        }

        try
        {
            await EmitAsync(caseId, CaseEventKind.User, new { text = question, userId });
        }
        catch
        {
            _running.TryRemove(caseId, out _);
            cts.Dispose();
            throw;
        }

        _ = Task.Run(() => RunTurnAsync(caseId, question, cts));
        return true;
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

            string? title = await TitleGenerator.GenerateAsync(llm, TitleLlm(LlmFor(site)), question, CancellationToken.None);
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

    /// <summary>起标题用不着思考：关掉思考模式（原来就不发送的保持不发送），超时也短一些。</summary>
    private static LlmOptions TitleLlm(LlmOptions o) => new()
    {
        BaseUrl = o.BaseUrl,
        Model = o.Model,
        ApiKeyEnv = o.ApiKeyEnv,
        Thinking = string.IsNullOrWhiteSpace(o.Thinking) ? null : "disabled",
        ReasoningEffort = null,
        MaxToolRounds = 0,
        TimeoutSeconds = Math.Min(o.TimeoutSeconds, 30),
    };

    public bool Cancel(long caseId)
    {
        if (_running.TryGetValue(caseId, out CancellationTokenSource? cts))
        {
            cts.Cancel();
            return true;
        }

        return false;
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
        await EmitAsync(caseId, CaseEventKind.Closed, new { userId, rating, failureReason, rootCause, note });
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

    private async Task RunTurnAsync(long caseId, string question, CancellationTokenSource cts)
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
            var cloudTools = new List<ICloudTool>();
            if (!string.IsNullOrWhiteSpace(site.RepoUrl))
            {
                cloudTools.AddRange(new CodeWorkspace(code, site, productVersion).CreateTools());
            }

            if (executorTools.Count == 0 && cloudTools.Count == 0)
            {
                string offline = $"站点 {site.Name} 的执行器当前不在线，这个站点也没有配置产品代码仓库，暂时无法排查。请确认现场执行器是否在运行、网络是否正常。";
                history.Add(new JsonObject { ["role"] = "user", ["content"] = question });
                history.Add(new JsonObject { ["role"] = "assistant", ["content"] = offline });
                await EmitAsync(caseId, CaseEventKind.Answer, new { text = offline });
                return;
            }

            string prompt = PromptBuilder.Build(new PromptContext(
                site,
                knowledge.Load(site.SiteId),
                ExecutorOnline: connection is not null,
                HasDatabaseTools: executorTools.Any(t => t.Name == "db_query"),
                productVersion,
                HasCodeTools: cloudTools.Count > 0));

            var agent = new AgentSession(
                hub, llm, LlmFor(site), site, prompt, executorTools, cloudTools,
                (kind, data) => EmitAsync(caseId, kind, data));
            stats = await agent.RunAsync(history, question, cts.Token);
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

            _running.TryRemove(caseId, out _);
            cts.Dispose();
            bus.Publish(caseId);
        }
    }

    private LlmOptions LlmFor(Site site)
    {
        LlmOptions global = options.Llm;
        if (string.IsNullOrWhiteSpace(site.LlmBaseUrl))
        {
            return global;
        }

        // 站点覆盖：没填的项沿用全局配置；Thinking / ReasoningEffort 填 "-" 表示不发送。
        return new LlmOptions
        {
            BaseUrl = site.LlmBaseUrl,
            Model = string.IsNullOrWhiteSpace(site.LlmModel) ? global.Model : site.LlmModel,
            ApiKeyEnv = site.LlmApiKeyEnv ?? "",
            Thinking = site.LlmThinking == "-" ? null : site.LlmThinking ?? global.Thinking,
            ReasoningEffort = site.LlmReasoningEffort == "-" ? null : site.LlmReasoningEffort ?? global.ReasoningEffort,
            MaxToolRounds = global.MaxToolRounds,
            TimeoutSeconds = global.TimeoutSeconds,
        };
    }

    private async Task EmitAsync(long caseId, string kind, object data)
    {
        await using (AppDb db = await dbFactory.CreateDbContextAsync())
        {
            db.CaseEvents.Add(new CaseEvent { CaseId = caseId, Kind = kind, Data = JsonSerializer.Serialize(data, Json) });
            await db.SaveChangesAsync();
        }

        bus.Publish(caseId);
    }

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

/// <summary>每小时关闭一次长时间没有活动的 case。</summary>
public sealed class CaseIdleCloser(CaseService cases, ILogger<CaseIdleCloser> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        do
        {
            try
            {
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
