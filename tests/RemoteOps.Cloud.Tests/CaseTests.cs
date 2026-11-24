using RemoteOps.Cloud;
using RemoteOps.Cloud.Data;

namespace RemoteOps.Cloud.Tests;

public class CaseTests
{
    [Fact]
    public void Running_case_cannot_be_deleted()
    {
        string? reason = CaseService.DeleteBlocker(running: true, Array.Empty<string>());
        Assert.NotNull(reason);
        Assert.Contains("停止", reason);
    }

    [Fact]
    public void Case_with_change_being_executed_cannot_be_deleted()
    {
        string? reason = CaseService.DeleteBlocker(false, new[] { ChangeStatus.Executed, ChangeStatus.Approved });
        Assert.NotNull(reason);
        Assert.Contains("执行", reason);
    }

    [Theory]
    [InlineData]
    [InlineData(ChangeStatus.Pending)]
    [InlineData(ChangeStatus.Executed, ChangeStatus.Failed, ChangeStatus.Denied, ChangeStatus.Rejected, ChangeStatus.Expired)]
    public void Idle_case_can_be_deleted(params string[] changeStatuses)
    {
        // 等待确认的变更不挡删除（删除时先作废），已经有结果的更不挡。
        Assert.Null(CaseService.DeleteBlocker(false, changeStatuses));
    }

    [Fact]
    public void Default_list_hides_archived_and_archived_list_shows_only_them()
    {
        IQueryable<Case> all = new[]
        {
            new Case { Id = 1 },
            new Case { Id = 2, ArchivedAt = DateTime.UtcNow },
            new Case { Id = 3, Status = CaseStatus.Closed },
        }.AsQueryable();

        Assert.Equal(new long[] { 1, 3 }, all.WhereArchived(false).Select(c => c.Id).ToArray());
        Assert.Equal(new long[] { 2 }, all.WhereArchived(true).Select(c => c.Id).ToArray());
    }
}
