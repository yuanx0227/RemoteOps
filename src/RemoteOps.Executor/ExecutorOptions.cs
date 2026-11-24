using System.Text.Json;
using System.Text.Json.Serialization;
using RemoteOps.Protocol;

namespace RemoteOps.Executor;

/// <summary>执行器配置，对应 executor.json。这里的内容就是本地策略：只能在现场修改，云端改不了。</summary>
public sealed class ExecutorOptions
{
    /// <summary>站点 ID，必须和云端登记的站点一致。</summary>
    public string SiteId { get; set; } = "";

    /// <summary>云端 WebSocket 地址。原型用 ws://，正式部署改成 wss://。</summary>
    public string CloudUrl { get; set; } = "ws://127.0.0.1:5080/ws/executor";

    /// <summary>站点令牌，在云端 Web 端创建站点时生成。</summary>
    public string Token { get; set; } = "";

    /// <summary>
    /// 可选：只允许 agent 读这些目录（给要求严格的站点用）。不配置时可以读整台机器，内置的敏感路径黑名单除外（见 <see cref="PathGuard"/>）。
    /// </summary>
    public List<string> AllowedReadDirs { get; set; } = new();

    /// <summary>可选：在内置黑名单之外，再禁止 agent 读取的目录或文件。</summary>
    public List<string> DeniedReadDirs { get; set; } = new();

    /// <summary>执行器配置文件自己的路径（里面有站点令牌和业务库密码），始终禁止读取。</summary>
    [JsonIgnore]
    public string? ConfigFile { get; private set; }

    /// <summary>文件默认编码：utf-8 或 gbk（中文 Windows 上的老程序常用 gbk）。</summary>
    public string FileEncoding { get; set; } = "utf-8";

    /// <summary>设备台账文件，相对路径按配置文件所在目录解析。</summary>
    public string InventoryFile { get; set; } = "devices.json";

    /// <summary>
    /// 产品版本文件：读取第一行作为现场版本号，连接云端时上报，云端据此找到对应版本的源码。
    /// 和 <see cref="ProductVersionAssembly"/> 二选一，都不配置则不上报。
    /// </summary>
    public string? ProductVersionFile { get; set; }

    /// <summary>产品主程序（exe 或 dll）的路径，读取其中的产品版本号上报。</summary>
    public string? ProductVersionAssembly { get; set; }

    /// <summary>现场业务库。只读账号是推荐做法，但不强制（见 docs/adr/0007）。</summary>
    public List<DatabaseOptions> Databases { get; set; } = new();

    /// <summary>
    /// 是否自动发现本机 SQL Server 的库（仅 Windows），用执行器自己的 Windows 账号连接，不需要密码。
    /// 默认开启，让没配 databases 的站点也能查库；不想让 agent 查本机库时设为 false。
    /// </summary>
    public bool AutoDiscoverDatabases { get; set; } = true;

    /// <summary>
    /// 是否允许 agent 自己指定数据库连接（db_schema / db_query 的 type + connection）。
    /// agent 自己找到数据库和产品配置文件，密码用 {from:文件#键} 引用，由执行器在现场替换；
    /// 连接目标只能是本机、台账设备或内网地址，引用的文件和 read_file 受同样的限制。设为 false 时只能查 databases 里的库。
    /// </summary>
    public bool AllowAgentDbConnect { get; set; } = true;

    /// <summary>单次工具输出的最大字符数，超出部分截断后再上传。</summary>
    public int MaxOutputChars { get; set; } = 8000;

    /// <summary>执行系统命令的超时时间。</summary>
    public int CommandTimeoutSeconds { get; set; } = 20;

    /// <summary>对同一台设备两次 Modbus 读取之间的最小间隔，防止压垮弱设备。</summary>
    public int ModbusMinIntervalMs { get; set; } = 1000;

    /// <summary>本地审计日志文件（每行一条 JSON）。</summary>
    public string AuditLogFile { get; set; } = "audit.log";

    /// <summary>同时执行的工具调用上限。</summary>
    public int MaxConcurrentCalls { get; set; } = 4;

    /// <summary>额外的脱敏规则（正则 + 替换文本），在内置规则之后执行。</summary>
    public List<RedactionRule> ExtraRedactions { get; set; } = new();

    /// <summary>
    /// 是否允许变更（启动、停止、重启服务）。变更都要运维在 Web 端确认后才会下发（见 docs/adr/0010）。
    /// 默认允许；不想让这台服务器上发生任何变更时设为 false。
    /// </summary>
    public bool AllowChanges { get; set; } = true;

