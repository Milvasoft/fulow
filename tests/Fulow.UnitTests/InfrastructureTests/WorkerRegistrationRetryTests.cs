using FluentAssertions;
using Fulow.Application.Interfaces;
using Fulow.Application.Interfaces.Coordination;
using Fulow.Application.Interfaces.Messaging;
using Fulow.Application.Utils.Constants;
using Fulow.Application.Utils.Models.Options;
using Fulow.Infrastructure.BackgroundServices;
using Fulow.Infrastructure.Telemetry;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Milvasoft.Fulow.Sdk.Models;
using Milvasoft.Fulow.Sdk.Utils;
using Moq;
using System.Text.Json;

namespace Fulow.UnitTests.InfrastructureTests;

[Trait("Infrastructure Unit Tests", "Worker registrations during an outage of the coordination store.")]
public class WorkerRegistrationRetryTests
{
    private static readonly byte[] _body = JsonSerializer.SerializeToUtf8Bytes(new WorkerDiscoveryRequest { WorkerId = "w", InstanceId = "w-1" });

    [Fact]
    public async Task Registration_IsPutBack_WhenTheStoreIsUnavailable()
    {
        var delivery = await HandleAsync(stored: false);

        delivery.Verify(d => d.NackAsync(true, It.IsAny<CancellationToken>()), Times.Once);
        delivery.Verify(d => d.NackAsync(false, It.IsAny<CancellationToken>()), Times.Never);
        delivery.Verify(d => d.AckAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Registration_IsPutBack_WhenTheQueueIsUnavailableTooAtFirst()
    {
        var delivery = await HandleAsync(stored: false, failedNacks: 1);

        delivery.Verify(d => d.NackAsync(true, It.IsAny<CancellationToken>()), Times.Exactly(2));
        delivery.Verify(d => d.NackAsync(false, It.IsAny<CancellationToken>()), Times.Never);
        delivery.Verify(d => d.AckAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Registration_IsAcknowledged_WhenItIsStored()
    {
        var delivery = await HandleAsync(stored: true);

        delivery.Verify(d => d.AckAsync(It.IsAny<CancellationToken>()), Times.Once);
        delivery.Verify(d => d.NackAsync(It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static async Task<Mock<IMessageDelivery>> HandleAsync(bool stored, int failedNacks = 0)
    {
        var store = new Mock<IWorkerStore>();
        store.Setup(s => s.RegisterWorkerAsync(It.IsAny<WorkerDiscoveryRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(stored);

        var consumer = new Mock<IMessageConsumer>();
        consumer.Setup(c => c.Completion).Returns(new TaskCompletionSource().Task);

        var handler = new TaskCompletionSource<Func<IMessageDelivery, Task>>();
        var transport = new Mock<IMessageConsumerTransport>();
        transport.Setup(t => t.StartConsumerAsync(It.IsAny<ConsumerSubscription>(), It.IsAny<Func<IMessageDelivery, Task>>(), It.IsAny<CancellationToken>()))
                 .Callback((ConsumerSubscription subscription, Func<IMessageDelivery, Task> handle, CancellationToken _) =>
                 {
                     if (subscription.Queue == WorkerConstant.Queues.WorkerRegistration)
                         handler.TrySetResult(handle);
                 })
                 .ReturnsAsync(consumer.Object);

        var delivery = new Mock<IMessageDelivery>();
        delivery.Setup(d => d.Body).Returns(_body);
        delivery.Setup(d => d.NackAsync(true, It.IsAny<CancellationToken>()))
                .Returns(() => failedNacks-- > 0 ? Task.FromException(new TimeoutException()) : Task.CompletedTask);

        using var metrics = new BackgroundServiceMetrics();
        await using var services = new ServiceCollection().BuildServiceProvider();

        var service = new WorkerAutoDiscoveryService(store.Object, transport.Object, Options.Create(new WorkerAutoDiscoveryOptions { Enabled = true }),
                                                     Mock.Of<IAlertNotifier>(), NullLoggerFactory.Instance, services, metrics);

        await service.StartAsync(CancellationToken.None);

        try
        {
            await (await handler.Task.WaitAsync(TimeSpan.FromSeconds(10)))(delivery.Object);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }

        return delivery;
    }
}
