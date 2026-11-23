using System.Data.Common;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace RemoteOps.Executor.Tools;

/// <summary>
/// 组装业务库连接串，并替换其中的引用 {from:文件路径#键}：执行器在现场读产品配置文件，把引用换成真实的值。
/// agent 读配置文件时密码已被脱敏，它只能写引用；真实的密码只在执行器本地使用，不经过 agent 和云端。
/// 每次连接都重新读文件，现场改了密码也能跟着生效。
///
/// 支持的文件：.json（appsettings.json，键用 : 或 . 分隔）、.config / .xml（web.config 的 connectionStrings 和 appSettings）、
/// .yml / .yaml（Spring 的 application.yml，键用 . 分隔）、其他文本文件按 key=value 或 key: value 读（.properties、.ini、.env）。
/// 替换后的连接串可以是 ADO.NET 连接串，也可以是 JDBC URL（Java 产品），后者按库类型转换成 ADO.NET 连接串。
/// </summary>
public static class ConnectionStringReader
{
    private static readonly Regex Reference = new(@"\{from:(?<file>[^{}]+?)#(?<key>[^{}#]+)\}", RegexOptions.Compiled);

    /// <summary>
    /// 组装连接串。connection、user、password 里都可以有引用；connection 替换后是 JDBC URL 时转换成 ADO.NET 连接串。
    /// checkPath 决定引用的文件能不能读，并返回完整路径：agent 指定的连接只能引用允许读取的目录内的文件。
    /// </summary>
    public static string Build(string type, string connection, string? user, string? password, Func<string, string> checkPath)
    {
        string value = ExpandReferences(connection, checkPath).Trim();
        string? u = user is null ? null : ExpandReferences(user, checkPath);
        string? p = password is null ? null : ExpandReferences(password, checkPath);
        return value.StartsWith("jdbc:", StringComparison.OrdinalIgnoreCase)
            ? FromJdbc(type, value, u, p)
            : WithCredentials(type, value, u, p);
    }

    /// <summary>
    /// 把 {from:文件路径#键} 换成文件里该键的值。报错信息只带文件和键，不带任何值。
    /// 整段就是一个引用时原样替换；嵌在连接串里时按连接串的规则加引号（密码里可能有 ; 和引号），嵌在 JDBC URL 里时做 URL 编码。
    /// </summary>
    public static string ExpandReferences(string text, Func<string, string> checkPath)
    {
        bool whole = Reference.Match(text.Trim()) is { Success: true } only && only.Length == text.Trim().Length;
        bool jdbc = text.TrimStart().StartsWith("jdbc:", StringComparison.OrdinalIgnoreCase);
        string value = ExpandRaw(text, checkPath, v => whole ? v : jdbc ? Uri.EscapeDataString(v) : QuoteValue(v));
        return value;
    }

    /// <summary>按 ADO.NET 连接串的规则给值加引号：含 ; = 引号或首尾空白时才加。</summary>
    private static string QuoteValue(string v)
    {
        if (v.IndexOfAny(new[] { ';', '=', '"', '\'' }) < 0 && v.Trim() == v)
        {
            return v;
        }

        if (!v.Contains('"'))
        {
            return "\"" + v + "\"";
        }

        return v.Contains('\'') ? "\"" + v.Replace("\"", "\"\"") + "\"" : "'" + v + "'";
    }

    private static string ExpandRaw(string text, Func<string, string> checkPath, Func<string, string> encode)
    {
        var cache = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        return Reference.Replace(text, m =>
        {
            string path = checkPath(m.Groups["file"].Value.Trim());
            string key = m.Groups["key"].Value.Trim();
            if (!cache.TryGetValue(path, out Dictionary<string, string>? values))
            {
                if (!File.Exists(path))
                {
                    throw new ToolException($"引用的配置文件不存在：{path}");
                }

                try
                {
                    values = ReadAll(path);
                }
                catch (Exception ex) when (ex is not ToolException)
                {
                    throw new ToolException($"无法解析配置文件 {path}（{ex.GetType().Name}）。");
                }

                cache[path] = values;
            }

            string value = Get(values, key) ?? throw new ToolException($"在 {path} 里找不到键“{key}”。");
            if (Regex.IsMatch(value, @"^\s*ENC\(", RegexOptions.IgnoreCase))
            {
                throw new ToolException($"{path} 里“{key}”的值是加密的（ENC(...)），执行器无法解密。请让运维在 executor.json 的 databases 里配置这个库。");
            }

            return encode(value);
        });
    }

