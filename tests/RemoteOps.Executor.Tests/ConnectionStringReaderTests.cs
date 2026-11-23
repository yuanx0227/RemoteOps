using System.Data.Common;
using System.Text.Json.Nodes;
using RemoteOps.Executor;
using RemoteOps.Executor.Tools;

namespace RemoteOps.Executor.Tests;

/// <summary>连接串里的引用 {from:文件#键}：执行器在现场读产品配置文件替换，密码不经过 agent。</summary>
public sealed class ConnectionStringReaderTests : IDisposable
{
    private readonly TempDir _tmp = new();

    public void Dispose() => _tmp.Dispose();

    private static string NoCheck(string path) => path;

    private static string Part(string connectionString, string key)
    {
        var b = new DbConnectionStringBuilder { ConnectionString = connectionString };
        return b.TryGetValue(key, out object? v) ? v?.ToString() ?? "" : "";
    }

    private string Build(string type, string connection, string? user = null, string? password = null) =>
        ConnectionStringReader.Build(type, connection, user, password, NoCheck);

    [Fact]
    public void Leaves_plain_connection_string_unchanged()
    {
        Assert.Equal("Server=a;Password=x", Build("mysql", "Server=a;Password=x"));
    }

    [Fact]
    public void Whole_connection_string_from_appsettings_json()
    {
        string file = _tmp.File("appsettings.json", """
            {
              // 产品配置
              "ConnectionStrings": {
                "Default": "Server=10.0.0.5;Database=collector;User ID=app;Password=p@ss;",
              },
            }
            """);
        string cs = Build("mysql", $"{{from:{file}#ConnectionStrings:Default}}");
        Assert.Equal("10.0.0.5", Part(cs, "Server"));
        Assert.Equal("p@ss", Part(cs, "Password"));
    }

    [Fact]
    public void Json_keys_are_case_insensitive_and_accept_dots()
    {
        string file = _tmp.File("appsettings.json", """{"connectionStrings":{"default":"Server=h"}}""");
        Assert.Equal("h", Part(Build("mysql", $"{{from:{file}#ConnectionStrings.Default}}"), "Server"));
    }

    [Fact]
    public void Password_reference_embedded_in_connection_string()
    {
        string file = _tmp.File("db.properties", "db.password=pw;with;semicolons\n");
        string cs = Build("mysql", $"Server=10.0.0.5;Database=mes;User ID=app;Password={{from:{file}#db.password}}");
        Assert.Equal("10.0.0.5", Part(cs, "Server"));
        Assert.Equal("pw;with;semicolons", Part(cs, "Password"));
    }

    [Theory]
    [InlineData("a\"b'c")]
    [InlineData(" leading space")]
    [InlineData("x=y")]
    public void Embedded_reference_survives_special_characters(string password)
    {
        string file = _tmp.File("app.env", "DB_PASSWORD=" + password + "\n");
        // .env 里的值会被去掉首尾空白，按读出来的值比较。
        string expected = ConnectionStringReader.ReadAll(file)["DB_PASSWORD"];
        string cs = Build("mysql", $"Server=10.0.0.5;Password={{from:{file}#DB_PASSWORD}};Database=d");
        Assert.Equal(expected, Part(cs, "Password"));
        Assert.Equal("d", Part(cs, "Database"));
    }

    [Fact]
    public void Reference_embedded_in_jdbc_url_is_url_encoded()
    {
        string file = _tmp.File("db.properties", "pwd=p&w=d?\n");
        string cs = Build("mysql", $"jdbc:mysql://10.0.0.5/mes?user=app&password={{from:{file}#pwd}}");
        Assert.Equal("p&w=d?", Part(cs, "Password"));
        Assert.Equal("app", Part(cs, "User ID"));
    }

