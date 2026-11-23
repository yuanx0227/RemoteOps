using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using RemoteOps.Cloud;
using RemoteOps.Cloud.Code;
using RemoteOps.Cloud.Data;
using RemoteOps.Protocol;

namespace RemoteOps.Cloud.Tests;

/// <summary>用假的模型接口跑完整的 agent 循环，验证长对话会被压缩、超长报错后会压缩重试。</summary>
public class AgentContextTests
{
    private const string SummaryMarker = "下面是一个远程运维排查对话的早期部分";

    /// <summary>假的 OpenAI 兼容接口：总结请求返回摘要，其他请求返回结论；可以设置超过多少字符就返回超长错误。</summary>
    private sealed class FakeModel(int rejectAboveChars, bool reportUsage = false) : HttpMessageHandler
    {
        public List<string> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string body = await request.Content!.ReadAsStringAsync(ct);
            Requests.Add(body);
            if (body.Length > rejectAboveChars)
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("{\"error\":{\"message\":\"This model's maximum context length is 131072 tokens.\"}}"),
                };
            }

            string answer = body.Contains(SummaryMarker) ? "- 运维问过问题1~3，网关日志正常" : "结论：网关掉线";
            var reply = new JsonObject
            {
                ["choices"] = new JsonArray { new JsonObject { ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = answer } } },
            };
            if (reportUsage)
            {
                // 假定 2 个字符一个 token。
                reply["usage"] = new JsonObject { ["prompt_tokens"] = body.Length / 2, ["completion_tokens"] = 10, ["total_tokens"] = body.Length / 2 + 10 };
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(reply.ToJsonString(), Encoding.UTF8, "application/json") };
        }
    }

    private static JsonArray LongHistory(int turns, int outputChars, int textChars = 3000)
    {
        var h = new JsonArray();
        for (int i = 1; i <= turns; i++)
        {
            h.Add(new JsonObject { ["role"] = "user", ["content"] = $"问题{i}" + new string('问', textChars) });
            h.Add(new JsonObject
            {
                ["role"] = "assistant",
                ["content"] = "",
                ["tool_calls"] = new JsonArray
                {
                    new JsonObject { ["id"] = $"c{i}", ["type"] = "function", ["function"] = new JsonObject { ["name"] = "read_file", ["arguments"] = "{}" } },
                },
            });
            h.Add(new JsonObject { ["role"] = "tool", ["tool_call_id"] = $"c{i}", ["content"] = new string('日', outputChars) });
            h.Add(new JsonObject { ["role"] = "assistant", ["content"] = $"结论{i}" + new string('答', textChars) });
        }

        return h;
    }

    private static (AgentSession Agent, List<string> Progress) Agent(FakeModel model, int windowTokens, List<JsonNode>? answers = null)
    {
        var options = new LlmOptions { BaseUrl = "http://fake", ApiKeyEnv = "", ContextWindowTokens = windowTokens, TimeoutSeconds = 30 };
        var progress = new List<string>();
        var hub = new ExecutorHub(new CloudOptions(), null!, NullLogger<ExecutorHub>.Instance);
        var agent = new AgentSession(hub, new LlmClient(new HttpClient(model)), options, new Site { SiteId = "s", Name = "测试" }, "系统提示词",
            new List<ToolDefinition>(), new List<ICloudTool>(),
            (kind, data) =>
            {
                if (kind == CaseEventKind.Answer)
                {
                    answers?.Add(JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(data))!);
                }

                if (kind == CaseEventKind.Progress)
                {
                    progress.Add(JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(data))!["text"]!.GetValue<string>());
                }

                return Task.CompletedTask;
            },
            (_, _, _) => Task.FromResult((ToolStatus.Ok, "")));
        return (agent, progress);
    }

    [Fact]
    public async Task LongCase_IsCompactedBeforeHittingTheLimit()
    {
        var model = new FakeModel(int.MaxValue);
        (AgentSession agent, List<string> progress) = Agent(model, 26_000); // 估算约 29000 字符时压缩
        JsonArray history = LongHistory(6, 8000);

        await agent.RunAsync(history, "问题7", CancellationToken.None);

        Assert.Contains(progress, p => p.Contains("压缩"));
        Assert.StartsWith(ContextManager.SummaryPrefix, history[0]!["content"]!.GetValue<string>());
        Assert.Contains(history, m => m?["content"]?.GetValue<string>() == "问题7");

        // 发给模型的排查请求（不算总结请求本身）都在上限附近以内。
        string last = model.Requests.Last(r => !r.Contains(SummaryMarker));
        Assert.True(last.Length < 40_000, $"请求长度 {last.Length}");
    }

    [Fact]
    public async Task ShortCase_IsNotCompacted()
    {
        var model = new FakeModel(int.MaxValue);
        (AgentSession agent, List<string> progress) = Agent(model, 150_000);
        JsonArray history = LongHistory(2, 500);

        await agent.RunAsync(history, "问题3", CancellationToken.None);

        Assert.DoesNotContain(progress, p => p.Contains("压缩"));
        Assert.Single(model.Requests);
        Assert.Equal("问题1" + new string('问', 3000), history[0]!["content"]!.GetValue<string>());
    }

    [Fact]
    public async Task ContextOverflowError_TriggersCompactionAndRetry()
    {
        // 估算的上限很宽，但模型实际只接受 80000 字符以内：第一次被拒绝，压缩后重试成功。
        var model = new FakeModel(80_000);
        (AgentSession agent, _) = Agent(model, 1_000_000);
        JsonArray history = LongHistory(6, 8000, textChars: 8000);

        TurnStats stats = await agent.RunAsync(history, "问题7", CancellationToken.None);

        Assert.Equal(3, model.Requests.Count); // 被拒绝的、总结、重试
        Assert.True(model.Requests[0].Length > 80_000);
        Assert.StartsWith(ContextManager.SummaryPrefix, history[0]!["content"]!.GetValue<string>());
        Assert.Equal("结论：网关掉线", history[^1]!["content"]!.GetValue<string>());
    }

    [Fact]
    public async Task Answer_ReportsContextUsageFromModel()
    {
        var model = new FakeModel(int.MaxValue, reportUsage: true);
        var answers = new List<JsonNode>();
        (AgentSession agent, _) = Agent(model, 128_000, answers);

        await agent.RunAsync(LongHistory(1, 100), "问题2", CancellationToken.None);

        JsonNode context = answers.Single()["context"]!;
        Assert.Equal(128_000, context["window"]!.GetValue<int>());
        Assert.Equal(model.Requests[0].Length / 2 + 10, context["used"]!.GetValue<int>());
    }
}
