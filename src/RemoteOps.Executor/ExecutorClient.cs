using System.Net.WebSockets;
using System.Runtime.InteropServices;
using RemoteOps.Executor.Tools;
using RemoteOps.Protocol;

namespace RemoteOps.Executor;

/// <summary>主动连接云端（只出站），断线后指数退避重连，接收工具调用并返回结果。</summary>
public sealed class ExecutorClient(ExecutorOptions options, ToolRegistry registry)
{
    public const string Version = "0.2.0";

    public async Task RunAsync(CancellationToken ct)
    {
        TimeSpan delay = TimeSpan.FromSeconds(2);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                bool served = await ConnectAndServeAsync(ct);
                if (served)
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
                Log.Warn($"连接异常：{ex.Message}");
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

    /// <summary>连上并服务到断开为止。握手成功返回 true（用于重置退避时间）。</summary>
    private async Task<bool> ConnectAndServeAsync(CancellationToken ct)
    {
        using var socket = new ClientWebSocket();
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        Log.Info($"正在连接 {options.CloudUrl}");
        await socket.ConnectAsync(new Uri(options.CloudUrl), ct);

        var channel = new WsChannel(socket);
        await channel.SendAsync(new Envelope
        {
            Type = MessageTypes.Hello,
            SiteId = options.SiteId,
            Token = options.Token,
            ExecutorVersion = Version,
            Os = RuntimeInformation.OSDescription,
            Tools = registry.Definitions,
            ProductVersion = ProductVersionReader.Read(options),
            ApprovalKeyFingerprint = registry.ApprovalKeyFingerprint,
        }, ct);

        Envelope? ack = await channel.ReceiveAsync(ct);
        if (ack?.Type != MessageTypes.HelloAck)
        {
            await channel.CloseAsync("rejected");
            throw new InvalidOperationException("云端拒绝连接：" + (ack?.Message ?? "没有响应"));
        }

        Log.Info($"已连接云端，站点 {options.SiteId}，声明工具 {registry.Definitions.Count} 个");

        using var slots = new SemaphoreSlim(options.MaxConcurrentCalls);
        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var running = new List<Task>();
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
                        running.Add(HandleCallAsync(channel, message, slots, sessionCts.Token));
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

        return true;
    }

    private async Task HandleCallAsync(WsChannel channel, Envelope call, SemaphoreSlim slots, CancellationToken ct)
    {
        await slots.WaitAsync(ct);
        try
        {
            Log.Info($"执行 {call.Tool} {call.Args?.ToJsonString(ProtocolJson.Options)}");
            Envelope result = await registry.ExecuteAsync(call, ct);
            Log.Info($"完成 {call.Tool}：{result.Status}，{result.DurationMs}ms，{result.Output?.Length ?? 0} 字符");
            await channel.SendAsync(result, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warn($"处理调用 {call.Tool} 失败：{ex.Message}");
        }
        finally
        {
            slots.Release();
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
