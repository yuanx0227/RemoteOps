using System.Diagnostics;
using System.Text.Json.Nodes;
using RemoteOps.Cloud.Code;
using RemoteOps.Cloud.Data;
using RemoteOps.Protocol;

namespace RemoteOps.Cloud;

/// <summary>agent 在一轮排查里发出的事件，由调用方持久化并推送给 Web 端。</summary>
public delegate Task EmitEvent(string kind, object data);

/// <summary>一轮排查的结果统计。</summary>
public sealed record TurnStats(int ToolCalls, double Seconds);

/// <summary>
/// 一个 case 里的一轮 agent 推理：反复「调用工具取证 → 分析」，直到给出结论或达到工具调用上限。
/// 对话历史（不含系统提示词）由调用方加载和保存；系统提示词每轮重新生成，保证时间、在线状态是最新的。
/// </summary>
public sealed class AgentSession(
    ExecutorHub hub,
    LlmClient llm,
    LlmOptions llmOptions,
    Site site,
    string systemPrompt,
    IReadOnlyList<ToolDefinition> executorTools,
    IReadOnlyList<ICloudTool> cloudTools,
    EmitEvent emit)
{
    private const int MaxCloudOutputChars = 8000;

    public async Task<TurnStats> RunAsync(JsonArray history, string question, CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        int toolCalls = 0;
        history.Add(new JsonObject { ["role"] = "user", ["content"] = question });

        JsonArray tools = BuildTools();
        Dictionary<string, ICloudTool> cloud = cloudTools.ToDictionary(t => t.Name);
        int maxRounds = llmOptions.MaxToolRounds;

        for (int round = 0; ; round++)
        {
            bool lastRound = round >= maxRounds;
            if (lastRound)
            {
                history.Add(new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = "已达到本次排查的工具调用上限。请不要再调用工具，基于已有证据给出结论，并说明还缺哪些信息。",
                });
            }

            await emit(CaseEventKind.Progress, new { text = round == 0 ? "思考中……" : $"第 {round + 1} 轮分析……" });
            LlmReply reply = await llm.ChatAsync(llmOptions, WithSystemPrompt(history), tools, ct);
            JsonObject message = reply.Message;
            history.Add(message); // 完整保留，包括 DeepSeek 的 reasoning_content

            var calls = message["tool_calls"] as JsonArray;
            if (calls is null || calls.Count == 0 || lastRound)
            {
                if (calls is { Count: > 0 })
                {
                    // 最后一轮仍然要调工具：补上"未执行"的结果，保持对话历史完整。
                    foreach (JsonObject call in calls.OfType<JsonObject>())
                    {
                        history.Add(ToolMessage(Text(call["id"]) ?? "", "[denied] 已达到工具调用上限，本次调用未执行。"));
                    }
                }

                string answer = Text(message["content"]) ?? "";
                if (answer.Length == 0)
                {
                    answer = "已达到工具调用上限，仍未得出结论。请缩小问题范围，或补充更多现象后再问。";
                }

                await emit(CaseEventKind.Answer, new { text = answer, usage = reply.Usage });
                return new TurnStats(toolCalls, stopwatch.Elapsed.TotalSeconds);
            }

            foreach (JsonObject call in calls.OfType<JsonObject>())
            {
                string id = Text(call["id"]) ?? "";
                string name = Text(call["function"]?["name"]) ?? "";
                string rawArgs = Text(call["function"]?["arguments"]) ?? "{}";
                string result;

                if (!TryParseArgs(rawArgs, out JsonObject args))
                {
                    result = "[error] 参数不是合法的 JSON 对象，请修正后重试。";
                    await emit(CaseEventKind.Tool, new { name, args = rawArgs, source = "-", status = "error", durationMs = 0, output = result });
                }
                else
                {
                    toolCalls++;
                    var sw = Stopwatch.StartNew();
                    string status;
                    string source;
                    if (cloud.TryGetValue(name, out ICloudTool? tool))
                    {
                        source = "云端";
                        (status, result) = await RunCloudToolAsync(tool, args, ct);
                    }
                    else
                    {
                        source = "现场";
                        Envelope env = await hub.CallToolAsync(site.SiteId, name, args, ct);
                        status = env.Status ?? ToolStatus.Error;
                        result = status == ToolStatus.Ok ? env.Output ?? "" : $"[{status}] {env.Output}";
                    }

                    await emit(CaseEventKind.Tool, new { name, args = rawArgs, source, status, durationMs = sw.ElapsedMilliseconds, output = result });
                }

                history.Add(ToolMessage(id, result));
            }
        }
    }

    /// <summary>轮次中途被取消或出错时，给还没有结果的工具调用补上结果，否则下次请求模型会报 400。</summary>
    public static void RepairHistory(JsonArray history)
    {
        int lastAssistant = -1;
        for (int i = history.Count - 1; i >= 0; i--)
        {
            if (Text(history[i]?["role"]) == "assistant")
            {
                lastAssistant = i;
                break;
            }
        }

        if (lastAssistant < 0 || history[lastAssistant]?["tool_calls"] is not JsonArray calls)
        {
            return;
        }

        var answered = new HashSet<string>();
        for (int i = lastAssistant + 1; i < history.Count; i++)
        {
            if (Text(history[i]?["role"]) == "tool" && Text(history[i]?["tool_call_id"]) is { } id)
            {
                answered.Add(id);
            }
        }

        foreach (JsonObject call in calls.OfType<JsonObject>())
        {
            string id = Text(call["id"]) ?? "";
            if (!answered.Contains(id))
            {
                history.Add(ToolMessage(id, "[cancelled] 本次调用被中断，没有结果。"));
            }
        }
    }

    private static async Task<(string Status, string Output)> RunCloudToolAsync(ICloudTool tool, JsonObject args, CancellationToken ct)
    {
        try
        {
            string output = await tool.ExecuteAsync(args, ct);
            return (ToolStatus.Ok, output.Length <= MaxCloudOutputChars
                ? output
                : output[..MaxCloudOutputChars] + $"\n...[已截断 {output.Length - MaxCloudOutputChars} 个字符]");
        }
        catch (CodeException ex)
        {
            return (ToolStatus.Error, "[error] " + ex.Message);
        }
        catch (CloudToolException ex)
        {
            return (ToolStatus.Error, "[error] " + ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (ToolStatus.Error, $"[error] {ex.GetType().Name}: {ex.Message}");
        }
    }

    private JsonArray WithSystemPrompt(JsonArray history)
    {
        var all = new JsonArray { new JsonObject { ["role"] = "system", ["content"] = systemPrompt } };
        foreach (JsonNode? node in history)
        {
            all.Add(node?.DeepClone());
        }

        return all;
    }

    private JsonArray BuildTools()
    {
        var tools = new JsonArray();
        foreach (ToolDefinition d in executorTools)
        {
            string prefix = d.Risk == RiskLevel.ReadOnly ? "[现场·只读] " : "[现场·变更，需运维确认] ";
            tools.Add(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = d.Name,
                    ["description"] = prefix + d.Description,
                    ["parameters"] = d.Parameters.DeepClone(),
                },
            });
        }

        foreach (ICloudTool t in cloudTools)
        {
            tools.Add(t.Definition.DeepClone());
        }

        return tools;
    }

    private static JsonObject ToolMessage(string id, string content) =>
        new() { ["role"] = "tool", ["tool_call_id"] = id, ["content"] = content };

    /// <summary>取 JSON 节点的文本：字符串直接返回原值，其他类型（例如有的模型服务把 arguments 返回成对象）返回 JSON 文本。</summary>
    private static string? Text(JsonNode? node) => node switch
    {
        null => null,
        JsonValue value when value.TryGetValue(out string? s) => s,
        _ => node.ToJsonString(),
    };

    private static bool TryParseArgs(string raw, out JsonObject args)
    {
        try
        {
            args = JsonNode.Parse(string.IsNullOrWhiteSpace(raw) ? "{}" : raw) as JsonObject ?? new JsonObject();
            return true;
        }
        catch (System.Text.Json.JsonException)
        {
            args = new JsonObject();
            return false;
        }
    }
}
