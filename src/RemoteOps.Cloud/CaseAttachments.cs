using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace RemoteOps.Cloud;

public sealed class AttachmentException(string message) : Exception(message);

/// <summary>消息附带的文件（不是图片的附件），界面和事件里显示用。</summary>
public sealed record CaseFile(string Id, string Name, long Size);

/// <summary>一条消息附带的图片编号和文件（docs/adr/0020）。</summary>
public sealed record Attachments(IReadOnlyList<string> Images, IReadOnlyList<CaseFile> Files)
{
    public static readonly Attachments None = new(Array.Empty<string>(), Array.Empty<CaseFile>());

    public bool IsEmpty => Images.Count == 0 && Files.Count == 0;

    /// <summary>几条消息合成一次提问时（排队、插话）把附件合在一起。</summary>
    public static Attachments Combine(IEnumerable<Attachments> all)
    {
        List<Attachments> list = all.ToList();
        return new Attachments(list.SelectMany(a => a.Images).ToList(), list.SelectMany(a => a.Files).ToList());
    }
}

/// <summary>附件交给 DeepSeek Files API 之后的记录，存在附件旁边的 .json 里。</summary>
public sealed class FileMeta
{
    public string Name { get; set; } = "";
    public long Size { get; set; }

    /// <summary>DeepSeek 返回的 file_id。</summary>
    public string? RemoteId { get; set; }

    /// <summary>上传到的是哪个接口（换了接口地址要重新上传）。</summary>
    public string? RemoteBaseUrl { get; set; }

    public DateTime? RemoteExpiresAt { get; set; }
}

/// <summary>
/// 运维在 case 里发的图片和文件（docs/adr/0020）。原件存在云端磁盘的 &lt;根目录&gt;/&lt;caseId&gt;/ 下，
/// 对话历史和事件里只记编号：图片在调用模型前展开成 base64；文件在调用模型前上传给 DeepSeek Files API 解析，换成 file_id。
/// 文件先单独上传暂存（新建排查时还没有 case），发消息时再移进 case 目录。
/// </summary>
public sealed class CaseAttachmentStore(string root)
{
    /// <summary>单张图片的大小上限。前端发送前会缩小到长边 2048 像素，正常截图远小于它。</summary>
    public const int MaxImageBytes = 8 * 1024 * 1024;

    public const int MaxImagesPerMessage = 6;

    /// <summary>单个文件的大小上限（DeepSeek 文档类 100 MiB、文本和表格 32 MiB，这里统一取小一点）。</summary>
    public const long MaxFileBytes = 30L * 1024 * 1024;

    public const int MaxFilesPerMessage = 5;

    /// <summary>暂存后多久没发出去就清理。</summary>
    public const int StagingHours = 24;

    private const string StagingDir = "_staging";

    /// <summary>需要 DeepSeek 解析版面和文字的文档。</summary>
    private static readonly HashSet<string> DocumentTypes = new() { "pdf", "doc", "docx", "ppt", "pptx" };

    /// <summary>DeepSeek 原样读取或转成 Markdown 的文件（不计费）。</summary>
    private static readonly HashSet<string> DataTypes = new() { "xls", "xlsx", "csv", "md", "txt", "json" };

    /// <summary>纯文本但扩展名 DeepSeek 不一定认的，上传时文件名后面补 .txt。</summary>
    private static readonly HashSet<string> PlainTextTypes = new() { "log", "xml", "yaml", "yml", "ini", "conf", "config", "sql" };

    public static IReadOnlyCollection<string> FileTypes { get; } =
        DocumentTypes.Concat(DataTypes).Concat(PlainTextTypes).OrderBy(x => x).ToArray();

    private static readonly Regex ImageId = new("^[0-9a-f]{32}\\.(png|jpg|gif|webp)$", RegexOptions.CultureInvariant);

    private static readonly Regex FileId = new(
        "^[0-9a-f]{32}\\.(" + string.Join("|", FileTypes) + ")$", RegexOptions.CultureInvariant);

    private static readonly Regex Token = new("^[0-9a-f]{32}$", RegexOptions.CultureInvariant);

