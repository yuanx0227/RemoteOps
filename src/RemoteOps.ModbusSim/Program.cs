using System.Net;
using System.Net.Sockets;

// 极简 Modbus TCP 从站模拟器：支持功能码 03（保持寄存器）和 04（输入寄存器），其他功能码返回异常码 01。
// 用法：dotnet run --project src/RemoteOps.ModbusSim [端口，默认 5020]
//
// 模拟数据：
//   从站 1（2号线主PLC）：保持寄存器 n = n * 10；寄存器 20 = 运行状态，固定为 2（故障），方便测试 agent 能否发现。
//   从站 2（温湿度变送器）：输入寄存器 0 = 温度×10（约 23℃ 上下波动），1 = 湿度×10（约 55%）。
//   从站 3：模拟设备无响应（不回包），用来测试超时。

Console.OutputEncoding = System.Text.Encoding.UTF8;

int port = args.Length > 0 && int.TryParse(args[0], out int p) ? p : 5020;
var listener = new TcpListener(IPAddress.Loopback, port);
listener.Start();
Console.WriteLine($"Modbus 模拟器已启动：127.0.0.1:{port}（Ctrl+C 退出）");

while (true)
{
    TcpClient client = await listener.AcceptTcpClientAsync();
    _ = Task.Run(() => ServeAsync(client));
}

static async Task ServeAsync(TcpClient client)
{
    using (client)
    {
        NetworkStream stream = client.GetStream();
        var header = new byte[7];
        try
        {
            while (true)
            {
                await stream.ReadExactlyAsync(header);
                int length = (header[4] << 8) | header[5];
                if (length < 2 || length > 260)
                {
                    return;
                }

                var pdu = new byte[length - 1];
                await stream.ReadExactlyAsync(pdu);
                byte unit = header[6];
                byte function = pdu[0];
                Console.WriteLine($"{DateTime.Now:HH:mm:ss} 收到请求：从站 {unit}，功能码 {function}");

                if (unit == 3)
                {
                    continue; // 模拟设备无响应
                }

                byte[] response = BuildResponse(unit, function, pdu);
                var frame = new byte[7 + response.Length];
                Array.Copy(header, frame, 4);              // 事务号 + 协议号原样返回
                frame[4] = (byte)((response.Length + 1) >> 8);
                frame[5] = (byte)(response.Length + 1);
                frame[6] = unit;
                response.CopyTo(frame, 7);
                await stream.WriteAsync(frame);
            }
        }
        catch (Exception ex) when (ex is EndOfStreamException or IOException or SocketException)
        {
            // 客户端断开。
        }
    }
}

static byte[] BuildResponse(byte unit, byte function, byte[] pdu)
{
    if ((function != 3 && function != 4) || pdu.Length < 5)
    {
        return new byte[] { (byte)(function | 0x80), 1 };
    }

    int address = (pdu[1] << 8) | pdu[2];
    int count = (pdu[3] << 8) | pdu[4];
    if (count < 1 || count > 125 || address + count > 65536)
    {
        return new byte[] { (byte)(function | 0x80), 3 };
    }

    var response = new byte[2 + (count * 2)];
    response[0] = function;
    response[1] = (byte)(count * 2);
    for (int i = 0; i < count; i++)
    {
        ushort value = Value(unit, function, address + i);
        response[2 + (2 * i)] = (byte)(value >> 8);
        response[3 + (2 * i)] = (byte)value;
    }

    return response;
}

static ushort Value(byte unit, byte function, int address)
{
    int second = DateTime.Now.Second;
    if (unit == 2 && function == 4)
    {
        return address switch
        {
            0 => (ushort)(230 + (second % 7) - 3),
            1 => (ushort)(550 + (second % 5)),
            _ => (ushort)0,
        };
    }

    if (unit == 1 && function == 3 && address == 20)
    {
        return 2; // 运行状态：故障
    }

    return (ushort)(address * 10 % 65536);
}