    [Fact]
    public void Web_config_connection_strings_and_app_settings()
    {
        string file = _tmp.File("web.config", """
            <?xml version="1.0"?>
            <configuration>
              <connectionStrings>
                <add name="Main" connectionString="Data Source=.;Initial Catalog=Collector;User ID=sa;Password=x" />
              </connectionStrings>
              <appSettings>
                <add key="ReportDb" value="Data Source=.;Initial Catalog=Report;Integrated Security=True" />
              </appSettings>
            </configuration>
            """);
        Assert.Equal("Collector", Part(Build("sqlserver", $"{{from:{file}#Main}}"), "Initial Catalog"));
        Assert.Equal("Report", Part(Build("sqlserver", $"{{from:{file}#ReportDb}}"), "Initial Catalog"));
    }

    [Fact]
    public void Spring_yaml_jdbc_url_with_user_and_password_references()
    {
        string file = _tmp.File("application.yml", """
            server:
              port: 8080
            spring:
              datasource:
                # 业务库
                url: jdbc:mysql://192.168.1.20:3307/mes?useSSL=false&serverTimezone=Asia/Shanghai
                username: mes_app
                password: "s3cret #1"
            """);
        string cs = Build("mysql", $"{{from:{file}#spring.datasource.url}}",
            $"{{from:{file}#spring.datasource.username}}", $"{{from:{file}#spring.datasource.password}}");
        Assert.Equal("192.168.1.20", Part(cs, "Server"));
        Assert.Equal("3307", Part(cs, "Port"));
        Assert.Equal("mes", Part(cs, "Database"));
        Assert.Equal("mes_app", Part(cs, "User ID"));
        Assert.Equal("s3cret #1", Part(cs, "Password"));
    }