    private static readonly Regex DataUrl = new(
        "^data:image/[a-z0-9.+-]+;base64,", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly JsonSerializerOptions MetaJson = new() { WriteIndented = true };

    public static bool IsImageId(string id) => ImageId.IsMatch(id);

    public static bool IsFileId(string id) => FileId.IsMatch(id);

    // ---------------- 图片 ----------------

    /// <summary>
    /// 接收一条消息附带的图片：每一项是 base64 data URL（新上传的），或者这个 case 里已有的图片编号（撤回后重新发送的）。
    /// 返回图片编号，顺序不变；不合法时抛 <see cref="AttachmentException"/>。
    /// </summary>
    public List<string> AcceptImages(long caseId, IReadOnlyList<string>? inputs)
    {
        if (inputs is null || inputs.Count == 0)
        {
            return new();
        }

        if (inputs.Count > MaxImagesPerMessage)
        {
            throw new AttachmentException($"一条消息最多附 {MaxImagesPerMessage} 张图片");
        }

        var ids = new List<string>();
        foreach (string input in inputs)
        {
            if (IsImageId(input))
            {
                ids.Add(Exists(caseId, input) ? input : throw new AttachmentException("图片已不存在，请重新添加"));
                continue;
            }

            Match m = DataUrl.Match(input);
            if (!m.Success)
            {
                throw new AttachmentException("图片格式不对，只支持 PNG、JPEG、GIF、WebP");
            }

            byte[] data;
            try
            {
                data = Convert.FromBase64String(input[m.Length..]);
            }
            catch (FormatException)
            {
                throw new AttachmentException("图片数据不完整，请重新添加");
            }

            ids.Add(SaveImage(caseId, data));
        }

        return ids;
    }

    public string SaveImage(long caseId, byte[] data)
    {
        if (data.Length > MaxImageBytes)
        {
            throw new AttachmentException($"单张图片不能超过 {MaxImageBytes / 1024 / 1024} MB");
        }

        // 按文件内容判断格式，不信任前端声明的类型。
        string ext = DetectImage(data) ?? throw new AttachmentException("图片格式不对，只支持 PNG、JPEG、GIF、WebP");
        string id = Guid.NewGuid().ToString("N") + "." + ext;
        string dir = CaseDir(caseId);
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, id), data);
        return id;
    }

    /// <summary>发给模型用的 data URL；图片不在了返回 null。</summary>
    public string? ImageDataUrl(long caseId, string id)
    {
        if (!IsImageId(id) || !Exists(caseId, id))
        {
            return null;
        }

        byte[] data = File.ReadAllBytes(Path.Combine(CaseDir(caseId), id));
        return $"data:{ContentType(id)};base64,{Convert.ToBase64String(data)}";
    }

    // ---------------- 文件 ----------------

    /// <summary>暂存一个上传的文件，返回发消息时引用它的令牌。只有上传的人能用这个令牌。</summary>
    public async Task<(string Token, string Name, long Size)> StageAsync(int userId, string fileName, Stream content, CancellationToken ct)
    {
        string name = SafeName(fileName);
        string ext = Ext(name);
        if (!FileTypes.Contains(ext))
        {
            throw new AttachmentException("不支持这种文件。支持 PDF、Word、PowerPoint、Excel、CSV、Markdown、文本、JSON、日志和常见配置文件");
        }

        CleanStaging();
        string token = Guid.NewGuid().ToString("N");
        string dir = Path.Combine(root, StagingDir, userId.ToString(CultureInfo.InvariantCulture), token);
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, name);
        long size;
        await using (FileStream file = File.Create(path))
        {
            await content.CopyToAsync(file, ct);
            size = file.Length;
        }

        if (size == 0 || size > MaxFileBytes)
        {
            Directory.Delete(dir, true);
            throw new AttachmentException(size == 0 ? "文件是空的" : $"单个文件不能超过 {MaxFileBytes / 1024 / 1024} MB");
        }

        return (token, name, size);
    }

    /// <summary>
    /// 接收一条消息附带的文件：每一项是暂存的令牌（刚上传的），或者这个 case 里已有的文件编号（撤回后重新发送的）。
    /// 暂存的文件移进 case 目录。不合法时抛 <see cref="AttachmentException"/>。
    /// </summary>
    public List<CaseFile> AcceptFiles(long caseId, int userId, IReadOnlyList<string>? inputs)
    {
        if (inputs is null || inputs.Count == 0)
        {
            return new();
        }

        if (inputs.Count > MaxFilesPerMessage)
        {
            throw new AttachmentException($"一条消息最多附 {MaxFilesPerMessage} 个文件");
        }

        var files = new List<CaseFile>();
        foreach (string input in inputs)
        {
            if (IsFileId(input))
            {
                FileMeta meta = ReadMeta(caseId, input) ?? throw new AttachmentException("文件已不存在，请重新添加");
                files.Add(new CaseFile(input, meta.Name, meta.Size));
                continue;
            }

            string dir = Path.Combine(root, StagingDir, userId.ToString(CultureInfo.InvariantCulture), input);
            string? staged = Token.IsMatch(input) && Directory.Exists(dir) ? Directory.GetFiles(dir).FirstOrDefault() : null;
            if (staged is null)
            {
                throw new AttachmentException("文件已过期，请重新添加");
            }

            string name = Path.GetFileName(staged);
            string id = Guid.NewGuid().ToString("N") + "." + Ext(name);
            Directory.CreateDirectory(CaseDir(caseId));
            File.Move(staged, Path.Combine(CaseDir(caseId), id));
            Directory.Delete(dir, true);
            var info = new CaseFile(id, name, new FileInfo(Path.Combine(CaseDir(caseId), id)).Length);
            WriteMeta(caseId, id, new FileMeta { Name = info.Name, Size = info.Size });
            files.Add(info);
        }

        return files;
    }

    public string? FilePath(long caseId, string id) =>
        IsFileId(id) && Exists(caseId, id) ? Path.Combine(CaseDir(caseId), id) : null;

    public FileMeta? ReadMeta(long caseId, string id)
    {
        if (FilePath(caseId, id) is null || !File.Exists(MetaPath(caseId, id)))
        {
            return null;
        }

        return JsonSerializer.Deserialize<FileMeta>(File.ReadAllText(MetaPath(caseId, id)));
    }

    public void WriteMeta(long caseId, string id, FileMeta meta) =>
        File.WriteAllText(MetaPath(caseId, id), JsonSerializer.Serialize(meta, MetaJson));

    /// <summary>上传给 DeepSeek 时用的 purpose：文档要解析文字和版面，其余原样读取（docs/adr/0020）。</summary>
    public static string Purpose(string id) => DocumentTypes.Contains(Ext(id)) ? "text_recognition" : "user_data";

    /// <summary>上传给 DeepSeek 时用的文件名：它不一定认识的纯文本扩展名后面补 .txt。</summary>
    public static string UploadName(string name) => PlainTextTypes.Contains(Ext(name)) ? name + ".txt" : name;

    // ---------------- 公共 ----------------

    public bool Exists(long caseId, string id) =>
        (IsImageId(id) || IsFileId(id)) && File.Exists(Path.Combine(CaseDir(caseId), id));

    /// <summary>页面上显示或下载附件：路径、类型、下载时的文件名。编号不合法或文件不在了返回 null。</summary>
    public (string Path, string ContentType, string? DownloadName)? Open(long caseId, string id)
    {
        if (!Exists(caseId, id))
        {
            return null;
        }

        string path = Path.Combine(CaseDir(caseId), id);
        return IsImageId(id) ? (path, ContentType(id), null) : (path, ContentType(id), ReadMeta(caseId, id)?.Name ?? id);
    }

    /// <summary>删除 case 时一并删掉它的附件。DeepSeek 那边的文件到期自动删除（docs/adr/0020）。</summary>
    public void DeleteCase(long caseId)
    {
        string dir = CaseDir(caseId);
        if (Directory.Exists(dir))
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    public static string ContentType(string id) => Ext(id) switch
    {
        "png" => "image/png",
        "jpg" => "image/jpeg",
        "gif" => "image/gif",
        "webp" => "image/webp",
        "pdf" => "application/pdf",
        "doc" => "application/msword",
        "docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        "ppt" => "application/vnd.ms-powerpoint",
        "pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        "xls" => "application/vnd.ms-excel",
        "xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        "csv" => "text/csv; charset=utf-8",
        "md" => "text/markdown; charset=utf-8",
        "json" => "application/json",
        _ => "text/plain; charset=utf-8",
    };

    public static string? DetectImage(ReadOnlySpan<byte> d)
    {
        if (d.Length >= 8 && d[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }))
        {
            return "png";
        }

        if (d.Length >= 3 && d[0] == 0xFF && d[1] == 0xD8 && d[2] == 0xFF)
        {
            return "jpg";
        }

        if (d.Length >= 6 && (d[..6].SequenceEqual("GIF87a"u8) || d[..6].SequenceEqual("GIF89a"u8)))
        {
            return "gif";
        }

        if (d.Length >= 12 && d[..4].SequenceEqual("RIFF"u8) && d[8..12].SequenceEqual("WEBP"u8))
        {
            return "webp";
        }

        return null;
    }

    private static string Ext(string name) => Path.GetExtension(name).TrimStart('.').ToLowerInvariant();

    /// <summary>只保留文件名本身，去掉路径和不能用作文件名的字符，过长时截短（保留扩展名）。</summary>
    private static string SafeName(string fileName)
    {
        string name = Path.GetFileName(fileName.Replace('\\', '/').Split('/')[^1]);
        name = string.Concat(name.Where(c => !Path.GetInvalidFileNameChars().Contains(c) && !char.IsControl(c))).Trim().Trim('.');
        if (name.Length > 120)
        {
            string ext = Path.GetExtension(name);
            name = name[..(120 - ext.Length)] + ext;
        }

        return name.Length == 0 || Path.GetFileNameWithoutExtension(name).Length == 0 ? "file" + Path.GetExtension(name) : name;
    }

    private void CleanStaging()
    {
        string dir = Path.Combine(root, StagingDir);
        if (!Directory.Exists(dir))
        {
            return;
        }

        DateTime threshold = DateTime.UtcNow.AddHours(-StagingHours);
        foreach (string d in Directory.GetDirectories(dir).SelectMany(Directory.GetDirectories))
        {
            try
            {
                if (Directory.GetCreationTimeUtc(d) < threshold)
                {
                    Directory.Delete(d, true);
                }
            }
            catch (IOException)
            {
                // 正在被别的请求使用，下次再清。
            }
        }
    }

    private string MetaPath(long caseId, string id) => Path.Combine(CaseDir(caseId), id + ".meta.json");

    private string CaseDir(long caseId) => Path.Combine(root, caseId.ToString(CultureInfo.InvariantCulture));
}

