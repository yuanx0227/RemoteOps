using RemoteOps.Cloud;
using RemoteOps.Cloud.Data;

namespace RemoteOps.Cloud.Tests;

/// <summary>第二期：评价计分影响排序、写入去重、后台整理（docs/adr/0013）。</summary>
public class MemoryCurationTests
{
    private static readonly DateTime Now = new(2026, 11, 24, 0, 0, 0, DateTimeKind.Utc);

    private static Memory Mem(long id, string content, string title = "", int hits = 0, int helpful = 0, int harmful = 0,
        int? siteId = null, DateTime? lastUsed = null, DateTime? created = null) => new()
    {
        Id = id, Content = content, Title = title, HitCount = hits, Helpful = helpful, Harmful = harmful, SiteId = siteId,
        LastUsedAt = lastUsed, CreatedAt = created ?? Now, UpdatedAt = Now.AddMinutes(id),
    };

    [Fact]
    public void Prompt_DoubtfulMemoryLeavesCoreAndIsFlagged()
    {
        string longText = new('长', 200);
        string prompt = MemoryStore.FormatForPrompt(new[]
        {
            Mem(1, longText, "常读但常错", hits: 9, helpful: 1, harmful: 3),
            Mem(2, longText, "常读且答对", hits: 3, helpful: 2),
        }, coreChars: 3000, totalChars: 12000);

        Assert.Contains($"- #2 {longText}", prompt);
        Assert.Contains("- #1 常读但常错（需读取）（用过它的排查有 3 次答错，用前先取证核实）", prompt);
    }

    [Fact]
    public void Prompt_IndexOrderedByRank()
    {
        string longText = new('长', 200);
        string prompt = MemoryStore.FormatForPrompt(new[]
        {
            Mem(1, longText, "读得多但答错", hits: 1, harmful: 1),
            Mem(2, longText, "帮上过忙", hits: 1, helpful: 1),
        }, coreChars: 0, totalChars: 12000);

        Assert.True(prompt.IndexOf("#2", StringComparison.Ordinal) < prompt.IndexOf("#1", StringComparison.Ordinal));
    }

    [Fact]
    public void Similar_FindsNearDuplicateButNotUnrelated()
    {
        var all = new[]
        {
            Mem(1, "化验单号 = 5 + yyyyMMdd + 序号", "按化验单号查化验数据时"),
            Mem(2, "3 号线 PLC 通讯中断时先查交换机端口指示灯", "PLC 通讯中断时"),
        };

        List<Memory> found = MemoryStore.Similar(all, "按化验单号查数据时", "化验单号由 5 + yyyyMMdd + 序号组成", 3);
        Assert.Equal(new long[] { 1 }, found.Select(m => m.Id));
        Assert.Empty(MemoryStore.Similar(all, "", "报表服务启动失败多半是 IIS 应用池被停", 3));
    }

    [Fact]
    public void Similarity_IgnoresPunctuationAndCase()
    {
        Assert.Equal(1.0, MemoryStore.Similarity("SDICS_GX 库", "sdics gx库"), 3);
        Assert.Equal(0.0, MemoryStore.Similarity("", "任何内容"));
    }

    private static readonly LessonDraft GlobalDraft = new("称重数据不上传时", "网关超时多半是电源问题", false);
    private static readonly LessonDraft SiteDraft = new("称重数据不上传时", "A厂网关在配电柜二层", true);

    [Fact]
    public void Decision_ParsesMergeReplaceSkipAndAdd()
    {
        var similar = new[] { Mem(3, "网关超时要查电源", "排查采集网关时") };

        LessonDecision merge = LessonExtractor.ParseDecision("合并 #3：排查采集网关超时时｜网关超时多半是电源问题，先查电源", GlobalDraft, similar);
        Assert.Equal(LessonAction.Merge, merge.Action);
        Assert.Equal(3, merge.TargetId);
        Assert.Equal("排查采集网关超时时", merge.Title);
        Assert.Equal("网关超时多半是电源问题，先查电源", merge.Content);

        Assert.Equal(LessonAction.Replace, LessonExtractor.ParseDecision("替换 #3: 标题|新规则", GlobalDraft, similar).Action);
        Assert.Equal(LessonAction.Skip, LessonExtractor.ParseDecision("放弃", GlobalDraft, similar).Action);
        Assert.Equal(LessonAction.Add, LessonExtractor.ParseDecision("新增", GlobalDraft, similar).Action);
    }

    [Theory]
    [InlineData("合并 #9：标题｜规则")]       // 编号不在候选里
    [InlineData("合并 #3：标题｜密码：abc12345")] // 内容不合格
    [InlineData("乱七八糟")]
    public void Decision_FallsBackToAdd(string raw)
    {
        var similar = new[] { Mem(3, "网关超时要查电源", "排查采集网关时") };
        Assert.Equal(LessonAction.Add, LessonExtractor.ParseDecision(raw, GlobalDraft, similar).Action);
    }

    [Fact]
    public void Decision_SiteLessonNeverMergesIntoGlobal()
    {
        var similar = new[] { Mem(3, "网关位置见现场图纸", "找采集网关时") };
        Assert.Equal(LessonAction.Add, LessonExtractor.ParseDecision("合并 #3：标题｜规则", SiteDraft, similar).Action);
    }

