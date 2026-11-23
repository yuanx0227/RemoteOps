using System.Text.Json.Nodes;
using RemoteOps.Cloud;

namespace RemoteOps.Cloud.Tests;

public class ContextManagerTests
{
    private static JsonObject User(string text) => new() { ["role"] = "user", ["content"] = text };

    private static JsonObject Answer(string text) => new() { ["role"] = "assistant", ["content"] = text, ["reasoning_content"] = "长长的思考" };

    private static JsonObject Call(string id, string tool) => new()
    {
        ["role"] = "assistant",
        ["content"] = "",
        ["reasoning_content"] = "要查一下",
        ["tool_calls"] = new JsonArray
        {
            new JsonObject { ["id"] = id, ["type"] = "function", ["function"] = new JsonObject { ["name"] = tool, ["arguments"] = "{}" } },
        },
    };

    private static JsonObject Tool(string id, string output) => new() { ["role"] = "tool", ["tool_call_id"] = id, ["content"] = output };

    /// <summary>n 轮对话，每轮：提问 → 调一次工具 → 工具输出 → 回答。</summary>
    private static JsonArray Turns(int n, int outputChars)
    {
        var h = new JsonArray();
        for (int i = 1; i <= n; i++)
        {
            h.Add(User($"问题{i}"));
            h.Add(Call($"c{i}", "read_file"));
            h.Add(Tool($"c{i}", new string('日', outputChars)));
            h.Add(Answer($"结论{i}"));
        }

        return h;
    }

    private static string? Content(JsonNode? m) => m?["content"]?.GetValue<string>();

    [Fact]
    public void Prepare_ShortensOldToolOutputsAndDropsOldReasoning()
    {
        JsonArray h = Turns(3, 5000);
        h.Add(User("问题4"));
        h.Add(Call("c4", "read_file"));
        h.Add(Tool("c4", new string('新', 5000)));

        JsonArray p = ContextManager.Prepare(h, int.MaxValue);

        Assert.Equal(h.Count, p.Count);
        Assert.True(Content(p[2])!.Length < 800);
        Assert.Contains("已省略", Content(p[2]));
        Assert.Null(p[1]!["reasoning_content"]);
        Assert.Null(p[3]!["reasoning_content"]);

        // 当前轮原样保留。
        Assert.Equal(5000, Content(p[^1])!.Length);
        Assert.NotNull(p[^2]!["reasoning_content"]);

        // 原历史不变（库里保存的是完整的）。
        Assert.Equal(5000, Content(h[2])!.Length);
    }

    [Fact]
    public void Prepare_KeepsShortOutputsUntouched()
    {
        JsonArray h = Turns(2, 300);
        h.Add(User("问题3"));
        JsonArray p = ContextManager.Prepare(h, int.MaxValue);
        Assert.Equal(300, Content(p[2])!.Length);
    }

    [Fact]
    public void Prepare_TrimsEarlyToolOutputsOfCurrentTurnWhenOverBudget()
    {
        var h = new JsonArray { User("问题1") };
        for (int i = 0; i < 10; i++)
        {
            h.Add(Call($"c{i}", "db_query"));
            h.Add(Tool($"c{i}", new string('数', 8000)));
        }

        JsonArray p = ContextManager.Prepare(h, 50_000);
        var outputs = p.Where(m => m?["role"]?.GetValue<string>() == "tool").Select(Content).ToList();

        Assert.All(outputs.Take(10 - ContextManager.RecentToolOutputsKept), o => Assert.True(o!.Length < 1700));
        Assert.All(outputs.Skip(10 - ContextManager.RecentToolOutputsKept), o => Assert.Equal(8000, o!.Length));
    }

    [Fact]
    public void ToolLimitNotice_IsNotATurn()
    {
        JsonArray h = Turns(1, 10);
        h.Add(User("问题2"));
        h.Add(Call("c9", "ping"));
        h.Add(Tool("c9", new string('x', 3000)));
        h.Add(User(ContextManager.ToolLimitNotice));

        Assert.Equal(new[] { 0, 4 }, ContextManager.TurnStarts(h));

        // 上限提示之前的本轮工具输出仍是当前轮，不会被当作旧输出截短。
        Assert.Equal(3000, Content(ContextManager.Prepare(h, int.MaxValue)[6])!.Length);
    }

    [Fact]
    public void CompactionEnd_KeepsCurrentAndRecentTurns()
    {
        JsonArray h = Turns(5, 10);
        h.Add(User("问题6"));

        // 6 轮，保留当前轮 + 最近 2 轮 → 总结前 3 轮（12 条消息）。
        Assert.Equal(12, ContextManager.CompactionEnd(h, 2));
        Assert.Equal(20, ContextManager.CompactionEnd(h, 0));
        Assert.Equal(0, ContextManager.CompactionEnd(Turns(2, 10), 2));
    }

    [Fact]
    public void ReplaceWithSummary_KeepsRecentTurnsAndAlternation()
    {
        JsonArray h = Turns(5, 10);
        h.Add(User("问题6"));
        int end = ContextManager.CompactionEnd(h, 2);

        ContextManager.ReplaceWithSummary(h, end, "查过网关，日志正常。");

        Assert.Equal("user", h[0]!["role"]!.GetValue<string>());
        Assert.StartsWith(ContextManager.SummaryPrefix, Content(h[0]));
        Assert.Equal(ContextManager.SummaryAck, Content(h[1]));
        Assert.Equal("问题4", Content(h[2]));
        Assert.Equal("问题6", Content(h[^1]));

        // 摘要算一轮；只剩摘要可总结时不再总结。
        Assert.Equal(0, ContextManager.CompactionEnd(h, 2));
    }

    [Fact]
    public void RenderForSummary_IncludesQuestionsCallsAndAnswers()
    {
        JsonArray h = Turns(2, 2000);
        string text = ContextManager.RenderForSummary(h, 8, 100_000);

        Assert.Contains("运维：问题1", text);
        Assert.Contains("agent 调用工具 read_file", text);
        Assert.Contains("agent：结论2", text);
        Assert.DoesNotContain(new string('日', 1000), text);
    }

    [Fact]
    public void RenderForSummary_CutsMiddleWhenTooLong()
    {
        string text = ContextManager.RenderForSummary(Turns(50, 600), 200, 5000);
        Assert.True(text.Length < 5100);
        Assert.Contains("问题1", text);
        Assert.Contains("结论50", text);
    }

    [Theory]
    [InlineData("大模型接口返回 HTTP 400：{\"error\":{\"message\":\"This model's maximum context length is 131072 tokens. However, you requested 140000 tokens\"}}", true)]
    [InlineData("大模型接口返回 HTTP 400：{\"error\":{\"code\":\"context_length_exceeded\"}}", true)]
    [InlineData("大模型接口返回 HTTP 413：prompt is too long", true)]
    [InlineData("大模型接口返回 HTTP 400：invalid tool_call_id", false)]
    [InlineData("大模型接口返回 HTTP 500：maximum context length", false)]
    [InlineData("无法连接大模型接口：timeout", false)]
    public void DetectsContextOverflow(string error, bool expected)
    {
        Assert.Equal(expected, ContextManager.IsContextOverflow(error));
    }
}
