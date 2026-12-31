using Dapper;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Fulow.IntegrationTests.TestBase;
using FulowMaintenanceWorker.Jobs;
using FulowMaintenanceWorker.Options;
using Milvasoft.Fulow.Sdk.Domain;
using Milvasoft.Fulow.Sdk.Domain.Enums;
using Milvasoft.Fulow.Sdk.Domain.JsonModels;
using Milvasoft.Fulow.Sdk.Worker.Core;
using Milvasoft.Fulow.Sdk.Worker.Options;
using Npgsql;
using System.Text.Json;
using Xunit.Abstractions;

namespace Fulow.IntegrationTests.BackgroundServices;

/// <summary>
/// Runs the maintenance jobs against the schema produced by the real migrations,
/// since what they get wrong is the shape of hand-written SQL.
/// </summary>
[Collection(nameof(ServicesTestCollection))]
public class MaintenanceJobsTests(ServicesWebApplicationFactory factory, ITestOutputHelper output) : BackgroundServiceTestBase(factory, output)
{
    private static JobContext CreateContext() => new(Guid.CreateVersion7(), new ScheduledJob(), "maintenance-test", null, null, new JobConsumerConfig(), CancellationToken.None);

    private async Task<NpgsqlConnection> OpenConnectionAsync()
    {
        var connection = new NpgsqlConnection(_factory.GetConnectionString());

        await connection.OpenAsync();

        return connection;
    }

    [Fact]
    public async Task OccurrenceArchiveJob_ShouldMoveOldOccurrencesAndLogs_AndLeaveRecentOnes()
    {
        // Arrange
        var job = await SeedScheduledJobAsync();
        var old = await SeedJobOccurrenceAsync(job.Id, status: JobOccurrenceStatus.Completed, createdAt: DateTime.UtcNow.AddDays(-200));
        var recent = await SeedJobOccurrenceAsync(job.Id, status: JobOccurrenceStatus.Completed, createdAt: DateTime.UtcNow);

        var prefix = $"ArchTest{Guid.NewGuid():N}"[..16];

        var options = new MaintenanceOptions
        {
            DatabaseConnectionString = _factory.GetConnectionString(),
            OccurrenceArchive = new OccurrenceArchiveSettings
            {
                ArchiveAfterDays = 90,
                ArchiveTablePrefix = prefix,
                StatusesToArchive = [(int)JobOccurrenceStatus.Completed],
                BatchSize = 100,
                VacuumAfterArchive = false
            }
        };

        // Act
        var result = await new OccurrenceArchiveJob(Microsoft.Extensions.Options.Options.Create(options)).ExecuteAsync(CreateContext());

        // Assert
        using var json = JsonDocument.Parse(result);

        json.RootElement.GetProperty("ArchivedCount").GetInt32().Should().Be(1);
        json.RootElement.GetProperty("ArchivedLogsCount").GetInt32().Should().Be(1);

        var archiveTable = json.RootElement.GetProperty("ArchiveTable").GetString();
        var archiveLogsTable = json.RootElement.GetProperty("ArchiveLogsTable").GetString();

        await using var connection = await OpenConnectionAsync();

        try
        {
            (await connection.ExecuteScalarAsync<int>(@"SELECT COUNT(*) FROM ""JobOccurrences"" WHERE ""Id"" = @Id", new { old.Id })).Should().Be(0);
            (await connection.ExecuteScalarAsync<int>(@"SELECT COUNT(*) FROM ""JobOccurrenceLogs"" WHERE ""OccurrenceId"" = @Id", new { old.Id })).Should().Be(0);
            (await connection.ExecuteScalarAsync<int>(@"SELECT COUNT(*) FROM ""JobOccurrences"" WHERE ""Id"" = @Id", new { recent.Id })).Should().Be(1);

            (await connection.ExecuteScalarAsync<string>($@"SELECT ""JobName"" FROM ""{archiveTable}"" WHERE ""Id"" = @Id", new { old.Id })).Should().Be(old.JobName);
            (await connection.ExecuteScalarAsync<string>($@"SELECT ""Level"" FROM ""{archiveLogsTable}"" WHERE ""OccurrenceId"" = @Id", new { old.Id })).Should().Be("Information");
            json.RootElement.GetProperty("ArchiveTableSize").GetInt64().Should().BeGreaterThan(0);
        }
        finally
        {
            await connection.ExecuteAsync($@"DROP TABLE IF EXISTS ""{archiveTable}"", ""{archiveLogsTable}""");
        }
    }

