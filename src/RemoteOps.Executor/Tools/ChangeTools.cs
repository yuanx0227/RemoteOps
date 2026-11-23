using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RemoteOps.Protocol;

namespace RemoteOps.Executor.Tools;

/// <summary>工具拒绝执行（前置条件不满足、不在白名单、超过频率上限）。和执行出错区分开，结果状态是 denied。</summary>
public sealed class ToolDeniedException(string message) : Exception(message);

/// <summary>
/// 验证变更确认（docs/adr/0010）：签名有效、和这次调用完全一致、在有效期内、没有用过。
/// 任何一项不满足都返回拒绝原因；全部通过返回 null。
/// </summary>
public sealed class ApprovalVerifier
{
    /// <summary>执行器和云端的时钟允许相差多少。</summary>
    public static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(2);

    /// <summary>一次确认最长的有效期。云端签的是 5 分钟，超过这个上限的一律不认，限制截获后可以重放的时间。</summary>
    public static readonly TimeSpan MaxValidity = TimeSpan.FromMinutes(10);

    private readonly ECDsa _key;
    private readonly string _siteId;
    private readonly Dictionary<string, DateTimeOffset> _used = new(StringComparer.Ordinal);
    private readonly object _lock = new();

    public ApprovalVerifier(string publicKey, string siteId)
    {
        _key = ApprovalCrypto.ImportPublicKey(publicKey);
        _siteId = siteId;
        Fingerprint = ApprovalCrypto.Fingerprint(_key);
    }

    public string Fingerprint { get; }

    public string? Check(Envelope call, DateTimeOffset now)
    {
        Approval? a = call.Approval;
        if (a is null)
        {
            return "变更必须由运维在界面上确认后才能执行。";
        }

        if (!ApprovalCrypto.Verify(a, _key))
        {
            return "运维确认的签名无效（云端和执行器的审批密钥可能不一致），拒绝执行。";
        }

        if (!string.Equals(a.SiteId, _siteId, StringComparison.OrdinalIgnoreCase)
            || a.CallId != call.CallId
            || a.Tool != call.Tool
            || !SameArgs(a.Args, call.Args))
        {
            return "运维确认的内容和这次调用不一致（站点、调用、工具或参数不同），拒绝执行。";
        }

        if (a.ExpiresAt - a.At > MaxValidity || a.ExpiresAt < a.At)
        {
            return "运维确认的有效期不合法，拒绝执行。";
        }

        if (a.At > now + ClockSkew)
        {
            return "运维确认的时间比执行器的时间晚太多，请检查现场服务器的时钟。";
        }

        if (now > a.ExpiresAt + ClockSkew)
        {
            return "运维确认已过期，请重新确认。如果反复出现，请检查现场服务器的时钟。";
        }

        lock (_lock)
        {
            foreach (string id in _used.Where(kv => kv.Value + ClockSkew < now).Select(kv => kv.Key).ToList())
            {
                _used.Remove(id);
            }

            if (!_used.TryAdd(a.CallId, a.ExpiresAt))
            {
                return "这个运维确认已经用过，不能重复执行。";
            }
        }

        return null;
    }

    private static bool SameArgs(string approved, JsonObject? actual)
    {
        try
        {
            return JsonNode.DeepEquals(JsonNode.Parse(approved), actual ?? new JsonObject());
        }
        catch (JsonException)
        {
            return false;
        }
    }
}

/// <summary>每个服务在滑动的一小时内最多重启几次。按尝试次数算，失败的重启也算。</summary>
public sealed class RestartLimiter(int maxPerHour)
{
    private readonly Dictionary<string, List<DateTimeOffset>> _history = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();

    /// <summary>没超过上限就记一次并返回 true。</summary>
    public bool TryAcquire(string name, DateTimeOffset now)
    {
        lock (_lock)
        {
            if (!_history.TryGetValue(name, out List<DateTimeOffset>? times))
            {
                _history[name] = times = new List<DateTimeOffset>();
            }

            times.RemoveAll(t => t <= now.AddHours(-1));
            if (times.Count >= maxPerHour)
            {
                return false;
            }

            times.Add(now);
            return true;
        }
    }
}

/// <summary>
/// 重启本地策略里允许的服务。注册表已经验证过运维确认；这里再检查白名单、频率上限和前置条件，
/// 全部通过才重启，重启后过几秒查一次状态。
/// </summary>
public sealed class RestartServiceTool : ToolBase
{
    private readonly ExecutorContext _ctx;
    private readonly RestartLimiter _limiter;
    private readonly CommandRunner _runner;
    private readonly SemaphoreSlim _busy = new(1, 1);

    public RestartServiceTool(ExecutorContext ctx)
        : base("restart_service", Describe(ctx.Options.Changes), Parameters(ctx.Options.Changes), RiskLevel.Change)
    {
        _ctx = ctx;
        _limiter = new RestartLimiter(ctx.Options.Changes.MaxRestartsPerHour);
        _runner = new CommandRunner(TimeSpan.FromSeconds(ctx.Options.Changes.RestartTimeoutSeconds));
    }

