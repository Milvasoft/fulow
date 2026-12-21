using Fulow.Application.Features.Workflows.Backfills;
using Fulow.Domain;
using Fulow.Application.Features.Workflows.TriggerWorkflow;
using Fulow.Application.Interfaces;
using Fulow.Infrastructure.Persistence.Context;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Milvasoft.Core.Abstractions;
using System.Text.Json.Nodes;

namespace Fulow.Infrastructure.BackgroundServices;

/// <content>
/// Starting the runs of backfills.
/// </content>
public partial class WorkflowEngineService
{
    /// <summary>
    /// Starts runs for the next slots of every running backfill, up to its limit of active runs, and ends backfills whose
    /// runs are all done.
    /// </summary>
    private async Task CheckBackfillsAsync(CancellationToken cancellationToken)
    {
        await using var scope = _serviceProvider.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<FulowDbContext>();

        var backfills = await dbContext.WorkflowBackfills.AsNoTracking()
                                                         .Where(b => b.Status == WorkflowBackfillStatus.Running)
                                                         .OrderBy(b => b.CreatedAt)
                                                         .Take(100)
                                                         .ToListAsync(cancellationToken);

        foreach (var backfill in backfills)
        {
            try
            {
                await AdvanceBackfillAsync(scope.ServiceProvider, dbContext, backfill, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _metrics.RecordServiceError(ServiceName, "Backfill_Check_Failed");
                _logger.Error(ex, "Error advancing backfill {BackfillId}", backfill.Id);
            }
        }
    }

    private async Task AdvanceBackfillAsync(IServiceProvider services, FulowDbContext dbContext, WorkflowBackfill backfill, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;

        var workflow = await dbContext.Workflows.AsNoTracking()
                                                .Where(w => w.Id == backfill.WorkflowId)
                                                .Select(w => new { w.IsActive })
                                                .FirstOrDefaultAsync(cancellationToken);

        if (workflow == null)
        {
            await EndBackfillAsync(dbContext, backfill.Id, WorkflowBackfillStatus.Cancelled, "The workflow was deleted.", now, cancellationToken);
            return;
        }

        if (!workflow.IsActive)
        {
            // Turned off for a while: the backfill waits for the user to resume it.
            await EndBackfillAsync(dbContext, backfill.Id, WorkflowBackfillStatus.Paused, "Paused because the workflow is not active. Resume it once the workflow is active again.", null, cancellationToken);
            return;
        }

        var runs = await dbContext.WorkflowRuns.AsNoTracking()
                                               .Where(r => r.BackfillId == backfill.Id)
                                               .Select(r => new { r.LogicalDate, r.Status, r.CreatedAt })
                                               .ToListAsync(cancellationToken);

        var latest = runs.GroupBy(r => r.LogicalDate).Select(g => g.MaxBy(r => r.CreatedAt)).ToList();
        var active = latest.Count(r => r.Status is WorkflowStatus.Pending or WorkflowStatus.Running);

        if (backfill.StopOnFailure && latest.FirstOrDefault(r => r.Status is WorkflowStatus.Failed or WorkflowStatus.PartiallyCompleted) is { } failed)
        {
            await EndBackfillAsync(dbContext, backfill.Id, WorkflowBackfillStatus.Failed, $"Stopped because the run for {failed.LogicalDate:yyyy-MM-dd HH:mm:ss} UTC failed.", now, cancellationToken);
            return;
        }

        var next = WorkflowBackfillSlots.Next(backfill, backfill.MaxParallel - active);

        if (next.Count == 0)
        {
            if (active == 0)
                await EndBackfillAsync(dbContext, backfill.Id, WorkflowBackfillStatus.Completed, null, now, cancellationToken);

            return;
        }

        // Claim the slots before starting them, so that two engine instances do not both start them.
        var cursor = backfill.Cursor;
        var claimed = await dbContext.WorkflowBackfills.Where(b => b.Id == backfill.Id && b.Status == WorkflowBackfillStatus.Running && b.Cursor == cursor)
                                                       .ExecuteUpdateAsync(s => s.SetProperty(b => b.Cursor, (DateTime?)next[^1])
                                                                                 .SetProperty(b => b.StartedSlots, b => b.StartedSlots + next.Count), cancellationToken);

        if (claimed == 0)
            return;

        var mediator = services.GetRequiredService<IMediator>();
        var projectContext = services.GetRequiredService<IProjectContext>();

        foreach (var slot in next)
        {
            var command = new TriggerWorkflowCommand
            {
                WorkflowId = backfill.WorkflowId,
                Reason = $"Backfill {slot:yyyy-MM-dd HH:mm:ss} UTC",
                Input = backfill.Input == null ? null : JsonNode.Parse(backfill.Input),
                LogicalDate = slot,
                BackfillId = backfill.Id,
                ShouldLogActivity = false,
            };

            using (projectContext.EnterProjectScope(backfill.ProjectId))
            {
                var response = await mediator.Send(command, cancellationToken);

                if (!response.IsSuccess)
                {
                    var message = response.Messages?.FirstOrDefault()?.Message ?? "The run could not be started.";

                    await EndBackfillAsync(dbContext, backfill.Id, WorkflowBackfillStatus.Paused, $"Paused: the run for {slot:yyyy-MM-dd HH:mm:ss} UTC could not be started. {message}", null, cancellationToken);
                    return;
                }
            }
        }

        _logger.Debug("Backfill {BackfillId} started {Count} run(s)", backfill.Id, next.Count);
    }

    private static Task EndBackfillAsync(FulowDbContext dbContext, Guid id, WorkflowBackfillStatus status, string error, DateTime? finishedAt, CancellationToken cancellationToken)
        => dbContext.WorkflowBackfills.Where(b => b.Id == id && b.Status == WorkflowBackfillStatus.Running)
                                      .ExecuteUpdateAsync(s => s.SetProperty(b => b.Status, status)
                                                                .SetProperty(b => b.Error, error == null ? null : error.Length > 1000 ? error.Substring(0, 1000) : error)
                                                                .SetProperty(b => b.FinishedAt, finishedAt), cancellationToken);
}
