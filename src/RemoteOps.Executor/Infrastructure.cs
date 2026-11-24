using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using RemoteOps.Executor.Tools;
using RemoteOps.Protocol;

namespace RemoteOps.Executor;

/// <summary>工具执行失败、需要把原因告诉 agent 时抛出。消息会原样返回给云端。</summary>
public sealed class ToolException(string message) : Exception(message);

public static class Log
{
    public static void Info(string message) => Write("INFO", message);
    public static void Warn(string message) => Write("WARN", message);

    private static void Write(string level, string message) =>
        Console.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{level}] {message}");
}

/// <summary>执行器内各工具共享的上下文。</summary>
public sealed class ExecutorContext
{
    public ExecutorContext(ExecutorOptions options, Inventory inventory)
    {
        Options = options;
        Inventory = inventory;
        Runner = new CommandRunner(TimeSpan.FromSeconds(options.CommandTimeoutSeconds));
        // 执行器配置和接入令牌（identity.json）里有令牌和密码，始终禁止读取。
        ReadDirs = new PathGuard(options.AllowedReadDirs,
            options.DeniedReadDirs.Append(options.ConfigFile ?? "").Append(options.IdentityFile ?? ""));
        Databases = new DatabaseCatalog(options);
        FileEncoding = Encoding.GetEncoding(options.FileEncoding);
    }

    public ExecutorOptions Options { get; }
    public Inventory Inventory { get; }
    public CommandRunner Runner { get; }
    public PathGuard ReadDirs { get; }
    public DatabaseCatalog Databases { get; }
    public Encoding FileEncoding { get; }

    /// <summary>把 agent 给出的目标（设备 ID、设备地址或内网 IP）解析成主机地址。</summary>
    public (string Host, Device? Device) ResolveTarget(string target)
    {
        Device? device = Inventory.Find(target);
        if (device is not null)
        {
            return (device.Host, device);
        }

        if (IPAddress.TryParse(target, out IPAddress? ip) && Net.IsPrivate(ip))
        {
            return (target, null);
        }

        throw new ToolException($"“{target}”不在设备台账中，也不是内网 IP 地址，不允许访问。");
    }
}

public sealed record CommandResult(int ExitCode, string StdOut, string StdErr, bool TimedOut)
{
    public string Combined()
    {
        var sb = new StringBuilder();
        if (StdOut.Length > 0)
        {
            sb.AppendLine(StdOut.TrimEnd());
        }

        if (StdErr.Length > 0)
        {
            sb.AppendLine("[stderr] " + StdErr.TrimEnd());
        }

        if (TimedOut)
        {
            sb.AppendLine("[命令超时，已终止]");
        }
        else if (ExitCode != 0)
        {
            sb.AppendLine($"[退出码 {ExitCode}]");
        }

        return sb.Length == 0 ? "（无输出）" : sb.ToString();
    }
}

/// <summary>命令被中止（运维中止或连接断开），进程已结束。带着中止前已经输出的内容。</summary>
public sealed class CommandCancelledException(CommandResult partial, CancellationToken ct)
    : OperationCanceledException("命令已中止", ct)
{
    public CommandResult Partial { get; } = partial;
}

