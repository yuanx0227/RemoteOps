using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using RemoteOps.Cloud;
using RemoteOps.Cloud.Code;
using RemoteOps.Cloud.Data;
using RemoteOps.Protocol;

namespace RemoteOps.Cloud.Tests;

/// <summary>agent 向运维提问（docs/adr/0017）：界面显示问题卡片，这一轮结束，回答作为下一轮的提问发来。</summary>
public class AskUserTests
{
    [Fact]
    public void Parse_accepts_open_questions_and_two_to_four_options()
    {
        AskUser.Question? open = AskUser.Parse(new JsonObject { ["question"] = " 报错原文是什么？ " });
        Assert.Equal("报错原文是什么？", open?.Text);
        Assert.Empty(open!.Options);

        AskUser.Question? choice = AskUser.Parse(new JsonObject
        {
            ["question"] = "是哪条线？",
            ["options"] = new JsonArray { "1号线", "2号线", "2号线", " " },
            ["reason"] = "两条线的网关都离线过",
        });
        Assert.Equal(new[] { "1号线", "2号线" }, choice?.Options);
        Assert.Equal("两条线的网关都离线过", choice?.Reason);
    }

    [Theory]
    [InlineData("""{"question": ""}""")]
    [InlineData("""{"options": ["是", "否"]}""")]
    [InlineData("""{"question": "停线了吗？", "options": ["是"]}""")]
    [InlineData("""{"question": "选哪个？", "options": ["a", "b", "c", "d", "e"]}""")]
    public void Parse_rejects_bad_arguments(string args) =>
        Assert.Null(AskUser.Parse((JsonObject)JsonNode.Parse(args)!));

    /// <summary>假模型：第一次请求同时调两次 ask_user，之后（不应该发生）给结论。</summary>
    private sealed class AskingModel : HttpMessageHandler
    {
        public List<string> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(await request.Content!.ReadAsStringAsync(ct));
            JsonObject message = Requests.Count == 1
                ? new JsonObject
                {
                    ["role"] = "assistant",
                    ["content"] = "",
                    ["tool_calls"] = new JsonArray { Call("q1", "是哪条线？", "1号线", "2号线"), Call("q2", "什么时候开始的？") },
                }
                : new JsonObject { ["role"] = "assistant", ["content"] = "不应该走到这里" };
            var reply = new JsonObject { ["choices"] = new JsonArray { new JsonObject { ["message"] = message } } };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(reply.ToJsonString(), Encoding.UTF8, "application/json") };
        }

        private static JsonObject Call(string id, string question, params string[] options) => new()
        {
            ["id"] = id,
            ["type"] = "function",
            ["function"] = new JsonObject
            {
                ["name"] = AskUser.Name,
                ["arguments"] = new JsonObject { ["question"] = question, ["options"] = new JsonArray(options.Select(o => (JsonNode)o).ToArray()) }.ToJsonString(),
            },
        };
    }

    [Fact]
    public async Task Asking_ends_the_turn_and_shows_one_question()
    {
        var model = new AskingModel();
        var events = new List<(string Kind, JsonNode Data)>();
        var options = new LlmOptions { BaseUrl = "http://fake", ApiKeyEnv = "", ContextWindowTokens = 150_000, TimeoutSeconds = 30 };
        var agent = new AgentSession(
            new ExecutorHub(new CloudOptions(), null!, NullLogger<ExecutorHub>.Instance),
            new LlmClient(new HttpClient(model)), options, new Site { SiteId = "s", Name = "测试" }, "系统提示词",
            new List<ToolDefinition>(), new List<ICloudTool>(),
            (kind, data) =>
            {
                events.Add((kind, JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(data))!));
                return Task.CompletedTask;
            },
            (_, _, _) => Task.FromResult((ToolStatus.Ok, "")));

        var history = new JsonArray();
        await agent.RunAsync(history, "数据不采集了", CancellationToken.None);

        // 模型只被调用了一次：问完就结束这一轮，不会接着往下推理。
        Assert.Single(model.Requests);
        Assert.Contains(AskUser.Name, model.Requests[0]);

        // 界面上只出现第一个问题，没有结论。
        (string _, JsonNode q) = Assert.Single(events, e => e.Kind == CaseEventKind.Question);
        Assert.Equal("是哪条线？", q["text"]!.GetValue<string>());
        Assert.Equal(2, q["options"]!.AsArray().Count);
        Assert.DoesNotContain(events, e => e.Kind == CaseEventKind.Answer);

        // 两次调用都有结果，历史完整，下一轮可以直接接上运维的回答。
        List<string> results = history.Where(m => m?["role"]?.GetValue<string>() == "tool").Select(m => m!["content"]!.GetValue<string>()).ToList();
        Assert.Equal(new[] { AskUser.AskedResult, AskUser.OneAtATimeResult }, results);
        Assert.Equal("tool", history[^1]!["role"]!.GetValue<string>());
    }
}
