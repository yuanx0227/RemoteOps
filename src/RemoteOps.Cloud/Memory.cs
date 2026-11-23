using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using RemoteOps.Cloud.Code;
using RemoteOps.Cloud.Data;

namespace RemoteOps.Cloud;

/// <summary>云端工具参数不对等可以让 agent 自己改正的错误，原样作为工具结果返回给它。</summary>
public sealed class CloudToolException(string message) : Exception(message);

/// <summary>
/// agent 的记忆（见 <see cref="Memory"/>）：读出来放进提示词，增删改给 agent 的工具和 Web 端用。
/// 全局记忆对所有站点生效，站点记忆只对该站点生效。
/// </summary>
public sealed class MemoryStore(IDbContextFactory<AppDb> dbFactory, CloudOptions options)
{
    public const int MaxContentLength = 500;

    // 记忆会进每一次排查的提示词，也会被所有人看到，不能存密码、令牌。
    private static readonly Regex SecretLike = new(
        @"(password|passwd|pwd|secret|token|api[_-]?key|密码|口令|令牌)\s*[:=：是为]\s*\S{3,}",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>放进系统提示词的记忆列表：全局的 + 本站点的。超过长度上限时优先保留最近修改的。</summary>
    public async Task<string> LoadForPromptAsync(int siteId, CancellationToken ct)
    {
        await using AppDb db = await dbFactory.CreateDbContextAsync(ct);
        List<Memory> all = await db.Memories.AsNoTracking()
            .Where(m => m.SiteId == null || m.SiteId == siteId)
            .OrderByDescending(m => m.UpdatedAt)
            .ToListAsync(ct);

        var kept = new List<Memory>();
        int used = 0;
        foreach (Memory m in all)
        {
            used += m.Content.Length + 24;
            if (used > options.MaxMemoryChars)
            {
                break;
            }

            kept.Add(m);
        }

        var sb = new StringBuilder();
        foreach (Memory m in kept.OrderBy(m => m.Id))
        {
            sb.AppendLine($"- [#{m.Id}]{(m.SiteId is null ? "" : "（仅本站点）")} {OneLine(m.Content)}");
        }

        if (kept.Count < all.Count)
        {
            sb.AppendLine($"（还有 {all.Count - kept.Count} 条较早的记忆超出长度上限，没有列出）");
        }

        return sb.ToString();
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

    public async Task<Memory> AddAsync(string content, int? siteId, string source, long? caseId, int? userId, CancellationToken ct)
    {
        await using AppDb db = await dbFactory.CreateDbContextAsync(ct);
        var m = new Memory
        {
            Content = Normalize(content),
            SiteId = siteId,
            Source = source,
            CaseId = caseId,
            CreatedById = userId,
            UpdatedById = userId,
        };
        db.Memories.Add(m);
        await db.SaveChangesAsync(ct);
        return m;
    }

    /// <summary>修改内容和范围。visibleSiteId 不为空时，只能改全局记忆和这个站点的记忆（agent 用）。</summary>
    public async Task<Memory> UpdateAsync(long id, string content, int? siteId, int? userId, int? visibleSiteId, CancellationToken ct)
    {
        await using AppDb db = await dbFactory.CreateDbContextAsync(ct);
        Memory m = await FindAsync(db, id, visibleSiteId, ct);
        m.Content = Normalize(content);
        m.SiteId = siteId;
        m.UpdatedById = userId;
        m.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return m;
    }

    public async Task<Memory> DeleteAsync(long id, int? visibleSiteId, CancellationToken ct)
    {
        await using AppDb db = await dbFactory.CreateDbContextAsync(ct);
        Memory m = await FindAsync(db, id, visibleSiteId, ct);
        db.Memories.Remove(m);
        await db.SaveChangesAsync(ct);
        return m;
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

    private static string OneLine(string s) => Regex.Replace(s.Trim(), @"\s*\r?\n\s*", "；");
}

/// <summary>
/// 给 agent 的记忆工具。站点、case、提问人在创建时就定了，agent 只能决定内容和是否只对本站点生效。
/// </summary>
public static class MemoryTools
{
    public static IEnumerable<ICloudTool> Create(MemoryStore store, Site site, long caseId, int userId) => new ICloudTool[]
    {
        new Tool(
            "memory_save",
            "[云端] 把运维在对话里教给你的、以后还用得上的知识记下来，以后所有排查都会自动带上。" +
            "例如单号编码规则、某类数据在哪个库哪张表、哪个库是历史库不用查、某个字段的业务含义。" +
            "只记运维明确说出的或经运维提示后取证证实的事实；不记你的推测、这一次故障的临时状态、密码令牌。" +
            "和已有记忆重复或冲突时，用 memory_update 修改那一条，不要新增。",
            new JsonObject
            {
                ["content"] = ToolSchema.Prop("string", $"一条独立、完整、可直接使用的规则，写清对象和结论，不超过 {MemoryStore.MaxContentLength} 字"),
                ["site_only"] = ToolSchema.Prop("boolean", "只对当前站点成立时为 true（例如这个站点的服务器地址、定制配置）；产品通用的规则不填"),
            },
            new[] { "content" },
            async (args, ct) =>
            {
                Memory m = await store.AddAsync(Arg(args, "content"), ToolSchema.Bool(args, "site_only") ? site.Id : null,
                    MemorySource.Agent, caseId, userId, ct);
                return $"已记住 #{m.Id}（{Scope(m, site)}）：{m.Content}";
            }),
        new Tool(
            "memory_update",
            "[云端] 修改一条已有记忆（编号见系统提示词里的「记忆」）。运维指出某条记忆不对或过时，或者要补充时用。",
            new JsonObject
            {
                ["id"] = ToolSchema.Prop("integer", "记忆编号"),
                ["content"] = ToolSchema.Prop("string", "修改后的完整内容"),
                ["site_only"] = ToolSchema.Prop("boolean", "只对当前站点成立时为 true"),
            },
            new[] { "id", "content" },
            async (args, ct) =>
            {
                Memory m = await store.UpdateAsync(Id(args), Arg(args, "content"), ToolSchema.Bool(args, "site_only") ? site.Id : null,
                    userId, site.Id, ct);
                return $"已修改 #{m.Id}（{Scope(m, site)}）：{m.Content}";
            }),
        new Tool(
            "memory_delete",
            "[云端] 删除一条记忆。只在运维明确说这条不对、没用了时使用。",
            new JsonObject { ["id"] = ToolSchema.Prop("integer", "记忆编号") },
            new[] { "id" },
            async (args, ct) =>
            {
                Memory m = await store.DeleteAsync(Id(args), site.Id, ct);
                return $"已删除 #{m.Id}：{m.Content}";
            }),
    };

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
