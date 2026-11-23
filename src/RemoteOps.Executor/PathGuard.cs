using System.Text.RegularExpressions;

namespace RemoteOps.Executor;

/// <summary>
/// 决定 read_file / list_files 和连接串引用 {from:文件#键} 能读哪些文件。
///
/// 默认可以读整台机器：现场的日志、配置散落在各处，事先让运维列出目录太死板（docs/adr/0008）。
/// 始终拒绝一份内置的敏感路径黑名单（密码库、SSH 和私钥、凭据、浏览器配置等），现场可以用 deniedReadDirs 追加；
/// 读到的内容上传前还会脱敏，作为兜底。要求严格的站点可以配置 allowedReadDirs，只允许读这些目录。
///
/// 符号链接和 junction：黑名单同时检查原路径和顺着链接解析后的真实路径，防止通过链接绕过；
/// 配置了 allowedReadDirs 时，允许目录以下的任何一级是链接都拒绝（否则 /var/log/x -> /etc 就能读到范围外的文件）。
/// </summary>
public sealed class PathGuard
{
    private static readonly StringComparison Cmp =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>任何位置出现这些连续的目录名就拒绝（不区分大小写）。</summary>
    private static readonly string[][] DeniedSegments =
    {
        new[] { ".ssh" }, new[] { ".gnupg" }, new[] { ".aws" }, new[] { ".kube" }, new[] { ".docker" },
        new[] { ".mozilla" }, new[] { ".config", "google-chrome" }, new[] { ".config", "chromium" },
        new[] { "AppData", "Roaming", "Microsoft", "Credentials" },
        new[] { "AppData", "Local", "Microsoft", "Credentials" },
        new[] { "AppData", "Roaming", "Microsoft", "Protect" },
        new[] { "AppData", "Roaming", "Microsoft", "Crypto" },
        new[] { "AppData", "Roaming", "Microsoft", "SystemCertificates" },
        new[] { "AppData", "Local", "Google", "Chrome", "User Data" },
        new[] { "AppData", "Local", "Microsoft", "Edge", "User Data" },
        new[] { "AppData", "Roaming", "Mozilla", "Firefox" },
    };

    /// <summary>任何位置的这些文件名都拒绝：私钥、证书、密钥库、凭据文件（* 匹配任意字符，不区分大小写）。</summary>
    private static readonly string[] DeniedFileNames =
    {
        "*.pem", "*.key", "*.pfx", "*.p12", "*.jks", "*.keystore", "*.ppk", "*.kdbx",
        "id_rsa*", "id_dsa*", "id_ecdsa*", "id_ed25519*",
        ".pgpass", ".netrc", ".git-credentials", ".my.cnf",
        "shadow", "shadow-", "gshadow", "gshadow-", "shadow.bak", "gshadow.bak",
    };

    private readonly List<string> _roots;
    private readonly List<string> _deniedPrefixes;
    private readonly List<Regex> _deniedFileNames;

    public PathGuard(IEnumerable<string> allowedRoots, IEnumerable<string>? deniedRoots = null)
    {
        _roots = Normalize(allowedRoots);
        _deniedPrefixes = Normalize(BuiltinDeniedPrefixes().Concat(deniedRoots ?? Array.Empty<string>()));
        _deniedFileNames = DeniedFileNames.Select(GlobToRegex).ToList();
    }

    /// <summary>配置的允许目录。为空表示可以读整台机器（黑名单除外）。</summary>
    public IReadOnlyList<string> Roots => _roots;

    public string Check(string path)
    {
        string full = Path.GetFullPath(path);
        if (_roots.Count > 0)
        {
            string root = _roots.FirstOrDefault(r => full.Equals(r, Cmp) || full.StartsWith(r + Path.DirectorySeparatorChar, Cmp))
                ?? throw new ToolException($"路径不在允许读取的目录内：{path}。可以先调用 list_files 查看允许的目录。");
            RejectLinksBelow(root, full);
        }

        // 原路径和真实路径都要过黑名单：C:\logs\keys -> C:\Users\x\.ssh 这样的链接不能绕过去。
        string real = RealPath(full);
        if (IsDenied(full) || IsDenied(real))
        {
            throw new ToolException($"出于安全考虑，不读取敏感文件或目录（密码、密钥、凭据等）：{path}");
        }

        return full;
    }