    [Theory]
    [InlineData(null, 0, false, false, false)]   // 从没整理过、没有理由
    [InlineData(null, 0, true, false, true)]     // 从没整理过、超出长度上限
    [InlineData(null, 0, false, true, true)]     // 从没整理过、有长记忆没标题
    [InlineData(-0.5, 50, true, true, false)]    // 半小时前刚整理过
    [InlineData(-2.0, 10, false, false, true)]     // 变更够多
    [InlineData(-2.0, 3, true, false, false)]      // 超限，但距上次不到一天
    [InlineData(-30.0, 3, true, false, true)]      // 超限，超过一天且有变更
    [InlineData(-30.0, 0, true, false, false)]     // 超限，但上次之后没有变化，整理也不会更好
    public void Curation_IsDue(double? hoursAgo, int changes, bool overBudget, bool untitled, bool expected)
    {
        DateTime? last = hoursAgo is double h ? Now.AddHours(h) : null;
        Assert.Equal(expected, MemoryCurator.IsDue(Now, last, changes, 10, overBudget, untitled));
    }

    [Fact]
    public void Curation_CanPrune()
    {
        string longText = new('长', 200);
        DateTime old = Now.AddDays(-100);
        Assert.True(MemoryCurator.CanPrune(Mem(1, "短", harmful: 2, helpful: 1), Now));
        Assert.False(MemoryCurator.CanPrune(Mem(2, "短", harmful: 1), Now));
        Assert.True(MemoryCurator.CanPrune(Mem(3, longText, created: old), Now));
        Assert.False(MemoryCurator.CanPrune(Mem(4, longText, created: Now.AddDays(-10)), Now));
        // 短记忆直接显示在索引里、常用的直接放正文，不会被读到，不能按「没用过」清理。
        Assert.False(MemoryCurator.CanPrune(Mem(5, "短规则", created: old), Now));
        Assert.False(MemoryCurator.CanPrune(Mem(6, longText, hits: 5, created: old, lastUsed: old), Now));
        Assert.False(MemoryCurator.CanPrune(Mem(7, longText, helpful: 1, created: old), Now));
    }

    [Fact]
    public void Curation_ParsesOpsFromFencedJson()
    {
        List<CurationOp> ops = MemoryCurator.ParseOps("""
            好的，整理如下：
            ```json
            [{"op":"merge","ids":[3,8],"title":"按化验单号查数据时","content":"合并后","reason":"重复"},
             {"op":"retitle","id":5,"title":"新标题","reason":"原标题太笼统"},
             {"op":"delete","ids":[9]},
             {"op":"rewrite","ids":[1]},
             {"op":"delete","ids":[]}]
            ```
            """);

        Assert.Equal(new[] { "merge", "retitle", "delete" }, ops.Select(o => o.Op));
        Assert.Equal(new long[] { 3, 8 }, ops[0].Ids);
        Assert.Equal(new long[] { 5 }, ops[1].Ids);
        Assert.Equal("", ops[2].Reason);
        Assert.Empty(MemoryCurator.ParseOps("没有需要整理的"));
        Assert.Empty(MemoryCurator.ParseOps("[不是 JSON]"));
    }

    [Fact]
    public void Curation_ChecksOps()
    {
        string longText = new('长', 200);
        var byId = new[]
        {
            Mem(1, "全局规则", "标题一"),
            Mem(2, "全局规则二"),
            Mem(3, "站点规则", siteId: 7),
            Mem(4, longText, "常用", hits: 5),
            Mem(5, "错得多", harmful: 3),
        }.ToDictionary(m => m.Id);
        var none = new HashSet<long>();

        Assert.Null(MemoryCurator.Check(new CurationOp("merge", new long[] { 1, 2 }, "t", "合并后", ""), byId, none, Now));
        Assert.NotNull(MemoryCurator.Check(new CurationOp("merge", new long[] { 1, 3 }, "t", "合并后", ""), byId, none, Now));
        Assert.NotNull(MemoryCurator.Check(new CurationOp("merge", new long[] { 1 }, "t", "合并后", ""), byId, none, Now));
        Assert.NotNull(MemoryCurator.Check(new CurationOp("merge", new long[] { 1, 99 }, "t", "合并后", ""), byId, none, Now));
        Assert.NotNull(MemoryCurator.Check(new CurationOp("retitle", new long[] { 1 }, "标题一", null, ""), byId, none, Now));
        Assert.Null(MemoryCurator.Check(new CurationOp("retitle", new long[] { 2 }, "新标题", null, ""), byId, none, Now));
        Assert.NotNull(MemoryCurator.Check(new CurationOp("delete", new long[] { 4 }, null, null, ""), byId, none, Now));
        Assert.Null(MemoryCurator.Check(new CurationOp("delete", new long[] { 5 }, null, null, ""), byId, none, Now));
        Assert.NotNull(MemoryCurator.Check(new CurationOp("delete", new long[] { 5 }, null, null, ""), byId, new HashSet<long> { 5 }, Now));
    }
}
