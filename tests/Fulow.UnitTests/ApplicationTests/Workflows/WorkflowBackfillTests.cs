using FluentAssertions;
using Fulow.Application.Features.Workflows.Backfills;
using Fulow.Application.Workflows;
using Fulow.Domain;
using Milvasoft.Fulow.Sdk.Domain;
using Milvasoft.Fulow.Sdk.Domain.Enums;
using System.Text.Json.Nodes;

namespace Fulow.UnitTests.ApplicationTests.Workflows;

public class WorkflowBackfillTests
{
    private static readonly DateTime _jan1 = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Get_ShouldIncludeBothEndsOfThePeriod()
    {
        var slots = WorkflowBackfillSlots.Get("0 0 2 * * *", "UTC", _jan1, _jan1.AddDays(30).AddHours(2));

        slots.Should().HaveCount(31);
        slots[0].Should().Be(_jan1.AddHours(2));
        slots[^1].Should().Be(_jan1.AddDays(30).AddHours(2));
    }

    [Fact]
    public void Get_ShouldReadTheScheduleInItsTimeZone()
    {
        // 02:00 in Istanbul (UTC+3) is 23:00 UTC of the day before.
        var slots = WorkflowBackfillSlots.Get("0 0 2 * * *", "Europe/Istanbul", _jan1, _jan1.AddDays(2));

        slots.Should().Equal(new DateTime(2026, 1, 1, 23, 0, 0, DateTimeKind.Utc), new DateTime(2026, 1, 2, 23, 0, 0, DateTimeKind.Utc));
    }

    [Fact]
    public void Get_ShouldStopOneAfterTheLimit()
        => WorkflowBackfillSlots.Get("0 * * * * *", "UTC", _jan1, _jan1.AddDays(30), max: 10).Should().HaveCount(11);

    [Fact]
    public void Next_ShouldGoForwardFromTheCursor()
    {
        var backfill = Backfill(newestFirst: false);

        var first = WorkflowBackfillSlots.Next(backfill, 2);
        first.Should().Equal(_jan1, _jan1.AddDays(1));

        backfill.Cursor = first[^1];
        WorkflowBackfillSlots.Next(backfill, 10).Should().Equal(_jan1.AddDays(2), _jan1.AddDays(3), _jan1.AddDays(4));

        backfill.Cursor = _jan1.AddDays(4);
        WorkflowBackfillSlots.Next(backfill, 10).Should().BeEmpty();
    }

    [Fact]
    public void Next_NewestFirst_ShouldGoBackFromTheEnd()
    {
        var backfill = Backfill(newestFirst: true);

        var first = WorkflowBackfillSlots.Next(backfill, 2);
        first.Should().Equal(_jan1.AddDays(4), _jan1.AddDays(3));

        backfill.Cursor = first[^1];
        WorkflowBackfillSlots.Next(backfill, 10).Should().Equal(_jan1.AddDays(2), _jan1.AddDays(1), _jan1);

        backfill.Cursor = _jan1;
        WorkflowBackfillSlots.Next(backfill, 10).Should().BeEmpty();
    }

    [Fact]
    public void Next_WithoutRoom_ShouldStartNothing()
        => WorkflowBackfillSlots.Next(Backfill(newestFirst: false), 0).Should().BeEmpty();

    [Fact]
    public void Count_ShouldCountTheLatestRunOfEachSlot()
    {
        var dto = new WorkflowBackfillDto();

        WorkflowBackfillSlots.Count(dto,
        [
            (_jan1, WorkflowStatus.Failed, _jan1),
            (_jan1, WorkflowStatus.Completed, _jan1.AddHours(1)), // retried, now fine
            (_jan1.AddDays(1), WorkflowStatus.Failed, _jan1),
            (_jan1.AddDays(2), WorkflowStatus.Running, _jan1),
            (_jan1.AddDays(3), WorkflowStatus.Cancelled, _jan1),
            (_jan1.AddDays(4), WorkflowStatus.PartiallyCompleted, _jan1),
        ]);

        dto.Succeeded.Should().Be(1);
        dto.Failed.Should().Be(2);
        dto.Active.Should().Be(1);
        dto.Cancelled.Should().Be(1);
    }

    [Theory]
    [InlineData(WorkflowOverlapPolicy.Skip)]
    [InlineData(WorkflowOverlapPolicy.CancelInProgress)]
    [InlineData(WorkflowOverlapPolicy.Queue)]
    public void Decide_BackfillRunsThatCannotStart_ShouldWait(WorkflowOverlapPolicy policy)
    {
        var workflow = new Workflow { Id = Guid.CreateVersion7(), OverlapPolicy = policy, MaxConcurrentRuns = 1 };
        var backfillId = Guid.CreateVersion7();
        var running = new WorkflowRun { Id = Guid.CreateVersion7(), WorkflowId = workflow.Id, Workflow = workflow, Status = WorkflowStatus.Running, CreatedAt = _jan1 };
        var pending = new WorkflowRun { Id = Guid.CreateVersion7(), WorkflowId = workflow.Id, Workflow = workflow, Status = WorkflowStatus.Pending, CreatedAt = _jan1.AddMinutes(1), BackfillId = backfillId };

        var decision = WorkflowOverlap.Decide([running, pending]);

        decision.Waiting.Should().Contain(pending.Id);
        decision.Skipped.Should().BeEmpty();
        decision.CancelRunning.Should().BeEmpty();
    }

    [Fact]
    public void Context_ShouldExposeTheLogicalDateAndFallBackToTheStart()
    {
        var started = new DateTime(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);
        var template = WorkflowTemplates.ApplyInput("{}", JsonNode.Parse("{\"d\":\"{{ run.logicalDate }}\"}"), new WorkflowExpressionContext(Guid.CreateVersion7(), started, _ => null, null, _jan1.AddHours(2)), DateTimeOffset.UtcNow);
        JsonNode.Parse(template)!["d"]!.GetValue<string>().Should().Be("2026-01-01T02:00:00.000Z");

        var fallback = WorkflowTemplates.ApplyInput("{}", JsonNode.Parse("{\"d\":\"{{ run.logicalDate }}\"}"), new WorkflowExpressionContext(Guid.CreateVersion7(), started, _ => null), DateTimeOffset.UtcNow);
        JsonNode.Parse(fallback)!["d"]!.GetValue<string>().Should().Be("2026-12-21T10:00:00.000Z");
    }

    private static WorkflowBackfill Backfill(bool newestFirst) => new()
    {
        From = _jan1,
        To = _jan1.AddDays(4),
        CronExpression = "0 0 0 * * *",
        TimeZoneId = "UTC",
        MaxParallel = 2,
        NewestFirst = newestFirst,
    };
}
