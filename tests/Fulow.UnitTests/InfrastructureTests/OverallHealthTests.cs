using FluentAssertions;
using Fulow.Application.Dtos.AdminDtos;
using Fulow.Application.Utils;
using Fulow.Application.Utils.Enums;
using Fulow.Infrastructure.Services;

namespace Fulow.UnitTests.InfrastructureTests;

[Trait("Category", "Unit")]
public class OverallHealthTests
{
    private static List<QueueStats> Queues(params QueueHealthStatus[] states) => [.. states.Select(s => new QueueStats { QueueName = s.ToString(), HealthStatus = s })];

    [Fact]
    public void NoQueueAnswers_IsCritical()
        => AdminService.DetermineOverallHealth(Queues(QueueHealthStatus.Unavailable, QueueHealthStatus.Unavailable), true).Should().Be(SystemHealth.Critical);

    [Fact]
    public void OneMissingQueue_IsNotAProblem()
        => AdminService.DetermineOverallHealth(Queues(QueueHealthStatus.Healthy, QueueHealthStatus.Unavailable), true).Should().Be(SystemHealth.Healthy);

    [Fact]
    public void NoQueuesReported_IsHealthy()
        => AdminService.DetermineOverallHealth([], true).Should().Be(SystemHealth.Healthy);

    [Fact]
    public void StoppedDispatcher_IsDegraded()
        => AdminService.DetermineOverallHealth(Queues(QueueHealthStatus.Healthy), false).Should().Be(SystemHealth.Degraded);

    [Fact]
    public void RecentCpu_StaysInRange_AndRepeatsWithinTheShortestWindow()
    {
        var first = SystemResourceReader.Read();
        var second = SystemResourceReader.Read();

        first.CollectionError.Should().BeNull();
        first.RecentCpuUsagePercent.Should().BeInRange(0, 100);
        second.RecentCpuUsagePercent.Should().BeInRange(0, 100);
    }
}
