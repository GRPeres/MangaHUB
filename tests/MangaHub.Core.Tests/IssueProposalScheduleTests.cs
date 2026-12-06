using MangaHub.Core.Models;

namespace MangaHub.Core.Tests;

public sealed class IssueProposalScheduleTests
{
    [Fact]
    public void DueBatchCanStartWithoutAGlobalReviewGate()
    {
        var now = DateTimeOffset.UtcNow;
        var schedule = new IssueProposalSchedule { Enabled = true, NextRunAt = now.AddHours(-1) };
        Assert.True(schedule.CanStart(now));
    }

    [Fact]
    public void DisabledEarlyAndInFlightBatchesCannotStart()
    {
        var now = DateTimeOffset.UtcNow;
        var schedule = new IssueProposalSchedule();
        Assert.False(schedule.CanStart(now));
        schedule.Enabled = true;
        schedule.NextRunAt = now.AddMinutes(1);
        Assert.False(schedule.CanStart(now));
        schedule.RunId = Guid.NewGuid();
        Assert.False(schedule.CanStart(now.AddMinutes(2)));
    }
}
