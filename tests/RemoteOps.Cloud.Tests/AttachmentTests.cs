using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using RemoteOps.Cloud;
using RemoteOps.Cloud.Code;
using RemoteOps.Cloud.Data;
using RemoteOps.Protocol;

namespace RemoteOps.Cloud.Tests;

/// <summary>运维在 case 里附图片和文件（docs/adr/0020）。</summary>
public class AttachmentTests : IDisposable
{
    // 最小的合法 PNG 文件头就够判断格式。
    private static readonly byte[] Png = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0 };
    private static readonly string PngDataUrl = "data:image/png;base64," + Convert.ToBase64String(Png);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "remoteops-attachments-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    private static Stream Text(string s) => new MemoryStream(Encoding.UTF8.GetBytes(s));

    // ---------------- 图片 ----------------

    [Fact]
    public void Images_accept_data_urls_and_existing_ids()
    {
        var store = new CaseAttachmentStore(_root);
        string id = Assert.Single(store.AcceptImages(5, new[] { PngDataUrl }));
        Assert.EndsWith(".png", id);
        Assert.True(store.Exists(5, id));
        Assert.False(store.Exists(6, id)); // 别的 case 看不到

        // 撤回后重新发送：直接带编号，不用再上传。
        Assert.Equal(new[] { id }, store.AcceptImages(5, new[] { id }));
        Assert.Throws<AttachmentException>(() => store.AcceptImages(6, new[] { id }));

        Assert.Equal(PngDataUrl, store.ImageDataUrl(5, id));
        store.DeleteCase(5);
        Assert.Null(store.ImageDataUrl(5, id));
    }

    [Fact]
    public void Images_are_checked_by_content_not_declared_type()
    {
        var store = new CaseAttachmentStore(_root);
        string fake = "data:image/png;base64," + Convert.ToBase64String(Encoding.UTF8.GetBytes("<script>alert(1)</script>"));
        Assert.Throws<AttachmentException>(() => store.AcceptImages(1, new[] { fake }));
        Assert.Throws<AttachmentException>(() => store.AcceptImages(1, new[] { "data:image/png;base64,@@@" }));
        Assert.Throws<AttachmentException>(() => store.AcceptImages(1, new[] { "https://example.com/a.png" }));
        Assert.Throws<AttachmentException>(() =>
            store.AcceptImages(1, Enumerable.Repeat(PngDataUrl, CaseAttachmentStore.MaxImagesPerMessage + 1).ToList()));

        string jpeg = "data:image/png;base64," + Convert.ToBase64String(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0, 0 });
        Assert.EndsWith(".jpg", Assert.Single(store.AcceptImages(1, new[] { jpeg })));
    }

    [Theory]
    [InlineData("../secret.png")]
    [InlineData("..\\..\\appsettings.json")]
    [InlineData("0123456789abcdef0123456789abcdef.exe")]
    [InlineData("0123456789abcdef0123456789abcdef.png/../x")]
    [InlineData("0123456789abcdef0123456789abcdef.pdf.meta.json")]
    public void Path_like_ids_are_rejected(string id)
    {
        var store = new CaseAttachmentStore(_root);
        Assert.False(CaseAttachmentStore.IsImageId(id) || CaseAttachmentStore.IsFileId(id));
        Assert.Null(store.Open(1, id));
    }

    // ---------------- 文件 ----------------

    [Fact]
    public async Task Files_are_staged_then_moved_into_the_case()
    {
        var store = new CaseAttachmentStore(_root);
        (string token, string name, long size) = await store.StageAsync(7, "C:\\fakepath\\..\\工艺规程.md", Text("# 规程"), default);
        Assert.Equal("工艺规程.md", name);
        Assert.True(size > 0);

        // 别人拿不到这个令牌。
        Assert.Throws<AttachmentException>(() => store.AcceptFiles(3, 8, new[] { token }));

        CaseFile file = Assert.Single(store.AcceptFiles(3, 7, new[] { token }));
        Assert.Equal("工艺规程.md", file.Name);
        Assert.True(CaseAttachmentStore.IsFileId(file.Id));
        Assert.Equal("工艺规程.md", store.Open(3, file.Id)?.DownloadName);

        // 令牌只能用一次；撤回重发带的是文件编号。
        Assert.Throws<AttachmentException>(() => store.AcceptFiles(3, 7, new[] { token }));
        Assert.Equal(file, Assert.Single(store.AcceptFiles(3, 7, new[] { file.Id })));
        Assert.Throws<AttachmentException>(() => store.AcceptFiles(4, 7, new[] { file.Id }));
    }

    [Fact]
    public async Task Unsupported_or_empty_files_are_refused()
    {
        var store = new CaseAttachmentStore(_root);
        await Assert.ThrowsAsync<AttachmentException>(() => store.StageAsync(1, "run.exe", Text("MZ"), default));
        await Assert.ThrowsAsync<AttachmentException>(() => store.StageAsync(1, "empty.txt", new MemoryStream(), default));
        Assert.Throws<AttachmentException>(() =>
            store.AcceptFiles(1, 1, Enumerable.Repeat("0123456789abcdef0123456789abcdef", CaseAttachmentStore.MaxFilesPerMessage + 1).ToList()));
    }

    [Theory]
    [InlineData("a.pdf", "text_recognition")]
    [InlineData("a.docx", "text_recognition")]
    [InlineData("a.pptx", "text_recognition")]
    [InlineData("a.xlsx", "user_data")]
    [InlineData("a.md", "user_data")]
    [InlineData("a.log", "user_data")]
    public void Upload_purpose_depends_on_type(string id, string purpose) => Assert.Equal(purpose, CaseAttachmentStore.Purpose(id));

    [Fact]
    public void Plain_text_files_get_txt_suffix_when_uploaded()
    {
        Assert.Equal("app.log.txt", CaseAttachmentStore.UploadName("app.log"));
        Assert.Equal("web.config.txt", CaseAttachmentStore.UploadName("web.config"));
        Assert.Equal("规程.pdf", CaseAttachmentStore.UploadName("规程.pdf"));
        Assert.Equal("数据.csv", CaseAttachmentStore.UploadName("数据.csv"));
    }

    // ---------------- 消息内容 ----------------

    [Fact]
    public void User_content_without_attachments_stays_plain_text()
    {
        Assert.Equal("现象", MessageAttachments.UserContent("现象", null).GetValue<string>());
        Assert.Equal("现象", MessageAttachments.UserContent("现象", Attachments.None).GetValue<string>());

        JsonNode content = MessageAttachments.UserContent("看附件", new Attachments(new[] { "a.png" }, new[] { new CaseFile("f.pdf", "规程.pdf", 10) }));
        Assert.Equal("看附件\n[附件：规程.pdf]", MessageAttachments.Text(content));
        Assert.Equal(1, MessageAttachments.ImageCount(content));
        Assert.Contains(MessageAttachments.FilePrefix + "f.pdf", content.ToJsonString());
    }

    /// <summary>假的解析器：记下上传了哪些文件。</summary>
    private sealed class FakeResolver : IAttachmentResolver
    {
        public List<string> Uploaded { get; } = new();

        public string? ImageDataUrl(string id) => id == "a.png" ? PngDataUrl : null;

        public Task<string?> FileIdAsync(string id, CancellationToken ct)
        {
            if (id.StartsWith("gone", StringComparison.Ordinal))
            {
                return Task.FromResult<string?>(null);
            }

            Uploaded.Add(id);
            return Task.FromResult<string?>("file-api-" + id);
        }
    }

    private static JsonArray Message(Attachments a) =>
        new() { new JsonObject { ["role"] = "user", ["content"] = MessageAttachments.UserContent("看", a) } };

    [Fact]
    public async Task Expand_replaces_references()
    {
        var resolver = new FakeResolver();
        JsonArray sent = Message(new Attachments(new[] { "a.png", "gone.png" }, new[] { new CaseFile("x.pdf", "x.pdf", 1), new CaseFile("gone.pdf", "y.pdf", 1) }));
        await MessageAttachments.ExpandAsync(sent, resolver, images: true, files: true, default);
        string json = sent.ToJsonString(ContextManager.Json);

        Assert.Contains("\"file_id\":\"file-api-x.pdf\"", json);
        Assert.Contains(MessageAttachments.FileMissing, json);
        Assert.Contains(PngDataUrl, json);
        Assert.Contains(MessageAttachments.ImageMissing, json);
        Assert.DoesNotContain("case-", json);
    }

    [Fact]
    public async Task Expand_degrades_when_model_cannot_see_or_read()
    {
        var resolver = new FakeResolver();
        JsonArray sent = Message(new Attachments(new[] { "a.png" }, new[] { new CaseFile("x.pdf", "x.pdf", 1) }));
        await MessageAttachments.ExpandAsync(sent, resolver, images: false, files: false, default);
        string json = sent.ToJsonString(ContextManager.Json);

        Assert.DoesNotContain("image_url", json);
        Assert.DoesNotContain("\"type\":\"file\"", json);
        Assert.Contains(MessageAttachments.ImageUnsupported, json);
        Assert.Contains(MessageAttachments.FileUnsupported, json);
        Assert.Empty(resolver.Uploaded); // 不能读文件时不上传
    }

    [Fact]
    public async Task Expand_keeps_only_the_latest_files_the_api_accepts()
    {
        var history = new JsonArray();
        for (int i = 0; i < MessageAttachments.MaxFilesPerRequest + 3; i++)
        {
            history.Add(Message(new Attachments(Array.Empty<string>(), new[] { new CaseFile($"f{i:00}.pdf", $"{i}.pdf", 1) }))[0]!.DeepClone());
        }

        var resolver = new FakeResolver();
        await MessageAttachments.ExpandAsync(history, resolver, true, true, default);
        Assert.Equal(MessageAttachments.MaxFilesPerRequest, resolver.Uploaded.Count);
        Assert.DoesNotContain("f00.pdf", resolver.Uploaded); // 最早的省略
        Assert.Contains($"f{MessageAttachments.MaxFilesPerRequest + 2:00}.pdf", resolver.Uploaded);
        Assert.Equal(3, history.ToJsonString(ContextManager.Json).Split(MessageAttachments.FileOmitted).Length - 1);
    }

    [Fact]
    public void Context_manager_treats_attachment_messages_as_turns()
    {
        var history = new JsonArray
        {
            new JsonObject { ["role"] = "user", ["content"] = MessageAttachments.UserContent("第一问", new Attachments(new[] { "a.png" }, new[] { new CaseFile("f.pdf", "规程.pdf", 1) })) },
            new JsonObject { ["role"] = "assistant", ["content"] = "答一" },
            new JsonObject { ["role"] = "user", ["content"] = MessageAttachments.UserContent(AgentSession.InterjectionPrefix + "补充", new Attachments(new[] { "b.png" }, Array.Empty<CaseFile>())) },
            new JsonObject { ["role"] = "assistant", ["content"] = "答二" },
        };

        // 带附件的插话也不算新一轮。
        Assert.Equal(new[] { 0 }, ContextManager.TurnStarts(history));

        // 附件按固定字符数估算，不按编号的长度。
        var plain = new JsonArray { new JsonObject { ["role"] = "user", ["content"] = "第一问" } };
        Assert.True(ContextManager.Size(history) - ContextManager.Size(plain) > 2 * ContextManager.ImageChars + ContextManager.FileChars);

        string summary = ContextManager.RenderForSummary(history, history.Count, 10_000);
        Assert.Contains("[附件：规程.pdf]", summary);
        Assert.Contains("（附了 1 张图片）", summary);
    }

    // ---------------- 上传给 DeepSeek ----------------

    private sealed class FilesApi : HttpMessageHandler
    {
        public List<(string Url, string Body)> Uploads { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string body = await request.Content!.ReadAsStringAsync(ct);
            Uploads.Add((request.RequestUri!.ToString(), body));
            string json = $"{{\"id\":\"file-api-{Uploads.Count}\",\"object\":\"file\"}}";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    [Fact]
    public async Task Upload_sends_purpose_before_file_and_sets_expiry()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".log");
        await File.WriteAllTextAsync(path, "ERROR 超时");
        try
        {
            var api = new FilesApi();
            var llm = new LlmClient(new HttpClient(api));
            string id = await llm.UploadFileAsync(new LlmOptions { BaseUrl = "https://api.deepseek.com/", ApiKeyEnv = "" },
                path, "app.log.txt", "user_data", 3600, default);

            Assert.Equal("file-api-1", id);
            (string url, string body) = Assert.Single(api.Uploads);
            Assert.Equal("https://api.deepseek.com/files", url);
            Assert.True(body.IndexOf("name=purpose", StringComparison.Ordinal) < body.IndexOf("name=file", StringComparison.Ordinal));
            Assert.Contains("expires_after[seconds]", body);
            Assert.Contains("filename=app.log.txt", body);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Resolver_uploads_once_and_again_after_expiry_or_endpoint_change()
    {
        var store = new CaseAttachmentStore(_root);
        (string token, _, _) = await store.StageAsync(1, "规程.pdf", Text("%PDF-1.7"), default);
        CaseFile file = Assert.Single(store.AcceptFiles(9, 1, new[] { token }));
        var api = new FilesApi();
        var llm = new LlmClient(new HttpClient(api));
        var progress = new List<string>();
        var options = new LlmOptions { BaseUrl = "https://api.deepseek.com", ApiKeyEnv = "" };
        var resolver = new CaseAttachmentResolver(store, llm, options, 9, t => { progress.Add(t); return Task.CompletedTask; });

        Assert.Equal("file-api-1", await resolver.FileIdAsync(file.Id, default));
        Assert.Equal("file-api-1", await resolver.FileIdAsync(file.Id, default)); // 没过期不重传
        Assert.Single(api.Uploads);
        Assert.Contains("规程.pdf", Assert.Single(progress));
        Assert.Contains("text_recognition", api.Uploads[0].Body);

        // 快过期了：重新上传。
        FileMeta meta = store.ReadMeta(9, file.Id)!;
        meta.RemoteExpiresAt = DateTime.UtcNow.AddMinutes(10);
        store.WriteMeta(9, file.Id, meta);
        Assert.Equal("file-api-2", await resolver.FileIdAsync(file.Id, default));

        // 换了接口地址：重新上传。
        var other = new CaseAttachmentResolver(store, llm, new LlmOptions { BaseUrl = "https://api.deepseek.com/v1", ApiKeyEnv = "" }, 9, _ => Task.CompletedTask);
        Assert.Equal("file-api-3", await other.FileIdAsync(file.Id, default));

        Assert.Null(await resolver.FileIdAsync("0123456789abcdef0123456789abcdef.pdf", default));
    }

    // ---------------- agent 和配置 ----------------

    private sealed class RecordingModel : HttpMessageHandler
    {
        public List<string> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(await request.Content!.ReadAsStringAsync(ct));
            var reply = new JsonObject
            {
                ["choices"] = new JsonArray { new JsonObject { ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = "看过了" } } },
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(reply.ToJsonString(), Encoding.UTF8, "application/json") };
        }
    }

    private static AgentSession Agent(RecordingModel model, bool supports, IAttachmentResolver resolver) => new(
        new ExecutorHub(new CloudOptions(), null!, NullLogger<ExecutorHub>.Instance),
        new LlmClient(new HttpClient(model)),
        new LlmOptions
        {
            BaseUrl = "http://fake", ApiKeyEnv = "", ContextWindowTokens = 150_000, TimeoutSeconds = 30,
            SupportsImages = supports, SupportsFiles = supports,
        },
        new Site { SiteId = "s", Name = "测试" }, "系统提示词",
        new List<ToolDefinition>(), new List<ICloudTool>(),
        (_, _) => Task.CompletedTask,
        (_, _, _) => Task.FromResult((ToolStatus.Ok, "")),
        null,
        resolver);

    [Fact]
    public async Task Agent_sends_attachments_but_keeps_only_references_in_history()
    {
        var model = new RecordingModel();
        var history = new JsonArray();
        var attached = new Attachments(new[] { "a.png" }, new[] { new CaseFile("x.pdf", "规程.pdf", 1) });
        await Agent(model, true, new FakeResolver()).RunAsync(history, "对照规程看这个报错", attached, CancellationToken.None);

        JsonArray parts = JsonNode.Parse(model.Requests[0])!["messages"]![1]!["content"]!.AsArray();
        Assert.Equal("对照规程看这个报错", parts[0]!["text"]!.GetValue<string>());
        Assert.Contains(parts, p => p?["file_id"]?.GetValue<string>() == "file-api-x.pdf");
        Assert.Contains(parts, p => p?["image_url"]?["url"]?.GetValue<string>() == PngDataUrl);

        // 历史（随 case 保存）里只有编号。
        string saved = history.ToJsonString();
        Assert.Contains(MessageAttachments.ImagePrefix + "a.png", saved);
        Assert.Contains(MessageAttachments.FilePrefix + "x.pdf", saved);
        Assert.DoesNotContain("base64", saved);
        Assert.DoesNotContain("file-api-", saved);
    }

    [Fact]
    public async Task Agent_describes_attachments_as_text_when_model_cannot_use_them()
    {
        var model = new RecordingModel();
        var resolver = new FakeResolver();
        await Agent(model, false, resolver).RunAsync(new JsonArray(), "看附件",
            new Attachments(new[] { "a.png" }, new[] { new CaseFile("x.pdf", "规程.pdf", 1) }), CancellationToken.None);

        Assert.DoesNotContain("image_url", model.Requests[0]);
        Assert.Contains(MessageAttachments.ImageUnsupported, model.Requests[0]);
        Assert.Contains(MessageAttachments.FileUnsupported, model.Requests[0]);
        Assert.Empty(resolver.Uploaded);
    }

    [Fact]
    public void Site_override_capabilities()
    {
        var options = new CloudOptions();
        LlmOptions global = options.LlmFor(new Site());
        Assert.True(global.SupportsImages);
        Assert.True(global.SupportsFiles);

        LlmOptions privateModel = options.LlmFor(new Site { LlmBaseUrl = "http://10.0.0.5:8000/v1" });
        Assert.False(privateModel.SupportsImages);
        Assert.False(privateModel.SupportsFiles); // Files API 只有官方接口有

        LlmOptions official = options.LlmFor(new Site { LlmBaseUrl = "https://api.deepseek.com", LlmImages = true });
        Assert.True(official.SupportsImages);
        Assert.True(official.SupportsFiles);
    }

    [Fact]
    public void Inbox_keeps_attachments_with_pending_messages()
    {
        var inbox = new CaseInbox();
        var attached = new Attachments(new[] { "a.png" }, new[] { new CaseFile("x.pdf", "规程.pdf", 1) });
        PendingInput p = inbox.Add(1, "", 7, InputMode.Interject, attached)!;
        Assert.Same(attached, p.Attachments);
        Assert.True(inbox.Add(1, "纯文字", 7, InputMode.Queue)!.Attachments.IsEmpty);

        Attachments combined = Attachments.Combine(inbox.TakeAll(1).Select(i => i.Attachments));
        Assert.Equal(new[] { "a.png" }, combined.Images);
        Assert.Single(combined.Files);
    }
}
