using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using RemoteOps.Cloud;
using RemoteOps.Cloud.Code;
using RemoteOps.Cloud.Data;
using RemoteOps.Protocol;

namespace RemoteOps.Cloud.Tests;

/// <summary>工具调用上限（docs/adr/0019）：剩 3 轮时提醒；到上限时只给 ask_user，缺信息还能弹出问题卡片。</summary>
public class ToolLimitTests
{
    /// <summary>假模型：一直调工具；到了上限（请求里只有一个工具）时按 atLimit 决定提问还是继续调别的工具。</summary>
    private sealed class EndlessModel(string atLimit) : HttpMessageHandler
    {
        public List<JsonObject> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = (JsonObject)JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
            Requests.Add(body);
            bool limit = body["tools"]!.AsArray().Count == 1;
            JsonObject call = limit && atLimit == "ask"
                ? Call(AskUser.Name, new JsonObject { ["question"] = "汽车煤在哪个库？", ["options"] = new JsonArray("FuelDB", "FuelHis") })
                : Call("probe", new JsonObject());
            var message = new JsonObject { ["role"] = "assistant", ["content"] = limit ? "还没查到汽车煤在哪个库" : "", ["tool_calls"] = new JsonArray(call) };
            var reply = new JsonObject { ["choices"] = new JsonArray(new JsonObject { ["message"] = message }) };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(reply.ToJsonString(), Encoding.UTF8, "application/json") };
        }

        private int _n;

        private JsonObject Call(string name, JsonObject args) => new()
        {
            ["id"] = $"c{++_n}",
            ["type"] = "function",
            ["function"] = new JsonObject { ["name"] = name, ["arguments"] = args.ToJsonString() },
        };
    }

    private sealed class ProbeTool : ICloudTool
    {
        public string Name => "probe";

        public JsonObject Definition => new()
        {
            ["type"] = "function",
            ["function"] = new JsonObject { ["name"] = Name, ["description"] = "测试", ["parameters"] = new JsonObject { ["type"] = "object" } },
        };

        public Task<string> ExecuteAsync(JsonObject args, CancellationToken ct) => Task.FromResult("没查到");
    }

    private static async Task<(EndlessModel Model, List<string> Kinds, JsonArray History)> Run(string atLimit)
    {
        var model = new EndlessModel(atLimit);
        var kinds = new List<string>();
        var options = new LlmOptions { BaseUrl = "http://fake", ApiKeyEnv = "", ContextWindowTokens = 150_000, TimeoutSeconds = 30, MaxToolRounds = 4 };
        var agent = new AgentSession(
            new ExecutorHub(new CloudOptions(), null!, NullLogger<ExecutorHub>.Instance),
            new LlmClient(new HttpClient(model)), options, new Site { SiteId = "s", Name = "测试" }, "系统提示词",
            new List<ToolDefinition>(), new List<ICloudTool> { new ProbeTool() },
            (kind, _) =>
            {
                kinds.Add(kind);
                return Task.CompletedTask;
            },
            (_, _, _) => Task.FromResult((ToolStatus.Ok, "")));
        var history = new JsonArray();
        await agent.RunAsync(history, "最新一批汽车煤的化验结果", CancellationToken.None);
        return (model, kinds, history);
    }

    private static bool HasUserMessage(JsonObject request, string content) =>
        request["messages"]!.AsArray().Any(m => m?["role"]?.GetValue<string>() == "user" && m["content"]?.GetValue<string>() == content);

    [Fact]
    public async Task Warns_three_rounds_before_the_limit()
    {
        (EndlessModel model, _, _) = await Run("ask");

        // 上限 4 轮：第 0~3 轮可以调工具，第 4 轮是上限。剩 3 轮（第 1 轮）时提醒一次。
        Assert.Equal(5, model.Requests.Count);
        Assert.False(HasUserMessage(model.Requests[0], ContextManager.ToolLimitWarning));
        Assert.True(HasUserMessage(model.Requests[1], ContextManager.ToolLimitWarning));
        Assert.Equal(1, model.Requests[^1]["messages"]!.AsArray().Count(m => m?["content"]?.GetValue<string>() == ContextManager.ToolLimitWarning));
    }

    [Fact]
    public async Task At_the_limit_only_ask_user_is_offered_and_can_ask()
    {
        (EndlessModel model, List<string> kinds, JsonArray history) = await Run("ask");

        JsonArray lastTools = model.Requests[^1]["tools"]!.AsArray();
        Assert.Equal(AskUser.Name, Assert.Single(lastTools)!["function"]!["name"]!.GetValue<string>());
        Assert.True(HasUserMessage(model.Requests[^1], ContextManager.ToolLimitNotice));

        // 弹出问题卡片，没有结论；对话历史以提问的工具结果结尾，下一轮可以直接接上回答。
        Assert.Contains(CaseEventKind.Question, kinds);
        Assert.DoesNotContain(CaseEventKind.Answer, kinds);
        Assert.Equal(AskUser.AskedResult, history[^1]!["content"]!.GetValue<string>());
    }

    [Fact]
    public async Task At_the_limit_other_tools_are_not_run_and_it_answers()
    {
        (_, List<string> kinds, JsonArray history) = await Run("probe");

        Assert.Equal(4, kinds.Count(k => k == CaseEventKind.Tool)); // 只有前 4 轮执行了工具
        Assert.DoesNotContain(CaseEventKind.Question, kinds);
        Assert.Equal(CaseEventKind.Answer, kinds[^1]);
        Assert.StartsWith("[denied]", history[^1]!["content"]!.GetValue<string>());
    }

    [Fact]
    public void Injected_messages_are_not_turns()
    {
        var h = new JsonArray
        {
            new JsonObject { ["role"] = "user", ["content"] = "问题1" },
            new JsonObject { ["role"] = "assistant", ["content"] = "答1" },
            new JsonObject { ["role"] = "user", ["content"] = "问题2" },
            new JsonObject { ["role"] = "user", ["content"] = ContextManager.ToolLimitWarning },
            new JsonObject { ["role"] = "user", ["content"] = AgentSession.InterjectionPrefix + "别查 PLC 了" },
            new JsonObject { ["role"] = "user", ["content"] = ContextManager.ToolLimitNotice },
        };

        Assert.Equal(new[] { 0, 2 }, ContextManager.TurnStarts(h));
    }
}
