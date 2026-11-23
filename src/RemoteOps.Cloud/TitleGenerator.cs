using System.Text.Json.Nodes;

namespace RemoteOps.Cloud;

/// <summary>根据用户的第一个问题，让模型起一个会话列表里显示的简短标题。</summary>
public static class TitleGenerator
{
    public const int MaxLength = 24;

    private const string Instruction =
        "你负责给运维排查会话起标题。根据用户的问题，用中文写一个不超过 16 个字的标题，概括故障现象或排查对象，" +
        "例如“3 号线 PLC 通讯中断”“报表服务启动失败”。只输出标题本身，不要引号、标点结尾、解释或 Markdown。";

    /// <summary>返回 null 表示模型没给出可用的标题，调用方保留原标题。</summary>
    public static async Task<string?> GenerateAsync(LlmClient llm, LlmOptions options, string question, CancellationToken ct)
    {
        var messages = new JsonArray
        {
            new JsonObject { ["role"] = "system", ["content"] = Instruction },
            new JsonObject { ["role"] = "user", ["content"] = question.Length <= 2000 ? question : question[..2000] },
        };
        LlmReply reply = await llm.ChatAsync(options, messages, new JsonArray(), ct);
        return Clean(reply.Message["content"]?.GetValue<string>());
    }

    /// <summary>去掉模型常带的“标题：”前缀、引号、Markdown 符号和结尾标点，只取第一行，过长截断。</summary>
    public static string? Clean(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        string title = raw.Trim().Split('\n')[0].Trim();
        foreach (string prefix in new[] { "标题：", "标题:", "Title:", "title:" })
        {
            if (title.StartsWith(prefix, StringComparison.Ordinal))
            {
                title = title[prefix.Length..].Trim();
            }
        }

        title = title.Trim('#', '*', '`', '"', '\'', '“', '”', '‘', '’', '「', '」', '《', '》', ' ')
                     .TrimEnd('。', '.', '！', '!', '？', '?', '，', ',', '；', ';', '：', ':')
                     .Trim();
        if (title.Length == 0)
        {
            return null;
        }

        return title.Length <= MaxLength ? title : title[..MaxLength] + "…";
    }
}