/// <summary>
/// 执行固定的系统命令。参数通过 ArgumentList 传递，不经过 shell 拼接，避免命令注入。
/// </summary>
public sealed class CommandRunner(TimeSpan timeout)
{
    public async Task<CommandResult> RunAsync(string fileName, IEnumerable<string> arguments, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (string arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        if (!OperatingSystem.IsWindows())
        {
            psi.Environment["LANG"] = "C.UTF-8";
            psi.Environment["SYSTEMD_COLORS"] = "0";
            psi.Environment["SYSTEMD_PAGER"] = "";
        }

        using var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            throw new ToolException($"无法启动命令 {fileName}：{ex.Message}");
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        // 读输出不跟着中止：结束进程后管道会关闭，再给几秒把已经输出的内容读完，中止、超时时也能带回部分输出。
        using var readCts = new CancellationTokenSource(timeout + DrainTime);
        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(readCts.Token);
        Task<string> stderrTask = process.StandardError.ReadToEndAsync(readCts.Token);

        bool killed = false;
        try
        {
            await process.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            killed = true;
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch
            {
                // 进程可能已经退出。
            }

            readCts.CancelAfter(DrainTime);
        }

        string stdout = await SafeRead(stdoutTask);
        string stderr = await SafeRead(stderrTask);
        if (killed && ct.IsCancellationRequested)
        {
            throw new CommandCancelledException(new CommandResult(-1, stdout, stderr, false), ct);
        }

        return new CommandResult(killed ? -1 : process.ExitCode, stdout, stderr, killed);
    }

    /// <summary>结束进程后等管道读完的时间。</summary>
    private static readonly TimeSpan DrainTime = TimeSpan.FromSeconds(3);

    /// <summary>用 Windows PowerShell 执行一段固定脚本，输出强制为 UTF-8。</summary>
    public Task<CommandResult> PowerShellAsync(string script, CancellationToken ct) =>
        RunAsync("powershell.exe", new[]
        {
            "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command",
            "[Console]::OutputEncoding=[System.Text.Encoding]::UTF8; $ProgressPreference='SilentlyContinue'; " + script,
        }, ct);

    /// <summary>
    /// 用 Windows PowerShell 执行一段任意脚本（例如运维确认过的命令）。用 -EncodedCommand 传递，
    /// 脚本里的引号、换行不会被命令行解析改掉。输出强制为 UTF-8。
    /// </summary>
    public Task<CommandResult> PowerShellScriptAsync(string script, CancellationToken ct)
    {
        string full = "[Console]::OutputEncoding=[System.Text.Encoding]::UTF8; $ProgressPreference='SilentlyContinue'\n" + script;
        return RunAsync("powershell.exe", new[]
        {
            "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
            "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(full)),
        }, ct);
    }

    private static async Task<string> SafeRead(Task<string> task)
    {
        try
        {
            return await task;
        }
        catch (OperationCanceledException)
        {
            return "";
        }
    }
}

/// <summary>上传前的脱敏。规则按顺序执行，任何一条出错都会丢弃整段输出（宁可不传，也不泄露）。</summary>
public sealed class Redactor
{
    private readonly List<(Regex Regex, string Replacement)> _rules = new();

    public Redactor(IEnumerable<RedactionRule> extraRules)
    {
        Add(@"-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*?-----END [A-Z ]*PRIVATE KEY-----", "[私钥已脱敏]");
        Add(@"(?i)bearer\s+[A-Za-z0-9\-._~+/]+=*", "Bearer ***");
        // 值可能带空格（连接串、YAML、JSON 里的密码），所以引号里的取到结束引号，不带引号的取到 , ; 或行尾。宁可多遮一些。
        Add(@"(?i)(""?(?:password|passwd|pwd|secret|token|api[_-]?key|access[_-]?key)""?\s*[=:]\s*)(""[^""\r\n]*""|'[^'\r\n]*'|[^\r\n,;""]+)", "${1}***");
        // URL 里的账号密码，例如 postgres://admin:密码@host、jdbc:mysql://root:密码@db。
        Add(@"(?i)\b([a-z][a-z0-9+.\-]*://[^\s:/@]+:)[^\s@/]+@", "${1}***@");
        Add(@"(?<!\d)\d{17}[\dXx](?!\d)", "[身份证号]");
        Add(@"(?<!\d)1[3-9]\d{9}(?!\d)", "[手机号]");
        foreach (RedactionRule rule in extraRules)
        {
            Add(rule.Pattern, rule.Replacement);
        }
    }

    public string Apply(string text)
    {
        foreach ((Regex regex, string replacement) in _rules)
        {
            text = regex.Replace(text, replacement);
        }

        return text;
    }

    public static string Truncate(string text, int maxChars)
    {
        if (text.Length <= maxChars)
        {
            return text;
        }

        int head = maxChars * 6 / 10;
        int tail = maxChars - head;
        return text[..head] + $"\n...[中间已截断 {text.Length - maxChars} 个字符]...\n" + text[^tail..];
    }

    private void Add(string pattern, string replacement) =>
        _rules.Add((new Regex(pattern, RegexOptions.Compiled, TimeSpan.FromSeconds(2)), replacement));
}

/// <summary>本地审计日志，每次工具调用写一行 JSON，和云端审计互相印证。</summary>
public sealed class AuditLog(string path)
{
    private readonly object _lock = new();

    public void Write(object entry)
    {
        string line = JsonSerializer.Serialize(entry, ProtocolJson.Options);
        lock (_lock)
        {
            File.AppendAllText(path, line + Environment.NewLine);
        }
    }
}
