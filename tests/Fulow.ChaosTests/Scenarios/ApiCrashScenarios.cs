using FluentAssertions;
using Fulow.ChaosTests.Infrastructure;
using Milvasoft.Fulow.Sdk.Domain.Enums;
using Xunit.Abstractions;

namespace Fulow.ChaosTests.Scenarios;

/// <summary>
/// The API process dies while jobs are queued, running and about to become due, and comes back.
/// </summary>
public abstract class ApiCrashScenarios(ChaosStack stack, ITestOutputHelper output) : ChaosTestBase(stack, output)
{
    [Fact]
    public async Task ApiKilledWithJobsQueuedRunningAndDue_EverythingRunsExactlyOnceAfterRestart()
    {
        var workerId = NewWorkerId();

        // Four slots for twelve jobs: when the API dies some run, some wait in the queue.
        await Stack.StartWorkerAsync(workerId, new Dictionary<string, string>
        {
            ["Worker__MaxParallelJobs"] = "4",
            ["JobConsumers__ChaosJob__MaxParallelJobs"] = "4",
        });

        var firstDue = DateTime.UtcNow.AddSeconds(15);
        var early = new List<Guid>();

        for (var i = 0; i < 12; i++)
        {
            // Some of them outlive the API's downtime.
            early.Add(await Api.CreateJobAsync(workerId, "ChaosJob", new { durationMs = i % 3 == 0 ? 25000 : 5000, tickMs = 500 }, executeAt: firstDue));
        }

        // Due while the API is down.
        var late = new List<Guid>();
        var lateDue = firstDue.AddSeconds(25);

        for (var i = 0; i < 6; i++)
            late.Add(await Api.CreateJobAsync(workerId, "ChaosJob", new { durationMs = 3000, tickMs = 500 }, executeAt: lateDue));

        // Kill the API once the first batch is under way.
        await Wait.UntilAsync(async () => (await Db.OccurrencesOfJobsAsync(early)).Count(o => o.State == JobOccurrenceStatus.Running) >= 3, Outcome, () => "the first jobs to run");

        Stack.KillApi(0);
        Output.WriteLine($"API killed at {DateTime.UtcNow:O}");

        // Stay down past the due time of the second batch.
        var downUntil = lateDue.AddSeconds(5);

        if (downUntil > DateTime.UtcNow)
            await Task.Delay(downUntil - DateTime.UtcNow);

        await Stack.StartApiAsync(0);
        Output.WriteLine($"API back at {DateTime.UtcNow:O}");

        var all = early.Concat(late).ToList();
        var occurrences = await WaitForAllFinalAsync(all, all.Count);

        occurrences.Should().HaveCount(all.Count, "every due job is dispatched exactly once, also when it fell due while the API was down");
        occurrences.GroupBy(o => o.JobId).Should().OnlyContain(g => g.Count() == 1);
        occurrences.Should().OnlyContain(o => o.State == JobOccurrenceStatus.Completed, "the statuses sent while the API was down are not lost");

        AssertEachBodyFinishedExactlyOnce(occurrences);

        foreach (var occurrence in occurrences)
            await WaitForLogsAsync(occurrence.Id, logs => logs.Any(l => l.Message == "chaos body finished"), "the last log line written by the body");
    }

    /// <summary>
    /// Killed while it sends a batch of a thousand, not after it: what was sent must not be sent again as a new
    /// occurrence, and what was not sent must not be lost.
    /// </summary>
    [Fact]
    public async Task ApiKilledWhileItSendsABatch_EveryJobGetsOneOccurrenceAndNothingIsLost()
    {
        const int count = 1000;

        // The dispatcher records what it has sent in groups of this size; one group can be under way at the kill.
        const int sendGroup = 20;

        var workerId = NewWorkerId();
        var settings = new Dictionary<string, string> { ["Worker__MaxParallelJobs"] = "64", ["JobConsumers__ChaosJob__MaxParallelJobs"] = "64" };

        await Stack.StartWorkerAsync(workerId, settings);

        var due = DateTime.UtcNow.AddSeconds(30 + count / 40);
        var jobs = new Guid[count];

        await Parallel.ForEachAsync(Enumerable.Range(0, count), new ParallelOptions { MaxDegreeOfParallelism = 16 },
                                    async (i, _) => jobs[i] = await Api.CreateJobAsync(workerId, "ChaosJob", new { durationMs = 100, tickMs = 100 }, executeAt: due));

        DateTime.UtcNow.Should().BeBefore(due, "every job must exist before the first one falls due");

        if (due - DateTime.UtcNow > TimeSpan.FromSeconds(2))
            await Task.Delay(due - DateTime.UtcNow - TimeSpan.FromSeconds(1));

        // The ledger also holds the bodies of earlier tests.
        var before = Ledger.ReadAll().Count(e => e.IsStart);

        await Wait.UntilAsync(() => Task.FromResult(Ledger.ReadAll().Count(e => e.IsStart) > before), Outcome, () => "the first body to start", interval: TimeSpan.FromMilliseconds(20));

        Stack.KillApi(0);

        var atKill = await Db.OccurrencesOfJobsAsync(jobs);
        var unsent = await Db.ScalarAsync<long>("SELECT count(*) FROM \"JobOccurrences\" WHERE \"JobId\" = ANY(@ids) AND \"NextDispatchRetryAt\" IS NOT NULL", new { ids = jobs });

        Output.WriteLine($"API killed with {atKill.Count} occurrences stored, {unsent} of them not recorded as sent");

        atKill.Should().NotBeEmpty("the API must die while it sends, not before");

        await Stack.StartApiAsync(0);

        var occurrences = await WaitForAllFinalAsync(jobs, count, TimeSpan.FromMinutes(6));

        occurrences.GroupBy(o => o.JobId).Where(g => g.Count() > 1).Should().BeEmpty("a one-time job has one run, whenever the API dies");
        occurrences.Should().HaveCount(count);
        occurrences.Should().OnlyContain(o => o.State == JobOccurrenceStatus.Completed);

        var ids = occurrences.Select(o => o.Id).ToHashSet();
        var finishes = Ledger.ReadAll().Where(e => e.IsFinish && ids.Contains(e.OccurrenceId)).GroupBy(e => e.OccurrenceId).ToDictionary(g => g.Key, g => g.Count());

        Output.WriteLine($"{finishes.Count} bodies finished, {finishes.Count(f => f.Value > 1)} of them twice");

        finishes.Should().HaveCount(count, "no job may be lost");
        finishes.Count(f => f.Value > 1).Should().BeLessThanOrEqualTo(sendGroup, "only the group that was being sent can be sent again");
    }
}

[Collection(RabbitRedisCollection.Name)]
public sealed class ApiCrash_RabbitRedis(RabbitRedisStack stack, ITestOutputHelper output) : ApiCrashScenarios(stack, output);

[Collection(PostgresOnlyCollection.Name)]
public sealed class ApiCrash_PostgresOnly(PostgresOnlyStack stack, ITestOutputHelper output) : ApiCrashScenarios(stack, output);
