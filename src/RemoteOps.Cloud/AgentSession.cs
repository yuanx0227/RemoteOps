using System.Diagnostics;
using System.Text.Json.Nodes;
using RemoteOps.Cloud.Code;
using RemoteOps.Cloud.Data;
using RemoteOps.Protocol;

namespace RemoteOps.Cloud;

/// <summary>agent 在一轮排查里发出的事件，由调用方持久化并推送给 Web 端。</summary>
public delegate Task EmitEvent(string kind, object data);

/// <summary>agent 调用变更类工具时不直接执行，而是提交给运维确认；返回给 agent 的工具结果。</summary>
public delegate Task<(string Status, string Output)> RequestChange(string tool, JsonObject args, CancellationToken ct);

/// <summary>取走运维在这一轮进行中插的话（docs/adr/0016）。</summary>
public delegate List<PendingInput> TakeInterjections();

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
    EmitEvent emit,
    RequestChange requestChange,
    TakeInterjections? takeInterjections = null,
    IAttachmentResolver? attachments = null)
{
    private const int MaxCloudOutputChars = 8000;

    /// <summary>插话放进对话时的前缀，让模型知道这是排查进行中运维补充的，要先据此调整。</summary>
    public const string InterjectionPrefix = "[运维在你排查过程中插话：先按这段话调整，再决定下一步]\n";

    // 用模型返回的真实 token 用量校准「多少字符一个 token」，用来估算什么时候该压缩。
    private double _charsPerToken = ContextManager.DefaultCharsPerToken;
    private int _toolsChars;
    private int _lastRequestChars;

    /// <summary>最近一次调用模型时上下文用了多少 token（输入 + 输出），界面上显示。</summary>
    private int? _contextUsed;

    public Task<TurnStats> RunAsync(JsonArray history, string question, CancellationToken ct) =>
        RunAsync(history, question, null, ct);

    /// <summary>attached：运维这次提问附带的图片和文件（docs/adr/0020）。</summary>
    public async Task<TurnStats> RunAsync(JsonArray history, string question, Attachments? attached, CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        int toolCalls = 0;
        history.Add(new JsonObject { ["role"] = "user", ["content"] = MessageAttachments.UserContent(question, attached) });

        JsonArray tools = BuildTools();
        _toolsChars = ContextManager.Size(tools);
        Dictionary<string, ICloudTool> cloud = cloudTools.ToDictionary(t => t.Name);
        HashSet<string> changeTools = executorTools.Where(t => t.Risk == RiskLevel.Change).Select(t => t.Name).ToHashSet();
        int maxRounds = llmOptions.MaxToolRounds;

        for (int round = 0; ; round++)
        {
            await TakeInterjectionsAsync(history);
            bool lastRound = round >= maxRounds;
            if (lastRound)
            {
                history.Add(new JsonObject { ["role"] = "user", ["content"] = ContextManager.ToolLimitNotice });
            }
            else if (round > 0 && round == maxRounds - ContextManager.ToolLimitWarnRoundsLeft)
            {
                // 快到上限时提醒：卡在只有运维知道的信息上就先问，别把剩下的轮次耗在试错上（docs/adr/0019）。
                history.Add(new JsonObject { ["role"] = "user", ["content"] = ContextManager.ToolLimitWarning });
            }

            // 到了上限只给 ask_user：缺信息时还能弹出带选项的问题卡片，而不是在回答里写一句「待确认」。
            JsonArray roundTools = lastRound ? new JsonArray(AskUser.Definition()) : tools;
            await emit(CaseEventKind.Progress, new { text = round == 0 ? "思考中……" : $"第 {round + 1} 轮分析……", context = ContextInfo() });
            LlmReply reply;
            try
            {
                reply = await llm.ChatAsync(llmOptions, await BuildRequestAsync(history, aggressive: false, ct), roundTools, ct);
            }
            catch (LlmException ex) when (ContextManager.IsContextOverflow(ex.Message))
            {
                // 估算的长度不准（不同模型的 token 换算不同）时的兜底：把以前的轮次全部总结掉，再试一次。
                reply = await llm.ChatAsync(llmOptions, await BuildRequestAsync(history, aggressive: true, ct), roundTools, ct);
            }

            Calibrate(reply.Usage);

            JsonObject message = reply.Message;
            history.Add(message); // 完整保留，包括 DeepSeek 的 reasoning_content

            var calls = message["tool_calls"] as JsonArray;
            if (calls is null || calls.Count == 0 || lastRound)
            {
                if (calls is { Count: > 0 })
                {
                    // 最后一轮：只执行提问，其他调用补上「未执行」的结果，保持对话历史完整。
                    bool askedAtLimit = false;
                    foreach (JsonObject call in calls.OfType<JsonObject>())
                    {
                        string result = "[denied] 已达到工具调用上限，本次调用未执行。";
                        if (Text(call["function"]?["name"]) == AskUser.Name)
                        {
                            (result, bool now) = await AskAsync(Text(call["function"]?["arguments"]) ?? "{}", askedAtLimit);
                            askedAtLimit |= now;
                        }

                        history.Add(ToolMessage(Text(call["id"]) ?? "", result));
                    }

                    if (askedAtLimit)
                    {
                        return new TurnStats(toolCalls, stopwatch.Elapsed.TotalSeconds);
                    }
                }

                string answer = Text(message["content"]) ?? "";
                if (answer.Length == 0)
                {
                    answer = "已达到工具调用上限，仍未得出结论。请缩小问题范围，或补充更多现象后再问。";
                }

                await emit(CaseEventKind.Answer, new { text = answer, usage = reply.Usage, context = ContextInfo() });
                return new TurnStats(toolCalls, stopwatch.Elapsed.TotalSeconds);
            }

            // 现场只读调用并行执行（docs/adr/0018）：先一起发给执行器，下面按原顺序取结果、记事件、写历史。
            // 云端工具（读代码会懒加载快照、记忆会改数据）、变更请求和提问仍按顺序处理。
            List<JsonObject> callList = calls.OfType<JsonObject>().ToList();
            var started = new Dictionary<int, Task<(Envelope Env, long Ms)>>();
            for (int i = 0; i < callList.Count; i++)
            {
                string n = Text(callList[i]["function"]?["name"]) ?? "";
                if (n != AskUser.Name && !cloud.ContainsKey(n) && !changeTools.Contains(n)
                    && TryParseArgs(Text(callList[i]["function"]?["arguments"]) ?? "{}", out JsonObject a))
                {
                    started[i] = CallExecutorAsync(n, a, ct);
                }
            }

            bool asked = false;
            for (int index = 0; index < callList.Count; index++)
            {
                JsonObject call = callList[index];
                string id = Text(call["id"]) ?? "";
                string name = Text(call["function"]?["name"]) ?? "";
                string rawArgs = Text(call["function"]?["arguments"]) ?? "{}";
                string result;

                if (name == AskUser.Name)
                {
                    (result, bool now) = await AskAsync(rawArgs, asked);
                    asked |= now;
                }
                else if (!TryParseArgs(rawArgs, out JsonObject args))
                {
                    result = "[error] 参数不是合法的 JSON 对象，请修正后重试。";
                    await emit(CaseEventKind.Tool, new { name, args = rawArgs, source = "-", status = "error", durationMs = 0, output = result });
                }
                else
                {
                    toolCalls++;
                    var sw = Stopwatch.StartNew();
                    long durationMs = -1;
                    string status;
                    string source;
                    if (started.TryGetValue(index, out Task<(Envelope Env, long Ms)>? running))
                    {
                        source = "现场";
                        (Envelope env, durationMs) = await running;
                        status = env.Status ?? ToolStatus.Error;
                        result = status == ToolStatus.Ok ? env.Output ?? "" : $"[{status}] {env.Output}";
                    }
                    else if (cloud.TryGetValue(name, out ICloudTool? tool))
                    {
                        source = "云端";
                        (status, result) = await RunCloudToolAsync(tool, args, ct);
                    }
                    else if (changeTools.Contains(name))
                    {
                        // 变更不在这里执行：记成待确认的请求，运维在界面上确认后才签名下发。
                        source = "现场";
                        (status, result) = await requestChange(name, args, ct);
                    }
                    else
                    {
                        // 走到这里说明参数解析和上面并行发出时不一致，不应该发生；兜底按顺序调用。
                        source = "现场";
                        Envelope env = await hub.CallToolAsync(site.SiteId, name, args, ct);
                        status = env.Status ?? ToolStatus.Error;
                        result = status == ToolStatus.Ok ? env.Output ?? "" : $"[{status}] {env.Output}";
                    }

                    // PostgreSQL 的 jsonb 不接受 NUL。旧执行器仍可能返回含 NUL 的文件内容。
                    if (result.Contains('\0'))
                    {
                        if (name == "read_file")
                        {
                            status = ToolStatus.Error;
                            result = "[error] 文件输出含有 NUL 字符，可能是二进制或文本编码不匹配。请检查文件类型和编码。";
                        }
                        else
                        {
                            result = result.Replace('\0', '\uFFFD');
                        }
                    }

                    await emit(CaseEventKind.Tool, new
                    {
                        name, args = rawArgs, source, status, durationMs = durationMs >= 0 ? durationMs : sw.ElapsedMilliseconds, output = result,
                    });
                }

                history.Add(ToolMessage(id, result));
            }

            if (asked)
            {
                return new TurnStats(toolCalls, stopwatch.Elapsed.TotalSeconds);
            }
        }
    }

    /// <summary>
    /// 每次调用模型前，把运维这期间插的话放进对话（docs/adr/0016）。工具结果之后接一条 user 消息，模型下一步就能看到。
    /// 模型这一次已经给出结论、没有下一次调用时，没取走的插话由 CaseService 在这一轮结束后作为下一轮的提问发出。
    /// </summary>
    private async Task TakeInterjectionsAsync(JsonArray history)
    {
        List<PendingInput> inputs = takeInterjections?.Invoke() ?? new();
        if (inputs.Count == 0)
        {
            return;
        }

        foreach (PendingInput input in inputs)
        {
            await emit(CaseEventKind.User, new
            {
                text = input.Text, userId = input.UserId, interject = true, images = input.Attachments.Images, files = input.Attachments.Files,
            });
        }

        string text = InterjectionPrefix + string.Join("\n\n", inputs.Select(i => i.Text).Where(t => t.Length > 0));
        history.Add(new JsonObject { ["role"] = "user", ["content"] = MessageAttachments.UserContent(text, Attachments.Combine(inputs.Select(i => i.Attachments))) });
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

    /// <summary>
    /// 向运维提问：界面上显示问题卡片，这一轮到此结束，运维的回答作为下一轮的提问发来（docs/adr/0017）。
    /// 同一次回复里只发第一个问题。返回给模型的工具结果，以及这次是否真的提问了。
    /// </summary>
    private async Task<(string Result, bool Asked)> AskAsync(string rawArgs, bool alreadyAsked)
    {
        AskUser.Question? q = TryParseArgs(rawArgs, out JsonObject args) ? AskUser.Parse(args) : null;
        if (q is null)
        {
            return (AskUser.InvalidResult, false);
        }

        if (alreadyAsked)
        {
            return (AskUser.OneAtATimeResult, false);
        }

        await emit(CaseEventKind.Question, new { text = q.Text, options = q.Options, reason = q.Reason, context = ContextInfo() });
        return (AskUser.AskedResult, true);
    }

    private async Task<(Envelope Env, long Ms)> CallExecutorAsync(string name, JsonObject args, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        Envelope env = await hub.CallToolAsync(site.SiteId, name, args, ct);
        return (env, sw.ElapsedMilliseconds);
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

    /// <summary>
    /// 组装这次请求的消息：裁剪后的历史加上系统提示词。超过长度上限时先把较早的轮次总结掉（会改写 history，随 case 保存）。
    /// aggressive：模型已经报过超长，上限减半，并且总结掉当前轮以外的所有轮次。
    /// </summary>
    private async Task<JsonArray> BuildRequestAsync(JsonArray history, bool aggressive, CancellationToken ct)
    {
        double window = llmOptions.ContextWindowTokens * ContextManager.CompactAt * (aggressive ? 0.5 : 1);
        int budget = (int)(window * _charsPerToken) - systemPrompt.Length - _toolsChars;
        JsonArray prepared = ContextManager.Prepare(history, budget);
        if (ContextManager.Size(prepared) > budget || aggressive)
        {
            int end = ContextManager.CompactionEnd(history, aggressive ? 0 : ContextManager.KeepRecentTurns);
            if (end > 0)
            {
                await emit(CaseEventKind.Progress, new { text = "对话较长，正在压缩早期内容……" });
                string summary = await SummarizeAsync(ContextManager.RenderForSummary(history, end, SummaryInputChars), ct);
                ContextManager.ReplaceWithSummary(history, end, summary);
                prepared = ContextManager.Prepare(history, budget);
            }
        }

        JsonArray request = WithSystemPrompt(prepared);
        _lastRequestChars = ContextManager.Size(request) + _toolsChars;

        // 附件引用最后才换掉：图片换成 base64，文件按需上传给 DeepSeek 换成 file_id；长度估算按每个附件固定的字符数算（docs/adr/0020）。
        await MessageAttachments.ExpandAsync(request, attachments, llmOptions.SupportsImages, llmOptions.SupportsFiles, ct);
        return request;
    }

    /// <summary>界面上显示的上下文用量；还没调用过模型时为空。</summary>
    private object? ContextInfo() =>
        _contextUsed is int used ? new { used, window = llmOptions.ContextWindowTokens } : null;

    private void Calibrate(JsonObject? usage)
    {
        int prompt = Tokens(usage, "prompt_tokens");
        if (prompt <= 0)
        {
            return; // 有的自部署模型不返回用量，沿用估算
        }

        int total = Tokens(usage, "total_tokens");
        _contextUsed = total > 0 ? total : prompt + Tokens(usage, "completion_tokens");
        if (_lastRequestChars > 0)
        {
            _charsPerToken = Math.Clamp(_lastRequestChars / (double)prompt, 0.8, 5);
        }
    }

    private static int Tokens(JsonObject? usage, string name) =>
        usage?[name] is JsonValue v && v.TryGetValue(out int n) ? n : 0;

    private const int SummaryInputChars = 60_000;

    private async Task<string> SummarizeAsync(string transcript, CancellationToken ct)
    {
        var messages = new JsonArray
        {
            new JsonObject
            {
                ["role"] = "system",
                ["content"] = """
                    下面是一个远程运维排查对话的早期部分，后面还要接着排查。请把它压缩成要点，供排查 agent 继续使用：
                    运维问了什么、提出过什么要求；查过什么，得到哪些关键事实（保留具体的服务名、文件路径、库表名、编号、数值、时间）；
                    已经确认的结论、已经排除的方向、还没确认的问题；运维提供的业务信息。
                    用简洁的条目，不要寒暄，不超过 1500 字。如果里面已经有之前的摘要，把它合并进来。
                    """,
            },
            new JsonObject { ["role"] = "user", ["content"] = transcript },
        };
        LlmReply reply = await llm.ChatAsync(llmOptions.ForSmallTask(120), messages, new JsonArray(), ct);
        string summary = Text(reply.Message["content"]) ?? "";
        return summary.Trim().Length > 0 ? summary : throw new LlmException("压缩对话历史时模型没有返回摘要。");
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
        var tools = new JsonArray { AskUser.Definition() };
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
