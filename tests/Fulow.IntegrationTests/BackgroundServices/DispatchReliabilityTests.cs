using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Reflection;
using Fulow.Application.Interfaces;
using Fulow.Application.Interfaces.RabbitMQ;
using Fulow.Application.Interfaces.Coordination;
using Fulow.Application.Utils.Models.Options;
using Fulow.Infrastructure.BackgroundServices;
using Fulow.Infrastructure.Persistence;
using Fulow.Infrastructure.Services;
using Fulow.Infrastructure.Services.Redis;
using Fulow.Infrastructure.Telemetry;
using Fulow.IntegrationTests.TestBase;
using Milvasoft.Fulow.Sdk.Domain;
using Milvasoft.Fulow.Sdk.Domain.Enums;
using Xunit.Abstractions;

namespace Fulow.IntegrationTests.BackgroundServices;

/// <summary>
/// Integration tests for claim, retry and concurrency guarantees between scheduler components.
/// </summary>
[Collection(nameof(ServicesTestCollection))]
public class DispatchReliabilityTests(ServicesWebApplicationFactory factory, ITestOutputHelper output) : BackgroundServiceTestBase(factory, output)
{
    private sealed class FakePublisher(bool publishResult) : IRabbitMQPublisher
    {
        public System.Collections.Concurrent.ConcurrentBag<(Guid JobId, Guid OccurrenceId)> Published { get; } = [];

        public System.Collections.Concurrent.ConcurrentDictionary<Guid, bool?> Resent { get; } = [];

        public Task<bool> PublishJobAsync(ScheduledJob job, Guid occurrenceId, CancellationToken cancellationToken = default)
        {
            Published.Add((job.Id, occurrenceId));
            Resent[occurrenceId] = job.Resent;

            return Task.FromResult(publishResult);
        }

        public Task<int> PublishBatchAsync(Dictionary<ScheduledJob, Guid> jobsWithCorrelation, CancellationToken cancellationToken = default) => Task.FromResult(0);

        public Task<uint> GetQueueMessageCountAsync(string routingPattern, CancellationToken cancellationToken = default) => Task.FromResult(0u);
    }

    /// <summary>
    /// Publishes like a broker that answers while the dispatcher is being stopped.
    /// </summary>
    private sealed class StoppingPublisher(bool publishAfterStop, int parallelPublishes) : IRabbitMQPublisher
    {
        private int _started;

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public System.Collections.Concurrent.ConcurrentBag<Guid> Published { get; } = [];

        public async Task<bool> PublishJobAsync(ScheduledJob job, Guid occurrenceId, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _started) == parallelPublishes)
                Started.TrySetResult();

