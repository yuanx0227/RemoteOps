using System.Net;
using RemoteOps.Executor;
using RemoteOps.Executor.Tools;

namespace RemoteOps.Executor.Tests;

/// <summary>ping、check_port 只能访问台账设备或内网地址；modbus_read 只能读台账里允许直连的设备。</summary>
public class NetworkGuardTests
{
    private static readonly Device Plc = new()
    {
        Id = "PLC-2", Host = "192.168.10.20", Port = 502, Protocol = "modbus-tcp", AllowDirect = true,
    };

    private static readonly Device WeakPlc = new()
    {
        Id = "PLC-3", Host = "192.168.10.30", Port = 502, Protocol = "modbus-tcp", AllowDirect = false,
    };

    private static readonly Device Gateway = new()
    {
        Id = "GW-1", Host = "gw.factory.local", Port = 80, Protocol = "http", AllowDirect = true,
    };

    private static ExecutorContext Context() => Ctx.Create(devices: new[] { Plc, WeakPlc, Gateway });

    [Theory]
    [InlineData("10.0.0.1")]
    [InlineData("10.255.255.255")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.255")]
    [InlineData("192.168.1.1")]
    [InlineData("169.254.1.1")]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("fe80::1")]
    [InlineData("fd00::1")]
    [InlineData("fc00::1")]
    [InlineData("::ffff:10.0.0.1")]
    public void Private_addresses_are_private(string address)
    {
        Assert.True(Net.IsPrivate(IPAddress.Parse(address)));
    }

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("172.15.255.255")]
    [InlineData("172.32.0.1")]
    [InlineData("192.169.0.1")]
    [InlineData("11.0.0.1")]
    [InlineData("100.64.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("255.255.255.255")]
    [InlineData("224.0.0.1")]
    [InlineData("2001:4860:4860::8888")]
    [InlineData("::ffff:8.8.8.8")]
    [InlineData("64:ff9b::808:808")] // NAT64 映射到公网
    [InlineData("2002:808:808::1")]  // 6to4 映射到公网
    public void Public_addresses_are_not_private(string address)
    {
        Assert.False(Net.IsPrivate(IPAddress.Parse(address)));
    }

    [Fact]
    public void Resolves_devices_by_id_or_host()
    {
        Assert.Equal("192.168.10.20", Context().ResolveTarget("PLC-2").Host);
        Assert.Equal("192.168.10.20", Context().ResolveTarget("plc-2").Host);
        Assert.Equal("gw.factory.local", Context().ResolveTarget("GW-1").Host);
        Assert.Same(Gateway, Context().ResolveTarget("gw.factory.local").Device);
    }

    [Theory]
    [InlineData("10.1.2.3")]
    [InlineData("192.168.0.100")]
    public void Allows_private_ip_not_in_inventory(string target)
    {
        (string host, Device? device) = Context().ResolveTarget(target);
        Assert.Equal(target, host);
        Assert.Null(device);
    }

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("example.com")]
    [InlineData("localhost")]
    [InlineData("intranet-host")] // 主机名可能被 DNS 解析到公网，不在台账里就不允许
    [InlineData("10.0.0.1.nip.io")]
    [InlineData("0x0a000001.example.com")]
    [InlineData("::ffff:8.8.8.8")]
    [InlineData("http://10.0.0.1")]
    [InlineData("")]
    public void Rejects_targets_outside_inventory_and_private_ranges(string target)
    {
        Assert.Throws<ToolException>(() => Context().ResolveTarget(target));
    }

    [Theory]
    [InlineData("8")]          // IPAddress.Parse 会把它当成 0.0.0.8
    [InlineData("134744072")]  // 十进制写法的 8.8.8.8
    [InlineData("0x08080808")] // 十六进制写法的 8.8.8.8
    [InlineData("8.8.2056")]   // 三段写法的 8.8.8.8
    public void Rejects_unusual_ipv4_spellings_of_public_addresses(string target)
    {
        Assert.Throws<ToolException>(() => Context().ResolveTarget(target));
    }

    [Fact]
    public async Task Check_port_rejects_public_target_before_connecting()
    {
        var tool = new CheckPortTool(Context());
        await Assert.ThrowsAsync<ToolException>(() => tool.ExecuteAsync(Ctx.Args(new { target = "8.8.8.8", port = 53 }), default));
    }

    [Fact]
    public async Task Ping_reports_public_target_as_not_allowed()
    {
        var tool = new PingTool(Context());
        string output = await tool.ExecuteAsync(Ctx.Args(new { targets = "8.8.8.8,example.com", count = 1 }), default);
        Assert.Contains("不允许访问", output);
        Assert.DoesNotContain("1/1", output);
    }

    [Fact]
    public async Task Ping_rejects_too_many_targets()
    {
        var tool = new PingTool(Context());
        string targets = string.Join(',', Enumerable.Range(1, 65).Select(i => $"10.0.0.{i}"));
        await Assert.ThrowsAsync<ToolException>(() => tool.ExecuteAsync(Ctx.Args(new { targets }), default));
    }

    [Theory]
    [InlineData("PLC-3", "禁止直连")]       // 台账标记不允许直连
    [InlineData("GW-1", "不是 modbus-tcp")] // 协议不对
    [InlineData("192.168.10.30", "禁止直连")] // 用地址指代设备，同样按台账标记处理
    [InlineData("10.0.0.9", "台账中没有")]    // 内网地址也不行，必须是台账设备
    public async Task Modbus_read_only_reads_devices_marked_allow_direct(string deviceId, string? message)
    {
        var tool = new ModbusReadTool(Context());
        var ex = await Assert.ThrowsAnyAsync<ToolException>(() =>
            tool.ExecuteAsync(Ctx.Args(new { device_id = deviceId, address = 0, count = 1 }), default));
        if (message is not null)
        {
            Assert.Contains(message, ex.Message);
        }
    }
}
