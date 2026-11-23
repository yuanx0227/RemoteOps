using RemoteOps.Executor;
using RemoteOps.Executor.Tools;

namespace RemoteOps.Executor.Tests;

/// <summary>read_file / list_files 的读取范围：默认整台机器，敏感路径黑名单始终拒绝；配置了 allowedReadDirs 时只能读这些目录。链接不能用来绕过。</summary>
public sealed class PathGuardTests : IDisposable
{
    private readonly TempDir _tmp = new();
    private readonly string _logs;
    private readonly string _secret;

    public PathGuardTests()
    {
        _logs = _tmp.Dir("logs");
        _tmp.File(Path.Combine("logs", "app.log"), "line1\nline2\nERROR boom\n");
        _tmp.File(Path.Combine("logs", "sub", "worker.log"), "ok\n");
        _secret = _tmp.File(Path.Combine("secret", "password.txt"), "password=hunter2\n");
    }

    public void Dispose() => _tmp.Dispose();

    private PathGuard Guard() => new(new[] { _logs });

    [Fact]
    public void Allows_files_inside_root()
    {
        string file = Path.Combine(_logs, "app.log");
        Assert.Equal(file, Guard().Check(file));
        Assert.Equal(Path.Combine(_logs, "sub", "worker.log"), Guard().Check(Path.Combine(_logs, "sub", "worker.log")));
        Assert.Equal(_logs, Guard().Check(_logs));
    }

    [Fact]
    public void Allows_root_with_trailing_separator()
    {
        var guard = new PathGuard(new[] { _logs + Path.DirectorySeparatorChar });
        Assert.Equal(Path.Combine(_logs, "app.log"), guard.Check(Path.Combine(_logs, "app.log")));
    }

    [Fact]
    public void Rejects_parent_traversal()
    {
        Assert.Throws<ToolException>(() => Guard().Check(Path.Combine(_logs, "..", "secret", "password.txt")));
        Assert.Throws<ToolException>(() => Guard().Check(Path.Combine(_logs, "sub", "..", "..", "secret", "password.txt")));
        Assert.Throws<ToolException>(() => Guard().Check(_logs + Path.DirectorySeparatorChar + ".."));
    }

    [Fact]
    public void Rejects_sibling_directory_sharing_the_prefix()
    {
        string sibling = _tmp.File(Path.Combine("logs2", "x.log"));
        Assert.Throws<ToolException>(() => Guard().Check(sibling));
        Assert.Throws<ToolException>(() => Guard().Check(_logs + ".bak"));
    }

    [Fact]
    public void Rejects_paths_outside_and_relative_paths()
    {
        Assert.Throws<ToolException>(() => Guard().Check(_secret));
        Assert.Throws<ToolException>(() => Guard().Check("app.log")); // 相对路径按执行器的工作目录解析
        Assert.Throws<ToolException>(() => Guard().Check(Path.GetTempPath()));
    }

    [Fact]
    public void Without_allowed_roots_the_whole_machine_is_readable()
    {
        var guard = new PathGuard(new[] { "", "  " });
        Assert.Empty(guard.Roots);
        Assert.Equal(_secret, guard.Check(_secret));
        Assert.Equal(Path.Combine(_logs, "app.log"), guard.Check(Path.Combine(_logs, "app.log")));
    }

    // ---------- 敏感路径黑名单（不配置 allowedReadDirs 时同样生效） ----------

    [Theory]
    [InlineData("id_rsa")]
    [InlineData("id_rsa.pub")]
    [InlineData("id_ed25519")]
    [InlineData("server.key")]
    [InlineData("server.KEY")]
    [InlineData("cert.pem")]
    [InlineData("site.pfx")]
    [InlineData("client.p12")]
    [InlineData("keystore.jks")]
    [InlineData("putty.ppk")]
    [InlineData(".pgpass")]
    [InlineData(".git-credentials")]
    [InlineData("shadow")]
    public void Rejects_key_and_credential_files_anywhere(string name)
    {
        string file = _tmp.File(Path.Combine("anywhere", "deep", name));
        Assert.Throws<ToolException>(() => new PathGuard(Array.Empty<string>()).Check(file));
    }

    [Theory]
    [InlineData(".ssh", "config")]
    [InlineData(".ssh", "known_hosts")]
    [InlineData(".gnupg", "pubring.kbx")]
    [InlineData(".aws", "credentials")]
    [InlineData("AppData/Roaming/Microsoft/Credentials", "ABC123")]
    [InlineData("AppData/Roaming/Microsoft/Protect", "S-1-5-21")]
    [InlineData("AppData/Local/Google/Chrome/User Data/Default", "Login Data")]
    [InlineData("appdata/local/microsoft/edge/user data/Default", "Cookies")]
    public void Rejects_sensitive_directories_anywhere(string dir, string file)
    {
        string path = _tmp.File(Path.Combine(new[] { "Users", "bob" }.Concat(dir.Split('/')).Append(file).ToArray()));
        var guard = new PathGuard(Array.Empty<string>());
        Assert.Throws<ToolException>(() => guard.Check(path));
        Assert.Throws<ToolException>(() => guard.Check(Path.GetDirectoryName(path)!));
    }

