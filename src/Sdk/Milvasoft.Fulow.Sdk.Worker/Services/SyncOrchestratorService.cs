using Microsoft.Extensions.Hosting;
using Milvasoft.Core.Abstractions;
using Milvasoft.Fulow.Sdk.Worker.Persistence;

namespace Milvasoft.Fulow.Sdk.Worker.Services;

/// <summary>
/// Background service that periodically synchronizes local state to scheduler.
/// Handles retry logic with exponential backoff for failed sync attempts.
/// </summary>
public class SyncOrchestratorService(OutboxService outboxService,
                                     LocalStateStore localStore,
                                     ConnectionMonitor connectionMonitor,
                                     IMilvaLogger logger,
                                     Options.WorkerOptions options) : BackgroundService
{
    private const int _statusBatchSize = 100;
    private const int _logBatchSize = 1000;

    private readonly OutboxService _outboxService = outboxService;
    private readonly LocalStateStore _localStore = localStore;
    private readonly ConnectionMonitor _connectionMonitor = connectionMonitor;
    private readonly IMilvaLogger _logger = logger;
    private readonly TimeSpan _syncInterval = TimeSpan.FromSeconds(options.OfflineResilience?.SyncIntervalSeconds ?? 30);
    private readonly TimeSpan _cleanupInterval = TimeSpan.FromHours(options.OfflineResilience?.CleanupIntervalHours ?? 1);
    private readonly TimeSpan _recordRetention = TimeSpan.FromDays(options.OfflineResilience?.RecordRetentionDays ?? 1);
    private readonly int _maxSyncRetries = Math.Max(1, options.OfflineResilience?.MaxSyncRetries ?? 3);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger?.Information("Sync Orchestrator started. SyncInterval: {SyncInterval}s, CleanupInterval: {CleanupInterval}h, RecordRetention: {RecordRetention}d", _syncInterval.TotalSeconds, _cleanupInterval.TotalHours, _recordRetention.TotalDays);

        // Initialize local state store
        await _localStore.InitializeAsync(stoppingToken);

        var cleanupTimer = DateTime.UtcNow;
        var statsTimer = DateTime.UtcNow;
        var statsInterval = TimeSpan.FromMinutes(5); // Log stats every 5 minutes

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // Check connection health
                var isHealthy = _connectionMonitor.IsRabbitMQHealthy;

                if (isHealthy)
                {
                    await SyncPendingAsync(stoppingToken);
                }
                else
                    _logger?.Information("Connection unhealthy, skipping sync cycle");

                // Periodic statistics logging
                if (DateTime.UtcNow - statsTimer >= statsInterval)
                {
                    var stats = await _localStore.GetStatsAsync(stoppingToken);

                    if (stats.TotalPendingRecords > 0)
                    {
                        var oldestAge = stats.OldestPendingRecordAge?.ToString(@"dd\.hh\:mm\:ss") ?? "N/A";

                        _logger?.Debug("[LocalStore Stats] Pending: {PendingTotal} (Status: {PendingStatus}, Logs: {PendingLogs}), Active Jobs: {ActiveJobs}, Oldest Record: {OldestAge}", stats.TotalPendingRecords, stats.PendingStatusUpdates, stats.PendingLogs, stats.ActiveJobs, oldestAge);

                        if (stats.OldestPendingRecordAge?.TotalHours > 1)
                            _logger?.Warning("[LocalStore] Old pending records detected! Oldest: {OldestAge}. Check connection health.", oldestAge);
                    }

                    statsTimer = DateTime.UtcNow;
                }

                // Periodic cleanup of old records
                if (DateTime.UtcNow - cleanupTimer >= _cleanupInterval)
                {
                    _logger?.Information("Running cleanup of old failed sync attempts (retention: {RecordRetention} days)...", _recordRetention.TotalDays);

                    await _localStore.CleanupSyncedRecordsAsync(_recordRetention, stoppingToken);

                    cleanupTimer = DateTime.UtcNow;
                }
            }
            catch (Exception ex)
            {
                _logger?.Error(ex, "Error in sync orchestrator cycle");
            }

            // Wait for next sync interval
            try
            {
                await Task.Delay(_syncInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                // Expected during shutdown
                break;
            }
        }

        _logger?.Information("Sync Orchestrator stopping...");
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        // The periodic sync ends first, so the final one does not send the same records at the same time.
        await base.StopAsync(cancellationToken);

        _logger?.Information("Sync Orchestrator: Performing final sync before shutdown...");

        try
        {
            // Uses the configured limit: a lower one here would drop records that merely failed once before.
            await SyncPendingAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger?.Warning(ex, "Error during final sync on shutdown");
        }
    }

    /// <summary>
    /// Sends everything that was stored while the broker was away.
    /// </summary>
    private async Task SyncPendingAsync(CancellationToken cancellationToken)
    {
        await DrainAsync("Status", _statusBatchSize, size => _outboxService.SyncStatusUpdatesAsync(size, _maxSyncRetries, cancellationToken), cancellationToken);
        await DrainAsync("Logs", _logBatchSize, size => _outboxService.SyncLogsAsync(size, _maxSyncRetries, cancellationToken), cancellationToken);
    }

    /// <summary>
    /// Sends batch after batch as long as they are full. One batch per interval would take many minutes after an outage of
    /// a busy worker, and its finished jobs would look like running or lost ones all that time.
    /// Stops at the first failure: trying again at once would use up the retries of a record while the broker is still away.
    /// </summary>
    private async Task DrainAsync(string name, int batchSize, Func<int, Task<SyncResult>> syncBatch, CancellationToken cancellationToken)
    {
        SyncResult result;

        do
        {
            result = await syncBatch(batchSize);

            if (!result.Skipped && (result.SyncedCount > 0 || result.FailedCount > 0))
                _logger?.Information("{Name} sync: {Message} (Synced: {Synced}, Failed: {Failed})", name, result.Message, result.SyncedCount, result.FailedCount);
        }
        while (result.SyncedCount == batchSize && !cancellationToken.IsCancellationRequested);
    }
}
