using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;

namespace RemoteOps.Executor.Tools;

public sealed class SystemOverviewTool(ExecutorContext ctx) : ToolBase(
    "system_overview",
    "查看服务器整体状况：操作系统、开机时长、CPU 负载、内存、磁盘使用率。排查任何问题时都适合先调用一次。",
    Schema.Object())
{
    private const string WindowsScript =
        @"$os = Get-CimInstance Win32_OperatingSystem; " +
        @"$cpu = (Get-CimInstance Win32_Processor | Measure-Object -Property LoadPercentage -Average).Average; " +
        @"'OS: ' + $os.Caption + ' ' + $os.Version; " +
        @"'LastBoot: ' + $os.LastBootUpTime; " +
        @"'CPU load %: ' + $cpu; " +
        @"'Memory MB total / free: ' + [math]::Round($os.TotalVisibleMemorySize / 1024) + ' / ' + [math]::Round($os.FreePhysicalMemory / 1024); " +
        @"Get-PSDrive -PSProvider FileSystem | Format-Table Name, @{n='UsedGB';e={[math]::Round($_.Used / 1GB, 1)}}, @{n='FreeGB';e={[math]::Round($_.Free / 1GB, 1)}}, Root -AutoSize | Out-String -Width 200";

    public override async Task<string> ExecuteAsync(JsonObject args, CancellationToken ct)
    {
        var sb = new StringBuilder();
        TimeSpan up = TimeSpan.FromMilliseconds(Environment.TickCount64);
        sb.AppendLine($"主机名：{Environment.MachineName}");
        sb.AppendLine($"系统：{RuntimeInformation.OSDescription}");
        sb.AppendLine($"CPU 核数：{Environment.ProcessorCount}");
        sb.AppendLine($"开机时长：{up.Days} 天 {up.Hours} 小时 {up.Minutes} 分");
        sb.AppendLine($"当前时间：{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");
        sb.AppendLine();

        if (OperatingSystem.IsWindows())
        {
            CommandResult r = await ctx.Runner.PowerShellAsync(WindowsScript, ct);
            sb.AppendLine(r.Combined());
        }
        else
        {
            var commands = new (string File, string[] Args)[]
            {
                ("uptime", Array.Empty<string>()),
                ("free", new[] { "-m" }),
                ("df", new[] { "-hT", "-x", "tmpfs", "-x", "devtmpfs", "-x", "overlay", "-x", "squashfs" }),
            };
            foreach ((string file, string[] arguments) in commands)
            {
                CommandResult r = await ctx.Runner.RunAsync(file, arguments, ct);
                sb.AppendLine($"$ {file} {string.Join(' ', arguments)}");
                sb.AppendLine(r.Combined());
            }
        }

        return sb.ToString();
    }
}

public sealed class ListServicesTool(ExecutorContext ctx) : ToolBase(
    "list_services",
    "列出服务器上的服务及运行状态。服务很多，建议总是用 keyword 按名称过滤。",
    Schema.Object(new Prop("keyword", "string", "服务名关键字（可选，不区分大小写）")))
{
    public override async Task<string> ExecuteAsync(JsonObject args, CancellationToken ct)
    {
        string? keyword = Args.Str(args, "keyword");
        CommandResult r = OperatingSystem.IsWindows()
            ? await ctx.Runner.PowerShellAsync(
                "Get-Service | Sort-Object Status, Name | Format-Table Status, StartType, Name, DisplayName -AutoSize | Out-String -Width 300", ct)
            : await ctx.Runner.RunAsync(
                "systemctl", new[] { "list-units", "--type=service", "--all", "--no-pager", "--no-legend", "--plain" }, ct);

        IEnumerable<string> lines = r.StdOut.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Trim().Length > 0);
        if (keyword is not null)
        {
            lines = lines.Where(l => l.Contains(keyword, StringComparison.OrdinalIgnoreCase));
        }

        List<string> list = lines.Take(150).ToList();
        if (list.Count == 0)
        {
            return keyword is null ? r.Combined() : $"没有名称包含“{keyword}”的服务。";
        }

        string result = string.Join('\n', list);
        return r.StdErr.Length > 0 ? result + "\n[stderr] " + r.StdErr : result;
    }
}

public sealed class ServiceStatusTool(ExecutorContext ctx) : ToolBase(
    "service_status",
    "查看某个服务的详细状态：是否运行、启动类型、进程号、最近日志（Linux）或退出码（Windows）。",
    Schema.Object(new Prop("name", "string", "服务名（不是显示名称），可先用 list_services 查到", Required: true)))
{
    public override async Task<string> ExecuteAsync(JsonObject args, CancellationToken ct)
    {
        string name = Validate.Name(Args.Required(args, "name"), "服务名");
        if (OperatingSystem.IsWindows())
        {
            // name 已通过白名单校验（只含字母数字和 _.@-），不可能闭合单引号。
            string script =
                $"$s = Get-Service -Name '{name}' -ErrorAction Stop; " +
                "$s | Format-List Name, DisplayName, Status, StartType | Out-String -Width 300; " +
                $"Get-CimInstance Win32_Service | Where-Object Name -eq '{name}' | Format-List ProcessId, State, ExitCode, StartName, PathName | Out-String -Width 300";
            return (await ctx.Runner.PowerShellAsync(script, ct)).Combined();
        }

        // 选项放在前面，"--" 之后的参数一律按服务名处理（名称校验之外的第二道防线）。
        CommandResult r = await ctx.Runner.RunAsync("systemctl", new[] { "status", "--no-pager", "-l", "-n", "30", "--", name }, ct);
        return r.Combined();
    }
}

