using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using RemoteOps.Cloud.Data;

namespace RemoteOps.Cloud.Code;

/// <summary>云端工具：由云端执行、不经过执行器（见 CONTEXT.md）。</summary>
public interface ICloudTool
{
    string Name { get; }

    /// <summary>OpenAI 兼容的 function 定义（type=function）。</summary>
    JsonObject Definition { get; }

    Task<string> ExecuteAsync(JsonObject args, CancellationToken ct);
}

/// <summary>
/// 一次排查里读代码用的工作区：第一次调用代码工具时才拉取快照，同一轮排查里复用。
/// </summary>
public sealed class CodeWorkspace(CodeSnapshotService service, Site site, string? productVersion)
{
    private CodeSnapshot? _snapshot;

    public Site Site { get; } = site;

    public int MaxFileBytes => service.MaxFileBytes;

    public async Task<CodeSnapshot> GetAsync(CancellationToken ct) =>
        _snapshot ??= await service.GetAsync(Site, productVersion, ct);

    public List<ICloudTool> CreateTools() => new()
    {
        new CodeListTool(this),
        new CodeSearchTool(this),
        new CodeReadTool(this),
    };

    /// <summary>把相对路径解析到快照目录内；拒绝 .. 逃逸和任何一级是符号链接的路径。</summary>
    public static string Resolve(CodeSnapshot snapshot, string? relative)
    {
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(snapshot.Root));
        string rel = (relative ?? "").Replace('\\', '/').Trim().TrimStart('/');
        string full = Path.GetFullPath(Path.Combine(root, rel));
        StringComparison cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!full.Equals(root, cmp) && !full.StartsWith(root + Path.DirectorySeparatorChar, cmp))
        {
            throw new CodeException($"路径超出了代码仓库：{relative}");
        }

        for (string? p = full; p is not null && p.Length > root.Length; p = Path.GetDirectoryName(p))
        {
            FileSystemInfo info = Directory.Exists(p) ? new DirectoryInfo(p) : new FileInfo(p);
            if (info.Exists && info.LinkTarget is not null)
            {
                throw new CodeException($"不读取符号链接：{Relative(snapshot, p)}");
            }
        }

        return full;
    }

    public static string Relative(CodeSnapshot snapshot, string full) =>
        Path.GetRelativePath(snapshot.Root, full).Replace('\\', '/');

    /// <summary>先按严格 UTF-8 解码，失败再按 GBK（老项目的源码常见）。含 NUL 字节的视为二进制文件，返回 null。</summary>
    public static string? ReadText(string path, int maxBytes)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length > maxBytes)
        {
            return null;
        }

        byte[] bytes = File.ReadAllBytes(path);
        if (Array.IndexOf(bytes, (byte)0, 0, Math.Min(bytes.Length, 8000)) >= 0)
        {
            return null;
        }

        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes).TrimStart('﻿');
        }
        catch (DecoderFallbackException)
        {
            return Encoding.GetEncoding("gbk").GetString(bytes);
        }
    }

    public static readonly HashSet<string> SkippedDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".svn", ".vs", ".idea", "node_modules", "bin", "obj", "dist", "target", "packages", "__pycache__",
    };
}

internal static class ToolSchema
{
    public static JsonObject Function(string name, string description, JsonObject properties, params string[] required)
    {
        var req = new JsonArray();
        foreach (string r in required)
        {
            req.Add(r);
        }

        return new JsonObject
        {
            ["type"] = "function",
            ["function"] = new JsonObject
            {
                ["name"] = name,
                ["description"] = description,
                ["parameters"] = new JsonObject { ["type"] = "object", ["properties"] = properties, ["required"] = req },
            },
        };
    }

    public static JsonObject Prop(string type, string description) => new() { ["type"] = type, ["description"] = description };

    public static string? Str(JsonObject args, string name) =>
        args[name] is JsonValue v && v.TryGetValue(out string? s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;

    public static int Int(JsonObject args, string name, int defaultValue, int min, int max)
    {
        int result = defaultValue;
        if (args[name] is JsonValue v)
        {
            if (v.TryGetValue(out int i))
            {
                result = i;
            }
            else if (v.TryGetValue(out double d))
            {
                result = (int)d;
            }
            else if (v.TryGetValue(out string? s) && int.TryParse(s, out int parsed))
            {
                result = parsed;
            }
        }

        return Math.Clamp(result, min, max);
    }

    public static bool Bool(JsonObject args, string name) =>
        args[name] is JsonValue v && ((v.TryGetValue(out bool b) && b) || (v.TryGetValue(out string? s) && s == "true"));
}

public sealed class CodeListTool(CodeWorkspace ws) : ICloudTool
{
    public string Name => "code_list";

