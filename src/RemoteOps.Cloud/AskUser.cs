using System.Text.Json.Nodes;

namespace RemoteOps.Cloud;

/// <summary>
/// agent 向运维提问的工具（docs/adr/0017）。不在任何地方执行：AgentSession 收到调用后在界面上显示问题卡片，
/// 这一轮到此结束；运维点选项或直接输入的回答，作为下一轮的提问发来。
/// </summary>
public static class AskUser
{
    public const string Name = "ask_user";

    public const int MaxOptions = 4;
    public const int MaxQuestionChars = 300;
    public const int MaxOptionChars = 60;

    public sealed record Question(string Text, string[] Options, string? Reason);

    public const string AskedResult = "已向运维提问，这一轮到此结束。运维的回答会作为下一条消息发来，收到后接着排查。";
    public const string OneAtATimeResult = "[denied] 一次只问一个问题，这个没有发给运维。等运维回答上一个问题后再问。";
    public const string InvalidResult = "[error] question 不能为空；options 要么不给，要么给 2~4 个简短的选项。请修正后重试。";

    public static JsonObject Definition() => new()
    {
        ["type"] = "function",
        ["function"] = new JsonObject
        {
            ["name"] = Name,
            ["description"] =
                "向运维提一个问题，等他回答后再继续。调用后这一轮就结束了，运维的回答会作为下一条消息发来。" +
                "只用来问工具查不到、只有运维知道的信息（现场看到的现象、操作过什么、业务上期望的结果、问题指的是哪台设备或哪条线），" +
                "或者需要运维做决定的事（几个处理方案选哪个）。能用工具查到的事实自己去查，不要问。" +
                "一次只问一个问题；答案是几种情况之一时给出 options，让运维点一下就能回答。",
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["question"] = new JsonObject { ["type"] = "string", ["description"] = "要问的问题，一两句话，具体到运维能直接回答" },
                    ["options"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["items"] = new JsonObject { ["type"] = "string" },
                        ["description"] = "可选：2~4 个简短的候选答案，运维点一下就能回答；运维也可以不选、直接输入。开放性问题不要给",
                    },
                    ["reason"] = new JsonObject { ["type"] = "string", ["description"] = "可选：为什么要问，一句话（例如「两条线的网关都离线过，要确认是哪一条」）" },
                },
                // 用 JsonValue.Create：集合初始化器走泛型 Add<T>，ContextManager 的序列化设置没有类型解析器，会报错。
                ["required"] = new JsonArray(JsonValue.Create("question")),
            },
        },
    };

    /// <summary>校验并整理参数，不合格返回 null。</summary>
    public static Question? Parse(JsonObject args)
    {
        string question = Str(args["question"]) ?? "";
        if (question.Length == 0)
        {
            return null;
        }

        string[] options = args["options"] is JsonArray arr
            ? arr.Select(Str).Where(o => !string.IsNullOrEmpty(o)).Select(o => Clip(o!, MaxOptionChars)).Distinct().ToArray()
            : Array.Empty<string>();
        if (options.Length == 1 || options.Length > MaxOptions)
        {
            return null;
        }

        string? reason = Str(args["reason"]);
        return new Question(Clip(question, MaxQuestionChars), options, reason is null ? null : Clip(reason, MaxQuestionChars));
    }

    private static string? Str(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue(out string? s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}