    /// <summary>启动、停止、重启服务的超时时间。</summary>
    public int ChangeTimeoutSeconds { get; set; } = 120;

    /// <summary>
    /// 是否提供 run_command（运维确认后执行任意命令，见 docs/adr/0012）。只在 AllowChanges 为 true 时生效。
    /// 默认允许；只想放开启停服务、不想放开任意命令时设为 false。
    /// </summary>
    public bool AllowShell { get; set; } = true;

    [JsonIgnore]
    public string BaseDir { get; private set; } = AppContext.BaseDirectory;

    public string Resolve(string path) => Path.IsPathRooted(path) ? path : Path.Combine(BaseDir, path);

    public static ExecutorOptions Load(string path)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("找不到执行器配置文件", path);
        }

        var options = JsonSerializer.Deserialize<ExecutorOptions>(File.ReadAllText(path), ProtocolJson.Options)
            ?? throw new InvalidDataException("执行器配置文件为空");
        options.BaseDir = Path.GetDirectoryName(Path.GetFullPath(path)) ?? AppContext.BaseDirectory;
        options.ConfigFile = Path.GetFullPath(path);

        if (string.IsNullOrWhiteSpace(options.SiteId) || string.IsNullOrWhiteSpace(options.Token))
        {
            throw new InvalidDataException("执行器配置缺少 siteId 或 token");
        }

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (DatabaseOptions db in options.Databases)
        {
            if (string.IsNullOrWhiteSpace(db.Id) || !ids.Add(db.Id))
            {
                throw new InvalidDataException($"databases 里的 id 为空或重复：“{db.Id}”");
            }
        }

        return options;
    }
}

public sealed class RedactionRule
{
    public string Pattern { get; set; } = "";
    public string Replacement { get; set; } = "***";
}

/// <summary>一个现场业务库。连接串（含密码）只保存在现场，不会上传。</summary>
public sealed class DatabaseOptions
{
    /// <summary>给 agent 用的库标识，例如 main、mes。</summary>
    public string Id { get; set; } = "";

    /// <summary>sqlserver / mysql / postgresql / dm（达梦）/ kingbase（人大金仓）。</summary>
    public string Type { get; set; } = "";

    /// <summary>
    /// 连接串（ADO.NET 或 JDBC URL）。可以用 {from:文件路径#键} 引用产品配置文件里的值，
    /// 不用在这里再抄一遍账号密码，现场改了密码也会跟着生效。
    /// </summary>
    public string ConnectionString { get; set; } = "";

    /// <summary>连接串里的引用已经替换过（agent 指定的连接），连接时不再替换。</summary>
    [JsonIgnore]
    public bool ConnectionStringResolved { get; init; }

    /// <summary>给 agent 看的说明：这是哪个系统的库、主要存什么。</summary>
    public string Description { get; set; } = "";

    /// <summary>连接用的是不是只读账号。只用于提示，执行器不会因为它改变行为。</summary>
    public bool ReadOnlyAccount { get; set; } = true;

    /// <summary>禁止查询的表（不区分大小写，可以写 schema.table 或只写表名）。</summary>
    public List<string> DeniedTables { get; set; } = new();

    public int CommandTimeoutSeconds { get; set; } = 30;

    /// <summary>
    /// 驱动程序集路径。人大金仓必须配置（厂商提供的 Kdbndp.dll）；其他类型留空则使用内置驱动。
    /// </summary>
    public string? ProviderAssembly { get; set; }

    /// <summary>驱动的 DbProviderFactory 类型全名，例如 Kdbndp.KdbndpFactory。</summary>
    public string? ProviderFactoryType { get; set; }

    /// <summary>研发预先写好的查询模板，agent 只能选模板、填参数。</summary>
    public List<QueryTemplate> Templates { get; set; } = new();
}

public sealed class QueryTemplate
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";

    /// <summary>参数化 SQL，参数占位符的写法按该数据库的驱动来（例如 @car_no）。</summary>
    public string Sql { get; set; } = "";

    public List<TemplateParameter> Parameters { get; set; } = new();
}

public sealed class TemplateParameter
{
    /// <summary>参数名，和 SQL 里的占位符完全一致，例如 @car_no。</summary>
    public string Name { get; set; } = "";

    public string Description { get; set; } = "";
}
