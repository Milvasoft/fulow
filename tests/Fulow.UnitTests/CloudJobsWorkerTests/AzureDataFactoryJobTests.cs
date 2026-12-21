using CloudJobsWorker.Jobs;
using CloudJobsWorker.Options;
using CloudJobsWorker.Services;
using FluentAssertions;
using Milvasoft.Fulow.Sdk.Worker.Abstractions;
using Milvasoft.Fulow.Sdk.Worker.Exceptions;
using Moq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Fulow.UnitTests.CloudJobsWorkerTests;

[Trait("Worker Unit Tests", "CloudJobsWorker: Azure Data Factory pipeline runs over a fake Resource Manager.")]
public class AzureDataFactoryJobTests
{
    private const string _factoryPath = "/subscriptions/sub-1/resourceGroups/rg-data/providers/Microsoft.DataFactory/factories/adf-prod";

    /// <summary>
    /// Answers Resource Manager calls from a script and records them.
    /// </summary>
    private sealed class FakeArm : HttpMessageHandler
    {
        public List<(HttpMethod Method, string PathAndQuery, string Body, string Authorization)> Requests { get; } = [];

        /// <summary>Statuses the run GET returns in turn; the last repeats.</summary>
        public Queue<string> Statuses { get; } = new();

        public string RunId { get; set; } = "run-1";

        public string Activities { get; set; } = """{ "value": [] }""";

        public Action OnStatusRead { get; set; }

        private string _lastStatus = "InProgress";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            var path = Uri.UnescapeDataString(request.RequestUri!.PathAndQuery);

            Requests.Add((request.Method, path, body, request.Headers.Authorization?.ToString()));

            string answer;

            if (path.Contains("/createRun", StringComparison.Ordinal))
                answer = $$"""{ "runId": "{{RunId}}" }""";
            else if (path.Contains("/queryActivityruns", StringComparison.Ordinal))
                answer = Activities;
            else if (path.Contains("/cancel", StringComparison.Ordinal))
                answer = "";
            else if (request.Method == HttpMethod.Get && path.Contains("/pipelineruns/", StringComparison.Ordinal))
            {
                if (Statuses.Count > 0)
                    _lastStatus = Statuses.Dequeue();

                OnStatusRead?.Invoke();

                var id = path.Split("/pipelineruns/")[1].Split('?')[0];

                answer = $$"""{ "runId": "{{id}}", "pipelineName": "LoadSales", "status": "{{_lastStatus}}", "message": "", "runStart": "2026-12-21T08:00:00Z", "runEnd": "2026-12-21T08:05:00Z", "durationInMs": 300000, "runGroupId": "group-1", "invokedBy": { "name": "Manual" } }""";
            }
            else
                return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("""{ "error": { "code": "NotFound" } }""") };

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class FakeTokens : IAzureTokenSource
    {
        public Func<CancellationToken, Task<string>> For(AzureConnection connection, Uri managementEndpoint) => _ => Task.FromResult("test-token");
    }

    private readonly FakeArm _arm = new();
    private readonly List<string> _logs = [];
    private readonly Guid _occurrenceId = Guid.NewGuid();

    private static CloudJobsWorkerOptions Options() => new()
    {
        MinPollIntervalSeconds = 1,
        DefaultPollIntervalSeconds = 1,
        Azure = new(StringComparer.OrdinalIgnoreCase) { ["Prod"] = new AzureConnection { SubscriptionId = "sub-1", TenantId = "t", ClientId = "c", ClientSecret = "s" } }
    };

    private static AzureDataFactoryPipelineRunJobData Data(Action<AzureDataFactoryPipelineRunJobData> change = null)
    {
        var data = new AzureDataFactoryPipelineRunJobData
        {
            ConnectionName = "Prod",
            ResourceGroup = "rg-data",
            FactoryName = "adf-prod",
            PipelineName = "LoadSales",
            Parameters = JsonDocument.Parse("""{ "date": "2026-12-21", "tables": ["a", "b"] }""").RootElement.Clone(),
            PollIntervalSeconds = 1,
            TimeoutMinutes = 5
        };

        change?.Invoke(data);

        return data;
    }

