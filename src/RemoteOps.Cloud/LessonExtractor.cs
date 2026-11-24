using System.Text;
using System.Text.Json.Nodes;

namespace RemoteOps.Cloud;

/// <summary>从结案时运维填写的真实根因里提炼出的一条记忆。</summary>
public sealed record LessonDraft(string Title, string Content, bool SiteOnly);

/// <summary>结案时 agent 没答对：让模型对照它的结论和真实根因，提炼一条以后用得上的规则。</summary>
public static class LessonExtractor
{
    private const string Instruction = """
        你在帮一个远程运维 agent 总结教训。下面是一次排查：运维的问题、agent 的结论、运维结案时填写的真实根因，以及 agent 已有的记忆。
        请判断能否从中提炼出一条以后排查同类问题时用得上的规则，例如：某类现象的常见真实原因、某个数据实际在哪里、某个规则或编码的含义、排查时容易走错的方向。
        只是这一次的偶发情况（某台设备坏了、某根线松了），没有可推广的规则时，只输出：无
        已有记忆里已经包含同样的意思时，也只输出：无
        否则只输出一行，格式为「全局：标题｜规则」或「站点：标题｜规则」。产品通用的规则用全局，只对这个站点成立的用站点。
        标题用一句话说明以后什么情况下用得上这条规则，不超过 40 字，写具体的场景和对象，例如「称重数据不上传、排查采集网关时」。
        规则写成单独拿出来也能看懂的完整句子，不超过 200 字，不要包含密码、令牌，不要写这一次的时间和编号。
        """;

    public static async Task<LessonDraft?> ExtractAsync(
        LlmClient llm, LlmOptions options, string question, string? conclusion, string rootCause, string memories, CancellationToken ct)
    {
        var input = new StringBuilder();
        input.AppendLine($"问题：{question}");
        input.AppendLine($"agent 的结论：{Shorten(conclusion ?? "（没有给出结论）", 2000)}");
        input.AppendLine($"真实根因：{Shorten(rootCause, 1000)}");
        input.AppendLine("已有记忆：");
        input.AppendLine(string.IsNullOrWhiteSpace(memories) ? "（无）" : Shorten(memories, 6000));

        var messages = new JsonArray
        {
            new JsonObject { ["role"] = "system", ["content"] = Instruction },
            new JsonObject { ["role"] = "user", ["content"] = input.ToString() },
        };
        LlmReply reply = await llm.ChatAsync(options, messages, new JsonArray(), ct);
        return Parse(reply.Message["content"]?.GetValue<string>());
    }

    /// <summary>解析模型输出；「无」、格式不对或内容不合格（太长、含密码）都返回 null。</summary>
    public static LessonDraft? Parse(string? raw)
    {
        string line = (raw ?? "").Trim().Split('\n')[0].Trim().Trim('*', '`', ' ');
        bool siteOnly;
        if (line.StartsWith("全局：") || line.StartsWith("全局:"))
        {
            siteOnly = false;
        }
        else if (line.StartsWith("站点：") || line.StartsWith("站点:"))
        {
            siteOnly = true;
        }
        else
        {
            return null;
        }

        string body = line[3..].Trim();
        string title = "";
        int sep = body.IndexOfAny(new[] { '｜', '|' });
        if (sep >= 0)
        {
            title = body[..sep].Trim();
            body = body[(sep + 1)..].Trim();
        }

        try
        {
            string content = MemoryStore.Normalize(body);
            return new LessonDraft(MemoryStore.NormalizeTitle(TitleOrFallback(title, content), content), content, siteOnly);
        }
        catch (CloudToolException)
        {
            return null;
        }
    }

    /// <summary>模型没给标题或标题太长时，用规则开头代替，不因为标题丢掉一条有用的规则。</summary>
    private static string TitleOrFallback(string title, string content)
    {
        if (title.Length is > 0 and <= MemoryStore.MaxTitleLength)
        {
            return title;
        }

        return content.Length <= MemoryStore.InlineContentLength ? "" : content[..40] + "…";
    }

    private static string Shorten(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}
