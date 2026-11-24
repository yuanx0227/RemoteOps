using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using RemoteOps.Cloud.Code;
using RemoteOps.Cloud.Data;

namespace RemoteOps.Cloud;

/// <summary>云端工具参数不对等可以让 agent 自己改正的错误，原样作为工具结果返回给它。</summary>
public sealed class CloudToolException(string message) : Exception(message);

/// <summary>一次记忆变更是谁、在哪个 case 里、为什么做的，记进 <see cref="MemoryRevision"/>。</summary>
public sealed record MemoryActor(string Source, long? CaseId, int? UserId, string? Reason = null);

/// <summary>
/// agent 的记忆（见 <see cref="Memory"/>），用渐进式披露放进提示词（docs/adr/0011）：
/// 最常用的几条放正文（核心记忆），其余只放一行标题（索引），agent 判断相关时用 memory_read 读正文。
/// 全局记忆对所有站点生效，站点记忆只对该站点生效。每次增删改都记一条 <see cref="MemoryRevision"/>，可以回滚。
/// </summary>
public sealed class MemoryStore(IDbContextFactory<AppDb> dbFactory, CloudOptions options)
{
    public const int MaxContentLength = 500;
    public const int MaxTitleLength = 60;

    /// <summary>不超过这个长度的记忆在索引里直接显示正文，不用再读。</summary>
    public const int InlineContentLength = 80;

    /// <summary>读过至少这么多次才可能进核心记忆。</summary>
    public const int CoreMinHits = 2;

    /// <summary>没有标题的老记忆，在索引里用正文开头代替。</summary>
    private const int FallbackTitleLength = 40;

