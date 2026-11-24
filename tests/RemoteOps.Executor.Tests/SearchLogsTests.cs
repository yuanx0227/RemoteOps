using System.IO.Compression;
using System.Text;
using RemoteOps.Executor.Tools;

namespace RemoteOps.Executor.Tests;

/// <summary>search_logs（docs/adr/0018）：跨文件搜日志，含 .gz；读取范围和 read_file 一样。</summary>
public sealed class SearchLogsTests : IDisposable
{
    private readonly TempDir _tmp = new();
    private readonly string _logs;

    public SearchLogsTests()
    {
        _logs = _tmp.Dir("logs");
        _tmp.File(Path.Combine("logs", "collector.log"), "start\nE1023 gateway timeout\nok\nE1023 gateway timeout again\nend\n");
        _tmp.File(Path.Combine("logs", "2026-11", "worker.log"), "worker ok\nworker e1023 retry\n");
        _tmp.File(Path.Combine("logs", "other.txt"), "nothing here\n");
        using (FileStream fs = File.Create(Path.Combine(_logs, "collector.2026-11-20.log.gz")))
        using (var gz = new GZipStream(fs, CompressionLevel.Fastest))
        {
            gz.Write(Encoding.UTF8.GetBytes("old line\nE1023 from archive\n"));
        }
    }

    public void Dispose() => _tmp.Dispose();

    private Task<string> Search(object args, IEnumerable<string>? readDirs = null) =>
        new SearchLogsTool(Ctx.Create(readDirs)).ExecuteAsync(Ctx.Args(args), default);

    [Fact]
    public async Task Finds_matches_across_files_subdirs_and_gz()
    {
        string output = await Search(new { dir = _logs, keyword = "e1023" });

        Assert.Contains("3 个文件有命中，共 4 行", output);
        Assert.Contains("E1023 gateway timeout again", output);
        Assert.Contains("worker e1023 retry", output);
        Assert.Contains("E1023 from archive", output);
        Assert.DoesNotContain("nothing here", output);
    }

    [Fact]
    public async Task Filters_by_file_pattern_and_shows_context()
    {
        string output = await Search(new { dir = _logs, keyword = "again", file_pattern = "collector*.log", context = 1 });

        Assert.Contains("1 个文件有命中", output);
        Assert.Contains("      4: E1023 gateway timeout again", output);
        Assert.Contains("      3- ok", output);
        Assert.Contains("      5- end", output);
    }

    [Fact]
    public async Task Keeps_only_the_latest_matches()
    {
        string output = await Search(new { dir = _logs, keyword = "E1023", file_pattern = "collector.log", max_matches = 1 });

        Assert.Contains("共 2 行，显示最后 1 行", output);
        Assert.Contains("E1023 gateway timeout again", output);
        Assert.DoesNotContain("      2: E1023 gateway timeout", output);
    }

    [Fact]
    public async Task Supports_regex_and_rejects_invalid_regex()
    {
        string output = await Search(new { dir = _logs, keyword = @"E10\d\d gateway", regex = true });
        Assert.Contains("共 2 行", output);

        await Assert.ThrowsAsync<ToolException>(() => Search(new { dir = _logs, keyword = "(", regex = true }));
    }

    [Fact]
    public async Task Skips_old_files()
    {
        File.SetLastWriteTime(Path.Combine(_logs, "collector.log"), DateTime.Now.AddDays(-10));

        string output = await Search(new { dir = _logs, keyword = "again", modified_within_hours = 24 });

        Assert.Contains("没有找到命中的行", output);
    }

    [Fact]
    public async Task Respects_read_range_and_blacklist()
    {
        string secretDir = _tmp.Dir("secret");
        _tmp.File(Path.Combine("logs", "id_rsa"), "E1023 in a private key\n");

        await Assert.ThrowsAsync<ToolException>(() => Search(new { dir = secretDir, keyword = "x" }, new[] { _logs }));
        // 黑名单里的文件（私钥）不搜。
        string output = await Search(new { dir = _logs, keyword = "in a private key" });
        Assert.Contains("没有找到命中的行", output);
    }

    [Fact]
    public async Task Skips_binary_files()
    {
        _tmp.File(Path.Combine("logs", "blob.log"), "E1023\0\0\0binary");

        string output = await Search(new { dir = _logs, keyword = "E1023" });

        Assert.Contains("跳过 1 个二进制或读不了的文件：blob.log", output);
    }
}
