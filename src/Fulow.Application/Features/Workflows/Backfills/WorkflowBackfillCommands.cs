using FluentValidation;
using Fulow.Application.Features.Workflows.CancelWorkflow;
using Fulow.Application.Features.Workflows.RerunWorkflow;
using Fulow.Application.Utils.Scheduling;
using Fulow.Application.Workflows;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Milvasoft.Components.CQRS.Command;
using Milvasoft.Components.CQRS.Query;
using Milvasoft.Components.Rest.MilvaResponse;
using Milvasoft.Core.Abstractions;
using Milvasoft.Interception.Interceptors.Logging;
using System.Text.Json.Nodes;

namespace Fulow.Application.Features.Workflows.Backfills;

/// <summary>
/// A backfill with where its runs stand.
/// </summary>
public record WorkflowBackfillDto
{
    /// <summary>Id of the backfill.</summary>
    public Guid Id { get; set; }

    /// <summary>The workflow it runs.</summary>
    public Guid WorkflowId { get; set; }

    /// <summary>First time of the period (UTC).</summary>
    public DateTime From { get; set; }

    /// <summary>Last time of the period (UTC).</summary>
    public DateTime To { get; set; }

    /// <summary>The schedule whose slots are run.</summary>
    public string CronExpression { get; set; }

    /// <summary>Time zone the schedule is read in.</summary>
    public string TimeZoneId { get; set; }

    /// <summary>Most runs active at once.</summary>
    public int MaxParallel { get; set; }

    /// <summary>Whether the newest slot runs first.</summary>
    public bool NewestFirst { get; set; }

    /// <summary>Whether the first failed run stops it.</summary>
    public bool StopOnFailure { get; set; }

    /// <summary>Where it stands.</summary>
    public WorkflowBackfillStatus Status { get; set; }

    /// <summary>Why it stopped.</summary>
    public string Error { get; set; }

    /// <summary>Slots of the period.</summary>
    public int TotalSlots { get; set; }

    /// <summary>Slots that got a run.</summary>
    public int StartedSlots { get; set; }

    /// <summary>Slots whose latest run completed.</summary>
    public int Succeeded { get; set; }

    /// <summary>Slots whose latest run failed.</summary>
    public int Failed { get; set; }

    /// <summary>Slots whose latest run was cancelled or skipped.</summary>
    public int Cancelled { get; set; }

    /// <summary>Slots whose latest run is pending or running.</summary>
    public int Active { get; set; }

    /// <summary>Who started it.</summary>
    public string CreatedBy { get; set; }

    /// <summary>When it was started.</summary>
    public DateTime CreatedAt { get; set; }

    /// <summary>When it completed or stopped.</summary>
    public DateTime? FinishedAt { get; set; }

    /// <summary>The first slots, for a preview (<see cref="CreateWorkflowBackfillCommand.DryRun"/>).</summary>
    public List<DateTime> PreviewSlots { get; set; }
}

/// <summary>
/// The slots of a backfill.
/// </summary>
public static class WorkflowBackfillSlots
{
    /// <summary>
    /// The times <paramref name="cronExpression"/> fires between <paramref name="fromUtc"/> and <paramref name="toUtc"/>, both
    /// included, at most <paramref name="max"/> + 1 of them (one more tells that there are too many).
    /// </summary>
    public static List<DateTime> Get(string cronExpression, string timeZoneId, DateTime fromUtc, DateTime toUtc, int max = WorkflowBackfill.MaxSlots)
        => [.. ZonedCron.GetOccurrences(ZonedCron.Parse(cronExpression), fromUtc, toUtc, ZonedCron.ResolveTimeZone(timeZoneId), fromInclusive: true).Take(max + 1)];

