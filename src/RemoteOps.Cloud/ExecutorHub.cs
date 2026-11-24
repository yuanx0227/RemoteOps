using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using RemoteOps.Cloud.Data;
using RemoteOps.Protocol;

namespace RemoteOps.Cloud;

/// <summary>一个在线的现场执行器。</summary>
public sealed class ExecutorConnection(
    string siteId, WsChannel channel, List<ToolDefinition> tools, string os, string version, string? productVersion)
{
    public string SiteId { get; } = siteId;
    public WsChannel Channel { get; } = channel;
    public List<ToolDefinition> Tools { get; } = tools;
    public string Os { get; } = os;
    public string Version { get; } = version;

    /// <summary>执行器上报的现场产品版本号，没有配置时为 null。</summary>
    public string? ProductVersion { get; } = productVersion;

    public DateTime ConnectedAt { get; } = DateTime.UtcNow;

    public ConcurrentDictionary<string, TaskCompletionSource<Envelope>> Pending { get; } = new();

    /// <summary>连接断开时，让所有等待中的调用立即失败。</summary>
    public void FailPending(string reason)
    {
        foreach (string callId in Pending.Keys)
        {
            if (Pending.TryRemove(callId, out TaskCompletionSource<Envelope>? tcs))
            {
                tcs.TrySetException(new IOException(reason));
            }
        }
    }
}

/// <summary>
/// 一个还没接入站点的执行器（hello 里没有令牌），等管理员在 Web 端输入配对码接入（docs/adr/0014）。
/// 它在接入前收不到任何工具调用。
/// </summary>
public sealed class PendingExecutor(
    WsChannel channel, string hostname, string? remoteIp, string os, string version, string? productVersion, string pairingCode)
{
    public string Id { get; } = Guid.NewGuid().ToString("N")[..12];
    public WsChannel Channel { get; } = channel;
    public string Hostname { get; } = hostname;
    public string? RemoteIp { get; } = remoteIp;
    public string Os { get; } = os;
    public string Version { get; } = version;
    public string? ProductVersion { get; } = productVersion;
    public DateTime ConnectedAt { get; } = DateTime.UtcNow;

    /// <summary>云端生成、只显示在执行器窗口里的配对码；Web 端列表不返回它，管理员要从现场拿到才能接入。</summary>
    public string PairingCode { get; } = pairingCode;

    public int FailedAttempts;
}

/// <summary>管理所有站点执行器的连接，并把工具调用路由到对应站点。</summary>
public sealed class ExecutorHub(CloudOptions options, IDbContextFactory<AppDb> dbFactory, ILogger<ExecutorHub> logger)
{
    /// <summary>同时等待接入的执行器上限，防止有人刷连接。</summary>
    private const int MaxPending = 20;

    /// <summary>配对码输错这么多次，就断开这个待接入的执行器（它重连后会换一个新配对码）。</summary>
    private const int MaxPairingAttempts = 5;

    private readonly ConcurrentDictionary<string, ExecutorConnection> _connections = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, PendingExecutor> _pending = new();
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>执行器上线、离线、等待接入或接入完成时完成的任务，Web 端据此实时刷新在线状态。每次变化后换一个新的。</summary>
    public Task Changed => Volatile.Read(ref _changed).Task;

