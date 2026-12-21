using Microsoft.EntityFrameworkCore;
using Milvasoft.Core.EntityBases.Concrete;
using Milvasoft.Fulow.Sdk.Domain;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Fulow.Domain;

/// <summary>Where a backfill stands.</summary>
public enum WorkflowBackfillStatus : byte
{
    /// <summary>Starts runs for its slots, a few at a time.</summary>
    Running = 0,

    /// <summary>Starts no more runs until it is resumed; runs already started go on.</summary>
    Paused = 1,

    /// <summary>Every slot has a run and every run has ended.</summary>
    Completed = 2,

    /// <summary>Stopped by a user; its active runs were cancelled.</summary>
    Cancelled = 3,

    /// <summary>Stopped because a run failed and the backfill stops at the first failure.</summary>
    Failed = 4,
}

/// <summary>
/// Runs a workflow once for each slot of a past (or future) period: for every time its schedule would have fired between
/// <see cref="From"/> and <see cref="To"/>. Each run reads its slot as <c>run.logicalDate</c>.
/// </summary>
[Table(TableNames.WorkflowBackfills)]
[Index(nameof(ProjectId), nameof(WorkflowId), nameof(CreatedAt))]
[Index(nameof(Status))]
public class WorkflowBackfill : BaseEntity<Guid>, IProjectScoped
{
    /// <summary>Most slots one backfill may have.</summary>
    public const int MaxSlots = 1000;

    /// <summary>Most runs of a backfill that may be active at once.</summary>
    public const int MaxParallelLimit = 20;

    /// <inheritdoc/>
    public int ProjectId { get; set; }

    /// <summary>The workflow it runs.</summary>
    public Guid WorkflowId { get; set; }

    /// <summary>First time of the period (UTC), included.</summary>
    public DateTime From { get; set; }

    /// <summary>Last time of the period (UTC), included.</summary>
    public DateTime To { get; set; }

    /// <summary>The schedule whose slots are run, with seconds: the workflow's own, or one given for the backfill.</summary>
    [MaxLength(200)]
    public string CronExpression { get; set; }

    /// <summary>Time zone the schedule is read in.</summary>
    [MaxLength(100)]
    public string TimeZoneId { get; set; }

    /// <summary>Most runs active at once.</summary>
    public int MaxParallel { get; set; } = 1;

    /// <summary>Whether the newest slot runs first.</summary>
    public bool NewestFirst { get; set; }

    /// <summary>Whether the first failed run stops the backfill.</summary>
    public bool StopOnFailure { get; set; }

    /// <summary>Input of every run, as JSON. Null for none.</summary>
    [Column(TypeName = "jsonb")]
    public string Input { get; set; }

    /// <summary>How many slots the period has.</summary>
    public int TotalSlots { get; set; }

    /// <summary>How many slots have a run.</summary>
    public int StartedSlots { get; set; }

    /// <summary>The last slot that got a run. Null before the first.</summary>
    public DateTime? Cursor { get; set; }

    /// <summary>Where it stands.</summary>
    public WorkflowBackfillStatus Status { get; set; }

    /// <summary>Why it stopped, when it did not complete.</summary>
    [MaxLength(1000)]
    public string Error { get; set; }

    /// <summary>Who started it.</summary>
    [MaxLength(200)]
    public string CreatedBy { get; set; }

    /// <summary>When it was started.</summary>
    public DateTime CreatedAt { get; set; }

    /// <summary>When it completed or stopped.</summary>
    public DateTime? FinishedAt { get; set; }
}