    private Mock<IJobContext> Context<T>(T data, CancellationToken cancellationToken = default) where T : class
    {
        var context = new Mock<IJobContext>();

        context.SetupGet(c => c.OccurrenceId).Returns(_occurrenceId);
        context.SetupGet(c => c.CancellationToken).Returns(cancellationToken);
        context.Setup(c => c.GetRequiredData<T>()).Returns(data);
        context.Setup(c => c.LogInformation(It.IsAny<string>(), It.IsAny<Dictionary<string, object>>())).Callback((string message, Dictionary<string, object> _) => _logs.Add(message));
        context.Setup(c => c.LogWarning(It.IsAny<string>(), It.IsAny<Dictionary<string, object>>())).Callback((string message, Dictionary<string, object> _) => _logs.Add(message));

        return context;
    }

    private Task<CloudJobResult> RunAsync(AzureDataFactoryPipelineRunJobData data, CancellationToken cancellationToken = default)
    {
        var factory = new Mock<IHttpClientFactory>();

        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(_arm, disposeHandler: false));

        return new AzureDataFactoryPipelineRunJob(factory.Object, Microsoft.Extensions.Options.Options.Create(Options()), new FakeTokens())
            .ExecuteAsync(Context(data, cancellationToken).Object);
    }

    private Task<CloudJobResult> StatusAsync(AzureDataFactoryPipelineRunStatusJobData data)
    {
        var factory = new Mock<IHttpClientFactory>();

        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(_arm, disposeHandler: false));

        return new AzureDataFactoryPipelineRunStatusJob(factory.Object, Microsoft.Extensions.Options.Options.Create(Options()), new FakeTokens())
            .ExecuteAsync(Context(data).Object);
    }

    private const string _twoActivities = """
        { "value": [
          { "activityName": "CopySales", "activityType": "Copy", "activityRunId": "a1", "status": "Succeeded", "activityRunStart": "2026-12-21T08:00:01Z", "activityRunEnd": "2026-12-21T08:03:00Z", "durationInMs": 179000, "output": { "rowsCopied": 1200, "dataRead": 50000 }, "error": { "errorCode": "", "message": "" } },
          { "activityName": "MergeSales", "activityType": "SqlServerStoredProcedure", "activityRunId": "a2", "status": "Failed", "activityRunStart": "2026-12-21T08:03:01Z", "activityRunEnd": "2026-12-21T08:05:00Z", "durationInMs": 119000, "output": {}, "error": { "errorCode": "2402", "message": "Execution failed against SQL Server: deadlock" } }
        ] }
        """;

    [Fact]
    public async Task Run_StartsThePipelineWithItsParametersAndPollsToSuccess()
    {
        _arm.Statuses.Enqueue("InProgress");
        _arm.Statuses.Enqueue("Succeeded");
        _arm.Activities = """{ "value": [ { "activityName": "CopySales", "activityType": "Copy", "status": "Succeeded", "durationInMs": 179000, "output": { "rowsCopied": 1200 } } ] }""";

        var result = await RunAsync(Data());

        var start = _arm.Requests[0];
        start.Method.Should().Be(HttpMethod.Post);
        start.PathAndQuery.Should().Be($"{_factoryPath}/pipelines/LoadSales/createRun?api-version=2018-06-01");
        start.Authorization.Should().Be("Bearer test-token");
        JsonNode.Parse(start.Body)!["tables"]!.AsArray().Should().HaveCount(2);
        JsonNode.Parse(start.Body)!["date"]!.GetValue<string>().Should().Be("2026-12-21");

        _arm.Requests.Should().Contain(r => r.PathAndQuery.StartsWith($"{_factoryPath}/pipelineruns/run-1/queryActivityruns?", StringComparison.Ordinal));

        result.Succeeded.Should().BeTrue();
        result.State.Should().Be("Succeeded");
        result.RunId.Should().Be("run-1");
        result.Details["monitorUrl"].Should().Be("https://adf.azure.com/en/monitoring/pipelineruns/run-1?factory=%2Fsubscriptions%2Fsub-1%2FresourceGroups%2Frg-data%2Fproviders%2FMicrosoft.DataFactory%2Ffactories%2Fadf-prod");
        result.Details["durationInMs"].Should().Be(300000L);

        var activities = result.Output.Should().BeOfType<List<Dictionary<string, object>>>().Subject;
        activities.Should().ContainSingle();
        activities[0]["name"].Should().Be("CopySales");
        activities[0]["durationMs"].Should().Be(179000L);
        ((JsonElement)activities[0]["output"]).GetProperty("rowsCopied").GetInt32().Should().Be(1200);

        _logs.Should().Contain(l => l.StartsWith("Monitor: https://adf.azure.com/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Run_FailedPipeline_FailsWithTheFailedActivitiesErrors()
    {
        _arm.Statuses.Enqueue("Failed");
        _arm.Activities = _twoActivities;

        var act = () => RunAsync(Data());

        var error = (await act.Should().ThrowAsync<RemoteRunFailedException>()).Which;

        error.Should().BeAssignableTo<PermanentJobException>();
        error.Message.Should().Contain("activity 'MergeSales' (SqlServerStoredProcedure) failed: 2402: Execution failed against SQL Server: deadlock")
             .And.NotContain("CopySales");
    }

    [Fact]
    public async Task Run_WithoutWait_ReturnsRightAfterStart()
    {
        var result = await RunAsync(Data(d => d.Wait = false));

        result.Succeeded.Should().BeNull();
        result.RunId.Should().Be("run-1");
        _arm.Requests.Should().ContainSingle(r => r.PathAndQuery.Contains("/createRun", StringComparison.Ordinal));
        _arm.Requests.Should().NotContain(r => r.Method == HttpMethod.Get);
    }

    [Fact]
    public async Task Run_CancelledJob_CancelsThePipelineRunRecursively()
    {
        using var cancellation = new CancellationTokenSource();

        _arm.Statuses.Enqueue("InProgress");
        _arm.OnStatusRead = cancellation.Cancel;

        var act = () => RunAsync(Data(), cancellation.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        _arm.Requests.Should().Contain(r => r.Method == HttpMethod.Post && r.PathAndQuery == $"{_factoryPath}/pipelineruns/run-1/cancel?api-version=2018-06-01&isRecursive=true");
    }

    [Fact]
    public async Task Run_RerunOfAnEarlierRun_SendsTheRecoveryQuery()
    {
        _arm.Statuses.Enqueue("Succeeded");

        await RunAsync(Data(d =>
        {
            d.ReferencePipelineRunId = "old-run";
            d.StartFromFailure = true;
        }));

        _arm.Requests[0].PathAndQuery.Should().Be($"{_factoryPath}/pipelines/LoadSales/createRun?api-version=2018-06-01&referencePipelineRunId=old-run&isRecovery=true&startFromFailure=true");
    }

    [Fact]
    public async Task Run_RerunFromFailureOnRetry_RetryRerunsTheFailedRunFromItsFailedActivities()
    {
        _arm.Statuses.Enqueue("Failed");
        _arm.Activities = _twoActivities;

        var first = () => RunAsync(Data(d => d.RerunFromFailureOnRetry = true));

        // Not permanent, so the worker retries the occurrence.
        var error = (await first.Should().ThrowAsync<DataFactoryRunFailedException>()).Which;
        error.Should().NotBeAssignableTo<PermanentJobException>();
        error.Message.Should().Contain("MergeSales");

        // The retry: same occurrence, the earlier run is found failed and rerun from its failed activities.
        _arm.Requests.Clear();
        _arm.RunId = "run-2";
        _arm.Statuses.Enqueue("Failed");
        _arm.Statuses.Enqueue("Succeeded");
        _arm.Activities = """{ "value": [] }""";

        var result = await RunAsync(Data(d => d.RerunFromFailureOnRetry = true));

        _arm.Requests[0].PathAndQuery.Should().Be($"{_factoryPath}/pipelineruns/run-1?api-version=2018-06-01");
        _arm.Requests[1].PathAndQuery.Should().Be($"{_factoryPath}/pipelines/LoadSales/createRun?api-version=2018-06-01&referencePipelineRunId=run-1&isRecovery=true&startFromFailure=true");
        result.RunId.Should().Be("run-2");
        result.Succeeded.Should().BeTrue();
        result.Details["referencePipelineRunId"].Should().Be("run-1");
    }

    [Fact]
    public async Task Run_Retry_AttachesToTheRunAnEarlierAttemptStillRuns()
    {
        // First attempt: started, then gave up without waiting.
        await RunAsync(Data(d => d.Wait = false));

        _arm.Requests.Clear();
        _arm.Statuses.Enqueue("InProgress");
        _arm.Statuses.Enqueue("Succeeded");

        var result = await RunAsync(Data());

        _arm.Requests.Should().NotContain(r => r.PathAndQuery.Contains("/createRun", StringComparison.Ordinal));
        result.RunId.Should().Be("run-1");
        result.Succeeded.Should().BeTrue();
        _logs.Should().Contain(l => l.Contains("Attaching to pipeline run run-1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Status_ReadsTheRunOnceWithItsActivities()
    {
        _arm.Statuses.Enqueue("Failed");
        _arm.Activities = _twoActivities;

        var result = await StatusAsync(new AzureDataFactoryPipelineRunStatusJobData { ConnectionName = "Prod", ResourceGroup = "rg-data", FactoryName = "adf-prod", RunId = "run-9" });

        result.State.Should().Be("Failed");
        result.Succeeded.Should().BeFalse();
        result.Message.Should().Contain("MergeSales");
        result.Details["failedActivities"].Should().Be(1);
        result.Output.Should().BeOfType<List<Dictionary<string, object>>>().Which.Should().HaveCount(2);
        _arm.Requests[0].PathAndQuery.Should().Be($"{_factoryPath}/pipelineruns/run-9?api-version=2018-06-01");
    }

    [Fact]
    public async Task Status_FailOnFailedRun_FailsTheJob()
    {
        _arm.Statuses.Enqueue("Cancelled");

        var act = () => StatusAsync(new AzureDataFactoryPipelineRunStatusJobData { ConnectionName = "Prod", ResourceGroup = "rg-data", FactoryName = "adf-prod", RunId = "run-9", FailOnFailedRun = true });

        await act.Should().ThrowAsync<RemoteRunFailedException>().WithMessage("*Cancelled*");
    }

    [Theory]
    [InlineData("Queued", RunPhase.Running)]
    [InlineData("InProgress", RunPhase.Running)]
    [InlineData("Canceling", RunPhase.Running)]
    [InlineData("Succeeded", RunPhase.Succeeded)]
    [InlineData("Failed", RunPhase.Failed)]
    [InlineData("Cancelled", RunPhase.Failed)]
    public void DataFactory_States(string status, RunPhase phase) => RunStates.DataFactory(status).Should().Be(phase);

    [Theory]
    [InlineData(null, true, null)]
    [InlineData(null, false, "Copy")]
    [InlineData("run-1", true, "Copy")]
    public void CreateRunQuery_RefusesStartPointsWithoutOneReference(string reference, bool fromFailure, string activity)
    {
        var act = () => CloudJobMapping.DataFactoryCreateRunQuery(reference, fromFailure, activity);

        act.Should().Throw<PermanentJobException>();
    }

    [Fact]
    public void CreateRunQuery_StartActivity()
        => CloudJobMapping.DataFactoryCreateRunQuery("run-1", false, "Merge Sales").Should().Be("&referencePipelineRunId=run-1&isRecovery=true&startActivityName=Merge%20Sales");

    [Fact]
    public void Activity_LongOutputIsCut()
    {
        var activity = JsonNode.Parse($$"""{ "activityName": "A", "status": "Succeeded", "output": { "text": "{{new string('x', 5000)}}" } }""");

        var item = CloudJobMapping.DataFactoryActivity(activity, 2048);

        item["outputTruncated"].Should().Be(true);
        ((string)item["output"]).Length.Should().Be(2048);
    }
}