    /// <summary>
    /// The next slots to start after <paramref name="cursor"/> (null: none started yet), in the order of the backfill.
    /// </summary>
    public static List<DateTime> Next(WorkflowBackfill backfill, int count)
    {
        if (count <= 0)
            return [];

        var zone = ZonedCron.ResolveTimeZone(backfill.TimeZoneId);
        var expression = ZonedCron.Parse(backfill.CronExpression);

        if (!backfill.NewestFirst)
        {
            var from = backfill.Cursor ?? backfill.From;

            return [.. ZonedCron.GetOccurrences(expression, from, backfill.To, zone, fromInclusive: backfill.Cursor == null).Take(count)];
        }

        // Newest first: the slots before the cursor, latest first. There are at most MaxSlots, so they are listed.
        var end = backfill.Cursor ?? backfill.To.AddTicks(1);

        return [.. ZonedCron.GetOccurrences(expression, backfill.From, backfill.To, zone, fromInclusive: true).Where(s => s < end).Reverse().Take(count)];
    }

    /// <summary>
    /// Fills the counts of <paramref name="dto"/> from the runs of the backfill: for each slot its latest run counts.
    /// </summary>
    public static void Count(WorkflowBackfillDto dto, IEnumerable<(DateTime? LogicalDate, WorkflowStatus Status, DateTime CreatedAt)> runs)
    {
        foreach (var latest in runs.GroupBy(r => r.LogicalDate).Select(g => g.MaxBy(r => r.CreatedAt)))
        {
            switch (latest.Status)
            {
                case WorkflowStatus.Completed:
                    dto.Succeeded++;
                    break;
                case WorkflowStatus.Failed or WorkflowStatus.PartiallyCompleted:
                    dto.Failed++;
                    break;
                case WorkflowStatus.Pending or WorkflowStatus.Running:
                    dto.Active++;
                    break;
                default:
                    dto.Cancelled++;
                    break;
            }
        }
    }

    /// <summary>
    /// The DTO of a backfill, without counts.
    /// </summary>
    public static WorkflowBackfillDto ToDto(WorkflowBackfill b) => new()
    {
        Id = b.Id,
        WorkflowId = b.WorkflowId,
        From = b.From,
        To = b.To,
        CronExpression = b.CronExpression,
        TimeZoneId = b.TimeZoneId,
        MaxParallel = b.MaxParallel,
        NewestFirst = b.NewestFirst,
        StopOnFailure = b.StopOnFailure,
        Status = b.Status,
        Error = b.Error,
        TotalSlots = b.TotalSlots,
        StartedSlots = b.StartedSlots,
        CreatedBy = b.CreatedBy,
        CreatedAt = b.CreatedAt,
        FinishedAt = b.FinishedAt,
    };
}

/// <summary>
/// Starts a backfill: runs the workflow once for every slot of its schedule in a period.
/// </summary>
public record CreateWorkflowBackfillCommand : ICommand<WorkflowBackfillDto>
{
    /// <summary>The workflow to run.</summary>
    public Guid WorkflowId { get; set; }

    /// <summary>First time of the period (UTC), included.</summary>
    public DateTime From { get; set; }

    /// <summary>Last time of the period (UTC), included.</summary>
    public DateTime To { get; set; }

    /// <summary>The schedule whose slots are run, with seconds (6 fields). Null uses the workflow's schedule.</summary>
    public string CronExpression { get; set; }

    /// <summary>Time zone of the schedule. Null uses the workflow's.</summary>
    public string TimeZoneId { get; set; }

    /// <summary>Most runs active at once, 1 to 20.</summary>
    public int MaxParallel { get; set; } = 1;

    /// <summary>Whether the newest slot runs first.</summary>
    public bool NewestFirst { get; set; }

    /// <summary>Whether the first failed run stops the backfill.</summary>
    public bool StopOnFailure { get; set; }

    /// <summary>Input of every run. Null uses the workflow's schedule input.</summary>
    [LogMasked]
    public JsonNode Input { get; set; }

    /// <summary>Only work out the slots: nothing is started.</summary>
    public bool DryRun { get; set; }
}

/// <summary>
/// Validator for <see cref="CreateWorkflowBackfillCommand"/>.
/// </summary>
public sealed class CreateWorkflowBackfillCommandValidator : AbstractValidator<CreateWorkflowBackfillCommand>
{
    /// <inheritdoc cref="CreateWorkflowBackfillCommandValidator"/>
    public CreateWorkflowBackfillCommandValidator()
    {
        RuleFor(x => x.WorkflowId).NotEmpty();
        RuleFor(x => x.To).GreaterThanOrEqualTo(x => x.From).WithMessage("The end of the period must not be before its start.");
        RuleFor(x => x.MaxParallel).InclusiveBetween(1, WorkflowBackfill.MaxParallelLimit);
        RuleFor(x => x.CronExpression).MaximumLength(200)
                                      .Must(c => c == null || ZonedCron.TryParse(c, out _))
                                      .WithMessage("The schedule is not a valid cron expression with seconds (6 fields).");
        RuleFor(x => x.TimeZoneId).Must(z => z == null || ZonedCron.IsValidTimeZoneId(z)).WithMessage("Unknown time zone.");
    }
}

