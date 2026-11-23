using System.Collections.Concurrent;
using System.Data.Common;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace RemoteOps.Executor.Tools;

/// <summary>按库类型取得 ADO.NET 驱动，并负责打开连接、格式化结果。</summary>
public static class DbAccess
{
    private static readonly ConcurrentDictionary<string, DbProviderFactory> Loaded = new(StringComparer.OrdinalIgnoreCase);

    public static readonly string[] SupportedTypes = { "sqlserver", "mysql", "postgresql", "dm", "kingbase" };

    public static async Task<DbConnection> OpenAsync(ExecutorContext ctx, DatabaseOptions db, CancellationToken ct)
    {
        DbProviderFactory factory = GetFactory(ctx, db);
        DbConnection connection = factory.CreateConnection() ?? throw new ToolException("驱动无法创建连接。");
        try
        {
            // executor.json 里配置的连接串也可以用 {from:文件#键} 引用产品配置；那是现场自己写的本地策略，不限制目录。
            connection.ConnectionString = db.ConnectionStringResolved
                ? db.ConnectionString
                : ConnectionStringReader.Build(db.Type, db.ConnectionString, null, null, ctx.Options.Resolve);
        }
        catch (Exception ex)
        {
            await connection.DisposeAsync();
            if (ex is ToolException)
            {
                throw;
            }

            // 不带原始异常信息：解析失败的消息里可能带着连接串片段。
            throw new ToolException($"业务库 {db.Id} 的连接串无效（{ex.GetType().Name}），请检查连接串。");
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            await connection.OpenAsync(cts.Token);
            return connection;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            await connection.DisposeAsync();
            throw new ToolException($"连接业务库 {db.Id} 超时（15 秒）。");
        }
        catch (DbException ex)
        {
            await connection.DisposeAsync();
            throw new ToolException($"连接业务库 {db.Id} 失败：{ex.Message}");
        }
    }

    private static DbProviderFactory GetFactory(ExecutorContext ctx, DatabaseOptions db)
    {
        if (!string.IsNullOrWhiteSpace(db.ProviderAssembly))
        {
            return Loaded.GetOrAdd(db.Id, _ => LoadExternal(ctx, db));
        }

        return db.Type.ToLowerInvariant() switch
        {
            "sqlserver" => Microsoft.Data.SqlClient.SqlClientFactory.Instance,
            "mysql" => MySqlConnector.MySqlConnectorFactory.Instance,
            "postgresql" => Npgsql.NpgsqlFactory.Instance,
            "dm" => Dm.DmClientFactory.Instance,
            "kingbase" => throw new ToolException(
                $"业务库 {db.Id} 是人大金仓，需要在 executor.json 里配置厂商驱动 providerAssembly 和 providerFactoryType。"),
            _ => throw new ToolException($"不支持的数据库类型“{db.Type}”，可选：{string.Join("、", SupportedTypes)}。"),
        };
    }

