using RemoteOps.Executor;

namespace RemoteOps.Executor.Tests;

/// <summary>现场只拷 exe：缺 executor.json 时用编译进 exe 的模板自动生成。</summary>
public sealed class DefaultConfigTests : IDisposable
{
    private readonly TempDir _tmp = new();

    public void Dispose() => _tmp.Dispose();

    [Fact]
    public void Missing_config_is_generated_from_template()
    {
        string path = Path.Combine(_tmp.Path, "executor.json");

        ExecutorOptions options = ExecutorOptions.Load(path);

        Assert.True(File.Exists(path));
        string text = File.ReadAllText(path);
        Assert.Contains("// 这个文件就是执行器的「本地策略」", text); // 带注释的完整模板，现场能看懂怎么改
        Assert.Equal(ExecutorOptions.DefaultCloudUrl, options.CloudUrl);
        Assert.Equal("", options.Token);
        Assert.True(options.AllowChanges);
        Assert.Empty(options.Databases);
        Assert.Equal(path, options.ConfigFile);
    }

    [Fact]
    public void Generated_config_is_loaded_unchanged_next_time()
    {
        string path = Path.Combine(_tmp.Path, "executor.json");
        ExecutorOptions.Load(path);
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"allowShell\": true", "\"allowShell\": false"));

        ExecutorOptions reloaded = ExecutorOptions.Load(path);

        Assert.False(reloaded.AllowShell);
    }

    [Fact]
    public void Template_cloud_url_is_replaced_with_default()
    {
        string text = ExecutorOptions.DefaultConfigText();
        Assert.Contains($"\"cloudUrl\": \"{ExecutorOptions.DefaultCloudUrl}\"", text);
    }
}
