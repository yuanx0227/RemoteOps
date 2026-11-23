using System.Text;
using RemoteOps.Executor;
using RemoteOps.Executor.Tools;

// 让 GBK 等中文编码可用（读取中文 Windows 上老程序写的日志）。
Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
try
{
    Console.OutputEncoding = Encoding.UTF8;
}
catch
{
    // 以服务方式运行时没有控制台，忽略。
}

string configPath = args.Length > 0 ? args[0] : Path.Combine(AppContext.BaseDirectory, "executor.json");

ExecutorOptions options;
try
{
    options = ExecutorOptions.Load(configPath);
}
catch (Exception ex)
{
    Log.Warn($"加载配置失败（{configPath}）：{ex.Message}");
    return 1;
}

Inventory inventory = Inventory.Load(options.Resolve(options.InventoryFile));
var context = new ExecutorContext(options, inventory);
ToolRegistry registry = ToolFactory.Create(context);

using var shutdown = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    shutdown.Cancel();
};

Log.Info($"RemoteOps 执行器 {ExecutorClient.Version} 启动：站点 {options.SiteId}，台账设备 {inventory.Devices.Count} 台，" +
         $"读文件范围：{(context.ReadDirs.Roots.Count == 0 ? "整台机器（敏感路径除外）" : context.ReadDirs.Roots.Count + " 个目录")}，业务库 {options.Databases.Count} 个");

await new ExecutorClient(options, registry).RunAsync(shutdown.Token);
return 0;