    [Fact]
    public async Task OccurrenceArchiveJob_ShouldReplaceEmptyTableLeftByOldSchema()
    {
        // Arrange - the table earlier versions created before every insert into it failed
        var job = await SeedScheduledJobAsync();
        var old = await SeedJobOccurrenceAsync(job.Id, status: JobOccurrenceStatus.Completed, createdAt: DateTime.UtcNow.AddDays(-200));

        var prefix = $"ArchTest{Guid.NewGuid():N}"[..16];
        var archiveTable = $"{prefix}_{DateTime.UtcNow:yyyy}_{DateTime.UtcNow:MM}";

        await using var connection = await OpenConnectionAsync();

        await connection.ExecuteAsync($@"CREATE TABLE ""{archiveTable}"" (""Id"" uuid PRIMARY KEY, ""ScheduledTime"" timestamp with time zone NOT NULL)");
        await connection.ExecuteAsync($@"CREATE TABLE ""{archiveTable}_Logs"" (""Id"" uuid PRIMARY KEY, ""Level"" integer NOT NULL)");

        var options = new MaintenanceOptions
        {
            DatabaseConnectionString = _factory.GetConnectionString(),
            OccurrenceArchive = new OccurrenceArchiveSettings
            {
                ArchiveTablePrefix = prefix,
                StatusesToArchive = [(int)JobOccurrenceStatus.Completed],
                VacuumAfterArchive = false
            }
        };

        try
        {
            // Act
            var result = await new OccurrenceArchiveJob(Microsoft.Extensions.Options.Options.Create(options)).ExecuteAsync(CreateContext());

            // Assert
            using var json = JsonDocument.Parse(result);

            json.RootElement.GetProperty("ArchivedCount").GetInt32().Should().Be(1);
            (await connection.ExecuteScalarAsync<int>($@"SELECT COUNT(*) FROM ""{archiveTable}"" WHERE ""Id"" = @Id", new { old.Id })).Should().Be(1);
        }
        finally
        {
            await connection.ExecuteAsync($@"DROP TABLE IF EXISTS ""{archiveTable}"", ""{archiveTable}_Logs""");
        }
    }

    [Fact]
    public async Task OccurrenceRetentionJob_ShouldDeleteOccurrenceAndLogsTogether()
    {
        // Arrange
        var job = await SeedScheduledJobAsync();
        var old = await SeedJobOccurrenceAsync(job.Id, status: JobOccurrenceStatus.Completed, createdAt: DateTime.UtcNow.AddDays(-200));
        var recent = await SeedJobOccurrenceAsync(job.Id, status: JobOccurrenceStatus.Completed, createdAt: DateTime.UtcNow);

        var options = new MaintenanceOptions
        {
            DatabaseConnectionString = _factory.GetConnectionString(),
            OccurrenceRetention = new OccurrenceRetentionSettings { VacuumAfterCleanup = false }
        };

        // Act
        await new OccurrenceRetentionJob(Microsoft.Extensions.Options.Options.Create(options)).ExecuteAsync(CreateContext());

        // Assert
        await using var connection = await OpenConnectionAsync();

        (await connection.ExecuteScalarAsync<int>(@"SELECT COUNT(*) FROM ""JobOccurrences"" WHERE ""Id"" = @Id", new { old.Id })).Should().Be(0);
        (await connection.ExecuteScalarAsync<int>(@"SELECT COUNT(*) FROM ""JobOccurrenceLogs"" WHERE ""OccurrenceId"" = @Id", new { old.Id })).Should().Be(0);
        (await connection.ExecuteScalarAsync<int>(@"SELECT COUNT(*) FROM ""JobOccurrences"" WHERE ""Id"" = @Id", new { recent.Id })).Should().Be(1);
        (await connection.ExecuteScalarAsync<int>(@"SELECT COUNT(*) FROM ""JobOccurrenceLogs"" WHERE ""OccurrenceId"" = @Id", new { recent.Id })).Should().Be(1);
    }

    [Theory]
    [InlineData(WorkflowStatus.Completed, JobOccurrenceStatus.Completed)]
    [InlineData(WorkflowStatus.Failed, JobOccurrenceStatus.Failed)]
    [InlineData(WorkflowStatus.Failed, JobOccurrenceStatus.Unknown)]
    [InlineData(WorkflowStatus.Cancelled, JobOccurrenceStatus.Cancelled)]
    [InlineData(WorkflowStatus.PartiallyCompleted, JobOccurrenceStatus.TimedOut)]
    public async Task RetentionJobs_ShouldDeleteEveryOldRunThatEnded_WithItsSkippedSteps(WorkflowStatus runStatus, JobOccurrenceStatus stepStatus)
    {
        // Arrange - the steps a run did not get to are Skipped
        var ended = DateTime.UtcNow.AddDays(-200);
        var (runId, stepIds) = await SeedRunAsync(runStatus, ended, stepStatus, JobOccurrenceStatus.Skipped);

        // Act
        await RunOccurrenceRetentionAsync();
        await RunWorkflowRunRetentionAsync();

        // Assert
        (await CountAsync("WorkflowRuns", [runId])).Should().Be(0);
        (await CountAsync("JobOccurrences", stepIds)).Should().Be(0);
    }

