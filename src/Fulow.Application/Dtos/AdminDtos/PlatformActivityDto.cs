namespace Fulow.Application.Dtos.AdminDtos;

/// <summary>
/// What the whole instance is doing right now and what in it needs attention, across every project.
/// </summary>
/// <remarks>
/// Counts only, except for the failing triggers, which are named so that someone can go and fix them.
/// </remarks>
public record PlatformActivityDto
{
    /// <summary>
    /// UTC time the figures were read.
    /// </summary>
    public DateTime Timestamp { get; init; }

    /// <summary>
    /// Registered workers.
    /// </summary>
    public WorkerActivityDto Workers { get; init; }

    /// <summary>
    /// Runs of jobs.
    /// </summary>
    public ExecutionActivityDto Executions { get; init; }

    /// <summary>
    /// Runs of workflows and what they wait for.
    /// </summary>
    public WorkflowActivityDto Workflows { get; init; }

    /// <summary>
    /// Workflow triggers.
    /// </summary>
    public TriggerActivityDto Triggers { get; init; }

    /// <summary>
    /// AI calls of the last 24 hours.
    /// </summary>
    public AiActivityDto Ai { get; init; }

    /// <summary>
    /// Files in the file store.
    /// </summary>
    public FileActivityDto Files { get; init; }

    /// <summary>
    /// Connections to Git repositories. A failing one had an error in its last operation.
    /// </summary>
    public IntegrationActivityDto GitSync { get; init; }

    /// <summary>
    /// Forwarders of the audit log. A failing one could not deliver its last batch.
    /// </summary>
    public IntegrationActivityDto AuditForwarders { get; init; }

    /// <summary>
    /// The PostgreSQL database.
    /// </summary>
    public DatabaseActivityDto Database { get; init; }
}

/// <summary>
/// Registered workers.
/// </summary>
public record WorkerActivityDto
{
    /// <summary>
    /// Workers that registered and were not removed.
    /// </summary>
    public int Total { get; init; }

    /// <summary>
    /// The ones that report in.
    /// </summary>
    public int Online { get; init; }
}

/// <summary>
/// Runs of jobs.
/// </summary>
public record ExecutionActivityDto
{
    /// <summary>
    /// Runs that wait for a worker.
    /// </summary>
    public int Queued { get; init; }

    /// <summary>
    /// When the longest waiting of them was created, or null when none waits. Runs held back by a limit do not count.
    /// </summary>
    public DateTime? OldestQueuedAt { get; init; }

    /// <summary>
    /// Runs on a worker.
    /// </summary>
    public int Running { get; init; }

    /// <summary>
    /// Runs held back by a concurrency or rate limit.
    /// </summary>
    public int Held { get; init; }

    /// <summary>
    /// Durable runs that sleep until a time or an event.
    /// </summary>
    public int Suspended { get; init; }

    /// <summary>
    /// Runs created in the last hour that completed.
    /// </summary>
    public int CompletedLastHour { get; init; }

    /// <summary>
    /// Runs created in the last hour that failed or timed out.
    /// </summary>
    public int FailedLastHour { get; init; }

    /// <summary>
    /// Failures that used all their retries and that nobody resolved yet.
    /// </summary>
    public int UnresolvedFailures { get; init; }
}

/// <summary>
/// Runs of workflows and what they wait for.
/// </summary>
public record WorkflowActivityDto
{
    /// <summary>
    /// Runs in progress, the waiting ones included.
    /// </summary>
    public int Running { get; init; }

    /// <summary>
    /// Approvals that wait for an answer.
    /// </summary>
    public int WaitingApprovals { get; init; }

    /// <summary>
    /// Runs created in the last hour that failed.
    /// </summary>
    public int FailedLastHour { get; init; }
}

/// <summary>
/// Workflow triggers.
/// </summary>
public record TriggerActivityDto
{
    /// <summary>
    /// Enabled triggers.
    /// </summary>
    public int Enabled { get; init; }

    /// <summary>
    /// Enabled triggers whose last check or start failed.
    /// </summary>
    public int Failing { get; init; }

    /// <summary>
    /// The latest of the failing ones, at most five.
    /// </summary>
    public List<FailingTriggerDto> FailingTriggers { get; init; } = [];
}

/// <summary>
/// An enabled trigger with an error.
/// </summary>
public record FailingTriggerDto
{
    /// <summary>
    /// The workflow the trigger starts.
    /// </summary>
    public Guid WorkflowId { get; init; }

    /// <summary>
    /// Name of the trigger.
    /// </summary>
    public string Name { get; init; }

    /// <summary>
    /// When the error happened.
    /// </summary>
    public DateTime? LastErrorAt { get; init; }
}

/// <summary>
/// AI calls of the last 24 hours.
/// </summary>
public record AiActivityDto
{
    /// <summary>
    /// Calls to a model.
    /// </summary>
    public int Calls { get; init; }

    /// <summary>
    /// Input and output tokens.
    /// </summary>
    public long Tokens { get; init; }

    /// <summary>
    /// Cost in US dollars of the calls whose price is known.
    /// </summary>
    public decimal Cost { get; init; }
}

/// <summary>
/// Files in the file store.
/// </summary>
public record FileActivityDto
{
    /// <summary>
    /// Number of files.
    /// </summary>
    public int Count { get; init; }

    /// <summary>
    /// Their total size in bytes.
    /// </summary>
    public long SizeBytes { get; init; }
}

/// <summary>
/// Connections to another system.
/// </summary>
public record IntegrationActivityDto
{
    /// <summary>
    /// Connections in use.
    /// </summary>
    public int Total { get; init; }

    /// <summary>
    /// The ones whose last operation failed.
    /// </summary>
    public int Failing { get; init; }
}

/// <summary>
/// The PostgreSQL database.
/// </summary>
public record DatabaseActivityDto
{
    /// <summary>
    /// Size of the whole database in bytes.
    /// </summary>
    public long SizeBytes { get; init; }

    /// <summary>
    /// Open connections to the server, from every client.
    /// </summary>
    public int Connections { get; init; }

    /// <summary>
    /// The most connections the server accepts.
    /// </summary>
    public int MaxConnections { get; init; }

    /// <summary>
    /// How long the longest running query on this database has been running, in seconds.
    /// </summary>
    public double LongestQuerySeconds { get; init; }
}
