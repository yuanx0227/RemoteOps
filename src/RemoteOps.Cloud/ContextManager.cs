using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace RemoteOps.Cloud;

/// <summary>
/// 控制发给模型的对话历史长度，避免长 case 撑爆上下文。数据库里的 case 事件（页面显示和审计）不受影响。
/// <list type="number">
/// <item>以前轮次的工具输出只保留开头一段，思考内容（reasoning_content）去掉。只作用于发出去的副本。</item>
/// <item>还是太长时，把较早的轮次交给模型总结成一段摘要，替换掉原文（会写回 case 的对话历史）。</item>
/// <item>当前这一轮自己就太长时（一次排查调了很多工具），只保留最近几次工具输出的较长内容。</item>
/// </list>
/// 一轮从运维的一次提问开始；长度按字符估算（中文大约 1~1.5 个字符一个 token）。
/// </summary>
public static class ContextManager
{
    /// <summary>估算用到上下文窗口的这个比例时开始压缩，给回答和估算误差留余量。</summary>
    public const double CompactAt = 0.75;

    /// <summary>
    /// 还没拿到模型返回的真实用量时，按多少字符折一个 token 估算。中文多时约 1.5，英文和 JSON 多时约 3；
    /// 取偏小的值，宁可早一点压缩。拿到真实用量后按实际比例校准。
    /// </summary>
    public const double DefaultCharsPerToken = 1.5;

    /// <summary>以前轮次的工具输出保留多少字。</summary>
    public const int OldToolOutputChars = 600;

    /// <summary>当前轮次超长时：最近几次工具输出不动，更早的截到多少字。</summary>
    public const int RecentToolOutputsKept = 6;
    public const int CurrentTurnToolOutputChars = 1500;

    /// <summary>总结时保留最近几轮原文（不含当前轮）。</summary>
    public const int KeepRecentTurns = 2;

    public const string SummaryPrefix = "【之前排查的摘要】";
    public const string SummaryAck = "好的，我会基于这些要点继续排查。";

    /// <summary>
    /// 达到工具调用上限时插入的提示，它不是运维的提问，不算新一轮。这一步只提供 ask_user（docs/adr/0019）。
    /// </summary>
    public const string ToolLimitNotice =
        "已达到本次排查的工具调用上限，除了 ask_user 不能再调用工具。还缺的信息只有运维知道时（查哪个库、指的是哪台设备、业务口径），" +
        "用 ask_user 问，答案是几种情况之一时给 options；否则基于已有证据给出结论，并说明还缺哪些信息。";

    /// <summary>还剩几轮时提醒模型（docs/adr/0019）。</summary>
    public const int ToolLimitWarnRoundsLeft = 3;

    /// <summary>快到工具调用上限时插入的提醒，不算新一轮。</summary>
    public const string ToolLimitWarning =
        "提醒：本次排查只剩 3 轮工具调用了。如果卡在只有运维知道的信息上（查哪个库、指的是哪台设备、业务口径），" +
        "现在就用 ask_user 问，不要继续换库、换表、换写法试错；否则抓紧取证，准备下结论。";

    /// <summary>系统插入的 user 消息（不是运维开启的新一轮）：上限提示、快到上限的提醒、运维在这一轮进行中的插话。</summary>
    private static bool IsInjected(string? content) =>
        content == ToolLimitNotice || content == ToolLimitWarning || (content?.StartsWith(AgentSession.InterjectionPrefix, StringComparison.Ordinal) ?? false);

