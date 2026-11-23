using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using RemoteOps.Cloud.Data;
using RemoteOps.Protocol;

namespace RemoteOps.Cloud;

/// <summary>一个在线的现场执行器。</summary>
public sealed class ExecutorConnection(
    string siteId, WsChannel channel, List<ToolDefinition> tools, string os, string version, string? productVersion, string? approvalKeyFingerprint = null)
{
    public string SiteId { get; } = siteId;
    public WsChannel Channel { get; } = channel;
    public List<ToolDefinition> Tools { get; } = tools;
    public string Os { get; } = os;
    public string Version { get; } = version;

    /// <summary>执行器上报的现场产品版本号，没有配置时为 null。</summary>
    public string? ProductVersion { get; } = productVersion;

    /// <summary>执行器配置的审批公钥指纹；没配置时为 null，执行器不接受变更。</summary>
    public string? ApprovalKeyFingerprint { get; } = approvalKeyFingerprint;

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

/// <summary>管理所有站点执行器的连接，并把工具调用路由到对应站点。</summary>
public sealed class ExecutorHub(CloudOptions options, IDbContextFactory<AppDb> dbFactory, ILogger<ExecutorHub> logger)
{
    private readonly ConcurrentDictionary<string, ExecutorConnection> _connections = new(StringComparer.OrdinalIgnoreCase);

    public ExecutorConnection? Get(string siteId) => _connections.TryGetValue(siteId, out ExecutorConnection? c) ? c : null;

    public async Task HandleAsync(WebSocket socket, CancellationToken ct)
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

        Site? site = null;
        if (hello is { Type: MessageTypes.Hello, SiteId: not null })
        {
            await using AppDb db = await dbFactory.CreateDbContextAsync(ct);
            string siteId = hello.SiteId;
            site = await db.Sites.AsNoTracking().FirstOrDefaultAsync(s => s.SiteId == siteId, ct);
        }

        if (site is null || !Secrets.VerifyToken(hello!.Token, site.TokenHash))
        {
            logger.LogWarning("拒绝了一个执行器连接：站点“{SiteId}”不存在或令牌错误", hello?.SiteId);
            try
            {
                await channel.SendAsync(new Envelope { Type = MessageTypes.Error, Message = "站点不存在或令牌错误" }, ct);
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
            {
                // 对方已经断开。
            }

            await channel.CloseAsync("unauthorized");
            return;
        }

        var connection = new ExecutorConnection(
            site.SiteId, channel, hello.Tools ?? new(), hello.Os ?? "", hello.ExecutorVersion ?? "", hello.ProductVersion, hello.ApprovalKeyFingerprint);
        if (_connections.TryGetValue(site.SiteId, out ExecutorConnection? old))
        {
            old.FailPending("执行器连接被新的连接替换");
            _ = old.Channel.CloseAsync("replaced");
        }

        _connections[site.SiteId] = connection;
        await channel.SendAsync(new Envelope { Type = MessageTypes.HelloAck }, ct);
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
            _connections.TryRemove(new KeyValuePair<string, ExecutorConnection>(site.SiteId, connection));
            connection.FailPending("执行器已断开");
            await channel.CloseAsync("closing");
            logger.LogInformation("站点离线：{Name}（{SiteId}）", site.Name, site.SiteId);
        }
    }

    /// <summary>断开某个站点的执行器（例如重置令牌之后）。</summary>
    public void Disconnect(string siteId)
    {
        if (_connections.TryRemove(siteId, out ExecutorConnection? c))
        {
            c.FailPending("执行器被管理员断开");
            _ = c.Channel.CloseAsync("revoked");
        }
    }

    public static string NewCallId() => Guid.NewGuid().ToString("N")[..12];

    /// <summary>在指定站点上调用一个只读工具。任何失败都转成 error 结果返回，不抛异常，方便 agent 继续推理。</summary>
    public Task<Envelope> CallToolAsync(string siteId, string tool, JsonObject args, CancellationToken ct) =>
        CallToolAsync(siteId, NewCallId(), tool, args, null, TimeSpan.FromSeconds(options.ToolTimeoutSeconds), ct);

    /// <summary>调用工具；变更类工具要带上签过名的运维确认（其中的调用 ID 必须和 callId 一致）。</summary>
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

    private static Envelope Failed(string message) =>
        new() { Type = MessageTypes.ToolResult, Status = ToolStatus.Error, Output = message };
}
