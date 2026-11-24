using System.Text.Json.Nodes;
using RemoteOps.Executor;
using RemoteOps.Executor.Tools;
using RemoteOps.Protocol;

namespace RemoteOps.Executor.Tests;

/// <summary>名称参数校验：服务名、事件来源、数据库标识符会被拼进命令、PowerShell 脚本或系统表查询。</summary>
public class ValidateTests
{
    [Theory]
    [InlineData("nginx")]
    [InlineData("nginx.service")]
    [InlineData("getty@tty1.service")]
    [InlineData("MSSQL$SQLEXPRESS")] // SQL Server 命名实例的服务名带 $（在 PowerShell 单引号字符串里没有特殊含义）
    [InlineData("my-app_2")]
    public void Name_allows_service_names(string name)
    {
        Assert.Equal(name, Validate.Name(name, "服务名"));
    }

    [Theory]
    [InlineData("-Hroot@host")]          // systemctl 会当成选项，通过 SSH 查询另一台主机
    [InlineData("--host=evil")]
    [InlineData("a'; Remove-Item C:\\ -Recurse; '")]
    [InlineData("a' + (calc) + '")]
    [InlineData("a b")]
    [InlineData("a;b")]
    [InlineData("a|b")]
    [InlineData("a`b")]
    [InlineData("$(calc)")]
    [InlineData("$env:x")]
    [InlineData("a\nb")]
    [InlineData("nginx\n")]              // 正则的 $ 会匹配末尾换行之前的位置，必须用 \z
    [InlineData("nginx\r\n")]
    [InlineData("")]
    [InlineData("服务")]
    public void Name_rejects_injection(string name)
    {
        Assert.Throws<ToolException>(() => Validate.Name(name, "服务名"));
    }

    [Fact]
    public void Name_rejects_too_long()
    {
        Assert.Throws<ToolException>(() => Validate.Name(new string('a', 129), "服务名"));
        Assert.Equal(new string('a', 128), Validate.Name(new string('a', 128), "服务名"));
    }

    [Theory]
    [InlineData("Service Control Manager")]
    [InlineData("nginx.service")]
    public void Source_allows_spaces(string source)
    {
        Assert.Equal(source, Validate.Source(source, "来源"));
    }

    [Theory]
    [InlineData("x'; Stop-Computer; '")]
    [InlineData(" leading")]
    [InlineData("-u")]
    [InlineData("a\nb")]
    [InlineData("abc\n")]
    [InlineData("a}; calc; @{b")]
    public void Source_rejects_injection(string source)
    {
        Assert.Throws<ToolException>(() => Validate.Source(source, "来源"));
    }

    [Theory]
    [InlineData("orders")]
    [InlineData("设备表")]
    [InlineData("T_ORDER$1")]
    public void Db_identifier_allows_names(string name)
    {
        Assert.Equal(name, DbAccess.Identifier(name, "表名"));
    }

    [Theory]
    [InlineData("a') OR 1=1 --")]
    [InlineData("a'b")]
    [InlineData("a b")]
    [InlineData("a.b")]
    [InlineData("a\n")]
    [InlineData("")]
    public void Db_identifier_rejects_injection(string name)
    {
        Assert.Throws<ToolException>(() => DbAccess.Identifier(name, "表名"));
    }

    [Fact]
    public void Args_trims_strings_and_clamps_numbers()
    {
        JsonObject args = Ctx.Args(new { name = "  nginx \n", lines = 100000, count = -5, text = "12" });
        Assert.Equal("nginx", Args.Str(args, "name"));
        Assert.Equal(500, Args.Int(args, "lines", 100, 1, 500));
        Assert.Equal(1, Args.Int(args, "count", 2, 1, 5));
        Assert.Equal(12, Args.Int(args, "text", 0, 0, 100));
        Assert.Throws<ToolException>(() => Args.Required(args, "missing"));
        Assert.Throws<ToolException>(() => Args.OneOf(Ctx.Args(new { level = "debug" }), "level", "warning", "error", "warning", "all"));
    }
}

