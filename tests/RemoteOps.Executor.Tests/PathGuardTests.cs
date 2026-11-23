using RemoteOps.Executor;
using RemoteOps.Executor.Tools;

namespace RemoteOps.Executor.Tests;

/// <summary>read_file / list_files 只能访问 allowedReadDirs 之内，且不能顺着符号链接或 junction 出去。</summary>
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
    public void Rejects_everything_when_no_root_configured()
    {
        var guard = new PathGuard(new[] { "", "  " });
        Assert.Empty(guard.Roots);
        Assert.Throws<ToolException>(() => guard.Check(Path.Combine(_logs, "app.log")));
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
    public async Task List_files_rejects_dir_outside_root()
    {
        var tool = new ListFilesTool(Ctx.Create(new[] { _logs }));
        await Assert.ThrowsAsync<ToolException>(() => tool.ExecuteAsync(Ctx.Args(new { dir = _tmp.Path }), default));
    }
}
