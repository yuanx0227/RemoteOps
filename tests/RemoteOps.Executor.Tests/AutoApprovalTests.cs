using System.Text.Json.Nodes;
using RemoteOps.Executor.Tools;
using RemoteOps.Protocol;

namespace RemoteOps.Executor.Tests;

/// <summary>「本 case 内不再询问」（docs/adr/0018）：只认只读诊断命令，现场可以关掉。</summary>
public sealed class AutoApprovalTests
{
    [Theory]
    [InlineData("ping -n 30 baidu.com", "ping")]
    [InlineData("PING.EXE 10.0.0.1", "ping")]
    [InlineData("tracert -d 10.0.0.1", "tracert")]
    [InlineData("nslookup gw-02.local", "nslookup")]
    [InlineData("ipconfig /all", "ipconfig")]
    [InlineData("ipconfig", "ipconfig")]
    [InlineData("route print -4", "route")]
    [InlineData("netstat -ano", "netstat")]
    [InlineData("arp -a", "arp")]
    [InlineData("Test-NetConnection 10.0.0.5 -Port 502", "test-netconnection")]
    public void Classifies_read_only_diagnostics(string command, string kind) =>
        Assert.Equal(kind, DiagnosticCommands.Classify(command));

    [Theory]
    [InlineData("ipconfig /release")]
    [InlineData("ipconfig /flushdns")]
    [InlineData("route add 10.0.0.0 mask 255.0.0.0 10.0.0.1")]
    [InlineData("route delete 10.0.0.0")]
    [InlineData("arp -d 10.0.0.1")]
    [InlineData("netstat -an 5")]
    [InlineData("nslookup")]
    [InlineData("ping baidu.com; Stop-Computer")]
    [InlineData("ping baidu.com | Out-File x.txt")]
    [InlineData("ping baidu.com && shutdown -r")]
    [InlineData("ping $(whoami)")]
    [InlineData("ping `hostname`")]
    [InlineData("ping 'a b'")]
    [InlineData("ping baidu.com > /tmp/x")]
    [InlineData("ping baidu.com\nreboot")]
    [InlineData("Stop-Process -Name collector")]
    [InlineData("net stop collector")]
    [InlineData("")]
    public void Rejects_anything_else(string command) => Assert.Null(DiagnosticCommands.Classify(command));

    private static Envelope Call(string command, bool auto)
    {
        const string callId = "c1";
        return new Envelope
        {
            Type = MessageTypes.ToolCall,
            CallId = callId,
            Tool = "run_command",
            Args = new JsonObject { ["command"] = command, ["reason"] = "x" },
            Approval = new Approval { CallId = callId, Tool = "run_command", By = "zhangsan", Auto = auto },
        };
    }

    [Fact]
    public void Accepts_auto_approved_diagnostics_only()
    {
        Assert.Null(ApprovalCheck.Check(Call("ping -n 4 baidu.com", auto: true)));
        Assert.Contains("单独确认", ApprovalCheck.Check(Call("Stop-Process -Name collector", auto: true)));

        // 运维逐条确认的任意命令不受影响。
        Assert.Null(ApprovalCheck.Check(Call("Stop-Process -Name collector", auto: false)));
    }

    [Fact]
    public void Site_can_turn_auto_approval_off()
    {
        Assert.Contains("allowAutoApprovedCommands", ApprovalCheck.Check(Call("ping -n 4 baidu.com", auto: true), allowAuto: false));
        Assert.Null(ApprovalCheck.Check(Call("ping -n 4 baidu.com", auto: false), allowAuto: false));
    }
}
