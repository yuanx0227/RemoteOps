using System.Net.WebSockets;
using System.Text.Json;

namespace RemoteOps.Protocol;

/// <summary>在 WebSocket 上收发 <see cref="Envelope"/>。发送是线程安全的，接收只能由一个循环调用。</summary>
public sealed class WsChannel
{
    private const int MaxMessageBytes = 4 * 1024 * 1024;

    private readonly WebSocket _socket;
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    public WsChannel(WebSocket socket) => _socket = socket;

    public bool IsOpen => _socket.State == WebSocketState.Open;

    public async Task SendAsync(Envelope envelope, CancellationToken ct)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(envelope, ProtocolJson.Options);
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _socket.SendAsync(new ReadOnlyMemory<byte>(bytes), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>接收下一条消息；对方关闭连接时返回 null。</summary>
    public async Task<Envelope?> ReceiveAsync(CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var ms = new MemoryStream();
        while (true)
        {
            ValueWebSocketReceiveResult result = await _socket.ReceiveAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }

            ms.Write(buffer, 0, result.Count);
            if (ms.Length > MaxMessageBytes)
            {
                throw new InvalidDataException("消息超过大小上限");
            }

            if (result.EndOfMessage)
            {
                break;
            }
        }

        return JsonSerializer.Deserialize<Envelope>(ms.ToArray(), ProtocolJson.Options);
    }

    /// <summary>尽量体面地关闭连接，出错也不抛异常。reason 用英文短语（协议限制 123 字节）。</summary>
    public async Task CloseAsync(string reason)
    {
        try
        {
            if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, reason, cts.Token).ConfigureAwait(false);
            }
        }
        catch
        {
            // 连接已经坏了，忽略。
        }
    }
}