/// <summary>上传前的脱敏：密码、令牌、私钥、身份证号、手机号不能离开现场。</summary>
public class RedactorTests
{
    private static string Redact(string text) => new Redactor(Array.Empty<RedactionRule>()).Apply(text);

    [Theory]
    [InlineData("password=hunter2", "hunter2")]
    [InlineData("PASSWORD = hunter2", "hunter2")]
    [InlineData("pwd=hunter2;", "hunter2")]
    [InlineData("Server=db;User ID=sa;Password=hunter2;", "hunter2")]
    [InlineData("Server=db;User ID=sa;Password=p@ss xyz9;", "xyz9")]        // 连接串里的密码可以带空格
    [InlineData("{\"password\": \"hunter2\"}", "hunter2")]
    [InlineData("{\"password\": \"correct horse battery\"}", "battery")]   // JSON 里带空格的密码
    [InlineData("password: correct horse battery", "battery")]             // YAML
    [InlineData("token: abcdef123456", "abcdef123456")]
    [InlineData("api_key=sk-abcdef", "sk-abcdef")]
    [InlineData("apikey=sk-abcdef", "sk-abcdef")]
    [InlineData("access-key: AKIA1234", "AKIA1234")]
    [InlineData("secret=s3cr3t", "s3cr3t")]
    [InlineData("Authorization: Bearer eyJhbGciOiJIUzI1NiJ9.e30.abc", "eyJhbGciOiJIUzI1NiJ9")]
    [InlineData("connect postgres://admin:S3cretPass@10.0.0.5:5432/db failed", "S3cretPass")]
    [InlineData("jdbc:mysql://root:S3cretPass@db:3306/app", "S3cretPass")]
    [InlineData("身份证 11010519491231002X 登记", "11010519491231002X")]
    [InlineData("联系人电话13812345678", "13812345678")]
    public void Removes_secrets(string text, string secret)
    {
        Assert.DoesNotContain(secret, Redact(text));
    }

    [Fact]
    public void Removes_private_key_block()
    {
        string text = "before\n-----BEGIN RSA PRIVATE KEY-----\nMIIEowIBAAKCAQEA\nabc\n-----END RSA PRIVATE KEY-----\nafter";
        string result = Redact(text);
        Assert.DoesNotContain("MIIEowIBAAKCAQEA", result);
        Assert.Contains("before", result);
        Assert.Contains("after", result);
    }

    [Theory]
    [InlineData("2026-11-23 10:00:00 [INFO] 采集完成，共 128 条")]
    [InlineData("设备 PLC-2 寄存器 20 = 2")]
    [InlineData("订单号 20261123000123")]
    [InlineData("password expired for user admin")]
    public void Keeps_ordinary_log_lines(string text)
    {
        Assert.Equal(text, Redact(text));
    }

    [Fact]
    public void Applies_extra_rules_after_builtin_rules()
    {
        var redactor = new Redactor(new[] { new RedactionRule { Pattern = @"车牌[A-Z0-9]+", Replacement = "车牌***" } });
        Assert.Equal("车牌*** 进厂", redactor.Apply("车牌A12345 进厂"));
    }

    [Fact]
    public void Truncate_keeps_head_and_tail()
    {
        string text = new string('a', 100) + new string('b', 100);
        string result = Redactor.Truncate(text, 50);
        Assert.StartsWith(new string('a', 30), result);
        Assert.EndsWith(new string('b', 20), result);
        Assert.Contains("截断", result);
        Assert.Equal("short", Redactor.Truncate("short", 50));
    }
}

/// <summary>工具注册表：未知工具和变更类工具一律拒绝，所有输出（包括错误信息）都经过脱敏和截断，每次调用写审计。</summary>
public sealed class ToolRegistryTests : IDisposable
{
    private readonly TempDir _tmp = new();

