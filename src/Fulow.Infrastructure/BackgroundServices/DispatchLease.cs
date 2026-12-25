using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Fulow.Application.Interfaces.Coordination;
using Fulow.Infrastructure.Persistence.Context;
using Milvasoft.Core.Abstractions;
using System.Collections.Concurrent;

namespace Fulow.Infrastructure.BackgroundServices;

/// <summary>
/// What a dispatcher holds while it sends one batch: the locks of the batch's jobs, and the send time of the occurrences
/// it has stored but not sent yet. Both are renewed for as long as the dispatcher lives.
/// </summary>
/// <remarks>
/// Because they are renewed they can be short: when the process dies, another instance takes the jobs and the unsent
/// occurrences over one lock TTL later, however large the batch was.
/// </remarks>
internal sealed class DispatchLease : IAsyncDisposable
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILockService _locks;
    private readonly IMilvaLogger _logger;
    private readonly List<Guid> _jobIds;
    private readonly string _owner;
    private readonly TimeSpan _ttl;
    private readonly ConcurrentDictionary<Guid, byte> _unsent = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _renewal;
    private long _validUntilTicks;

    /// <param name="scopeFactory">Gives the renewal a database context of its own.</param>
    /// <param name="locks">The lock service that holds the job locks.</param>
    /// <param name="logger">Logger of the dispatcher.</param>
    /// <param name="jobIds">The jobs this instance has locked.</param>
    /// <param name="owner">Owner of the locks.</param>
    /// <param name="ttl">TTL of the locks.</param>
    /// <param name="acquiredAtUtc">A time before the locks were taken.</param>
    public DispatchLease(IServiceScopeFactory scopeFactory, ILockService locks, IMilvaLogger logger, List<Guid> jobIds, string owner, TimeSpan ttl, DateTime acquiredAtUtc)
    {
        _scopeFactory = scopeFactory;
        _locks = locks;
        _logger = logger;
        _jobIds = jobIds;
        _owner = owner;
        _ttl = ttl;
        _validUntilTicks = (acquiredAtUtc + ttl).Ticks;
        _renewal = jobIds.Count == 0 ? Task.CompletedTask : Task.Run(RenewLoopAsync);
    }

    /// <summary>
    /// False once a renewal is overdue: another instance may own the jobs by now, so nothing more may be sent.
    /// </summary>
    public bool IsHeld => DateTime.UtcNow.Ticks < Interlocked.Read(ref _validUntilTicks);

    /// <summary>
    /// When another instance may send an occurrence that is stored now.
    /// </summary>
    public DateTime TakeoverTime() => DateTime.UtcNow + _ttl;

    /// <summary>
    /// Keeps pushing back the takeover time of these occurrences until they are settled.
    /// </summary>
    public void Track(IEnumerable<Guid> occurrenceIds)
    {
        foreach (var id in occurrenceIds)
            _unsent[id] = 0;
    }

    /// <summary>
    /// The outcome of these occurrences is known; they are not renewed any more.
    /// </summary>
    public void Settle(IEnumerable<Guid> occurrenceIds)
    {
        foreach (var id in occurrenceIds)
            _unsent.TryRemove(id, out _);
    }

    private async Task RenewLoopAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(Math.Max(500, _ttl.TotalMilliseconds / 3)));

        try
        {
            while (await timer.WaitForNextTickAsync(_stop.Token))
            {
                // Taken before the writes, so the local view never outlives what was written.
                var renewedAt = DateTime.UtcNow;

                try
                {
                    if (await _locks.ExtendLocksBulkAsync(_jobIds, _owner, _ttl, _stop.Token) < _jobIds.Count)
                    {
                        _logger.Warning("Not every job lock of this dispatch batch could be renewed.");
                        continue;
                    }

                    var unsent = _unsent.Keys.ToList();

                    if (unsent.Count > 0)
                    {
                        await using var scope = _scopeFactory.CreateAsyncScope();
                        var takeover = renewedAt + _ttl;

                        await scope.ServiceProvider.GetRequiredService<FulowDbContext>().JobOccurrences
                                   .Where(o => unsent.Contains(o.Id) && o.Status == JobOccurrenceStatus.Queued && o.NextDispatchRetryAt != null)
                                   .ExecuteUpdateAsync(s => s.SetProperty(o => o.NextDispatchRetryAt, takeover), _stop.Token);
                    }

                    Interlocked.Exchange(ref _validUntilTicks, (renewedAt + _ttl).Ticks);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.Warning(ex, "Could not renew the locks of this dispatch batch.");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The batch is done.
        }
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _renewal;
        _stop.Dispose();
    }
}
