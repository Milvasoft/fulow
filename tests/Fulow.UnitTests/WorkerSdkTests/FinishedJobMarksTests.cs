using FluentAssertions;
using Milvasoft.Core.Abstractions;
using Milvasoft.Fulow.Sdk.Worker.Core;
using Milvasoft.Fulow.Sdk.Worker.Options;
using Milvasoft.Fulow.Sdk.Worker.Persistence;
using Moq;
using StackExchange.Redis;

namespace Fulow.UnitTests.WorkerSdkTests;

/// <summary>
/// The marks are best effort: whatever Redis does, a job must not fail or be skipped because of it.
/// </summary>
[Trait("SDK Unit Tests", "FinishedJobMarks unit tests.")]
public class FinishedJobMarksTests
{
    private readonly Mock<IConnectionMultiplexer> _redis = new();
    private readonly Mock<IDatabase> _database = new();
    private readonly Guid _occurrenceId = Guid.CreateVersion7();

    public FinishedJobMarksTests()
    {
        _redis.SetupGet(r => r.IsConnected).Returns(true);
        _redis.Setup(r => r.GetDatabase(It.IsAny<int>(), It.IsAny<object>())).Returns(_database.Object);
    }

    private FinishedJobMarks Marks(IConnectionMultiplexer redis) => new(redis, new WorkerOptions(), new Mock<IMilvaLogger>().Object);

    [Fact]
    public async Task IsMarkedAsync_ShouldLookForTheCurrentAttempt()
    {
        OccurrenceAttempt.Current = 2;
        _database.Setup(d => d.KeyExistsAsync($"Fulow:JobScheduler:finished:{_occurrenceId:N}:2", It.IsAny<CommandFlags>())).ReturnsAsync(true);

        (await Marks(_redis.Object).IsMarkedAsync(_occurrenceId, CancellationToken.None)).Should().BeTrue();

        OccurrenceAttempt.Current = 3;

        (await Marks(_redis.Object).IsMarkedAsync(_occurrenceId, CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task ShouldDoNothing_WithoutAConnection()
    {
        _redis.SetupGet(r => r.IsConnected).Returns(false);

        foreach (var redis in new[] { null, _redis.Object })
        {
            Marks(redis).Mark(_occurrenceId);
            (await Marks(redis).IsMarkedAsync(_occurrenceId, CancellationToken.None)).Should().BeFalse();
        }

        _database.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ShouldIgnoreAMessageWithoutOccurrence()
    {
        Marks(_redis.Object).Mark(Guid.Empty);
        (await Marks(_redis.Object).IsMarkedAsync(Guid.Empty, CancellationToken.None)).Should().BeFalse();

        _database.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task IsMarkedAsync_ShouldReturnFalse_WhenRedisFails()
    {
        _database.Setup(d => d.KeyExistsAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>())).ThrowsAsync(new RedisConnectionException(ConnectionFailureType.SocketFailure, "gone"));

        (await Marks(_redis.Object).IsMarkedAsync(_occurrenceId, CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task IsMarkedAsync_ShouldNotWaitForARedisThatHangs()
    {
        _database.Setup(d => d.KeyExistsAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>())).Returns(new TaskCompletionSource<bool>().Task);

        (await Marks(_redis.Object).IsMarkedAsync(_occurrenceId, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10))).Should().BeFalse();
    }

    [Fact]
    public void Mark_ShouldNotThrow_WhenRedisFails()
    {
        _redis.Setup(r => r.GetDatabase(It.IsAny<int>(), It.IsAny<object>())).Throws(new ObjectDisposedException("redis"));

        FluentActions.Invoking(() => Marks(_redis.Object).Mark(_occurrenceId)).Should().NotThrow();
    }
}
