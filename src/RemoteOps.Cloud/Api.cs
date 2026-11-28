using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;
using RemoteOps.Cloud.Data;
using RemoteOps.Protocol;

namespace RemoteOps.Cloud;

public sealed record LoginRequest(string Username, string Password);
public sealed record ChangePasswordRequest(string OldPassword, string NewPassword);
/// <summary>
/// 附件（docs/adr/0020）：Images 每项是 base64 data URL，或这个 case 里已有的图片编号；
/// Files 每项是 POST /api/uploads 返回的令牌，或这个 case 里已有的文件编号（撤回后重新发送）。
/// </summary>
public sealed record CreateCaseRequest(int SiteId, string? Question, List<string>? Images = null, List<string>? Files = null);
/// <summary>Mode：agent 正在回答时怎么处理，queue（默认）或 interject（docs/adr/0016）。Images、Files 同上。</summary>
public sealed record MessageRequest(string? Text, string? Mode = null, List<string>? Images = null, List<string>? Files = null);
public sealed record ApproveRequest(bool Grant = false);
public sealed record CloseCaseRequest(string Rating, string? FailureReason, string? RootCause);

public sealed record SiteRequest(
    string SiteId, string Name, List<string>? Aliases, string? Description,
    string? RepoType, string? RepoUrl, string? RepoBranch, string? TagPattern, string? DocsPath,
    string? LlmBaseUrl, string? LlmModel, string? LlmApiKeyEnv, string? LlmThinking, string? LlmReasoningEffort, bool LlmImages = false);

/// <summary>接入一个待接入的执行器：ExistingSiteId 有值时绑定到已有站点（会更换它的令牌），否则用 SiteId、Name 新建站点。</summary>
public sealed record EnrollRequest(string? PairingCode, int? ExistingSiteId, string? SiteId, string? Name);

public sealed record MemoryRequest(string? Title, string Content, int? SiteId);

public sealed record UserRequest(string? Username, string DisplayName, string? Password, bool IsAdmin, bool Disabled, List<int>? SiteIds);

/// <summary>当前登录的运维人员。</summary>
public sealed record CurrentUser(int Id, string Username, bool IsAdmin)
{
    public static CurrentUser From(ClaimsPrincipal p) => new(
        int.Parse(p.FindFirstValue(ClaimTypes.NameIdentifier)!),
        p.Identity?.Name ?? "",
        p.IsInRole("admin"));
}

public static class Api
{
    public static void MapApi(this WebApplication app)
    {
        RouteGroupBuilder api = app.MapGroup("/api");
        api.MapPost("/auth/login", Login).AllowAnonymous();
        api.MapPost("/auth/logout", async (HttpContext http) =>
        {
            await http.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.Ok();
        });
        api.MapGet("/auth/me", Me).RequireAuthorization();
        api.MapPost("/auth/password", ChangePassword).RequireAuthorization();
        api.MapGet("/meta", () => new { ratings = CaseRating.All, failureReasons = FailureReason.All }).RequireAuthorization();

        RouteGroupBuilder user = api.MapGroup("").RequireAuthorization();
        user.MapGet("/sites", ListSites);
        user.MapGet("/sites/stream", StreamSites);
        user.MapGet("/sites/{id:int}/tools", SiteTools);
        user.MapGet("/cases", ListCases);
        user.MapPost("/cases", CreateCase);
        user.MapGet("/cases/{id:long}", GetCase);
        user.MapPost("/cases/{id:long}/messages", PostMessage);
        user.MapGet("/cases/{id:long}/attachments/{attachmentId}", GetAttachment);
        user.MapPost("/uploads", UploadFile);
        user.MapPost("/cases/{id:long}/cancel", CancelCase);
        user.MapDelete("/cases/{id:long}/pending/{pendingId}", WithdrawPending);
        user.MapPost("/cases/{id:long}/pending/{pendingId}/interject", InterjectPending);
        user.MapPost("/cases/{id:long}/close", CloseCase);
        user.MapPost("/cases/{id:long}/archive", (long id, ClaimsPrincipal p, AppDb db, CaseService cases) => ArchiveCase(id, true, p, db, cases));
        user.MapPost("/cases/{id:long}/unarchive", (long id, ClaimsPrincipal p, AppDb db, CaseService cases) => ArchiveCase(id, false, p, db, cases));
        user.MapDelete("/cases/{id:long}", DeleteCase);
        user.MapPost("/cases/{id:long}/changes/{changeId:long}/approve", ApproveChange);
        user.MapPost("/cases/{id:long}/changes/{changeId:long}/reject", RejectChange);
        user.MapPost("/cases/{id:long}/changes/{changeId:long}/cancel", CancelChange);
        user.MapDelete("/cases/{id:long}/grants/{kind}", RevokeGrant);
        user.MapGet("/cases/{id:long}/stream", StreamCase);
        user.MapGet("/evaluation", Evaluation);
        user.MapGet("/evaluation.csv", EvaluationCsv);
        user.MapGet("/memories", ListMemories);
        user.MapPost("/memories", CreateMemory);
        user.MapPut("/memories/{id:long}", UpdateMemory);
        user.MapDelete("/memories/{id:long}", DeleteMemory);
        user.MapGet("/memories/revisions", ListMemoryRevisions);
        user.MapPost("/memories/revisions/{id:long}/restore", RestoreMemory);
        user.MapGet("/memories/curations", ListCurations);
        user.MapPost("/memories/curate", CurateMemories);

        RouteGroupBuilder admin = api.MapGroup("/admin").RequireAuthorization("admin");
        admin.MapGet("/sites", AdminListSites);
        admin.MapPost("/sites", CreateSite);
        admin.MapPut("/sites/{id:int}", UpdateSite);
        admin.MapPost("/sites/{id:int}/token", ResetToken);
        admin.MapDelete("/sites/{id:int}", DeleteSite);
        admin.MapGet("/executors/pending", ListPendingExecutors);
        admin.MapPost("/executors/pending/{id}/approve", ApproveExecutor);
        admin.MapPost("/executors/pending/{id}/reject", RejectExecutor);
        admin.MapGet("/users", ListUsers);
        admin.MapPost("/users", CreateUser);
        admin.MapPut("/users/{id:int}", UpdateUser);
    }

    // ---------------- 登录 ----------------

