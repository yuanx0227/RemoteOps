using RemoteOps.Cloud;
using RemoteOps.Cloud.Data;

namespace RemoteOps.Cloud.Tests;

public class MemoryTests
{
    [Fact]
    public void Normalize_TrimsAndKeepsRule()
    {
        Assert.Equal("化验单号 = 5 + yyyyMMdd + 序号", MemoryStore.Normalize("  化验单号 = 5 + yyyyMMdd + 序号 \n"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void Normalize_RejectsEmpty(string? content)
    {
        Assert.Throws<CloudToolException>(() => MemoryStore.Normalize(content));
    }

    [Fact]
    public void Normalize_RejectsTooLong()
    {
        Assert.Throws<CloudToolException>(() => MemoryStore.Normalize(new string('字', MemoryStore.MaxContentLength + 1)));
    }

    [Theory]
    [InlineData("业务库账号 sa，密码：Abc12345")]
    [InlineData("连接串里 Password=secret123")]
    [InlineData("网关的 api_key: 9f8e7d6c")]
    [InlineData("令牌为 abcdef123456")]
    public void Normalize_RejectsSecrets(string content)
    {
        Assert.Throws<CloudToolException>(() => MemoryStore.Normalize(content));
    }

    [Theory]
    [InlineData("改密码要在系统设置里操作")]
    [InlineData("T_USER 表的 PasswordHash 字段是加密后的值，不要拿它判断问题")]
    public void Normalize_AllowsTalkingAboutPasswordsWithoutValues(string content)
    {
        Assert.Equal(content, MemoryStore.Normalize(content));
    }

    [Theory]
    [InlineData("全局：计量单号 = 3 + yyyyMMdd + 序号", false, "计量单号 = 3 + yyyyMMdd + 序号")]
    [InlineData("站点: A厂的化验数据在 SDICS_GX 库", true, "A厂的化验数据在 SDICS_GX 库")]
    [InlineData("**全局：网关超时多半是电源问题**", false, "网关超时多半是电源问题")]
    public void Lesson_ParsesScopeAndContent(string raw, bool siteOnly, string content)
    {
        LessonDraft? lesson = LessonExtractor.Parse(raw);
        Assert.NotNull(lesson);
        Assert.Equal(siteOnly, lesson.SiteOnly);
        Assert.Equal(content, lesson.Content);
    }

    [Fact]
    public void Lesson_ParsesTitle()
    {
        LessonDraft? lesson = LessonExtractor.Parse("全局：称重数据不上传、排查采集网关时｜网关超时多半是电源问题");
        Assert.NotNull(lesson);
        Assert.Equal("称重数据不上传、排查采集网关时", lesson.Title);
        Assert.Equal("网关超时多半是电源问题", lesson.Content);
    }

    [Fact]
    public void Lesson_FallsBackToContentWhenLongRuleHasNoTitle()
    {
        string rule = new('规', 120);
        LessonDraft? lesson = LessonExtractor.Parse("站点：" + rule);
        Assert.NotNull(lesson);
        Assert.Equal(rule[..40] + "…", lesson.Title);
    }

    [Fact]
    public void Title_RequiredOnlyForLongContent()
    {
        Assert.Equal("", MemoryStore.NormalizeTitle(null, "短规则"));
        Assert.Throws<CloudToolException>(() => MemoryStore.NormalizeTitle(" ", new string('长', MemoryStore.InlineContentLength + 1)));
        Assert.Throws<CloudToolException>(() => MemoryStore.NormalizeTitle(new string('题', MemoryStore.MaxTitleLength + 1), "短规则"));
        Assert.Equal("按单号 查数据时", MemoryStore.NormalizeTitle("  按单号\n 查数据时 ", "短规则"));
    }

    private static Memory Mem(long id, string content, string title = "", int hits = 0, int? siteId = null) =>
        new() { Id = id, Content = content, Title = title, HitCount = hits, SiteId = siteId, UpdatedAt = DateTime.UtcNow.AddMinutes(id) };

    [Fact]
    public void Prompt_ShortInlineLongIndexedFrequentInCore()
    {
        string longText = new('长', 200);
        string prompt = MemoryStore.FormatForPrompt(new[]
        {
            Mem(1, "化验单号 = 5 + yyyyMMdd + 序号"),
            Mem(2, longText, "按化验单号查化验数据时"),
            Mem(3, longText + "核心", "常用的规则", hits: 5),
            Mem(4, longText, "", siteId: 7),
        }, coreChars: 3000, totalChars: 12000);

        Assert.Contains("### 常用记忆", prompt);
        Assert.Contains($"- #3 {longText}核心", prompt);
        Assert.Contains("- #1 化验单号 = 5 + yyyyMMdd + 序号", prompt);
        Assert.Contains("- #2 按化验单号查化验数据时（需读取）", prompt);
        Assert.DoesNotContain($"#2 {longText}", prompt);
        // 没有标题的老记忆用正文开头代替；站点记忆排在全局记忆前面。
        Assert.Contains($"- #4（仅本站点） {longText[..40]}…（需读取）", prompt);
        Assert.True(prompt.IndexOf("#4", StringComparison.Ordinal) < prompt.IndexOf("#1 ", StringComparison.Ordinal));
    }

    [Fact]
    public void Prompt_CoreRespectsBudgetAndMinHits()
    {
        string longText = new('长', 200);
        string prompt = MemoryStore.FormatForPrompt(new[]
        {
            Mem(1, longText, "一次", hits: 1),
            Mem(2, longText, "最多", hits: 9),
            Mem(3, longText, "其次", hits: 8),
        }, coreChars: 300, totalChars: 12000);

        Assert.Contains($"- #2 {longText}", prompt);
        Assert.Contains("- #3 其次（需读取）", prompt);
        Assert.Contains("- #1 一次（需读取）", prompt);
    }

    [Fact]
    public void Prompt_DropsLeastUsedWhenOverTotal()
    {
        var all = Enumerable.Range(1, 50).Select(i => Mem(i, new string('长', 100), $"标题{i:00}", hits: i == 1 ? 1 : 0)).ToList();
        string prompt = MemoryStore.FormatForPrompt(all, coreChars: 0, totalChars: 200);
        Assert.Contains("#1 标题01", prompt);
        Assert.Contains("条较少用到的记忆超出长度上限", prompt);
    }

    [Theory]
    [InlineData("无")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("这次是偶发故障，没有规则")]
    [InlineData("全局：")]
    [InlineData("全局：数据库密码：abc123456")]
    public void Lesson_ReturnsNullWhenNothingUsable(string? raw)
    {
        Assert.Null(LessonExtractor.Parse(raw));
    }

    [Theory]
    [InlineData("标题：报表服务启动失败。", "报表服务启动失败")]
    [InlineData("“3 号线 PLC 通讯中断”", "3 号线 PLC 通讯中断")]
    [InlineData("**数据不刷新**\n解释……", "数据不刷新")]
    public void Title_IsCleaned(string raw, string expected)
    {
        Assert.Equal(expected, TitleGenerator.Clean(raw));
    }

    [Fact]
    public void Title_IsTruncated()
    {
        string? title = TitleGenerator.Clean(new string('长', 40));
        Assert.Equal(TitleGenerator.MaxLength + 1, title!.Length);
        Assert.EndsWith("…", title);
    }
}