/// <summary>调用模型前把附件引用换成模型能用的内容（docs/adr/0020）。</summary>
public interface IAttachmentResolver
{
    /// <summary>图片的 data URL；图片已不存在返回 null。</summary>
    string? ImageDataUrl(string id);

    /// <summary>文件在 DeepSeek 那边的 file_id，需要时先上传（解析失败抛 <see cref="LlmException"/>）；文件已不存在返回 null。</summary>
    Task<string?> FileIdAsync(string id, CancellationToken ct);
}

/// <summary>一个 case 的附件：图片读本地，文件按需上传给 DeepSeek Files API，过期或换了接口地址时重新上传。</summary>
public sealed class CaseAttachmentResolver(
    CaseAttachmentStore store, LlmClient llm, LlmOptions options, long caseId, Func<string, Task> progress) : IAttachmentResolver
{
    /// <summary>DeepSeek 那边的文件保留几天（到期自动删除）。case 一般一两天内结案，过期了再用会重新上传。</summary>
    public const int RemoteTtlDays = 7;

    public string? ImageDataUrl(string id) => store.ImageDataUrl(caseId, id);

    public async Task<string?> FileIdAsync(string id, CancellationToken ct)
    {
        FileMeta? meta = store.ReadMeta(caseId, id);
        string? path = store.FilePath(caseId, id);
        if (meta is null || path is null)
        {
            return null;
        }

        if (meta.RemoteId is { Length: > 0 } remote && meta.RemoteBaseUrl == options.BaseUrl
            && meta.RemoteExpiresAt > DateTime.UtcNow.AddHours(1))
        {
            return remote;
        }

        await progress($"正在把附件「{meta.Name}」交给模型解析……");
        int ttl = RemoteTtlDays * 24 * 3600;
        meta.RemoteId = await llm.UploadFileAsync(
            options, path, CaseAttachmentStore.UploadName(meta.Name), CaseAttachmentStore.Purpose(id), ttl, ct);
        meta.RemoteBaseUrl = options.BaseUrl;
        meta.RemoteExpiresAt = DateTime.UtcNow.AddSeconds(ttl);
        store.WriteMeta(caseId, id, meta);
        return meta.RemoteId;
    }
}

