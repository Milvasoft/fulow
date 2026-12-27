using Milvasoft.BulkExtensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Fulow.Application.Dtos.AlertingDtos;
using Fulow.Application.Interfaces;
using Fulow.Application.Interfaces.Messaging;
using Fulow.Application.Interfaces.Coordination;
using Fulow.Application.Interfaces.Secrets;
using Fulow.Application.Utils.Constants;
using Fulow.Infrastructure.BackgroundServices.Base;
using Fulow.Infrastructure.Persistence;
using Fulow.Infrastructure.Persistence.Context;
using Fulow.Application.Utils.Scheduling;
using Fulow.Domain;
using Fulow.Infrastructure.Scheduling;
using Fulow.Infrastructure.Services.Coordination;
using Fulow.Infrastructure.Telemetry;
using Milvasoft.Core.Abstractions;
using Milvasoft.Core.Helpers;
using Milvasoft.Fulow.Sdk.Utils;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;

namespace Fulow.Infrastructure.BackgroundServices;

/// <summary>
/// Background service that dispatches scheduled jobs from Redis to RabbitMQ.
/// </summary>
/// <remarks>
/// Initializes a new instance of the <see cref="JobDispatcherService"/> class.
/// </remarks>
public class JobDispatcherService(IServiceProvider serviceProvider,
                                  ISchedulerStore redisScheduler,
                                  ILockService redisLock,
                                  IWorkerStore redisWorkerService,
                                  IStatsStore redisStatsService,
                                  IJobPublisher rabbitMQPublisher,
                                  IAlertNotifier alertNotifier,
                                  IOptions<JobDispatcherOptions> options,
                                  IDispatcherControlService controlService,
                                  ILoggerFactory loggerFactory,
                                  BackgroundServiceMetrics metrics,
                                  IMemoryStatsRegistry memoryStatsRegistry = null) : MemoryTrackedBackgroundService(loggerFactory, options.Value, memoryStatsRegistry)
{
    private readonly IServiceProvider _serviceProvider = serviceProvider;
    private readonly ISchedulerStore _redisScheduler = redisScheduler;
    private readonly ILockService _redisLock = redisLock;
    private readonly IWorkerStore _redisWorkerService = redisWorkerService;
    private readonly IStatsStore _redisStatsService = redisStatsService;
    private readonly IJobPublisher _rabbitMQPublisher = rabbitMQPublisher;
    private readonly IAlertNotifier _alertNotifier = alertNotifier;
    private readonly IMilvaLogger _logger = loggerFactory.CreateMilvaLogger<JobDispatcherService>();
    private readonly JobDispatcherOptions _options = options.Value;
    private readonly IDispatcherControlService _controlService = controlService;
    private readonly BackgroundServiceMetrics _metrics = metrics;
    private readonly static List<string> _updatePropNames =
    [
        nameof(JobOccurrence.Status),
        nameof(JobOccurrence.Exception),
        nameof(JobOccurrence.DispatchRetryCount),
        nameof(JobOccurrence.NextDispatchRetryAt)
    ];

    // Max dispatch attempts after the first publish failed (~6 minutes of retries in total).
    private const int _maxDispatchRetryAttempts = 5;

    // Dispatch retries are recorded in groups of this size. An API killed between sending a group and recording it leaves
    // at most this many occurrences that are sent again, under the same occurrence id.
    private const int _sendGroupSize = 20;

    // The rest between two polls when a poll took as long as the polling interval or longer.
    private static readonly TimeSpan _minPollRest = TimeSpan.FromMilliseconds(100);

    // How many jobs are sent at the same time.
    private const int _parallelSends = 16;

    // More work is due already: a job of the last cycle has a next run in the past, or the cycle took a full batch.
    private bool _moreIsDue;

    // Runs that were passed over because the dispatcher got to their jobs too late, since the last warning about it.
    private long _droppedRuns;
    private DateTime _nextDroppedRunsWarningUtc = DateTime.MinValue;
    private static readonly TimeSpan _droppedRunsWarningInterval = TimeSpan.FromMinutes(1);
    private const string _dispatchRetryLockName = "dispatch_retry";

    // Unique per service instance: two pods can share a host name, and a lock must only ever be released by its real owner.
    private readonly string _instanceId = $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}";

    /// <inheritdoc/>
    protected override string ServiceName => "JobDispatcher";

    /// <summary>
    /// The occurrences whose dispatch is due to be tried again, the longest due first. Not a compiled query: one is bound
    /// to the model it was compiled against, and EF caches this one anyway.
    /// </summary>
    internal static IAsyncEnumerable<JobOccurrence> ReadDispatchRetriesAsync(FulowDbContext context, DateTime now, int maxRetries)
        => context.JobOccurrences
                  .AsNoTracking()
                  .Where(o => o.Status == JobOccurrenceStatus.Queued
                           && o.NextDispatchRetryAt != null
                           && o.NextDispatchRetryAt <= now
                           && o.DispatchRetryCount < maxRetries)
                  .OrderBy(o => o.NextDispatchRetryAt)
                  .Select(JobOccurrence.Projections.RetryFailed)
                  .Take(1000)
                  .AsAsyncEnumerable();

    // Compiled queries for non-Contains queries only
    private static readonly Func<FulowDbContext, IAsyncEnumerable<ScheduledJob>> _getAllActiveJobsCompiled =
        EF.CompileAsyncQuery((FulowDbContext context) =>
            context.ScheduledJobs
                   .AsNoTracking()
                   .Where(j => j.IsActive)
                   .Select(ScheduledJob.Projections.CacheJob));

    /// <inheritdoc/>
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_options.Enabled)
        {
            _logger.Warning("Job dispatcher is disabled. Skipping startup.");
            return;
        }

        _logger.Information("Job dispatcher service starting...");

        // Wait for database migrations to complete
        await WaitForDatabaseReadyAsync(cancellationToken);

        // Perform startup recovery (zombie detection)
        if (_options.EnableStartupRecovery)
            await PerformStartupRecoveryAsync(cancellationToken);

        await base.StartAsync(cancellationToken);

        _logger.Information("Job dispatcher service started successfully.");
    }

    /// <inheritdoc/>
    protected override async Task ExecuteWithMemoryTrackingAsync(CancellationToken stoppingToken)
    {
        _logger.Information("Job dispatcher polling started. Interval: {Interval}s, Batch Size: {BatchSize}", _options.PollingIntervalSeconds, _options.BatchSize);

        // Every run can be this late: a job due every 15 seconds polled once a minute runs once a minute.
        if (_options.PollingIntervalSeconds >= 30)
            _logger.Warning("Job dispatcher polls only every {Interval}s, so runs start up to that late and jobs scheduled more often run at most once per poll. 1-5s is recommended.", _options.PollingIntervalSeconds);

        var consecutiveFailures = 0;
        const int maxConsecutiveFailures = 5;
        const int backoffSeconds = 30;

        while (!stoppingToken.IsCancellationRequested)
        {
            var pollStarted = Stopwatch.GetTimestamp();
            _moreIsDue = false;

            try
            {
                // The emergency stop is shared by every API instance, so pick up changes made through another one.
                await _controlService.RefreshAsync(stoppingToken);

                // Check if dispatcher is enabled (runtime control)
                if (!_controlService.IsEnabled)
                {
                    _logger.Debug("Dispatcher paused by emergency stop. Waiting for resume signal...");
                    _isRunning = false;

                    // Check every 5 seconds
                    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);

                    continue;
                }
                else
                    _isRunning = true;

                await CheckScheduleLostAsync(stoppingToken);

                await DispatchDueJobsAsync(stoppingToken);

                // Independent of the dispatch above: a cycle with no due jobs must still retry earlier publish failures.
                await RetryFailedDispatchesAsync(stoppingToken);

                TrackMemoryAfterIteration();

                // Reset failure counter on success
                if (consecutiveFailures > 0)
                {
                    _logger.Information("Job dispatcher recovered after {Failures} failures", consecutiveFailures);

                    consecutiveFailures = 0;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Expected during shutdown
                _logger.Information("Job dispatcher shutting down gracefully");

                break;
            }
            catch (Exception ex)
            {
                consecutiveFailures++;

                _logger.Error(ex, "Error during job dispatching iteration ({Failures}/{MaxFailures})", consecutiveFailures, maxConsecutiveFailures);

                // Circuit breaker: If too many failures, enter degraded mode
                if (consecutiveFailures >= maxConsecutiveFailures)
                {
                    _logger.Fatal("Job dispatcher entering degraded mode after {Failures} consecutive failures. Backing off for {Backoff}s before retry.", consecutiveFailures, backoffSeconds);

                    _alertNotifier.SendFireAndForget(AlertType.ServiceDegraded, new AlertPayload
                    {
                        Title = "Job Dispatcher Degraded",
                        Message = $"Job dispatcher entered degraded mode after {consecutiveFailures} consecutive failures. Backing off for {backoffSeconds}s.",
                        Severity = AlertSeverity.Critical,
                        Source = nameof(JobDispatcherService),
                        ThreadKey = "service-degraded-dispatcher"
                    });

                    if (!await WaitAsync(TimeSpan.FromSeconds(backoffSeconds), stoppingToken))
                        break;

                    // Reset after backoff
                    consecutiveFailures = 0;
                }
            }

            WarnAboutDroppedRuns();

            // Polls start one interval apart: the time a poll takes is part of the interval, not added to it.
            var rest = TimeSpan.FromSeconds(_options.PollingIntervalSeconds) - Stopwatch.GetElapsedTime(pollStarted);

            if (rest < _minPollRest || _moreIsDue)
                rest = _minPollRest;

            if (!await WaitAsync(rest, stoppingToken))
                break;
        }

        _logger.Information("Job dispatcher polling stopped.");
    }

    private DateTime _nextScheduleCheckUtc = DateTime.MinValue;
    private static readonly TimeSpan _scheduleCheckInterval = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Rebuilds the schedule when the store lost it while the API kept running.
    /// </summary>
    /// <remarks>
    /// Startup recovery is the only other place the schedule is built from the database. Without this check a Redis that
    /// was flushed, or restarted without persistence, left every job unscheduled until the next API restart: one-time
    /// jobs never ran and recurring jobs stopped. Found by the failure-injection suite.
    /// </remarks>
    private async Task CheckScheduleLostAsync(CancellationToken cancellationToken)
    {
        if (!_options.EnableStartupRecovery || DateTime.UtcNow < _nextScheduleCheckUtc)
            return;

        _nextScheduleCheckUtc = DateTime.UtcNow + _scheduleCheckInterval;

        if (!await _redisScheduler.TryMarkScheduleLoadedAsync(cancellationToken))
            return;

        _logger.Warning("The schedule store has lost its data (its loaded marker is gone). Rebuilding the schedule from the database.");

        await PerformStartupRecoveryAsync(cancellationToken);
    }

    /// <summary>
    /// Says, at most once a minute, that runs of recurring jobs were passed over. Each of them is in the log of the run
    /// that was started in its place; this is the line that tells an operator that the installation cannot keep up.
    /// </summary>
    private void WarnAboutDroppedRuns()
    {
        if (_droppedRuns == 0 || DateTime.UtcNow < _nextDroppedRunsWarningUtc)
            return;

        _logger.Warning("{Count} runs of recurring jobs were not started because their jobs were reached too late: the dispatcher cannot keep up, or the workers had no free capacity.", _droppedRuns);

        _droppedRuns = 0;
        _nextDroppedRunsWarningUtc = DateTime.UtcNow + _droppedRunsWarningInterval;
    }

    /// <returns>False when the dispatcher is stopping.</returns>
    private static async Task<bool> WaitAsync(TimeSpan delay, CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(delay, stoppingToken);

            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <inheritdoc/>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.Information("Job dispatcher service stopping...");

        await base.StopAsync(cancellationToken);

        _logger.Information("Job dispatcher service stopped.");
    }

    /// <summary>
    /// Dispatches due jobs from Redis to RabbitMQ.
    /// </summary>
    private async Task DispatchDueJobsAsync(CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();

        // 0. Heartbeat. Done before anything else - including the early return below - so that only a real gap in
        //    polling, not an idle cycle, is ever recorded as an outage.
        var outage = await _redisScheduler.RecordDispatcherPollAsync(DateTime.UtcNow, MisfireRules.OutageGap(TimeSpan.FromSeconds(_options.PollingIntervalSeconds)), cancellationToken);

        // 1. Get due jobs from Redis ZSET
        var dueJobIds = await GetDueJobIdsFromRedisAsync(cancellationToken);

        if (dueJobIds.IsNullOrEmpty())
            return;

        _logger.Debug("Found {Count} due jobs", dueJobIds.Count);

        var fullBatch = dueJobIds.Count >= _options.BatchSize;

        // 2. Fetch job details from cache/DB
        await using var scope = _serviceProvider.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<FulowDbContext>();
        var allJobs = await GetDueJobsAsync(dbContext, dueJobIds, cancellationToken);

        // 2.1. The schedules of archived projects are paused: their due jobs are looked at again a minute later, and when
        //      the project is restored the job's missed run policy decides what happens to the runs it missed.
        await PostponeJobsOfArchivedProjectsAsync(dueJobIds, allJobs, cancellationToken);

        if (dueJobIds.Count == 0)
            return;

        var calendarsByJob = await LoadExclusionCalendarsAsync(dbContext, allJobs.Values, cancellationToken);

        // 3. Check running jobs and get capacities
        var runningJobIdsSet = await _redisScheduler.GetRunningJobIdsAsync(allJobs.Keys.ToList(), cancellationToken);
        var workerCapacities = await GetWorkerCapacitiesAsync(allJobs.Values, cancellationToken);
        var consumerCapacities = await GetConsumerCapacitiesAsync(allJobs.Values, cancellationToken);

        // 4. Validate and filter jobs
        var (jobsPassedValidation, toRemovedIdListScheduledSet) = ValidateAndFilterJobs(dueJobIds, allJobs, runningJobIdsSet, workerCapacities, consumerCapacities);

        _logger.Debug("Pre-validation: {Passed}/{Total} jobs passed", jobsPassedValidation.Count, dueJobIds.Count);

        // 4.1. Higher priority first. Everything below keeps this order, so it decides who gets a lock, an occurrence
        //      and a publish slot first; within a priority the job that has waited longest goes first.
        jobsPassedValidation = OrderByPriority(jobsPassedValidation);

        // 5. Acquire locks, decide each run (dispatch, catch up, or skip) and create occurrences
        var lockTtl = TimeSpan.FromSeconds(_options.LockTtlSeconds);
        var lockingAt = DateTime.UtcNow;
        var (occurrences, occurrencesAsEvents, logsToInsert, jobsToDispatch, lockedJobIds, decisions) = await AcquireLocksAndCreateOccurrencesAsync(dbContext, jobsPassedValidation, outage, calendarsByJob, cancellationToken);

        var lease = new DispatchLease(_serviceProvider.GetRequiredService<IServiceScopeFactory>(), _redisLock, _logger, lockedJobIds, _instanceId, lockTtl, lockingAt);

        try
        {
            // 6. Remove invalid jobs from Redis
            if (!toRemovedIdListScheduledSet.IsNullOrEmpty())
            {
                _logger.Debug("Removed {Count} invalid jobs from the schedule", toRemovedIdListScheduledSet.Count);
                await _redisScheduler.RemoveFromScheduledSetBulkAsync(toRemovedIdListScheduledSet, cancellationToken);
            }

            if (occurrences.IsNullOrEmpty())
            {
                _logger.Debug("No jobs to dispatch after pre-checks");
                return;
            }

            _logger.Debug("Created {Count} job occurrences, dispatching them", occurrences.Count);

            // Only after progress: a batch of jobs that are all held back is looked at again at the next regular poll.
            _moreIsDue |= fullBatch;

            // From here on a shutdown only stops publishing. What has been persisted and published must also be recorded:
            // a stop between the writes would send occurrences again that were already sent.
            cancellationToken.ThrowIfCancellationRequested();

            // 7. Persist occurrences to database
            await using var scope2 = _serviceProvider.CreateAsyncScope();
            var jobOccurrenceRepository = scope2.ServiceProvider.GetRequiredService<IFulowRepositoryBase<JobOccurrence>>();

            var oneTimeJobIds = jobsToDispatch.Where(IsOneTime).Select(j => j.Id).ToHashSet();
            var takeoverTime = lease.TakeoverTime();

            // Until it is sent, the occurrence of a one-time job is one that any instance may send after this time.
            foreach (var occurrence in occurrences.Where(o => o.Status == JobOccurrenceStatus.Queued && oneTimeJobIds.Contains(o.JobId)))
                occurrence.NextDispatchRetryAt = takeoverTime;

            lease.Track(occurrences.Where(o => o.NextDispatchRetryAt != null).Select(o => o.Id));

            await PersistOccurrencesAsync(scope2, dbContext, jobOccurrenceRepository, allJobs, occurrences, occurrencesAsEvents, oneTimeJobIds, CancellationToken.None);

            // A job that the database no longer has loses its occurrence above. Its logs and its dispatch go with it: a log
            // of a missing occurrence failed the insert of every log of the cycle, and its publish found no occurrence.
            var stored = occurrences.Select(o => o.Id).ToHashSet();

            if (logsToInsert.Any(l => !stored.Contains(l.OccurrenceId)))
                logsToInsert = [.. logsToInsert.Where(l => stored.Contains(l.OccurrenceId))];

            jobsToDispatch.RemoveAll(j => !allJobs.ContainsKey(j.Id));

            // 8. Record metrics and update Redis counters. Skipped occurrences are final already and never queued.
            var queuedCount = occurrences.Count(o => o.Status == JobOccurrenceStatus.Queued);
            var skippedCount = occurrences.Count - queuedCount;

            RecordDispatchMetrics(sw, queuedCount);

            await UpdateRedisCountersAfterDispatchAsync(queuedCount, CancellationToken.None);

            if (skippedCount > 0)
                await UpdateSkippedCounterAsync(skippedCount, CancellationToken.None);

            // 9. Advance the schedule and dispatch to RabbitMQ
            var (retryOccurrences, abandonedOccurrences) = await DispatchJobsToRabbitMQAsync(dbContext, lease, jobsToDispatch, occurrences, decisions, logsToInsert, cancellationToken);

            // 10. Handle failed dispatches
            await HandleFailedDispatchesAsync(scope2, retryOccurrences, abandonedOccurrences, logsToInsert, CancellationToken.None);

            // 11. A one-time job that was given up on has not run
            await ClearCompletedStampAsync(dbContext, [.. abandonedOccurrences.Select(o => o.Id)], CancellationToken.None);

            // 12. Insert logs
            var jobOccurrenceLogRepository = scope2.ServiceProvider.GetRequiredService<IFulowRepositoryBase<JobOccurrenceLog>>();

            if (!logsToInsert.IsEmpty)
            {
                await jobOccurrenceLogRepository.BulkAddAsync([.. logsToInsert], cancellationToken: CancellationToken.None);
                _logger.Debug("Bulk inserted {Count} logs from dispatch failures/retries", logsToInsert.Count);
            }
        }
        finally
        {
            await lease.DisposeAsync();

            // The only release path: also runs when persisting fails, so a job is not blocked for the whole lock TTL.
            if (lockedJobIds.Count > 0)
            {
                var releasedCount = await _redisLock.ReleaseLocksBulkAsync(lockedJobIds, _instanceId, CancellationToken.None);
                _logger.Debug("Bulk lock release: {Released}/{Total} locks released", releasedCount, lockedJobIds.Count);
            }
        }
    }

    /// <summary>
    /// Why a job cannot be published when it is because no worker of its project serves its worker id: a gateway worker
    /// receives the jobs of its API key's project only. Null otherwise.
    /// </summary>
    private async Task<string> DescribeUnservedWorkerAsync(ScheduledJob job, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(job.WorkerId) || _serviceProvider.GetService<IWorkerProjectDirectory>() is not { } workerProjects)
            return null;

        try
        {
            var gatewayProjects = await workerProjects.GetGatewayProjectsAsync(cancellationToken);

            if (WorkerProjects.ProjectOf(gatewayProjects, job.WorkerId) is { } projectId && projectId != job.ProjectId)
                return $"No worker in this project serves {job.WorkerId}: it connects through the worker gateway with an API key of another project and receives that project's jobs only. Create an API key with WorkerGateway.Connect in this project and run a worker with it under a new worker id.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.Debug("Could not tell whether worker {WorkerId} serves project {ProjectId}: {Reason}", job.WorkerId, job.ProjectId, ex.Message);
        }

        return null;
    }

    private async Task PostponeJobsOfArchivedProjectsAsync(List<Guid> dueJobIds, Dictionary<Guid, ScheduledJob> allJobs, CancellationToken cancellationToken)
    {
        var directory = _serviceProvider.GetService<IProjectDirectory>();

        if (directory is null)
            return;

        var archived = new HashSet<int>();

        foreach (var projectId in allJobs.Values.Select(j => j.ProjectId).Where(id => id != ProjectDefaults.DefaultProjectId).Distinct())
        {
            if ((await directory.FindByIdAsync(projectId, cancellationToken))?.IsArchived == true)
                archived.Add(projectId);
        }

        if (archived.Count == 0)
            return;

        var postponeTo = DateTime.UtcNow.AddMinutes(1);

        foreach (var job in allJobs.Values.Where(j => archived.Contains(j.ProjectId)).ToList())
        {
            await _redisScheduler.UpdateScheduleAsync(job.Id, postponeTo, cancellationToken);

            allJobs.Remove(job.Id);
            dueJobIds.Remove(job.Id);
        }
    }

    /// <summary>
    /// Stores the occurrences and, in the same transaction, stamps their one-time jobs as finished.
    /// </summary>
    /// <remarks>
    /// A one-time job runs once and must never be scheduled again. The stamp is the durable record of that; the job's
    /// absence from the schedule is not, because startup recovery fills the schedule from the database.
    ///
    /// It is written before anything is sent. Written afterwards, an API killed while it sent a batch left every job of
    /// the batch unstamped, and recovery ran the ones already sent a second time. What replaces the job as the reminder
    /// that something still has to be sent is the occurrence: it is stored with a retry time, which is cleared once it
    /// has been sent, so <see cref="RetryFailedDispatchesAsync"/> of any instance sends what a dead dispatcher left.
    /// </remarks>
    private static Task StoreOccurrencesAsync(AsyncServiceScope scope, IFulowRepositoryBase<JobOccurrence> jobOccurrenceRepository, List<JobOccurrence> occurrences, HashSet<Guid> oneTimeJobIds, CancellationToken cancellationToken)
    {
        // The context the repository works on, so the insert takes part in the transaction.
        var dbContext = scope.ServiceProvider.GetRequiredService<FulowDbContext>();
        var completedIds = occurrences.Where(o => oneTimeJobIds.Contains(o.JobId)).Select(o => o.JobId).ToList();

        if (completedIds.Count == 0)
            return jobOccurrenceRepository.BulkAddAsync(occurrences, cancellationToken: cancellationToken);

        return dbContext.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
        {
            await using var transaction = await dbContext.Database.BeginTransactionAsync(ct);

            await jobOccurrenceRepository.BulkAddAsync(occurrences, cancellationToken: ct);

            var stampedAt = DateTime.UtcNow;

            // Guarded on CompletedAt being null so a re-dispatch cannot move the timestamp forward; the first run counts.
            await dbContext.ScheduledJobs
                           .Where(j => completedIds.Contains(j.Id) && j.CompletedAt == null)
                           .ExecuteUpdateAsync(setters => setters.SetProperty(j => j.CompletedAt, stampedAt), ct);

            await transaction.CommitAsync(ct);
        }, cancellationToken);
    }

    /// <summary>
    /// Takes the finished stamp off one-time jobs whose occurrence failed for good without being sent: they have not run.
    /// </summary>
    /// <remarks>
    /// Only a stamp that came with that occurrence. A finished job can be triggered by hand; when that extra run cannot be
    /// sent, the job has still had its own run and must not be scheduled again.
    /// </remarks>
    private static async Task ClearCompletedStampAsync(FulowDbContext dbContext, List<Guid> occurrenceIds, CancellationToken cancellationToken)
    {
        if (occurrenceIds.Count == 0)
            return;

        await dbContext.ScheduledJobs
                       .Where(j => (j.CronExpression == null || j.CronExpression == "")
                                   && dbContext.JobOccurrences.Any(o => occurrenceIds.Contains(o.Id) && o.JobId == j.Id && o.CreatedAt <= j.CompletedAt)
                                   && !dbContext.JobOccurrences.Any(o => o.JobId == j.Id && !occurrenceIds.Contains(o.Id)))
                       .ExecuteUpdateAsync(setters => setters.SetProperty(j => j.CompletedAt, (DateTime?)null), cancellationToken);
    }

    /// <summary>
    /// Records sends until the last one is in. What the database did not take is tried again with the sends that follow,
    /// and once more at the end.
    /// </summary>
    private async Task RecordSentAsync(FulowDbContext dbContext, DispatchLease lease, ChannelReader<Guid> sent)
    {
        var unrecorded = new List<Guid>();

        while (await sent.WaitToReadAsync(CancellationToken.None))
        {
            while (sent.TryRead(out var occurrenceId))
                unrecorded.Add(occurrenceId);

            await RecordAsync();
        }

        await RecordAsync();

        async Task RecordAsync()
        {
            if (unrecorded.Count == 0 || !await TryRecordSentAsync(dbContext, unrecorded, CancellationToken.None))
                return;

            lease.Settle(unrecorded);
            unrecorded.Clear();
        }
    }

    /// <summary>
    /// Records that occurrences have been sent, so that no other instance sends them again.
    /// </summary>
    /// <returns>False when the database did not take it. The caller tries again with the next group.</returns>
    private async Task<bool> TryRecordSentAsync(FulowDbContext dbContext, List<Guid> occurrenceIds, CancellationToken cancellationToken)
    {
        try
        {
            await dbContext.JobOccurrences
                           .Where(o => occurrenceIds.Contains(o.Id))
                           .ExecuteUpdateAsync(setters => setters.SetProperty(o => o.NextDispatchRetryAt, (DateTime?)null), cancellationToken);

            return true;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Could not record {Count} occurrences as sent", occurrenceIds.Count);

            return false;
        }
    }

    /// <summary>
    /// Gets due job IDs from Redis ZSET.
    /// </summary>
    private async Task<List<Guid>> GetDueJobIdsFromRedisAsync(CancellationToken cancellationToken)
    {
        try
        {
            var dueJobIds = await _redisScheduler.GetDueJobsAsync(DateTime.UtcNow, _options.BatchSize, cancellationToken);
            _metrics.SetPendingJobsCount(dueJobIds.Count);
            return dueJobIds;
        }
        catch (Exception ex) when (CoordinationOutage.IsOutage(ex))
        {
            _logger.Error(ex, "Coordination store unavailable - circuit breaker may be open. Skipping this dispatch iteration.");
            _metrics.RecordDispatchFailure("redis_unavailable");
            return [];
        }
    }

    /// <summary>
    /// Gets worker capacities for all unique workers.
    /// </summary>
    private async Task<Dictionary<string, (int currentJobs, int? maxParallelJobs)>> GetWorkerCapacitiesAsync(IEnumerable<ScheduledJob> jobs, CancellationToken cancellationToken)
    {
        var workerIds = jobs.Select(j => j.WorkerId).Where(w => !string.IsNullOrWhiteSpace(w)).Distinct().ToList();
        var workerCapacities = new Dictionary<string, (int currentJobs, int? maxParallelJobs)>();

        if (workerIds.Count == 0)
            return workerCapacities;

        // One pipelined read for all workers instead of two sequential reads per worker.
        var activeWorkers = (await _redisWorkerService.GetAllWorkersAsync(cancellationToken)).Where(w => w.Status == WorkerStatus.Active)
                                                                                             .ToDictionary(w => w.WorkerId);

        foreach (var workerId in workerIds)
        {
            if (!activeWorkers.TryGetValue(workerId, out var worker))
            {
                // -1 marks the worker as inactive
                workerCapacities[workerId] = (-1, null);
                continue;
            }

            // The limit is the one of an instance
            var maxJobs = worker.MaxParallelJobs * Math.Max(1, worker.Instances?.Count(i => i.Status == WorkerStatus.Active) ?? 0);
            var currentJobs = worker.Instances?.Sum(i => i.CurrentJobs) ?? 0;

            // The heartbeats say it is full, but they are seconds old: short jobs are long done, and waiting for the next
            // heartbeat would leave the worker idle until then.
            if (currentJobs >= maxJobs)
                currentJobs = await _redisWorkerService.GetRunningJobCountAsync(workerId, cancellationToken);

            workerCapacities[workerId] = (currentJobs, maxJobs);
        }

        return workerCapacities;
    }

    /// <summary>
    /// Gets consumer capacities for all unique worker+jobType combinations.
    /// </summary>
    private async Task<Dictionary<string, (int currentJobs, int? maxParallelJobs)>> GetConsumerCapacitiesAsync(IEnumerable<ScheduledJob> jobs, CancellationToken cancellationToken)
    {
        var workerJobTypePairs = jobs.Where(j => !string.IsNullOrWhiteSpace(j.WorkerId))
                                     .Select(j => (j.WorkerId, JobType: j.JobNameInWorker))
                                     .Distinct()
                                     .ToList();

        var consumerCapacities = new Dictionary<string, (int currentJobs, int? maxParallelJobs)>();

        foreach (var (workerId, jobType) in workerJobTypePairs)
        {
            var key = $"{workerId}:{jobType}";
            var capacity = await _redisWorkerService.GetConsumerCapacityAsync(workerId, jobType, cancellationToken);
            consumerCapacities[key] = capacity;
        }

        return consumerCapacities;
    }

    /// <summary>
    /// Validates jobs and filters based on concurrency policy and worker capacity.
    /// </summary>
    private (List<ScheduledJob> PassedJobs, List<Guid> ToRemoveFromRedis) ValidateAndFilterJobs(
        List<Guid> dueJobIds,
        Dictionary<Guid, ScheduledJob> allJobs,
        HashSet<Guid> runningJobIdsSet,
        Dictionary<string, (int currentJobs, int? maxParallelJobs)> workerCapacities,
        Dictionary<string, (int currentJobs, int? maxParallelJobs)> consumerCapacities)
    {
        var jobsPassedValidation = new List<ScheduledJob>();
        var toRemovedIdListScheduledSet = new List<Guid>();

        foreach (var jobId in dueJobIds)
        {
            // Validate job existence and active status
            if (!allJobs.TryGetValue(jobId, out var job) || !job.IsActive)
            {
                toRemovedIdListScheduledSet.Add(jobId);
                continue;
            }

            if (!CanDispatchBasedOnConcurrencyPolicy(runningJobIdsSet, job))
                continue;

            if (!CanDispatchBasedOnWorkerCapacity(job, workerCapacities, consumerCapacities))
                continue;

            jobsPassedValidation.Add(job);
        }

        return (jobsPassedValidation, toRemovedIdListScheduledSet);
    }

    /// <summary>
    /// Acquires distributed locks and creates job occurrences.
    /// </summary>
    private async Task<(List<JobOccurrence> Occurrences, List<JobOccurrence> OccurrencesAsEvents, ConcurrentBag<JobOccurrenceLog> LogsToInsert, List<ScheduledJob> JobsToDispatch, List<Guid> LockedJobIds, Dictionary<Guid, RunDecision> Decisions)>
        AcquireLocksAndCreateOccurrencesAsync(FulowDbContext dbContext,
                                              List<ScheduledJob> jobsPassedValidation,
                                              DispatcherOutage outage,
                                              Dictionary<Guid, List<ExclusionCalendar>> calendarsByJob,
                                              CancellationToken cancellationToken)
    {
        var occurrences = new List<JobOccurrence>();
        var occurrencesAsEvents = new List<JobOccurrence>();
        var logsToInsert = new ConcurrentBag<JobOccurrenceLog>();
        var jobsToDispatch = new List<ScheduledJob>();
        var decisions = new Dictionary<Guid, RunDecision>();

        // Bulk lock -> Single Redis call using Lua script
        var jobIdsToLock = jobsPassedValidation.Select(j => j.Id).ToList();
        var lockResults = await _redisLock.TryAcquireLocksBulkAsync(jobIdsToLock, _instanceId, TimeSpan.FromSeconds(_options.LockTtlSeconds), cancellationToken);
        var lockedJobIds = lockResults.Where(l => l.Value).Select(l => l.Key).ToList();

        // Reading the score again under the lock is what makes the claim safe: the due list was read
        // without a lock, so another instance may have dispatched the job and released its lock since.
        var scoresUnderLock = lockedJobIds.Count > 0 ? await _redisScheduler.GetScheduledTimesBulkAsync(lockedJobIds, cancellationToken) : [];

        var finishedJobIds = await RemoveFinishedOneTimeJobsAsync(dbContext, jobsPassedValidation, lockedJobIds, cancellationToken);

        // Create occurrences only for jobs with acquired locks
        foreach (var job in jobsPassedValidation)
        {
            if (!lockResults.TryGetValue(job.Id, out var hasLock) || !hasLock)
                continue;

            if (finishedJobIds.Contains(job.Id))
                continue;

            if (!IsStillDueUnderLock(scoresUnderLock, job, DateTime.UtcNow))
            {
                _logger.Debug("Job {JobId} was already handled by another instance. Skipping.", job.Id);
                continue;
            }

            // Decided under the lock, so two instances can never both record the same skip or catch-up.
            var now = DateTime.UtcNow;
            var decision = RunPlanner.Plan(job, now, outage, calendarsByJob.GetValueOrDefault(job.Id) ?? [], TimeSpan.FromSeconds(_options.PollingIntervalSeconds));

            decisions[job.Id] = decision;
            _droppedRuns += decision.Kind == RunDecisionKind.Run ? decision.DroppedCount : 0;
            _moreIsDue |= decision.Kind == RunDecisionKind.Run && decision.NextRunAtUtc <= now;

            // RunAll may drop the oldest missed runs, so the run actually sent can be later than the score.
            job.ExecuteAt = decision.RunSlotUtc;

            var correlationId = Guid.CreateVersion7();
            var status = decision.Dispatches || decision.Kind == RunDecisionKind.InvalidSchedule ? JobOccurrenceStatus.Queued : JobOccurrenceStatus.Skipped;

            var occurrence = new JobOccurrence
            {
                Id = correlationId,
                ProjectId = job.ProjectId,
                CorrelationId = correlationId,
                JobId = job.Id,
                JobName = job.JobNameInWorker,
                JobDisplayName = job.DisplayName,
                JobVersion = job.Version,
                ZombieTimeoutMinutes = job.ZombieTimeoutMinutes,
                ExecutionTimeoutSeconds = job.ExecutionTimeoutSeconds,
                WorkerId = job.WorkerId,
                Status = status,
                CreatedAt = now,
                CreatorUserName = GlobalConstant.SystemUsername
            };

            if (status == JobOccurrenceStatus.Skipped)
            {
                // Final at birth: no worker will ever pick it up, so it is closed here with the reason as its result.
                occurrence.EndTime = now;
                occurrence.Result = decision.Message;
                occurrence.StatusChangeLogs = [new OccurrenceStatusChangeLog { Timestamp = now, From = JobOccurrenceStatus.Queued, To = JobOccurrenceStatus.Skipped }];
            }

            occurrences.Add(occurrence);
            jobsToDispatch.Add(job);

            if (status == JobOccurrenceStatus.Queued)
            {
                logsToInsert.Add(new()
                {
                    Id = Guid.CreateVersion7(),
                    ProjectId = job.ProjectId,
                    OccurrenceId = correlationId,
                    Timestamp = now,
                    Level = "Information",
                    Message = "Job dispatched to the queue and will start closely...",
                    Category = "Dispatcher",
                    Data = new Dictionary<string, object>
                    {
                        ["ExecuteAt"] = job.ExecuteAt.ToString("O"),
                        ["WorkerId"] = job.WorkerId,
                        ["JobVersion"] = job.Version,
                        ["Priority"] = job.Priority
                    }
                });
            }

            if (decision.Message is not null)
                logsToInsert.Add(NewSchedulerLog(correlationId, job, decision));

            occurrencesAsEvents.Add(new JobOccurrence
            {
                Id = correlationId,
                ProjectId = job.ProjectId,
                JobId = job.Id,
                JobName = job.DisplayName,
                JobDisplayName = job.DisplayName,
                Status = status,
                WorkerId = job.WorkerId,
                CreatedAt = now,
            });
        }

        return (occurrences, occurrencesAsEvents, logsToInsert, jobsToDispatch, lockedJobIds, decisions);
    }

    private static bool IsOneTime(ScheduledJob job) => string.IsNullOrWhiteSpace(job.CronExpression);

    /// <summary>
    /// Takes one-time jobs off the schedule that already have their run. A dispatcher that died after it had stored the
    /// occurrences and before it had moved the schedule on leaves such entries behind.
    /// </summary>
    /// <remarks>
    /// Only under the lock: until then the entry may belong to an instance that is just sending the job.
    /// </remarks>
    private async Task<HashSet<Guid>> RemoveFinishedOneTimeJobsAsync(FulowDbContext dbContext, List<ScheduledJob> jobs, List<Guid> lockedJobIds, CancellationToken cancellationToken)
    {
        var locked = lockedJobIds.ToHashSet();
        var oneTimeIds = jobs.Where(j => IsOneTime(j) && locked.Contains(j.Id)).Select(j => j.Id).ToList();

        if (oneTimeIds.Count == 0)
            return [];

        try
        {
            var finished = await dbContext.ScheduledJobs
                                          .AsNoTracking()
                                          .Where(j => oneTimeIds.Contains(j.Id) && j.CompletedAt != null)
                                          .Select(j => j.Id)
                                          .ToListAsync(cancellationToken);

            if (finished.Count > 0)
            {
                _logger.Information("Removing {Count} one-time jobs from the schedule that already have their run", finished.Count);
                await _redisScheduler.RemoveFromScheduledSetBulkAsync(finished, cancellationToken);
            }

            return [.. finished];
        }
        catch
        {
            // The caller has no list of the locks yet, so it could not release them.
            await _redisLock.ReleaseLocksBulkAsync(lockedJobIds, _instanceId, CancellationToken.None);

            throw;
        }
    }

    /// <summary>
    /// The log line that explains a catch-up run or a skipped run on its occurrence.
    /// </summary>
    private static JobOccurrenceLog NewSchedulerLog(Guid occurrenceId, ScheduledJob job, RunDecision decision)
    {
        var data = new Dictionary<string, object>
        {
            ["Decision"] = decision.Kind.ToString(),
            ["ScheduledFor"] = decision.RunSlotUtc.ToString("O"),
            ["LocalDate"] = decision.LocalDate.ToString("yyyy-MM-dd"),
            ["TimeZoneId"] = job.TimeZoneId ?? ScheduledJob.DefaultTimeZoneId,
            ["NextRunAt"] = decision.NextRunAtUtc?.ToString("O")
        };

        if (decision.MissedCount > 0)
        {
            data["CatchUp"] = decision.Kind == RunDecisionKind.CatchUp;
            data["MissedRunPolicy"] = job.MissedRunPolicy.ToString();
            data["MissedCount"] = decision.MissedCount;
            data["DroppedCount"] = decision.DroppedCount;
            data["FirstMissedAt"] = decision.FirstMissedUtc?.ToString("O");
            data["LastMissedAt"] = decision.LastMissedUtc?.ToString("O");
        }
        else if (decision.DroppedCount > 0)
        {
            data["DroppedCount"] = decision.DroppedCount;
            data["FirstDroppedAt"] = decision.FirstMissedUtc?.ToString("O");
            data["LastDroppedAt"] = decision.LastMissedUtc?.ToString("O");
        }

        if (decision.ExcludedBy is not null)
        {
            data["ExclusionCalendarId"] = decision.ExcludedBy.Id;
            data["ExclusionCalendarName"] = decision.ExcludedBy.Name;
        }

        return new JobOccurrenceLog
        {
            Id = Guid.CreateVersion7(),
            ProjectId = job.ProjectId,
            OccurrenceId = occurrenceId,
            Timestamp = DateTime.UtcNow,
            Level = decision.Kind == RunDecisionKind.CatchUp || decision.DroppedCount > 0 ? "Warning" : "Information",
            Message = decision.Message,
            Category = "Scheduler",
            Data = data
        };
    }

    /// <summary>
    /// Sorts due jobs by priority, highest first, then by how long they have waited.
    /// </summary>
    internal static List<ScheduledJob> OrderByPriority(IEnumerable<ScheduledJob> jobs)
        => [.. jobs.OrderByDescending(j => Math.Clamp(j.Priority, ScheduledJob.MinPriority, ScheduledJob.MaxPriority)).ThenBy(j => j.ExecuteAt)];

    /// <summary>
    /// Loads the exclusion calendars referenced by the due jobs, in one query, keyed by job.
    /// </summary>
    private static async Task<Dictionary<Guid, List<ExclusionCalendar>>> LoadExclusionCalendarsAsync(FulowDbContext dbContext, IEnumerable<ScheduledJob> jobs, CancellationToken cancellationToken)
    {
        var jobsWithCalendars = jobs.Where(j => j.ExclusionCalendarIds?.Count > 0).ToList();

        if (jobsWithCalendars.Count == 0)
            return [];

        var calendarIds = jobsWithCalendars.SelectMany(j => j.ExclusionCalendarIds).Distinct().ToList();

        var calendars = await dbContext.ExclusionCalendars
                                       .AsNoTracking()
                                       .Where(c => calendarIds.Contains(c.Id))
                                       .ToDictionaryAsync(c => c.Id, cancellationToken);

        // A reference to a deleted calendar is ignored rather than failing the job.
        return jobsWithCalendars.ToDictionary(j => j.Id, j => j.ExclusionCalendarIds.Where(calendars.ContainsKey).Select(id => calendars[id]).ToList());
    }

    /// <summary>
    /// Counts skipped occurrences on the dashboard counters.
    /// </summary>
    private async Task UpdateSkippedCounterAsync(int count, CancellationToken cancellationToken)
    {
        try
        {
            await _redisStatsService.IncrementStatusCounterAsync(JobOccurrenceStatus.Skipped, count, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "Failed to increment Skipped counter (non-critical)");
        }
    }

    /// <summary>
    /// A job is still claimable only while its score is the one this cycle read and that score is due.
    /// A missing score (removed, or Redis unavailable) means the job must not be dispatched in this cycle.
    /// </summary>
    /// <remarks>
    /// Equality alone is not enough. The due list and the job's score are two reads: when another instance
    /// dispatches the job between them, this cycle reads the already advanced score as the job's slot, and
    /// that score is still unchanged under the lock. Without the due check the next slot then fired at once,
    /// a few milliseconds after the one the other instance had just sent.
    /// </remarks>
    internal static bool IsStillDueUnderLock(Dictionary<Guid, DateTime?> scoresUnderLock, ScheduledJob job, DateTime nowUtc)
        => scoresUnderLock.TryGetValue(job.Id, out var score) && score.HasValue && score.Value == job.ExecuteAt && score.Value <= nowUtc;

    /// <summary>
    /// Persists occurrences to database and publishes events.
    /// </summary>
    private async Task PersistOccurrencesAsync(
        AsyncServiceScope scope,
        FulowDbContext dbContext,
        IFulowRepositoryBase<JobOccurrence> jobOccurrenceRepository,
        Dictionary<Guid, ScheduledJob> allJobs,
        List<JobOccurrence> occurrences,
        List<JobOccurrence> occurrencesAsEvents,
        HashSet<Guid> oneTimeJobIds,
        CancellationToken cancellationToken)
    {
        try
        {
            await StoreOccurrencesAsync(scope, jobOccurrenceRepository, occurrences, oneTimeJobIds, cancellationToken);

            try
            {
                await _redisStatsService.IncrementTotalOccurrencesAsync(occurrences.Count, cancellationToken);
                await _redisStatsService.TrackExecutionsAsync([.. occurrences.Where(o => o.Status == JobOccurrenceStatus.Queued).Select(o => o.Id)], cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.Debug(ex, "Failed to update stats counters (non-critical)");
            }

            var eventPublisher = scope.ServiceProvider.GetService<IJobOccurrenceEventPublisher>();
            await eventPublisher.PublishOccurrenceCreatedAsync(occurrencesAsEvents, _logger, cancellationToken);
        }
        catch (Exception ex) when (ex is DbUpdateException or Npgsql.PostgresException { SqlState: "23503" }) // BulkExtensions throws the Postgres exception as is
        {
            // Nothing was written. Continuing would publish occurrences that do not exist, so an unexplained failure stays a failure.
            if (!await RemoveJobsMissingFromDatabaseAsync(scope, dbContext, jobOccurrenceRepository, allJobs, occurrences, oneTimeJobIds, cancellationToken))
                throw;
        }
    }

    /// <summary>
    /// Handles a failed insert by removing jobs that exist in Redis but no longer in the database, then inserting the rest.
    /// Without this a single stale entry fails the whole batch on every poll.
    /// </summary>
    /// <returns>False when no stale job explains the failure.</returns>
    private async Task<bool> RemoveJobsMissingFromDatabaseAsync(
        AsyncServiceScope scope,
        FulowDbContext dbContext,
        IFulowRepositoryBase<JobOccurrence> jobOccurrenceRepository,
        Dictionary<Guid, ScheduledJob> allJobs,
        List<JobOccurrence> occurrences,
        HashSet<Guid> oneTimeJobIds,
        CancellationToken cancellationToken)
    {
        var jobIdsToVerify = allJobs.Keys.ToList();

        var existingJobIds = await dbContext.ScheduledJobs
                                            .AsNoTracking()
                                            .Where(j => jobIdsToVerify.Contains(j.Id))
                                            .Select(j => j.Id)
                                            .ToListAsync(cancellationToken);

        var existingJobIdsSet = existingJobIds.ToHashSet();
        var invalidJobIds = jobIdsToVerify.Except(existingJobIdsSet).ToList();

        if (!invalidJobIds.IsNullOrEmpty())
        {
            _logger.Error("Found {Count} cached jobs that don't exist in DB (FK violation risk), removing: {JobIds}", invalidJobIds.Count, string.Join(", ", invalidJobIds));

            foreach (var invalidId in invalidJobIds)
            {
                allJobs.Remove(invalidId);
                await _redisScheduler.RemoveFromScheduledSetAsync(invalidId, cancellationToken);
                await _redisScheduler.RemoveCachedJobAsync(invalidId, cancellationToken);
            }

            occurrences.RemoveAll(j => invalidJobIds.Contains(j.JobId));
            await StoreOccurrencesAsync(scope, jobOccurrenceRepository, occurrences, oneTimeJobIds, cancellationToken);

            return true;
        }

        return false;
    }

    /// <summary>
    /// Records dispatch metrics.
    /// </summary>
    private void RecordDispatchMetrics(Stopwatch sw, int dispatchCount)
    {
        _metrics.RecordJobsDispatched(dispatchCount);
        _metrics.RecordDispatchDuration(sw.Elapsed.TotalMilliseconds, dispatchCount);
    }

    /// <summary>
    /// Updates Redis counters after successful dispatch.
    /// </summary>
    private async Task UpdateRedisCountersAfterDispatchAsync(int dispatchCount, CancellationToken cancellationToken)
    {
        if (dispatchCount <= 0)
            return;

        try
        {
            await _redisStatsService.IncrementStatusCounterAsync(JobOccurrenceStatus.Queued, dispatchCount, cancellationToken);
            _logger.Debug("Incremented Queued counter by {Count} for successfully dispatched jobs", dispatchCount);
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "Failed to increment Queued counter (non-critical)");
        }
    }

    /// <summary>
    /// Dispatches jobs to RabbitMQ in parallel.
    /// </summary>
    /// <returns>
    /// Occurrences whose publish failed and that will be retried, and occurrences that were abandoned
    /// without being published because the schedule could not be advanced.
    /// </returns>
    private async Task<(List<JobOccurrence> Retry, List<JobOccurrence> Abandoned)> DispatchJobsToRabbitMQAsync(
        FulowDbContext dbContext,
        DispatchLease lease,
        List<ScheduledJob> jobsToDispatch,
        List<JobOccurrence> occurrences,
        Dictionary<Guid, RunDecision> decisions,
        ConcurrentBag<JobOccurrenceLog> logsToInsert,
        CancellationToken cancellationToken)
    {
        var retry = new ConcurrentBag<JobOccurrence>();
        var abandoned = new ConcurrentBag<JobOccurrence>();
        var occurrenceByJobId = occurrences.ToDictionary(o => o.JobId);

        // A job may have been dropped while persisting (FK verification path).
        var dispatchable = jobsToDispatch.Where(j => occurrenceByJobId.ContainsKey(j.Id)).ToList();

        // Sends are recorded while the next ones go out: whatever was sent during one write goes into the next. Only what
        // is sent in that short time is sent again when this process dies.
        var sent = Channel.CreateUnbounded<Guid>(new UnboundedChannelOptions { SingleReader = true });
        var recording = RecordSentAsync(dbContext, lease, sent.Reader);

        // One priority level at a time, highest first, so a lower priority message never reaches the broker ahead
        // of a higher priority one from the same cycle. Within a level publishes still run in parallel.
        try
        {
            foreach (var priorityGroup in dispatchable.GroupBy(j => Math.Clamp(j.Priority, ScheduledJob.MinPriority, ScheduledJob.MaxPriority)).OrderByDescending(g => g.Key))
            {
                await Parallel.ForEachAsync(priorityGroup, new ParallelOptions
                {
                    MaxDegreeOfParallelism = _parallelSends,
                    CancellationToken = CancellationToken.None
                }, async (job, _) =>
                {
                    if (await AdvanceAndPublishAsync(job, occurrenceByJobId[job.Id], decisions.GetValueOrDefault(job.Id), lease, logsToInsert, retry, abandoned, cancellationToken) && IsOneTime(job))
                        sent.Writer.TryWrite(occurrenceByJobId[job.Id].Id);
                });
            }
        }
        finally
        {
            sent.Writer.Complete();
            await recording;
        }

        lease.Settle(retry.Select(o => o.Id));
        lease.Settle(abandoned.Select(o => o.Id));

        return ([.. retry], [.. abandoned]);
    }

    /// <summary>
    /// Moves one job's schedule on and, unless its run was skipped, publishes it. A shutdown stops publishing only: the
    /// occurrence then keeps a retry time, so the next dispatcher sends it.
    /// </summary>
    /// <returns>True when the occurrence was sent.</returns>
    private async Task<bool> AdvanceAndPublishAsync(ScheduledJob job,
                                              JobOccurrence occurrence,
                                              RunDecision decision,
                                              DispatchLease lease,
                                              ConcurrentBag<JobOccurrenceLog> logsToInsert,
                                              ConcurrentBag<JobOccurrence> retry,
                                              ConcurrentBag<JobOccurrence> abandoned,
                                              CancellationToken ct)
    {
        var oneTime = IsOneTime(job);

        // This process was held up for longer than its locks last, so another instance may be at work on the job. It sends
        // the stored occurrence of a one-time job; a recurring job is still due and fires there.
        if (!lease.IsHeld && oneTime)
        {
            _logger.Warning("Occurrence {OccurrenceId} of job {JobId} is left to the dispatch retry: the lock of the job ran out", occurrence.Id, job.Id);

            return false;
        }

        // The schedule moves first. The other order - publish, then reschedule - sends the job
        // twice whenever the Redis write after a successful publish fails. A one-time job is stamped as finished already:
        // an entry that could not be removed is dropped in a later cycle and must not keep its run from being sent.
        if (!lease.IsHeld || (!await TryAdvanceScheduleAsync(job, decision, CancellationToken.None) && !oneTime))
        {
            occurrence.Status = JobOccurrenceStatus.Failed;
            occurrence.Exception = "The schedule could not be advanced, so this occurrence was not dispatched. The job stays due and will fire again.";

            logsToInsert.Add(NewDispatchLog(occurrence, "Warning", occurrence.Exception));

            abandoned.Add(occurrence);

            return false;
        }

        // Skipped by the missed-run policy or a calendar: the schedule has moved on and there is nothing to send.
        if (occurrence.Status == JobOccurrenceStatus.Skipped)
            return false;

        try
        {
            ct.ThrowIfCancellationRequested();

            if (await _rabbitMQPublisher.PublishJobAsync(job, occurrence.Id, ct))
            {
                _logger.Debug("Job {JobId} ({JobType}) dispatched successfully with OccurrenceId {OccurrenceId}", job.Id, job.JobNameInWorker, occurrence.Id);
                return true;
            }

            _logger.Error("Failed to publish job {JobId}", job.Id);

            occurrence.Exception = "Failed to publish the job";
            logsToInsert.Add(NewDispatchLog(occurrence, "Warning", "Failed to publish the job"));

            retry.Add(occurrence);
        }
        catch (SecretResolutionException ex)
        {
            // Retrying does not make a missing secret appear, and nothing was published.
            _logger.Warning("Occurrence {OccurrenceId} of job {JobId} failed before dispatch: {Reason}", occurrence.Id, job.Id, ex.Message);

            occurrence.Status = JobOccurrenceStatus.Failed;
            occurrence.Exception = ex.Message;
            occurrence.NextDispatchRetryAt = null;
            logsToInsert.Add(NewDispatchLog(occurrence, "Error", ex.Message));

            abandoned.Add(occurrence);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            occurrence.Exception = "Dispatch was interrupted by a shutdown";
            logsToInsert.Add(NewDispatchLog(occurrence, "Warning", occurrence.Exception));

            retry.Add(occurrence);
        }
        catch (Exception ex)
        {
            occurrence.Exception = $"Dispatch exception: {ex.Message}";
            logsToInsert.Add(NewDispatchLog(occurrence, "Error", $"Exception during dispatch: {ex.Message}"));

            retry.Add(occurrence);
        }

        return false;
    }

    private static JobOccurrenceLog NewDispatchLog(JobOccurrence occurrence, string level, string message, Dictionary<string, object> data = null) => new()
    {
        Id = Guid.CreateVersion7(),
        ProjectId = occurrence.ProjectId,
        OccurrenceId = occurrence.Id,
        Timestamp = DateTime.UtcNow,
        Level = level,
        Message = message,
        Category = "Dispatcher",
        Data = data
    };

    /// <summary>
    /// Records the outcome of failed dispatches. Publish failures stay Queued with a retry time so that
    /// <see cref="RetryFailedDispatchesAsync"/> picks them up; the schedule has already moved on, so the
    /// retry is the only thing that re-sends this occurrence.
    /// </summary>
    private async Task HandleFailedDispatchesAsync(
        AsyncServiceScope scope,
        List<JobOccurrence> retryOccurrences,
        List<JobOccurrence> abandonedOccurrences,
        ConcurrentBag<JobOccurrenceLog> logsToInsert,
        CancellationToken cancellationToken)
    {
        if (retryOccurrences.Count == 0 && abandonedOccurrences.Count == 0)
            return;

        foreach (var failedOccurrence in retryOccurrences)
        {
            var (nextRetryTime, retryDelaySeconds) = ScheduleNextDispatchRetry(failedOccurrence);

            _logger.Debug("Occurrence {OccurrenceId} failed to dispatch (attempt {Attempt}). Next retry at {RetryTime} (in {Delay}s)",
                failedOccurrence.Id, failedOccurrence.DispatchRetryCount, nextRetryTime, retryDelaySeconds);

            logsToInsert.Add(NewDispatchLog(failedOccurrence,
                                            "Warning",
                                            $"Dispatch failed (attempt {failedOccurrence.DispatchRetryCount}). Scheduled for retry at {nextRetryTime:HH:mm:ss}",
                                            new Dictionary<string, object>
                                            {
                                                ["RetryCount"] = failedOccurrence.DispatchRetryCount,
                                                ["NextRetryAt"] = nextRetryTime.ToString("O"),
                                                ["RetryDelaySeconds"] = retryDelaySeconds
                                            }));
        }

        await UpdateFailedStatusCountersAsync(abandonedOccurrences.Count, cancellationToken);

        var jobOccurrenceRepository = scope.ServiceProvider.GetRequiredService<IFulowRepositoryBase<JobOccurrence>>();

        await jobOccurrenceRepository.BulkUpdateAsync([.. retryOccurrences, .. abandonedOccurrences], (bc) =>
        {
            bc.PropertiesToInclude = bc.PropertiesToIncludeOnUpdate = _updatePropNames;
        }, cancellationToken: cancellationToken);

        _logger.Debug("Updated {Retry} occurrences with a retry schedule and {Abandoned} abandoned occurrences", retryOccurrences.Count, abandonedOccurrences.Count);
    }

    private static (DateTime NextRetryAt, double DelaySeconds) ScheduleNextDispatchRetry(JobOccurrence occurrence)
    {
        var retryDelaySeconds = Math.Min(30 * Math.Pow(2, occurrence.DispatchRetryCount), 120);
        var nextRetryTime = DateTime.UtcNow.AddSeconds(retryDelaySeconds);

        occurrence.NextDispatchRetryAt = nextRetryTime;
        occurrence.DispatchRetryCount++;

        return (nextRetryTime, retryDelaySeconds);
    }

    /// <summary>
    /// Moves occurrences counted as Queued to Failed on the dashboard counters.
    /// </summary>
    private async Task UpdateFailedStatusCountersAsync(int count, CancellationToken cancellationToken)
    {
        try
        {
            for (var i = 0; i < count; i++)
                await _redisStatsService.UpdateStatusCountersAsync(JobOccurrenceStatus.Queued, JobOccurrenceStatus.Failed, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "Failed to update status counters (non-critical)");
        }
    }

    private bool CanDispatchBasedOnConcurrencyPolicy(HashSet<Guid> runningJobIdsSet, ScheduledJob job)
    {
        // Jobs with a concurrency key, run limit, group or one of the newer policies are decided per key by the execution
        // gate when they are published (Fulow.Infrastructure.Services.Execution). The job-wide running flag says nothing
        // about one key.
        if (Fulow.Application.Execution.ConcurrencyRules.UsesConcurrencyGate(job))
            return true;

        // Check ConcurrentExecutionPolicy
        var isRunning = runningJobIdsSet.Contains(job.Id);

        if (isRunning && job.ConcurrentExecutionPolicy == ConcurrentExecutionPolicy.Skip)
        {
            _logger.Debug("Job {JobId} ({JobType}) skipped: Already running (Policy: Skip, Running: {IsRunning})", job.Id, job.JobNameInWorker, isRunning);

            // When job finishes, it will naturally become "due" again based on cron schedule
            return false;
        }

        return true;
    }

    private bool CanDispatchBasedOnWorkerCapacity(ScheduledJob job,
                                                  Dictionary<string, (int currentJobs, int? maxParallelJobs)> workerCapacities,
                                                  Dictionary<string, (int currentJobs, int? maxParallelJobs)> consumerCapacities)
    {
        if (string.IsNullOrWhiteSpace(job.WorkerId))
            return true;

        // Check if worker is active
        if (!workerCapacities.TryGetValue(job.WorkerId, out var workerCapacity))
        {
            _logger.Warning("Job {JobId} assigned to non-existent worker {WorkerId} (not in pre-fetch). Skipping.", job.Id, job.WorkerId);
            return false;
        }

        // Check if worker is inactive (-1 marker)
        if (workerCapacity.currentJobs == -1)
        {
            _logger.Debug("Job {JobId} assigned to inactive worker {WorkerId}. Skipping for this iteration.", job.Id, job.WorkerId);
            return false;
        }

        // Check worker-level capacity (total) - using pre-fetched data
        if (workerCapacity.maxParallelJobs.HasValue && workerCapacity.currentJobs >= workerCapacity.maxParallelJobs.Value)
        {
            _logger.Debug("Worker {WorkerId} at capacity ({CurrentJobs}/{MaxJobs}), job {JobId} skipped", job.WorkerId, workerCapacity.currentJobs, workerCapacity.maxParallelJobs.Value, job.Id);
            return false;
        }

        // Check consumer-level capacity (per job type, across all instances) - using pre-fetched data
        var consumerKey = $"{job.WorkerId}:{job.JobNameInWorker}";

        if (consumerCapacities.TryGetValue(consumerKey, out var consumerCapacity))
        {
            // MaxParallelJobsPerWorker: Global limit for this job type across all worker instances
            // If null, no global consumer limit (only per-instance limit applies)
            if (consumerCapacity.maxParallelJobs.HasValue && consumerCapacity.currentJobs >= consumerCapacity.maxParallelJobs.Value)
            {
                _logger.Debug("Consumer {WorkerId}/{JobType} at global capacity ({CurrentJobs}/{MaxJobsPerWorker}), job {JobId} skipped",
                    job.WorkerId, job.JobNameInWorker, consumerCapacity.currentJobs, consumerCapacity.maxParallelJobs.Value, job.Id);

                return false;
            }
        }

        _logger.Debug("Worker {WorkerId} capacity check passed ({CurrentJobs}/{MaxJobs})", job.WorkerId, workerCapacity.currentJobs, workerCapacity.maxParallelJobs?.ToString() ?? "unlimited");

        return true;
    }

    /// <summary>
    /// Gets due jobs from Redis or database.
    /// </summary>
    /// <param name="dbContext"></param>
    /// <param name="dueJobIds"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    private async Task<Dictionary<Guid, ScheduledJob>> GetDueJobsAsync(FulowDbContext dbContext, List<Guid> dueJobIds, CancellationToken cancellationToken)
    {
        // 2. Get jobs from Redis cache
        var cachedJobs = await _redisScheduler.GetCachedJobsBulkAsync(dueJobIds, cancellationToken);

        _logger.Debug("Cache hit: {CacheHits}/{Total} jobs ({HitRate:P1})", cachedJobs.Count, dueJobIds.Count, cachedJobs.Count / (double)dueJobIds.Count);

        // 3. Find cache misses
        var cacheMissIds = dueJobIds.Except(cachedJobs.Keys).ToList();

        // 4. Fetch cache misses from database
        Dictionary<Guid, ScheduledJob> dbJobs = [];

        #region Fetch missing cache entries from DB

        if (cacheMissIds.Count != 0)
        {
            _logger.Debug("Cache miss: {Count} jobs, fetching from database", cacheMissIds.Count);

            // Normal query - Contains() works better without compiled query
            var dbJobsList = await dbContext.ScheduledJobs
                                            .AsNoTracking()
                                            .Where(j => cacheMissIds.Contains(j.Id) && j.IsActive && !j.IsExternal)
                                            .Select(ScheduledJob.Projections.CacheJob)
                                            .ToListAsync(cancellationToken);

            dbJobs = dbJobsList.ToDictionary(j => j.Id);

            // Remove stale Redis entries for jobs not found in DB
            var notFoundIds = cacheMissIds.Except(dbJobs.Keys).ToList();

            if (notFoundIds.Count > 0)
            {
                _logger.Warning("Found {Count} stale job references in the schedule (not in DB), cleaning up: {JobIds}", notFoundIds.Count, string.Join(", ", notFoundIds));

                foreach (var staleId in notFoundIds)
                {
                    await _redisScheduler.RemoveFromScheduledSetAsync(staleId, cancellationToken);
                    await _redisScheduler.RemoveCachedJobAsync(staleId, cancellationToken);
                }
            }

            // Cache warming: Add fetched jobs to cache
            foreach (var job in dbJobsList)
                await _redisScheduler.CacheJobDetailsAsync(job, ttl: TimeSpan.FromHours(24), cancellationToken);

            _logger.Debug("Cache warming: {Count} jobs added to the cache", dbJobsList.Count);
        }

        #endregion

        // 5. Merge cached and DB jobs
        var allJobs = cachedJobs.Concat(dbJobs).Where(j => !j.Value.IsExternal).ToDictionary(kvp => kvp.Key, kvp => kvp.Value);

        // 5.1. Populate ExecuteAt from ZSET for ALL jobs (since it's no longer in cache/DB)
        // Use bulk pipeline for efficiency (single Redis round-trip)
        var executeAtDict = await _redisScheduler.GetScheduledTimesBulkAsync(allJobs.Keys, cancellationToken);

        foreach (var (jobId, executeAt) in executeAtDict)
            if (executeAt.HasValue && allJobs.TryGetValue(jobId, out var job))
                job.ExecuteAt = executeAt.Value;

        return allJobs;
    }

    /// <summary>
    /// Advances a job's schedule for this dispatch: a recurring job moves to its next slot, a one-time job
    /// leaves the scheduled set.
    /// </summary>
    /// <returns>False when Redis did not take the change, in which case the job must not be published.</returns>
    private async Task<bool> TryAdvanceScheduleAsync(ScheduledJob job, RunDecision decision, CancellationToken cancellationToken)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(job.CronExpression))
            {
                var removed = await _redisScheduler.RemoveFromScheduledSetAsync(job.Id, cancellationToken);

                _logger.Debug("One-time job {JobId} removed from the schedule: {Removed}", job.Id, removed);

                return removed;
            }

            if (decision is null || decision.Kind == RunDecisionKind.InvalidSchedule)
            {
                _logger.Error("Failed to parse cron expression '{CronExpression}' for job {JobId}", job.CronExpression, job.Id);

                await _redisScheduler.RemoveFromScheduledSetAsync(job.Id, cancellationToken);
                await _redisScheduler.RemoveCachedJobAsync(job.Id, cancellationToken);

                return false;
            }

            // Worked out by RunPlanner in the job's time zone: the next cron run for a normal run, the next missed
            // run for a RunAll catch-up, or the first run on a non-excluded day after a calendar skip.
            var nextRun = decision.NextRunAtUtc;

            if (!nextRun.HasValue)
            {
                _logger.Warning("Cron expression {CronExpression} has no future occurrences, removing job {JobId}", job.CronExpression, job.Id);

                var removed = await _redisScheduler.RemoveFromScheduledSetAsync(job.Id, cancellationToken);
                await _redisScheduler.RemoveCachedJobAsync(job.Id, cancellationToken);

                return removed;
            }

            var updated = await _redisScheduler.UpdateScheduleAsync(job.Id, nextRun.Value, cancellationToken);

            _logger.Debug("Recurring job {JobId} rescheduled for {NextRun} (Cron: {CronExpression}): {Updated}", job.Id, nextRun.Value, job.CronExpression, updated);

            return updated;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to advance the schedule of job {JobId}", job.Id);

            return false;
        }
    }

    /// <summary>
    /// Performs startup recovery (zombie detection and Redis repopulation).
    /// Uses distributed lock to ensure only one instance performs recovery at a time (multi-instance safe).
    ///
    /// Sequential (blocks dispatcher start):
    ///   STEP 1 — Stale Redis cleanup (required before dispatcher polls Redis)
    ///   STEP 2 — Redis repopulation   (required before dispatcher polls Redis)
    ///
    /// Occurrences are deliberately left alone. Workers are separate processes, so an API restart says
    /// nothing about the jobs they are running; ZombieOccurrenceDetectorService judges those by heartbeat.
    /// </summary>
    /// <summary>
    /// When the schedule store has no record of any dispatcher poll, records the outage that the database shows: from the
    /// newest occurrence it holds (the last time anything was dispatched) until now.
    /// </summary>
    /// <returns>The recorded outage, or null when the store still had its own record or nothing was missed.</returns>
    private async Task<DispatcherOutage> DeriveOutageForLostScheduleAsync(FulowDbContext dbContext, CancellationToken cancellationToken)
    {
        try
        {
            var lastDispatch = await dbContext.JobOccurrences
                                              .AsNoTracking()
                                              .MaxAsync(o => (DateTime?)o.CreatedAt, cancellationToken);

            var now = DateTime.UtcNow;

            if (!lastDispatch.HasValue || !MisfireRules.IsMisfired(DateTime.SpecifyKind(lastDispatch.Value, DateTimeKind.Utc), now))
                return null;

            var outage = new DispatcherOutage(DateTime.SpecifyKind(lastDispatch.Value, DateTimeKind.Utc), now);

            if (!await _redisScheduler.SeedDispatcherOutageAsync(outage, cancellationToken))
                return null;

            _logger.Warning("The schedule store had no record of earlier dispatcher polls (empty after a restore, a flush or a data loss). "
                            + "The newest occurrence in the database is from {LastDispatch:u}; runs due since then are treated as missed and follow each job's missed-run policy.",
                            outage.StartUtc);

            return outage;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Could not derive the outage from the database; runs missed while the schedule store was empty are not caught up");
            return null;
        }
    }

    private async Task PerformStartupRecoveryAsync(CancellationToken cancellationToken)
    {
        const string recoveryLockName = "startup_recovery";
        var instanceId = _instanceId;

        // Try to acquire distributed lock - only one instance should perform recovery
        var lockAcquired = await _redisLock.TryAcquireNamedLockAsync(
            recoveryLockName,
            instanceId,
            TimeSpan.FromMinutes(5), // TTL ensures lock is released even if instance crashes
            cancellationToken);

        if (!lockAcquired)
        {
            _logger.Information("Startup recovery skipped - another instance is already performing recovery. This instance will proceed without recovery.");
            return;
        }

        try
        {
            _logger.Information("Starting startup recovery (instance {InstanceId} acquired lock)...", instanceId);

            await using var scope = _serviceProvider.CreateAsyncScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<FulowDbContext>();

            // NOTE: DeleteAllLocksAsync removed - it would delete locks from other running instances!
            // Each instance manages its own job locks during normal operation.

            // STEP 1: Clean up stale Redis data before repopulation
            _logger.Information("Cleaning up stale scheduled jobs...");

            try
            {
                // Get all scheduled job IDs from Redis
                var allScheduledInRedis = await _redisScheduler.GetDueJobsAsync(DateTime.UtcNow.AddYears(100), int.MaxValue, cancellationToken);

                if (allScheduledInRedis.Count > 0)
                {
                    _logger.Information("Found {Count} scheduled jobs, validating against database...", allScheduledInRedis.Count);

                    // Get all active job IDs from database
                    var activeJobIdsInDb = await dbContext.ScheduledJobs
                                                          .AsNoTracking()
                                                          .Where(j => j.IsActive)
                                                          .Select(j => j.Id)
                                                          .ToListAsync(cancellationToken);

                    var activeJobIdsSet = activeJobIdsInDb.ToHashSet();

                    // Find stale jobs (in Redis but not active in DB)
                    var staleJobIds = allScheduledInRedis.Except(activeJobIdsSet).ToList();

                    if (staleJobIds.Count > 0)
                    {
                        _logger.Warning("Found {Count} stale scheduled jobs (not active in DB), removing...", staleJobIds.Count);

                        // Batch remove from scheduled set (single Redis call)
                        await _redisScheduler.RemoveFromScheduledSetBulkAsync(staleJobIds, cancellationToken);

                        // Batch remove cached jobs (single Redis pipeline)
                        await _redisScheduler.RemoveCachedJobsBulkAsync(staleJobIds, cancellationToken);

                        _logger.Information("Cleaned up {Count} stale schedule entries", staleJobIds.Count);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Failed to clean up stale scheduled jobs, continuing with recovery...");
            }

            // STEP 2: Repopulate Redis with active jobs from database
            _logger.Information("Repopulating the schedule with active jobs from database...");

            var activeJobs = await _getAllActiveJobsCompiled(dbContext).ToListAsync(cancellationToken);

            // An empty schedule store (restored installation, flushed or lost Redis) has no record of the outage.
            // Derive it from the database, so runs due while the installation was down follow the missed-run policy.
            var lostScheduleOutage = await DeriveOutageForLostScheduleAsync(dbContext, cancellationToken);

            var addedCount = 0;
            var keptCount = 0;
            var cachedCount = 0;

            foreach (var job in activeJobs)
            {
                try
                {
                    // Check if job already exists in Redis
                    var existingScheduleTime = await _redisScheduler.GetScheduledTimeAsync(job.Id, cancellationToken);

                    // Redis holds the live schedule. Recovery only fills a gap - it never
                    // overwrites an existing score with the ExecuteAt column, which is
                    // frozen at the last create or update and is in the past for any
                    // recurring job that has run. Writing it back put every such job at a
                    // due score and made a restart fire the entire catalogue at once.
                    var scheduleTime = StartupScheduleResolver.Resolve(job.CronExpression, job.ExecuteAt, job.CompletedAt, existingScheduleTime, DateTime.UtcNow, job.TimeZoneId, lostScheduleOutage);

                    if (scheduleTime.HasValue)
                    {
                        var added = await _redisScheduler.AddToScheduledSetAsync(job.Id, scheduleTime.Value, cancellationToken);

                        if (added)
                            addedCount++;

                        _logger.Debug("Recovered schedule for job {JobId}: {ScheduleTime} (Cron: {CronExpression})", job.Id, scheduleTime.Value, job.CronExpression);
                    }
                    else if (existingScheduleTime.HasValue)
                    {
                        keptCount++;
                    }

                    // Cache job details
                    var cached = await _redisScheduler.CacheJobDetailsAsync(job, ttl: TimeSpan.FromHours(24), cancellationToken);

                    if (cached)
                        cachedCount++;
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, "Failed to process job {JobId} during startup recovery", job.Id);
                }
            }

            _logger.Information("Startup recovery completed. Schedule: {Added} added, {Kept} already scheduled. Cache: {Cached} warmed. Total active jobs: {Total}.", addedCount, keptCount, cachedCount, activeJobs.Count);

            // From now on a store that comes back without this marker has lost the schedule; see CheckScheduleLostAsync.
            await _redisScheduler.TryMarkScheduleLoadedAsync(cancellationToken);
        }
        finally
        {
            // Always release the lock when done (or on failure)
            await _redisLock.ReleaseNamedLockAsync(recoveryLockName, instanceId, cancellationToken);

            var redisStatsService = _serviceProvider.GetRequiredService<IStatsStore>();

            _ = Task.Run(async () =>
            {
                try
                {
                    await using var syncScope = _serviceProvider.CreateAsyncScope();

                    var dbContext = syncScope.ServiceProvider.GetRequiredService<FulowDbContext>();

                    await redisStatsService.SyncCountersFromDatabaseAsync(dbContext, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    _logger.Warning(ex, "Startup statistics sync failed (non-critical)");
                }
            }, CancellationToken.None);

        }
    }

    /// <summary>
    /// Waits for database to be ready and migrations to complete.
    /// </summary>
    private async Task WaitForDatabaseReadyAsync(CancellationToken cancellationToken)
    {
        const int maxRetries = 30; // 30 attempts
        const int delaySeconds = 2; // Wait 2 seconds between attempts

        _logger.Information("Waiting for database migrations to complete...");

        for (int attempt = 1; attempt <= maxRetries; attempt++)
        {
            try
            {
                await using var scope = _serviceProvider.CreateAsyncScope();

                var dbContext = scope.ServiceProvider.GetRequiredService<FulowDbContext>();

                // Check if JobOccurrences table exists (created in migration 002)
                var tableExists = await dbContext.Database.CanConnectAsync(cancellationToken);

                if (tableExists)
                {
                    // Throws until the migration that creates the table has run.
                    _ = await dbContext.JobOccurrences.AsNoTracking().AnyAsync(cancellationToken);

                    _logger.Information("Database migrations completed. JobOccurrences table is ready.");

                    return;
                }

                await Task.Delay(TimeSpan.FromSeconds(delaySeconds), cancellationToken);
            }
            catch (Exception ex) when (ex.Message.Contains("does not exist") || ex.Message.Contains("relation") || ex.Message.Contains("table"))
            {
                _logger.Information("Database not ready yet (attempt {Attempt}/{MaxRetries}). Waiting {Delay}s...", attempt, maxRetries, delaySeconds);

                await Task.Delay(TimeSpan.FromSeconds(delaySeconds), cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Unexpected error checking database readiness (attempt {Attempt}/{MaxRetries})", attempt, maxRetries);

                await Task.Delay(TimeSpan.FromSeconds(delaySeconds), cancellationToken);
            }
        }

        throw new InvalidOperationException($"Database did not become ready after {maxRetries} attempts ({maxRetries * delaySeconds}s). Ensure migrations are running and database is accessible.");
    }

    /// <summary>
    /// Retries occurrences that failed to dispatch (with exponential backoff).
    /// Runs on one instance at a time; otherwise two instances would publish the same occurrence.
    /// </summary>
    private async Task RetryFailedDispatchesAsync(CancellationToken cancellationToken)
    {
        if (!await _redisLock.TryAcquireNamedLockAsync(_dispatchRetryLockName, _instanceId, TimeSpan.FromMinutes(2), cancellationToken))
            return;

        try
        {
            await RetryFailedDispatchesCoreAsync(cancellationToken);
        }
        finally
        {
            await _redisLock.ReleaseNamedLockAsync(_dispatchRetryLockName, _instanceId, CancellationToken.None);
        }
    }

    private async Task RetryFailedDispatchesCoreAsync(CancellationToken cancellationToken)
    {
        await using var scope = _serviceProvider.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<FulowDbContext>();

        var retryOccurrences = await ReadDispatchRetriesAsync(dbContext, DateTime.UtcNow, _maxDispatchRetryAttempts).ToListAsync(cancellationToken);

        if (retryOccurrences.Count == 0)
            return;

        _logger.Debug("Retrying {Count} failed dispatch occurrences", retryOccurrences.Count);

        var jobIds = retryOccurrences.Select(o => o.JobId).Distinct().ToList();

        // Normal query - Contains() works better without compiled query
        var jobsList = await dbContext.ScheduledJobs
                                      .AsNoTracking()
                                      .Where(j => jobIds.Contains(j.Id))
                                      .Select(ScheduledJob.Projections.RetryFailedOccurrence)
                                      .ToListAsync(cancellationToken);

        var jobs = jobsList.ToDictionary(j => j.Id);

        var successfulRetries = new List<JobOccurrence>();
        var failedRetries = new List<JobOccurrence>();
        var retryLogs = new List<JobOccurrenceLog>();

        foreach (var occurrence in retryOccurrences)
        {
            // The rest stays due. What was published so far is recorded below, or it would be published again.
            if (cancellationToken.IsCancellationRequested)
                break;

            if (!jobs.TryGetValue(occurrence.JobId, out var job))
            {
                _logger.Debug("Job {JobId} not found for occurrence {OccurrenceId}, marking as failed", occurrence.JobId, occurrence.Id);

                MarkDispatchFailed(occurrence, "Job not found during retry");
                failedRetries.Add(occurrence);

                continue;
            }

            // The broker may have taken the first message and only its answer got lost.
            job.Resent = true;

            string failureReason;

            try
            {
                if (await _rabbitMQPublisher.PublishJobAsync(job, occurrence.CorrelationId, cancellationToken))
                {
                    retryLogs.Add(NewDispatchLog(occurrence, "Information", $"Dispatch retry successful (attempt {occurrence.DispatchRetryCount})"));
                    successfulRetries.Add(occurrence);

                    // Recorded in small groups for the same reason as in the dispatch: what is not recorded is sent again.
                    if (successfulRetries.Count % _sendGroupSize == 0)
                        await CompleteSuccessfulRetriesAsync(dbContext, successfulRetries[^_sendGroupSize..], jobs, CancellationToken.None);

                    _logger.Debug("Occurrence {OccurrenceId} successfully dispatched on retry attempt {Attempt}", occurrence.Id, occurrence.DispatchRetryCount);

                    continue;
                }

                failureReason = await DescribeUnservedWorkerAsync(job, cancellationToken) ?? $"Failed to dispatch after {_maxDispatchRetryAttempts} attempts";
            }
            catch (SecretResolutionException ex)
            {
                MarkDispatchFailed(occurrence, ex.Message);
                retryLogs.Add(NewDispatchLog(occurrence, "Error", ex.Message));
                failedRetries.Add(occurrence);

                continue;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Exception during dispatch retry for occurrence {OccurrenceId}", occurrence.Id);

                failureReason = $"Exception during retry: {ex.Message}";
            }

            if (occurrence.DispatchRetryCount >= _maxDispatchRetryAttempts - 1)
            {
                MarkDispatchFailed(occurrence, failureReason);

                retryLogs.Add(NewDispatchLog(occurrence, "Error", $"Max dispatch retry attempts reached ({_maxDispatchRetryAttempts}). Marking as failed."));
            }
            else
            {
                var (nextRetryAt, _) = ScheduleNextDispatchRetry(occurrence);

                retryLogs.Add(NewDispatchLog(occurrence, "Warning", $"Dispatch retry failed (attempt {occurrence.DispatchRetryCount}). Next retry at {nextRetryAt:HH:mm:ss}"));
            }

            failedRetries.Add(occurrence);
        }

        if (successfulRetries.Count % _sendGroupSize != 0)
            await CompleteSuccessfulRetriesAsync(dbContext, successfulRetries[^(successfulRetries.Count % _sendGroupSize)..], jobs, CancellationToken.None);

        if (failedRetries.Count > 0)
        {
            // A row that is no longer Queued is being handled by someone else (cancelled, or zombie-detected).
            await dbContext.BulkUpdateGuardedAsync(failedRetries,
                                                   (_, row) => row.Status == JobOccurrenceStatus.Queued,
                                                   bc => bc.PropertiesToInclude = bc.PropertiesToIncludeOnUpdate = _updatePropNames,
                                                   CancellationToken.None);

            await ClearCompletedStampAsync(dbContext, [.. failedRetries.Where(o => o.Status == JobOccurrenceStatus.Failed).Select(o => o.Id)], CancellationToken.None);

            await UpdateFailedStatusCountersAsync(failedRetries.Count(o => o.Status == JobOccurrenceStatus.Failed), CancellationToken.None);
        }

        if (retryLogs.Count > 0)
        {
            var jobOccurrenceLogRepository = scope.ServiceProvider.GetRequiredService<IFulowRepositoryBase<JobOccurrenceLog>>();
            await jobOccurrenceLogRepository.BulkAddAsync(retryLogs, cancellationToken: CancellationToken.None);
            _logger.Debug("Bulk inserted {Count} retry logs", retryLogs.Count);
        }

        _logger.Information("Dispatch retry completed: {Success} successful, {Failed} failed", successfulRetries.Count, failedRetries.Count);
    }

    private static void MarkDispatchFailed(JobOccurrence occurrence, string reason)
    {
        occurrence.Status = JobOccurrenceStatus.Failed;
        occurrence.Exception = reason;
        occurrence.NextDispatchRetryAt = null;
    }

    /// <summary>
    /// Clears the retry state of re-published occurrences and stamps one-time jobs as finished.
    /// Status is not written: the worker may already have reported Running by now.
    /// </summary>
    private static async Task CompleteSuccessfulRetriesAsync(FulowDbContext dbContext, List<JobOccurrence> successfulRetries, Dictionary<Guid, ScheduledJob> jobs, CancellationToken cancellationToken)
    {
        var occurrenceIds = successfulRetries.Select(o => o.Id).ToList();

        await dbContext.JobOccurrences
                       .Where(o => occurrenceIds.Contains(o.Id))
                       .ExecuteUpdateAsync(setters => setters.SetProperty(o => o.NextDispatchRetryAt, (DateTime?)null)
                                                             .SetProperty(o => o.Exception, o => o.Status == JobOccurrenceStatus.Queued ? null : o.Exception), cancellationToken);

        var oneTimeJobIds = successfulRetries.Select(o => jobs[o.JobId]).Where(j => string.IsNullOrWhiteSpace(j.CronExpression)).Select(j => j.Id).Distinct().ToList();

        if (oneTimeJobIds.Count == 0)
            return;

        var stampedAt = DateTime.UtcNow;

        await dbContext.ScheduledJobs
                       .Where(j => oneTimeJobIds.Contains(j.Id) && j.CompletedAt == null)
                       .ExecuteUpdateAsync(setters => setters.SetProperty(j => j.CompletedAt, stampedAt), cancellationToken);
    }
}
