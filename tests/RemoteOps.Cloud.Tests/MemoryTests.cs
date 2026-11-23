using RemoteOps.Cloud;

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
