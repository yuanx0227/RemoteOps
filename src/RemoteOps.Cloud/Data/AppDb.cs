using Microsoft.EntityFrameworkCore;

namespace RemoteOps.Cloud.Data;

/// <summary>运维人员账号。管理员是全局角色，其他人按站点授权。</summary>
public sealed class User
{
    public int Id { get; set; }
    public string Username { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string PasswordHash { get; set; } = "";
    public bool IsAdmin { get; set; }

    public bool Disabled { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public List<UserSite> Sites { get; set; } = new();
}

/// <summary>站点。执行器用 SiteId + 令牌接入；令牌只保存哈希。</summary>
public sealed class Site
{
    public int Id { get; set; }

    /// <summary>站点标识，和执行器配置里的 siteId 一致。</summary>
    public string SiteId { get; set; } = "";

    public string Name { get; set; } = "";
    public List<string> Aliases { get; set; } = new();
    public string TokenHash { get; set; } = "";

    /// <summary>站点概况，会放进提示词。</summary>
    public string Description { get; set; } = "";

    // ---- 产品代码仓库（读源码和研发文档用），不配置则不提供读代码的工具 ----

    /// <summary>git 或 svn。</summary>
    public string? RepoType { get; set; }

    public string? RepoUrl { get; set; }

    /// <summary>git 的分支名；svn 的路径，例如 trunk、branches/A厂定制。</summary>
    public string? RepoBranch { get; set; }

    /// <summary>由现场版本号得到标签的规则，{version} 会被替换。git 例如 v{version}；svn 例如 tags/{version}。</summary>
    public string? TagPattern { get; set; }

    /// <summary>研发文档在仓库里的目录，默认 docs/ops。</summary>
    public string? DocsPath { get; set; }

    // ---- 大模型覆盖：LlmBaseUrl 为空表示使用全局配置 ----

    public string? LlmBaseUrl { get; set; }
    public string? LlmModel { get; set; }
    public string? LlmApiKeyEnv { get; set; }
    public string? LlmThinking { get; set; }
    public string? LlmReasoningEffort { get; set; }

    /// <summary>覆盖的模型能不能看图（docs/adr/0020）。只在 LlmBaseUrl 有值时生效，默认不能。</summary>
    public bool LlmImages { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public sealed class UserSite
{
    public int UserId { get; set; }
    public User? User { get; set; }
    public int SiteId { get; set; }
    public Site? Site { get; set; }
}

public static class CaseStatus
{
    public const string Open = "open";
    public const string Closed = "closed";
}

/// <summary>结案评价：答对 / 部分对 / 答错。</summary>
public static class CaseRating
{
    public const string Correct = "correct";
    public const string Partial = "partial";
    public const string Wrong = "wrong";
    public static readonly string[] All = { Correct, Partial, Wrong };
}

/// <summary>没答对的原因，对应 README 评估表的最后一列。</summary>
public static class FailureReason
{
    public static readonly string[] All = { "缺工具", "缺知识", "缺研发文档", "版本不对", "远程查不到", "其他" };
}

/// <summary>针对某个站点的一个问题的一次排查。</summary>
public sealed class Case
{
    public long Id { get; set; }
    public int SiteId { get; set; }
    public Site? Site { get; set; }
    public int UserId { get; set; }
    public User? User { get; set; }

    /// <summary>默认取第一个问题的前几十个字。</summary>
    public string Title { get; set; } = "";

    public string Status { get; set; } = CaseStatus.Open;

    /// <summary>发给大模型的对话历史（不含系统提示词），JSON 数组。</summary>
    public string Messages { get; set; } = "[]";

    public int ToolCalls { get; set; }
    public double AgentSeconds { get; set; }

    /// <summary>最近一次提问时现场上报的产品版本。</summary>
    public string? ProductVersion { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? ClosedAt { get; set; }
    public string? Rating { get; set; }
    public string? FailureReason { get; set; }

    /// <summary>运维结案时填写的真实根因。</summary>
    public string? RootCause { get; set; }

    /// <summary>结案备注，例如「24 小时无活动，自动关闭」。</summary>
    public string? CloseNote { get; set; }

    /// <summary>归档时间，为空表示没有归档。归档只是不在默认列表里显示，不影响结案状态和评估统计。</summary>
    public DateTime? ArchivedAt { get; set; }
}

/// <summary>
/// agent 的记忆：运维在排查中教给它的业务知识（单号规则、数据在哪张表、哪个库是历史库等），以后的排查自动带上。
/// SiteId 为空表示全局记忆，对所有站点生效；否则只对该站点生效。由模型自己记、自己改，每次变更都记在 <see cref="MemoryRevision"/>，运维可以在 Web 端查看、回滚。
/// </summary>
public sealed class Memory
{
    public long Id { get; set; }
    public int? SiteId { get; set; }
    public Site? Site { get; set; }

    /// <summary>一行「什么时候用得上」，放进提示词的记忆索引；正文由 agent 用 memory_read 按需读取。老数据可能为空。</summary>
    public string Title { get; set; } = "";

    public string Content { get; set; } = "";

    /// <summary>被 agent 用 memory_read 读过多少次（每轮排查最多算一次）。最常用的几条会把正文直接放进提示词。</summary>
    public int HitCount { get; set; }

    public DateTime? LastUsedAt { get; set; }

    /// <summary>读过它的 case 结案评价为「答对」的次数（见 <see cref="MemoryUsage"/>）。</summary>
    public int Helpful { get; set; }

    /// <summary>读过它的 case 结案评价为「答错」的次数。答错多于答对的会排到后面，并提示 agent 先取证核实。</summary>
    public int Harmful { get; set; }

    /// <summary>agent（排查中记下）、rootcause（结案时从真实根因提炼）、manual（在 Web 端手动添加）、curator（后台自动整理）。</summary>
    public string Source { get; set; } = MemorySource.Agent;

    /// <summary>从哪个 case 里来的；手动添加的为空。</summary>
    public long? CaseId { get; set; }

    /// <summary>谁教的或谁添加的：排查中记下的是提问的运维。</summary>
    public int? CreatedById { get; set; }
    public User? CreatedBy { get; set; }

    /// <summary>最后修改的人（agent 改的也记提问的运维）。</summary>
    public int? UpdatedById { get; set; }
    public User? UpdatedBy { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public static class MemorySource
{
    public const string Agent = "agent";
    public const string RootCause = "rootcause";
    public const string Manual = "manual";

    /// <summary>后台自动整理（合并重复、补标题、清理没用的）。</summary>
    public const string Curator = "curator";
}

public static class MemoryAction
{
    public const string Create = "create";
    public const string Update = "update";
    public const string Delete = "delete";
    public const string Restore = "restore";
}

/// <summary>
/// 记忆的一次变更（新增、修改、删除、回滚），保存变更后的内容（删除时是删除前的内容）。
/// 记忆由模型自己维护，这张表用来追溯来源和回滚；记忆删了这里的记录还在，所以不建外键。
/// </summary>
public sealed class MemoryRevision
{
    public long Id { get; set; }
    public long MemoryId { get; set; }
    public string Action { get; set; } = MemoryAction.Create;
    public int? SiteId { get; set; }
    public string Title { get; set; } = "";
    public string Content { get; set; } = "";

    /// <summary>谁改的：agent、rootcause、manual（见 <see cref="MemorySource"/>）。</summary>
    public string Source { get; set; } = MemorySource.Agent;

    /// <summary>修改、删除的理由（agent 给出的，例如取证结果和记忆冲突）。</summary>
    public string? Reason { get; set; }

    public long? CaseId { get; set; }
    public int? UserId { get; set; }
    public DateTime Time { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// 某个 case 里 agent 用 memory_read 读过某条记忆。结案评价后按评价给记忆加减分（Rating 记下已经计过哪个评价，不重复计）。
/// </summary>
public sealed class MemoryUsage
{
    public long Id { get; set; }
    public long MemoryId { get; set; }
    public long CaseId { get; set; }
    public DateTime Time { get; set; } = DateTime.UtcNow;

    /// <summary>计分时 case 的评价；为空表示还没计分。</summary>
    public string? Rating { get; set; }
}

/// <summary>一次后台自动整理记忆的结果，用来决定下次什么时候整理，也显示在记忆页上。</summary>
public sealed class MemoryCuration
{
    public long Id { get; set; }

    /// <summary>整理的是哪个站点能看到的记忆（全局 + 该站点）。</summary>
    public int SiteId { get; set; }

    public DateTime Time { get; set; } = DateTime.UtcNow;

    /// <summary>改了几处（合并、改标题、删除各算一处）。</summary>
    public int Changes { get; set; }

    public string Summary { get; set; } = "";
}

/// <summary>排查过程中的一条记录：提问、进度、工具调用、结论、错误、结案。也是审计记录。</summary>
public sealed class CaseEvent
{
    public long Id { get; set; }
    public long CaseId { get; set; }
    public DateTime Time { get; set; } = DateTime.UtcNow;
    public string Kind { get; set; } = "";

    /// <summary>JSON 对象。</summary>
    public string Data { get; set; } = "{}";
}

public static class CaseEventKind
{
    public const string User = "user";
    public const string Progress = "progress";
    public const string Tool = "tool";
    public const string Answer = "answer";
    public const string Error = "error";
    public const string Closed = "closed";

    /// <summary>模型生成的 case 标题（建 case 后异步生成，生成前先用问题的前几十个字）。</summary>
    public const string Title = "title";

    /// <summary>结案后从真实根因提炼出的记忆（排查中 agent 记下的走普通工具事件）。</summary>
    public const string Memory = "memory";

    /// <summary>变更请求的最新状态（提出、确认、执行结果……每次变化记一条，Web 端按请求 ID 取最新的）。</summary>
    public const string Change = "change";

    /// <summary>agent 向运维提的问题（问题、可选的选项、为什么要问）。这一轮到此结束，等运维回答（docs/adr/0017）。</summary>
    public const string Question = "question";
}

public static class ChangeStatus
{
    /// <summary>等待运维确认。</summary>
    public const string Pending = "pending";

    /// <summary>运维已确认，正在执行。</summary>
    public const string Approved = "approved";

    /// <summary>执行成功。</summary>
    public const string Executed = "executed";

    /// <summary>执行出错。</summary>
    public const string Failed = "failed";

    /// <summary>执行器拒绝（前置条件不满足、超过频率上限、签名不对等）。</summary>
    public const string Denied = "denied";

    /// <summary>执行中被运维中止（docs/adr/0015）。</summary>
    public const string Cancelled = "cancelled";

    public const string Rejected = "rejected";
    public const string Expired = "expired";
}

/// <summary>
/// agent 提出的一次变更（docs/adr/0010）。运维确认后由云端签名、执行器验签执行；全过程留在这张表和 case 事件里。
/// </summary>
public sealed class ChangeRequest
{
    public long Id { get; set; }
    public long CaseId { get; set; }
    public int SiteId { get; set; }
    public string Tool { get; set; } = "";

    /// <summary>参数（JSON 对象），确认后原样签名下发。</summary>
    public string Args { get; set; } = "{}";

    /// <summary>agent 给出的理由。</summary>
    public string Reason { get; set; } = "";

    public string Status { get; set; } = ChangeStatus.Pending;

    /// <summary>提问的运维（agent 替谁提出的）。</summary>
    public int RequestedById { get; set; }

    public DateTime RequestedAt { get; set; } = DateTime.UtcNow;

    public int? DecidedById { get; set; }
    public User? DecidedBy { get; set; }
    public DateTime? DecidedAt { get; set; }

    /// <summary>下发给执行器的调用 ID（签名里也有），和执行器本地审计对应。</summary>
    public string? CallId { get; set; }

    public string? Output { get; set; }
    public DateTime? FinishedAt { get; set; }

    /// <summary>结果（拒绝、过期、执行结果）是否已经告诉 agent。</summary>
    public bool Notified { get; set; }

    /// <summary>
    /// 自动确认的：DecidedBy 之前确认过同类的只读诊断命令，并允许这个 case 里不再询问（docs/adr/0018）。
    /// 结果直接作为工具结果返回给 agent，不另开一轮。
    /// </summary>
    public bool AutoApproved { get; set; }
}

public sealed class AppDb(DbContextOptions<AppDb> options) : DbContext(options)
{
    public DbSet<User> Users => Set<User>();
    public DbSet<Site> Sites => Set<Site>();
    public DbSet<UserSite> UserSites => Set<UserSite>();
    public DbSet<Case> Cases => Set<Case>();
    public DbSet<CaseEvent> CaseEvents => Set<CaseEvent>();
    public DbSet<Memory> Memories => Set<Memory>();
    public DbSet<MemoryRevision> MemoryRevisions => Set<MemoryRevision>();
    public DbSet<MemoryUsage> MemoryUsages => Set<MemoryUsage>();
    public DbSet<MemoryCuration> MemoryCurations => Set<MemoryCuration>();
    public DbSet<ChangeRequest> ChangeRequests => Set<ChangeRequest>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<User>(e =>
        {
            e.ToTable("users");
            e.HasIndex(x => x.Username).IsUnique();
            e.Property(x => x.Username).HasMaxLength(64);
            e.Property(x => x.DisplayName).HasMaxLength(64);
        });

        b.Entity<Site>(e =>
        {
            e.ToTable("sites");
            e.HasIndex(x => x.SiteId).IsUnique();
            e.Property(x => x.SiteId).HasMaxLength(64);
            e.Property(x => x.Name).HasMaxLength(128);
        });

        b.Entity<UserSite>(e =>
        {
            e.ToTable("user_sites");
            e.HasKey(x => new { x.UserId, x.SiteId });
            e.HasOne(x => x.User).WithMany(u => u.Sites).HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Site).WithMany().HasForeignKey(x => x.SiteId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<Case>(e =>
        {
            e.ToTable("cases");
            e.Property(x => x.Messages).HasColumnType("jsonb");
            e.Property(x => x.Status).HasMaxLength(16);
            e.HasIndex(x => new { x.Status, x.UpdatedAt });
            e.HasOne(x => x.Site).WithMany().HasForeignKey(x => x.SiteId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<CaseEvent>(e =>
        {
            e.ToTable("case_events");
            e.Property(x => x.Data).HasColumnType("jsonb");
            e.Property(x => x.Kind).HasMaxLength(16);
            e.HasIndex(x => new { x.CaseId, x.Id });
            e.HasOne<Case>().WithMany().HasForeignKey(x => x.CaseId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<Memory>(e =>
        {
            e.ToTable("memories");
            e.Property(x => x.Source).HasMaxLength(16);
            e.Property(x => x.Title).HasMaxLength(MemoryStore.MaxTitleLength);
            e.HasIndex(x => x.SiteId);
            e.HasOne(x => x.Site).WithMany().HasForeignKey(x => x.SiteId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.CreatedBy).WithMany().HasForeignKey(x => x.CreatedById).OnDelete(DeleteBehavior.SetNull);
            e.HasOne(x => x.UpdatedBy).WithMany().HasForeignKey(x => x.UpdatedById).OnDelete(DeleteBehavior.SetNull);
            // case 删除后记忆保留，只是不再能追溯来源。
            e.HasOne<Case>().WithMany().HasForeignKey(x => x.CaseId).OnDelete(DeleteBehavior.SetNull);
        });

        b.Entity<MemoryRevision>(e =>
        {
            e.ToTable("memory_revisions");
            e.Property(x => x.Action).HasMaxLength(16);
            e.Property(x => x.Source).HasMaxLength(16);
            e.Property(x => x.Title).HasMaxLength(MemoryStore.MaxTitleLength);
            e.HasIndex(x => new { x.MemoryId, x.Id });
            e.HasIndex(x => x.Time);
        });

        b.Entity<MemoryUsage>(e =>
        {
            e.ToTable("memory_usages");
            e.Property(x => x.Rating).HasMaxLength(16);
            e.HasIndex(x => new { x.CaseId, x.MemoryId }).IsUnique();
            e.HasIndex(x => x.MemoryId);
            e.HasOne<Memory>().WithMany().HasForeignKey(x => x.MemoryId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Case>().WithMany().HasForeignKey(x => x.CaseId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<MemoryCuration>(e =>
        {
            e.ToTable("memory_curations");
            e.HasIndex(x => new { x.SiteId, x.Id });
            e.HasOne<Site>().WithMany().HasForeignKey(x => x.SiteId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<ChangeRequest>(e =>
        {
            e.ToTable("change_requests");
            e.Property(x => x.Args).HasColumnType("jsonb");
            e.Property(x => x.Tool).HasMaxLength(64);
            e.Property(x => x.Status).HasMaxLength(16);
            e.Property(x => x.CallId).HasMaxLength(32);
            e.HasIndex(x => new { x.CaseId, x.Status });
            e.HasIndex(x => new { x.Status, x.RequestedAt });
            e.HasOne<Case>().WithMany().HasForeignKey(x => x.CaseId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Site>().WithMany().HasForeignKey(x => x.SiteId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<User>().WithMany().HasForeignKey(x => x.RequestedById).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(x => x.DecidedBy).WithMany().HasForeignKey(x => x.DecidedById).OnDelete(DeleteBehavior.SetNull);
        });
    }
}
