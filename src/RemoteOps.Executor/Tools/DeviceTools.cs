using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace RemoteOps.Executor.Tools;

public sealed class ListDevicesTool(ExecutorContext ctx) : ToolBase(
    "list_devices",
    "查询本站点的设备台账：设备 ID、名称、类型、地址、协议、所属产线、位置、是否允许直连，以及备注（寄存器含义、上级网关等）。排查设备问题时先用它找到设备。",
    Schema.Object(new Prop("keyword", "string", "按 ID、名称、类型、产线、位置、备注过滤（可选）")))
{
    public override Task<string> ExecuteAsync(JsonObject args, CancellationToken ct)
    {
        string? keyword = Args.Str(args, "keyword");
        List<Device> devices = ctx.Inventory.Devices;
        if (devices.Count == 0)
        {
            return Task.FromResult("本站点的设备台账为空（devices.json）。");
        }

        IEnumerable<Device> matched = keyword is null
            ? devices
            : devices.Where(d =>
                new[] { d.Id, d.Name, d.Type, d.Line, d.Location, d.Notes, d.Host }
                    .Any(field => field.Contains(keyword, StringComparison.OrdinalIgnoreCase)));

        List<Device> list = matched.Take(100).ToList();
        if (list.Count == 0)
        {
            return Task.FromResult($"台账中没有和“{keyword}”相关的设备（共 {devices.Count} 台）。");
        }

        var sb = new StringBuilder();
        sb.AppendLine($"找到 {list.Count} 台设备（台账共 {devices.Count} 台）：");
        foreach (Device d in list)
        {
            sb.AppendLine(
                $"- {d.Id} | {d.Name} | 类型:{d.Type} | {d.Host}:{d.Port} | 协议:{d.Protocol} | 产线:{d.Line} | 位置:{d.Location} | " +
                $"直连:{(d.AllowDirect ? "允许" : "禁止")}" + (d.Notes.Length > 0 ? $" | 备注:{d.Notes}" : ""));
        }

        return Task.FromResult(sb.ToString());
    }
}

