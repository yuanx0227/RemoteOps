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
        Console.WriteLine($"站点：{(options.Token.Length == 0 ? "未接入（正常运行后在 Web 端「站点管理」里接入）" : options.SiteId)}，云端：{options.CloudUrl}");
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

        if (!options.AllowChanges)
        {
            Console.WriteLine("[说明] 变更：已关闭（allowChanges: false），执行器只做只读操作");
            Console.WriteLine();
        }
        else
        {
            // 启停服务要管理员 / root 权限，没有的话运维确认了也会执行失败。
            failures += await Step("变更：运行权限", () => Environment.IsPrivilegedProcess
                ? Task.FromResult("以管理员 / root 身份运行，可以启动、停止、重启服务（每次都要运维在 Web 端确认）")
                : throw new InvalidOperationException(
                    "当前不是以" + (OperatingSystem.IsWindows() ? "管理员身份" : " root ") + "运行，启停服务会因为权限不足失败。" +
                    "请提权运行执行器；不需要变更就在 executor.json 里设 allowChanges: false"));
            Console.WriteLine(options.AllowShell
                ? "[说明] 任意命令：允许（run_command，每次都要运维在 Web 端确认完整命令；只想放开启停服务就设 allowShell: false）"
                : "[说明] 任意命令：已关闭（allowShell: false），变更只能启动、停止、重启服务");
            Console.WriteLine();
        }

        Console.WriteLine(failures == 0 ? "自检通过。" : $"自检发现 {failures} 个问题，见上面的 [失败]。");
        return failures == 0 ? 0 : 2;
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
