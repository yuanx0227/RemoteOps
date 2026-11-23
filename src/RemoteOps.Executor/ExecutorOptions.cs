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

    /// <summary>允许 agent 读取的目录（日志目录、配置目录）。不在这些目录里的文件一律拒绝。</summary>
    public List<string> AllowedReadDirs { get; set; } = new();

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

    public string ConnectionString { get; set; } = "";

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