    private static async Task<IResult> Login(LoginRequest req, AppDb db, HttpContext http)
    {
        string username = (req.Username ?? "").Trim();
        User? u = await db.Users.FirstOrDefaultAsync(x => x.Username == username);
        if (u is null || u.Disabled || !Secrets.VerifyPassword(req.Password ?? "", u.PasswordHash))
        {
            await Task.Delay(500); // 放慢暴力猜测
            return Results.Json(new { message = "用户名或密码错误" }, statusCode: 401);
        }

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, u.Id.ToString()),
            new(ClaimTypes.Name, u.Username),
        };
        if (u.IsAdmin)
        {
            claims.Add(new Claim(ClaimTypes.Role, "admin"));
        }

        await http.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme,
            new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme)));
        return Results.Ok(UserInfo(u));
    }

    private static object UserInfo(User u) => new { u.Id, u.Username, u.DisplayName, u.IsAdmin };

    private static async Task<IResult> Me(ClaimsPrincipal p, AppDb db)
    {
        CurrentUser me = CurrentUser.From(p);
        User? u = await db.Users.FindAsync(me.Id);
        return u is null || u.Disabled ? Results.Unauthorized() : Results.Ok(UserInfo(u));
    }

    private static async Task<IResult> ChangePassword(ChangePasswordRequest req, ClaimsPrincipal p, AppDb db)
    {
        User u = (await db.Users.FindAsync(CurrentUser.From(p).Id))!;
        if (!Secrets.VerifyPassword(req.OldPassword ?? "", u.PasswordHash))
        {
            return Results.BadRequest(new { message = "原密码不正确" });
        }

        if (string.IsNullOrWhiteSpace(req.NewPassword) || req.NewPassword.Length < 8)
        {
            return Results.BadRequest(new { message = "新密码至少 8 位" });
        }

        u.PasswordHash = Secrets.HashPassword(req.NewPassword);
        await db.SaveChangesAsync();
        return Results.Ok();
    }

    // ---------------- 站点 ----------------

    /// <summary>当前用户能访问的站点（管理员可以访问全部站点）。</summary>
    // ---------------- 记忆 ----------------
    // 全局记忆所有人可见、可改；站点记忆只有能访问该站点的人可见、可改（和 case 的授权一致）。

    private static async Task<IResult> ListMemories(int? siteId, ClaimsPrincipal p, AppDb db)
    {
        CurrentUser me = CurrentUser.From(p);
        IQueryable<int> visible = VisibleSites(db, me).Select(s => s.Id);
        IQueryable<Memory> q = db.Memories.Where(m => m.SiteId == null || visible.Contains(m.SiteId.Value));
        if (siteId is not null)
        {
            q = q.Where(m => m.SiteId == null || m.SiteId == siteId);
        }

        var list = await q.OrderByDescending(m => m.UpdatedAt)
            .Select(m => new
            {
                m.Id,
                m.Title,
                m.Content,
                m.HitCount,
                m.LastUsedAt,
                m.Helpful,
                m.Harmful,
                site = m.Site == null ? null : new { m.Site.Id, m.Site.Name },
                m.Source,
                m.CaseId,
                createdBy = m.CreatedBy == null ? null : m.CreatedBy.DisplayName,
                updatedBy = m.UpdatedBy == null ? null : m.UpdatedBy.DisplayName,
                m.CreatedAt,
                m.UpdatedAt,
            })
            .ToListAsync();
        return Results.Ok(list);
    }

    private static async Task<IResult> CreateMemory(MemoryRequest req, ClaimsPrincipal p, AppDb db, MemoryStore memory)
    {
        CurrentUser me = CurrentUser.From(p);
        if (req.SiteId is not null && !await VisibleSites(db, me).AnyAsync(s => s.Id == req.SiteId))
        {
            return Results.BadRequest(new { message = "没有这个站点的权限" });
        }

        try
        {
            Memory m = await memory.AddAsync(req.Title, req.Content, req.SiteId, new MemoryActor(MemorySource.Manual, null, me.Id), CancellationToken.None);
            return Results.Ok(new { m.Id });
        }
        catch (CloudToolException ex)
        {
            return Results.BadRequest(new { message = ex.Message });
        }
    }

    private static async Task<IResult> UpdateMemory(long id, MemoryRequest req, ClaimsPrincipal p, AppDb db, MemoryStore memory)
    {
        CurrentUser me = CurrentUser.From(p);
        if (!await CanEditMemoryAsync(db, me, id))
        {
            return Results.NotFound();
        }

        if (req.SiteId is not null && !await VisibleSites(db, me).AnyAsync(s => s.Id == req.SiteId))
        {
            return Results.BadRequest(new { message = "没有这个站点的权限" });
        }

        try
        {
            await memory.UpdateAsync(id, req.Title ?? "", req.Content, req.SiteId, new MemoryActor(MemorySource.Manual, null, me.Id), null, CancellationToken.None);
            return Results.Ok();
        }
        catch (CloudToolException ex)
        {
            return Results.BadRequest(new { message = ex.Message });
        }
    }

    private static async Task<IResult> DeleteMemory(long id, ClaimsPrincipal p, AppDb db, MemoryStore memory)
    {
        if (!await CanEditMemoryAsync(db, CurrentUser.From(p), id))
        {
            return Results.NotFound();
        }

        CurrentUser me = CurrentUser.From(p);
        await memory.DeleteAsync(id, new MemoryActor(MemorySource.Manual, null, me.Id), null, CancellationToken.None);
        return Results.Ok();
    }

    /// <summary>记忆的变更记录，最新的在前；memoryId 为空时列出所有能看到的（包括已删除的记忆）。</summary>
    private static async Task<IResult> ListMemoryRevisions(long? memoryId, ClaimsPrincipal p, AppDb db)
    {
        CurrentUser me = CurrentUser.From(p);
        IQueryable<int> visible = VisibleSites(db, me).Select(s => s.Id);
        IQueryable<MemoryRevision> q = db.MemoryRevisions.Where(r => r.SiteId == null || visible.Contains(r.SiteId.Value));
        if (memoryId is not null)
        {
            q = q.Where(r => r.MemoryId == memoryId);
        }

        var list = await q.OrderByDescending(r => r.Id).Take(200)
            .Select(r => new
            {
                r.Id,
                r.MemoryId,
                r.Action,
                r.Title,
                r.Content,
                site = db.Sites.Where(s => s.Id == r.SiteId).Select(s => new { s.Id, s.Name }).FirstOrDefault(),
                r.Source,
                r.Reason,
                r.CaseId,
                user = db.Users.Where(u => u.Id == r.UserId).Select(u => u.DisplayName).FirstOrDefault(),
                r.Time,
                exists = db.Memories.Any(m => m.Id == r.MemoryId),
            })
            .ToListAsync();
        return Results.Ok(list);
    }

    private static async Task<IResult> RestoreMemory(long id, ClaimsPrincipal p, AppDb db, MemoryStore memory)
    {
        CurrentUser me = CurrentUser.From(p);
        IQueryable<int> visible = VisibleSites(db, me).Select(s => s.Id);
        MemoryRevision? rev = await db.MemoryRevisions.AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == id && (r.SiteId == null || visible.Contains(r.SiteId.Value)));
        if (rev is null)
        {
            return Results.NotFound();
        }

        // 记忆后来被改到了自己看不到的站点上，也不能回滚。
        if (await db.Memories.AnyAsync(m => m.Id == rev.MemoryId) && !await CanEditMemoryAsync(db, me, rev.MemoryId))
        {
            return Results.NotFound();
        }

        try
        {
            Memory m = await memory.RestoreAsync(id, new MemoryActor(MemorySource.Manual, null, me.Id), CancellationToken.None);
            return Results.Ok(new { m.Id });
        }
        catch (CloudToolException ex)
        {
            return Results.BadRequest(new { message = ex.Message });
        }
    }

    /// <summary>每个能看到的站点最近一次自动整理的结果。</summary>
    private static async Task<IResult> ListCurations(ClaimsPrincipal p, AppDb db)
    {
        CurrentUser me = CurrentUser.From(p);
        IQueryable<int> visible = VisibleSites(db, me).Select(s => s.Id);
        var list = await db.MemoryCurations
            .Where(c => visible.Contains(c.SiteId)
                && c.Id == db.MemoryCurations.Where(x => x.SiteId == c.SiteId).Max(x => x.Id))
            .OrderByDescending(c => c.Time)
            .Select(c => new
            {
                c.Id,
                site = db.Sites.Where(s => s.Id == c.SiteId).Select(s => new { s.Id, s.Name }).First(),
                c.Time,
                c.Changes,
                c.Summary,
            })
            .ToListAsync();
        return Results.Ok(list);
    }

    /// <summary>立即整理某个站点能看到的记忆（平时由后台按需自动整理，不需要手动触发）。</summary>
    private static async Task<IResult> CurateMemories(int siteId, ClaimsPrincipal p, AppDb db, MemoryCurator curator, CancellationToken ct)
    {
        if (!await VisibleSites(db, CurrentUser.From(p)).AnyAsync(s => s.Id == siteId, ct))
        {
            return Results.NotFound();
        }

        MemoryCuration c = (await curator.CurateAsync(siteId, force: true, ct))!;
        return c is null
            ? Results.Ok(new { changes = 0, summary = "没有记忆" })
            : Results.Ok(new { c.Changes, c.Summary, c.Time });
    }

    private static async Task<bool> CanEditMemoryAsync(AppDb db, CurrentUser me, long id)
    {
        IQueryable<int> visible = VisibleSites(db, me).Select(s => s.Id);
        return await db.Memories.AnyAsync(m => m.Id == id && (m.SiteId == null || visible.Contains(m.SiteId.Value)));
    }

    private static IQueryable<Site> VisibleSites(AppDb db, CurrentUser me) =>
        me.IsAdmin ? db.Sites : db.Sites.Where(s => db.UserSites.Any(us => us.UserId == me.Id && us.SiteId == s.Id));

    private static object SiteState(Site s, ExecutorHub hub, CloudOptions options)
    {
        ExecutorConnection? c = hub.Get(s.SiteId);
        return new
        {
            s.Id,
            s.SiteId,
            s.Name,
            s.Aliases,
            online = c is not null,
            executorVersion = c?.Version,
            productVersion = c?.ProductVersion,
            os = c?.Os,
            connectedAt = c?.ConnectedAt,
            toolCount = c?.Tools.Count ?? 0,
            hasRepo = !string.IsNullOrWhiteSpace(s.RepoUrl),
            // 执行器是否允许变更（executor.json 的 allowChanges）
            allowChanges = c?.Tools.Any(t => t.Risk == RiskLevel.Change),
            // 是否允许 agent 提出执行任意命令（executor.json 的 allowShell）
            allowShell = c?.Tools.Any(t => t.Name == "run_command" && t.Risk == RiskLevel.Change),
            // 这个站点用的模型能不能看图，决定输入框能不能附图（docs/adr/0020）
            imageInput = options.LlmFor(s).SupportsImages,
            // 能不能附文件（交给 DeepSeek Files API 解析）
            fileInput = options.LlmFor(s).SupportsFiles,
        };
    }

    private static async Task<IResult> ListSites(ClaimsPrincipal p, AppDb db, ExecutorHub hub, CloudOptions options)
    {
        List<Site> sites = await VisibleSites(db, CurrentUser.From(p)).OrderBy(s => s.Name).ToListAsync();
        return Results.Ok(sites.Select(s => SiteState(s, hub, options)));
    }

    private static async Task<IResult> SiteTools(int id, ClaimsPrincipal p, AppDb db, ExecutorHub hub)
    {
        Site? s = await VisibleSites(db, CurrentUser.From(p)).FirstOrDefaultAsync(x => x.Id == id);
        if (s is null)
        {
            return Results.NotFound();
        }

        var tools = (hub.Get(s.SiteId)?.Tools ?? new())
            .Select(t => new { t.Name, t.Description, source = t.Risk == RiskLevel.Change ? "现场·变更" : "现场" }).ToList();
        if (!string.IsNullOrWhiteSpace(s.RepoUrl))
        {
            tools.Add(new { Name = "code_list / code_search / code_read", Description = "按现场版本读取产品源码和研发文档", source = "云端" });
        }

        return Results.Ok(tools);
    }

    private static async Task<IResult> AdminListSites(AppDb db, ExecutorHub hub, CloudOptions options)
    {
        List<Site> sites = await db.Sites.OrderBy(s => s.Name).ToListAsync();
        // 删除站点时告诉管理员会连带删掉多少排查和变更记录。
        Dictionary<int, int> caseCounts = await db.Cases.GroupBy(c => c.SiteId)
            .Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count);
        Dictionary<int, int> changeCounts = await db.ChangeRequests.GroupBy(c => c.SiteId)
            .Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count);
        return Results.Ok(sites.Select(s => new
        {
            state = SiteState(s, hub, options),
            caseCount = caseCounts.GetValueOrDefault(s.Id),
            changeCount = changeCounts.GetValueOrDefault(s.Id),
            s.Description,
            s.RepoType,
            s.RepoUrl,
            s.RepoBranch,
            s.TagPattern,
            s.DocsPath,
            s.LlmBaseUrl,
            s.LlmModel,
            s.LlmApiKeyEnv,
            s.LlmThinking,
            s.LlmReasoningEffort,
            s.LlmImages,
        }));
    }

    private static string? Validate(SiteRequest r)
    {
        if (string.IsNullOrWhiteSpace(r.SiteId) || !System.Text.RegularExpressions.Regex.IsMatch(r.SiteId.Trim(), "^[A-Za-z0-9_-]{1,64}$"))
        {
            return "站点标识只能包含字母、数字、下划线和短横线";
        }

        if (string.IsNullOrWhiteSpace(r.Name))
        {
            return "站点名称不能为空";
        }

        if (!string.IsNullOrWhiteSpace(r.RepoUrl) && r.RepoType is not ("git" or "svn"))
        {
            return "仓库类型只能是 git 或 svn";
        }

        return null;
    }

    private static void Apply(Site s, SiteRequest r)
    {
        static string? N(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim();
        s.SiteId = r.SiteId.Trim();
        s.Name = r.Name.Trim();
        s.Aliases = (r.Aliases ?? new()).Select(a => a.Trim()).Where(a => a.Length > 0).Distinct().ToList();
        s.Description = r.Description?.Trim() ?? "";
        s.RepoType = N(r.RepoUrl) is null ? null : N(r.RepoType);
        s.RepoUrl = N(r.RepoUrl);
        s.RepoBranch = N(r.RepoBranch);
        s.TagPattern = N(r.TagPattern);
        s.DocsPath = N(r.DocsPath);
        s.LlmBaseUrl = N(r.LlmBaseUrl);
        s.LlmModel = N(r.LlmModel);
        s.LlmApiKeyEnv = N(r.LlmApiKeyEnv);
        s.LlmThinking = N(r.LlmThinking);
        s.LlmReasoningEffort = N(r.LlmReasoningEffort);
        s.LlmImages = r.LlmImages;
    }

    private static async Task<IResult> CreateSite(SiteRequest req, AppDb db)
    {
        if (Validate(req) is { } error)
        {
            return Results.BadRequest(new { message = error });
        }

        if (await db.Sites.AnyAsync(s => s.SiteId == req.SiteId.Trim()))
        {
            return Results.BadRequest(new { message = "站点标识已存在" });
        }

        string token = Secrets.NewToken();
        var site = new Site { TokenHash = Secrets.HashToken(token) };
        Apply(site, req);
        db.Sites.Add(site);
        await db.SaveChangesAsync();
        return Results.Ok(new { site.Id, token });
    }

    private static async Task<IResult> UpdateSite(int id, SiteRequest req, AppDb db, ExecutorHub hub)
    {
        if (Validate(req) is { } error)
        {
            return Results.BadRequest(new { message = error });
        }

        Site? site = await db.Sites.FindAsync(id);
        if (site is null)
        {
            return Results.NotFound();
        }

        if (site.SiteId != req.SiteId.Trim())
        {
            if (await db.Sites.AnyAsync(s => s.SiteId == req.SiteId.Trim() && s.Id != id))
            {
                return Results.BadRequest(new { message = "站点标识已存在" });
            }

            // 在线连接是按旧标识登记的，断开让它重连；云端按令牌识别站点，执行器不用改配置。
            hub.Disconnect(site.SiteId);
        }

        Apply(site, req);
        await db.SaveChangesAsync();
        return Results.Ok();
    }

    private static async Task<IResult> ResetToken(int id, AppDb db, ExecutorHub hub)
    {
        Site? site = await db.Sites.FindAsync(id);
        if (site is null)
        {
            return Results.NotFound();
        }

        string token = Secrets.NewToken();
        site.TokenHash = Secrets.HashToken(token);
        await db.SaveChangesAsync();
        hub.Disconnect(site.SiteId);
        return Results.Ok(new { token });
    }

    private static async Task<IResult> DeleteSite(
        int id, ClaimsPrincipal p, AppDb db, CaseService cases, ExecutorHub hub, ILogger<CaseService> logger)
    {
        Site? site = await db.Sites.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id);
        if (site is null)
        {
            return Results.NotFound();
        }

        int caseCount = await db.Cases.CountAsync(c => c.SiteId == id);
        if (await cases.DeleteSiteAsync(id) is { } error)
        {
            return Results.Conflict(new { message = error });
        }

        // 执行器拿着已失效的令牌重连时会回到「待接入的执行器」。
        hub.Disconnect(site.SiteId);
        // 排查记录和审计事件随站点一起删了，留一条日志备查。
        logger.LogInformation("{User} 删除了站点 {Site}「{Name}」，连同 {Count} 个 case",
            CurrentUser.From(p).Username, site.SiteId, site.Name, caseCount);
        return Results.Ok();
    }

    // ---------------- 执行器接入（docs/adr/0014） ----------------

    private static IResult ListPendingExecutors(ExecutorHub hub) =>
        Results.Ok(hub.ListPending().Select(x => new
        {
            x.Id,
            x.Hostname,
            x.RemoteIp,
            x.Os,
            x.Version,
            x.ProductVersion,
            x.ConnectedAt,
        }));

    private static async Task<IResult> ApproveExecutor(
        string id, EnrollRequest req, ClaimsPrincipal p, AppDb db, ExecutorHub hub, ILogger<ExecutorHub> logger)
    {
        if (hub.CheckPairingCode(id, req.PairingCode) is { } codeError)
        {
            return Results.BadRequest(new { message = codeError });
        }

        string token = Secrets.NewToken();
        Site? site;
        bool created = false;
        if (req.ExistingSiteId is int existingId)
        {
            site = await db.Sites.FindAsync(existingId);
            if (site is null)
            {
                return Results.NotFound(new { message = "站点不存在" });
            }

            // 先存令牌再下发：执行器收到后会马上用它重连。原来的执行器（如果有）随之失效。
            site.TokenHash = Secrets.HashToken(token);
            await db.SaveChangesAsync();
            hub.Disconnect(site.SiteId);
        }
        else
        {
            var siteReq = new SiteRequest(req.SiteId ?? "", req.Name ?? "", null, null, null, null, null, null, null, null, null, null, null, null);
            if (Validate(siteReq) is { } error)
            {
                return Results.BadRequest(new { message = error });
            }

            if (await db.Sites.AnyAsync(s => s.SiteId == siteReq.SiteId.Trim()))
            {
                return Results.BadRequest(new { message = "站点标识已存在" });
            }

            site = new Site { TokenHash = Secrets.HashToken(token) };
            Apply(site, siteReq);
            db.Sites.Add(site);
            await db.SaveChangesAsync();
            created = true;
        }

        if (!await hub.CompleteEnrollAsync(id, site, token, CancellationToken.None))
        {
            if (created)
            {
                db.Sites.Remove(site);
                await db.SaveChangesAsync();
                return Results.BadRequest(new { message = "执行器在接入前断开了，站点没有创建。等它重新出现在待接入列表里再接入" });
            }

            return Results.BadRequest(new { message = $"执行器在接入前断开了。{site.Name} 的令牌已经更换，等执行器重新出现在待接入列表里再接入一次" });
        }

        logger.LogInformation("{User} 把执行器接入了站点 {Name}（{SiteId}）{How}",
            CurrentUser.From(p).Username, site.Name, site.SiteId, created ? "，新建站点" : "，更换了原有令牌");
        return Results.Ok(new { site.Id, site.SiteId, site.Name, created });
    }

    private static async Task<IResult> RejectExecutor(string id, ExecutorHub hub) =>
        await hub.RejectAsync(id) ? Results.Ok() : Results.NotFound(new { message = "这个执行器已经断开，或者已被处理" });

    // ---------------- 账号 ----------------

    private static async Task<IResult> ListUsers(AppDb db)
    {
        var users = await db.Users.Include(u => u.Sites).OrderBy(u => u.Username).ToListAsync();
        return Results.Ok(users.Select(u => new
        {
            u.Id, u.Username, u.DisplayName, u.IsAdmin, u.Disabled, u.CreatedAt,
            siteIds = u.Sites.Select(s => s.SiteId).ToList(),
        }));
    }

    private static async Task<IResult> CreateUser(UserRequest req, AppDb db)
    {
        string username = req.Username?.Trim() ?? "";
        if (!System.Text.RegularExpressions.Regex.IsMatch(username, "^[A-Za-z0-9_.-]{2,64}$"))
        {
            return Results.BadRequest(new { message = "用户名只能包含字母、数字、下划线、点和短横线（2–64 位）" });
        }

        if (string.IsNullOrWhiteSpace(req.Password) || req.Password.Length < 8)
        {
            return Results.BadRequest(new { message = "密码至少 8 位" });
        }

        if (await db.Users.AnyAsync(u => u.Username == username))
        {
            return Results.BadRequest(new { message = "用户名已存在" });
        }

        var user = new User
        {
            Username = username,
            DisplayName = string.IsNullOrWhiteSpace(req.DisplayName) ? username : req.DisplayName.Trim(),
            PasswordHash = Secrets.HashPassword(req.Password),
            IsAdmin = req.IsAdmin,
            Sites = (req.SiteIds ?? new()).Distinct().Select(id => new UserSite { SiteId = id }).ToList(),
        };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return Results.Ok(new { user.Id });
    }

    private static async Task<IResult> UpdateUser(int id, UserRequest req, ClaimsPrincipal p, AppDb db)
    {
        User? user = await db.Users.Include(u => u.Sites).FirstOrDefaultAsync(u => u.Id == id);
        if (user is null)
        {
            return Results.NotFound();
        }

        if (user.Id == CurrentUser.From(p).Id && (!req.IsAdmin || req.Disabled))
        {
            return Results.BadRequest(new { message = "不能取消自己的管理员身份或禁用自己" });
        }

        if (!string.IsNullOrEmpty(req.Password))
        {
            if (req.Password.Length < 8)
            {
                return Results.BadRequest(new { message = "密码至少 8 位" });
            }

            user.PasswordHash = Secrets.HashPassword(req.Password);
        }

        user.DisplayName = string.IsNullOrWhiteSpace(req.DisplayName) ? user.Username : req.DisplayName.Trim();
        user.IsAdmin = req.IsAdmin;
        user.Disabled = req.Disabled;
        user.Sites.Clear();
        foreach (int siteId in (req.SiteIds ?? new()).Distinct())
        {
            user.Sites.Add(new UserSite { UserId = user.Id, SiteId = siteId });
        }

        await db.SaveChangesAsync();
        return Results.Ok();
    }

    // ---------------- case ----------------

    private static async Task<Case?> FindCaseAsync(AppDb db, CurrentUser me, long id)
    {
        IQueryable<int> visible = VisibleSites(db, me).Select(s => s.Id);
        return await db.Cases.Include(c => c.Site).Include(c => c.User)
            .Where(c => c.Id == id && visible.Contains(c.SiteId))
            .FirstOrDefaultAsync();
    }

    private static object CaseSummary(Case c, CaseService cases) => new
    {
        c.Id,
        c.Title,
        c.Status,
        running = cases.IsRunning(c.Id),
        pending = cases.Pending(c.Id).Select(PendingDto),
        grants = cases.Grants(c.Id).Select(GrantDto),
        site = new { c.Site!.Id, c.Site.SiteId, c.Site.Name },
        user = c.User!.DisplayName,
        c.ToolCalls,
        c.AgentSeconds,
        c.ProductVersion,
        c.CreatedAt,
        c.UpdatedAt,
        c.ClosedAt,
        c.Rating,
        c.FailureReason,
        c.RootCause,
        c.CloseNote,
        c.ArchivedAt,
    };

    private static async Task<IResult> ListCases(ClaimsPrincipal p, AppDb db, CaseService cases, string? status, int? siteId, bool? mine, bool? archived)
    {
        CurrentUser me = CurrentUser.From(p);
        IQueryable<int> visible = VisibleSites(db, me).Select(s => s.Id);
        IQueryable<Case> q = db.Cases.Include(c => c.Site).Include(c => c.User)
            .Where(c => visible.Contains(c.SiteId))
            .WhereArchived(archived == true);
        if (!string.IsNullOrEmpty(status))
        {
            q = q.Where(c => c.Status == status);
        }

        if (siteId is not null)
        {
            q = q.Where(c => c.SiteId == siteId);
        }

        if (mine == true)
        {
            q = q.Where(c => c.UserId == me.Id);
        }

        List<Case> list = await q.OrderByDescending(c => c.UpdatedAt).Take(200).ToListAsync();
        return Results.Ok(list.Select(c => CaseSummary(c, cases)));
    }

    private static async Task<IResult> CreateCase(
        CreateCaseRequest req, ClaimsPrincipal p, AppDb db, CaseService cases, CaseAttachmentStore store, CloudOptions options)
    {
        CurrentUser me = CurrentUser.From(p);
        string question = req.Question?.Trim() ?? "";
        bool hasAttachments = req.Images is { Count: > 0 } || req.Files is { Count: > 0 };
        if (question.Length == 0 && !hasAttachments)
        {
            return Results.BadRequest(new { message = "请描述问题" });
        }

        Site? site = await VisibleSites(db, me).FirstOrDefaultAsync(s => s.Id == req.SiteId);
        if (site is null)
        {
            return Results.BadRequest(new { message = "没有这个站点的权限" });
        }

        if (AttachmentError(site, options, req.Images, req.Files) is { } attachmentError)
        {
            return Results.BadRequest(new { message = attachmentError });
        }

        string title = question.Length > 0 ? question : req.Files is { Count: > 0 } ? req.Files.Count + " 个附件" : "（图片）";
        var c = new Case
        {
            SiteId = req.SiteId,
            UserId = me.Id,
            Title = title.Length <= 40 ? title : title[..40] + "…",
        };
        db.Cases.Add(c);
        await db.SaveChangesAsync();

        // 附件按 case 存放，有了 case 编号才能保存；保存失败就把刚建的 case 删掉，免得留下一个空 case。
        Attachments attached;
        try
        {
            attached = new Attachments(store.AcceptImages(c.Id, req.Images), store.AcceptFiles(c.Id, me.Id, req.Files));
        }
        catch (AttachmentException ex)
        {
            store.DeleteCase(c.Id);
            await db.Cases.Where(x => x.Id == c.Id).ExecuteDeleteAsync();
            return Results.BadRequest(new { message = ex.Message });
        }

        if (question.Length == 0 && attached.Files.Count > 0)
        {
            // 只发了文件时用文件名当临时标题。
            string names = string.Join("、", attached.Files.Select(f => f.Name));
            string fileTitle = names.Length <= 40 ? names : names[..40] + "…";
            await db.Cases.Where(x => x.Id == c.Id).ExecuteUpdateAsync(x => x.SetProperty(y => y.Title, fileTitle));
        }

        await cases.AskAsync(c.Id, me.Id, question, attached: attached);
        if (question.Length > 0)
        {
            cases.GenerateTitleInBackground(c.Id, question);
        }

        return Results.Ok(new { c.Id });
    }

    /// <summary>附件的检查：模型能不能看图、能不能读文件，数量是否超限。可以附时返回 null。</summary>
    private static string? AttachmentError(Site site, CloudOptions options, List<string>? images, List<string>? files)
    {
        LlmOptions llm = options.LlmFor(site);
        if (images is { Count: > 0 } && !llm.SupportsImages)
        {
            return "这个站点使用的模型不能看图，请用文字描述";
        }

        if (files is { Count: > 0 } && !llm.SupportsFiles)
        {
            return "这个站点使用的模型不能读文件，请把需要的内容粘贴成文字";
        }

        if (images?.Count > CaseAttachmentStore.MaxImagesPerMessage)
        {
            return $"一条消息最多附 {CaseAttachmentStore.MaxImagesPerMessage} 张图片";
        }

        return files?.Count > CaseAttachmentStore.MaxFilesPerMessage ? $"一条消息最多附 {CaseAttachmentStore.MaxFilesPerMessage} 个文件" : null;
    }

    /// <summary>
    /// 暂存一个要附在消息里的文件（docs/adr/0020），返回发消息时用的令牌。新建排查时还没有 case，所以先单独上传。
    /// 只在本地暂存，发消息、agent 开始这一轮时才上传给 DeepSeek 解析。
    /// </summary>
    private static async Task<IResult> UploadFile(HttpContext http, ClaimsPrincipal p, CaseAttachmentStore store)
    {
        // 默认请求体上限 30 MB，加上 multipart 的开销放宽一点；单个文件的上限由 StageAsync 检查。
        if (http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        {
            limit.MaxRequestBodySize = CaseAttachmentStore.MaxFileBytes + 1024 * 1024;
        }

        if (!http.Request.HasFormContentType)
        {
            return Results.BadRequest(new { message = "请用表单上传文件" });
        }

        IFormCollection form;
        try
        {
            form = await http.Request.ReadFormAsync(http.RequestAborted);
        }
        catch (Exception ex) when (ex is InvalidDataException or Microsoft.AspNetCore.Http.BadHttpRequestException)
        {
            return Results.BadRequest(new { message = $"文件太大，单个文件不能超过 {CaseAttachmentStore.MaxFileBytes / 1024 / 1024} MB" });
        }

        if (form.Files.Count != 1)
        {
            return Results.BadRequest(new { message = "一次上传一个文件" });
        }

        IFormFile file = form.Files[0];
        try
        {
            await using Stream content = file.OpenReadStream();
            (string token, string name, long size) = await store.StageAsync(CurrentUser.From(p).Id, file.FileName, content, http.RequestAborted);
            return Results.Ok(new { token, name, size });
        }
        catch (AttachmentException ex)
        {
            return Results.BadRequest(new { message = ex.Message });
        }
    }

    /// <summary>页面上显示图片、下载文件。按 case 的权限检查。</summary>
    private static async Task<IResult> GetAttachment(long id, string attachmentId, ClaimsPrincipal p, AppDb db, CaseAttachmentStore store)
    {
        if (await FindCaseAsync(db, CurrentUser.From(p), id) is null)
        {
            return Results.NotFound();
        }

        if (store.Open(id, attachmentId) is not { } a)
        {
            return Results.NotFound();
        }

        // 附件编号对应的内容不会变，浏览器可以一直缓存。
        return Results.File(a.Path, a.ContentType, a.DownloadName,
            entityTag: new Microsoft.Net.Http.Headers.EntityTagHeaderValue($"\"{attachmentId}\""));
    }

    private static async Task<IResult> GetCase(long id, ClaimsPrincipal p, AppDb db, CaseService cases)
    {
        Case? c = await FindCaseAsync(db, CurrentUser.From(p), id);
        if (c is null)
        {
            return Results.NotFound();
        }

        List<CaseEvent> events = await db.CaseEvents.Where(e => e.CaseId == id).OrderBy(e => e.Id).ToListAsync();
        return Results.Ok(new { @case = CaseSummary(c, cases), events = events.Select(EventDto) });
    }

    private static object EventDto(CaseEvent e) => new { e.Id, e.Time, e.Kind, data = JsonNode.Parse(e.Data) };

    private static async Task<IResult> PostMessage(
        long id, MessageRequest req, ClaimsPrincipal p, AppDb db, CaseService cases, CaseAttachmentStore store, CloudOptions options)
    {
        CurrentUser me = CurrentUser.From(p);
        Case? c = await FindCaseAsync(db, me, id);
        if (c is null)
        {
            return Results.NotFound();
        }

        if (c.Status == CaseStatus.Closed)
        {
            return Results.BadRequest(new { message = "case 已结案。新问题请新建一个 case" });
        }

        string text = req.Text?.Trim() ?? "";
        if (text.Length == 0 && req.Images is not { Count: > 0 } && req.Files is not { Count: > 0 })
        {
            return Results.BadRequest(new { message = "内容不能为空" });
        }

        if (AttachmentError(c.Site!, options, req.Images, req.Files) is { } attachmentError)
        {
            return Results.BadRequest(new { message = attachmentError });
        }

        Attachments attached;
        try
        {
            attached = new Attachments(store.AcceptImages(id, req.Images), store.AcceptFiles(id, me.Id, req.Files));
        }
        catch (AttachmentException ex)
        {
            return Results.BadRequest(new { message = ex.Message });
        }

        // agent 正在回答时默认排队，也可以插话（docs/adr/0016）。
        string mode = InputMode.IsValid(req.Mode) ? req.Mode! : InputMode.Queue;
        AskOutcome outcome = await cases.AskAsync(id, me.Id, text, mode, attached);
        if (outcome == AskOutcome.QueueFull)
        {
            return Results.Conflict(new { message = $"已经有 {CaseInbox.MaxPerCase} 条消息在等 agent 处理，请等它答完或先停止" });
        }

        // 在已归档的 case 里继续追问，说明它又在用了，自动取消归档。
        if (c.ArchivedAt is not null)
        {
            await cases.SetArchivedAsync(id, false);
        }

        return Results.Accepted(value: new { queued = outcome == AskOutcome.Queued });
    }

    private static object PendingDto(PendingInput i) =>
        new { i.Id, i.Text, i.Mode, i.UserId, i.At, i.Attachments.Images, i.Attachments.Files };

    private static async Task<IResult> WithdrawPending(long id, string pendingId, ClaimsPrincipal p, AppDb db, CaseService cases)
    {
        if (await FindCaseAsync(db, CurrentUser.From(p), id) is null)
        {
            return Results.NotFound();
        }

        PendingInput? removed = cases.Withdraw(id, pendingId);
        return removed is null
            ? Results.BadRequest(new { message = "这条消息已经交给 agent 了" })
            : Results.Ok(new { removed.Text, removed.Attachments.Images, removed.Attachments.Files });
    }

    private static async Task<IResult> InterjectPending(long id, string pendingId, ClaimsPrincipal p, AppDb db, CaseService cases)
    {
        if (await FindCaseAsync(db, CurrentUser.From(p), id) is null)
        {
            return Results.NotFound();
        }

        return cases.Interject(id, pendingId) ? Results.Ok() : Results.BadRequest(new { message = "这条消息已经交给 agent 了" });
    }

    private static async Task<IResult> CancelCase(long id, ClaimsPrincipal p, AppDb db, CaseService cases)
    {
        Case? c = await FindCaseAsync(db, CurrentUser.From(p), id);
        if (c is null)
        {
            return Results.NotFound();
        }

        // 还没交给 agent 的消息一并取消，返回给界面放回输入框。
        List<PendingInput> withdrawn = cases.Cancel(id);
        return Results.Ok(new { withdrawn = withdrawn.Select(i => new { i.Text, i.Attachments.Images, i.Attachments.Files }) });
    }

    private static async Task<IResult> CloseCase(long id, CloseCaseRequest req, ClaimsPrincipal p, AppDb db, CaseService cases, ChangeService changes)
    {
        CurrentUser me = CurrentUser.From(p);
        Case? c = await FindCaseAsync(db, me, id);
        if (c is null)
        {
            return Results.NotFound();
        }

        if (c.Status == CaseStatus.Closed)
        {
            return Results.BadRequest(new { message = "case 已经结案" });
        }

        if (changes.IsExecuting(id))
        {
            return Results.BadRequest(new { message = "有变更正在执行，先中止或等结果出来再结案" });
        }

        if (!CaseRating.All.Contains(req.Rating))
        {
            return Results.BadRequest(new { message = "请选择评价：答对 / 部分对 / 答错" });
        }

        if (req.Rating != CaseRating.Correct && !FailureReason.All.Contains(req.FailureReason))
        {
            return Results.BadRequest(new { message = "没答对时请选择原因" });
        }

        if (req.Rating != CaseRating.Correct && string.IsNullOrWhiteSpace(req.RootCause))
        {
            // 没答对的 case 是评估和补知识的依据，不知道真实根因就没法判断该补什么。
            return Results.BadRequest(new { message = "没答对时请填写真实根因" });
        }

        await cases.CloseAsync(id, me.Id, req.Rating, req.FailureReason, req.RootCause?.Trim(), null);
        return Results.Ok();
    }

    // 归档、删除和查看一样按站点授权：能看到这个 case 的人都可以操作。

    private static async Task<IResult> ArchiveCase(long id, bool archived, ClaimsPrincipal p, AppDb db, CaseService cases)
    {
        if (await FindCaseAsync(db, CurrentUser.From(p), id) is null)
        {
            return Results.NotFound();
        }

        await cases.SetArchivedAsync(id, archived);
        return Results.Ok();
    }

    private static async Task<IResult> DeleteCase(long id, ClaimsPrincipal p, AppDb db, CaseService cases, ILogger<CaseService> logger)
    {
        CurrentUser me = CurrentUser.From(p);
        Case? c = await FindCaseAsync(db, me, id);
        if (c is null)
        {
            return Results.NotFound();
        }

        string? error = await cases.DeleteAsync(id);
        if (error is not null)
        {
            return Results.Conflict(new { message = error });
        }

        // 事件（审计记录）随 case 一起删了，留一条日志备查。
        logger.LogInformation("{User} 删除了 case #{Id}：站点 {Site}「{Title}」", me.Username, id, c.Site!.SiteId, c.Title);
        return Results.Ok();
    }

    // ---------------- 变更确认 ----------------

    private static object GrantDto(CommandGrant g) => new { g.Kind, by = g.DisplayName, g.At };

    private static async Task<IResult> RevokeGrant(long id, string kind, ClaimsPrincipal p, AppDb db, CaseService cases)
    {
        if (await FindCaseAsync(db, CurrentUser.From(p), id) is null)
        {
            return Results.NotFound();
        }

        cases.RevokeGrant(id, kind);
        return Results.Ok();
    }

    private static async Task<IResult> ApproveChange(long id, long changeId, ApproveRequest? req, ClaimsPrincipal p, AppDb db, ChangeService changes)
    {
        CurrentUser me = CurrentUser.From(p);
        if (await FindCaseAsync(db, me, id) is null)
        {
            return Results.NotFound();
        }

        // 能访问这个站点的运维都可以确认（docs/adr/0010）。
        User u = await db.Users.AsNoTracking().FirstAsync(x => x.Id == me.Id);
        // grant：同时允许这个 case 里同类的只读诊断命令不再询问（docs/adr/0018）。
        string? error = await changes.ApproveAsync(id, changeId, u, req?.Grant == true);
        return error is null ? Results.Ok() : Results.BadRequest(new { message = error });
    }

    private static async Task<IResult> RejectChange(long id, long changeId, ClaimsPrincipal p, AppDb db, ChangeStore store)
    {
        CurrentUser me = CurrentUser.From(p);
        if (await FindCaseAsync(db, me, id) is null)
        {
            return Results.NotFound();
        }

        string? error = await store.RejectAsync(id, changeId, me.Id);
        return error is null ? Results.Ok() : Results.BadRequest(new { message = error });
    }

    private static async Task<IResult> CancelChange(long id, long changeId, ClaimsPrincipal p, AppDb db, ChangeService changes)
    {
        CurrentUser me = CurrentUser.From(p);
        if (await FindCaseAsync(db, me, id) is null)
        {
            return Results.NotFound();
        }

        // 和确认一样，能访问这个站点的运维都可以中止（docs/adr/0015）。
        User u = await db.Users.AsNoTracking().FirstAsync(x => x.Id == me.Id);
        string? error = await changes.CancelAsync(id, changeId, u);
        return error is null ? Results.Ok() : Results.BadRequest(new { message = error });
    }

    /// <summary>用 SSE 推送排查过程。断线重连时用 after 指定已收到的最后一个事件 ID。</summary>
    private static async Task StreamCase(long id, long? after, HttpContext http, ClaimsPrincipal p,
        IDbContextFactory<AppDb> dbFactory, CaseEventBus bus, CaseService cases)
    {
        CurrentUser me = CurrentUser.From(p);
        await using (AppDb db = await dbFactory.CreateDbContextAsync())
        {
            if (await FindCaseAsync(db, me, id) is null)
            {
                http.Response.StatusCode = 404;
                return;
            }
        }

        http.Response.Headers.ContentType = "text/event-stream";
        http.Response.Headers.CacheControl = "no-cache";
        http.Response.Headers["X-Accel-Buffering"] = "no";
        long last = after ?? (long.TryParse(http.Request.Headers["Last-Event-ID"], out long h) ? h : 0);
        CancellationToken ct = http.RequestAborted;
        string? lastState = null;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                Task waiter = bus.Waiter(id);
                await using (AppDb db = await dbFactory.CreateDbContextAsync(ct))
                {
                    List<CaseEvent> events = await db.CaseEvents.Where(e => e.CaseId == id && e.Id > last).OrderBy(e => e.Id).ToListAsync(ct);
                    foreach (CaseEvent e in events)
                    {
                        await WriteSse(http, "event", e.Id, JsonSerializer.Serialize(EventDto(e), SseJson), ct);
                        last = e.Id;
                    }
                }

                // 运行状态或待发消息（docs/adr/0016）变了才推。
                string state = JsonSerializer.Serialize(new { running = cases.IsRunning(id), pending = cases.Pending(id).Select(PendingDto), grants = cases.Grants(id).Select(GrantDto) }, SseJson);
                if (state != lastState)
                {
                    await WriteSse(http, "state", null, state, ct);
                    lastState = state;
                }

                await http.Response.Body.FlushAsync(ct);
                try
                {
                    await waiter.WaitAsync(TimeSpan.FromSeconds(15), ct);
                }
                catch (TimeoutException)
                {
                    await http.Response.WriteAsync(": keep-alive\n\n", ct);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 浏览器关闭了页面。
        }
    }

    /// <summary>
    /// 执行器上线、离线、等待接入时推送一个 changed 事件（不带数据），Web 端收到后重新拉取站点列表，
    /// 可见范围仍由列表接口决定。连上时先推一次，断线重连后也能拿到最新状态。
    /// </summary>
    private static async Task StreamSites(HttpContext http, ExecutorHub hub)
    {
        http.Response.Headers.ContentType = "text/event-stream";
        http.Response.Headers.CacheControl = "no-cache";
        http.Response.Headers["X-Accel-Buffering"] = "no";
        CancellationToken ct = http.RequestAborted;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                Task changed = hub.Changed;
                await http.Response.WriteAsync("event: changed\ndata: {}\n\n", ct);
                await http.Response.Body.FlushAsync(ct);
                while (true)
                {
                    try
                    {
                        await changed.WaitAsync(TimeSpan.FromSeconds(15), ct);
                        break;
                    }
                    catch (TimeoutException)
                    {
                        await http.Response.WriteAsync(": keep-alive\n\n", ct);
                        await http.Response.Body.FlushAsync(ct);
                    }
                }

                // 合并短时间内的连续变化（例如接入时的离开待接入 + 上线），少触发几次刷新。
                await Task.Delay(300, ct);
            }
        }
        catch (OperationCanceledException)
        {
            // 浏览器关闭了页面。
        }
    }

    private static readonly JsonSerializerOptions SseJson = new(JsonSerializerDefaults.Web)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static async Task WriteSse(HttpContext http, string eventName, long? id, string json, CancellationToken ct)
    {
        var sb = new StringBuilder();
        if (id is not null)
        {
            sb.Append("id: ").Append(id).Append('\n');
        }

        sb.Append("event: ").Append(eventName).Append('\n');
        sb.Append("data: ").Append(json).Append("\n\n");
        await http.Response.WriteAsync(sb.ToString(), ct);
    }

    // ---------------- 评估 ----------------

    private sealed record EvalRow(
        long Id, string Site, string Title, string? RootCause, string? Conclusion, string? Rating, string? FailureReason,
        int ToolCalls, double AgentSeconds, string User, DateTime CreatedAt, DateTime? ClosedAt, string? ProductVersion);

    private static async Task<List<EvalRow>> EvaluationRows(AppDb db, CurrentUser me, int? siteId)
    {
        IQueryable<int> visible = VisibleSites(db, me).Select(s => s.Id);
        IQueryable<Case> q = db.Cases.Include(c => c.Site).Include(c => c.User)
            .Where(c => c.Status == CaseStatus.Closed && c.Rating != null)
            .Where(c => visible.Contains(c.SiteId));
        if (siteId is not null)
        {
            q = q.Where(c => c.SiteId == siteId);
        }

        List<Case> list = await q.OrderByDescending(c => c.ClosedAt).Take(1000).ToListAsync();
        List<long> ids = list.Select(c => c.Id).ToList();

        // 每个 case 的最后一条结论，作为「agent 结论」。
        List<CaseEvent> answers = await db.CaseEvents
            .Where(e => ids.Contains(e.CaseId) && e.Kind == CaseEventKind.Answer)
            .OrderBy(e => e.Id)
            .ToListAsync();
        var conclusion = new Dictionary<long, string?>();
        foreach (CaseEvent e in answers)
        {
            conclusion[e.CaseId] = JsonNode.Parse(e.Data)?["text"]?.GetValue<string>(); // 后面的覆盖前面的，留下最后一条
        }

        return list.Select(c => new EvalRow(
            c.Id, c.Site!.Name, c.Title, c.RootCause, conclusion.GetValueOrDefault(c.Id), c.Rating, c.FailureReason,
            c.ToolCalls, Math.Round(c.AgentSeconds), c.User!.DisplayName, c.CreatedAt, c.ClosedAt, c.ProductVersion)).ToList();
    }

    private static async Task<IResult> Evaluation(ClaimsPrincipal p, AppDb db, int? siteId)
    {
        List<EvalRow> rows = await EvaluationRows(db, CurrentUser.From(p), siteId);
        int total = rows.Count;
        var summary = new
        {
            total,
            correct = rows.Count(r => r.Rating == CaseRating.Correct),
            partial = rows.Count(r => r.Rating == CaseRating.Partial),
            wrong = rows.Count(r => r.Rating == CaseRating.Wrong),
            avgToolCalls = total == 0 ? 0 : Math.Round(rows.Average(r => r.ToolCalls), 1),
            avgSeconds = total == 0 ? 0 : Math.Round(rows.Average(r => r.AgentSeconds)),
            reasons = FailureReason.All.Select(reason => new { reason, count = rows.Count(r => r.FailureReason == reason) }),
        };
        return Results.Ok(new { summary, rows });
    }

    private static async Task<IResult> EvaluationCsv(ClaimsPrincipal p, AppDb db, int? siteId)
    {
        List<EvalRow> rows = await EvaluationRows(db, CurrentUser.From(p), siteId);
        static string Q(string? s) => "\"" + (s ?? "").Replace("\"", "\"\"") + "\"";
        static string R(string? r) => r switch { "correct" => "答对", "partial" => "部分对", "wrong" => "答错", _ => "" };
        var sb = new StringBuilder("﻿编号,站点,故障描述,真实根因,agent 结论,评价,工具调用次数,用时(秒),没答对的原因,运维,现场版本,结案时间\n");
        foreach (EvalRow r in rows)
        {
            sb.AppendJoin(',', r.Id, Q(r.Site), Q(r.Title), Q(r.RootCause), Q(r.Conclusion), R(r.Rating), r.ToolCalls, r.AgentSeconds,
                Q(r.FailureReason), Q(r.User), Q(r.ProductVersion), r.ClosedAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm"));
            sb.Append('\n');
        }

        return Results.File(Encoding.UTF8.GetBytes(sb.ToString()), "text/csv; charset=utf-8", $"remoteops-evaluation-{DateTime.Now:yyyyMMdd}.csv");
    }
}