    public void Dispose() => _tmp.Dispose();

    private sealed class FakeTool(string name, Func<JsonObject, string> run, RiskLevel risk = RiskLevel.ReadOnly)
        : ToolBase(name, "测试工具", Schema.Object(), risk)
    {
        public int Calls { get; private set; }

        public override Task<string> ExecuteAsync(JsonObject args, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(run(args));
        }
    }

    private string AuditPath => Path.Combine(_tmp.Path, "audit.log");

    private ToolRegistry Registry(params ITool[] tools) =>
        new(tools, new Redactor(Array.Empty<RedactionRule>()), 200, new AuditLog(AuditPath));

    private static Envelope Call(string tool, object? args = null, Approval? approval = null) => new()
    {
        Type = MessageTypes.ToolCall,
        CallId = Guid.NewGuid().ToString("N"),
        Tool = tool,
        Args = args is null ? new JsonObject() : Ctx.Args(args),
        Approval = approval,
    };

    [Fact]
    public async Task Denies_unknown_tool()
    {
        Envelope result = await Registry().ExecuteAsync(Call("rm_rf"), default);
        Assert.Equal(ToolStatus.Denied, result.Status);
    }

    [Fact]
    public async Task Tool_names_are_case_sensitive()
    {
        var tool = new FakeTool("read_file", _ => "ok");
        Envelope result = await Registry(tool).ExecuteAsync(Call("READ_FILE"), default);
        Assert.Equal(ToolStatus.Denied, result.Status);
        Assert.Equal(0, tool.Calls);
    }

    [Fact]
    public async Task Denies_change_tool_without_approval()
    {
        var tool = new FakeTool("restart_service", _ => "done", RiskLevel.Change);
        Envelope result = await Registry(tool).ExecuteAsync(Call("restart_service"), default);
        Assert.Equal(ToolStatus.Denied, result.Status);
        Assert.Equal(0, tool.Calls);
    }

    [Fact]
    public async Task Denies_change_tool_when_approval_is_for_another_call()
    {
        // 其他确认相关的用例见 ApprovalTests。
        var tool = new FakeTool("restart_service", _ => "done", RiskLevel.Change);
        var approval = new Approval { CallId = "another-call", Tool = "restart_service", By = "zhangsan", At = DateTimeOffset.Now };
        Envelope result = await Registry(tool).ExecuteAsync(Call("restart_service", approval: approval), default);
        Assert.Equal(ToolStatus.Denied, result.Status);
        Assert.Equal(0, tool.Calls);
    }

    [Fact]
    public async Task Redacts_and_truncates_output()
    {
        var tool = new FakeTool("read_file", _ => "password=hunter2\n" + new string('x', 1000));
        Envelope result = await Registry(tool).ExecuteAsync(Call("read_file"), default);
        Assert.Equal(ToolStatus.Ok, result.Status);
        Assert.DoesNotContain("hunter2", result.Output);
        Assert.True(result.Output!.Length < 300);
    }

    [Fact]
    public async Task Redacts_error_messages()
    {
        var tool = new FakeTool("db_query", _ => throw new ToolException("连接失败：Password=hunter2;"));
        Envelope result = await Registry(tool).ExecuteAsync(Call("db_query"), default);
        Assert.Equal(ToolStatus.Error, result.Status);
        Assert.DoesNotContain("hunter2", result.Output);
    }

    [Fact]
    public async Task Unexpected_exceptions_become_errors()
    {
        var tool = new FakeTool("boom", _ => throw new InvalidOperationException("token=abc123"));
        Envelope result = await Registry(tool).ExecuteAsync(Call("boom"), default);
        Assert.Equal(ToolStatus.Error, result.Status);
        Assert.DoesNotContain("abc123", result.Output);
    }

