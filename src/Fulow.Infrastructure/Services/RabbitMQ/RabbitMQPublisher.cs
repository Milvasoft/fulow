using Microsoft.Extensions.Logging;
using Fulow.Application.Interfaces.RabbitMQ;
using Fulow.Application.Interfaces;
using Fulow.Application.Interfaces.Ai;
using Fulow.Application.Interfaces.Secrets;
using Fulow.Infrastructure.Services.Messaging;
using Milvasoft.Core.Abstractions;
using Milvasoft.Core.Helpers;
using Milvasoft.Fulow.Sdk.Utils;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using System.Collections.Concurrent;

namespace Fulow.Infrastructure.Services.RabbitMQ;

/// <summary>
/// RabbitMQ publisher implementation for job dispatching.
/// </summary>
public class RabbitMQPublisher : IRabbitMQPublisher
{
    // Channels kept open between publishes. More may be open at a time; those are closed after use.
    private const int _maxIdleChannels = 32;

    private readonly ConcurrentStack<IChannel> _idleChannels = new();
    private readonly RabbitMQConnectionFactory _connectionFactory;
    private readonly IMilvaLogger _logger;
    private readonly JobMessageBodyBuilder _bodyBuilder;

    /// <summary>
    /// Initializes a new instance of the <see cref="RabbitMQPublisher"/> class.
    /// </summary>
    public RabbitMQPublisher(RabbitMQConnectionFactory connectionFactory,
                             ILoggerFactory loggerFactory,
                             ISecretResolver secretResolver = null,
                             ISecretTemplateStore templateStore = null,
                             IAiJobConnectionExpander connectionExpander = null,
                             IConnectorJobExpander connectorExpander = null)
    {
        _connectionFactory = connectionFactory;
        _bodyBuilder = new JobMessageBodyBuilder(secretResolver, templateStore, connectionExpander, connectorExpander);
        _logger = loggerFactory.CreateMilvaLogger<RabbitMQPublisher>();
    }