    /// <summary>不抛异常的版本，list_files 用它过滤掉不该列出的文件。</summary>
    public bool IsAllowed(string path)
    {
        try
        {
            Check(path);
            return true;
        }
        catch (ToolException)
        {
            return false;
        }
    }

    private bool IsDenied(string full)
    {
        if (_deniedPrefixes.Any(p => full.Equals(p, Cmp) || full.StartsWith(p + Path.DirectorySeparatorChar, Cmp)))
        {
            return true;
        }

        string[] segments = full.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
        foreach (string[] pattern in DeniedSegments)
        {
            for (int i = 0; i + pattern.Length <= segments.Length; i++)
            {
                if (pattern.Select((p, k) => string.Equals(p, segments[i + k], StringComparison.OrdinalIgnoreCase)).All(x => x))
                {
                    return true;
                }
            }
        }

        // /proc/<pid>/environ、mem 等：进程的环境变量里常有密码。
        if (!OperatingSystem.IsWindows() && Regex.IsMatch(full, @"^/proc/[^/]+/(environ|mem|maps|cmdline)$"))
        {
            return true;
        }

        string name = Path.GetFileName(full);
        return name.Length > 0 && _deniedFileNames.Any(r => r.IsMatch(name));
    }

    /// <summary>按平台内置的敏感目录。</summary>
    private static IEnumerable<string> BuiltinDeniedPrefixes()
    {
        if (OperatingSystem.IsWindows())
        {
            string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            if (windows.Length > 0)
            {
                yield return Path.Combine(windows, "System32", "config"); // SAM、SYSTEM、SECURITY 注册表文件
                yield return Path.Combine(windows, "repair");
                yield return Path.Combine(windows, "System32", "Microsoft", "Protect");
            }

            if (programData.Length > 0)
            {
                yield return Path.Combine(programData, "Microsoft", "Crypto"); // 机器证书的私钥
            }

            yield break;
        }

        foreach (string p in new[]
                 {
                     "/etc/shadow", "/etc/shadow-", "/etc/gshadow", "/etc/gshadow-", "/etc/sudoers.d", "/etc/ssl/private",
                     "/etc/ssh", "/root/.ssh", "/proc/kcore", "/var/lib/sss", "/var/lib/krb5kdc", "/etc/krb5.keytab",
                 })
        {
            yield return p;
        }
    }

    /// <summary>顺着路径上每一级的符号链接 / junction 解析出真实路径；解析失败（循环链接等）时按原路径处理。</summary>
    private static string RealPath(string full)
    {
        try
        {
            string? root = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(root))
            {
                return full;
            }

            string current = root;
            foreach (string segment in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, segment);
                FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
                if (info.LinkTarget is not null)
                {
                    current = info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? current;
                }
            }

            return Path.GetFullPath(current);
        }
        catch (IOException)
        {
            throw new ToolException($"无法解析路径上的链接：{full}");
        }
    }

    private static void RejectLinksBelow(string root, string full)
    {
        for (string? current = full;
             current is not null && current.Length > root.Length;
             current = Path.GetDirectoryName(current))
        {
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (info.Exists && info.LinkTarget is not null)
            {
                throw new ToolException($"出于安全考虑，不访问符号链接（或 junction）：{current}");
            }
        }
    }

    private static List<string> Normalize(IEnumerable<string> paths) => paths
        .Where(r => !string.IsNullOrWhiteSpace(r))
        .Select(r => Path.TrimEndingDirectorySeparator(Path.GetFullPath(r)))
        .ToList();

    private static Regex GlobToRegex(string glob) =>
        new("^" + Regex.Escape(glob).Replace(@"\*", ".*") + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}
