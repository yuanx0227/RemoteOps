using System.Text;

namespace RemoteOps.Cloud;

/// <summary>
/// 原型阶段的知识库：直接读取 Markdown 文件放进提示词。
/// knowledge/common/*.md 对所有站点生效，knowledge/&lt;siteId&gt;/*.md 只对该站点生效。
/// 每次新建会话时重新读取，改了文件不用重启。知识多了以后再换成检索（pgvector 等）。
/// </summary>
public sealed class KnowledgeStore(string rootDir, int maxChars)
{
    public string Load(string siteId)
    {
        var sb = new StringBuilder();
        foreach (string dir in new[] { Path.Combine(rootDir, "common"), Path.Combine(rootDir, siteId) })
        {
            if (!Directory.Exists(dir))
            {
                continue;
            }

            foreach (string file in Directory.EnumerateFiles(dir, "*.md").OrderBy(f => f, StringComparer.Ordinal))
            {
                sb.AppendLine($"### {Path.GetFileNameWithoutExtension(file)}");
                sb.AppendLine(File.ReadAllText(file, Encoding.UTF8).Trim());
                sb.AppendLine();
            }
        }

        if (sb.Length <= maxChars)
        {
            return sb.ToString();
        }

        return sb.ToString(0, maxChars) + $"\n…（知识库超过 {maxChars} 字符，后面的内容未加载）";
    }
}
