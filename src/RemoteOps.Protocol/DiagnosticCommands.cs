using System.Text.RegularExpressions;

namespace RemoteOps.Protocol;

/// <summary>
/// 只读的网络 / 系统诊断命令（docs/adr/0018）。运维确认过一次某类命令，并勾选「本 case 内不再询问」后，
/// 同一个 case 里同类的命令自动执行。只认单独一条、只有简单参数的命令：没有管道、重定向、分号、变量、引号、子命令，
/// 程序名在下面的清单里，参数也符合这个程序只读用法的格式。云端据此决定能不能给出「不再询问」，执行器再核对一遍。
/// </summary>
public static partial class DiagnosticCommands
{
    /// <summary>主机名、IP、端口和普通开关参数。</summary>
    private const string Token = @"[A-Za-z0-9][A-Za-z0-9._:\-]*|-{1,2}[A-Za-z0-9][A-Za-z0-9\-]*|/[A-Za-z?]+";

    [GeneratedRegex(@"^[A-Za-z0-9._:\-/ ?]+$")]
    private static partial Regex SafeChars();

    [GeneratedRegex("^(?:" + Token + ")$")]
    private static partial Regex SafeToken();

    /// <summary>程序名（小写，不带 .exe）→ 参数是否符合只读用法。</summary>
    private static readonly Dictionary<string, Func<string[], bool>> Rules = new()
    {
        // 网络连通性和域名解析：参数只能是主机、IP、数字和开关（ping -n 30 baidu.com、tracert -d 10.0.0.1）。
        ["ping"] = AnySafe,
        ["tracert"] = AnySafe,
        ["traceroute"] = AnySafe,
        ["pathping"] = AnySafe,
        ["nslookup"] = a => a.Length >= 1 && AnySafe(a), // 不带参数会进入交互模式，一直等到超时
        ["dig"] = AnySafe,
        ["test-netconnection"] = AnySafe,
        ["tnc"] = AnySafe,
        ["resolve-dnsname"] = AnySafe,

        // 只能看、不能改的用法：ipconfig 不能 /release、/renew、/flushdns；route 只能 print；arp 只能 -a。
        ["ipconfig"] = a => a.Length == 0 || (a.Length == 1 && a[0].ToLowerInvariant() is "/all" or "/displaydns"),
        ["route"] = a => a.Length >= 1 && a[0].Equals("print", StringComparison.OrdinalIgnoreCase) && a.Skip(1).All(x => x is "-4" or "-6"),
        ["arp"] = a => a.Length >= 1 && a[0] is "-a" or "-an" && a.Length <= 2 && a.All(IsSafe),
        ["netstat"] = a => a.All(x => x.StartsWith('-') && x.Skip(1).All(char.IsAsciiLetter)), // 不允许带间隔秒数（会一直刷新到超时）

        ["hostname"] = a => a.Length == 0,
        ["whoami"] = a => a.Length == 0 || (a.Length == 1 && a[0] is "/all" or "/groups" or "/priv"),
        ["systeminfo"] = a => a.Length == 0,

        // PowerShell 的只读网络查询。
        ["get-netipconfiguration"] = AnySafe,
        ["get-netadapter"] = AnySafe,
        ["get-netroute"] = AnySafe,
        ["get-dnsclientserveraddress"] = AnySafe,
    };

    /// <summary>
    /// 是只读诊断命令时返回它的类别（程序名，小写，例如 ping），「不再询问」按类别记；否则返回 null。
    /// </summary>
    public static string? Classify(string? command)
    {
        string c = (command ?? "").Trim();
        if (c.Length == 0 || c.Length > 200 || !SafeChars().IsMatch(c))
        {
            return null;
        }

        string[] parts = c.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string program = parts[0].ToLowerInvariant();
        if (program.EndsWith(".exe", StringComparison.Ordinal))
        {
            program = program[..^4];
        }

        string[] args = parts[1..];
        return Rules.TryGetValue(program, out Func<string[], bool>? ok) && args.All(IsSafe) && ok(args) ? program : null;
    }

    private static bool AnySafe(string[] args) => args.All(IsSafe);

    private static bool IsSafe(string token) => SafeToken().IsMatch(token);
}