/// <summary>
/// 对话历史里带附件的 user 消息：content 是 OpenAI 兼容的内容数组。图片段的 url 写成 <c>case-image:编号</c>，
/// 文件段的 file_id 写成 <c>case-file:编号</c>，前面加一段写着文件名的文字。调用模型前由 <see cref="ExpandAsync"/> 换掉（docs/adr/0020）。
/// </summary>
public static class MessageAttachments
{
    public const string ImagePrefix = "case-image:";
    public const string FilePrefix = "case-file:";

    /// <summary>DeepSeek 一次请求最多引用 20 个文档；更早的文件换成说明文字。</summary>
    public const int MaxFilesPerRequest = 20;

    public const string ImageUnsupported = "[运维附了一张图片，但当前模型不能看图。需要图里的信息时请运维用文字描述]";
    public const string ImageMissing = "[运维附的一张图片已不存在]";
    public const string FileUnsupported = "[当前模型不能读文件，上面这个附件没有发送。需要里面的内容时请运维粘贴文字]";
    public const string FileMissing = "[上面这个附件已不存在]";
    public const string FileOmitted = "[这个附件比较早，为了不超过模型一次能读的文件数已省略；需要时请运维重新发送]";

    /// <summary>没有附件时就是原来的纯文本，和以前的历史格式一样。</summary>
    public static JsonNode UserContent(string text, Attachments? attachments)
    {
        if (attachments is null || attachments.IsEmpty)
        {
            return JsonValue.Create(text)!;
        }

        var parts = new JsonArray();
        if (text.Length > 0)
        {
            parts.Add(Text(text));
        }

        foreach (CaseFile f in attachments.Files)
        {
            parts.Add(Text($"[附件：{f.Name}]"));
            parts.Add(new JsonObject { ["type"] = "file", ["file_id"] = FilePrefix + f.Id });
        }

        foreach (string id in attachments.Images)
        {
            parts.Add(new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = ImagePrefix + id } });
        }

        return parts;
    }

    /// <summary>消息里的文字：纯文本直接返回；内容数组把各段文字按行拼起来（文件名也在里面）。</summary>
    public static string? Text(JsonNode? content) => content switch
    {
        JsonValue v when v.TryGetValue(out string? s) => s,
        JsonArray parts => string.Join("\n", parts.OfType<JsonObject>().Where(p => Type(p) == "text").Select(p => Str(p["text"]) ?? "")),
        _ => null,
    };

    public static int ImageCount(JsonNode? content) =>
        content is JsonArray parts ? parts.OfType<JsonObject>().Count(p => Type(p) == "image_url") : 0;

    /// <summary>
    /// 把要发给模型的消息里的附件引用换掉。直接修改传入的数组（它是发请求用的副本）。
    /// images / files 为 false 表示模型不能看图 / 读文件，换成说明文字；附件已删除也换成说明文字。
    /// </summary>
    public static async Task ExpandAsync(JsonArray messages, IAttachmentResolver? resolver, bool images, bool files, CancellationToken ct)
    {
        // 文件从最近的往前数，超过一次请求能引用的数量的换成说明文字。
        var fileParts = new List<(JsonArray Parts, int Index)>();
        foreach (JsonObject m in messages.OfType<JsonObject>())
        {
            if (m["content"] is not JsonArray parts)
            {
                continue;
            }

            for (int i = 0; i < parts.Count; i++)
            {
                if (parts[i] is not JsonObject p)
                {
                    continue;
                }

                if (Type(p) == "image_url" && Str(p["image_url"]?["url"]) is { } url && url.StartsWith(ImagePrefix, StringComparison.Ordinal))
                {
                    string? dataUrl = images && resolver is not null ? resolver.ImageDataUrl(url[ImagePrefix.Length..]) : null;
                    parts[i] = dataUrl is not null
                        ? new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = dataUrl } }
                        : Text(images ? ImageMissing : ImageUnsupported);
                }
                else if (Type(p) == "file" && Str(p["file_id"]) is { } fid && fid.StartsWith(FilePrefix, StringComparison.Ordinal))
                {
                    fileParts.Add((parts, i));
                }
            }
        }

        for (int k = 0; k < fileParts.Count; k++)
        {
            (JsonArray parts, int i) = fileParts[k];
            string id = Str(parts[i]!["file_id"])![FilePrefix.Length..];
            if (!files || resolver is null)
            {
                parts[i] = Text(FileUnsupported);
            }
            else if (k < fileParts.Count - MaxFilesPerRequest)
            {
                parts[i] = Text(FileOmitted);
            }
            else
            {
                string? remote = await resolver.FileIdAsync(id, ct);
                parts[i] = remote is not null ? new JsonObject { ["type"] = "file", ["file_id"] = remote } : Text(FileMissing);
            }
        }
    }

    private static JsonObject Text(string text) => new() { ["type"] = "text", ["text"] = text };

    private static string? Type(JsonObject p) => Str(p["type"]);

    private static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue(out string? s) ? s : null;
}