            // The stop arrives while the message is on its way.
            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var registration = cancellationToken.Register(() => stopped.TrySetResult());
            await stopped.Task.WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None);

            if (!publishAfterStop)
                cancellationToken.ThrowIfCancellationRequested();

            Published.Add(job.Id);

            return true;
        }

        public Task<int> PublishBatchAsync(Dictionary<ScheduledJob, Guid> jobsWithCorrelation, CancellationToken cancellationToken = default) => Task.FromResult(0);

        public Task<uint> GetQueueMessageCountAsync(string routingPattern, CancellationToken cancellationToken = default) => Task.FromResult(0u);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Shutdown_DuringPublish_ShouldRecordWhatWasPublished_AndKeepTheRestForRetry(bool publishAfterStop)
    {
        // Arrange: more one-time jobs than publishes run in parallel, so some have not started when the stop arrives.
        await InitializeAsync();

        var scheduler = _serviceProvider.GetRequiredService<ISchedulerStore>();
        var jobs = new List<ScheduledJob>();

        for (var i = 0; i < 20; i++)
        {
            var job = await SeedScheduledJobAsync($"StopJob{i}_{Guid.CreateVersion7():N}", executeAt: DateTime.UtcNow.AddMinutes(-1));

            await scheduler.CacheJobDetailsAsync(job, TimeSpan.FromHours(1));
            jobs.Add(job);
        }

        foreach (var job in jobs)
            await scheduler.AddToScheduledSetAsync(job.Id, job.ExecuteAt);

        var publisher = new StoppingPublisher(publishAfterStop, parallelPublishes: 16);
        var dispatcher = CreateDispatcher(publisher);

        // Act
        await dispatcher.StartAsync(CancellationToken.None);
        await publisher.Started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await dispatcher.StopAsync(CancellationToken.None);

        // Assert
        var ids = jobs.Select(j => j.Id).ToList();
        var occurrences = await GetDbContext().JobOccurrences.AsNoTracking().Where(o => ids.Contains(o.JobId)).ToListAsync();
        var stamped = await GetDbContext().ScheduledJobs.AsNoTracking().Where(j => ids.Contains(j.Id) && j.CompletedAt != null).Select(j => j.Id).ToListAsync();

        publisher.Published.Should().HaveCount(publishAfterStop ? 16 : 0, "sixteen publishes run in parallel");
        stamped.Should().BeEquivalentTo(ids, "startup recovery must schedule none of them again: the stored occurrence is what is sent after the restart");

        foreach (var occurrence in occurrences)
        {
            occurrence.Status.Should().Be(JobOccurrenceStatus.Queued);

            if (publisher.Published.Contains(occurrence.JobId))
                occurrence.NextDispatchRetryAt.Should().BeNull();
            else
                occurrence.NextDispatchRetryAt.Should().NotBeNull("the next dispatcher sends it");
        }

        occurrences.Should().HaveCount(jobs.Count);
    }

    /// <summary>
    /// Sends some jobs and then never answers, like a dispatcher that is killed in the middle of its batch.
    /// </summary>
    private sealed class HangingPublisher(int answers) : IRabbitMQPublisher
    {
        private readonly TaskCompletionSource<bool> _never = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _started;

        public TaskCompletionSource Hanging { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => _never.TrySetResult(true);

        public Task<bool> PublishJobAsync(ScheduledJob job, Guid occurrenceId, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _started) <= answers)
                return Task.FromResult(true);

            Hanging.TrySetResult();

            return _never.Task;
        }

        public Task<int> PublishBatchAsync(Dictionary<ScheduledJob, Guid> jobsWithCorrelation, CancellationToken cancellationToken = default) => Task.FromResult(0);

        public Task<uint> GetQueueMessageCountAsync(string routingPattern, CancellationToken cancellationToken = default) => Task.FromResult(0u);
    }

    [Fact]
    public async Task MiddleOfABatch_ShouldAlreadyHoldEverythingARestartNeeds()
    {
        // Arrange: two send groups of 20 are answered, the third hangs.
        await InitializeAsync();

        var scheduler = _serviceProvider.GetRequiredService<ISchedulerStore>();
        var ids = new List<Guid>();

        for (var i = 0; i < 60; i++)
        {
            var job = await SeedScheduledJobAsync($"BatchJob{i}_{Guid.CreateVersion7():N}", executeAt: DateTime.UtcNow.AddMinutes(-1));

            await scheduler.CacheJobDetailsAsync(job, TimeSpan.FromHours(1));
            ids.Add(job.Id);
        }

        foreach (var id in ids)
            await scheduler.AddToScheduledSetAsync(id, DateTime.UtcNow.AddMinutes(-1));

        var publisher = new HangingPublisher(answers: 40);
        var dispatcher = CreateDispatcher(publisher);

        // Act
        await dispatcher.StartAsync(CancellationToken.None);

        try
        {
            await publisher.Hanging.Task.WaitAsync(TimeSpan.FromSeconds(30));

            // Assert: what a kill at this moment would leave behind.
            var stamped = await GetDbContext().ScheduledJobs.AsNoTracking().CountAsync(j => ids.Contains(j.Id) && j.CompletedAt != null);
            var occurrences = await GetDbContext().JobOccurrences.AsNoTracking().Where(o => ids.Contains(o.JobId)).ToListAsync();

            stamped.Should().Be(60, "a job whose occurrence is stored must not be scheduled again by startup recovery");
            occurrences.Should().HaveCount(60);
            occurrences.Count(o => o.NextDispatchRetryAt == null).Should().Be(40, "what was sent is recorded group by group");
            occurrences.Where(o => o.NextDispatchRetryAt != null).Should().OnlyContain(o => o.NextDispatchRetryAt > DateTime.UtcNow, "another instance sends the rest once this one stops renewing it");
        }
        finally
        {
            publisher.Release();
            await dispatcher.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task WhatADeadDispatcherLeft_ShouldBeSentOnce_AsTheStoredOccurrence()
    {
        // Arrange: killed after the occurrence was stored, before the job left the schedule.
        await InitializeAsync();

        var scheduler = _serviceProvider.GetRequiredService<ISchedulerStore>();
        var job = await SeedScheduledJobAsync($"Orphan_{Guid.CreateVersion7():N}", executeAt: DateTime.UtcNow.AddMinutes(-1));
        var occurrence = await SeedJobOccurrenceAsync(job.Id, status: JobOccurrenceStatus.Queued);

        await GetDbContext().ScheduledJobs.Where(j => j.Id == job.Id).ExecuteUpdateAsync(s => s.SetProperty(j => j.CompletedAt, DateTime.UtcNow));
        await GetDbContext().JobOccurrences.Where(o => o.Id == occurrence.Id).ExecuteUpdateAsync(s => s.SetProperty(o => o.NextDispatchRetryAt, DateTime.UtcNow.AddSeconds(-1)));
        await scheduler.CacheJobDetailsAsync(job, TimeSpan.FromHours(1));
        await scheduler.AddToScheduledSetAsync(job.Id, job.ExecuteAt);

        var publisher = new FakePublisher(publishResult: true);
        var dispatcher = CreateDispatcher(publisher);

        // Act
        await dispatcher.StartAsync(CancellationToken.None);
        await WaitForConditionAsync(async () => (await GetOccurrenceAsync(occurrence.Id)).NextDispatchRetryAt == null && await scheduler.GetScheduledTimeAsync(job.Id) == null,
                                    TimeSpan.FromSeconds(15), TimeSpan.FromMilliseconds(200), CancellationToken.None);
        await Task.Delay(TimeSpan.FromSeconds(3));
        await dispatcher.StopAsync(CancellationToken.None);

        // Assert
        publisher.Published.Where(p => p.JobId == job.Id).Should().ContainSingle().Which.OccurrenceId.Should().Be(occurrence.Id);
        (await GetDbContext().JobOccurrences.AsNoTracking().CountAsync(o => o.JobId == job.Id)).Should().Be(1);
        (await scheduler.GetScheduledTimeAsync(job.Id)).Should().BeNull();
    }

    /// <summary>
    /// Every publish takes a while, so that a poll does not fit into the polling interval.
    /// </summary>
    private sealed class SlowPublisher(TimeSpan delay) : IRabbitMQPublisher
    {
        private int _published;

        public int Published => _published;

        public async Task<bool> PublishJobAsync(ScheduledJob job, Guid occurrenceId, CancellationToken cancellationToken = default)
        {
            await Task.Delay(delay, CancellationToken.None);
            Interlocked.Increment(ref _published);

            return true;
        }

        public Task<int> PublishBatchAsync(Dictionary<ScheduledJob, Guid> jobsWithCorrelation, CancellationToken cancellationToken = default) => Task.FromResult(0);

        public Task<uint> GetQueueMessageCountAsync(string routingPattern, CancellationToken cancellationToken = default) => Task.FromResult(0u);
    }

    [Fact]
    public async Task EverySecondJob_ShouldRunForEverySecond_WhenPollsTakeAWhile()
    {
        // Arrange: a publish of 400 ms made polls 1.4 seconds apart, so 3 of 10 seconds had no run.
        await InitializeAsync();

        var scheduler = _serviceProvider.GetRequiredService<ISchedulerStore>();
        var first = DateTime.UtcNow.AddSeconds(3);
        first = new DateTime(first.Ticks - (first.Ticks % TimeSpan.TicksPerSecond), DateTimeKind.Utc);

        var job = await SeedScheduledJobAsync($"EverySecond_{Guid.CreateVersion7():N}", cronExpression: "* * * * * *", executeAt: first);

        await scheduler.CacheJobDetailsAsync(job, TimeSpan.FromHours(1));
        await scheduler.AddToScheduledSetAsync(job.Id, first);

        var publisher = new SlowPublisher(TimeSpan.FromMilliseconds(400));
        var dispatcher = CreateDispatcher(publisher);

        // Act
        await dispatcher.StartAsync(CancellationToken.None);
        await Task.Delay(first.AddSeconds(15) - DateTime.UtcNow);
        await dispatcher.StopAsync(CancellationToken.None);

        // Assert: one run per second of the schedule, none twice.
        var next = await scheduler.GetScheduledTimeAsync(job.Id);

        next.Should().NotBeNull();
        publisher.Published.Should().Be((int)Math.Round((next.Value - first).TotalSeconds), "every second up to the next run must have had its run");
        publisher.Published.Should().BeGreaterThanOrEqualTo(12);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OccurrenceThatCanNeverBeSent_ShouldOnlyTakeBackItsOwnStamp(bool hadItsRunBefore)
    {
        // Arrange: the last allowed attempt fails as well.
        await InitializeAsync();

        var job = await SeedScheduledJobAsync($"GivenUp_{Guid.CreateVersion7():N}", executeAt: DateTime.UtcNow.AddMinutes(-5));
        var occurrence = await SeedJobOccurrenceAsync(job.Id, status: JobOccurrenceStatus.Queued);

        // Finished long before this occurrence, or stamped together with it.
        var stamp = hadItsRunBefore ? DateTime.UtcNow.AddDays(-1) : DateTime.UtcNow.AddSeconds(1);

        await GetDbContext().ScheduledJobs.Where(j => j.Id == job.Id).ExecuteUpdateAsync(s => s.SetProperty(j => j.CompletedAt, stamp));
        await GetDbContext().JobOccurrences.Where(o => o.Id == occurrence.Id)
                            .ExecuteUpdateAsync(s => s.SetProperty(o => o.NextDispatchRetryAt, DateTime.UtcNow.AddSeconds(-1)).SetProperty(o => o.DispatchRetryCount, 4));

        var dispatcher = CreateDispatcher(new FakePublisher(publishResult: false));

        // Act
        await dispatcher.StartAsync(CancellationToken.None);
        await WaitForConditionAsync(async () => (await GetOccurrenceAsync(occurrence.Id)).Status == JobOccurrenceStatus.Failed,
                                    TimeSpan.FromSeconds(15), TimeSpan.FromMilliseconds(200), CancellationToken.None);
        await dispatcher.StopAsync(CancellationToken.None);

        // Assert
        (await GetOccurrenceAsync(occurrence.Id)).Status.Should().Be(JobOccurrenceStatus.Failed);

        var completedAt = await GetDbContext().ScheduledJobs.AsNoTracking().Where(j => j.Id == job.Id).Select(j => j.CompletedAt).FirstAsync();

        if (hadItsRunBefore)
            completedAt.Should().NotBeNull("the job has had its run; an extra one that failed must not schedule it again");
        else
            completedAt.Should().BeNull("the job has not run");
    }

    [Fact]
    public async Task LongBatch_ShouldKeepItsLocksAndItsUnsentOccurrences()
    {
        // Arrange: a lock TTL of 3 seconds and a publish that takes 8.
        await InitializeAsync();

        var scheduler = _serviceProvider.GetRequiredService<ISchedulerStore>();
        var job = await SeedScheduledJobAsync($"LongBatch_{Guid.CreateVersion7():N}", executeAt: DateTime.UtcNow.AddMinutes(-1));

        await scheduler.CacheJobDetailsAsync(job, TimeSpan.FromHours(1));
        await scheduler.AddToScheduledSetAsync(job.Id, job.ExecuteAt);

        var hanging = new HangingPublisher(answers: 0);
        var other = new FakePublisher(publishResult: true);
        var slow = CreateDispatcher(hanging, lockTtlSeconds: 3);
        var second = CreateDispatcher(other, lockTtlSeconds: 3);

        // Act
        await slow.StartAsync(CancellationToken.None);
        await hanging.Hanging.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await second.StartAsync(CancellationToken.None);
        await Task.Delay(TimeSpan.FromSeconds(8));

        var locked = await _serviceProvider.GetRequiredService<ILockService>().IsLockedAsync(job.Id);

        hanging.Release();
        await slow.StopAsync(CancellationToken.None);
        await second.StopAsync(CancellationToken.None);

        // Assert
        locked.Should().BeTrue();
        other.Published.Should().NotContain(p => p.JobId == job.Id, "the first dispatcher is alive and still sending it");
    }

    [Fact]
    public async Task Stop_BetweenPolls_ShouldEndTheLoopWithoutAnException()
    {
        // Arrange
        await InitializeAsync();

        var dispatcher = CreateDispatcher();

        await dispatcher.StartAsync(CancellationToken.None);
        await Task.Delay(1500);

        // Act
        await dispatcher.StopAsync(CancellationToken.None);

        // Assert: an exception here would stop the host when only this service is stopped.
        dispatcher.ExecuteTask.Status.Should().Be(TaskStatus.RanToCompletion);
    }

    [Fact]
    public async Task Shutdown_DuringARetryPublish_ShouldRecordIt()
    {
        // Arrange
        await InitializeAsync();

        var job = await SeedScheduledJobAsync($"StopRetry_{Guid.CreateVersion7():N}");
        var occurrence = await SeedJobOccurrenceAsync(job.Id, status: JobOccurrenceStatus.Queued);

        await GetDbContext().JobOccurrences.Where(o => o.Id == occurrence.Id)
                            .ExecuteUpdateAsync(s => s.SetProperty(o => o.NextDispatchRetryAt, DateTime.UtcNow.AddSeconds(-1))
                                                      .SetProperty(o => o.DispatchRetryCount, 1));

        var publisher = new StoppingPublisher(publishAfterStop: true, parallelPublishes: 1);
        var dispatcher = CreateDispatcher(publisher);

        // Act
        await dispatcher.StartAsync(CancellationToken.None);
        await publisher.Started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await dispatcher.StopAsync(CancellationToken.None);

        // Assert
        (await GetOccurrenceAsync(occurrence.Id)).NextDispatchRetryAt.Should().BeNull("it would be published again");
        (await GetDbContext().ScheduledJobs.AsNoTracking().FirstAsync(j => j.Id == job.Id)).CompletedAt.Should().NotBeNull();
    }

    private JobDispatcherService CreateDispatcher(IRabbitMQPublisher publisher = null, ISchedulerStore scheduler = null, int lockTtlSeconds = 30) => new(
        _serviceProvider,
        scheduler ?? _serviceProvider.GetRequiredService<ISchedulerStore>(),
        _serviceProvider.GetRequiredService<ILockService>(),
        _serviceProvider.GetRequiredService<IWorkerStore>(),
        _serviceProvider.GetRequiredService<IStatsStore>(),
        publisher ?? _serviceProvider.GetRequiredService<IRabbitMQPublisher>(),
        _serviceProvider.GetRequiredService<IAlertNotifier>(),
        Options.Create(new JobDispatcherOptions
        {
            Enabled = true,
            PollingIntervalSeconds = 1,
            BatchSize = 100,
            LockTtlSeconds = lockTtlSeconds,
            EnableStartupRecovery = false
        }),
        _serviceProvider.GetRequiredService<IDispatcherControlService>(),
        _serviceProvider.GetRequiredService<ILoggerFactory>(),
        _serviceProvider.GetRequiredService<BackgroundServiceMetrics>());

    [Fact]
    public async Task TwoDispatchers_ShouldCreateOneOccurrence_ForOneDueSlot()
    {
        // Arrange
        await InitializeAsync();

        // Fires once a year, so a second occurrence can only come from a double dispatch.
        var job = await SeedScheduledJobAsync($"RaceJob_{Guid.CreateVersion7():N}", cronExpression: OnceAYear(), executeAt: DateTime.UtcNow.AddMinutes(-1));

        var scheduler = _serviceProvider.GetRequiredService<ISchedulerStore>();

        await scheduler.AddToScheduledSetAsync(job.Id, job.ExecuteAt);
        await scheduler.CacheJobDetailsAsync(job, TimeSpan.FromHours(1));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        var first = CreateDispatcher();
        var second = CreateDispatcher();

        // Act
        await Task.WhenAll(first.StartAsync(cts.Token), second.StartAsync(cts.Token));

        await WaitForConditionAsync(async () => await GetDbContext().JobOccurrences.AsNoTracking().AnyAsync(o => o.JobId == job.Id, cts.Token),
                                    TimeSpan.FromSeconds(15),
                                    TimeSpan.FromMilliseconds(200),
                                    cts.Token);

        // Further polls of both instances must not add anything.
        await Task.Delay(TimeSpan.FromSeconds(3), cts.Token);

        await Task.WhenAll(first.StopAsync(cts.Token), second.StopAsync(cts.Token));

        // Assert
        var count = await GetDbContext().JobOccurrences.AsNoTracking().CountAsync(o => o.JobId == job.Id, cts.Token);

        count.Should().Be(1);
    }

    /// <summary>
    /// A scheduler store that, once, holds back the due list of its dispatcher until another dispatcher has sent the slot
    /// in that list and moved the job on. The held-back dispatcher then reads the job's next slot as its score.
    /// </summary>
    public class DueListHeldBackScheduler : DispatchProxy
    {
        public ISchedulerStore Inner { get; set; }
        public Func<List<Guid>, Task> BeforeDueListReturns { get; set; }

        protected override object Invoke(MethodInfo targetMethod, object[] args)
        {
            object result;

            try
            {
                result = targetMethod.Invoke(Inner, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                throw ex.InnerException;
            }

            return targetMethod.Name == nameof(ISchedulerStore.GetDueJobsAsync) ? HoldBackAsync((Task<List<Guid>>)result) : result;
        }

        private async Task<List<Guid>> HoldBackAsync(Task<List<Guid>> dueList)
        {
            var ids = await dueList;
            var gate = BeforeDueListReturns;

            if (gate is not null && ids.Count > 0)
            {
                BeforeDueListReturns = null;
                await gate(ids);
            }

            return ids;
        }
    }

    /// <summary>A yearly cron about six months away. A fixed date such as 1 January is less than a day away on 31 December.</summary>
    private static string OnceAYear() => $"0 0 0 1 {DateTime.UtcNow.AddMonths(6).Month} *";

    [Fact]
    public async Task SecondDispatcher_ShouldNotFireTheNextSlot_WhenTheFirstAdvancedTheJobBetweenItsReads()
    {
        // Arrange
        await InitializeAsync();

        // Due now, next run months away: a second occurrence can only be the next slot fired early.
        var job = await SeedScheduledJobAsync($"NextSlotRaceJob_{Guid.CreateVersion7():N}", cronExpression: OnceAYear(), executeAt: DateTime.UtcNow.AddMinutes(-1));

        var scheduler = _serviceProvider.GetRequiredService<ISchedulerStore>();
        var locks = _serviceProvider.GetRequiredService<ILockService>();

        await scheduler.AddToScheduledSetAsync(job.Id, job.ExecuteAt);
        await scheduler.CacheJobDetailsAsync(job, TimeSpan.FromHours(1));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        var first = CreateDispatcher();

        var heldBack = DispatchProxy.Create<ISchedulerStore, DueListHeldBackScheduler>();
        var proxy = (DueListHeldBackScheduler)(object)heldBack;

        proxy.Inner = scheduler;
        proxy.BeforeDueListReturns = async ids =>
        {
            if (!ids.Contains(job.Id))
                return;

            // The first dispatcher sends the slot this list was read for, moves the job on and lets go of its lock.
            await first.StartAsync(cts.Token);

            await WaitForConditionAsync(async () => await scheduler.GetScheduledTimeAsync(job.Id, cts.Token) > DateTime.UtcNow && !await locks.IsLockedAsync(job.Id, cts.Token),
                                        TimeSpan.FromSeconds(15),
                                        TimeSpan.FromMilliseconds(50),
                                        cts.Token);

            await first.StopAsync(cts.Token);
        };

        var second = CreateDispatcher(scheduler: heldBack);

        // Act
        await second.StartAsync(cts.Token);

        await WaitForConditionAsync(() => Task.FromResult(proxy.BeforeDueListReturns is null), TimeSpan.FromSeconds(15), TimeSpan.FromMilliseconds(100), cts.Token);

        // Further polls must not add anything either.
        await Task.Delay(TimeSpan.FromSeconds(3), cts.Token);

        await second.StopAsync(cts.Token);

        // Assert
        var occurrences = await GetDbContext().JobOccurrences.AsNoTracking().Where(o => o.JobId == job.Id).ToListAsync(cts.Token);

        occurrences.Should().ContainSingle("the second dispatcher read the job's next slot, which is months away");
        (await scheduler.GetScheduledTimeAsync(job.Id, cts.Token)).Should().BeAfter(DateTime.UtcNow.AddDays(1), "the job stays on its next slot");
    }

    [Fact]
    public async Task PublishFailure_ShouldStayQueuedForRetry_WithoutCreatingMoreOccurrences()
    {
        // Arrange
        await InitializeAsync();

        var job = await SeedScheduledJobAsync($"UnroutableJob_{Guid.CreateVersion7():N}", cronExpression: OnceAYear(), executeAt: DateTime.UtcNow.AddMinutes(-1));

        var failingPublisher = new FakePublisher(publishResult: false);

        var scheduler = _serviceProvider.GetRequiredService<ISchedulerStore>();

        await scheduler.AddToScheduledSetAsync(job.Id, job.ExecuteAt);
        await scheduler.CacheJobDetailsAsync(job, TimeSpan.FromHours(1));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        var dispatcher = CreateDispatcher(failingPublisher);

        // Act
        await dispatcher.StartAsync(cts.Token);

        await WaitForConditionAsync(async () => await GetDbContext().JobOccurrences.AsNoTracking().AnyAsync(o => o.JobId == job.Id && o.NextDispatchRetryAt != null, cts.Token),
                                    TimeSpan.FromSeconds(15),
                                    TimeSpan.FromMilliseconds(200),
                                    cts.Token);

        await Task.Delay(TimeSpan.FromSeconds(3), cts.Token);

        await dispatcher.StopAsync(cts.Token);

        // Assert
        var occurrences = await GetDbContext().JobOccurrences.AsNoTracking().Where(o => o.JobId == job.Id).ToListAsync(cts.Token);

        occurrences.Should().ContainSingle("the schedule moves on, and the retry re-sends the same occurrence");
        occurrences[0].Status.Should().Be(JobOccurrenceStatus.Queued);
        occurrences[0].DispatchRetryCount.Should().Be(1);
        occurrences[0].NextDispatchRetryAt.Should().NotBeNull();

        var score = await scheduler.GetScheduledTimeAsync(job.Id, cts.Token);

        score.Should().BeAfter(DateTime.UtcNow);
    }

    [Fact]
    public async Task DueRetry_ShouldRepublishAndClearRetryState_EvenWithoutDueJobs()
    {
        // Arrange
        await InitializeAsync();

        var job = await SeedScheduledJobAsync($"RetryJob_{Guid.CreateVersion7():N}");
        var occurrence = await SeedJobOccurrenceAsync(job.Id, status: JobOccurrenceStatus.Queued);

        var dbContext = GetDbContext();

        await dbContext.JobOccurrences.Where(o => o.Id == occurrence.Id)
                       .ExecuteUpdateAsync(s => s.SetProperty(o => o.NextDispatchRetryAt, DateTime.UtcNow.AddSeconds(-1))
                                                 .SetProperty(o => o.DispatchRetryCount, 1)
                                                 .SetProperty(o => o.Exception, "Failed to publish to RabbitMQ"));

        var publisher = new FakePublisher(publishResult: true);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        var dispatcher = CreateDispatcher(publisher);

        // Act
        await dispatcher.StartAsync(cts.Token);

        var cleared = await WaitForConditionAsync(async () => (await GetDbContext().JobOccurrences.AsNoTracking().FirstAsync(o => o.Id == occurrence.Id, cts.Token)).NextDispatchRetryAt == null,
                                                  TimeSpan.FromSeconds(15),
                                                  TimeSpan.FromMilliseconds(200),
                                                  cts.Token);

        await dispatcher.StopAsync(cts.Token);

        // Assert
        cleared.Should().BeTrue();
        publisher.Resent[occurrence.Id].Should().BeTrue("the worker has to check whether the first message was run");

        var stored = await GetOccurrenceAsync(occurrence.Id);

        stored.Status.Should().Be(JobOccurrenceStatus.Queued);
        stored.Exception.Should().BeNull();

        var storedJob = await GetDbContext().ScheduledJobs.AsNoTracking().FirstAsync(j => j.Id == job.Id, cts.Token);

        storedJob.CompletedAt.Should().NotBeNull("a one-time job that was finally published must not be scheduled again after a restart");
    }

    [Fact]
    public async Task BulkUpdateGuarded_ShouldNotOverwriteRow_WhenGuardRejectsLockedState()
    {
        // Arrange
        await InitializeAsync();

        var job = await SeedScheduledJobAsync($"GuardJob_{Guid.CreateVersion7():N}");
        var completed = await SeedJobOccurrenceAsync(job.Id, status: JobOccurrenceStatus.Completed);
        var running = await SeedJobOccurrenceAsync(job.Id, status: JobOccurrenceStatus.Queued);

        var staleUpdates = new List<JobOccurrence>
        {
            new() { Id = completed.Id, JobId = job.Id, CorrelationId = completed.CorrelationId, Status = JobOccurrenceStatus.Running },
            new() { Id = running.Id, JobId = job.Id, CorrelationId = running.CorrelationId, Status = JobOccurrenceStatus.Running }
        };

        // Act
        var rejected = await GetDbContext().BulkUpdateGuardedAsync(staleUpdates,
                                                                   (_, row) => row.Status != JobOccurrenceStatus.Completed,
                                                                   bc => bc.PropertiesToIncludeOnUpdate = [nameof(JobOccurrence.Status)],
                                                                   CancellationToken.None);

        // Assert
        rejected.Should().ContainSingle().Which.Id.Should().Be(completed.Id);

        (await GetOccurrenceAsync(completed.Id)).Status.Should().Be(JobOccurrenceStatus.Completed);
        (await GetOccurrenceAsync(running.Id)).Status.Should().Be(JobOccurrenceStatus.Running);
    }

    [Fact]
    public async Task EmergencyStop_ShouldReachOtherInstances_AndClearOnResume()
    {
        // Arrange
        await InitializeAsync();

        DispatcherControlService CreateControl() => new(_serviceProvider.GetRequiredService<ILoggerFactory>(),
                                                        Options.Create(new JobDispatcherOptions { Enabled = true }),
                                                        _serviceProvider.GetRequiredService<IKeyValueStore>());

        var instanceA = CreateControl();
        var instanceB = CreateControl();

        // Act & Assert
        instanceA.Stop("maintenance", "tester");

        try
        {
            await instanceB.RefreshAsync();

            instanceB.IsEnabled.Should().BeFalse();
            instanceB.GetStopReason().Should().Contain("maintenance");
        }
        finally
        {
            instanceA.Resume("tester");
        }

        await instanceB.RefreshAsync();

        instanceB.IsEnabled.Should().BeTrue();
    }
}
