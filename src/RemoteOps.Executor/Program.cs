using System.Text;
using RemoteOps.Executor;
using RemoteOps.Executor.Tools;

// 让 GBK 等中文编码可用（读取中文 Windows 上老程序写的日志）。
Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
try
{
    // Windows 控制台用 UTF-16：.NET 这时直接调 WriteConsoleW，不受控制台代码页影响。
    // 设成 UTF-8 时，2012 R2 等老系统的控制台会把中文显示成乱码。
    // 输出被重定向到文件或管道时仍用 UTF-8。
    Console.OutputEncoding = OperatingSystem.IsWindows() && !Console.IsOutputRedirected
        ? Encoding.Unicode
        : Encoding.UTF8;
}
catch
{
    // 以服务方式运行时没有控制台，忽略。
}

// --check：不连云端，只检查配置、驱动和本机环境，现场部署后先跑一遍。
bool check = args.Contains("--check");
string[] rest = args.Where(a => a != "--check").ToArray();
string configPath = rest.Length > 0 ? rest[0] : Path.Combine(AppContext.BaseDirectory, "executor.json");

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

if (check)
{
    return await SelfCheck.RunAsync(options, context, registry);
}

using var shutdown = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    shutdown.Cancel();
};

Log.Info($"RemoteOps 执行器 {ExecutorClient.Version} 启动：站点 {(options.Token.Length == 0 ? "未接入" : options.SiteId)}，台账设备 {inventory.Devices.Count} 台，" +
         $"读文件范围：{(context.ReadDirs.Roots.Count == 0 ? "整台机器（敏感路径除外）" : context.ReadDirs.Roots.Count + " 个目录")}，业务库 {options.Databases.Count} 个");
if (options.AllowChanges && !Environment.IsPrivilegedProcess)
{
    Log.Warn("执行器不是以" + (OperatingSystem.IsWindows() ? "管理员身份" : " root ") + "运行：运维确认后的启动、停止、重启服务会因为权限不足失败。");
}

await new ExecutorClient(options, registry).RunAsync(shutdown.Token);
return 0;