    public JsonObject Definition { get; } = ToolSchema.Function(
        "code_list",
        "[云端·只读] 列出现场版本产品代码仓库里某个目录的内容。不传 path 时列出仓库根目录。研发文档一般在 docs/ops 目录。",
        new JsonObject { ["path"] = ToolSchema.Prop("string", "仓库内的相对路径（可选）") });

    public async Task<string> ExecuteAsync(JsonObject args, CancellationToken ct)
    {
        CodeSnapshot snapshot = await ws.GetAsync(ct);
        string dir = CodeWorkspace.Resolve(snapshot, ToolSchema.Str(args, "path"));
        if (!Directory.Exists(dir))
        {
            throw new CodeException($"目录不存在：{ToolSchema.Str(args, "path")}");
        }

        var sb = new StringBuilder();
        sb.AppendLine(snapshot.Note);
        string rel = CodeWorkspace.Relative(snapshot, dir);
        sb.AppendLine($"目录：/{(rel == "." ? "" : rel)}");
        var entries = new DirectoryInfo(dir).EnumerateFileSystemInfos()
            .Where(e => !e.Name.StartsWith(".remoteops") && !CodeWorkspace.SkippedDirs.Contains(e.Name))
            .OrderBy(e => e is FileInfo)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .Take(300)
            .ToList();
        foreach (FileSystemInfo e in entries)
        {
            sb.AppendLine(e is FileInfo f ? $"  {f.Name}  ({Math.Max(1, f.Length / 1024)}KB)" : $"  {e.Name}/");
        }

        return sb.ToString();
    }
}

public sealed class CodeSearchTool(CodeWorkspace ws) : ICloudTool
{
    private const int MaxFiles = 30000;

    public string Name => "code_search";

    public JsonObject Definition { get; } = ToolSchema.Function(
        "code_search",
        "[云端·只读] 在现场版本的产品代码（含研发文档）里搜索文本，返回 文件:行号: 内容。" +
        "用来查错误信息、错误码、配置项、计算逻辑出自哪里。先用报错原文里有区分度的片段搜索。",
        new JsonObject
        {
            ["query"] = ToolSchema.Prop("string", "要搜索的文本（默认按普通文本、不区分大小写）"),
            ["path"] = ToolSchema.Prop("string", "只在这个目录下搜索（可选）"),
            ["regex"] = ToolSchema.Prop("boolean", "query 是否为正则表达式，默认 false"),
            ["max_results"] = ToolSchema.Prop("integer", "最多返回多少条，默认 40，最多 100"),
        },
        "query");

    public async Task<string> ExecuteAsync(JsonObject args, CancellationToken ct)
    {
        string query = ToolSchema.Str(args, "query") ?? throw new CodeException("缺少参数 query。");
        int max = ToolSchema.Int(args, "max_results", 40, 1, 100);
        Regex? regex = null;
        if (ToolSchema.Bool(args, "regex"))
        {
            try
            {
                regex = new Regex(query, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200));
            }
            catch (ArgumentException ex)
            {
                throw new CodeException($"正则表达式不合法：{ex.Message}");
            }
        }

        CodeSnapshot snapshot = await ws.GetAsync(ct);
        string root = CodeWorkspace.Resolve(snapshot, ToolSchema.Str(args, "path"));
        if (!Directory.Exists(root))
        {
            throw new CodeException($"目录不存在：{ToolSchema.Str(args, "path")}");
        }