/// <summary>
/// Handles <see cref="CreateWorkflowBackfillCommand"/>.
/// </summary>
[Log]
[UserActivityTrack(UserActivity.TriggerWorkflow)]
public record CreateWorkflowBackfillCommandHandler(IFulowRepositoryBase<Workflow> WorkflowRepository,
                                                   IFulowDbContextAccessor DbContextAccessor,
                                                   IHttpContextAccessor HttpContextAccessor = null) : IInterceptable, ICommandHandler<CreateWorkflowBackfillCommand, WorkflowBackfillDto>
{
    /// <inheritdoc/>
    public async Task<Response<WorkflowBackfillDto>> Handle(CreateWorkflowBackfillCommand request, CancellationToken cancellationToken)
    {
        var workflow = await WorkflowRepository.GetByIdAsync(request.WorkflowId, projection: Workflow.Projections.Trigger, cancellationToken: cancellationToken);

        if (workflow == null)
            return Response<WorkflowBackfillDto>.Error(null, "Workflow not found.");

        if (!workflow.IsActive)
            return Response<WorkflowBackfillDto>.Error(null, "Workflow is not active.");

        var cron = string.IsNullOrWhiteSpace(request.CronExpression) ? workflow.CronExpression : request.CronExpression.Trim();

        if (string.IsNullOrWhiteSpace(cron))
            return Response<WorkflowBackfillDto>.Error(null, "The workflow has no schedule. Give the schedule whose slots the backfill runs.");

        var zone = request.TimeZoneId ?? workflow.TimeZoneId;
        var from = DateTime.SpecifyKind(request.From.ToUniversalTime(), DateTimeKind.Utc);
        var to = DateTime.SpecifyKind(request.To.ToUniversalTime(), DateTimeKind.Utc);
        var slots = WorkflowBackfillSlots.Get(cron, zone, from, to);

        if (slots.Count == 0)
            return Response<WorkflowBackfillDto>.Error(null, "The schedule has no slot in the period.");

        if (slots.Count > WorkflowBackfill.MaxSlots)
            return Response<WorkflowBackfillDto>.Error(null, $"The period has more than {WorkflowBackfill.MaxSlots} slots. Choose a shorter period or a sparser schedule.");

        var input = request.Input ?? (workflow.ScheduleInput == null ? null : JsonNode.Parse(workflow.ScheduleInput));
        var inputErrors = WorkflowInputSchema.Validate(workflow.Definition?.InputSchema, input);

        if (inputErrors.Count > 0)
            return Response<WorkflowBackfillDto>.Error(null, $"The input is not valid. {string.Join(' ', inputErrors)}");

        var backfill = new WorkflowBackfill
        {
            Id = Guid.CreateVersion7(),
            ProjectId = workflow.ProjectId,
            WorkflowId = workflow.Id,
            From = from,
            To = to,
            CronExpression = cron,
            TimeZoneId = zone,
            MaxParallel = request.MaxParallel,
            NewestFirst = request.NewestFirst,
            StopOnFailure = request.StopOnFailure,
            Input = input?.ToJsonString(),
            TotalSlots = slots.Count,
            Status = WorkflowBackfillStatus.Running,
            CreatedBy = HttpContextAccessor?.HttpContext?.User?.Identity?.Name,
            CreatedAt = DateTime.UtcNow,
        };

        var dto = WorkflowBackfillSlots.ToDto(backfill);

        dto.PreviewSlots = [.. (request.NewestFirst ? Enumerable.Reverse(slots) : slots).Take(20)];

        if (request.DryRun)
            return Response<WorkflowBackfillDto>.Success(dto, $"The backfill would run {slots.Count} slot(s).");

        var context = DbContextAccessor.GetDbContext();

        context.Set<WorkflowBackfill>().Add(backfill);
        await context.SaveChangesAsync(cancellationToken);

        return Response<WorkflowBackfillDto>.Success(dto, $"Backfill started: {slots.Count} slot(s).");
    }
}

