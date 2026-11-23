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
public sealed record CreateCaseRequest(int SiteId, string Question);
public sealed record MessageRequest(string Text);
public sealed record CloseCaseRequest(string Rating, string? FailureReason, string? RootCause);

public sealed record SiteRequest(
    string SiteId, string Name, List<string>? Aliases, string? Description,
    string? RepoType, string? RepoUrl, string? RepoBranch, string? TagPattern, string? DocsPath,
    string? LlmBaseUrl, string? LlmModel, string? LlmApiKeyEnv, string? LlmThinking, string? LlmReasoningEffort);

public sealed record MemoryRequest(string Content, int? SiteId);

public sealed record UserRequest(
    string? Username, string DisplayName, string? Password, bool IsAdmin, bool Disabled, List<int>? SiteIds, bool CanApproveChanges = false);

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
        user.MapGet("/sites/{id:int}/tools", SiteTools);
        user.MapGet("/cases", ListCases);
        user.MapPost("/cases", CreateCase);
        user.MapGet("/cases/{id:long}", GetCase);
        user.MapPost("/cases/{id:long}/messages", PostMessage);
        user.MapPost("/cases/{id:long}/cancel", CancelCase);
        user.MapPost("/cases/{id:long}/close", CloseCase);
        user.MapPost("/cases/{id:long}/changes/{changeId:long}/approve", ApproveChange);
        user.MapPost("/cases/{id:long}/changes/{changeId:long}/reject", RejectChange);
        user.MapGet("/cases/{id:long}/stream", StreamCase);
        user.MapGet("/evaluation", Evaluation);
        user.MapGet("/evaluation.csv", EvaluationCsv);
        user.MapGet("/memories", ListMemories);
        user.MapPost("/memories", CreateMemory);
        user.MapPut("/memories/{id:long}", UpdateMemory);
        user.MapDelete("/memories/{id:long}", DeleteMemory);

        RouteGroupBuilder admin = api.MapGroup("/admin").RequireAuthorization("admin");
        admin.MapGet("/sites", AdminListSites);
        admin.MapPost("/sites", CreateSite);
        admin.MapPut("/sites/{id:int}", UpdateSite);
        admin.MapPost("/sites/{id:int}/token", ResetToken);
        admin.MapGet("/approval-key", (ApprovalSigner signer) => new { signer.PublicKey, signer.Fingerprint });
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

    private static object UserInfo(User u) =>
        new { u.Id, u.Username, u.DisplayName, u.IsAdmin, canApproveChanges = u.IsAdmin || u.CanApproveChanges };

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
                m.Content,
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
            Memory m = await memory.AddAsync(req.Content, req.SiteId, MemorySource.Manual, null, me.Id, CancellationToken.None);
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
            await memory.UpdateAsync(id, req.Content, req.SiteId, me.Id, null, CancellationToken.None);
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

        await memory.DeleteAsync(id, null, CancellationToken.None);
        return Results.Ok();
    }

    private static async Task<bool> CanEditMemoryAsync(AppDb db, CurrentUser me, long id)
    {
        IQueryable<int> visible = VisibleSites(db, me).Select(s => s.Id);
        return await db.Memories.AnyAsync(m => m.Id == id && (m.SiteId == null || visible.Contains(m.SiteId.Value)));
    }

    private static IQueryable<Site> VisibleSites(AppDb db, CurrentUser me) =>
        me.IsAdmin ? db.Sites : db.Sites.Where(s => db.UserSites.Any(us => us.UserId == me.Id && us.SiteId == s.Id));

    private static object SiteState(Site s, ExecutorHub hub, ApprovalSigner signer)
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
            // 变更：enabled / off（执行器没配置）/ mismatch（公钥和云端不一致）/ offline
            changes = ChangeAvailability.Of(c, signer),
            changeTools = c?.Tools.Where(t => t.Risk == RiskLevel.Change).Select(t => t.Name).ToList(),
        };
    }

    private static async Task<IResult> ListSites(ClaimsPrincipal p, AppDb db, ExecutorHub hub, ApprovalSigner signer)
    {
        List<Site> sites = await VisibleSites(db, CurrentUser.From(p)).OrderBy(s => s.Name).ToListAsync();
        return Results.Ok(sites.Select(s => SiteState(s, hub, signer)));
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

    private static async Task<IResult> AdminListSites(AppDb db, ExecutorHub hub, ApprovalSigner signer)
    {
        List<Site> sites = await db.Sites.OrderBy(s => s.Name).ToListAsync();
        return Results.Ok(sites.Select(s => new
        {
            state = SiteState(s, hub, signer),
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

            hub.Disconnect(site.SiteId); // 标识变了，旧连接作废，执行器要改配置后重连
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

    // ---------------- 账号 ----------------

    private static async Task<IResult> ListUsers(AppDb db)
    {
        var users = await db.Users.Include(u => u.Sites).OrderBy(u => u.Username).ToListAsync();
        return Results.Ok(users.Select(u => new
        {
            u.Id, u.Username, u.DisplayName, u.IsAdmin, u.CanApproveChanges, u.Disabled, u.CreatedAt,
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
            CanApproveChanges = req.CanApproveChanges,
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
        user.CanApproveChanges = req.CanApproveChanges;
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
    };

    private static async Task<IResult> ListCases(ClaimsPrincipal p, AppDb db, CaseService cases, string? status, int? siteId, bool? mine)
    {
        CurrentUser me = CurrentUser.From(p);
        IQueryable<int> visible = VisibleSites(db, me).Select(s => s.Id);
        IQueryable<Case> q = db.Cases.Include(c => c.Site).Include(c => c.User)
            .Where(c => visible.Contains(c.SiteId));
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

    private static async Task<IResult> CreateCase(CreateCaseRequest req, ClaimsPrincipal p, AppDb db, CaseService cases)
    {
        CurrentUser me = CurrentUser.From(p);
        if (string.IsNullOrWhiteSpace(req.Question))
        {
            return Results.BadRequest(new { message = "请描述问题" });
        }

        if (!await VisibleSites(db, me).AnyAsync(s => s.Id == req.SiteId))
        {
            return Results.BadRequest(new { message = "没有这个站点的权限" });
        }

        string question = req.Question.Trim();
        var c = new Case
        {
            SiteId = req.SiteId,
            UserId = me.Id,
            Title = question.Length <= 40 ? question : question[..40] + "…",
        };
        db.Cases.Add(c);
        await db.SaveChangesAsync();
        await cases.AskAsync(c.Id, me.Id, question);
        cases.GenerateTitleInBackground(c.Id, question);
        return Results.Ok(new { c.Id });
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

    private static async Task<IResult> PostMessage(long id, MessageRequest req, ClaimsPrincipal p, AppDb db, CaseService cases, ChangeService changes)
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

        if (string.IsNullOrWhiteSpace(req.Text))
        {
            return Results.BadRequest(new { message = "内容不能为空" });
        }

        if (changes.IsExecuting(id))
        {
            return Results.Conflict(new { message = "变更正在执行，等结果出来再追问" });
        }

        return await cases.AskAsync(id, me.Id, req.Text.Trim())
            ? Results.Accepted()
            : Results.Conflict(new { message = "agent 正在排查，请等它答完或先停止" });
    }

    private static async Task<IResult> CancelCase(long id, ClaimsPrincipal p, AppDb db, CaseService cases)
    {
        Case? c = await FindCaseAsync(db, CurrentUser.From(p), id);
        if (c is null)
        {
            return Results.NotFound();
        }

        cases.Cancel(id);
        return Results.Ok();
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
            return Results.BadRequest(new { message = "变更正在执行，等结果出来再结案" });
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

    // ---------------- 变更确认 ----------------

    private static async Task<IResult> ApproveChange(long id, long changeId, ClaimsPrincipal p, AppDb db, ChangeService changes)
    {
        CurrentUser me = CurrentUser.From(p);
        if (await FindCaseAsync(db, me, id) is null)
        {
            return Results.NotFound();
        }

        // 权限每次从数据库读，管理员取消授权后立即生效。
        User? u = await db.Users.AsNoTracking().FirstOrDefaultAsync(x => x.Id == me.Id);
        if (u is null || u.Disabled || !(u.IsAdmin || u.CanApproveChanges))
        {
            return Results.Json(new { message = "你没有批准变更的权限，请找有权限的同事或管理员确认" }, statusCode: 403);
        }

        string? error = await changes.ApproveAsync(id, changeId, u);
        return error is null ? Results.Ok() : Results.BadRequest(new { message = error });
    }

    private static async Task<IResult> RejectChange(long id, long changeId, ClaimsPrincipal p, AppDb db, ChangeStore store)
    {
        // 拒绝不需要审批权限：能看这个 case 的运维都可以否掉 agent 的提议。
        CurrentUser me = CurrentUser.From(p);
        if (await FindCaseAsync(db, me, id) is null)
        {
            return Results.NotFound();
        }

        string? error = await store.RejectAsync(id, changeId, me.Id);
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
        bool? lastRunning = null;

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

                bool running = cases.IsRunning(id);
                if (running != lastRunning)
                {
                    await WriteSse(http, "state", null, JsonSerializer.Serialize(new { running }, SseJson), ct);
                    lastRunning = running;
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