    [Fact]
    public async Task Writes_audit_line_for_every_call()
    {
        var tool = new FakeTool("read_file", _ => "ok");
        ToolRegistry registry = Registry(tool);
        await registry.ExecuteAsync(Call("read_file", new { path = "/var/log/a.log" }), default);
        await registry.ExecuteAsync(Call("unknown"), default);

        string[] lines = File.ReadAllLines(AuditPath);
        Assert.Equal(2, lines.Length);
        Assert.Contains("/var/log/a.log", lines[0]);
        Assert.Contains("denied", lines[1]);
    }

    [Fact]
    public void Only_service_control_and_run_command_are_change_tools()
    {
        // 新加的工具默认应该是只读的；变更工具要在这里显式列出来，提醒评审它需要运维确认。
        var ctx = new ExecutorContext(new ExecutorOptions { AuditLogFile = AuditPath }, new Inventory());

        List<ToolDefinition> definitions = ToolFactory.Create(ctx).Definitions;

        Assert.Equal(new[] { "service_control", "run_command" }, definitions.Where(d => d.Risk != RiskLevel.ReadOnly).Select(d => d.Name));
    }

    [Fact]
    public void Database_tools_are_provided_without_any_configuration()
    {
        var options = new ExecutorOptions { AuditLogFile = AuditPath, AutoDiscoverDatabases = false };
        var ctx = new ExecutorContext(options, new Inventory());

        List<string> names = ToolFactory.Create(ctx).Definitions.Select(d => d.Name).ToList();

        Assert.Contains("db_list", names);
        Assert.Contains("db_schema", names);
        Assert.Contains("db_query", names);
        Assert.Contains("db_template", names);
    }
}

/// <summary>业务库目录：配置的库加上自动发现的库；没有库时 db_list 要告诉 agent 怎么配置。</summary>
public class DatabaseCatalogTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static ExecutorContext Context(params DatabaseOptions[] databases) =>
        new(new ExecutorOptions { AutoDiscoverDatabases = false, Databases = databases.ToList() }, new Inventory());

    [Fact]
    public async Task Db_list_says_so_when_no_database()
    {
        string output = await new DbListTool(Context()).ExecuteAsync(new JsonObject(), default);
        Assert.Contains("没有配置好的业务库", output);
    }

    [Fact]
    public async Task Finds_configured_database_case_insensitively()
    {
        ExecutorContext ctx = Context(new DatabaseOptions { Id = "Main", Type = "sqlserver" });
        Assert.Equal("Main", (await ctx.Databases.FindAsync("main", default)).Id);
        await Assert.ThrowsAsync<ToolException>(() => ctx.Databases.FindAsync("other", default));
    }

    [Fact]
    public async Task Db_query_on_unknown_database_is_rejected_before_connecting()
    {
        var tool = new DbQueryTool(Context());
        await Assert.ThrowsAsync<ToolException>(() =>
            tool.ExecuteAsync(Ctx.Args(new { database = "master", sql = "SELECT 1" }), default));
    }

    [SkippableFact]
    public async Task Discovers_local_sql_server_databases_when_available()
    {
        // 只在装了 SQL Server、且当前账号能用 Windows 集成验证登录的机器上有意义；其他情况跳过。
        Skip.IfNot(OperatingSystem.IsWindows());
        var catalog = new DatabaseCatalog(new ExecutorOptions());
        DatabaseCatalog.Snapshot snapshot = await catalog.GetAsync(default);
        Skip.If(snapshot.Databases.Count == 0 && snapshot.Notes.Count == 0, "本机没有 SQL Server 实例");
        snapshot.Databases.ToList().ForEach(d => output.WriteLine("库：" + d.Id));
        snapshot.Notes.ToList().ForEach(n => output.WriteLine("注意：" + n));

        Assert.All(snapshot.Databases, d => Assert.Equal("sqlserver", d.Type));
        Assert.All(snapshot.Databases, d => Assert.Contains("Integrated Security=True", d.ConnectionString));
    }
}
