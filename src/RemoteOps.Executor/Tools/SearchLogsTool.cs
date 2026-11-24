using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace RemoteOps.Executor.Tools;

/// <summary>
/// 在一个目录下跨文件搜日志（docs/adr/0018）：不知道错误记在哪个日志里、日志按天滚动或压缩成 .gz 时用。
/// 读取范围和 read_file 一样（allowedReadDirs、敏感文件黑名单），只返回命中的行。
/// </summary>
public sealed class SearchLogsTool(ExecutorContext ctx) : ToolBase(
    "search_logs",
    "在一个目录（含 3 级子目录）下跨文件搜索日志，返回命中的行，最新的文件在前。不知道错误记在哪个日志文件里、日志按天滚动或压缩成 .gz 时用它；" +
    "已经知道是哪个文件时用 read_file。只搜最近修改过的文件（modified_within_hours），找到线索后再用 read_file 读上下文。",
    Schema.Object(
        new Prop("dir", "string", "要搜索的目录，例如产品的 logs 目录", Required: true),
        new Prop("keyword", "string", "要搜索的内容，不区分大小写，例如 E1023、Exception、timeout", Required: true),
        new Prop("file_pattern", "string", "文件名通配，例如 *.log、collector*.log*；默认所有文件（二进制文件会跳过）"),
        new Prop("regex", "boolean", "keyword 是否是正则表达式，默认 false"),
        new Prop("modified_within_hours", "integer", "只搜这么多小时内修改过的文件，默认 72，最多 2160（90 天）"),
        new Prop("context", "integer", "每条命中前后各带几行，默认 0，最多 5"),
        new Prop("max_matches", "integer", "最多返回多少条命中，默认 50，最多 200"),
        new Prop("encoding", "string", "无 BOM 时使用的文件编码（可选），不传则使用执行器配置的默认编码",
            Enum: new[] { "utf-8", "gbk", "utf-16le", "utf-16be" })))
{
    /// <summary>一次最多扫这么多个文件。</summary>
    public const int MaxFiles = 300;

    /// <summary>一次最多扫这么多字节（.gz 按解压后算）。</summary>
    public const long MaxScanBytes = 500L * 1024 * 1024;

    private const int MaxLineChars = 500;

    private static readonly HashSet<string> BinaryExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".pdb", ".so", ".bin", ".dat", ".db", ".mdf", ".ndf", ".ldf", ".bak", ".zip", ".7z", ".rar", ".tar",
        ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".ico", ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".evtx", ".etl", ".sqlite",
    };

    private sealed class Hit(int lineNo, string[] before, string line)
    {
        public int LineNo { get; } = lineNo;
        public string[] Before { get; } = before;
        public string Line { get; } = line;
        public List<string> After { get; } = new();
    }

    private sealed record FileResult(FileInfo File, int Count, List<Hit> Hits);

    public override async Task<string> ExecuteAsync(JsonObject args, CancellationToken ct)
    {
        string dir = ctx.ReadDirs.Check(Args.Required(args, "dir"));
        string keyword = Args.Required(args, "keyword");
        string pattern = Args.Str(args, "file_pattern") ?? "*";
        bool regex = args["regex"] is JsonValue rv && rv.TryGetValue(out bool b) ? b : Args.Str(args, "regex") == "true";
        int hours = Args.Int(args, "modified_within_hours", 72, 1, 2160);
        int context = Args.Int(args, "context", 0, 0, 5);
        int maxMatches = Args.Int(args, "max_matches", 50, 1, 200);
        Encoding encoding = Args.OneOf(args, "encoding", "default", "default", "utf-8", "gbk", "utf-16le", "utf-16be") switch
        {
            "utf-8" => Encoding.UTF8,
            "gbk" => Encoding.GetEncoding("gbk"),
            "utf-16le" => Encoding.Unicode,
            "utf-16be" => Encoding.BigEndianUnicode,
            _ => ctx.FileEncoding,
        };
        if (!Directory.Exists(dir))
        {
            throw new ToolException($"目录不存在：{dir}");
        }

        Func<string, bool> matches = BuildMatcher(keyword, regex);
        DateTime since = DateTime.Now.AddHours(-hours);
        var enumeration = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            MaxRecursionDepth = 3,
            IgnoreInaccessible = true,
            // 跳过符号链接，也不顺着目录链接递归出允许范围。
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint,
            MatchCasing = MatchCasing.CaseInsensitive,
        };
        List<FileInfo> candidates = new DirectoryInfo(dir)
            .EnumerateFiles(pattern, enumeration)
            .Where(f => f.LastWriteTime >= since && !BinaryExtensions.Contains(f.Extension) && ctx.ReadDirs.IsAllowed(f.FullName))
            .Take(20_000)
            .OrderByDescending(f => f.LastWriteTime)
            .ToList();

        var results = new List<FileResult>();
        var skipped = new List<string>();
        long scanned = 0;
        int scannedFiles = 0;
        bool stoppedEarly = false;
        foreach (FileInfo file in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (scannedFiles >= MaxFiles || scanned >= MaxScanBytes)
            {
                stoppedEarly = true;
                break;
            }

            scannedFiles++;
            try
            {
                (FileResult? result, long bytes) = await ScanAsync(file, encoding, matches, context, maxMatches, MaxScanBytes - scanned, ct);
                scanned += bytes;
                if (result is null)
                {
                    skipped.Add(file.Name);
                }
                else if (result.Count > 0)
                {
                    results.Add(result);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                skipped.Add($"{file.Name}（{ex.Message}）");
            }
        }

        return Render(dir, keyword, pattern, hours, candidates.Count, scannedFiles, scanned, stoppedEarly, results, skipped, maxMatches);
    }

    private static Func<string, bool> BuildMatcher(string keyword, bool regex)
    {
        if (!regex)
        {
            return line => line.Contains(keyword, StringComparison.OrdinalIgnoreCase);
        }

        Regex re;
        try
        {
            re = new Regex(keyword, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
        }
        catch (ArgumentException ex)
        {
            throw new ToolException($"正则表达式不合法：{ex.Message}");
        }

        return line =>
        {
            try
            {
                return re.IsMatch(line);
            }
            catch (RegexMatchTimeoutException)
            {
                throw new ToolException("正则表达式太复杂，匹配超时，请写得简单一些，或者改用普通关键字。");
            }
        };
    }

    /// <summary>逐行扫一个文件，只保留最后 maxMatches 条命中（日志越往后越新）。二进制文件返回 null。</summary>
    private static async Task<(FileResult? Result, long Bytes)> ScanAsync(
        FileInfo file, Encoding encoding, Func<string, bool> matches, int context, int maxMatches, long byteBudget, CancellationToken ct)
    {
        Stream raw = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        await using var counting = new CountingStream(file.Extension.Equals(".gz", StringComparison.OrdinalIgnoreCase)
            ? new GZipStream(raw, CompressionMode.Decompress)
            : raw);
        using var reader = new StreamReader(counting, encoding, detectEncodingFromByteOrderMarks: true);

        var before = new Queue<string>(context + 1);
        var hits = new Queue<Hit>();
        var waitingAfter = new List<Hit>();
        int count = 0;
        int lineNo = 0;
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.Contains('\0'))
            {
                return (null, counting.BytesRead); // 二进制文件
            }

            lineNo++;
            string shown = line.Length <= MaxLineChars ? line : line[..MaxLineChars] + "…";
            if (waitingAfter.Count > 0)
            {
                foreach (Hit h in waitingAfter)
                {
                    h.After.Add(shown);
                }

                waitingAfter.RemoveAll(h => h.After.Count >= context);
            }

            if (matches(line))
            {
                count++;
                var hit = new Hit(lineNo, before.ToArray(), shown);
                hits.Enqueue(hit);
                if (hits.Count > maxMatches)
                {
                    hits.Dequeue();
                }

                if (context > 0)
                {
                    waitingAfter.Add(hit);
                }
            }

            if (context > 0)
            {
                before.Enqueue(shown);
                if (before.Count > context)
                {
                    before.Dequeue();
                }
            }

            if (counting.BytesRead >= byteBudget)
            {
                break;
            }
        }

        return (new FileResult(file, count, hits.ToList()), counting.BytesRead);
    }

    private static string Render(string dir, string keyword, string pattern, int hours, int candidates, int scannedFiles, long scanned,
        bool stoppedEarly, List<FileResult> results, List<string> skipped, int maxMatches)
    {
        var sb = new StringBuilder();
        int total = results.Sum(r => r.Count);
        sb.AppendLine($"在 {dir} 下搜索“{keyword}”（文件名 {pattern}，最近 {hours} 小时内修改）：" +
                      $"扫描了 {scannedFiles} 个文件、{Math.Max(1, scanned / 1024)}KB，{results.Count} 个文件有命中，共 {total} 行。");
        if (stoppedEarly)
        {
            sb.AppendLine($"[提示] 符合条件的文件有 {candidates} 个，超过扫描上限（{MaxFiles} 个文件或 {MaxScanBytes / 1024 / 1024}MB），较旧的没有扫描。请缩小目录、file_pattern 或时间范围。");
        }

        if (skipped.Count > 0)
        {
            sb.AppendLine($"跳过 {skipped.Count} 个二进制或读不了的文件：{string.Join("、", skipped.Take(10))}{(skipped.Count > 10 ? " 等" : "")}");
        }

        if (results.Count == 0)
        {
            sb.AppendLine(candidates == 0
                ? "没有符合条件的文件。可以放宽 modified_within_hours 或 file_pattern，或者先用 list_files 看看目录里有什么。"
                : "没有找到命中的行。");
            return sb.ToString();
        }

        sb.AppendLine();
        sb.AppendLine("有命中的文件（最新的在前）：");
        foreach (FileResult r in results.Take(30))
        {
            sb.AppendLine($"  {r.File.LastWriteTime:yyyy-MM-dd HH:mm}  {r.Count,6} 行  {r.File.FullName}");
        }

        if (results.Count > 30)
        {
            sb.AppendLine($"  ……还有 {results.Count - 30} 个文件");
        }

        sb.AppendLine();
        sb.AppendLine("命中的行（每个文件显示最后几条，最新的文件在前；「行号:」是命中行，「行号-」是上下文）：");
        int budget = maxMatches;
        foreach (FileResult r in results)
        {
            if (budget <= 0)
            {
                sb.AppendLine($"（已显示 {maxMatches} 条，其余文件的命中没有显示，可以用 read_file 的 keyword 单独查看）");
                break;
            }

            List<Hit> shown = r.Hits.TakeLast(budget).ToList();
            budget -= shown.Count;
            sb.AppendLine($"== {r.File.FullName}（共 {r.Count} 行，显示最后 {shown.Count} 行）");
            foreach (Hit h in shown)
            {
                for (int i = 0; i < h.Before.Length; i++)
                {
                    sb.AppendLine($"{h.LineNo - h.Before.Length + i,7}- {h.Before[i]}");
                }

                sb.AppendLine($"{h.LineNo,7}: {h.Line}");
                for (int i = 0; i < h.After.Count; i++)
                {
                    sb.AppendLine($"{h.LineNo + 1 + i,7}- {h.After[i]}");
                }
            }
        }

        return sb.ToString();
    }

    /// <summary>统计读了多少字节（.gz 按解压后算），用来限制一次扫描的总量。</summary>
    private sealed class CountingStream(Stream inner) : Stream
    {
        public long BytesRead { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => BytesRead;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = inner.Read(buffer, offset, count);
            BytesRead += n;
            return n;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int n = await inner.ReadAsync(buffer, cancellationToken);
            BytesRead += n;
            return n;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            await base.DisposeAsync();
        }
    }
}