    private static readonly Regex Overflow = new(
        @"context[_ ]length|maximum context|context window|too many tokens|prompt is too long|maximum.{0,40}tokens|input.{0,20}too long|上下文.{0,10}(超|长)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>各轮的起点：运维提问（以及摘要）的位置。</summary>
    public static List<int> TurnStarts(JsonArray history)
    {
        var starts = new List<int>();
        for (int i = 0; i < history.Count; i++)
        {
            if (Role(history[i]) == "user" && !IsInjected(Content(history[i])))
            {
                starts.Add(i);
            }
        }

        return starts;
    }

    /// <summary>
    /// 生成要发给模型的副本：以前轮次的工具输出截短、去掉思考内容；
    /// 仍然超过 maxChars 时，把当前轮较早的工具输出也截短。
    /// </summary>
    public static JsonArray Prepare(JsonArray history, int maxChars)
    {
        var copy = (JsonArray)history.DeepClone();
        List<int> starts = TurnStarts(copy);
        int current = starts.Count > 0 ? starts[^1] : 0;
        for (int i = 0; i < current; i++)
        {
            if (copy[i] is not JsonObject m)
            {
                continue;
            }

            m.Remove("reasoning_content");
            if (Role(m) == "tool")
            {
                Shorten(m, OldToolOutputChars, "较早的工具输出");
            }
        }

        if (Size(copy) > maxChars)
        {
            var tools = Enumerable.Range(current, copy.Count - current).Where(i => Role(copy[i]) == "tool").ToList();
            foreach (int i in tools.Take(Math.Max(0, tools.Count - RecentToolOutputsKept)))
            {
                Shorten((JsonObject)copy[i]!, CurrentTurnToolOutputChars, "本轮较早的工具输出");
            }
        }

        return copy;
    }

    /// <summary>
    /// 序列化时中文不转义。默认会把每个汉字写成 6 个字符的转义序列，长度会被高估好几倍，请求也白白变大。发给模型的请求也用它。
    /// </summary>
    public static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// 一张图片按多少字符估算。DeepSeek 把图片缩到约 1300×1300，最多约 1000 个 token（docs/adr/0020）；
    /// 历史里存的只是图片编号，不按它的长度算。
    /// </summary>
    public const int ImageChars = 1500;

    /// <summary>
    /// 一个文件附件按多少字符估算。解析后的文字长度事先不知道，取一个中等文档的量；
    /// 估少了由模型返回的真实用量校准，真超长了走超长兜底（总结掉以前的轮次，较早的附件随之去掉）。
    /// </summary>
    public const int FileChars = 20_000;

    public static int Size(JsonArray messages)
    {
        string json = messages.ToJsonString(Json);
        return json.Length + Occurrences(json, MessageAttachments.ImagePrefix) * ImageChars
            + Occurrences(json, MessageAttachments.FilePrefix) * FileChars;
    }

    private static int Occurrences(string text, string value)
    {
        int n = 0;
        for (int i = text.IndexOf(value, StringComparison.Ordinal); i >= 0; i = text.IndexOf(value, i + 1, StringComparison.Ordinal))
        {
            n++;
        }

        return n;
    }

    /// <summary>可以总结掉的范围 [0, end)：当前轮和它之前 keepRecentTurns 轮保留原文。没有可总结的返回 0。</summary>
    public static int CompactionEnd(JsonArray history, int keepRecentTurns)
    {
        List<int> starts = TurnStarts(history);
        int keep = keepRecentTurns + 1; // 加上当前轮
        if (starts.Count <= keep)
        {
            return 0;
        }

        int end = starts[^keep];

        // 只剩上一次的摘要可总结时没有意义。
        return end <= 2 && IsSummary(history[0]) ? 0 : end;
    }

    /// <summary>把要总结的部分转成给模型看的文字。工具输出截短，总长不超过 maxChars（去掉中间）。</summary>
    public static string RenderForSummary(JsonArray history, int end, int maxChars)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < end; i++)
        {
            JsonNode? m = history[i];
            string content = Content(m) ?? "";
            switch (Role(m))
            {
                case "user":
                    int images = MessageAttachments.ImageCount(m?["content"]);
                    string attached = images > 0 ? $"（附了 {images} 张图片）" : "";
                    sb.AppendLine(content.StartsWith(SummaryPrefix) ? content : $"运维：{content}{attached}");
                    break;
                case "assistant":
                    if (m?["tool_calls"] is JsonArray calls)
                    {
                        foreach (JsonNode? c in calls)
                        {
                            sb.AppendLine($"agent 调用工具 {c?["function"]?["name"]}：{c?["function"]?["arguments"]}");
                        }
                    }

                    if (content.Length > 0 && content != SummaryAck)
                    {
                        sb.AppendLine($"agent：{content}");
                    }

                    break;
                case "tool":
                    sb.AppendLine($"工具结果：{Cut(content, OldToolOutputChars)}");
                    break;
            }
        }

        string text = sb.ToString();
        if (text.Length <= maxChars)
        {
            return text;
        }

        int half = maxChars / 2;
        return text[..half] + "\n…（中间部分过长已省略）…\n" + text[^half..];
    }

    /// <summary>用摘要替换 [0, end)，摘要后补一条 agent 的确认，保持「提问—回答」交替。</summary>
    public static void ReplaceWithSummary(JsonArray history, int end, string summary)
    {
        for (int i = end - 1; i >= 0; i--)
        {
            history.RemoveAt(i);
        }

        history.Insert(0, new JsonObject { ["role"] = "user", ["content"] = $"{SummaryPrefix}\n{summary.Trim()}" });
        history.Insert(1, new JsonObject { ["role"] = "assistant", ["content"] = SummaryAck });
    }

    /// <summary>模型接口是否因为输入太长而拒绝。</summary>
    public static bool IsContextOverflow(string error) =>
        (error.Contains("HTTP 400") || error.Contains("HTTP 413")) && Overflow.IsMatch(error);

    private static bool IsSummary(JsonNode? m) => Role(m) == "user" && (Content(m) ?? "").StartsWith(SummaryPrefix);

    private static void Shorten(JsonObject m, int keep, string what)
    {
        string content = Content(m) ?? "";
        if (content.Length > keep + 80)
        {
            m["content"] = content[..keep] + $"\n…[{what}已省略 {content.Length - keep} 字，需要时重新查询]";
        }
    }

    private static string Cut(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    private static string? Role(JsonNode? m) => m?["role"] is JsonValue v && v.TryGetValue(out string? s) ? s : null;

    /// <summary>消息的文字；带图片的 user 消息（内容数组）取其中的文字部分。</summary>
    private static string? Content(JsonNode? m) => MessageAttachments.Text(m?["content"]);
}
