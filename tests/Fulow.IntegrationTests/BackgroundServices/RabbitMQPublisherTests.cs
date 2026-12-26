using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Fulow.Application.Interfaces.RabbitMQ;
using Fulow.IntegrationTests.TestBase;
using Milvasoft.Fulow.Sdk.Utils;
using RabbitMQ.Client;
using Xunit.Abstractions;

namespace Fulow.IntegrationTests.BackgroundServices;

/// <summary>
/// Integration tests for <see cref="IRabbitMQPublisher"/>.
/// Verifies mandatory-return detection: a job publish must report failure when no worker
/// queue is bound to its routing key (worker offline), and success when a queue is bound.
/// </summary>
[Collection(nameof(ServicesTestCollection))]
public class RabbitMQPublisherTests(ServicesWebApplicationFactory factory, ITestOutputHelper output) : BackgroundServiceTestBase(factory, output)
{
    private const string _catchAllQueueName = "test-job-dispatch-queue";

    [Fact]
    public async Task PublishJobAsync_WhenWorkerQueueBound_ShouldReturnTrue()
    {
        // Arrange — InitializeAsync declares the catch-all queue bound to "#",
        // so any routing key on the jobs exchange is routable.
        await InitializeAsync();

        var job = await SeedScheduledJobAsync($"RoutableJob_{Guid.CreateVersion7():N}", workerId: $"w-{Guid.CreateVersion7():N}");
        var publisher = _serviceProvider.GetRequiredService<IRabbitMQPublisher>();

        // Act
        var published = await publisher.PublishJobAsync(job, Guid.CreateVersion7());

        // Assert
        published.Should().BeTrue("a bound catch-all queue makes the mandatory publish routable");
    }

    [Fact]
    public async Task PublishJobAsync_WhenNoWorkerQueueBound_ShouldReturnFalse()
    {
        // Arrange
        await InitializeAsync();

        // Remove the catch-all queue so nothing is bound to the job's unique routing key,
        // simulating an offline worker. The exchange itself is kept declared.
        await RemoveCatchAllQueueAndEnsureExchangeAsync();

        var job = await SeedScheduledJobAsync($"UnroutableJob_{Guid.CreateVersion7():N}", workerId: $"offline-{Guid.CreateVersion7():N}");
        var publisher = _serviceProvider.GetRequiredService<IRabbitMQPublisher>();

        // Act
        var published = await publisher.PublishJobAsync(job, Guid.CreateVersion7());

        // Assert
        published.Should().BeFalse("an unroutable mandatory publish (no bound worker queue) must be reported as failed");
    }

    [Fact]
    public async Task PublishJobAsync_ShouldAnswerForEachMessage_WhenChannelsAreReused()
    {
        // Arrange: only one of the two jobs has a queue.
        await InitializeAsync();
        await RemoveCatchAllQueueAndEnsureExchangeAsync();

        var routable = await SeedScheduledJobAsync($"Bound_{Guid.CreateVersion7():N}", workerId: $"w-{Guid.CreateVersion7():N}");
        var unroutable = await SeedScheduledJobAsync($"Unbound_{Guid.CreateVersion7():N}", workerId: $"w-{Guid.CreateVersion7():N}");
        var publisher = _serviceProvider.GetRequiredService<IRabbitMQPublisher>();

        var rabbitFactory = new ConnectionFactory { HostName = _factory.GetRabbitMqHost(), Port = _factory.GetRabbitMqPort(), UserName = "guest", Password = "guest" };

        await using var connection = await rabbitFactory.CreateConnectionAsync();
        await using var channel = await connection.CreateChannelAsync();

        var queue = (await channel.QueueDeclareAsync()).QueueName;
        await channel.QueueBindAsync(queue, WorkerConstant.ExchangeName, routable.RoutingPattern);

        // Act: far more messages than channels, mixed.
        var answers = await Task.WhenAll(Enumerable.Range(0, 400).Select(async i =>
        {
            var job = i % 2 == 0 ? routable : unroutable;

            return (Expected: i % 2 == 0, Actual: await publisher.PublishJobAsync(job, Guid.CreateVersion7()));
        }));

        // Assert: a returned message must never be taken for the answer of another one.
        answers.Should().OnlyContain(a => a.Actual == a.Expected);
        (await channel.MessageCountAsync(queue)).Should().Be(200);
    }

    private async Task RemoveCatchAllQueueAndEnsureExchangeAsync()
    {
        var rabbitFactory = new ConnectionFactory
        {
            HostName = _factory.GetRabbitMqHost(),
            Port = _factory.GetRabbitMqPort(),
            UserName = "guest",
            Password = "guest"
        };

        await using var connection = await rabbitFactory.CreateConnectionAsync();
        await using var channel = await connection.CreateChannelAsync();

        // Keep the exchange so the publish targets a real (but unbound) exchange.
        await channel.ExchangeDeclareAsync(
            exchange: WorkerConstant.ExchangeName,
            type: ExchangeType.Topic,
            durable: true,
            autoDelete: false);

        await channel.QueueDeleteAsync(_catchAllQueueName);
    }
}
