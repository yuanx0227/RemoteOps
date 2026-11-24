using RemoteOps.Executor;
using RemoteOps.Executor.Tools;

namespace RemoteOps.Executor.Tests;

/// <summary>执行器接入（docs/adr/0014）：令牌可以留空，接入得到的令牌存在 identity.json，agent 读不到它。</summary>
public sealed class IdentityTests : IDisposable
{
    private readonly TempDir _tmp = new();

    public void Dispose() => _tmp.Dispose();

    private string Config(string siteId = "", string token = "") =>
        _tmp.File("executor.json", $$"""{ "siteId": "{{siteId}}", "token": "{{token}}", "cloudUrl": "ws://127.0.0.1:5080/ws/executor" }""");

    [Fact]
    public void Empty_token_loads_as_not_enrolled()
    {
        ExecutorOptions options = ExecutorOptions.Load(Config());
        Assert.Equal("", options.Token);
        Assert.False(options.TokenFromIdentity);
        Assert.Equal(Path.Combine(_tmp.Path, "identity.json"), options.IdentityFile);
    }

    [Fact]
    public void Saved_identity_is_used_on_next_start()
    {
        string config = Config();
        ExecutorOptions.Load(config).SaveIdentity("site-b", "abc123");

        ExecutorOptions reloaded = ExecutorOptions.Load(config);
        Assert.Equal("abc123", reloaded.Token);
        Assert.Equal("site-b", reloaded.SiteId);
        Assert.True(reloaded.TokenFromIdentity);
    }

    [Fact]
    public void Token_in_executor_json_wins_over_identity()
    {
        ExecutorOptions.Load(Config()).SaveIdentity("site-b", "from-identity");

        ExecutorOptions options = ExecutorOptions.Load(Config("site-a", "from-config"));
        Assert.Equal("from-config", options.Token);
        Assert.False(options.TokenFromIdentity);
    }

    [Fact]
    public void Clear_identity_goes_back_to_not_enrolled()
    {
        string config = Config();
        ExecutorOptions options = ExecutorOptions.Load(config);
        options.SaveIdentity("site-b", "abc123");
        options.ClearIdentity();

        Assert.Equal("", options.Token);
        Assert.False(File.Exists(options.IdentityFile));
        Assert.Equal("", ExecutorOptions.Load(config).Token);
    }

    [Fact]
    public void Corrupt_identity_is_treated_as_not_enrolled()
    {
        string config = Config();
        _tmp.File("identity.json", "{ not json");
        Assert.Equal("", ExecutorOptions.Load(config).Token);
    }

    [Fact]
    public void Agent_cannot_read_identity_or_config()
    {
        ExecutorOptions options = ExecutorOptions.Load(Config());
        options.SaveIdentity("site-b", "abc123");
        var ctx = new ExecutorContext(options, new Inventory());

        Assert.Throws<ToolException>(() => ctx.ReadDirs.Check(options.IdentityFile!));
        Assert.Throws<ToolException>(() => ctx.ReadDirs.Check(options.ConfigFile!));
        Assert.True(ctx.ReadDirs.IsAllowed(_tmp.File("app.log")));
    }
}
