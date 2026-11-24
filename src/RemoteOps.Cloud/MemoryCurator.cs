using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using RemoteOps.Cloud.Data;

namespace RemoteOps.Cloud;

/// <summary>自动整理时模型提出的一处改动：merge（合并重复）、retitle（改标题）、delete（删除）。</summary>
public sealed record CurationOp(string Op, IReadOnlyList<long> Ids, string? Title, string? Content, string Reason);

/// <summary>
/// 后台自动整理记忆（docs/adr/0013）：按站点（全局记忆 + 该站点记忆）让模型合并重复的、补写或改写含糊的标题、
/// 删掉答错多或长期没用的。不需要运维参与，每处改动都记进 memory_revisions（来源「整理」），可以在记忆页回滚。
/// </summary>
public sealed class MemoryCurator(
    IDbContextFactory<AppDb> dbFactory,
    MemoryStore memory,
    LlmClient llm,
    CloudOptions options,
    ILogger<MemoryCurator> logger)
{
    /// <summary>同一个站点两次整理至少隔这么久。</summary>
    public static readonly TimeSpan MinInterval = TimeSpan.FromHours(1);

    /// <summary>记忆超出提示词长度上限、或有长记忆没有标题时，最多每天整理一次。</summary>
    public static readonly TimeSpan SlowInterval = TimeSpan.FromDays(1);

    /// <summary>长记忆多久没被读过、也没帮上过忙，就可以清理。</summary>
    public static readonly TimeSpan UnusedAge = TimeSpan.FromDays(90);

    /// <summary>一次最多改几处，免得一次整理改动太大不好核对。</summary>
    public const int MaxOps = 20;

    private const string Instruction = """
        你在帮一个远程运维 agent 整理它的记忆。记忆是排查中学到的业务规则，以后每次排查都会看到「编号 + 标题」的索引，
        相关时再读正文，所以标题要写清楚什么情况下用得上，重复的记忆会浪费篇幅、互相矛盾。
        请检查下面的记忆，提出需要的改动，只输出一个 JSON 数组，不要输出别的内容：
        [{"op":"merge","ids":[3,8],"title":"…","content":"…","reason":"…"},
         {"op":"retitle","ids":[5],"title":"…","reason":"…"},
         {"op":"delete","ids":[9],"reason":"…"}]
        - merge：几条说的是同一件事时合成一条。content 是合并后的完整规则，保留各条的全部事实，不要编造，不超过 400 字；
          只能合并同一范围（都是全局或都是本站点）的记忆；两条互相矛盾、又看不出哪条对时不要合并。
        - retitle：标题缺失、太笼统（如「单号相关」）或和正文不符时，改成一句具体的场景，例如「按化验单号查化验数据时」，不超过 40 字。
        - delete：只能删除标着「可清理」的记忆，而且你判断它确实没用或不对。
        - 没有需要改的就输出 []。每条记忆最多出现在一处改动里，最多 20 处。不要包含密码、令牌。
        """;

    /// <summary>检查所有站点，到时候的就整理。</summary>
    public async Task CurateDueAsync(CancellationToken ct)
    {
        List<int> siteIds;
        await using (AppDb db = await dbFactory.CreateDbContextAsync(ct))
        {
            siteIds = await db.Sites.OrderBy(s => s.Id).Select(s => s.Id).ToListAsync(ct);
        }

        foreach (int siteId in siteIds)
        {
            try
            {
                await CurateAsync(siteId, force: false, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "整理站点 {SiteId} 的记忆失败", siteId);
            }
        }
    }

    /// <summary>
    /// 整理一个站点能看到的记忆。force 为 false 时先判断是否到时候；不需要整理时返回 null，否则返回整理记录。
    /// </summary>
    public async Task<MemoryCuration?> CurateAsync(int siteId, bool force, CancellationToken ct)
    {
        Site site;
        MemoryCuration? last;
        int changes;
        await using (AppDb db = await dbFactory.CreateDbContextAsync(ct))
        {
            site = await db.Sites.AsNoTracking().FirstAsync(s => s.Id == siteId, ct);
            last = await db.MemoryCurations.AsNoTracking().Where(c => c.SiteId == siteId).OrderByDescending(c => c.Id).FirstOrDefaultAsync(ct);
            DateTime since = last?.Time ?? DateTime.MinValue;
            changes = await db.MemoryRevisions.CountAsync(r =>
                (r.SiteId == null || r.SiteId == siteId) && r.Source != MemorySource.Curator && r.Time > since, ct);
        }

        List<Memory> all = await memory.LoadViewAsync(siteId, ct);
        if (all.Count == 0)
        {
            return null;
        }

        MemoryStore.FormatForPrompt(all, options.MemoryCoreChars, options.MaxMemoryChars, out int omitted);
        bool untitled = all.Any(m => m.Title.Length == 0 && m.Content.Length > MemoryStore.InlineContentLength);
        DateTime now = DateTime.UtcNow;
        if (!force && !IsDue(now, last?.Time, changes, options.MemoryCurateAfterChanges, omitted > 0, untitled))
        {
            return null;
        }

        var curation = new MemoryCuration { SiteId = siteId, Time = now };
        try
        {
            string raw = await AskAsync(site, all, now, ct);
            List<CurationOp> ops = ParseOps(raw);
            var (applied, summary) = await ApplyAsync(ops, all, now, ct);
            curation.Changes = applied;
            curation.Summary = summary;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 失败也记一次，等下次触发条件满足再试，不每小时重复调用模型。
            logger.LogWarning(ex, "整理站点 {SiteId} 的记忆失败", siteId);
            curation.Summary = $"整理失败：{Shorten(ex.Message, 200)}";
        }

        await using (AppDb db = await dbFactory.CreateDbContextAsync(ct))
        {
            db.MemoryCurations.Add(curation);
            await db.SaveChangesAsync(ct);
        }

        return curation;
    }

    /// <summary>
    /// 是否该整理：距上次不到 <see cref="MinInterval"/> 不整理；累计变更够多就整理；
    /// 记忆超出提示词上限或有长记忆没标题时，从没整理过、或距上次超过一天且之后有变更，也整理。
    /// </summary>
    public static bool IsDue(DateTime now, DateTime? last, int changesSince, int changesThreshold, bool overBudget, bool untitled)
    {
        if (last is DateTime t && now - t < MinInterval)
        {
            return false;
        }

        if (changesSince >= changesThreshold)
        {
            return true;
        }

        if (!overBudget && !untitled)
        {
            return false;
        }

        return last is not DateTime l || (now - l >= SlowInterval && changesSince > 0);
    }

    /// <summary>
    /// 可以清理的记忆：读过它的排查答错至少两次且多于答对；或者是长记忆、读得少、没帮上过忙、90 天没用过。
    /// 短记忆直接显示在索引里、常用的直接放正文，都不会被 memory_read 读到，不按「没用过」清理。
    /// </summary>
    public static bool CanPrune(Memory m, DateTime now) =>
        (m.Harmful >= 2 && m.Harmful > m.Helpful)
        || (m.Content.Length > MemoryStore.InlineContentLength
            && m.HitCount < MemoryStore.CoreMinHits
            && m.Helpful == 0
            && now - (m.LastUsedAt ?? m.CreatedAt) >= UnusedAge);

    private async Task<string> AskAsync(Site site, List<Memory> all, DateTime now, CancellationToken ct)
    {
        var input = new StringBuilder();
        input.AppendLine($"站点：{site.Name}。共 {all.Count} 条记忆：");
        input.AppendLine();
        foreach (Memory m in all)
        {
            string scope = m.SiteId is null ? "全局" : "本站点";
            string used = m.LastUsedAt is DateTime u ? $"，最近读取 {u.ToLocalTime():yyyy-MM-dd}" : "";
            string prune = CanPrune(m, now) ? "，可清理" : "";
            input.AppendLine($"#{m.Id}［{scope}］标题：{(m.Title.Length > 0 ? m.Title : "（无）")}");
            input.AppendLine($"读过 {m.HitCount} 次，用过它的排查答对 {m.Helpful} 次、答错 {m.Harmful} 次{used}，创建于 {m.CreatedAt.ToLocalTime():yyyy-MM-dd}{prune}");
            input.AppendLine($"正文：{m.Content}");
            input.AppendLine();
        }

        var messages = new JsonArray
        {
            new JsonObject { ["role"] = "system", ["content"] = Instruction },
            new JsonObject { ["role"] = "user", ["content"] = input.ToString() },
        };
        LlmReply reply = await llm.ChatAsync(options.LlmFor(site).ForSmallTask(180), messages, new JsonArray(), ct);
        return reply.Message["content"]?.GetValue<string>() ?? "";
    }

    /// <summary>从模型输出里取出 JSON 数组（可能包在代码块里），格式不对的条目跳过。</summary>
    public static List<CurationOp> ParseOps(string? raw)
    {
        string text = raw ?? "";
        int start = text.IndexOf('['), end = text.LastIndexOf(']');
        if (start < 0 || end <= start)
        {
            return new();
        }

        JsonArray? array;
        try
        {
            array = JsonNode.Parse(text[start..(end + 1)]) as JsonArray;
        }
        catch (JsonException)
        {
            return new();
        }

        var ops = new List<CurationOp>();
        foreach (JsonObject o in (array ?? new JsonArray()).OfType<JsonObject>())
        {
            string? op = Str(o, "op");
            List<long> ids = (o["ids"] as JsonArray ?? new JsonArray())
                .Select(n => n is JsonValue v && v.TryGetValue(out long id) ? id : 0)
                .Where(id => id > 0).Distinct().ToList();
            if (ids.Count == 0 && o["id"] is JsonValue single && single.TryGetValue(out long one) && one > 0)
            {
                ids.Add(one);
            }

            if (op is "merge" or "retitle" or "delete" && ids.Count > 0)
            {
                ops.Add(new CurationOp(op, ids, Str(o, "title"), Str(o, "content"), Str(o, "reason") ?? ""));
            }
        }

        return ops.Take(MaxOps).ToList();
    }

    /// <summary>
    /// 校验后逐条执行：编号必须在这次整理的范围里，每条记忆只动一次，合并只能同一范围，删除只能删 <see cref="CanPrune"/> 的。
    /// 不合格的改动跳过并记日志。
    /// </summary>
    private async Task<(int Applied, string Summary)> ApplyAsync(List<CurationOp> ops, List<Memory> all, DateTime now, CancellationToken ct)
    {
        Dictionary<long, Memory> byId = all.ToDictionary(m => m.Id);
        var touched = new HashSet<long>();
        int merged = 0, retitled = 0, deleted = 0;
        foreach (CurationOp op in ops)
        {
            string? problem = Check(op, byId, touched, now);
            if (problem is not null)
            {
                logger.LogInformation("跳过整理改动 {Op} {Ids}：{Problem}", op.Op, string.Join(",", op.Ids), problem);
                continue;
            }

            var actor = new MemoryActor(MemorySource.Curator, null, null, string.IsNullOrWhiteSpace(op.Reason) ? "自动整理" : op.Reason);
            try
            {
                switch (op.Op)
                {
                    case "merge":
                        // 保留排序分最高的那条的编号，agent 和运维更可能记得它。
                        long keep = op.Ids.OrderByDescending(id => MemoryStore.Rank(byId[id])).ThenBy(id => id).First();
                        await memory.MergeAsync(keep, op.Ids.Where(id => id != keep).ToList(), op.Title, op.Content!, actor, ct);
                        merged++;
                        break;
                    case "retitle":
                        Memory m = byId[op.Ids[0]];
                        await memory.UpdateAsync(m.Id, op.Title, m.Content, m.SiteId, actor, null, ct);
                        retitled++;
                        break;
                    case "delete":
                        await memory.DeleteAsync(op.Ids[0], actor, null, ct);
                        deleted++;
                        break;
                }

                touched.UnionWith(op.Ids);
            }
            catch (CloudToolException ex)
            {
                logger.LogInformation("跳过整理改动 {Op} {Ids}：{Problem}", op.Op, string.Join(",", op.Ids), ex.Message);
            }
        }

        var parts = new List<string>();
        if (merged > 0) parts.Add($"合并 {merged} 处");
        if (retitled > 0) parts.Add($"改标题 {retitled} 条");
        if (deleted > 0) parts.Add($"删除 {deleted} 条");
        return (merged + retitled + deleted, parts.Count > 0 ? string.Join("、", parts) : "没有需要整理的");
    }

    /// <summary>改动不能执行的原因，可以执行时返回 null。</summary>
    public static string? Check(CurationOp op, IReadOnlyDictionary<long, Memory> byId, IReadOnlySet<long> touched, DateTime now)
    {
        if (op.Ids.Any(id => !byId.ContainsKey(id)))
        {
            return "编号不在这次整理的范围里";
        }

        if (op.Ids.Any(touched.Contains))
        {
            return "这条记忆已经改过了";
        }

        switch (op.Op)
        {
            case "merge":
                if (op.Ids.Count < 2)
                {
                    return "合并至少要两条";
                }

                if (op.Ids.Select(id => byId[id].SiteId).Distinct().Count() > 1)
                {
                    return "不能把全局记忆和站点记忆合并";
                }

                return string.IsNullOrWhiteSpace(op.Content) ? "缺少合并后的内容" : null;
            case "retitle":
                if (op.Ids.Count != 1 || string.IsNullOrWhiteSpace(op.Title))
                {
                    return "改标题要指定一条记忆和新标题";
                }

                return op.Title.Trim() == byId[op.Ids[0]].Title ? "标题没有变化" : null;
            case "delete":
                if (op.Ids.Count != 1)
                {
                    return "一次只能删一条";
                }

                return CanPrune(byId[op.Ids[0]], now) ? null : "这条记忆不满足清理条件";
            default:
                return "未知的改动";
        }
    }

    private static string? Str(JsonObject o, string name) =>
        o[name] is JsonValue v && v.TryGetValue(out string? s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;

    private static string Shorten(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}

/// <summary>每小时检查一次哪些站点的记忆该整理了。</summary>
public sealed class MemoryCuratorWorker(MemoryCurator curator, ILogger<MemoryCuratorWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // 启动后先等几分钟，避开启动时的迁移和执行器重连。
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        do
        {
            try
            {
                await curator.CurateDueAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "自动整理记忆失败");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