    /// <summary>从现场提供的厂商驱动 DLL 加载 DbProviderFactory（人大金仓等不在 nuget.org 官方发布的驱动）。</summary>
    private static DbProviderFactory LoadExternal(ExecutorContext ctx, DatabaseOptions db)
    {
        string path = ctx.Options.Resolve(db.ProviderAssembly!);
        if (!File.Exists(path))
        {
            throw new ToolException($"找不到业务库 {db.Id} 的驱动文件：{path}");
        }

        if (string.IsNullOrWhiteSpace(db.ProviderFactoryType))
        {
            throw new ToolException($"业务库 {db.Id} 配置了 providerAssembly，但缺少 providerFactoryType。");
        }

        Assembly assembly = Assembly.LoadFrom(path);
        Type type = assembly.GetType(db.ProviderFactoryType, throwOnError: false)
            ?? throw new ToolException($"驱动 {Path.GetFileName(path)} 里没有类型 {db.ProviderFactoryType}。");
        object? instance = type.GetField("Instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
        return instance as DbProviderFactory
            ?? throw new ToolException($"{db.ProviderFactoryType} 没有可用的静态 Instance 字段，不是 DbProviderFactory。");
    }

    /// <summary>把查询结果格式化成竖线分隔的表格，最多 maxRows 行，单元格过长会截断。</summary>
    public static async Task<string> FormatAsync(DbDataReader reader, int maxRows, CancellationToken ct)
    {
        var sb = new StringBuilder();
        if (reader.FieldCount == 0)
        {
            sb.AppendLine($"语句执行完毕，没有返回结果集。");
            return sb.ToString();
        }

        var names = new string[reader.FieldCount];
        for (int i = 0; i < reader.FieldCount; i++)
        {
            names[i] = reader.GetName(i);
        }

        sb.AppendLine(string.Join(" | ", names));
        int rows = 0;
        bool more = false;
        while (await reader.ReadAsync(ct))
        {
            if (rows == maxRows)
            {
                more = true;
                break;
            }

            var cells = new string[reader.FieldCount];
            for (int i = 0; i < reader.FieldCount; i++)
            {
                cells[i] = FormatValue(reader.IsDBNull(i) ? null : reader.GetValue(i));
            }

            sb.AppendLine(string.Join(" | ", cells));
            rows++;
        }

        sb.AppendLine(more ? $"（只显示前 {maxRows} 行，还有更多数据；请加条件缩小范围）" : $"（共 {rows} 行）");
        return sb.ToString();
    }

    private static string FormatValue(object? value)
    {
        string text = value switch
        {
            null => "NULL",
            byte[] bytes => $"<二进制 {bytes.Length} 字节>",
            DateTime dt => dt.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture),
            DateTimeOffset dto => dto.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture),
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? "",
        };
        text = text.Replace("\r", " ").Replace("\n", " ").Replace("|", "/");
        return text.Length <= 200 ? text : text[..200] + "…";
    }

    /// <summary>表名、模式名只允许字母、数字、下划线等，拼进系统表查询时不可能注入。</summary>
    public static string Identifier(string value, string what)
    {
        if (!Regex.IsMatch(value, @"^[\p{L}\p{N}_$#]{1,128}\z"))
        {
            throw new ToolException($"{what}“{value}”包含不允许的字符。");
        }

        return value;
    }
}

public sealed class DbListTool(ExecutorContext ctx) : ToolBase(
    "db_list",
    "列出现场配置好的业务库、自动发现的本机 SQL Server 库，以及每个库预先写好的查询模板。" +
    "查业务数据、数据库里有哪些表之前先调用它；这里没有要找的库时，可以自己找连接信息后直接连接。",
    Schema.Object())
{
    public override async Task<string> ExecuteAsync(JsonObject args, CancellationToken ct)
    {
        DatabaseCatalog.Snapshot snapshot = await ctx.Databases.GetAsync(ct);
        var sb = new StringBuilder();
        if (snapshot.Databases.Count == 0)
        {
            sb.AppendLine("现场没有配置好的业务库，也没有自动发现本机的 SQL Server 库。");
        }

        foreach (string note in snapshot.Notes)
        {
            sb.AppendLine("注意：" + note);
        }

        if (ctx.Options.AllowAgentDbConnect)
        {
            sb.AppendLine("要查的库不在下面时，可以自己找连接信息后直接连接：用 list_services / check_port 找数据库服务（可能在另一台服务器上），" +
                          "用 list_files / read_file 在产品配置文件里找连接串，然后在 db_schema / db_query 里传 type 和 connection。" +
                          "配置文件里的密码已脱敏，你看不到：连接串里的密码写成 {from:配置文件路径#键}，" +
                          "整个连接串都在配置文件里时 connection 直接写 {from:配置文件路径#键}（JDBC URL 也可以，账号密码在单独的键里时用 user / password 参数）。" +
                          "键的写法：appsettings.json 用 ConnectionStrings:Default，web.config 写连接名，yml / properties 用 spring.datasource.password 这样的点分路径。" +
                          "只能连本机、设备台账里的主机和内网地址，引用的文件和 read_file 受同样的读取限制。");
        }
        else
        {
            sb.AppendLine("现场策略不允许自己指定数据库连接，只能查询下面列出的库。需要查其他库时，请运维在执行器的 executor.json 里配置 databases。");
        }

        sb.AppendLine();

        foreach (DatabaseOptions db in snapshot.Databases)
        {
            sb.AppendLine($"## {db.Id}（{db.Type}，{(db.ReadOnlyAccount ? "只读账号" : "普通账号")}）");
            if (db.Description.Length > 0)
            {
                sb.AppendLine(db.Description);
            }

            if (db.DeniedTables.Count > 0)
            {
                sb.AppendLine($"禁止查询的表：{string.Join("、", db.DeniedTables)}");
            }

            if (db.Templates.Count > 0)
            {
                sb.AppendLine("查询模板（用 db_template 调用）：");
                foreach (QueryTemplate t in db.Templates)
                {
                    string ps = t.Parameters.Count == 0
                        ? "无参数"
                        : string.Join("，", t.Parameters.Select(p => $"{p.Name}：{p.Description}"));
                    sb.AppendLine($"- {t.Name}：{t.Description}（参数：{ps}）");
                }
            }

            sb.AppendLine();
        }

        return sb.ToString();
    }
}

