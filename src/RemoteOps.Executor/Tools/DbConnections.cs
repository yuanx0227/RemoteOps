using System.Data.Common;
using System.Net;
using System.Text.Json.Nodes;

namespace RemoteOps.Executor.Tools;

/// <summary>
/// 决定一次数据库工具调用连哪个库：db_list 里的库（database），或者 agent 自己找到的连接（type + connection）。
/// 后者让 agent 不依赖事先配置：它先用 list_services、check_port、read_file 找到数据库和产品配置文件，再直接连接。
/// 连接串里的密码写成引用 {from:文件#键}，由执行器在现场替换（见 <see cref="ConnectionStringReader"/>）。
/// </summary>
public static class DbTarget
{
    public const string AdHocId = "agent 指定的连接";

    public static readonly Prop[] ConnectionProps =
    {
        new("database", "string", "db_list 里的库标识。和 type + connection 二选一"),
        new("type", "string", "自己指定连接时的数据库类型", Enum: new[] { "sqlserver", "mysql", "postgresql", "dm" }),
        new("connection", "string",
            "自己指定连接时的连接串（ADO.NET 连接串或 JDBC URL）。密码写成 {from:配置文件路径#键}，" +
            "整个连接串都在配置文件里时直接写 {from:配置文件路径#键}，执行器会在现场替换"),
        new("user", "string", "账号（可选，连接串里没有时用），也可以写 {from:配置文件路径#键}"),
        new("password", "string", "密码（可选，连接串里没有时用），写成 {from:配置文件路径#键}"),
    };

    public static async Task<DatabaseOptions> ResolveAsync(ExecutorContext ctx, JsonObject args, CancellationToken ct)
    {
        string? id = Args.Str(args, "database");
        string? connection = Args.Str(args, "connection");
        if (connection is null)
        {
            return id is not null
                ? await ctx.Databases.FindAsync(id, ct)
                : throw new ToolException("请提供 database（db_list 里的库标识），或者用 type + connection 直接给出连接。");
        }

        if (!ctx.Options.AllowAgentDbConnect)
        {
            throw new ToolException("现场策略不允许自己指定数据库连接（executor.json 的 allowAgentDbConnect 为 false），只能查询 db_list 里的库。");
        }

        string type = Args.Str(args, "type")?.ToLowerInvariant()
            ?? throw new ToolException("自己指定连接时必须给出 type（sqlserver / mysql / postgresql / dm）。");
        if (type == "kingbase")
        {
            throw new ToolException("人大金仓需要现场提供的厂商驱动，只能由运维在 executor.json 的 databases 里配置。");
        }

        if (!new[] { "sqlserver", "mysql", "postgresql", "dm" }.Contains(type))
        {
            throw new ToolException($"不支持的数据库类型“{type}”，可选：sqlserver、mysql、postgresql、dm。");
        }

        string cs;
        try
        {
            cs = ConnectionStringReader.Build(type, connection, Args.Str(args, "user"), Args.Str(args, "password"), ctx.ReadDirs.Check);
            DbConnectionGuard.CheckOptions(cs);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            throw new ToolException("连接串格式不对，请检查（ADO.NET 连接串是 键=值; 的形式，或者 jdbc: 开头的 URL）。");
        }

        await DbConnectionGuard.CheckTargetAsync(ctx, type, cs, ct);

        return new DatabaseOptions
        {
            Id = AdHocId,
            Type = type,
            ConnectionString = cs,
            ConnectionStringResolved = true,
            ReadOnlyAccount = false,
            // 自己指定的连接可能就是配置过的那个库：所有已配置库的禁止表都要生效，否则换个连接方式就绕过去了。
            DeniedTables = ctx.Options.Databases.SelectMany(d => d.DeniedTables).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
        };
    }
}

/// <summary>agent 自己指定的连接要过两道检查：连接串里不能有危险的选项，连接目标只能是本机、台账设备或内网地址。</summary>
public static class DbConnectionGuard
{
    /// <summary>
    /// 键名（去掉空格、转小写后）包含这些片段就拒绝：
    /// AttachDbFilename（让 SQL Server 附加数据库文件）、User Instance、AllowLoadLocalInfile（让服务器读执行器本机的文件）、Passfile 等。
    /// </summary>
    private static readonly string[] ForbiddenKeyFragments = { "file", "attach", "userinstance" };

