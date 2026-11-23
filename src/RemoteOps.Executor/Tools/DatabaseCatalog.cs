using System.Runtime.Versioning;
using Microsoft.Data.SqlClient;
using Microsoft.Win32;

namespace RemoteOps.Executor.Tools;

/// <summary>
/// 可以查询的业务库：executor.json 里配置的，加上自动发现的本机 SQL Server 库。
/// 自动发现只做 SQL Server，因为它可以用执行器自己的 Windows 账号（集成验证）连接，不需要密码；
/// MySQL、PostgreSQL 等需要账号密码，不做自动发现。
/// 其他数据库（包括不在本机的）由 agent 自己找连接信息后直接连接，见 <see cref="DbTarget"/>。
/// 发现结果缓存一分钟：库可能被新建或服务刚启动，不能只在执行器启动时查一次。
/// </summary>
public sealed class DatabaseCatalog(ExecutorOptions options)
{
    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(1);

    private readonly SemaphoreSlim _lock = new(1, 1);
    private Snapshot? _cached;
    private DateTime _cachedAt;

    /// <summary>可用的库，以及自动发现过程中值得告诉 agent 的情况（例如发现了实例但连不上）。</summary>
    public sealed record Snapshot(IReadOnlyList<DatabaseOptions> Databases, IReadOnlyList<string> Notes);

    public async Task<Snapshot> GetAsync(CancellationToken ct)
    {
        if (!options.AutoDiscoverDatabases)
        {
            return new Snapshot(options.Databases, Array.Empty<string>());
        }

        await _lock.WaitAsync(ct);
        try
        {
            if (_cached is null || DateTime.UtcNow - _cachedAt > CacheFor)
            {
                _cached = await DiscoverAsync(ct);
                _cachedAt = DateTime.UtcNow;
            }

            return _cached;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<DatabaseOptions> FindAsync(string id, CancellationToken ct)
    {
        Snapshot snapshot = await GetAsync(ct);
        return snapshot.Databases.FirstOrDefault(d => string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase))
            ?? throw new ToolException($"没有标识为“{id}”的业务库。可以先调用 db_list 查看。");
    }

    private async Task<Snapshot> DiscoverAsync(CancellationToken ct)
    {
        var databases = new List<DatabaseOptions>(options.Databases);
        var notes = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            await DiscoverSqlServerAsync(databases, notes, ct);
        }

        return new Snapshot(databases, notes);
    }

    [SupportedOSPlatform("windows")]
    private async Task DiscoverSqlServerAsync(List<DatabaseOptions> databases, List<string> notes, CancellationToken ct)
    {
        foreach (string instance in SqlServerInstances())
        {
            string dataSource = instance.Equals("MSSQLSERVER", StringComparison.OrdinalIgnoreCase) ? "(local)" : $"(local)\\{instance}";
            try
            {
                foreach (string name in await ListDatabasesAsync(dataSource, ct))
                {
                    string id = instance.Equals("MSSQLSERVER", StringComparison.OrdinalIgnoreCase) ? name : $"{instance}/{name}";
                    if (databases.Any(d => string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue; // 配置里已经有同名的库，以配置为准。
                    }

                    databases.Add(new DatabaseOptions
                    {
                        Id = id,
                        Type = "sqlserver",
                        ConnectionString = Connection(dataSource, name),
                        Description = $"本机 SQL Server 实例 {instance} 上的库（自动发现，用执行器的 Windows 账号连接）。",
                        ReadOnlyAccount = false,
                    });
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                notes.Add($"发现本机 SQL Server 实例 {instance}，但用执行器的 Windows 账号连不上：{ex.Message}" +
                          "（实例可能没有启动，或执行器账号没有登录权限。可以在 executor.json 的 databases 里配置账号）");
            }
        }
    }

    /// <summary>从注册表读本机 SQL Server 实例名（64 位和 32 位安装都看）。只用 .NET 自带的库（ADR-0005）。</summary>
    [SupportedOSPlatform("windows")]
    private static IEnumerable<string> SqlServerInstances()
    {
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (RegistryView view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using RegistryKey baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                using RegistryKey? key = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Microsoft SQL Server\Instance Names\SQL");
                foreach (string name in key?.GetValueNames() ?? Array.Empty<string>())
                {
                    names.Add(name);
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
            {
                // 读不到注册表就当没有实例。
            }
        }

        return names;
    }

    private static async Task<List<string>> ListDatabasesAsync(string dataSource, CancellationToken ct)
    {
        await using var connection = new SqlConnection(Connection(dataSource, "master"));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            await connection.OpenAsync(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("连接超时（8 秒）");
        }

        await using SqlCommand command = connection.CreateCommand();
        // 跳过系统库（master、tempdb、model、msdb），只列在线且当前账号能访问的库。
        command.CommandText = "SELECT name FROM sys.databases WHERE database_id > 4 AND state = 0 AND HAS_DBACCESS(name) = 1 ORDER BY name";
        command.CommandTimeout = 10;
        var names = new List<string>();
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cts.Token);
        while (await reader.ReadAsync(cts.Token))
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    private static string Connection(string dataSource, string database) => new SqlConnectionStringBuilder
    {
        DataSource = dataSource,
        InitialCatalog = database,
        IntegratedSecurity = true,
        TrustServerCertificate = true,
        ConnectTimeout = 8,
        ApplicationName = "RemoteOps.Executor",
    }.ConnectionString;
}