public sealed class DbSchemaTool(ExecutorContext ctx) : ToolBase(
    "db_schema",
    "查看业务库的真实表结构（从数据库系统表读取，和现场版本一致）。不传 table 时列出表（可以用 keyword 按表名过滤）；传 table 时列出该表的字段、类型和是否可空。",
    Schema.Object(DbTarget.ConnectionProps.Concat(new[]
    {
        new Prop("table", "string", "表名，可以写成 模式.表名（可选）"),
        new Prop("keyword", "string", "按表名过滤（可选）"),
    }).ToArray()))
{
    public override async Task<string> ExecuteAsync(JsonObject args, CancellationToken ct)
    {
        DatabaseOptions db = await DbTarget.ResolveAsync(ctx, args, ct);
        string? table = Args.Str(args, "table");
        string? keyword = Args.Str(args, "keyword");
        string type = db.Type.ToLowerInvariant();

        string sql;
        if (table is null)
        {
            string filter = keyword is null ? "" : DbAccess.Identifier(keyword, "关键字");
            sql = type switch
            {
                "dm" => "SELECT OWNER, TABLE_NAME FROM ALL_TABLES WHERE OWNER NOT IN ('SYS','SYSAUDITOR','SYSSSO','CTISYS')" +
                        $" AND UPPER(TABLE_NAME) LIKE UPPER('%{filter}%') ORDER BY 1, 2",
                "mysql" => "SELECT TABLE_SCHEMA, TABLE_NAME, TABLE_TYPE FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = DATABASE()" +
                           $" AND UPPER(TABLE_NAME) LIKE UPPER('%{filter}%') ORDER BY 1, 2",
                "postgresql" or "kingbase" =>
                    "SELECT table_schema, table_name, table_type FROM information_schema.tables" +
                    " WHERE table_schema NOT IN ('pg_catalog','information_schema','sys','sys_catalog')" +
                    $" AND UPPER(table_name) LIKE UPPER('%{filter}%') ORDER BY 1, 2",
                _ => "SELECT TABLE_SCHEMA, TABLE_NAME, TABLE_TYPE FROM INFORMATION_SCHEMA.TABLES" +
                     $" WHERE UPPER(TABLE_NAME) LIKE UPPER('%{filter}%') ORDER BY 1, 2",
            };
        }
        else
        {
            string[] parts = table.Split('.', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length is 0 or > 2)
            {
                throw new ToolException("table 只能写成 表名 或 模式.表名。");
            }

            string name = DbAccess.Identifier(parts[^1], "表名");
            string? schema = parts.Length == 2 ? DbAccess.Identifier(parts[0], "模式名") : null;
            sql = type switch
            {
                "dm" => "SELECT OWNER, COLUMN_NAME, DATA_TYPE, DATA_LENGTH, NULLABLE FROM ALL_TAB_COLUMNS" +
                        $" WHERE UPPER(TABLE_NAME) = UPPER('{name}')" +
                        (schema is null ? "" : $" AND UPPER(OWNER) = UPPER('{schema}')") + " ORDER BY OWNER, COLUMN_ID",
                "mysql" => "SELECT TABLE_SCHEMA, COLUMN_NAME, COLUMN_TYPE, IS_NULLABLE, COLUMN_KEY, COLUMN_COMMENT FROM INFORMATION_SCHEMA.COLUMNS" +
                           $" WHERE UPPER(TABLE_NAME) = UPPER('{name}')" +
                           (schema is null ? " AND TABLE_SCHEMA = DATABASE()" : $" AND UPPER(TABLE_SCHEMA) = UPPER('{schema}')") +
                           " ORDER BY TABLE_SCHEMA, ORDINAL_POSITION",
                _ => "SELECT table_schema, column_name, data_type, character_maximum_length, is_nullable FROM information_schema.columns" +
                     $" WHERE UPPER(table_name) = UPPER('{name}')" +
                     (schema is null ? "" : $" AND UPPER(table_schema) = UPPER('{schema}')") +
                     " ORDER BY table_schema, ordinal_position",
            };
        }

        await using DbConnection connection = await DbAccess.OpenAsync(ctx, db, ct);
        await using DbCommand command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = db.CommandTimeoutSeconds;
        await using DbDataReader reader = await command.ExecuteReaderAsync(ct);
        string result = await DbAccess.FormatAsync(reader, 300, ct);
        return table is not null && result.Contains("（共 0 行）") ? $"业务库 {db.Id} 里没有表“{table}”。" : result;
    }
}