    private static string Describe(ChangeOptions changes)
    {
        var sb = new StringBuilder(
            "重启现场服务器上的一个服务。只能重启下面列出的服务，调用后由运维在界面上确认才会执行，执行前现场还会检查前置条件。" +
            "只在取证确认服务异常、重启能解决问题时使用，不要用重启代替排查。可以重启的服务：");
        foreach (RestartableService s in changes.RestartableServices)
        {
            sb.Append($"\n- {s.Name}：{(s.Description.Length > 0 ? s.Description : "（无说明）")}");
            if (s.Guards.Count > 0)
            {
                sb.Append($"（前置条件：{string.Join("；", s.Guards.Select(g => g.Description))}）");
            }
        }

        sb.Append($"\n每个服务每小时最多重启 {changes.MaxRestartsPerHour} 次。");
        return sb.ToString();
    }

    private static JsonObject Parameters(ChangeOptions changes) => Schema.Object(
        new Prop("name", "string", "要重启的服务名", Required: true, Enum: changes.RestartableServices.Select(s => s.Name).ToArray()),
        new Prop("reason", "string", "为什么要重启：根据什么证据判断重启能解决问题。会显示给运维确认", Required: true));

    public override async Task<string> ExecuteAsync(JsonObject args, CancellationToken ct)
    {
        string requested = Args.Required(args, "name");
        StringComparison cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        RestartableService service = _ctx.Options.Changes.RestartableServices.FirstOrDefault(s => string.Equals(s.Name, requested, cmp))
            ?? throw new ToolDeniedException($"服务“{requested}”不在本地策略允许重启的列表里。");
        string name = Validate.Name(service.Name, "服务名");

        if (!await _busy.WaitAsync(0, ct))
        {
            throw new ToolDeniedException("另一个重启操作正在进行，请稍后再试。");
        }

        try
        {
            string guards = await CheckGuardsAsync(service, ct);
            if (!_limiter.TryAcquire(name, DateTimeOffset.UtcNow))
            {
                throw new ToolDeniedException($"服务 {name} 一小时内已经重启了 {_ctx.Options.Changes.MaxRestartsPerHour} 次，达到上限。反复重启说明问题没有解决，请继续排查根因。");
            }

            Log.Info($"重启服务 {name}");
            CommandResult restart = OperatingSystem.IsWindows()
                // name 已通过白名单字符校验，不可能闭合单引号。不加 -Force：有依赖服务时宁可失败，也不连带重启别的服务。
                ? await _runner.PowerShellAsync($"Restart-Service -Name '{name}' -ErrorAction Stop -WarningAction SilentlyContinue", ct)
                : await _runner.RunAsync("systemctl", new[] { "restart", "--no-ask-password", "--", name }, ct);
            if (restart.TimedOut || restart.ExitCode != 0)
            {
                throw new ToolException($"重启服务 {name} 失败：\n{restart.Combined()}");
            }

            await Task.Delay(TimeSpan.FromSeconds(3), ct);
            CommandResult status = OperatingSystem.IsWindows()
                ? await _ctx.Runner.PowerShellAsync($"(Get-Service -Name '{name}').Status", ct)
                : await _ctx.Runner.RunAsync("systemctl", new[] { "status", "--no-pager", "-l", "-n", "15", "--", name }, ct);

            var sb = new StringBuilder($"已重启服务 {name}。");
            if (guards.Length > 0)
            {
                sb.Append($"\n前置条件检查通过：{guards}");
            }

            sb.Append("\n3 秒后的状态：\n").Append(status.Combined());
            return sb.ToString();
        }
        finally
        {
            _busy.Release();
        }
    }

    /// <summary>逐条检查前置条件。检查不了（库连不上、SQL 不合法）也按不满足处理：宁可不执行。</summary>
    private async Task<string> CheckGuardsAsync(RestartableService service, CancellationToken ct)
    {
        foreach (ChangeGuard g in service.Guards)
        {
            string found;
            try
            {
                DatabaseOptions db = await _ctx.Databases.FindAsync(g.Database, ct);
                string sql = SqlGuard.Check(g.Sql, Array.Empty<string>());
                await using DbConnection connection = await DbAccess.OpenAsync(_ctx, db, ct);
                await using DbCommand command = connection.CreateCommand();
                command.CommandText = sql;
                command.CommandTimeout = db.CommandTimeoutSeconds;
                await using DbDataReader reader = await command.ExecuteReaderAsync(ct);
                if (!reader.HasRows)
                {
                    continue;
                }

                found = await DbAccess.FormatAsync(reader, 5, ct);
            }
            catch (Exception ex) when (ex is ToolException or DbException or InvalidOperationException)
            {
                throw new ToolDeniedException($"无法检查前置条件「{g.Description}」，为安全起见不执行：{ex.Message}");
            }

            throw new ToolDeniedException($"前置条件不满足：{g.Description}。现在查到：\n{found}");
        }

        return string.Join("；", service.Guards.Select(g => g.Description));
    }
}