    [Fact]
    public void Expands_environment_placeholder_with_default()
    {
        Environment.SetEnvironmentVariable("REMOTEOPS_TEST_DB_PWD", "from-env");
        try
        {
            string file = _tmp.File("application.yaml", """
                spring:
                  datasource:
                    username: ${DB_USER:app}
                    password: ${REMOTEOPS_TEST_DB_PWD:fallback}
                """);
            string cs = Build("postgresql", "jdbc:postgresql://10.0.0.9:5433/d",
                $"{{from:{file}#spring.datasource.username}}", $"{{from:{file}#spring.datasource.password}}");
            Assert.Equal("app", Part(cs, "User ID"));
            Assert.Equal("from-env", Part(cs, "Password"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("REMOTEOPS_TEST_DB_PWD", null);
        }
    }

    [Fact]
    public void Rejects_encrypted_value()
    {
        string file = _tmp.File("application.yml", "spring:\n  datasource:\n    password: ENC(abcdef)\n");
        var ex = Assert.Throws<ToolException>(() =>
            Build("mysql", "Server=10.0.0.1", "u", $"{{from:{file}#spring.datasource.password}}"));
        Assert.Contains("加密", ex.Message);
    }

    [Fact]
    public void Missing_key_error_does_not_contain_file_content()
    {
        string file = _tmp.File("appsettings.json", """{"ConnectionStrings":{"Default":"Server=h;Password=topsecret"}}""");
        var ex = Assert.Throws<ToolException>(() => Build("mysql", $"{{from:{file}#ConnectionStrings:Other}}"));
        Assert.Contains("ConnectionStrings:Other", ex.Message);
        Assert.DoesNotContain("topsecret", ex.Message);
    }

    [Fact]
    public void Missing_file_is_reported()
    {
        Assert.Throws<ToolException>(() => Build("mysql", $"{{from:{Path.Combine(_tmp.Path, "nope.json")}#x}}"));
    }

    [Fact]
    public void Reference_file_must_pass_the_path_check()
    {
        string allowed = _tmp.Dir("config");
        string outside = _tmp.File(Path.Combine("secret", "appsettings.json"), """{"ConnectionStrings":{"Default":"Server=h"}}""");
        var guard = new PathGuard(new[] { allowed });

        Assert.Throws<ToolException>(() =>
            ConnectionStringReader.Build("mysql", $"{{from:{outside}#ConnectionStrings:Default}}", null, null, guard.Check));
    }

    // ---------- JDBC URL 转换 ----------

    [Fact]
    public void Converts_sqlserver_jdbc_url()
    {
        string cs = ConnectionStringReader.FromJdbc("sqlserver",
            "jdbc:sqlserver://10.0.0.8:1433;databaseName=Collector;encrypt=false;user=sa;password=x", null, null);
        Assert.Equal("10.0.0.8,1433", Part(cs, "Data Source"));
        Assert.Equal("Collector", Part(cs, "Initial Catalog"));
        Assert.Equal("sa", Part(cs, "User ID"));
        Assert.Equal("x", Part(cs, "Password"));
    }

    [Fact]
    public void Converts_sqlserver_jdbc_url_without_user_to_integrated_security()
    {
        string cs = ConnectionStringReader.FromJdbc("sqlserver", "jdbc:sqlserver://localhost;databaseName=A;integratedSecurity=true", null, null);
        Assert.Equal("True", Part(cs, "Integrated Security"));
    }

    [Fact]
    public void Converts_jtds_dm_and_kingbase_urls()
    {
        Assert.Equal("h,1433", Part(ConnectionStringReader.FromJdbc("sqlserver", "jdbc:jtds:sqlserver://h:1433/Collector", "u", "p"), "Data Source"));

        string dm = ConnectionStringReader.FromJdbc("dm", "jdbc:dm://10.1.1.1/FUEL", "SYSDBA", "pw");
        Assert.Equal("5236", Part(dm, "Port"));
        Assert.Equal("FUEL", Part(dm, "Schema"));
        Assert.Equal("pw", Part(dm, "PWD"));

        string kb = ConnectionStringReader.FromJdbc("kingbase", "jdbc:kingbase8://10.1.1.2/fuel", "system", "pw");
        Assert.Equal("54321", Part(kb, "Port"));
    }

    [Fact]
    public void Uses_first_host_of_failover_url_and_rejects_unknown_url()
    {
        Assert.Equal("a", Part(ConnectionStringReader.FromJdbc("mysql", "jdbc:mysql://a:3306,b:3306/db", "u", "p"), "Server"));
        Assert.Throws<ToolException>(() => ConnectionStringReader.FromJdbc("mysql", "jdbc:oracle:thin:@h:1521:orcl", "u", "p"));
    }
}

/// <summary>agent 自己指定的数据库连接：开关、连接目标、危险选项、引用文件的目录限制、禁止表。</summary>
public sealed class AgentDbConnectTests : IDisposable
{
    private readonly TempDir _tmp = new();
    private readonly string _config;

    public AgentDbConnectTests()
    {
        _config = _tmp.Dir("config");
        _tmp.File(Path.Combine("config", "appsettings.json"),
            """{"ConnectionStrings":{"Public":"Server=8.8.8.8;Database=d;User ID=u;Password=topsecret","Internal":"Server=10.0.0.5;Database=d"}}""");
    }

    public void Dispose() => _tmp.Dispose();

    private ExecutorContext Context(bool allow = true, params DatabaseOptions[] databases) => new(
        new ExecutorOptions
        {
            AutoDiscoverDatabases = false,
            AllowAgentDbConnect = allow,
            AllowedReadDirs = { _config },
            Databases = databases.ToList(),
        },
        new Inventory { Devices = { new Device { Id = "DB-1", Host = "db-server.factory" } } });

    private static JsonObject Args(object o) => Ctx.Args(o);

    [Fact]
    public async Task Builds_ad_hoc_connection_to_internal_host()
    {
        DatabaseOptions db = await DbTarget.ResolveAsync(Context(),
            Args(new { type = "mysql", connection = "Server=10.0.0.5;Database=mes;User ID=app;Password=x" }), default);
        Assert.Equal(DbTarget.AdHocId, db.Id);
        Assert.True(db.ConnectionStringResolved);
    }

    [Fact]
    public async Task Still_supports_configured_database_id()
    {
        ExecutorContext ctx = Context(true, new DatabaseOptions { Id = "main", Type = "mysql", ConnectionString = "Server=10.0.0.5" });
        Assert.Equal("main", (await DbTarget.ResolveAsync(ctx, Args(new { database = "main" }), default)).Id);
    }

    [Fact]
    public async Task Rejects_ad_hoc_connection_when_disabled()
    {
        var ex = await Assert.ThrowsAsync<ToolException>(() => DbTarget.ResolveAsync(Context(allow: false),
            Args(new { type = "mysql", connection = "Server=10.0.0.5" }), default));
        Assert.Contains("allowAgentDbConnect", ex.Message);
    }

    [Theory]
    [InlineData("mysql", "Server=8.8.8.8;Database=d")]
    [InlineData("mysql", "Server=10.0.0.5,8.8.8.8;Database=d")] // 多主机里有一个公网地址
    [InlineData("postgresql", "Host=8.8.8.8:5432;Database=d")]
    [InlineData("postgresql", "Host=[2001:4860:4860::8888];Database=d")]
    [InlineData("sqlserver", "Data Source=tcp:8.8.8.8,1433;Initial Catalog=d")]
    [InlineData("sqlserver", @"Data Source=8.8.8.8\SQLEXPRESS;Initial Catalog=d")]
    [InlineData("sqlserver", @"Data Source=np:\\8.8.8.8\pipe\sql\query")]
    [InlineData("dm", "Server=8.8.8.8;Port=5236")]
    [InlineData("mysql", "jdbc:mysql://8.8.8.8:3306/d")]
    [InlineData("mysql", "Server=no-such-host.invalid;Database=d")] // 解析不到的主机名
    public async Task Rejects_public_or_unresolvable_targets(string type, string connection)
    {
        await Assert.ThrowsAsync<ToolException>(() =>
            DbTarget.ResolveAsync(Context(), Args(new { type, connection, user = "u", password = "p" }), default));
    }

    [Theory]
    [InlineData("sqlserver", "Data Source=(local);Initial Catalog=d;Integrated Security=True")]
    [InlineData("sqlserver", @"Data Source=.\SQLEXPRESS;Initial Catalog=d;Integrated Security=True")]
    [InlineData("sqlserver", "Data Source=lpc:(local);Integrated Security=True")]
    [InlineData("sqlserver", "Data Source=tcp:192.168.1.10,1433;User ID=u;Password=p")]
    [InlineData("mysql", "Server=localhost;Database=d")]
    [InlineData("mysql", "Server=db-server.factory;Database=d")] // 台账里的主机名
    [InlineData("postgresql", "Host=/var/run/postgresql;Database=d")] // Unix socket
    [InlineData("postgresql", "Host=172.16.0.8:5433;Database=d")]
    [InlineData("dm", "Server=192.168.3.3;Port=5236;User Id=SYSDBA;PWD=x")]
    public async Task Allows_local_inventory_and_internal_targets(string type, string connection)
    {
        await DbTarget.ResolveAsync(Context(), Args(new { type, connection }), default);
    }

    [Theory]
    [InlineData("sqlserver", @"Data Source=(local);AttachDbFilename=C:\x.mdf;Integrated Security=True")]
    [InlineData("sqlserver", "Data Source=(local);User Instance=true")]
    [InlineData("mysql", "Server=10.0.0.5;AllowLoadLocalInfile=true")]
    [InlineData("mysql", "Server=10.0.0.5;Allow Load Local Infile=true")]
    [InlineData("postgresql", "Host=10.0.0.5;Passfile=/etc/passwd")]
    public async Task Rejects_dangerous_connection_options(string type, string connection)
    {
        await Assert.ThrowsAsync<ToolException>(() => DbTarget.ResolveAsync(Context(), Args(new { type, connection }), default));
    }

    [Theory]
    [InlineData("kingbase")]
    [InlineData("oracle")]
    [InlineData(null)]
    public async Task Rejects_unsupported_or_missing_type(string? type)
    {
        await Assert.ThrowsAsync<ToolException>(() =>
            DbTarget.ResolveAsync(Context(), Args(new { type, connection = "Server=10.0.0.5" }), default));
    }

    [Fact]
    public async Task Reference_is_resolved_then_target_checked()
    {
        string file = Path.Combine(_config, "appsettings.json");
        DatabaseOptions db = await DbTarget.ResolveAsync(Context(),
            Args(new { type = "mysql", connection = $"{{from:{file}#ConnectionStrings:Internal}}" }), default);
        Assert.Contains("10.0.0.5", db.ConnectionString);

        // 引用里的地址是公网时同样拒绝，报错里不能带出密码。
        var ex = await Assert.ThrowsAsync<ToolException>(() => DbTarget.ResolveAsync(Context(),
            Args(new { type = "mysql", connection = $"{{from:{file}#ConnectionStrings:Public}}" }), default));
        Assert.DoesNotContain("topsecret", ex.Message);
    }

    [Fact]
    public async Task Reference_file_must_be_inside_allowed_read_dirs()
    {
        string outside = _tmp.File(Path.Combine("secret", "appsettings.json"), """{"ConnectionStrings":{"Default":"Server=10.0.0.5"}}""");
        var ex = await Assert.ThrowsAsync<ToolException>(() => DbTarget.ResolveAsync(Context(),
            Args(new { type = "mysql", connection = $"{{from:{outside}#ConnectionStrings:Default}}" }), default));
        Assert.Contains("不在允许读取的目录内", ex.Message);
    }

    [Fact]
    public async Task Reference_cannot_traverse_out_of_allowed_dirs()
    {
        _tmp.File(Path.Combine("secret", "appsettings.json"), """{"ConnectionStrings":{"Default":"Server=10.0.0.5"}}""");
        string traversal = Path.Combine(_config, "..", "secret", "appsettings.json");
        await Assert.ThrowsAsync<ToolException>(() => DbTarget.ResolveAsync(Context(),
            Args(new { type = "mysql", connection = $"{{from:{traversal}#ConnectionStrings:Default}}" }), default));
    }

    [Fact]
    public async Task Ad_hoc_connection_inherits_all_denied_tables()
    {
        ExecutorContext ctx = Context(true,
            new DatabaseOptions { Id = "a", Type = "mysql", ConnectionString = "Server=10.0.0.5", DeniedTables = { "sys_user" } },
            new DatabaseOptions { Id = "b", Type = "mysql", ConnectionString = "Server=10.0.0.6", DeniedTables = { "license" } });
        DatabaseOptions db = await DbTarget.ResolveAsync(ctx, Args(new { type = "mysql", connection = "Server=10.0.0.5" }), default);

        Assert.Contains("sys_user", db.DeniedTables);
        Assert.Contains("license", db.DeniedTables);
        Assert.Throws<ToolException>(() => SqlGuard.Check("SELECT * FROM sys_user", db.DeniedTables));
    }

    [Fact]
    public async Task Db_query_rejects_public_target_before_connecting()
    {
        var tool = new DbQueryTool(Context());
        await Assert.ThrowsAsync<ToolException>(() => tool.ExecuteAsync(
            Args(new { type = "mysql", connection = "Server=8.8.8.8;Database=d", sql = "SELECT 1" }), default));
    }

    [Fact]
    public async Task Db_query_requires_database_or_connection()
    {
        var tool = new DbQueryTool(Context());
        await Assert.ThrowsAsync<ToolException>(() => tool.ExecuteAsync(Args(new { sql = "SELECT 1" }), default));
    }

    [Fact]
    public async Task Db_list_explains_ad_hoc_connection()
    {
        string output = await new DbListTool(Context()).ExecuteAsync(new JsonObject(), default);
        Assert.Contains("{from:", output);
        Assert.Contains("connection", output);

        string disabled = await new DbListTool(Context(allow: false)).ExecuteAsync(new JsonObject(), default);
        Assert.Contains("不允许", disabled);
    }
}
