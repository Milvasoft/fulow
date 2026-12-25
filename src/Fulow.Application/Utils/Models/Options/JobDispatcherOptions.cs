namespace Fulow.Application.Utils.Models.Options;

/// <summary>
/// Configuration options for the job dispatcher background service.
/// </summary>
public class JobDispatcherOptions : BackgroundServiceOptions
{
    /// <summary>
    /// Configuration section key.
    /// </summary>
    public const string SectionKey = "FulowConfig:JobDispatcher";

    /// <summary>
    /// Polling interval in seconds (how often to check Redis for due jobs).
    /// Default: 10 seconds.
    /// </summary>
    public int PollingIntervalSeconds { get; set; } = 10;

    /// <summary>
    /// Maximum number of jobs to retrieve from Redis in one batch.
    /// Default: 100.
    /// </summary>
    public int BatchSize { get; set; } = 100;

    /// <summary>
    /// Lock TTL in seconds when checking if a job is already locked.
    /// Default: 60 seconds. The dispatcher renews its locks while it works, so this is how long the jobs of a dead API instance wait.
    /// </summary>
    public int LockTtlSeconds { get; set; } = 60;

    /// <summary>
    /// Whether to perform zombie job recovery on startup.
    /// Default: true.
    /// </summary>
    public bool EnableStartupRecovery { get; set; } = true;
}