        var results = new List<string>();
        int files = 0;
        int total = 0;
        foreach (string file in EnumerateFiles(root))
        {
            ct.ThrowIfCancellationRequested();
            if (++files > MaxFiles)
            {
                break;
            }

            string? text = CodeWorkspace.ReadText(file, ws.MaxFileBytes);
            if (text is null)
            {
                continue;
            }

            int lineNo = 0;
            foreach (string raw in text.Split('\n'))
            {
                lineNo++;
                bool hit;
                try
                {
                    hit = regex?.IsMatch(raw) ?? raw.Contains(query, StringComparison.OrdinalIgnoreCase);
                }
                catch (RegexMatchTimeoutException)
                {
                    hit = false;
                }

                if (!hit)
                {
                    continue;
                }

                total++;
                if (results.Count < max)
                {
                    string line = raw.TrimEnd('\r').Trim();
                    results.Add($"{CodeWorkspace.Relative(snapshot, file)}:{lineNo}: {(line.Length > 200 ? line[..200] + "…" : line)}");
                }
            }
        }

        var sb = new StringBuilder();
        sb.AppendLine(snapshot.Note);
        sb.AppendLine(total == 0
            ? $"没有找到“{query}”（搜索了 {Math.Min(files, MaxFiles)} 个文件）。可以换一个更短或不同的片段再试。"
            : $"找到 {total} 处，显示 {results.Count} 处：");
        foreach (string r in results)
        {
            sb.AppendLine(r);
        }

        return sb.ToString();
    }

    private static IEnumerable<string> EnumerateFiles(string root)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            string dir = stack.Pop();
            IEnumerable<string> subdirs;
            IEnumerable<string> files;
            try
            {
                var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
                subdirs = Directory.EnumerateDirectories(dir, "*", options).ToList();
                files = Directory.EnumerateFiles(dir, "*", options).ToList();
            }
            catch (IOException)
            {
                continue;
            }

            foreach (string f in files)
            {
                if (!Path.GetFileName(f).StartsWith(".remoteops"))
                {
                    yield return f;
                }
            }

            foreach (string d in subdirs.Where(d => !CodeWorkspace.SkippedDirs.Contains(Path.GetFileName(d))))
            {
                stack.Push(d);
            }
        }
    }
}

public sealed class CodeReadTool(CodeWorkspace ws) : ICloudTool
{
    public string Name => "code_read";

    public JsonObject Definition { get; } = ToolSchema.Function(
        "code_read",
        "[云端·只读] 读取现场版本产品代码仓库里的一个文件（源码或研发文档），带行号。用 code_search 找到位置后，从附近的行开始读。",
        new JsonObject
        {
            ["path"] = ToolSchema.Prop("string", "仓库内的相对路径"),
            ["start_line"] = ToolSchema.Prop("integer", "从第几行开始，默认 1"),
            ["lines"] = ToolSchema.Prop("integer", "读多少行，默认 200，最多 400"),
        },
        "path");

    public async Task<string> ExecuteAsync(JsonObject args, CancellationToken ct)
    {
        string path = ToolSchema.Str(args, "path") ?? throw new CodeException("缺少参数 path。");
        int start = ToolSchema.Int(args, "start_line", 1, 1, int.MaxValue);
        int count = ToolSchema.Int(args, "lines", 200, 1, 400);
        CodeSnapshot snapshot = await ws.GetAsync(ct);
        string full = CodeWorkspace.Resolve(snapshot, path);
        if (!File.Exists(full))
        {
            throw new CodeException($"文件不存在：{path}。可以先用 code_list 或 code_search 找到正确路径。");
        }

        string text = CodeWorkspace.ReadText(full, ws.MaxFileBytes)
            ?? throw new CodeException($"{path} 是二进制文件或超过 {ws.MaxFileBytes / 1024}KB，不读取。");
        string[] lines = text.EndsWith('\n') ? text[..^1].Split('\n') : text.Split('\n');
        var sb = new StringBuilder();
        sb.AppendLine(snapshot.Note);
        sb.AppendLine($"文件：{CodeWorkspace.Relative(snapshot, full)}（共 {lines.Length} 行）");
        int end = Math.Min(lines.Length, start - 1 + count);
        for (int i = start - 1; i < end; i++)
        {
            sb.Append((i + 1).ToString().PadLeft(6)).Append("  ").AppendLine(lines[i].TrimEnd('\r'));
        }

        if (start > lines.Length)
        {
            sb.AppendLine($"文件只有 {lines.Length} 行。");
        }
        else if (end < lines.Length)
        {
            sb.AppendLine($"……（后面还有内容，可以用 start_line={end + 1} 继续读）");
        }

        return sb.ToString();
    }
}
