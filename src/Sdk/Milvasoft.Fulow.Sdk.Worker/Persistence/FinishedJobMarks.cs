using Milvasoft.Core.Abstractions;
using Milvasoft.Fulow.Sdk.Worker.Core;
using Milvasoft.Fulow.Sdk.Worker.Options;
using StackExchange.Redis;

namespace Milvasoft.Fulow.Sdk.Worker.Persistence;

/// <summary>
/// Finished runs, marked in Redis for the other instances of the worker.
/// </summary>
/// <remarks>
/// RabbitMQ forgets acknowledgements it has not written yet when it is killed, and delivers those messages again. The local
/// store recognises the runs of its own instance only, so a finished job ran a second time on the other instances.
/// Best effort: without Redis a redelivered job runs again, as delivery is at least once.
/// </remarks>
internal sealed class FinishedJobMarks(IConnectionMultiplexer redis, WorkerOptions options, IMilvaLogger logger)
{
    /// <summary>
    /// How long a run stays marked. A broker loses the acknowledgements of its last seconds, so this is the time it may take to
    /// come back. At 1,000 jobs a second it keeps 600,000 marks.
    /// </summary>
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan _readTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The key of the current attempt. A later attempt of the occurrence is another run.
    /// </summary>
    internal static string Key(string prefix, Guid occurrenceId) => $"{prefix}finished:{occurrenceId:N}:{OccurrenceAttempt.Current ?? 0}";

    /// <summary>
    /// Marks the current attempt as finished. Does not wait for Redis.
    /// </summary>
    public void Mark(Guid occurrenceId)
    {
        if (occurrenceId == Guid.Empty || redis is not { IsConnected: true })
            return;

        try
        {
            redis.GetDatabase(options.Redis.Database).StringSet(Key(options.Redis.KeyPrefix, occurrenceId), 1, Lifetime, flags: CommandFlags.FireAndForget);
        }
        catch (Exception ex)
        {
            logger?.Debug(ex, "Could not mark occurrence {CorrelationId} as finished", occurrenceId);
        }
    }

    /// <summary>
    /// Whether an instance of the worker has finished the current attempt. False when Redis does not answer.
    /// </summary>
    public async Task<bool> IsMarkedAsync(Guid occurrenceId, CancellationToken cancellationToken)
    {
        if (occurrenceId == Guid.Empty || redis is not { IsConnected: true })
            return false;

        try
        {
            return await redis.GetDatabase(options.Redis.Database).KeyExistsAsync(Key(options.Redis.KeyPrefix, occurrenceId)).WaitAsync(_readTimeout, cancellationToken);
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            logger?.Warning(ex, "Could not check whether occurrence {CorrelationId} has finished already. It runs again.", occurrenceId);

            return false;
        }
    }
}