public sealed class PingTool(ExecutorContext ctx) : ToolBase(
    "ping",
    "批量 ping 设备或内网地址，检查是否在线。targets 可以是设备 ID 或内网 IP，多个用逗号分隔，一次最多 64 个。",
    Schema.Object(
        new Prop("targets", "string", "设备 ID 或内网 IP，逗号分隔", Required: true),
        new Prop("count", "integer", "每个目标 ping 几次，默认 2，最多 5")))
{
    public override async Task<string> ExecuteAsync(JsonObject args, CancellationToken ct)
    {
        string[] targets = Args.Required(args, "targets")
            .Split(new[] { ',', '，', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (targets.Length > 64)
        {
            throw new ToolException("一次最多 ping 64 个目标。");
        }

        int count = Args.Int(args, "count", 2, 1, 5);
        using var slots = new SemaphoreSlim(16);
        Task<string>[] tasks = targets.Select(async target =>
        {
            await slots.WaitAsync(ct);
            try
            {
                return await PingOne(target, count);
            }
            finally
            {
                slots.Release();
            }
        }).ToArray();

        string[] results = await Task.WhenAll(tasks);
        return "目标                 地址              成功/次数  平均延迟\n" + string.Join('\n', results);
    }

    private async Task<string> PingOne(string target, int count)
    {
        string host;
        try
        {
            host = ctx.ResolveTarget(target).Host;
        }
        catch (ToolException ex)
        {
            return $"{target,-20} {ex.Message}";
        }

        int ok = 0;
        long totalMs = 0;
        string? error = null;
        using var ping = new Ping();
        for (int i = 0; i < count; i++)
        {
            try
            {
                PingReply reply = await ping.SendPingAsync(host, 1000);
                if (reply.Status == IPStatus.Success)
                {
                    ok++;
                    totalMs += reply.RoundtripTime;
                }
                else
                {
                    error = reply.Status.ToString();
                }
            }
            catch (PingException ex)
            {
                error = ex.InnerException?.Message ?? ex.Message;
            }
        }

        string avg = ok > 0 ? $"{totalMs / ok}ms" : "-";
        string suffix = ok < count && error is not null ? $"  ({error})" : "";
        return $"{target,-20} {host,-16} {ok,4}/{count,-4}  {avg}{suffix}";
    }
}

public sealed class CheckPortTool(ExecutorContext ctx) : ToolBase(
    "check_port",
    "检查设备或内网地址的 TCP 端口能否连通（例如 Modbus 502、OPC UA 4840、数据库端口）。target 为设备 ID 时，port 可省略，默认用台账里的端口。",
    Schema.Object(
        new Prop("target", "string", "设备 ID 或内网 IP", Required: true),
        new Prop("port", "integer", "端口号（可选）")))
{
    public override async Task<string> ExecuteAsync(JsonObject args, CancellationToken ct)
    {
        string target = Args.Required(args, "target");
        (string host, Device? device) = ctx.ResolveTarget(target);
        int port = Args.OptionalInt(args, "port", 1, 65535)
            ?? (device is { Port: > 0 } ? device.Port : throw new ToolException("请提供 port 参数。"));

        using var client = new TcpClient();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(3));
        var stopwatch = Stopwatch.StartNew();
        try
        {
            await client.ConnectAsync(host, port, cts.Token);
            return $"{host}:{port} 可以连通（{stopwatch.ElapsedMilliseconds}ms）。";
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return $"{host}:{port} 连接超时（3 秒），可能是网络不通、被防火墙拦截或设备无响应。";
        }
        catch (SocketException ex)
        {
            return $"{host}:{port} 连接失败：{ex.SocketErrorCode}（{ex.Message}）。";
        }
    }
}

public sealed class ModbusReadTool(ExecutorContext ctx) : ToolBase(
    "modbus_read",
    "直接读取 Modbus TCP 设备的保持寄存器或输入寄存器（只读）。仅限台账中标记允许直连的设备，同一设备有调用频率限制。" +
    "address 是从 0 开始的协议地址：保持寄存器 40001 对应 0，输入寄存器 30001 对应 0。能从日志或网关查到的信息优先不要直读设备。",
    Schema.Object(
        new Prop("device_id", "string", "台账中的设备 ID", Required: true),
        new Prop("area", "string", "寄存器区，默认 holding", Enum: new[] { "holding", "input" }),
        new Prop("address", "integer", "起始地址（0 基）", Required: true),
        new Prop("count", "integer", "读取个数，默认 10，最多 64")))
{
    private static readonly ConcurrentDictionary<string, DateTime> LastCall = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object RateLock = new();

    public override async Task<string> ExecuteAsync(JsonObject args, CancellationToken ct)
    {
        string deviceId = Args.Required(args, "device_id");
        Device device = ctx.Inventory.Find(deviceId) ?? throw new ToolException($"台账中没有设备“{deviceId}”。");
        if (!device.Protocol.Equals("modbus-tcp", StringComparison.OrdinalIgnoreCase))
        {
            throw new ToolException($"设备 {device.Id} 的协议是“{device.Protocol}”，不是 modbus-tcp。");
        }

        if (!device.AllowDirect)
        {
            throw new ToolException($"台账标记设备 {device.Id} 禁止直连（可能只允许一个主站，或设备较弱）。请改为查看网关、SCADA 或采集程序的日志。");
        }

        string area = Args.OneOf(args, "area", "holding", "holding", "input");
        int address = Args.Int(args, "address", 0, 0, 65535);
        int count = Args.Int(args, "count", 10, 1, 64);
        if (address + count > 65536)
        {
            throw new ToolException("地址范围超出 0–65535。");
        }

        TimeSpan minInterval = TimeSpan.FromMilliseconds(ctx.Options.ModbusMinIntervalMs);
        lock (RateLock)
        {
            DateTime now = DateTime.UtcNow;
            if (LastCall.TryGetValue(device.Id, out DateTime last) && now - last < minInterval)
            {
                throw new ToolException($"对设备 {device.Id} 的读取过于频繁，请合并成一次读取，或至少间隔 {ctx.Options.ModbusMinIntervalMs}ms。");
            }

            LastCall[device.Id] = now;
        }

        byte function = area == "input" ? (byte)4 : (byte)3;
        int port = device.Port > 0 ? device.Port : 502;
        ushort[] values;
        try
        {
            values = await ModbusTcp.ReadRegistersAsync(
                device.Host, port, (byte)device.UnitId, function, (ushort)address, (ushort)count, TimeSpan.FromSeconds(3), ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ToolException($"连接或读取 {device.Host}:{port} 超时（3 秒）。");
        }
        catch (SocketException ex)
        {
            throw new ToolException($"连接 {device.Host}:{port} 失败：{ex.SocketErrorCode}。");
        }
        catch (EndOfStreamException)
        {
            throw new ToolException("设备在返回完整数据前断开了连接。");
        }

        var sb = new StringBuilder();
        sb.AppendLine($"{device.Name}（{device.Id}，{device.Host}:{port}，从站 {device.UnitId}）{(area == "input" ? "输入" : "保持")}寄存器：");
        sb.AppendLine("  地址    无符号    有符号    十六进制");
        for (int i = 0; i < values.Length; i++)
        {
            ushort v = values[i];
            sb.AppendLine($"{address + i,6} {v,9} {(short)v,9}    0x{v:X4}");
        }

        if (device.Notes.Length > 0)
        {
            sb.AppendLine($"台账备注：{device.Notes}");
        }

        return sb.ToString();
    }
}

/// <summary>最小的 Modbus TCP 只读客户端，只实现功能码 03（保持寄存器）和 04（输入寄存器）。</summary>
public static class ModbusTcp
{
    public static async Task<ushort[]> ReadRegistersAsync(
        string host, int port, byte unitId, byte function, ushort address, ushort count, TimeSpan timeout, CancellationToken ct)
    {
        if (function is not (3 or 4))
        {
            throw new ArgumentOutOfRangeException(nameof(function), "只支持读功能码 03 和 04");
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        using var client = new TcpClient { NoDelay = true };
        await client.ConnectAsync(host, port, cts.Token);
        using NetworkStream stream = client.GetStream();

        ushort transactionId = (ushort)Random.Shared.Next(1, 65535);
        byte[] request =
        {
            (byte)(transactionId >> 8), (byte)transactionId, // 事务号
            0, 0,                                            // 协议号，固定 0
            0, 6,                                            // 后续字节数
            unitId,
            function,
            (byte)(address >> 8), (byte)address,
            (byte)(count >> 8), (byte)count,
        };
        await stream.WriteAsync(request, cts.Token);

        var header = new byte[7];
        await stream.ReadExactlyAsync(header, cts.Token);
        int responseTransaction = (header[0] << 8) | header[1];
        if (responseTransaction != transactionId)
        {
            throw new ToolException("Modbus 响应的事务号不匹配。");
        }

        int length = (header[4] << 8) | header[5];
        if (length < 3 || length > 260)
        {
            throw new ToolException($"Modbus 响应长度异常：{length}。");
        }

        var pdu = new byte[length - 1];
        await stream.ReadExactlyAsync(pdu, cts.Token);

        if ((pdu[0] & 0x80) != 0)
        {
            throw new ToolException($"设备返回 Modbus 异常码 {pdu[1]}（{ExceptionName(pdu[1])}）。");
        }

        if (pdu[0] != function)
        {
            throw new ToolException($"Modbus 响应的功能码不符：{pdu[0]}。");
        }

        int byteCount = pdu[1];
        if (byteCount != count * 2 || pdu.Length < 2 + byteCount)
        {
            throw new ToolException($"Modbus 响应的数据长度不符：期望 {count * 2} 字节，实际 {byteCount} 字节。");
        }

        var values = new ushort[count];
        for (int i = 0; i < count; i++)
        {
            values[i] = (ushort)((pdu[2 + (2 * i)] << 8) | pdu[3 + (2 * i)]);
        }

        return values;
    }

    private static string ExceptionName(byte code) => code switch
    {
        1 => "不支持的功能码",
        2 => "非法数据地址",
        3 => "非法数据值",
        4 => "从站设备故障",
        6 => "从站设备忙",
        10 => "网关路径不可用",
        11 => "网关目标设备无响应",
        _ => "未知异常",
    };
}
