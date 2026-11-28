using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using RemoteOps.Executor.Tools;
using RemoteOps.Protocol;

namespace RemoteOps.Executor;

/// <summary>主动连接云端（只出站），断线后指数退避重连，接收工具调用并返回结果。</summary>
public sealed class ExecutorClient(ExecutorOptions options, ToolRegistry registry)
{
    public const string Version = "0.6.0";

    public async Task RunAsync(CancellationToken ct)
    {
        TimeSpan delay = TimeSpan.FromSeconds(2);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                Outcome outcome = await ConnectAndServeAsync(ct);
                if (outcome == Outcome.Stop)
                {
                    break;
                }

                if (outcome == Outcome.ReconnectNow)
                {
                    delay = TimeSpan.FromSeconds(2);
                    continue;
                }

                if (outcome == Outcome.Served)
                {
                    delay = TimeSpan.FromSeconds(2);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Log.Warn($"连接异常：{DescribeChain(ex)}");
            }

            if (ct.IsCancellationRequested)
            {
                break;
            }

            Log.Info($"{delay.TotalSeconds:F0} 秒后重连……");
            try
            {
                await Task.Delay(delay, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 60));
        }

        Log.Info("执行器已停止");
    }

    /// <summary>
    /// 把异常和内层异常的消息串起来。WebSocket 连不上时外层只有“Unable to connect to the remote server”，
    /// 真正的原因（证书不受信任、TLS 握手失败、端口不通）在内层。
    /// </summary>
    private static string DescribeChain(Exception ex)
    {
        var parts = new List<string>();
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            string text = $"{e.Message} [{e.GetType().Name}]";
            if (!parts.Contains(text))
            {
                parts.Add(text);
            }
        }

        return string.Join(" → ", parts);
    }

    private enum Outcome
    {
        /// <summary>握手成功并服务到断开（重置退避时间）。</summary>
        Served,

        /// <summary>刚接入或令牌失效回到待接入，马上重连。</summary>
        ReconnectNow,

        /// <summary>管理员拒绝了接入，执行器停止。</summary>
        Stop,
    }

    /// <summary>连上并服务到断开为止。</summary>
    private async Task<Outcome> ConnectAndServeAsync(CancellationToken ct)
    {
        using var socket = new ClientWebSocket();
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        var cloudUri = new Uri(options.CloudUrl);
        socket.Options.RemoteCertificateValidationCallback = (_, cert, chain, errors) =>
        {
            if (CloudTls.Validate(cloudUri.Host, cert, errors))
            {
                return true;
            }

            Log.Warn("云端证书校验未通过：" + CloudTls.DescribeRejection(cloudUri.Host, cert, chain, errors));
            return false;
        };
        Log.Info($"正在连接 {options.CloudUrl}");
        await socket.ConnectAsync(cloudUri, ct);

        var channel = new WsChannel(socket);
        await channel.SendAsync(new Envelope
        {
            Type = MessageTypes.Hello,
            SiteId = options.SiteId.Length == 0 ? null : options.SiteId,
            Token = options.Token.Length == 0 ? null : options.Token, // 没有令牌：请求接入（docs/adr/0014）
            Hostname = Environment.MachineName,
            ExecutorVersion = Version,
            Os = RuntimeInformation.OSDescription,
            Tools = registry.Definitions,
            ProductVersion = ProductVersionReader.Read(options),
        }, ct);

        Envelope? ack = await channel.ReceiveAsync(ct);
        if (ack?.Type == MessageTypes.EnrollPending)
        {
            return await WaitForEnrollmentAsync(channel, ack, ct);
        }

        if (ack?.Type == MessageTypes.Unauthorized && options.TokenFromIdentity)
        {
            await channel.CloseAsync("rejected");
            Log.Warn("接入时保存的令牌已经失效（站点被删除或令牌被重置），重新进入待接入");
            options.ClearIdentity();
            return Outcome.ReconnectNow;
        }

        if (ack?.Type != MessageTypes.HelloAck)
        {
            await channel.CloseAsync("rejected");
            string hint = ack?.Type == MessageTypes.Unauthorized
                ? "。请检查 executor.json 里的 token；也可以把 token 清空，改为在 Web 端「站点管理」里接入"
                : "";
            throw new InvalidOperationException("云端拒绝连接：" + (ack?.Message ?? "没有响应") + hint);
        }

        if (!string.IsNullOrEmpty(ack.SiteId))
        {
            options.SiteId = ack.SiteId;
        }

        Log.Info($"已连接云端，站点 {ack.Message ?? options.SiteId}（{options.SiteId}），声明工具 {registry.Definitions.Count} 个");

        using var slots = new SemaphoreSlim(options.MaxConcurrentCalls);
        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var running = new List<Task>();
        var calls = new ConcurrentDictionary<string, CancellationTokenSource>();
        try
        {
            while (true)
            {
                Envelope? message = await channel.ReceiveAsync(sessionCts.Token);
                if (message is null)
                {
                    Log.Warn("云端关闭了连接");
                    break;
                }

                switch (message.Type)
                {
                    case MessageTypes.ToolCall:
                        running.RemoveAll(t => t.IsCompleted);
                        running.Add(HandleCallAsync(channel, message, slots, calls, sessionCts.Token));
                        break;
                    case MessageTypes.Cancel when message.CallId is not null:
                        if (calls.TryGetValue(message.CallId, out CancellationTokenSource? callCts))
                        {
                            Log.Info($"运维中止了调用 {message.CallId}");
                            callCts.Cancel();
                        }

                        break;
                    case MessageTypes.Ping:
                        await channel.SendAsync(new Envelope { Type = MessageTypes.Pong }, sessionCts.Token);
                        break;
                    case MessageTypes.Error:
                        Log.Warn("云端报错：" + message.Message);
                        break;
                }
            }
        }
        finally
        {
            sessionCts.Cancel();
            try
            {
                await Task.WhenAll(running);
            }
            catch
            {
                // 断线时正在执行的调用会被取消，忽略。
            }

            await channel.CloseAsync("bye");
        }

        return Outcome.Served;
    }

    /// <summary>显示配对码，等管理员在 Web 端接入或拒绝。接入后保存令牌并马上用它重连。</summary>
    private async Task<Outcome> WaitForEnrollmentAsync(WsChannel channel, Envelope pending, CancellationToken ct)
    {
        string code = pending.PairingCode ?? "";
        string shown = code.Length == 6 ? $"{code[..3]} {code[3..]}" : code;
        Log.Info("==================================================================");
        Log.Info("  执行器还没有接入站点。请管理员在 Web 端「站点管理」→「待接入的执行器」");
        Log.Info($"  里找到 {Environment.MachineName}，点「接入」，输入配对码：  {shown}");
        Log.Info("  （接入前云端不会调用这台机器上的任何工具）");
        Log.Info("==================================================================");

        try
        {
            while (true)
            {
                Envelope? message = await channel.ReceiveAsync(ct);
                switch (message?.Type)
                {
                    case null:
                        Log.Warn("云端关闭了连接，重连后会显示新的配对码");
                        return Outcome.Served;
                    case MessageTypes.Enrolled when !string.IsNullOrEmpty(message.Token):
                        options.SaveIdentity(message.SiteId ?? "", message.Token);
                        Log.Info($"已接入站点 {message.Message}（{message.SiteId}），令牌保存在 {options.IdentityFile}，以后启动不用再接入");
                        return Outcome.ReconnectNow;
                    case MessageTypes.EnrollRejected:
                        Log.Warn($"{message.Message}，执行器停止。要重新申请接入，再运行一次执行器即可");
                        return Outcome.Stop;
                    case MessageTypes.Error:
                        Log.Warn("云端报错：" + message.Message);
                        break;
                }
            }
        }
        finally
        {
            await channel.CloseAsync("bye");
        }
    }

    /// <summary>
    /// 执行一次调用。每次调用有自己的中止令牌，云端发来 cancel 时只结束这一个（docs/adr/0015）。
    /// 变更（运维确认过的、可能跑很久的命令）不占只读调用的并发名额，免得一条长命令把 agent 的排查卡住；变更工具自己限制并发。
    /// </summary>
    private async Task HandleCallAsync(
        WsChannel channel, Envelope call, SemaphoreSlim slots, ConcurrentDictionary<string, CancellationTokenSource> calls, CancellationToken ct)
    {
        using var callCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bool registered = call.CallId is not null && calls.TryAdd(call.CallId, callCts);
        bool slotted = !registry.IsChange(call.Tool);
        try
        {
            if (slotted)
            {
                await slots.WaitAsync(callCts.Token);
            }

            try
            {
                Log.Info($"执行 {call.Tool} {call.Args?.ToJsonString(ProtocolJson.Options)}");
                Envelope result = await registry.ExecuteAsync(call, callCts.Token);
                Log.Info($"完成 {call.Tool}：{result.Status}，{result.DurationMs}ms，{result.Output?.Length ?? 0} 字符");
                await channel.SendAsync(result, ct);
            }
            finally
            {
                if (slotted)
                {
                    slots.Release();
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // 还在排队就被中止了，没有开始执行。
            await channel.SendAsync(new Envelope
            {
                Type = MessageTypes.ToolResult, CallId = call.CallId, Status = ToolStatus.Cancelled, Output = "已中止，没有开始执行。",
            }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warn($"处理调用 {call.Tool} 失败：{ex.Message}");
        }
        finally
        {
            if (registered)
            {
                calls.TryRemove(new KeyValuePair<string, CancellationTokenSource>(call.CallId!, callCts));
            }
        }
    }
}

/// <summary>读取现场产品的版本号：版本文件的第一行，或产品主程序里的产品版本。读不到就不上报。</summary>
public static class ProductVersionReader
{
    public static string? Read(ExecutorOptions options)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(options.ProductVersionFile))
            {
                string path = options.Resolve(options.ProductVersionFile);
                string? line = File.ReadLines(path).FirstOrDefault(l => l.Trim().Length > 0);
                return line?.Trim();
            }

            if (!string.IsNullOrWhiteSpace(options.ProductVersionAssembly))
            {
                var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(options.Resolve(options.ProductVersionAssembly));
                string? version = info.ProductVersion ?? info.FileVersion;
                // 去掉 .NET 附加的 "+提交哈希" 后缀，只保留版本号。
                return version?.Split('+')[0].Trim();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FileNotFoundException)
        {
            Log.Warn($"读取产品版本失败：{ex.Message}");
        }

        return null;
    }
}