    [Fact]
    public async Task WorkflowRunRetentionJob_ShouldDeleteTheOtherRuns_WhenOneStillHasRecordsOfItsSteps()
    {
        // Arrange - the first run's step is kept (an archive that takes it later, a longer retention)
        var ended = DateTime.UtcNow.AddDays(-200);
        var (keptRunId, keptStepIds) = await SeedRunAsync(WorkflowStatus.Completed, ended, JobOccurrenceStatus.Completed);
        var (completedRunId, _) = await SeedRunAsync(WorkflowStatus.Completed, ended);
        var (cancelledRunId, _) = await SeedRunAsync(WorkflowStatus.Cancelled, ended, JobOccurrenceStatus.Skipped);

        // Act
        await RunWorkflowRunRetentionAsync();

        // Assert
        (await CountAsync("WorkflowRuns", [completedRunId, cancelledRunId])).Should().Be(0);
        (await CountAsync("WorkflowRuns", [keptRunId])).Should().Be(1);
        (await CountAsync("JobOccurrences", keptStepIds)).Should().Be(1, "how long an execution is kept is not up to the retention of runs");
    }

    [Theory]
    [InlineData(WorkflowStatus.Pending)]
    [InlineData(WorkflowStatus.Running)]
    public async Task OccurrenceJobs_ShouldKeepTheStepsOfARunThatHasNotEnded(WorkflowStatus runStatus)
    {
        // Arrange - a run that waits for an approval for months
        var (runId, stepIds) = await SeedRunAsync(runStatus, DateTime.UtcNow.AddDays(-200), JobOccurrenceStatus.Completed, JobOccurrenceStatus.Failed, JobOccurrenceStatus.Skipped);

        var options = new MaintenanceOptions
        {
            DatabaseConnectionString = _factory.GetConnectionString(),
            OccurrenceArchive = new OccurrenceArchiveSettings
            {
                ArchiveTablePrefix = $"ArchTest{Guid.NewGuid():N}"[..16],
                StatusesToArchive = [(int)JobOccurrenceStatus.Completed, (int)JobOccurrenceStatus.Failed],
                VacuumAfterArchive = false
            }
        };

        // Act
        await RunOccurrenceRetentionAsync();

        var archive = await new OccurrenceArchiveJob(Microsoft.Extensions.Options.Options.Create(options)).ExecuteAsync(CreateContext());

        // Assert
        (await CountAsync("JobOccurrences", stepIds)).Should().Be(3);
        (await CountAsync("WorkflowRuns", [runId])).Should().Be(1);

        using var json = JsonDocument.Parse(archive);

        json.RootElement.GetProperty("ArchivedCount").GetInt32().Should().Be(0);
    }

    private Task RunOccurrenceRetentionAsync()
        => new OccurrenceRetentionJob(Microsoft.Extensions.Options.Options.Create(new MaintenanceOptions
        {
            DatabaseConnectionString = _factory.GetConnectionString(),
            OccurrenceRetention = new OccurrenceRetentionSettings { VacuumAfterCleanup = false }
        })).ExecuteAsync(CreateContext());

    private Task RunWorkflowRunRetentionAsync()
        => new WorkflowRunRetentionJob(Microsoft.Extensions.Options.Options.Create(new MaintenanceOptions
        {
            DatabaseConnectionString = _factory.GetConnectionString(),
            WorkflowRunRetention = new WorkflowRunRetentionSettings { VacuumAfterCleanup = false }
        })).ExecuteAsync(CreateContext());

    private async Task<int> CountAsync(string table, Guid[] ids)
    {
        await using var connection = await OpenConnectionAsync();

        return await connection.ExecuteScalarAsync<int>($@"SELECT COUNT(*)::int FROM ""{table}"" WHERE ""Id"" = ANY(@Ids)", new { Ids = ids });
    }

    private async Task<(Guid RunId, Guid[] StepIds)> SeedRunAsync(WorkflowStatus status, DateTime at, params JobOccurrenceStatus[] steps)
    {
        var job = await SeedScheduledJobAsync();
        var workflow = new Workflow { Id = Guid.CreateVersion7(), Name = $"Retention_{Guid.CreateVersion7():N}", IsActive = true, Definition = new WorkflowDefinition { Steps = [], Edges = [] } };
        var run = new WorkflowRun { Id = Guid.CreateVersion7(), WorkflowId = workflow.Id, Status = status, StartTime = at, EndTime = status is WorkflowStatus.Pending or WorkflowStatus.Running ? null : at, CreatedAt = at };

        var dbContext = GetDbContext();
        dbContext.Workflows.Add(workflow);
        dbContext.WorkflowRuns.Add(run);
        await dbContext.SaveChangesAsync();

        var stepIds = new List<Guid>();

        foreach (var step in steps)
            stepIds.Add((await SeedJobOccurrenceAsync(job.Id, status: step, createdAt: at)).Id);

        await using var connection = await OpenConnectionAsync();

        // The time a run is created may be stamped when it is saved.
        await connection.ExecuteAsync(@"UPDATE ""WorkflowRuns"" SET ""CreatedAt"" = @At WHERE ""Id"" = @Id", new { At = at, run.Id });
        await connection.ExecuteAsync(@"UPDATE ""JobOccurrences"" SET ""WorkflowRunId"" = @RunId WHERE ""Id"" = ANY(@Ids)", new { RunId = run.Id, Ids = stepIds.ToArray() });

        return (run.Id, [.. stepIds]);
    }
}