    [Fact]
    public void Ordinary_files_with_similar_names_are_allowed()
    {
        var guard = new PathGuard(Array.Empty<string>());
        Assert.Equal(_tmp.File("keys.log"), guard.Check(_tmp.File("keys.log")));
        Assert.Equal(_tmp.File(Path.Combine("ssh-logs", "a.log")), guard.Check(_tmp.File(Path.Combine("ssh-logs", "a.log"))));
        Assert.Equal(_tmp.File("appsettings.json"), guard.Check(_tmp.File("appsettings.json")));
    }

    [Fact]
    public void Blacklist_applies_inside_allowed_roots_too()
    {
        string key = _tmp.File(Path.Combine("logs", "backup", "id_rsa"));
        Assert.Throws<ToolException>(() => Guard().Check(key));
    }

    [Fact]
    public void Site_can_add_denied_dirs()
    {
        var guard = new PathGuard(Array.Empty<string>(), new[] { Path.GetDirectoryName(_secret)! });
        Assert.Throws<ToolException>(() => guard.Check(_secret));
        Assert.Equal(Path.Combine(_logs, "app.log"), guard.Check(Path.Combine(_logs, "app.log")));
    }

    [SkippableFact]
    public void Windows_rejects_registry_hives_and_machine_keys()
    {
        Skip.IfNot(OperatingSystem.IsWindows());
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var guard = new PathGuard(Array.Empty<string>());
        Assert.Throws<ToolException>(() => guard.Check(Path.Combine(windows, "System32", "config", "SAM")));
        Assert.Throws<ToolException>(() => guard.Check(Path.Combine(windows, "system32", "CONFIG", "SECURITY")));
        Assert.Throws<ToolException>(() => guard.Check(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Microsoft", "Crypto", "RSA")));
        Assert.Equal(Path.Combine(windows, "Logs", "CBS", "CBS.log"), guard.Check(Path.Combine(windows, "Logs", "CBS", "CBS.log")));
    }

    [SkippableFact]
    public void Linux_rejects_shadow_and_process_environment()
    {
        Skip.If(OperatingSystem.IsWindows());
        var guard = new PathGuard(Array.Empty<string>());
        Assert.Throws<ToolException>(() => guard.Check("/etc/shadow"));
        Assert.Throws<ToolException>(() => guard.Check("/etc/gshadow"));
        Assert.Throws<ToolException>(() => guard.Check("/root/.ssh/authorized_keys"));
        Assert.Throws<ToolException>(() => guard.Check("/home/ops/.ssh/id_rsa"));
        Assert.Throws<ToolException>(() => guard.Check("/proc/1/environ"));
        Assert.Throws<ToolException>(() => guard.Check("/proc/self/environ"));
        Assert.Equal("/var/log/syslog", guard.Check("/var/log/syslog"));
    }

    [Fact]
    public void Rejects_directory_link_pointing_into_blacklisted_dir()
    {
        // logs/keys -> Users/bob/.ssh：原路径看起来无害，真实路径在黑名单里。
        string sshDir = Path.GetDirectoryName(_tmp.File(Path.Combine("Users", "bob", ".ssh", "config")))!;
        string link = Path.Combine(_logs, "keys");
        Links.CreateDirectoryLink(link, sshDir);

        Assert.Throws<ToolException>(() => new PathGuard(Array.Empty<string>()).Check(Path.Combine(link, "config")));
    }

    [SkippableFact]
    public void Rejects_file_link_pointing_to_private_key()
    {
        string key = _tmp.File(Path.Combine("certs", "server.key"));
        string link = Path.Combine(_logs, "innocent.log");
        Links.CreateFileLinkOrSkip(link, key);

        Assert.Throws<ToolException>(() => new PathGuard(Array.Empty<string>()).Check(link));
    }

    [Fact]
    public void Executor_config_file_is_never_readable()
    {
        string config = _tmp.File("executor.json", """{ "siteId": "s", "token": "secret-token" }""");
        ExecutorOptions options = ExecutorOptions.Load(config);
        var ctx = new ExecutorContext(options, new Inventory());

        Assert.Throws<ToolException>(() => ctx.ReadDirs.Check(config));
    }

    [SkippableFact]
    public void Windows_rejects_device_and_extended_paths()
    {
        Skip.IfNot(OperatingSystem.IsWindows());
        Assert.Throws<ToolException>(() => Guard().Check(@"\\?\" + Path.Combine(_logs, "..", "secret", "password.txt")));
        Assert.Throws<ToolException>(() => Guard().Check(@"\\.\" + Path.Combine(_logs, "app.log")));
        Assert.Throws<ToolException>(() => Guard().Check(@"\\127.0.0.1\c$\Windows\win.ini"));
    }

    [SkippableFact]
    public void Windows_compares_case_insensitively()
    {
        Skip.IfNot(OperatingSystem.IsWindows());
        string upper = Path.Combine(_logs.ToUpperInvariant(), "app.log");
        Assert.Equal(Path.GetFullPath(upper), Guard().Check(upper));
    }

    [Fact]
    public void Rejects_directory_link_below_root()
    {
        string link = Path.Combine(_logs, "escape");
        Links.CreateDirectoryLink(link, Path.GetDirectoryName(_secret)!);

        Assert.Throws<ToolException>(() => Guard().Check(Path.Combine(link, "password.txt")));
        Assert.Throws<ToolException>(() => Guard().Check(link));
    }

    [Fact]
    public void Rejects_nested_directory_link_below_root()
    {
        string link = Path.Combine(_logs, "sub", "deeper");
        Links.CreateDirectoryLink(link, _tmp.Path);

        Assert.Throws<ToolException>(() => Guard().Check(Path.Combine(link, "secret", "password.txt")));
    }

    [SkippableFact]
    public void Rejects_file_symlink_below_root()
    {
        string link = Path.Combine(_logs, "password.log");
        Links.CreateFileLinkOrSkip(link, _secret);

        Assert.Throws<ToolException>(() => Guard().Check(link));
    }

    [Fact]
    public void Allows_root_that_is_itself_a_link()
    {
        // 允许目录本身是本地配置，可以是链接（例如 /var/log/app -> /data/log/app）。
        string link = Path.Combine(_tmp.Path, "logs-link");
        Links.CreateDirectoryLink(link, _logs);
        var guard = new PathGuard(new[] { link });

        Assert.Equal(Path.Combine(link, "app.log"), guard.Check(Path.Combine(link, "app.log")));
    }

    // ---------- 经由工具调用 ----------

    [Fact]
    public async Task Read_file_tool_rejects_path_outside_root()
    {
        var tool = new ReadFileTool(Ctx.Create(new[] { _logs }));
        var ex = await Assert.ThrowsAsync<ToolException>(() =>
            tool.ExecuteAsync(Ctx.Args(new { path = Path.Combine(_logs, "..", "secret", "password.txt") }), default));
        Assert.Contains("不在允许读取的目录内", ex.Message);
    }

    [Fact]
    public async Task Read_file_tool_reads_inside_root()
    {
        var tool = new ReadFileTool(Ctx.Create(new[] { _logs }));
        string output = await tool.ExecuteAsync(Ctx.Args(new { path = Path.Combine(_logs, "app.log"), keyword = "error" }), default);
        Assert.Contains("ERROR boom", output);
    }

    [Fact]
    public async Task List_files_does_not_follow_links_out_of_root()
    {
        Links.CreateDirectoryLink(Path.Combine(_logs, "escape"), Path.GetDirectoryName(_secret)!);
        var tool = new ListFilesTool(Ctx.Create(new[] { _logs }));

        string output = await tool.ExecuteAsync(Ctx.Args(new { dir = _logs }), default);

        Assert.Contains("app.log", output);
        Assert.DoesNotContain("password.txt", output);
    }

    [Fact]
    public async Task List_files_hides_blacklisted_files_and_dirs()
    {
        _tmp.File(Path.Combine("logs", "id_rsa"));
        _tmp.File(Path.Combine("logs", ".ssh", "config"));
        var tool = new ListFilesTool(Ctx.Create());

        string output = await tool.ExecuteAsync(Ctx.Args(new { dir = _logs }), default);

        Assert.Contains("app.log", output);
        Assert.Contains("sub", output);
        Assert.DoesNotContain("id_rsa", output);
        Assert.DoesNotContain(".ssh", output);
    }

    [Fact]
    public async Task List_files_without_dir_shows_disks_when_unrestricted()
    {
        string output = await new ListFilesTool(Ctx.Create()).ExecuteAsync(new System.Text.Json.Nodes.JsonObject(), default);
        Assert.Contains("磁盘", output);

        string restricted = await new ListFilesTool(Ctx.Create(new[] { _logs })).ExecuteAsync(new System.Text.Json.Nodes.JsonObject(), default);
        Assert.Contains(_logs, restricted);
    }

    [Fact]
    public async Task List_files_rejects_dir_outside_root()
    {
        var tool = new ListFilesTool(Ctx.Create(new[] { _logs }));
        await Assert.ThrowsAsync<ToolException>(() => tool.ExecuteAsync(Ctx.Args(new { dir = _tmp.Path }), default));
    }
}