    private static readonly string[] HostKeys = { "server", "host", "data source", "datasource", "address", "addr", "network address" };

    public static void CheckOptions(string connectionString)
    {
        var b = new DbConnectionStringBuilder { ConnectionString = connectionString };
        foreach (string key in b.Keys.Cast<string>())
        {
            string normalized = key.Replace(" ", "").ToLowerInvariant();
            if (ForbiddenKeyFragments.Any(normalized.Contains))
            {
                throw new ToolException($"连接串里不允许使用“{key}”选项。");
            }
        }
    }

    /// <summary>从连接串里取出要连接的主机（可能有多个）。空字符串表示本机默认。</summary>
    public static List<string> Hosts(string type, string connectionString)
    {
        var b = new DbConnectionStringBuilder { ConnectionString = connectionString };
        var hosts = new List<string>();
        foreach (string key in HostKeys)
        {
            if (!b.TryGetValue(key, out object? raw) || raw?.ToString() is not { Length: > 0 } value)
            {
                continue;
            }

            if (type == "sqlserver")
            {
                hosts.Add(SqlServerHost(value));
            }
            else
            {
                hosts.AddRange(value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(StripPort));
            }
        }

        if (hosts.Count == 0)
        {
            hosts.Add(""); // 没写主机时，驱动默认连本机。
        }

        return hosts;
    }

    public static async Task CheckTargetAsync(ExecutorContext ctx, string type, string connectionString, CancellationToken ct)
    {
        foreach (string host in Hosts(type, connectionString))
        {
            await CheckHostAsync(ctx, host, ct);
        }
    }

    /// <summary>本机、台账里的设备、内网地址可以连；主机名先解析，解析结果必须全部是内网地址。</summary>
    public static async Task CheckHostAsync(ExecutorContext ctx, string host, CancellationToken ct)
    {
        string h = host.Trim();
        string lower = h.ToLowerInvariant();
        if (lower is "" or "." or "(local)" or "localhost" || lower.StartsWith("(localdb)") || h.StartsWith('/'))
        {
            return; // 本机（含 Unix socket、LocalDB）。
        }

        if (ctx.Inventory.Devices.Any(d => string.Equals(d.Host, h, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        if (IPAddress.TryParse(h, out IPAddress? ip))
        {
            if (!Net.IsPrivate(ip))
            {
                throw new ToolException($"数据库地址 {h} 不是内网地址，不允许连接。");
            }

            return;
        }

        IPAddress[] addresses;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(3));
            addresses = await Dns.GetHostAddressesAsync(h, cts.Token);
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            throw new ToolException($"解析不到数据库主机名 {h}，请改用 IP 地址。");
        }

        if (addresses.Length == 0 || addresses.Any(a => !Net.IsPrivate(a)))
        {
            throw new ToolException($"数据库主机名 {h} 解析到了非内网地址，不允许连接。");
        }
    }

    /// <summary>SQL Server 的 Data Source：[tcp:|np:|lpc:]主机[\实例][,端口]；命名管道写成 np:\\主机\pipe\...。</summary>
    private static string SqlServerHost(string value)
    {
        string v = value.Trim();
        int colon = v.IndexOf(':');
        if (colon > 0 && v[..colon].ToLowerInvariant() is "tcp" or "np" or "lpc" or "admin")
        {
            string protocol = v[..colon].ToLowerInvariant();
            v = v[(colon + 1)..];
            if (protocol == "lpc")
            {
                return ""; // 共享内存只能连本机。
            }

            if (protocol == "np" && v.StartsWith(@"\\"))
            {
                return v[2..].Split('\\')[0];
            }
        }

        return v.Split(',')[0].Split('\\')[0].Trim();
    }

    private static string StripPort(string host)
    {
        if (host.StartsWith('['))
        {
            int end = host.IndexOf(']');
            return end > 0 ? host[1..end] : host;
        }

        return host.Count(c => c == ':') == 1 ? host[..host.IndexOf(':')] : host;
    }
}