public sealed class DbQueryTool(ExecutorContext ctx) : ToolBase(
    "db_query",
    "在业务库上执行一条 SELECT 查询（只能查，不能改）。写 SQL 前先用 db_schema 确认表名和字段名；只取需要的列，并加上 WHERE 条件和排序，避免全表扫描。" +
    "不允许 INTO、FOR UPDATE、存储过程、多条语句等；如果列名恰好是关键字，请用引号括起来。",
    Schema.Object(DbTarget.ConnectionProps.Concat(new[]
    {
        new Prop("sql", "string", "一条 SELECT 语句，按该库的 SQL 方言书写", Required: true),
        new Prop("max_rows", "integer", "最多返回多少行，默认 50，最多 200"),
    }).ToArray()))
{
    public override async Task<string> ExecuteAsync(JsonObject args, CancellationToken ct)
    {
        DatabaseOptions db = await DbTarget.ResolveAsync(ctx, args, ct);
        string sql = SqlGuard.Check(Args.Required(args, "sql"), db.DeniedTables);
        int maxRows = Args.Int(args, "max_rows", 50, 1, 200);

        await using DbConnection connection = await DbAccess.OpenAsync(ctx, db, ct);
        await using DbCommand command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = db.CommandTimeoutSeconds;
        try
        {
            await using DbDataReader reader = await command.ExecuteReaderAsync(ct);
            return await DbAccess.FormatAsync(reader, maxRows, ct);
        }
        catch (DbException ex)
        {
            throw new ToolException($"查询失败：{ex.Message}");
        }
    }
}

public sealed class DbTemplateTool(ExecutorContext ctx) : ToolBase(
    "db_template",
    "执行业务库上预先写好的查询模板（研发写的常用排查查询，比自己写 SQL 更可靠）。模板列表和参数见 db_list。",
    Schema.Object(
        new Prop("database", "string", "业务库标识", Required: true),
        new Prop("template", "string", "模板名", Required: true),
        new Prop("params", "object", "参数，键是参数名（如 @car_no），值是参数值（可选）"),
        new Prop("max_rows", "integer", "最多返回多少行，默认 50，最多 200")))
{
    public override async Task<string> ExecuteAsync(JsonObject args, CancellationToken ct)
    {
        DatabaseOptions db = await ctx.Databases.FindAsync(Args.Required(args, "database"), ct);
        string name = Args.Required(args, "template");
        QueryTemplate template = db.Templates.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? throw new ToolException($"业务库 {db.Id} 没有模板“{name}”。可以先调用 db_list 查看。");
        int maxRows = Args.Int(args, "max_rows", 50, 1, 200);
        JsonObject supplied = args["params"] as JsonObject ?? new JsonObject();

        await using DbConnection connection = await DbAccess.OpenAsync(ctx, db, ct);
        await using DbCommand command = connection.CreateCommand();
        command.CommandText = template.Sql;
        command.CommandTimeout = db.CommandTimeoutSeconds;
        foreach (TemplateParameter p in template.Parameters)
        {
            // 允许 agent 写参数名时带或不带前缀（@、:）。
            JsonNode? node = supplied[p.Name] ?? supplied[p.Name.TrimStart('@', ':', '?')];
            string? value = node is JsonValue v && v.TryGetValue(out string? s) ? s : node?.ToJsonString();
            if (value is null)
            {
                throw new ToolException($"模板 {template.Name} 缺少参数 {p.Name}（{p.Description}）。");
            }

            DbParameter parameter = command.CreateParameter();
            parameter.ParameterName = p.Name;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }

        try
        {
            await using DbDataReader reader = await command.ExecuteReaderAsync(ct);
            return $"模板：{template.Name}\n" + await DbAccess.FormatAsync(reader, maxRows, ct);
        }
        catch (DbException ex)
        {
            throw new ToolException($"模板查询失败：{ex.Message}");
        }
    }
}
