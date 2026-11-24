using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using RemoteOps.Cloud;
using RemoteOps.Cloud.Code;
using RemoteOps.Cloud.Data;
using RemoteOps.Protocol;

namespace RemoteOps.Cloud.Tests;

/// <summary>agent 回答期间运维发的消息：默认排队，可以插话（docs/adr/0016）。</summary>
public class InterjectionTests
{
    [Fact]
    public void Inbox_keeps_order_and_takes_interjections_separately()
    {
        var inbox = new CaseInbox();
        PendingInput a = inbox.Add(1, "先看日志", 7, InputMode.Queue)!;
        PendingInput b = inbox.Add(1, "别重启", 7, InputMode.Interject)!;
        inbox.Add(2, "别的 case", 7, InputMode.Queue);

        Assert.Equal(new[] { "先看日志", "别重启" }, inbox.List(1).Select(p => p.Text));
        Assert.Equal(new[] { b.Id }, inbox.TakeInterjections(1).Select(p => p.Id));
        Assert.Equal(new[] { a.Id }, inbox.List(1).Select(p => p.Id));

        // 排队的改成插话以后，下一次取插话时一起取走。
        Assert.True(inbox.Interject(1, a.Id));
        Assert.Equal(new[] { "先看日志" }, inbox.TakeInterjections(1).Select(p => p.Text));
        Assert.Empty(inbox.List(1));
        Assert.Single(inbox.List(2));
    }

    [Fact]
    public void Inbox_withdraw_and_take_all()
    {
        var inbox = new CaseInbox();
        PendingInput a = inbox.Add(1, "一", 7, InputMode.Queue)!;
        inbox.Add(1, "二", 7, InputMode.Interject);

        Assert.Equal("一", inbox.Remove(1, a.Id)?.Text);
        Assert.Null(inbox.Remove(1, a.Id)); // 已经撤回过
        Assert.False(inbox.Interject(1, a.Id));
        Assert.Equal(new[] { "二" }, inbox.TakeAll(1).Select(p => p.Text));
        Assert.Empty(inbox.TakeAll(1));
    }

    [Fact]
    public void Inbox_is_bounded()
    {
        var inbox = new CaseInbox();
        for (int i = 0; i < CaseInbox.MaxPerCase; i++)
        {
            Assert.NotNull(inbox.Add(1, $"消息{i}", 7, InputMode.Queue));
        }

        Assert.Null(inbox.Add(1, "再来一条", 7, InputMode.Queue));
    }

    /// <summary>第一次请求让 agent 调一个云端工具，之后的请求直接给结论。</summary>
    private sealed class ToolThenAnswerModel : HttpMessageHandler
    {
        public List<string> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string body = await request.Content!.ReadAsStringAsync(ct);
            Requests.Add(body);
            JsonObject message = Requests.Count == 1
                ? new JsonObject
                {
                    ["role"] = "assistant",
                    ["content"] = "",
                    ["tool_calls"] = new JsonArray
                    {
                        new JsonObject { ["id"] = "c1", ["type"] = "function", ["function"] = new JsonObject { ["name"] = "slow_tool", ["arguments"] = "{}" } },
                    },
                }
                : new JsonObject { ["role"] = "assistant", ["content"] = "结论：按运维说的改查网关" };
            var reply = new JsonObject { ["choices"] = new JsonArray { new JsonObject { ["message"] = message } } };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(reply.ToJsonString(), Encoding.UTF8, "application/json") };
        }
    }

    /// <summary>执行时模拟运维插话：工具还在跑，消息先进了待发列表。</summary>
    private sealed class SlowTool(Action whileRunning) : ICloudTool
    {
        public string Name => "slow_tool";

        public JsonObject Definition => new()
        {
            ["type"] = "function",
            ["function"] = new JsonObject { ["name"] = Name, ["description"] = "测试", ["parameters"] = new JsonObject { ["type"] = "object" } },
        };

        public Task<string> ExecuteAsync(JsonObject args, CancellationToken ct)
        {
            whileRunning();
            return Task.FromResult("工具输出");
        }
    }

    [Fact]
    public async Task Interjection_reaches_the_model_before_its_next_step()
    {
        var inbox = new CaseInbox();
        var model = new ToolThenAnswerModel();
        var events = new List<(string Kind, JsonNode Data)>();
        var options = new LlmOptions { BaseUrl = "http://fake", ApiKeyEnv = "", ContextWindowTokens = 150_000, TimeoutSeconds = 30 };
        var agent = new AgentSession(
            new ExecutorHub(new CloudOptions(), null!, NullLogger<ExecutorHub>.Instance),
            new LlmClient(new HttpClient(model)), options, new Site { SiteId = "s", Name = "测试" }, "系统提示词",
            new List<ToolDefinition>(),
            new List<ICloudTool> { new SlowTool(() => inbox.Add(1, "别查 PLC 了，先看网关", 7, InputMode.Interject)) },
            (kind, data) =>
            {
                events.Add((kind, JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(data))!));
                return Task.CompletedTask;
            },
            (_, _, _) => Task.FromResult((ToolStatus.Ok, "")),
            () => inbox.TakeInterjections(1));

        var history = new JsonArray();
        await agent.RunAsync(history, "2号线 PLC 掉线了", CancellationToken.None);

        // 第二次请求模型时，工具结果后面跟着运维的插话。
        Assert.Equal(2, model.Requests.Count);
        Assert.DoesNotContain("别查 PLC 了", model.Requests[0]);
        Assert.Contains("别查 PLC 了，先看网关", model.Requests[1]);
        int toolIndex = history.ToList().FindIndex(m => m?["role"]?.GetValue<string>() == "tool");
        Assert.StartsWith(AgentSession.InterjectionPrefix, history[toolIndex + 1]!["content"]!.GetValue<string>());

        // 界面上在工具步骤之后显示一条带插话标记的提问，然后才是结论。
        int user = events.FindIndex(e => e.Kind == CaseEventKind.User);
        Assert.True(user > events.FindIndex(e => e.Kind == CaseEventKind.Tool));
        Assert.True(events[user].Data["interject"]!.GetValue<bool>());
        Assert.True(user < events.FindIndex(e => e.Kind == CaseEventKind.Answer));
        Assert.Empty(inbox.List(1));
    }
}