    /// <summary>读出文件里所有的「键路径 → 值」，键不区分大小写。</summary>
    public static Dictionary<string, string> ReadAll(string path)
    {
        string text = File.ReadAllText(path, Encoding.UTF8);
        string ext = Path.GetExtension(path).ToLowerInvariant();
        Dictionary<string, string> values = ext switch
        {
            ".json" => ReadJson(text),
            ".config" or ".xml" => ReadXml(text),
            ".yml" or ".yaml" => ReadYaml(text),
            _ => ReadKeyValue(text),
        };

        foreach (string key in values.Keys.ToList())
        {
            values[key] = ExpandPlaceholder(values[key]);
        }

        return values;
    }

    /// <summary>键可以用 : 或 . 分隔层级（appsettings 习惯用 :，Spring 习惯用 .），两种写法都试。</summary>
    private static string? Get(Dictionary<string, string> values, string key) =>
        values.TryGetValue(key, out string? v) ? v
        : values.TryGetValue(key.Replace(':', '.'), out v) ? v
        : values.TryGetValue(key.Replace('.', ':'), out v) ? v
        : null;

    private static Dictionary<string, string> ReadJson(string text)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        JsonNode? root = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        });
        Walk(root, "");
        return values;

        void Walk(JsonNode? node, string prefix)
        {
            switch (node)
            {
                case JsonObject obj:
                    foreach ((string k, JsonNode? child) in obj)
                    {
                        Walk(child, prefix.Length == 0 ? k : $"{prefix}:{k}");
                    }

                    break;
                case JsonArray arr:
                    for (int i = 0; i < arr.Count; i++)
                    {
                        Walk(arr[i], $"{prefix}:{i}");
                    }

                    break;
                case JsonValue v:
                    values[prefix] = v.TryGetValue(out string? s) ? s : v.ToJsonString();
                    break;
            }
        }
    }

    /// <summary>web.config / app.config：connectionStrings 按 name 取 connectionString，appSettings 按 key 取 value。</summary>
    private static Dictionary<string, string> ReadXml(string text)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        XDocument doc = XDocument.Parse(text);
        foreach (XElement e in doc.Descendants())
        {
            string? name = e.Attribute("name")?.Value;
            string? connectionString = e.Attribute("connectionString")?.Value;
            if (name is not null && connectionString is not null)
            {
                values[name] = connectionString;
            }

            string? key = e.Attribute("key")?.Value;
            string? value = e.Attribute("value")?.Value;
            if (key is not null && value is not null)
            {
                values.TryAdd(key, value);
            }
        }

        return values;
    }

    /// <summary>极简 YAML：只认「键: 标量值」和缩进表示的层级，够读 Spring 的数据源配置。</summary>
    private static Dictionary<string, string> ReadYaml(string text)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var stack = new List<(int Indent, string Key)>();
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            Match m = Regex.Match(line, @"^(\s*)([^\s#:\-][^:#]*?)\s*:(?:\s+(.*))?$");
            if (!m.Success)
            {
                continue;
            }

            int indent = m.Groups[1].Value.Length;
            string key = m.Groups[2].Value.Trim().Trim('"', '\'');
            while (stack.Count > 0 && stack[^1].Indent >= indent)
            {
                stack.RemoveAt(stack.Count - 1);
            }

            string path = string.Join('.', stack.Select(s => s.Key).Append(key));
            string value = StripYamlComment(m.Groups[3].Value).Trim();
            if (value.Length == 0)
            {
                stack.Add((indent, key));
            }
            else
            {
                values[path] = Unquote(value);
            }
        }

        return values;
    }

    /// <summary>.properties、.ini、.env：每行 key=value 或 key: value，# 和 ; 开头是注释。</summary>
    private static Dictionary<string, string> ReadKeyValue(string text)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line[0] is '#' or ';' or '!' or '[')
            {
                continue;
            }

            int sep = line.IndexOfAny(new[] { '=', ':' });
            if (sep <= 0)
            {
                continue;
            }

            values[line[..sep].Trim()] = Unquote(line[(sep + 1)..].Trim());
        }

        return values;
    }

    private static string StripYamlComment(string value)
    {
        if (value.StartsWith('"') || value.StartsWith('\''))
        {
            return value;
        }

        int hash = value.IndexOf(" #", StringComparison.Ordinal);
        return hash >= 0 ? value[..hash] : value;
    }

    private static string Unquote(string value) =>
        value.Length >= 2 && (value[0] == '"' && value[^1] == '"' || value[0] == '\'' && value[^1] == '\'')
            ? value[1..^1]
            : value;

    /// <summary>Spring 风格的 ${ENV_NAME:默认值}：用执行器进程的环境变量，没有就用默认值。</summary>
    private static string ExpandPlaceholder(string value)
    {
        Match m = Regex.Match(value, @"^\$\{([A-Za-z0-9_.\-]+)(?::([^}]*))?\}$");
        if (!m.Success)
        {
            return value;
        }

        return Environment.GetEnvironmentVariable(m.Groups[1].Value)
            ?? Environment.GetEnvironmentVariable(m.Groups[1].Value.Replace('.', '_').ToUpperInvariant())
            ?? (m.Groups[2].Success ? m.Groups[2].Value : value);
    }

    /// <summary>ADO.NET 连接串里没有账号密码、但配置了 userKey / passwordKey 时补上。</summary>
    public static string WithCredentials(string type, string connectionString, string? user, string? password)
    {
        if (user is null && password is null)
        {
            return connectionString;
        }

        var b = new DbConnectionStringBuilder { ConnectionString = connectionString };
        if (user is not null)
        {
            b["User ID"] = user;
        }

        if (password is not null)
        {
            b[type.Equals("dm", StringComparison.OrdinalIgnoreCase) ? "PWD" : "Password"] = password;
        }

        return b.ConnectionString;
    }

    /// <summary>
    /// 把 JDBC URL 转成对应驱动的 ADO.NET 连接串。只取第一个主机；URL 里的其他参数（时区、编码等）对只读查询无关，丢弃。
    /// </summary>
    public static string FromJdbc(string type, string url, string? user, string? password)
    {
        Match m = Regex.Match(url, @"^jdbc:(?:jtds:)?(?<sub>[a-z0-9]+)://(?<rest>.*)$", RegexOptions.IgnoreCase);
        if (!m.Success)
        {
            throw new ToolException("无法识别的 JDBC URL 格式。");
        }

        string rest = m.Groups["rest"].Value;
        Dictionary<string, string> query = ParseJdbcParams(rest);
        user ??= Pick(query, "user", "username");
        password ??= Pick(query, "password");

        // jdbc:sqlserver://host[\instance][:port];databaseName=x —— 参数用分号分隔。
        // jdbc:mysql://host:port/db?a=b、jdbc:dm://host:port/SCHEMA —— 路径是库名（达梦是模式名）。
        string hostPart = Regex.Match(rest, @"^[^/;?]*").Value.Split(',')[0];
        string pathPart = Regex.Match(rest, @"^[^/;?]*/(?<db>[^;?]*)").Groups["db"].Value;
        string database = pathPart.Length > 0 ? pathPart : Pick(query, "databaseName", "database") ?? "";

        string host = hostPart;
        string? port = null;
        Match hp = Regex.Match(hostPart, @"^(?<host>\[[^\]]+\]|[^:]+)(?::(?<port>\d+))?$");
        if (hp.Success)
        {
            host = hp.Groups["host"].Value.Trim('[', ']');
            port = hp.Groups["port"].Success ? hp.Groups["port"].Value : null;
        }

        var b = new DbConnectionStringBuilder();
        switch (type.ToLowerInvariant())
        {
            case "sqlserver":
                b["Data Source"] = port is null ? host : $"{host},{port}";
                if (database.Length > 0)
                {
                    b["Initial Catalog"] = database;
                }

                if (user is null)
                {
                    b["Integrated Security"] = "True";
                }

                b["TrustServerCertificate"] = "True";
                break;
            case "mysql":
            case "postgresql":
            case "kingbase":
                b["Server"] = host;
                b["Port"] = port ?? (type.Equals("mysql", StringComparison.OrdinalIgnoreCase) ? "3306"
                    : type.Equals("kingbase", StringComparison.OrdinalIgnoreCase) ? "54321" : "5432");
                if (database.Length > 0)
                {
                    b["Database"] = database;
                }

                break;
            case "dm":
                b["Server"] = host;
                b["Port"] = port ?? "5236";
                if (database.Length > 0)
                {
                    b["Schema"] = database;
                }

                break;
            default:
                throw new ToolException($"不支持的数据库类型“{type}”。");
        }

        if (user is not null)
        {
            b["User ID"] = user;
        }

        if (password is not null)
        {
            b[type.Equals("dm", StringComparison.OrdinalIgnoreCase) ? "PWD" : "Password"] = password;
        }

        return b.ConnectionString;
    }

    private static Dictionary<string, string> ParseJdbcParams(string rest)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int start = rest.IndexOfAny(new[] { '?', ';' });
        if (start < 0)
        {
            return values;
        }

        foreach (string pair in rest[(start + 1)..].Split(new[] { '&', ';' }, StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            if (eq > 0)
            {
                values[pair[..eq].Trim()] = Uri.UnescapeDataString(pair[(eq + 1)..].Trim());
            }
        }

        return values;
    }

    private static string? Pick(Dictionary<string, string> values, params string[] keys)
    {
        foreach (string key in keys)
        {
            if (values.TryGetValue(key, out string? v) && v.Length > 0)
            {
                return v;
            }
        }

        return null;
    }
}