    private void NotifyChanged() =>
        Interlocked.Exchange(ref _changed, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

    public ExecutorConnection? Get(string siteId) => _connections.TryGetValue(siteId, out ExecutorConnection? c) ? c : null;

    public IReadOnlyList<PendingExecutor> ListPending() => _pending.Values.OrderBy(p => p.ConnectedAt).ToList();

    public PendingExecutor? GetPending(string id) => _pending.TryGetValue(id, out PendingExecutor? p) ? p : null;

    public async Task HandleAsync(WebSocket socket, string? remoteIp, CancellationToken ct)
    {
        var channel = new WsChannel(socket);

        Envelope? hello;
        using (var helloCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            helloCts.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                hello = await channel.ReceiveAsync(helloCts.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or InvalidDataException or System.Text.Json.JsonException)
            {
                await channel.CloseAsync("bad hello");
                return;
            }
        }

        if (hello is { Type: MessageTypes.Hello } && string.IsNullOrEmpty(hello.Token))
        {
            await HandlePendingAsync(channel, hello, remoteIp, ct);
            return;
        }

        // 按令牌识别站点：令牌是高熵随机串，哈希唯一对应一个站点。这样在 Web 端改站点标识，现场不用跟着改。
        Site? site = null;
        if (hello is { Type: MessageTypes.Hello })
        {
            await using AppDb db = await dbFactory.CreateDbContextAsync(ct);
            string tokenHash = Secrets.HashToken(hello.Token!);
            site = await db.Sites.AsNoTracking().FirstOrDefaultAsync(s => s.TokenHash == tokenHash, ct);
        }

        if (site is null || !Secrets.VerifyToken(hello!.Token, site.TokenHash))
        {
            logger.LogWarning("拒绝了一个执行器连接（{Ip}）：令牌错误或站点已删除，执行器配置的站点是“{SiteId}”", remoteIp, hello?.SiteId);
            try
            {
                await channel.SendAsync(new Envelope { Type = MessageTypes.Unauthorized, Message = "令牌错误或站点已删除" }, ct);
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
            {
                // 对方已经断开。
            }

            await channel.CloseAsync("unauthorized");
            return;
        }

        var connection = new ExecutorConnection(
            site.SiteId, channel, hello.Tools ?? new(), hello.Os ?? "", hello.ExecutorVersion ?? "", hello.ProductVersion);
        if (_connections.TryGetValue(site.SiteId, out ExecutorConnection? old))
        {
            old.FailPending("执行器连接被新的连接替换");
            _ = old.Channel.CloseAsync("replaced");
        }

        _connections[site.SiteId] = connection;
        NotifyChanged();
        await channel.SendAsync(new Envelope { Type = MessageTypes.HelloAck, SiteId = site.SiteId, Message = site.Name }, ct);
        logger.LogInformation("站点上线：{Name}（{SiteId}），执行器 {Version}，{Tools} 个工具，产品版本 {ProductVersion}，{Os}",
            site.Name, site.SiteId, connection.Version, connection.Tools.Count, connection.ProductVersion ?? "未上报", connection.Os);

        try
        {
            while (true)
            {
                Envelope? message = await channel.ReceiveAsync(ct);
                if (message is null)
                {
                    break;
                }

                if (message.Type == MessageTypes.ToolResult
                    && message.CallId is not null
                    && connection.Pending.TryRemove(message.CallId, out TaskCompletionSource<Envelope>? tcs))
                {
                    tcs.TrySetResult(message);
                }
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException or InvalidDataException or System.Text.Json.JsonException)
        {
            // 连接断开或收到坏消息，按离线处理。
        }
        finally
        {
            if (_connections.TryRemove(new KeyValuePair<string, ExecutorConnection>(site.SiteId, connection)))
            {
                NotifyChanged();
            }

            connection.FailPending("执行器已断开");
            await channel.CloseAsync("closing");
            logger.LogInformation("站点离线：{Name}（{SiteId}）", site.Name, site.SiteId);
        }
    }

    /// <summary>登记一个没有令牌的执行器，等到它断开或被接入、拒绝为止。</summary>
    private async Task HandlePendingAsync(WsChannel channel, Envelope hello, string? remoteIp, CancellationToken ct)
    {
        if (_pending.Count >= MaxPending)
        {
            logger.LogWarning("待接入的执行器已达上限 {Max} 个，拒绝了来自 {Ip} 的执行器", MaxPending, remoteIp);
            await TrySendAsync(channel, new Envelope { Type = MessageTypes.Error, Message = "等待接入的执行器太多，请管理员先处理已有的" }, ct);
            await channel.CloseAsync("too many pending");
            return;
        }

        string code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
        var pending = new PendingExecutor(
            channel, Clip(hello.Hostname, 64) ?? "未知主机", remoteIp, Clip(hello.Os, 200) ?? "", Clip(hello.ExecutorVersion, 32) ?? "",
            Clip(hello.ProductVersion, 64), code);
        _pending[pending.Id] = pending;
        NotifyChanged();
        logger.LogInformation("有执行器等待接入：{Hostname}（{Ip}），{Os}", pending.Hostname, remoteIp, pending.Os);
        try
        {
            await channel.SendAsync(new Envelope { Type = MessageTypes.EnrollPending, PairingCode = code }, ct);
            while (await channel.ReceiveAsync(ct) is not null)
            {
                // 接入前不处理执行器发来的任何消息，只等它断开或被接入。
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException or InvalidDataException or System.Text.Json.JsonException)
        {
            // 断开了。
        }
        finally
        {
            _pending.TryRemove(new KeyValuePair<string, PendingExecutor>(pending.Id, pending));
            NotifyChanged(); // 接入、拒绝时已经移出列表，这里统一通知一次
            await channel.CloseAsync("closing");
        }

        static string? Clip(string? v, int max)
        {
            string t = (v ?? "").Trim();
            return t.Length == 0 ? null : t[..Math.Min(t.Length, max)];
        }
    }

    /// <summary>核对管理员输入的配对码。返回错误信息，正确时返回 null。输错太多次会断开这个执行器。</summary>
    public string? CheckPairingCode(string pendingId, string? code)
    {
        if (GetPending(pendingId) is not { } pending)
        {
            return "这个执行器已经断开，或者已被处理";
        }

        string input = new((code ?? "").Where(char.IsAsciiDigit).ToArray());
        if (CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(input), Encoding.ASCII.GetBytes(pending.PairingCode)))
        {
            return null;
        }

        if (Interlocked.Increment(ref pending.FailedAttempts) >= MaxPairingAttempts && _pending.TryRemove(pendingId, out _))
        {
            logger.LogWarning("执行器 {Hostname}（{Ip}）的配对码输错 {Max} 次，已断开", pending.Hostname, pending.RemoteIp, MaxPairingAttempts);
            _ = RejectCoreAsync(pending, "配对码输错次数过多");
            return "配对码输错次数过多，已断开这个执行器；在现场重新运行执行器会显示新的配对码";
        }

        return "配对码不对，请核对现场执行器窗口里显示的配对码";
    }

    /// <summary>把站点和令牌下发给待接入的执行器，执行器保存后用令牌重连。执行器已经断开时返回 false。</summary>
    public async Task<bool> CompleteEnrollAsync(string pendingId, Site site, string token, CancellationToken ct)
    {
        if (!_pending.TryRemove(pendingId, out PendingExecutor? pending))
        {
            return false;
        }

        bool sent = await TrySendAsync(pending.Channel,
            new Envelope { Type = MessageTypes.Enrolled, SiteId = site.SiteId, Token = token, Message = site.Name }, ct);
        if (sent)
        {
            logger.LogInformation("执行器 {Hostname}（{Ip}）已接入站点 {Name}（{SiteId}）", pending.Hostname, pending.RemoteIp, site.Name, site.SiteId);
        }

        return sent;
    }

    /// <summary>拒绝一个待接入的执行器，执行器收到后停止运行。</summary>
    public async Task<bool> RejectAsync(string pendingId)
    {
        if (!_pending.TryRemove(pendingId, out PendingExecutor? pending))
        {
            return false;
        }

        logger.LogInformation("拒绝了执行器 {Hostname}（{Ip}）的接入", pending.Hostname, pending.RemoteIp);
        await RejectCoreAsync(pending, "管理员拒绝了接入");
        return true;
    }

    private static async Task RejectCoreAsync(PendingExecutor pending, string reason)
    {
        await TrySendAsync(pending.Channel, new Envelope { Type = MessageTypes.EnrollRejected, Message = reason }, CancellationToken.None);
        await pending.Channel.CloseAsync("rejected");
    }

    private static async Task<bool> TrySendAsync(WsChannel channel, Envelope envelope, CancellationToken ct)
    {
        try
        {
            await channel.SendAsync(envelope, ct);
            return true;
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException or IOException)
        {
            return false;
        }
    }

    /// <summary>断开某个站点的执行器（例如重置令牌之后）。</summary>
    public void Disconnect(string siteId)
    {
        if (_connections.TryRemove(siteId, out ExecutorConnection? c))
        {
            NotifyChanged();
            c.FailPending("执行器被管理员断开");
            _ = c.Channel.CloseAsync("revoked");
        }
    }

    public static string NewCallId() => Guid.NewGuid().ToString("N")[..12];

    /// <summary>在指定站点上调用一个只读工具。任何失败都转成 error 结果返回，不抛异常，方便 agent 继续推理。</summary>
    public Task<Envelope> CallToolAsync(string siteId, string tool, JsonObject args, CancellationToken ct) =>
        CallToolAsync(siteId, NewCallId(), tool, args, null, TimeSpan.FromSeconds(options.ToolTimeoutSeconds), ct);

    /// <summary>调用工具；变更类工具要带上运维的确认（其中的调用 ID 必须和 callId 一致）。</summary>
    public async Task<Envelope> CallToolAsync(
        string siteId, string callId, string tool, JsonObject args, Approval? approval, TimeSpan timeout, CancellationToken ct)
    {
        ExecutorConnection? connection = Get(siteId);
        if (connection is null)
        {
            return Failed("站点执行器不在线。");
        }

        var tcs = new TaskCompletionSource<Envelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Pending[callId] = tcs;
        try
        {
            await connection.Channel.SendAsync(
                new Envelope { Type = MessageTypes.ToolCall, CallId = callId, Tool = tool, Args = args, Approval = approval }, ct);
            return await tcs.Task.WaitAsync(timeout, ct);
        }
        catch (TimeoutException)
        {
            return Failed($"工具执行超时（{timeout.TotalSeconds:F0} 秒），执行器那边可能仍在执行。");
        }
        catch (Exception ex) when (ex is IOException or WebSocketException or InvalidOperationException)
        {
            return Failed("调用失败：" + ex.Message);
        }
        finally
        {
            connection.Pending.TryRemove(callId, out _);
        }
    }

    /// <summary>请执行器中止一个正在执行的调用。执行器结束它以后照常回结果（状态 cancelled）。执行器不在线时返回 false。</summary>
    public async Task<bool> CancelCallAsync(string siteId, string callId)
    {
        ExecutorConnection? connection = Get(siteId);
        return connection is not null
               && await TrySendAsync(connection.Channel, new Envelope { Type = MessageTypes.Cancel, CallId = callId }, CancellationToken.None);
    }

    private static Envelope Failed(string message) =>
        new() { Type = MessageTypes.ToolResult, Status = ToolStatus.Error, Output = message };
}
