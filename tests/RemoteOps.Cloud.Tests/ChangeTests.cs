using RemoteOps.Cloud;
using RemoteOps.Cloud.Data;

namespace RemoteOps.Cloud.Tests;

public class ChangeTests
{
    [Theory]
    [InlineData("""{"reason": "日志里 OOM", "name": "collector", "action": "restart"}""", "重启服务 collector")]
    [InlineData("""{"name": "MSSQLSERVER", "action": "start", "reason": "服务停止"}""", "启动服务 MSSQLSERVER")]
    [InlineData("""{"name": "nginx", "action": "stop"}""", "停止服务 nginx")]
    public void Describe_service_control_in_words(string args, string expected)
    {
        Assert.Equal(expected, ChangeStore.Describe(new ChangeRequest { Tool = "service_control", Args = args }));
    }

    [Fact]
    public void Describe_run_command_shows_the_command()
    {
        var c = new ChangeRequest { Tool = "run_command", Args = """{"command": "Stop-Process -Id 20136", "reason": "进程卡死"}""" };
        Assert.Equal("执行命令 Stop-Process -Id 20136", ChangeStore.Describe(c));
    }

    [Fact]
    public void Describe_other_tools_omits_reason()
    {
        var c = new ChangeRequest { Tool = "clean_dir", Args = """{"reason": "磁盘满", "path": "/tmp/x"}""" };
        Assert.Equal("clean_dir /tmp/x", ChangeStore.Describe(c));
    }

    [Theory]
    [InlineData(ChangeStatus.Rejected, "拒绝")]
    [InlineData(ChangeStatus.Expired, "作废")]
    [InlineData(ChangeStatus.Executed, "验证")]
    [InlineData(ChangeStatus.Denied, "不要重复提交")]
    [InlineData(ChangeStatus.Failed, "失败")]
    [InlineData(ChangeStatus.Approved, "正在现场执行")]
    [InlineData(ChangeStatus.Cancelled, "中止")]
    public void Notice_tells_agent_what_happened(string status, string expected)
    {
        var c = new ChangeRequest
        {
            Id = 5,
            Tool = "service_control",
            Args = """{"name": "collector", "action": "restart"}""",
            Status = status,
            Output = "ok",
            DecidedBy = new User { DisplayName = "张三" },
        };
        string notice = ChangeStore.Notice(c);
        Assert.Contains("重启服务 collector", notice);
        Assert.Contains(expected, notice);
    }
}