public sealed class TopProcessesTool() : ToolBase(
    "top_processes",
    "列出占用内存或累计 CPU 时间最多的进程。",
    Schema.Object(
        new Prop("sort_by", "string", "排序方式，默认 memory", Enum: new[] { "memory", "cpu" }),
        new Prop("count", "integer", "返回条数，默认 15，最多 50")))
{
    public override Task<string> ExecuteAsync(JsonObject args, CancellationToken ct)
    {
        string sortBy = Args.OneOf(args, "sort_by", "memory", "memory", "cpu");
        int count = Args.Int(args, "count", 15, 1, 50);

        var rows = new List<(int Id, string Name, long Memory, TimeSpan Cpu, DateTime? Start)>();
        foreach (Process p in Process.GetProcesses())
        {
            using (p)
            {
                try
                {
                    long memory = p.WorkingSet64;
                    TimeSpan cpu = TimeSpan.Zero;
                    DateTime? start = null;
                    try
                    {
                        cpu = p.TotalProcessorTime;
                        start = p.StartTime;
                    }
                    catch
                    {
                        // 权限不足时拿不到这两项，忽略。
                    }

                    rows.Add((p.Id, p.ProcessName, memory, cpu, start));
                }
                catch
                {
                    // 进程已退出。
                }
            }
        }

        IEnumerable<(int Id, string Name, long Memory, TimeSpan Cpu, DateTime? Start)> sorted = sortBy == "cpu"
            ? rows.OrderByDescending(r => r.Cpu)
            : rows.OrderByDescending(r => r.Memory);

        var sb = new StringBuilder();
        sb.AppendLine($"共 {rows.Count} 个进程，按 {(sortBy == "cpu" ? "累计 CPU 时间" : "内存")} 排序：");
        sb.AppendLine("    PID   内存(MB)   CPU(秒)  启动时间          进程名");
        foreach (var r in sorted.Take(count))
        {
            string start = r.Start?.ToString("yyyy-MM-dd HH:mm") ?? "-";
            sb.AppendLine($"{r.Id,7} {r.Memory / 1024 / 1024,10} {r.Cpu.TotalSeconds,9:F0}  {start,-16}  {r.Name}");
        }

        return Task.FromResult(sb.ToString());
    }
}

public sealed class SystemEventsTool(ExecutorContext ctx) : ToolBase(
    "system_events",
    "查询系统事件日志：Linux 查 journalctl，Windows 查事件查看器。可按时间范围、级别、来源（Linux 的 systemd 单元名 / Windows 的事件来源）过滤。",
    Schema.Object(
        new Prop("minutes", "integer", "查询最近多少分钟，默认 60，最多 1440"),
        new Prop("level", "string", "最低级别，默认 warning", Enum: new[] { "error", "warning", "all" }),
        new Prop("source", "string", "可选。Linux 为 systemd 单元名（如 nginx.service），Windows 为事件来源名（如 Service Control Manager）"),
        new Prop("log", "string", "仅 Windows：日志名，默认 System", Enum: new[] { "System", "Application" }),
        new Prop("max_events", "integer", "最多返回条数，默认 50，最多 200")))
{
    public override async Task<string> ExecuteAsync(JsonObject args, CancellationToken ct)
    {
        int minutes = Args.Int(args, "minutes", 60, 1, 1440);
        string level = Args.OneOf(args, "level", "warning", "error", "warning", "all");
        string? source = Args.Str(args, "source");
        int max = Args.Int(args, "max_events", 50, 1, 200);
        if (source is not null)
        {
            source = Validate.Source(source, "来源");
        }

        CommandResult r;
        if (OperatingSystem.IsWindows())
        {
            string log = (Args.Str(args, "log") ?? "System").Equals("Application", StringComparison.OrdinalIgnoreCase)
                ? "Application"
                : "System";
            string filter = "@{LogName='" + log + "'; StartTime=(Get-Date).AddMinutes(-" + minutes + ")";
            if (level == "error")
            {
                filter += "; Level=1,2";
            }
            else if (level == "warning")
            {
                filter += "; Level=1,2,3";
            }

            if (source is not null)
            {
                filter += "; ProviderName='" + source + "'";
            }

            filter += "}";
            string script = "Get-WinEvent -FilterHashtable " + filter + " -MaxEvents " + max +
                " -ErrorAction SilentlyContinue | Format-List TimeCreated, Id, LevelDisplayName, ProviderName, Message | Out-String -Width 300";
            r = await ctx.Runner.PowerShellAsync(script, ct);
        }
        else
        {
            var arguments = new List<string> { "--no-pager", "-o", "short-iso", "--since", $"{minutes} min ago", "-n", max.ToString() };
            if (level != "all")
            {
                arguments.Add("-p");
                arguments.Add(level == "error" ? "err" : "warning");
            }

            if (source is not null)
            {
                arguments.Add("-u");
                arguments.Add(source);
            }

            r = await ctx.Runner.RunAsync("journalctl", arguments, ct);
        }

        return string.IsNullOrWhiteSpace(r.StdOut) && string.IsNullOrWhiteSpace(r.StdErr)
            ? $"最近 {minutes} 分钟内没有符合条件的事件。"
            : r.Combined();
    }
}
