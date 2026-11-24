using System.Text;
using System.Text.Json.Nodes;

namespace RemoteOps.Executor.Tools;

public sealed class ListFilesTool(ExecutorContext ctx) : ToolBase(
    "list_files",
    "不传 dir 时，返回这台机器的盘符和常见的程序、日志位置；传入 dir 时列出它的子目录和最近修改的文件（含两级子目录，按修改时间倒序）。" +
    "不知道产品装在哪里时，从这里开始找。",
    Schema.Object(new Prop("dir", "string", "要列出的目录（可选）")))
{
    /// <summary>常见的程序和日志位置，只列出机器上实际存在的。</summary>
    private static readonly string[] CommonPlaces = OperatingSystem.IsWindows()
        ? new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            @"C:\inetpub\logs\LogFiles",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Logs"),
        }
        : new[] { "/opt", "/srv", "/usr/local", "/var/log", "/var/lib", "/home", "/data", "/app" };

    public override Task<string> ExecuteAsync(JsonObject args, CancellationToken ct)
    {
        string? dir = Args.Str(args, "dir");
        if (dir is null)
        {
            return Task.FromResult(Overview());
        }

        string full = ctx.ReadDirs.Check(dir);
        if (!Directory.Exists(full))
        {
            throw new ToolException($"目录不存在：{full}");
        }

        var sb = new StringBuilder();
        List<string> subdirs = new DirectoryInfo(full)
            .EnumerateDirectories("*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System })
            .Select(d => d.FullName)
            .Where(ctx.ReadDirs.IsAllowed)
            .Order(StringComparer.OrdinalIgnoreCase)
            .Take(80)
            .ToList();
        if (subdirs.Count > 0)
        {
            sb.AppendLine($"子目录（{subdirs.Count} 个{(subdirs.Count == 80 ? "，只显示前 80 个" : "")}）：");
            foreach (string d in subdirs)
            {
                sb.AppendLine("  " + d + Path.DirectorySeparatorChar);
            }

            sb.AppendLine();
        }

        var enumeration = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            MaxRecursionDepth = 2,
            IgnoreInaccessible = true,
            // 跳过符号链接，也不顺着目录链接递归出允许范围。
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint,
        };
        List<FileInfo> files = new DirectoryInfo(full)
            .EnumerateFiles("*", enumeration)
            .Take(5000)
            .OrderByDescending(f => f.LastWriteTime)
            .Where(f => ctx.ReadDirs.IsAllowed(f.FullName)) // 黑名单里的文件（私钥、凭据等）不列出
            .Take(60)
            .ToList();

        if (files.Count == 0)
        {
            sb.AppendLine($"目录 {full} 及两级子目录下没有文件。");
            return Task.FromResult(sb.ToString());
        }

        sb.AppendLine("最近修改的文件：");
        sb.AppendLine("修改时间             大小        路径");
        foreach (FileInfo f in files)
        {
            sb.AppendLine($"{f.LastWriteTime:yyyy-MM-dd HH:mm:ss}  {FormatSize(f.Length),10}  {f.FullName}");
        }

        return Task.FromResult(sb.ToString());
    }

    private string Overview()
    {
        var sb = new StringBuilder();
        if (ctx.ReadDirs.Roots.Count > 0)
        {
            sb.AppendLine("现场只允许读取这些目录（executor.json 的 allowedReadDirs）：");
            foreach (string root in ctx.ReadDirs.Roots)
            {
                sb.AppendLine("  " + root);
            }

            return sb.ToString();
        }

        sb.AppendLine("可以读取这台机器上的文件（密码、密钥、凭据等敏感文件除外）。");
        sb.AppendLine("磁盘：");
        foreach (DriveInfo d in DriveInfo.GetDrives().Where(d => d.IsReady && d.DriveType is DriveType.Fixed or DriveType.Network))
        {
            string space = $"剩余 {FormatSize(d.AvailableFreeSpace)} / 共 {FormatSize(d.TotalSize)}";
            sb.AppendLine($"  {d.RootDirectory.FullName}  {space}");
        }

        sb.AppendLine("常见的程序和日志位置：");
        foreach (string p in CommonPlaces.Where(p => p.Length > 0 && Directory.Exists(p)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            sb.AppendLine("  " + p);
        }

        sb.AppendLine("找产品的日志和配置时，可以先用 list_services / service_status 看服务的可执行文件路径，再列出它所在的目录。");
        return sb.ToString();
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        >= 1024L * 1024 * 1024 => $"{bytes / 1024.0 / 1024 / 1024:F1}GB",
        >= 1024L * 1024 => $"{bytes / 1024.0 / 1024:F1}MB",
        >= 1024 => $"{bytes / 1024.0:F1}KB",
        _ => $"{bytes}B",
    };
}

