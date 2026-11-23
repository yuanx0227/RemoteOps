using System.Text;
using System.Text.Json.Nodes;
using RemoteOps.Executor.Tools;
using RemoteOps.Protocol;

namespace RemoteOps.Executor;

/// <summary>
/// RemoteOps.Executor --check：不连云端，把几个关键工具在本机跑一遍，确认配置、数据库驱动、中文编码都正常。
/// 现场部署后先跑它，比连上云端再让 agent 报错好排查；也用来验证发布出来的单文件程序能不能用。
/// </summary>
public static class SelfCheck
{
    public static async Task<int> RunAsync(ExecutorOptions options, ExecutorContext ctx, ToolRegistry registry)
    {
        int failures = 0;
        Console.WriteLine($"RemoteOps 执行器 {ExecutorClient.Version} 自检（不连接云端）");
        Console.WriteLine($"站点：{options.SiteId}，云端：{options.CloudUrl}");
        Console.WriteLine($"工具：{string.Join("、", registry.Definitions.Select(d => d.Name))}");
        Console.WriteLine();

        failures += await Step("中文编码（GBK）", () => Task.FromResult(Encoding.GetEncoding("gbk").GetString(new byte[] { 0xD6, 0xD0, 0xCE, 0xC4 })));
        failures += await Step("系统概况", () => Call(registry, "system_overview", new JsonObject()));
        failures += await Step("可读的位置", () => Call(registry, "list_files", new JsonObject()));
        failures += await Step("业务库", () => Call(registry, "db_list", new JsonObject()));

        // 对每个配置或发现的库试连一次（只执行 SELECT 1），确认驱动能加载、账号能登录。
        DatabaseCatalog.Snapshot snapshot = await ctx.Databases.GetAsync(CancellationToken.None);
        foreach (DatabaseOptions db in snapshot.Databases)
        {
            string sql = db.Type.Equals("dm", StringComparison.OrdinalIgnoreCase) ? "SELECT 1 FROM DUAL" : "SELECT 1";
            failures += await Step($"连接业务库 {db.Id}", () => Call(registry, "db_query", new JsonObject { ["database"] = db.Id, ["sql"] = sql }));
        }

        failures += await CheckChangesAsync(options, ctx, registry);

        Console.WriteLine(failures == 0 ? "自检通过。" : $"自检发现 {failures} 个问题，见上面的 [失败]。");
        return failures == 0 ? 0 : 2;
    }

    /// <summary>变更配置：公钥、可重启的服务是否存在、前置条件的 SQL 能不能执行（只执行配置好的 SELECT，不重启任何服务）。</summary>
    private static async Task<int> CheckChangesAsync(ExecutorOptions options, ExecutorContext ctx, ToolRegistry registry)
    {
        ChangeOptions changes = options.Changes;
        if (string.IsNullOrWhiteSpace(changes.ApprovalPublicKey) && changes.RestartableServices.Count == 0)
        {
            Console.WriteLine("[跳过] 变更：没有配置 changes，执行器只做只读操作");
            Console.WriteLine();
            return 0;
        }

        int failures = await Step("变更：审批公钥", () => registry.ApprovalKeyFingerprint is { } fp
            ? Task.FromResult($"公钥指纹 {fp}，应和 Web 端「站点管理」里显示的一致")
            : throw new InvalidOperationException("配置了可重启的服务，但没有配置 changes.approvalPublicKey，变更功能不会启用"));

        foreach (RestartableService s in changes.RestartableServices)
        {
            failures += await Step($"变更：服务 {s.Name}", async () =>
            {
                // 服务名写错是最常见的配置错误。Windows 上服务不存在时退出码非 0；systemctl status 的退出码 4 表示没有这个单元（3 只是没在运行）。
                string status = await Call(registry, "service_status", new JsonObject { ["name"] = s.Name });
                bool missing = OperatingSystem.IsWindows() ? status.Contains("[退出码 ") : status.Contains("[退出码 4]");
                return missing ? throw new InvalidOperationException("找不到这个服务，请检查服务名：\n" + status) : status;
            });
            foreach (ChangeGuard g in s.Guards)
            {
                failures += await Step($"变更：服务 {s.Name} 的前置条件「{g.Description}」", async () =>
                {
                    string result = await Call(registry, "db_query", new JsonObject { ["database"] = g.Database, ["sql"] = g.Sql, ["max_rows"] = 5 });
                    return "查询可以执行（查到行时会拒绝重启）。当前结果：\n" + result;
                });
            }
        }

        return failures;
    }

    private static async Task<string> Call(ToolRegistry registry, string tool, JsonObject args)
    {
        Envelope result = await registry.ExecuteAsync(
            new Envelope { Type = MessageTypes.ToolCall, CallId = "self-check", Tool = tool, Args = args }, CancellationToken.None);
        return result.Status == ToolStatus.Ok ? result.Output ?? "" : throw new InvalidOperationException(result.Output);
    }

    private static async Task<int> Step(string name, Func<Task<string>> run)
    {
        try
        {
            string output = (await run()).Trim();
            Console.WriteLine($"[通过] {name}");
            foreach (string line in output.Split('\n').Take(12))
            {
                Console.WriteLine("       " + line.TrimEnd('\r'));
            }

            Console.WriteLine();
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[失败] {name}：{ex.Message}");
            Console.WriteLine();
            return 1;
        }
    }
}
