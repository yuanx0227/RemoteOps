using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using RemoteOps.Protocol;

namespace RemoteOps.Executor;

/// <summary>设备台账中的一台设备，对应 devices.json 里的一项。</summary>
public sealed class Device
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";

    /// <summary>设备类型，例如 plc、gateway、sensor、server、scale。</summary>
    public string Type { get; set; } = "";

    public string Host { get; set; } = "";
    public int Port { get; set; }

    /// <summary>通讯协议，例如 modbus-tcp、opc-ua、mqtt、http。</summary>
    public string Protocol { get; set; } = "";

    /// <summary>Modbus 从站号。</summary>
    public int UnitId { get; set; } = 1;

    public string Line { get; set; } = "";
    public string Location { get; set; } = "";

    /// <summary>是否允许执行器直接连设备读取。只允许单主站的设备、弱设备请设为 false。</summary>
    public bool AllowDirect { get; set; }

    /// <summary>给 agent 看的备注，例如寄存器含义、上级网关、常见故障。</summary>
    public string Notes { get; set; } = "";
}

public sealed class Inventory
{
    public List<Device> Devices { get; set; } = new();

    public Device? Find(string idOrHost) =>
        Devices.FirstOrDefault(d => string.Equals(d.Id, idOrHost, StringComparison.OrdinalIgnoreCase))
        ?? Devices.FirstOrDefault(d => string.Equals(d.Host, idOrHost, StringComparison.OrdinalIgnoreCase));

    public static Inventory Load(string path)
    {
        if (!File.Exists(path))
        {
            Log.Warn($"找不到设备台账 {path}，按空台账处理");
            return new Inventory();
        }

        return JsonSerializer.Deserialize<Inventory>(File.ReadAllText(path), ProtocolJson.Options) ?? new Inventory();
    }
}

public static class Net
{
    /// <summary>是否为内网、回环或链路本地地址。台账之外的目标只允许这些地址。</summary>
    public static bool IsPrivate(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip))
        {
            return true;
        }

        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            byte[] b = ip.GetAddressBytes();
            return b[0] == 10
                || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 169 && b[1] == 254);
        }

        return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || (ip.GetAddressBytes()[0] & 0xFE) == 0xFC;
    }
}