    /// <inheritdoc/>
    public async Task<bool> PublishJobAsync(ScheduledJob job, Guid occurrenceId, CancellationToken cancellationToken = default)
    {
        // Outside the try below on purpose: a missing secret is not a broker problem, so it must not turn into
        // "return false" (which callers retry) but reach the caller, which fails the occurrence.
        var body = await BuildMessageBodyAsync(job, occurrenceId, cancellationToken);

        IChannel channel = null;
        var reusable = false;

        try
        {
            // Publisher confirms enabled: BasicPublishAsync below only completes once RabbitMQ has acked the message.
            channel = await RentChannelAsync(cancellationToken);

            // Determine routing key:
            // 1. If job has specific routing patterns (from worker), use first one
            // 2. Otherwise, generate from JobType
            string routingKey;

            if (!string.IsNullOrWhiteSpace(job.RoutingPattern))
            {
                // Use first routing pattern from worker
                // Example: worker has ["test.*", "send.email.*"] ? use "test.job" pattern
                var pattern = job.RoutingPattern;

                routingKey = pattern.Replace("*", "job").Replace("..", "."); // "test.*" → "test.job"

                _logger.Debug("Using worker routing pattern '{Pattern}' → routing key '{RoutingKey}' for job {JobId}", pattern, routingKey, job.Id);
            }
            else
            {
                // Fallback: Generate routing key from JobType + WorkerId
                // This ensures worker-specific routing even without explicit RoutingPattern
                routingKey = GetRoutingKeyFromJobType(job.JobNameInWorker, job.WorkerId);

                _logger.Debug("Generated routing key '{RoutingKey}' from JobType '{JobType}' and WorkerId '{WorkerId}' for job {JobId}", routingKey, job.JobNameInWorker, job.WorkerId ?? "null", job.Id);
            }

            // Create message properties
            var properties = new BasicProperties
            {
                Persistent = true, // Survive broker restart
                ContentType = "application/json",
                MessageId = job.Id.ToString(),
                CorrelationId = occurrenceId.ToString(), // Unique occurrence ID sent to worker
                Timestamp = new AmqpTimestamp(DateTimeOffset.UtcNow.ToUnixTimeSeconds()),
                // AMQP priority 0-9. Worker queues are not declared with x-max-priority yet, so today the broker
                // ignores it; ordering comes from the dispatcher sending higher priority jobs first.
                Priority = (byte)Math.Clamp(job.Priority, ScheduledJob.MinPriority, ScheduledJob.MaxPriority),
                Headers = new Dictionary<string, object>
                {
                    ["JobType"] = job.JobNameInWorker,
                    ["ExecuteAt"] = job.ExecuteAt.ToString("O"),
                    ["IsRecurring"] = job.CronExpression != null,
                    ["OccurrenceId"] = occurrenceId.ToString(),
                    ["RoutingKey"] = routingKey,
                    ["WorkerId"] = job.WorkerId ?? "any"
                }
            };

            // Detect mandatory returns: RabbitMQ fires BasicReturn when no queue binding matches
            // the routing key (i.e. the target worker is offline or its queue was never declared).
            var returnTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

            Task OnReturnAsync(object sender, BasicReturnEventArgs args)
            {
                returnTcs.TrySetResult(args.ReplyText ?? "No route");
                return Task.CompletedTask;
            }

            channel.BasicReturnAsync += OnReturnAsync;

            try
            {
                // Publish to TOPIC EXCHANGE with routing key
                await channel.BasicPublishAsync(exchange: WorkerConstant.ExchangeName,
                                                routingKey: routingKey,
                                                mandatory: true,
                                                basicProperties: properties,
                                                body: body,
                                                cancellationToken: cancellationToken);
            }
            catch (PublishReturnException ex)
            {
                returnTcs.TrySetResult(ex.ReplyText ?? "No route");
            }
            finally
            {
                channel.BasicReturnAsync -= OnReturnAsync;
            }

            // The broker has answered for this message, so nothing of it can turn up in the next publish. Without confirms
            // that is never known, and after any other failure the state of the channel is not.
            reusable = _connectionFactory.PublisherConfirmsEnabled;

            // With confirms, the broker sends basic.return before basic.ack, so once the publish above has
            // returned the answer is already known. Without confirms nothing marks the end of the exchange,
            // so the broker gets a moment to return the message.
            if (!_connectionFactory.PublisherConfirmsEnabled)
                await Task.WhenAny(returnTcs.Task, Task.Delay(500, cancellationToken));

            var returnedReason = returnTcs.Task.IsCompleted ? await returnTcs.Task : null;

            if (returnedReason != null)
            {
                _logger.Warning("Job {JobId} ({JobType}) could not be routed — no worker queue bound for routing key '{RoutingKey}'. Reason: {Reason}. Worker '{WorkerId}' may be offline.", job.Id, job.JobNameInWorker, routingKey, returnedReason, job.WorkerId ?? "any");

                return false;
            }

            _logger.Debug("Job {JobId} ({JobType}) published to exchange {ExchangeName} with routing key '{RoutingKey}' and OccurrenceId {OccurrenceId}", job.Id, job.JobNameInWorker, WorkerConstant.ExchangeName, routingKey, occurrenceId);

            return true;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to publish job {JobId} with OccurrenceId {OccurrenceId} to RabbitMQ", job.Id, occurrenceId);

            return false;
        }
        finally
        {
            if (channel is not null)
                await ReturnChannelAsync(channel, reusable);
        }
    }

    /// <summary>
    /// Takes an open channel for one publish. Opening and closing one for every message cost more round trips to the
    /// broker than the publish itself.
    /// </summary>
    private async Task<IChannel> RentChannelAsync(CancellationToken cancellationToken)
    {
        while (_idleChannels.TryPop(out var channel))
        {
            if (channel.IsOpen)
                return channel;

            await CloseChannelAsync(channel);
        }

        return await _connectionFactory.CreateChannelAsync(enablePublisherConfirms: true, cancellationToken);
    }

    private async Task ReturnChannelAsync(IChannel channel, bool reusable)
    {
        if (reusable && channel.IsOpen && _idleChannels.Count < _maxIdleChannels)
            _idleChannels.Push(channel);
        else
            await CloseChannelAsync(channel);
    }

    private async Task CloseChannelAsync(IChannel channel)
    {
        try
        {
            await channel.DisposeAsync();
        }
        catch (Exception ex)
        {
            // The message has its answer already; a channel that does not close cleanly must not change it.
            _logger.Debug(ex, "A publish channel did not close cleanly");
        }
    }