/// <summary>
/// The backfills of a workflow, newest first.
/// </summary>
public record GetWorkflowBackfillListQuery : IQuery<List<WorkflowBackfillDto>>
{
    /// <summary>The workflow. Null lists those of every workflow of the project.</summary>
    public Guid? WorkflowId { get; set; }

    /// <summary>Most backfills to list, 1 to 100.</summary>
    public int Take { get; set; } = 20;
}

/// <summary>
/// Handles <see cref="GetWorkflowBackfillListQuery"/>.
/// </summary>
public record GetWorkflowBackfillListQueryHandler(IFulowDbContextAccessor DbContextAccessor) : IInterceptable, IQueryHandler<GetWorkflowBackfillListQuery, List<WorkflowBackfillDto>>
{
    /// <inheritdoc/>
    public async Task<Response<List<WorkflowBackfillDto>>> Handle(GetWorkflowBackfillListQuery request, CancellationToken cancellationToken)
    {
        var context = DbContextAccessor.GetDbContext();
        var take = Math.Clamp(request.Take, 1, 100);

        var query = context.Set<WorkflowBackfill>().AsNoTracking();

        if (request.WorkflowId is Guid workflowId)
            query = query.Where(b => b.WorkflowId == workflowId);

        var backfills = await query.OrderByDescending(b => b.CreatedAt).Take(take).ToListAsync(cancellationToken);
        var ids = backfills.Select(b => b.Id).ToList();

        var runs = await context.Set<WorkflowRun>().AsNoTracking()
                                .Where(r => r.BackfillId != null && ids.Contains(r.BackfillId.Value))
                                .Select(r => new { r.BackfillId, r.LogicalDate, r.Status, r.CreatedAt })
                                .ToListAsync(cancellationToken);

        var byBackfill = runs.ToLookup(r => r.BackfillId.Value);
        var result = new List<WorkflowBackfillDto>(backfills.Count);

        foreach (var backfill in backfills)
        {
            var dto = WorkflowBackfillSlots.ToDto(backfill);

            WorkflowBackfillSlots.Count(dto, byBackfill[backfill.Id].Select(r => (r.LogicalDate, r.Status, r.CreatedAt)));
            result.Add(dto);
        }

        return Response<List<WorkflowBackfillDto>>.Success(result);
    }
}

/// <summary>
/// What to do with a backfill.
/// </summary>
public enum WorkflowBackfillAction : byte
{
    /// <summary>Start no more runs; started runs go on.</summary>
    Pause = 0,

    /// <summary>Go on starting runs.</summary>
    Resume = 1,

    /// <summary>Stop it and cancel its active runs.</summary>
    Cancel = 2,

    /// <summary>Run again every slot whose latest run failed, then finish as before.</summary>
    RetryFailed = 3,
}

/// <summary>
/// Pauses, resumes or cancels a backfill, or runs its failed slots again.
/// </summary>
public record ChangeWorkflowBackfillCommand : ICommand<WorkflowBackfillDto>
{
    /// <summary>Id of the backfill.</summary>
    public Guid Id { get; set; }

    /// <summary>What to do.</summary>
    public WorkflowBackfillAction Action { get; set; }
}