public sealed class ReadFileTool(ExecutorContext ctx) : ToolBase(
    "read_file",
    "读取允许目录内的文本文件（日志、配置文件等）。数据库数据文件请用数据库查询工具。三种用法：" +
    "1) 只给 path：返回文件末尾 lines 行，适合看日志；" +
    "2) 给 start_line：从该行开始返回 lines 行（带行号），读配置文件时用 start_line=1；" +
    "3) 给 keyword：在文件末尾 20MB 内搜索包含关键字的行，返回最后 lines 条匹配。",
    Schema.Object(
        new Prop("path", "string", "文件的完整路径，可先用 list_files 查到", Required: true),
        new Prop("lines", "integer", "返回行数，默认 100，最多 500"),
        new Prop("start_line", "integer", "从第几行开始读（从 1 开始，可选）"),
        new Prop("keyword", "string", "要搜索的关键字（可选，不区分大小写），例如 ERROR、Exception、timeout"),
        new Prop("encoding", "string", "无 BOM 时使用的文件编码（可选），不传则使用执行器配置的默认编码",
            Enum: new[] { "utf-8", "gbk", "utf-16le", "utf-16be" })))
{
    private const long PlainTailBytes = 2L * 1024 * 1024;
    private const long SearchTailBytes = 20L * 1024 * 1024;
    private static readonly Encoding[] BomEncodings =
        [Encoding.UTF32, new UTF32Encoding(bigEndian: true, byteOrderMark: true), Encoding.UTF8, Encoding.Unicode, Encoding.BigEndianUnicode];
    private static readonly HashSet<string> SqlDataExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".mdf", ".ndf", ".ldf" };

    public override async Task<string> ExecuteAsync(JsonObject args, CancellationToken ct)
    {
        string full = ctx.ReadDirs.Check(Args.Required(args, "path"));
        int lines = Args.Int(args, "lines", 100, 1, 500);
        int? startLine = Args.OptionalInt(args, "start_line", 1, int.MaxValue);
        string? keyword = Args.Str(args, "keyword");
        Encoding encoding = Args.OneOf(args, "encoding", "default", "default", "utf-8", "gbk", "utf-16le", "utf-16be") switch
        {
            "utf-8" => Encoding.UTF8,
            "gbk" => Encoding.GetEncoding("gbk"),
            "utf-16le" => Encoding.Unicode,
            "utf-16be" => Encoding.BigEndianUnicode,
            _ => ctx.FileEncoding,
        };

        var info = new FileInfo(full);
        if (!info.Exists)
        {
            throw new ToolException($"文件不存在：{full}");
        }

        if (SqlDataExtensions.Contains(info.Extension))
        {
            throw new ToolException($"这是 SQL Server 二进制文件，不能用 read_file 读取内容：{full}。请用 list_files 查看文件信息，或用数据库查询工具查询数据。");
        }

        var sb = new StringBuilder();
        sb.AppendLine($"文件：{full}（大小 {Math.Max(1, info.Length / 1024)}KB，最后修改 {info.LastWriteTime:yyyy-MM-dd HH:mm:ss}）");

        if (startLine is int from && keyword is null)
        {
            await ReadRangeAsync(full, encoding, from, lines, sb, ct);
            return sb.ToString();
        }

        List<string> all = await ReadTailLinesAsync(full, encoding, keyword is null ? PlainTailBytes : SearchTailBytes, ct);
        if (keyword is null)
        {
            List<string> tail = all.TakeLast(lines).ToList();
            sb.AppendLine($"最后 {tail.Count} 行：");
            foreach (string line in tail)
            {
                sb.AppendLine(line);
            }
        }
        else
        {
            List<string> matches = all.Where(l => l.Contains(keyword, StringComparison.OrdinalIgnoreCase)).ToList();
            List<string> shown = matches.TakeLast(lines).ToList();
            sb.AppendLine($"在文件末尾 {Math.Min(info.Length, SearchTailBytes) / 1024}KB 内找到 {matches.Count} 行包含“{keyword}”，显示最后 {shown.Count} 行：");
            foreach (string line in shown)
            {
                sb.AppendLine(line);
            }
        }

        return sb.ToString();
    }

    /// <summary>从头顺序读取，只保留 [from, from + count) 行，读够就停，大文件也不会全部读入内存。</summary>
    private static async Task ReadRangeAsync(string path, Encoding encoding, int from, int count, StringBuilder sb, CancellationToken ct)
    {
        using var reader = new StreamReader(
            new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), encoding);
        int lineNo = 0;
        int shown = 0;
        bool more = false;
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            EnsureText(line);
            lineNo++;
            if (lineNo < from)
            {
                continue;
            }

            if (shown == count)
            {
                more = true;
                break;
            }

            sb.Append(lineNo.ToString().PadLeft(6)).Append("  ").AppendLine(line);
            shown++;
        }

        if (shown == 0)
        {
            sb.AppendLine($"文件只有 {lineNo} 行，没有第 {from} 行。");
        }
        else if (more)
        {
            sb.AppendLine($"……（后面还有内容，可以用 start_line={from + count} 继续读）");
        }
        else
        {
            sb.AppendLine("（已到文件末尾）");
        }
    }

    private static async Task<List<string>> ReadTailLinesAsync(string path, Encoding encoding, long maxBytes, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var prefix = new byte[4];
        int prefixLength = await stream.ReadAtLeastAsync(prefix, prefix.Length, false, ct);
        long length = stream.Length;
        prefixLength = (int)Math.Min(prefixLength, length);
        int bomLength = 0;
        foreach (Encoding candidate in BomEncodings)
        {
            if (prefix.AsSpan(0, prefixLength).StartsWith(candidate.Preamble))
            {
                encoding = candidate;
                bomLength = candidate.Preamble.Length;
                break;
            }
        }

        int codeUnitBytes = encoding.CodePage switch
        {
            1200 or 1201 => 2,   // UTF-16
            12000 or 12001 => 4, // UTF-32
            _ => 1,
        };
        long start = Math.Max(bomLength, length - maxBytes);
        start -= (start - bomLength) % codeUnitBytes;
        stream.Seek(start, SeekOrigin.Begin);

        var buffer = new byte[length - start];
        int read = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, ct);

        string decoded = encoding.GetString(buffer, 0, read);
        EnsureText(decoded);
        List<string> all = decoded
            .Split('\n')
            .Select(l => l.TrimEnd('\r'))
            .ToList();
        if (start > bomLength && all.Count > 0)
        {
            all.RemoveAt(0); // 从文件中间开始读，第一行可能不完整。
        }

        if (all.Count > 0 && all[^1].Length == 0)
        {
            all.RemoveAt(all.Count - 1); // 文件以换行结尾时，最后会多出一个空行。
        }

        return all;
    }

    private static void EnsureText(string decoded)
    {
        if (decoded.Contains('\0'))
        {
            throw new ToolException("解码结果含有 NUL 字符，文件可能是二进制，或需要指定正确的文本编码。");
        }
    }
}