    // 记忆会进每一次排查的提示词，也会被所有人看到，不能存密码、令牌。
    private static readonly Regex SecretLike = new(
        @"(password|passwd|pwd|secret|token|api[_-]?key|密码|口令|令牌)\s*[:=：是为]\s*\S{3,}",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>放进系统提示词的记忆：全局的 + 本站点的，分核心记忆和索引两部分。</summary>
    public async Task<string> LoadForPromptAsync(int siteId, CancellationToken ct)
    {
        await using AppDb db = await dbFactory.CreateDbContextAsync(ct);
        List<Memory> all = await db.Memories.AsNoTracking()
            .Where(m => m.SiteId == null || m.SiteId == siteId)
            .ToListAsync(ct);
        return FormatForPrompt(all, options.MemoryCoreChars, options.MaxMemoryChars);
    }

    /// <summary>
    /// 核心记忆：读过 <see cref="CoreMinHits"/> 次以上的，按次数从多到少放正文，直到 coreChars。
    /// 索引：其余的每条一行（短的直接是正文），本站点的在前，再按读过的次数、修改时间排，总长度不超过 totalChars。
    /// </summary>
    public static string FormatForPrompt(IReadOnlyCollection<Memory> all, int coreChars, int totalChars)
    {
        if (all.Count == 0)
        {
            return "";
        }

        var core = new List<Memory>();
        int used = 0;
        foreach (Memory m in all.Where(m => m.HitCount >= CoreMinHits && m.Content.Length > InlineContentLength)
                     .OrderByDescending(m => m.HitCount).ThenByDescending(m => m.LastUsedAt))
        {
            int cost = m.Content.Length + 24;
            if (used + cost > coreChars)
            {
                continue;
            }

            core.Add(m);
            used += cost;
        }

        var coreIds = core.Select(m => m.Id).ToHashSet();
        var index = new List<string>();
        int omitted = 0;
        foreach (Memory m in all.Where(m => !coreIds.Contains(m.Id))
                     .OrderByDescending(m => m.SiteId is not null)
                     .ThenByDescending(m => m.HitCount)
                     .ThenByDescending(m => m.UpdatedAt))
        {
            string line = m.Content.Length <= InlineContentLength
                ? $"- #{m.Id}{Scope(m)} {OneLine(m.Content)}"
                : $"- #{m.Id}{Scope(m)} {IndexTitle(m)}（需读取）";
            if (used + line.Length + 2 > totalChars)
            {
                omitted++;
                continue;
            }

            index.Add(line);
            used += line.Length + 2;
        }

        var sb = new StringBuilder();
        if (core.Count > 0)
        {
            sb.AppendLine("### 常用记忆（已附正文）");
            foreach (Memory m in core.OrderBy(m => m.Id))
            {
                sb.AppendLine($"- #{m.Id}{Scope(m)} {OneLine(m.Content)}");
            }
        }

        if (index.Count > 0)
        {
            if (core.Count > 0)
            {
                sb.AppendLine();
            }

            sb.AppendLine("### 记忆索引（标注「需读取」的只有标题，相关时用 memory_read 读正文）");
            foreach (string line in index)
            {
                sb.AppendLine(line);
            }
        }

        if (omitted > 0)
        {
            sb.AppendLine($"（还有 {omitted} 条较少用到的记忆超出长度上限，没有列出）");
        }

        return sb.ToString();
    }

    /// <summary>全部记忆的正文（全局 + 本站点），给根因提炼判断是否重复用。</summary>
    public async Task<string> LoadAllTextAsync(int siteId, CancellationToken ct)
    {
        await using AppDb db = await dbFactory.CreateDbContextAsync(ct);
        List<Memory> all = await db.Memories.AsNoTracking()
            .Where(m => m.SiteId == null || m.SiteId == siteId)
            .OrderBy(m => m.Id)
            .ToListAsync(ct);
        var sb = new StringBuilder();
        foreach (Memory m in all)
        {
            sb.AppendLine($"- #{m.Id}{Scope(m)} {OneLine(m.Content)}");
        }

        return sb.ToString();
    }

    /// <summary>
    /// 读记忆正文（agent 用）。只能读全局记忆和这个站点的记忆。
    /// countedIds 里没有的才计一次命中，同一轮排查里反复读同一条只算一次。
    /// </summary>
    public async Task<List<Memory>> ReadAsync(IReadOnlyCollection<long> ids, int siteId, ISet<long> countedIds, CancellationToken ct)
    {
        await using AppDb db = await dbFactory.CreateDbContextAsync(ct);
        List<Memory> found = await db.Memories
            .Where(m => ids.Contains(m.Id) && (m.SiteId == null || m.SiteId == siteId))
            .OrderBy(m => m.Id)
            .ToListAsync(ct);
        DateTime now = DateTime.UtcNow;
        foreach (Memory m in found.Where(m => countedIds.Add(m.Id)))
        {
            m.HitCount++;
            m.LastUsedAt = now;
        }

        await db.SaveChangesAsync(ct);
        return found;
    }

    /// <summary>校验并规范化记忆内容；不合格时抛 <see cref="CloudToolException"/>。</summary>
    public static string Normalize(string? content)
    {
        string text = (content ?? "").Trim();
        if (text.Length == 0)
        {
            throw new CloudToolException("记忆内容不能为空。");
        }

        if (text.Length > MaxContentLength)
        {
            throw new CloudToolException($"记忆太长（{text.Length} 字），请精简到 {MaxContentLength} 字以内，只写规则本身。");
        }

        if (SecretLike.IsMatch(text))
        {
            throw new CloudToolException("记忆里不能包含密码、令牌等敏感信息。");
        }

        return text;
    }

    /// <summary>
    /// 校验并规范化标题。正文较长时必须有标题（索引里只显示标题）；短的可以不填，索引里直接显示正文。
    /// </summary>
    public static string NormalizeTitle(string? title, string content)
    {
        string text = Regex.Replace((title ?? "").Trim(), @"\s+", " ");
        if (text.Length == 0)
        {
            if (content.Length > InlineContentLength)
            {
                throw new CloudToolException("请填写 title：用一句话说明什么情况下用得上这条记忆，例如「按化验单号查化验数据时」。");
            }

            return "";
        }

        if (text.Length > MaxTitleLength)
        {
            throw new CloudToolException($"标题太长（{text.Length} 字），请精简到 {MaxTitleLength} 字以内。");
        }

        if (SecretLike.IsMatch(text))
        {
            throw new CloudToolException("记忆里不能包含密码、令牌等敏感信息。");
        }

        return text;
    }

    public async Task<Memory> AddAsync(string? title, string content, int? siteId, MemoryActor actor, CancellationToken ct)
    {
        string text = Normalize(content);
        await using AppDb db = await dbFactory.CreateDbContextAsync(ct);
        var m = new Memory
        {
            Title = NormalizeTitle(title, text),
            Content = text,
            SiteId = siteId,
            Source = actor.Source,
            CaseId = actor.CaseId,
            CreatedById = actor.UserId,
            UpdatedById = actor.UserId,
        };
        db.Memories.Add(m);
        await db.SaveChangesAsync(ct);
        await RecordAsync(db, m, MemoryAction.Create, actor, ct);
        return m;
    }

    /// <summary>
    /// 修改内容和范围。title 为 null 表示不改标题（老标题和新内容不匹配时由调用方传新的）。
    /// visibleSiteId 不为空时，只能改全局记忆和这个站点的记忆（agent 用）。
    /// </summary>
    public async Task<Memory> UpdateAsync(long id, string? title, string content, int? siteId, MemoryActor actor, int? visibleSiteId, CancellationToken ct)
    {
        string text = Normalize(content);
        await using AppDb db = await dbFactory.CreateDbContextAsync(ct);
        Memory m = await FindAsync(db, id, visibleSiteId, ct);
        m.Title = NormalizeTitle(title ?? m.Title, text);
        m.Content = text;
        m.SiteId = siteId;
        m.UpdatedById = actor.UserId;
        m.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        await RecordAsync(db, m, MemoryAction.Update, actor, ct);
        return m;
    }

    public async Task<Memory> DeleteAsync(long id, MemoryActor actor, int? visibleSiteId, CancellationToken ct)
    {
        await using AppDb db = await dbFactory.CreateDbContextAsync(ct);
        Memory m = await FindAsync(db, id, visibleSiteId, ct);
        db.Memories.Remove(m);
        await db.SaveChangesAsync(ct);
        await RecordAsync(db, m, MemoryAction.Delete, actor, ct);
        return m;
    }

    /// <summary>
    /// 回滚到某次变更后的内容：记忆还在就改回去，已删除就按原编号重新建出来（命中次数清零）。
    /// </summary>
    public async Task<Memory> RestoreAsync(long revisionId, MemoryActor actor, CancellationToken ct)
    {
        await using AppDb db = await dbFactory.CreateDbContextAsync(ct);
        MemoryRevision rev = await db.MemoryRevisions.AsNoTracking().FirstOrDefaultAsync(r => r.Id == revisionId, ct)
            ?? throw new CloudToolException($"没有编号为 {revisionId} 的变更记录。");
        if (rev.SiteId is int siteId && !await db.Sites.AnyAsync(s => s.Id == siteId, ct))
        {
            throw new CloudToolException("这条记忆所属的站点已经删除，无法恢复。");
        }

        Memory? m = await db.Memories.FirstOrDefaultAsync(x => x.Id == rev.MemoryId, ct);
        if (m is null)
        {
            bool caseExists = rev.CaseId is long caseId && await db.Cases.AnyAsync(c => c.Id == caseId, ct);
            m = new Memory
            {
                Id = rev.MemoryId,
                Source = actor.Source,
                CaseId = caseExists ? rev.CaseId : null,
                CreatedById = actor.UserId,
            };
            db.Memories.Add(m);
        }

        m.Title = rev.Title;
        m.Content = rev.Content;
        m.SiteId = rev.SiteId;
        m.UpdatedById = actor.UserId;
        m.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        await RecordAsync(db, m, MemoryAction.Restore, actor with { Reason = actor.Reason ?? $"回滚到变更 {rev.Id}" }, ct);
        return m;
    }

    private static async Task RecordAsync(AppDb db, Memory m, string action, MemoryActor actor, CancellationToken ct)
    {
        db.MemoryRevisions.Add(new MemoryRevision
        {
            MemoryId = m.Id,
            Action = action,
            SiteId = m.SiteId,
            Title = m.Title,
            Content = m.Content,
            Source = actor.Source,
            Reason = string.IsNullOrWhiteSpace(actor.Reason) ? null : actor.Reason.Trim(),
            CaseId = actor.CaseId,
            UserId = actor.UserId,
        });
        await db.SaveChangesAsync(ct);
    }

    private static async Task<Memory> FindAsync(AppDb db, long id, int? visibleSiteId, CancellationToken ct)
    {
        Memory? m = await db.Memories.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (m is null || (visibleSiteId is not null && m.SiteId is not null && m.SiteId != visibleSiteId))
        {
            throw new CloudToolException($"没有编号为 #{id} 的记忆。");
        }

        return m;
    }

    private static string Scope(Memory m) => m.SiteId is null ? "" : "（仅本站点）";

    private static string IndexTitle(Memory m)
    {
        if (!string.IsNullOrWhiteSpace(m.Title))
        {
            return m.Title;
        }

        string text = OneLine(m.Content);
        return text.Length <= FallbackTitleLength ? text : text[..FallbackTitleLength] + "…";
    }

    private static string OneLine(string s) => Regex.Replace(s.Trim(), @"\s*\r?\n\s*", "；");
}

/// <summary>
/// 给 agent 的记忆工具。站点、case、提问人在创建时就定了，agent 只能决定内容和是否只对本站点生效。
/// 每轮排查创建一次，同一轮里反复读同一条只算一次命中。
/// </summary>
public static class MemoryTools
{
    public static IEnumerable<ICloudTool> Create(MemoryStore store, Site site, long caseId, int userId)
    {
        var counted = new HashSet<long>();
        MemoryActor Actor(string? reason = null) => new(MemorySource.Agent, caseId, userId, reason);

        return new ICloudTool[]
        {
            new Tool(
                "memory_read",
                "[云端] 读取记忆正文（编号见系统提示词里的「记忆索引」）。索引里标着「需读取」、标题和当前问题相关的记忆，排查前先一次读出来。",
                new JsonObject
                {
                    ["ids"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["items"] = new JsonObject { ["type"] = "integer" },
                        ["description"] = "记忆编号，一次最多 10 个",
                    },
                },
                new[] { "ids" },
                async (args, ct) =>
                {
                    List<long> ids = (args["ids"] as JsonArray ?? new JsonArray())
                        .Select(n => n is JsonValue v && v.TryGetValue(out long id) ? id : 0)
                        .Where(id => id > 0).Distinct().Take(10).ToList();
                    if (ids.Count == 0)
                    {
                        throw new CloudToolException("缺少记忆编号 ids。");
                    }

                    List<Memory> found = await store.ReadAsync(ids, site.Id, counted, ct);
                    var sb = new StringBuilder();
                    foreach (Memory m in found)
                    {
                        sb.AppendLine($"#{m.Id}（{Scope(m, site)}）{(m.Title.Length > 0 ? m.Title : "")}");
                        sb.AppendLine(m.Content);
                        sb.AppendLine();
                    }

                    List<long> missing = ids.Except(found.Select(m => m.Id)).ToList();
                    if (missing.Count > 0)
                    {
                        sb.AppendLine($"没有这些编号的记忆：{string.Join("、", missing.Select(id => $"#{id}"))}");
                    }

                    return sb.ToString().TrimEnd();
                }),
            new Tool(
                "memory_save",
                "[云端] 把运维在对话里教给你的、以后还用得上的知识记下来，以后所有排查都能用上。" +
                "例如单号编码规则、某类数据在哪个库哪张表、哪个库是历史库不用查、某个字段的业务含义。" +
                "只记运维明确说出的或经运维提示后取证证实的事实；不记你的推测、这一次故障的临时状态、密码令牌。" +
                "和已有记忆重复或冲突时，用 memory_update 修改那一条，不要新增。",
                new JsonObject
                {
                    ["title"] = ToolSchema.Prop("string",
                        $"一句话说明什么情况下用得上，不超过 {MemoryStore.MaxTitleLength} 字。以后的排查只看得到标题，靠它决定要不要读正文，" +
                        "所以要写具体的场景和对象，例如「按化验单号查化验数据、判断单号属于哪个业务时」，不要写「单号相关」。正文不超过 " +
                        $"{MemoryStore.InlineContentLength} 字时可以不填"),
                    ["content"] = ToolSchema.Prop("string", $"一条独立、完整、可直接使用的规则，写清对象和结论，不超过 {MemoryStore.MaxContentLength} 字"),
                    ["site_only"] = ToolSchema.Prop("boolean", "只对当前站点成立时为 true（例如这个站点的服务器地址、定制配置）；产品通用的规则不填"),
                },
                new[] { "content" },
                async (args, ct) =>
                {
                    Memory m = await store.AddAsync(ToolSchema.Str(args, "title"), Arg(args, "content"),
                        ToolSchema.Bool(args, "site_only") ? site.Id : null, Actor(), ct);
                    return $"已记住 #{m.Id}（{Scope(m, site)}）：{m.Content}";
                }),
            new Tool(
                "memory_update",
                "[云端] 修改一条已有记忆。运维指出某条记忆不对或过时、要补充，或者你取证发现记忆和事实不符时用。改之前先用 memory_read 读出原文。",
                new JsonObject
                {
                    ["id"] = ToolSchema.Prop("integer", "记忆编号"),
                    ["title"] = ToolSchema.Prop("string", "修改后的标题；不填则保留原标题，内容变了导致原标题不准时要填"),
                    ["content"] = ToolSchema.Prop("string", "修改后的完整内容"),
                    ["site_only"] = ToolSchema.Prop("boolean", "只对当前站点成立时为 true"),
                    ["reason"] = ToolSchema.Prop("string", "为什么改，例如「运维指出……」「db_query 查到……和记忆不符」"),
                },
                new[] { "id", "content", "reason" },
                async (args, ct) =>
                {
                    Memory m = await store.UpdateAsync(Id(args), ToolSchema.Str(args, "title"), Arg(args, "content"),
                        ToolSchema.Bool(args, "site_only") ? site.Id : null, Actor(ToolSchema.Str(args, "reason")), site.Id, ct);
                    return $"已修改 #{m.Id}（{Scope(m, site)}）：{m.Content}";
                }),
            new Tool(
                "memory_delete",
                "[云端] 删除一条记忆。运维说这条不对、没用了，或者你取证确认它已经完全不成立、也没法改正时使用。",
                new JsonObject
                {
                    ["id"] = ToolSchema.Prop("integer", "记忆编号"),
                    ["reason"] = ToolSchema.Prop("string", "为什么删"),
                },
                new[] { "id", "reason" },
                async (args, ct) =>
                {
                    Memory m = await store.DeleteAsync(Id(args), Actor(ToolSchema.Str(args, "reason")), site.Id, ct);
                    return $"已删除 #{m.Id}：{m.Content}";
                }),
        };
    }

    private static string Scope(Memory m, Site site) => m.SiteId is null ? "全局" : $"仅站点 {site.Name}";

    private static string Arg(JsonObject args, string name) =>
        ToolSchema.Str(args, name) ?? throw new CloudToolException($"缺少参数 {name}。");

    private static long Id(JsonObject args)
    {
        int id = ToolSchema.Int(args, "id", 0, 0, int.MaxValue);
        return id > 0 ? id : throw new CloudToolException("缺少记忆编号 id。");
    }

    private sealed class Tool(
        string name, string description, JsonObject properties, string[] required,
        Func<JsonObject, CancellationToken, Task<string>> run) : ICloudTool
    {
        public string Name => name;

        public JsonObject Definition { get; } = ToolSchema.Function(name, description, properties, required);

        public Task<string> ExecuteAsync(JsonObject args, CancellationToken ct) => run(args, ct);
    }
}