    /// <summary>
    /// Serializes the job for the worker, with secret references in its job data resolved.
    /// </summary>
    /// <remarks>
    /// The job object itself is never changed: it may be the cached or tracked instance, and anything written
    /// to it could end up in Redis or the database. The resolved data exists only in the returned bytes.
    /// </remarks>
    /// <exception cref="SecretResolutionException">A referenced secret could not be resolved.</exception>
    private Task<byte[]> BuildMessageBodyAsync(ScheduledJob job, Guid occurrenceId, CancellationToken cancellationToken)
        => _bodyBuilder.BuildAsync(job, occurrenceId, cancellationToken);

    /// <summary>
    /// Converts JobType to routing key WITHOUT splitting words.
    /// Includes WorkerId prefix for worker-specific routing.
    /// Examples (with workerId "email-worker-01"):
    /// - NonParallelJob → email-worker-01.nonparallel.job
    /// - TestJob → email-worker-01.test.job
    /// - SendEmailJob → email-worker-01.sendemail.job
    /// </summary>
    private static string GetRoutingKeyFromJobType(string jobType, string workerId)
    {
        // Remove "Job" suffix if exists
        var normalized = jobType.EndsWith("Job", StringComparison.OrdinalIgnoreCase) ? jobType[..^3] : jobType;

        // Convert to lowercase WITHOUT splitting by uppercase
        // "NonParallel" → "nonparallel"
        // "SendEmail" → "sendemail"
        var routingKey = normalized.ToLowerInvariant();

        // Include WorkerId prefix for worker-specific routing
        // This ensures different workers with same job names don't receive each other's jobs
        if (!string.IsNullOrEmpty(workerId))
        {
            // "email-worker-01" + "sendemail" → "email-worker-01.sendemail.job"
            return $"{workerId.ToLowerInvariant()}.{routingKey}.job";
        }

        // Fallback without workerId (should not happen in normal flow)
        return $"{routingKey}.job";
    }

    /// <inheritdoc/>
    public async Task<int> PublishBatchAsync(Dictionary<ScheduledJob, Guid> jobsWithCorrelation, CancellationToken cancellationToken = default)
    {
        if (jobsWithCorrelation.IsNullOrEmpty())
            return 0;

        try
        {
            var publishedCount = 0;

            foreach (var (job, occurrenceId) in jobsWithCorrelation)
            {
                try
                {
                    if (await PublishJobAsync(job, occurrenceId, cancellationToken))
                        publishedCount++;
                }
                catch (SecretResolutionException ex)
                {
                    _logger.Warning("Job {JobId} was not published: {Reason}", job.Id, ex.Message);
                }
            }

            _logger.Debug("Published {PublishedCount}/{TotalCount} jobs to RabbitMQ", publishedCount, jobsWithCorrelation.Count);

            return publishedCount;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to publish job batch to RabbitMQ");
            throw;
        }
    }

    /// <inheritdoc/>
    public async Task<uint> GetQueueMessageCountAsync(string routingPattern, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var channel = await _connectionFactory.CreateChannelAsync(cancellationToken);

            // If routingPatterns provided, use them. Otherwise fall back to default "all" queue.
            string queueName;

            if (!string.IsNullOrEmpty(routingPattern))
            {
                // Worker-specific queue name generation (matches JobConsumer.cs logic)
                var queueSuffix = routingPattern.Replace("*", "wildcard").Replace("#", "all");

                queueName = $"{WorkerConstant.Queues.Jobs}.{queueSuffix}";
            }
            else
            {
                // Default queue (all workers with "#" pattern)
                queueName = $"{WorkerConstant.Queues.Jobs}.all";
            }

            try
            {
                // QueueDeclarePassive - check if queue exists and get message count
                var queueInfo = await channel.QueueDeclarePassiveAsync(queueName, cancellationToken);

                _logger.Debug("Queue {QueueName} has {MessageCount}", queueName, queueInfo.MessageCount);

                return queueInfo.MessageCount;
            }
            catch (Exception ex)
            {
                // Queue doesn't exist - this is OK if worker not running yet
                _logger.Debug(ex, "Queue {QueueName} not found, returning 0", queueName);

                return 0;
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get queue message count for job type");

            return 0; // Return 0 on error (safe default)
        }
    }
}