/// <summary>
/// Handles <see cref="ChangeWorkflowBackfillCommand"/>.
/// </summary>
[Log]
[UserActivityTrack(UserActivity.TriggerWorkflow)]
public record ChangeWorkflowBackfillCommandHandler(IFulowDbContextAccessor DbContextAccessor, IMediator Mediator) : IInterceptable, ICommandHandler<ChangeWorkflowBackfillCommand, WorkflowBackfillDto>
{
    /// <inheritdoc/>
    public async Task<Response<WorkflowBackfillDto>> Handle(ChangeWorkflowBackfillCommand request, CancellationToken cancellationToken)
    {
        var context = DbContextAccessor.GetDbContext();
        var backfill = await context.Set<WorkflowBackfill>().FirstOrDefaultAsync(b => b.Id == request.Id, cancellationToken);

        if (backfill == null)
            return Response<WorkflowBackfillDto>.Error(null, "Backfill not found.");

        var runs = await context.Set<WorkflowRun>().AsNoTracking()
                                .Where(r => r.BackfillId == backfill.Id)
                                .Select(r => new { r.Id, r.LogicalDate, r.Status, r.CreatedAt })
                                .ToListAsync(cancellationToken);

        switch (request.Action)
        {
            case WorkflowBackfillAction.Pause:
                if (backfill.Status != WorkflowBackfillStatus.Running)
                    return Response<WorkflowBackfillDto>.Error(null, "Only a running backfill can be paused.");

                backfill.Status = WorkflowBackfillStatus.Paused;
                break;

            case WorkflowBackfillAction.Resume:
                if (backfill.Status != WorkflowBackfillStatus.Paused)
                    return Response<WorkflowBackfillDto>.Error(null, "Only a paused backfill can be resumed.");

                backfill.Status = WorkflowBackfillStatus.Running;
                break;

            case WorkflowBackfillAction.Cancel:
                if (backfill.Status is not (WorkflowBackfillStatus.Running or WorkflowBackfillStatus.Paused))
                    return Response<WorkflowBackfillDto>.Error(null, "The backfill has already ended.");

                backfill.Status = WorkflowBackfillStatus.Cancelled;
                backfill.FinishedAt = DateTime.UtcNow;
                await context.SaveChangesAsync(cancellationToken);

                foreach (var run in runs.Where(r => r.Status is WorkflowStatus.Pending or WorkflowStatus.Running))
                    await Mediator.Send(new CancelWorkflowCommand { WorkflowRunId = run.Id, Reason = "Backfill cancelled" }, cancellationToken);

                return await DtoAsync(context, backfill, cancellationToken);

            case WorkflowBackfillAction.RetryFailed:
                if (backfill.Status is WorkflowBackfillStatus.Cancelled)
                    return Response<WorkflowBackfillDto>.Error(null, "A cancelled backfill cannot be retried.");

                var failed = runs.GroupBy(r => r.LogicalDate)
                                 .Select(g => g.MaxBy(r => r.CreatedAt))
                                 .Where(r => r.Status is WorkflowStatus.Failed or WorkflowStatus.PartiallyCompleted)
                                 .ToList();

                if (failed.Count == 0)
                    return Response<WorkflowBackfillDto>.Error(null, "No slot of the backfill failed.");

                var errors = new List<string>();

                foreach (var run in failed)
                {
                    var rerun = await Mediator.Send(new RerunWorkflowCommand { RunId = run.Id, Reason = $"Backfill retry {run.LogicalDate:O}" }, cancellationToken);

                    if (!rerun.IsSuccess)
                        errors.Add(rerun.Messages?.FirstOrDefault()?.Message);
                }

                // The cursor is past the last slot, so the backfill only waits for the new runs before it ends again.
                backfill.Status = WorkflowBackfillStatus.Running;
                backfill.Error = errors.Count > 0 ? Shorten(string.Join(' ', errors.Distinct())) : null;
                backfill.FinishedAt = null;
                break;
        }

        await context.SaveChangesAsync(cancellationToken);

        return await DtoAsync(context, backfill, cancellationToken);
    }

    private static string Shorten(string text) => text.Length <= 1000 ? text : text[..1000];

    private static async Task<Response<WorkflowBackfillDto>> DtoAsync(Milvasoft.DataAccess.EfCore.Bulk.IMilvaBulkDbContextBase context, WorkflowBackfill backfill, CancellationToken cancellationToken)
    {
        var runs = await context.Set<WorkflowRun>().AsNoTracking()
                                .Where(r => r.BackfillId == backfill.Id)
                                .Select(r => new { r.LogicalDate, r.Status, r.CreatedAt })
                                .ToListAsync(cancellationToken);

        var dto = WorkflowBackfillSlots.ToDto(backfill);

        WorkflowBackfillSlots.Count(dto, runs.Select(r => (r.LogicalDate, r.Status, r.CreatedAt)));

        return Response<WorkflowBackfillDto>.Success(dto);
    }
}
