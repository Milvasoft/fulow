using CloudJobsWorker.Jobs;
using CloudJobsWorker.Options;
using CloudJobsWorker.Services;
using FluentAssertions;
using Milvasoft.Fulow.Sdk.Worker.Abstractions;
using Milvasoft.Fulow.Sdk.Worker.Exceptions;
using Moq;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Fulow.UnitTests.CloudJobsWorkerTests;

[Trait("Worker Unit Tests", "CloudJobsWorker: Power BI refreshes, DAX queries and exports over a fake Power BI REST API.")]
public class PowerBiJobTests
{
    private const string _workspaceId = "11111111-1111-1111-1111-111111111111";
    private const string _datasetId = "22222222-2222-2222-2222-222222222222";
    private const string _reportId = "33333333-3333-3333-3333-333333333333";
    private const string _paginatedId = "44444444-4444-4444-4444-444444444444";
    private const string _dataflowId = "55555555-5555-5555-5555-555555555555";
    private const string _base = "/v1.0/myorg/";

    /// <summary>
    /// Answers Power BI REST calls from a script and records them.
    /// </summary>
    private sealed class FakePowerBi : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, string Body, string Authorization)> Requests { get; } = [];

        /// <summary>Answers by "METHOD path" (path after /v1.0/myorg/, with its query); each queue's last answer repeats.</summary>
        public Dictionary<string, Queue<(HttpStatusCode Status, string Body)>> Answers { get; } = [];

        public Dictionary<string, Dictionary<string, string>> Headers { get; } = [];

        public Action<string> OnRequest { get; set; }

        private readonly Dictionary<string, (HttpStatusCode, string)> _last = [];

        public void Answer(string key, params string[] bodies) => Answer(key, HttpStatusCode.OK, bodies);

        public void Answer(string key, HttpStatusCode status, params string[] bodies)
        {
            if (!Answers.TryGetValue(key, out var queue))
                Answers[key] = queue = new Queue<(HttpStatusCode, string)>();

            foreach (var body in bodies)
                queue.Enqueue((status, body));
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            var path = Uri.UnescapeDataString(request.RequestUri!.PathAndQuery);
            var relative = path.StartsWith(_base, StringComparison.Ordinal) ? path[_base.Length..] : path;
            var key = $"{request.Method.Method} {relative}";

            Requests.Add((request.Method, relative, body, request.Headers.Authorization?.ToString()));
            OnRequest?.Invoke(key);

            (HttpStatusCode Status, string Body) answer;

            if (Answers.TryGetValue(key, out var queue) && queue.Count > 0)
                _last[key] = answer = queue.Dequeue();
            else if (_last.TryGetValue(key, out var last))
                answer = last;
            else
                answer = (HttpStatusCode.NotFound, """{ "error": { "code": "ItemNotFound" } }""");

            var response = new HttpResponseMessage(answer.Status)
            {
                Content = answer.Body == null ? new ByteArrayContent([]) : new StringContent(answer.Body, Encoding.UTF8, "application/json")
            };

            if (Headers.TryGetValue(key, out var headers))
            {
                foreach (var (name, value) in headers)
                {
                    if (name == "Location")
                        response.Headers.Location = new Uri(value);
                    else
                        response.Headers.TryAddWithoutValidation(name, value);
                }
            }

            return response;
        }
    }

    private sealed class FakeTokens : IPowerBiTokenSource
    {
        public Func<CancellationToken, Task<string>> For(PowerBiConnection connection) => _ => Task.FromResult("pbi-token");
    }

    private readonly FakePowerBi _api = new();
    private readonly List<string> _logs = [];
    private readonly Mock<IJobFiles> _files = new();

    public PowerBiJobTests()
    {
        _api.Answer($"GET groups?$filter=name eq 'Sales BI'", $$"""{ "value": [ { "id": "{{_workspaceId}}", "name": "Sales BI" } ] }""");
        _api.Answer($"GET groups?$filter=id eq '{_workspaceId}'", $$"""{ "value": [ { "id": "{{_workspaceId}}", "name": "Sales BI" } ] }""");
        _api.Answer($"GET groups/{_workspaceId}/datasets", $$"""{ "value": [ { "id": "{{_datasetId}}", "name": "Sales Model" }, { "id": "aaaaaaaa-0000-0000-0000-000000000000", "name": "HR" } ] }""");
        _api.Answer($"GET groups/{_workspaceId}/reports", $$"""{ "value": [ { "id": "{{_reportId}}", "name": "Sales Report", "reportType": "PowerBIReport" }, { "id": "{{_paginatedId}}", "name": "Invoices", "reportType": "PaginatedReport" } ] }""");
        _api.Answer($"GET groups/{_workspaceId}/dataflows", $$"""{ "value": [ { "objectId": "{{_dataflowId}}", "name": "Staging Flow" } ] }""");
    }

    private static CloudJobsWorkerOptions Options() => new()
    {
        MinPollIntervalSeconds = 1,
        DefaultPollIntervalSeconds = 1,
        PowerBi = new(StringComparer.OrdinalIgnoreCase) { ["Prod"] = new PowerBiConnection { TenantId = "t", ClientId = "c", ClientSecret = "s" } }
    };

    private Mock<IJobContext> Context<T>(T data, CancellationToken cancellationToken = default) where T : class
    {
        var context = new Mock<IJobContext>();

        context.SetupGet(c => c.OccurrenceId).Returns(Guid.NewGuid());
        context.SetupGet(c => c.CancellationToken).Returns(cancellationToken);
        context.SetupGet(c => c.Files).Returns(_files.Object);
        context.Setup(c => c.GetRequiredData<T>()).Returns(data);
        context.Setup(c => c.LogInformation(It.IsAny<string>(), It.IsAny<Dictionary<string, object>>())).Callback((string message, Dictionary<string, object> _) => _logs.Add(message));
        context.Setup(c => c.LogWarning(It.IsAny<string>(), It.IsAny<Dictionary<string, object>>())).Callback((string message, Dictionary<string, object> _) => _logs.Add(message));

        return context;
    }

    private IHttpClientFactory Factory()
    {
        var factory = new Mock<IHttpClientFactory>();

        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(_api, disposeHandler: false));

        return factory.Object;
    }

    private static Microsoft.Extensions.Options.IOptions<CloudJobsWorkerOptions> Wrap() => Microsoft.Extensions.Options.Options.Create(Options());

    private Task<CloudJobResult> RefreshAsync(PowerBiDatasetRefreshJobData data, CancellationToken cancellationToken = default)
        => new PowerBiDatasetRefreshJob(Factory(), Wrap(), new FakeTokens()).ExecuteAsync(Context(data, cancellationToken).Object);

    private static PowerBiDatasetRefreshJobData Refresh(Action<PowerBiDatasetRefreshJobData> change = null)
    {
        var data = new PowerBiDatasetRefreshJobData { ConnectionName = "Prod", Workspace = "Sales BI", Dataset = "Sales Model", PollIntervalSeconds = 1, TimeoutMinutes = 5 };

        change?.Invoke(data);

        return data;
    }

    #region Semantic model refresh

    [Fact]
    public async Task Refresh_ByNames_StartsAPlainRefreshAndFollowsItInTheHistory()
    {
        var refreshes = $"groups/{_workspaceId}/datasets/{_datasetId}/refreshes";

        _api.Answer($"POST {refreshes}", HttpStatusCode.Accepted, (string)null);
        _api.Headers[$"POST {refreshes}"] = new() { ["RequestId"] = "req-1" };
        _api.Answer($"GET {refreshes}?$top=20",
            """{ "value": [] }""",
            """{ "value": [ { "requestId": "req-1", "refreshType": "ViaApi", "status": "Unknown", "startTime": "2026-12-21T08:00:00Z" } ] }""",
            """{ "value": [ { "requestId": "req-1", "refreshType": "ViaApi", "status": "Completed", "startTime": "2026-12-21T08:00:00Z", "endTime": "2026-12-21T08:04:00Z" }, { "requestId": "older", "status": "Failed" } ] }""");

        var result = await RefreshAsync(Refresh());

        var start = _api.Requests.Single(r => r.Method == HttpMethod.Post);
        start.Path.Should().Be(refreshes);
        start.Authorization.Should().Be("Bearer pbi-token");
        JsonNode.Parse(start.Body)!.AsObject().Should().ContainSingle().Which.Key.Should().Be("notifyOption");
        JsonNode.Parse(start.Body)!["notifyOption"]!.GetValue<string>().Should().Be("NoNotification");

        result.Succeeded.Should().BeTrue();
        result.Provider.Should().Be("PowerBI");
        result.RunId.Should().Be("req-1");
        result.State.Should().Be("Completed");
        result.Details["workspaceId"].Should().Be(_workspaceId);
        result.Details["datasetId"].Should().Be(_datasetId);
        result.Details["enhanced"].Should().Be(false);
        result.Details["assetKey"].Should().Be("powerbi.sales_bi.sales_model");
        result.Details["refreshDurationMs"].Should().Be(240000L);
        _logs.Should().Contain(l => l.Contains("InProgress", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Refresh_FailedInTheHistory_FailsWithTheServiceError()
    {
        var refreshes = $"groups/{_workspaceId}/datasets/{_datasetId}/refreshes";

        _api.Answer($"POST {refreshes}", HttpStatusCode.Accepted, (string)null);
        _api.Headers[$"POST {refreshes}"] = new() { ["RequestId"] = "req-2" };
        _api.Answer($"GET {refreshes}?$top=20",
            """{ "value": [ { "requestId": "req-2", "status": "Failed", "serviceExceptionJson": "{\"errorCode\":\"ModelRefresh_ShortMessage_ProcessingError\",\"errorDescription\":\"Column 'Amount' cannot be found\"}" } ] }""");

        var act = () => RefreshAsync(Refresh());

        var error = (await act.Should().ThrowAsync<RemoteRunFailedException>()).Which;

        error.Should().BeAssignableTo<PermanentJobException>();
        error.Message.Should().Contain("ModelRefresh_ShortMessage_ProcessingError: Column 'Amount' cannot be found");
    }

    [Fact]
    public async Task Refresh_WithTablesAndCommitMode_UsesTheEnhancedApiAndItsRefreshId()
    {
        var refreshes = $"groups/{_workspaceId}/datasets/{_datasetId}/refreshes";

        _api.Answer($"POST {refreshes}", HttpStatusCode.Accepted, (string)null);
        _api.Headers[$"POST {refreshes}"] = new() { ["Location"] = $"https://api.powerbi.com/v1.0/myorg/{refreshes}/87f31ef7-1e3a-4006-9b0b-191693e79e9e", ["RequestId"] = "req-x" };
        _api.Answer($"GET {refreshes}/87f31ef7-1e3a-4006-9b0b-191693e79e9e",
            """{ "status": "InProgress", "extendedStatus": "InProgress", "type": "Full" }""",
            """{ "status": "Completed", "extendedStatus": "Completed", "type": "Full", "startTime": "2026-12-21T08:00:00Z", "endTime": "2026-12-21T08:01:00Z", "numberOfAttempts": 1, "objects": [ { "table": "Sales", "partition": "2026", "status": "Completed" } ], "messages": [ { "type": "Warning", "message": "Partition 2025 skipped" } ] }""");

        var result = await RefreshAsync(Refresh(d =>
        {
            d.Objects = [new PowerBiRefreshObject { Table = "Sales", Partition = "2026" }, new PowerBiRefreshObject { Table = "Customers" }];
            d.CommitMode = PowerBiCommitMode.PartialBatch;
            d.MaxParallelism = 4;
        }));

        var body = JsonNode.Parse(_api.Requests.Single(r => r.Method == HttpMethod.Post).Body)!;
        body["commitMode"]!.GetValue<string>().Should().Be("PartialBatch");
        body["maxParallelism"]!.GetValue<int>().Should().Be(4);
        body["objects"]!.AsArray().Should().HaveCount(2);
        body["objects"]![0]!["partition"]!.GetValue<string>().Should().Be("2026");
        body["objects"]![1]!.AsObject().ContainsKey("partition").Should().BeFalse();

        result.Succeeded.Should().BeTrue();
        result.RunId.Should().Be("87f31ef7-1e3a-4006-9b0b-191693e79e9e");
        result.Details["enhanced"].Should().Be(true);
        result.Details["numberOfAttempts"].Should().Be(1L);
        result.Details["warnings"].Should().BeEquivalentTo(new List<string> { "Partition 2025 skipped" });
        _logs.Should().Contain(l => l.Contains("Partition 2025 skipped", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Refresh_EnhancedFailure_FailsWithItsErrorMessagesAndFailedTables()
    {
        var refreshes = $"groups/{_workspaceId}/datasets/{_datasetId}/refreshes";

        _api.Answer($"POST {refreshes}", HttpStatusCode.Accepted, (string)null);
        _api.Headers[$"POST {refreshes}"] = new() { ["Location"] = $"https://api.powerbi.com/v1.0/myorg/{refreshes}/r-9" };
        _api.Answer($"GET {refreshes}/r-9",
            """{ "status": "Failed", "objects": [ { "table": "Sales", "status": "Failed" }, { "table": "Dates", "status": "Completed" } ], "messages": [ { "code": "DMTS_DatasourceHasNoCredentialError", "message": "Data source credentials are missing", "type": "Error" } ] }""");

        var act = () => RefreshAsync(Refresh(d => d.Enhanced = true));

        var error = (await act.Should().ThrowAsync<RemoteRunFailedException>()).Which;

        error.Message.Should().Contain("DMTS_DatasourceHasNoCredentialError: Data source credentials are missing")
             .And.Contain("table 'Sales' failed")
             .And.NotContain("Dates");
        JsonNode.Parse(_api.Requests.Single(r => r.Method == HttpMethod.Post).Body)!["type"]!.GetValue<string>().Should().Be("Full");
    }

    [Fact]
    public async Task Refresh_CancelledJob_StopsTheEnhancedRefresh()
    {
        var refreshes = $"groups/{_workspaceId}/datasets/{_datasetId}/refreshes";
        using var cancellation = new CancellationTokenSource();

        _api.Answer($"POST {refreshes}", HttpStatusCode.Accepted, (string)null);
        _api.Headers[$"POST {refreshes}"] = new() { ["Location"] = $"https://api.powerbi.com/v1.0/myorg/{refreshes}/r-5" };
        _api.Answer($"GET {refreshes}/r-5", """{ "status": "InProgress" }""");
        _api.Answer($"DELETE {refreshes}/r-5", (string)null);
        _api.OnRequest = key => { if (key == $"GET {refreshes}/r-5") cancellation.Cancel(); };

        var act = () => RefreshAsync(Refresh(d => d.Type = PowerBiRefreshType.DataOnly), cancellation.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        _api.Requests.Should().Contain(r => r.Method == HttpMethod.Delete && r.Path == $"{refreshes}/r-5");
    }

    [Fact]
    public async Task Refresh_WithoutWait_ReturnsAfterTheStart()
    {
        var refreshes = $"groups/{_workspaceId}/datasets/{_datasetId}/refreshes";

        _api.Answer($"POST {refreshes}", HttpStatusCode.Accepted, (string)null);
        _api.Headers[$"POST {refreshes}"] = new() { ["RequestId"] = "req-3" };

        var result = await RefreshAsync(Refresh(d => d.Wait = false));

        result.Succeeded.Should().BeNull();
        result.RunId.Should().Be("req-3");
        _api.Requests.Should().NotContain(r => r.Path.Contains("$top", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Refresh_ByIds_LooksUpTheNamesForTheAssetKey()
    {
        var refreshes = $"groups/{_workspaceId}/datasets/{_datasetId}/refreshes";

        _api.Answer($"POST {refreshes}", HttpStatusCode.Accepted, (string)null);
        _api.Headers[$"POST {refreshes}"] = new() { ["RequestId"] = "req-4" };

        var result = await RefreshAsync(Refresh(d => { d.Workspace = _workspaceId; d.Dataset = _datasetId; d.Wait = false; }));

        result.Details["workspace"].Should().Be("Sales BI");
        result.Details["dataset"].Should().Be("Sales Model");
        result.Details["assetKey"].Should().Be("powerbi.sales_bi.sales_model");
        _api.Requests.Should().NotContain(r => r.Path.Contains("name eq", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Refresh_UnknownWorkspaceName_FailsPermanentlyBeforeStarting()
    {
        _api.Answer("GET groups?$filter=name eq 'Nope'", """{ "value": [] }""");

        var act = () => RefreshAsync(Refresh(d => d.Workspace = "Nope"));

        (await act.Should().ThrowAsync<PermanentJobException>()).Which.Message.Should().Contain("Workspace 'Nope' was not found");
        _api.Requests.Should().NotContain(r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task Refresh_UnknownDatasetName_FailsPermanently()
    {
        var act = () => RefreshAsync(Refresh(d => d.Dataset = "Finance"));

        (await act.Should().ThrowAsync<PermanentJobException>()).Which.Message.Should().Contain("Semantic model 'Finance' was not found");
    }

    [Fact]
    public async Task Refresh_Forbidden_FailsPermanentlyWithAHint()
    {
        var refreshes = $"groups/{_workspaceId}/datasets/{_datasetId}/refreshes";

        _api.Answer($"POST {refreshes}", HttpStatusCode.Forbidden, """{ "error": { "code": "Unauthorized" } }""");

        var act = () => RefreshAsync(Refresh());

        (await act.Should().ThrowAsync<PermanentJobException>()).Which.Message.Should().Contain("403").And.Contain("role in the workspace");
    }

    #endregion

    #region Dataflow refresh

    [Fact]
    public async Task Dataflow_FollowsTheNewTransactionUntilItSucceeds()
    {
        var dataflow = $"groups/{_workspaceId}/dataflows/{_dataflowId}";

        _api.Answer($"GET {dataflow}/transactions",
            """{ "value": [ { "id": "t0", "status": "Success", "startTime": "2026-12-20T08:00:00Z" } ] }""",
            """{ "value": [ { "id": "t1", "refreshType": "OnDemand", "status": "InProgress", "startTime": "2026-12-21T08:00:00Z" }, { "id": "t0", "status": "Success" } ] }""",
            """{ "value": [ { "id": "t1", "refreshType": "OnDemand", "status": "Success", "startTime": "2026-12-21T08:00:00Z", "endTime": "2026-12-21T08:02:00Z" }, { "id": "t0", "status": "Success" } ] }""");
        _api.Answer($"POST {dataflow}/refreshes", (string)null);

        var result = await new PowerBiDataflowRefreshJob(Factory(), Wrap(), new FakeTokens())
            .ExecuteAsync(Context(new PowerBiDataflowRefreshJobData { ConnectionName = "Prod", Workspace = "Sales BI", Dataflow = "Staging Flow", PollIntervalSeconds = 1 }).Object);

        JsonNode.Parse(_api.Requests.Single(r => r.Method == HttpMethod.Post).Body)!["notifyOption"]!.GetValue<string>().Should().Be("NoNotification");
        result.Succeeded.Should().BeTrue();
        result.RunId.Should().Be("t1");
        result.State.Should().Be("Success");
        result.Details["endTime"].Should().Be("2026-12-21T08:02:00Z");
        result.Details["assetKey"].Should().Be("powerbi.sales_bi.staging_flow");
    }

    [Fact]
    public async Task Dataflow_FailedTransaction_FailsTheJob()
    {
        var dataflow = $"groups/{_workspaceId}/dataflows/{_dataflowId}";

        _api.Answer($"GET {dataflow}/transactions",
            """{ "value": [] }""",
            """{ "value": [ { "id": "t1", "status": "Failed" } ] }""");
        _api.Answer($"POST {dataflow}/refreshes", (string)null);

        var act = () => new PowerBiDataflowRefreshJob(Factory(), Wrap(), new FakeTokens())
            .ExecuteAsync(Context(new PowerBiDataflowRefreshJobData { ConnectionName = "Prod", Workspace = "Sales BI", Dataflow = _dataflowId, PollIntervalSeconds = 1 }).Object);

        (await act.Should().ThrowAsync<RemoteRunFailedException>()).Which.Message.Should().Contain("Failed");
    }

    #endregion

    #region DAX query

    private Task<CloudJobResult> DaxAsync(PowerBiExecuteDaxQueryJobData data)
        => new PowerBiExecuteDaxQueryJob(Factory(), Wrap(), new FakeTokens()).ExecuteAsync(Context(data).Object);

    [Fact]
    public async Task Dax_ReturnsTheRowsWithShortColumnNames()
    {
        _api.Answer($"POST groups/{_workspaceId}/datasets/{_datasetId}/executeQueries",
            """{ "results": [ { "tables": [ { "rows": [ { "Date[Year]": 2025, "[Sales]": 1250.5, "Region[Name]": "EU" }, { "Date[Year]": 2026, "[Sales]": null, "Region[Name]": "US" } ] } ] } ] }""");

        var result = await DaxAsync(new PowerBiExecuteDaxQueryJobData { ConnectionName = "Prod", Workspace = "Sales BI", Dataset = "Sales Model", Query = "EVALUATE Sales", ImpersonatedUserName = "ana@contoso.com" });

        var body = JsonNode.Parse(_api.Requests.Single(r => r.Method == HttpMethod.Post).Body)!;
        body["queries"]![0]!["query"]!.GetValue<string>().Should().Be("EVALUATE Sales");
        body["serializerSettings"]!["includeNulls"]!.GetValue<bool>().Should().BeTrue();
        body["impersonatedUserName"]!.GetValue<string>().Should().Be("ana@contoso.com");

        var rows = result.Output.Should().BeOfType<List<Dictionary<string, object>>>().Subject;
        rows.Should().HaveCount(2);
        rows[0]["Year"].Should().Be(2025L);
        rows[0]["Sales"].Should().Be(1250.5m);
        rows[0]["Name"].Should().Be("EU");
        rows[1]["Sales"].Should().BeNull();
        result.Details["rowCount"].Should().Be(2);
        result.Details["columns"].Should().BeEquivalentTo(new List<string> { "Year", "Sales", "Name" });
    }

    [Fact]
    public async Task Dax_CutsTheRowsToMaxRows()
    {
        _api.Answer($"POST groups/{_workspaceId}/datasets/{_datasetId}/executeQueries",
            """{ "results": [ { "tables": [ { "rows": [ { "[n]": 1 }, { "[n]": 2 }, { "[n]": 3 } ] } ] } ] }""");

        var result = await DaxAsync(new PowerBiExecuteDaxQueryJobData { ConnectionName = "Prod", Workspace = "Sales BI", Dataset = "Sales Model", Query = "EVALUATE x", MaxRows = 2 });

        result.Output.Should().BeOfType<List<Dictionary<string, object>>>().Which.Should().HaveCount(2);
        result.OutputTruncated.Should().BeTrue();
    }

    [Fact]
    public async Task Dax_QueryError_FailsPermanentlyWithTheDetail()
    {
        _api.Answer($"POST groups/{_workspaceId}/datasets/{_datasetId}/executeQueries", HttpStatusCode.OK,
            """{ "error": { "code": "DatasetExecuteQueriesError", "pbi.error": { "code": "DatasetExecuteQueriesError", "details": [ { "code": "DetailsMessage", "detail": { "type": 1, "value": "Query (1, 10) Cannot find table 'Salez'." } } ] } } }""");

        var act = () => DaxAsync(new PowerBiExecuteDaxQueryJobData { ConnectionName = "Prod", Workspace = "Sales BI", Dataset = "Sales Model", Query = "EVALUATE Salez" });

        (await act.Should().ThrowAsync<PermanentJobException>()).Which.Message.Should().Contain("Cannot find table 'Salez'");
    }

    #endregion

    #region Report export

    [Fact]
    public async Task Export_WaitsForTheExportAndStoresTheFile()
    {
        var report = $"groups/{_workspaceId}/reports/{_reportId}";
        string uploadedName = null;
        string uploadedText = null;

        _files.SetupGet(f => f.IsAvailable).Returns(true);
        _files.Setup(f => f.UploadAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<FileUploadOptions>(), It.IsAny<CancellationToken>()))
              .Returns(async (Stream content, string name, string contentType, FileUploadOptions _, CancellationToken ct) =>
              {
                  uploadedName = name;
                  uploadedText = await new StreamReader(content).ReadToEndAsync(ct);

                  return new FulowFile { Ref = $"fulow://p/occ/1/{name}", Name = name, Size = 7, ContentType = contentType };
              });

        _api.Answer($"POST {report}/ExportTo", HttpStatusCode.Accepted, """{ "id": "exp-1", "status": "NotStarted" }""");
        _api.Answer($"GET {report}/exports/exp-1",
            """{ "id": "exp-1", "status": "Running", "percentComplete": 40 }""",
            """{ "id": "exp-1", "status": "Succeeded", "percentComplete": 100, "reportName": "Sales Report", "resourceFileExtension": ".pdf" }""");
        _api.Answer($"GET {report}/exports/exp-1/file", "%PDF-1.7");

        var result = await new PowerBiExportReportJob(Factory(), Wrap(), new FakeTokens())
            .ExecuteAsync(Context(new PowerBiExportReportJobData
            {
                ConnectionName = "Prod",
                Workspace = "Sales BI",
                Report = "Sales Report",
                Format = PowerBiExportFormat.PDF,
                Pages = ["ReportSection2"],
                Filter = "Store/Territory eq 'NC'",
                PollIntervalSeconds = 1
            }).Object);

        var body = JsonNode.Parse(_api.Requests.Single(r => r.Method == HttpMethod.Post).Body)!;
        body["format"]!.GetValue<string>().Should().Be("PDF");
        body["powerBIReportConfiguration"]!["pages"]![0]!["pageName"]!.GetValue<string>().Should().Be("ReportSection2");
        body["powerBIReportConfiguration"]!["reportLevelFilters"]![0]!["filter"]!.GetValue<string>().Should().Be("Store/Territory eq 'NC'");

        uploadedName.Should().Be("Sales Report.pdf");
        uploadedText.Should().Be("%PDF-1.7");
        result.Succeeded.Should().BeTrue();
        result.RunId.Should().Be("exp-1");
        result.Details["file"].Should().Be("fulow://p/occ/1/Sales Report.pdf");
        _logs.Should().Contain(l => l.Contains("40%", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Export_PaginatedReport_SendsItsParameters()
    {
        var report = $"groups/{_workspaceId}/reports/{_paginatedId}";

        _files.SetupGet(f => f.IsAvailable).Returns(true);
        _api.Answer($"POST {report}/ExportTo", HttpStatusCode.Accepted, """{ "id": "exp-2" }""");

        var result = await new PowerBiExportReportJob(Factory(), Wrap(), new FakeTokens())
            .ExecuteAsync(Context(new PowerBiExportReportJobData
            {
                ConnectionName = "Prod",
                Workspace = "Sales BI",
                Report = "Invoices",
                Format = PowerBiExportFormat.XLSX,
                Parameters = new() { ["Year"] = "2026" },
                Wait = false
            }).Object);

        var body = JsonNode.Parse(_api.Requests.Single(r => r.Method == HttpMethod.Post).Body)!;
        body["format"]!.GetValue<string>().Should().Be("XLSX");
        body["paginatedReportConfiguration"]!["parameterValues"]![0]!["name"]!.GetValue<string>().Should().Be("Year");
        result.Details["reportType"].Should().Be("PaginatedReport");
        result.RunId.Should().Be("exp-2");
    }

    [Fact]
    public async Task Export_PowerBiReportToExcel_FailsPermanently()
    {
        _files.SetupGet(f => f.IsAvailable).Returns(true);

        var act = () => new PowerBiExportReportJob(Factory(), Wrap(), new FakeTokens())
            .ExecuteAsync(Context(new PowerBiExportReportJobData { ConnectionName = "Prod", Workspace = "Sales BI", Report = "Sales Report", Format = PowerBiExportFormat.XLSX }).Object);

        (await act.Should().ThrowAsync<PermanentJobException>()).Which.Message.Should().Contain("paginated");
        _api.Requests.Should().NotContain(r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task Export_WithoutFiles_FailsBeforeStarting()
    {
        _files.SetupGet(f => f.IsAvailable).Returns(false);

        var act = () => new PowerBiExportReportJob(Factory(), Wrap(), new FakeTokens())
            .ExecuteAsync(Context(new PowerBiExportReportJobData { ConnectionName = "Prod", Workspace = "Sales BI", Report = "Sales Report" }).Object);

        (await act.Should().ThrowAsync<PermanentJobException>()).Which.Message.Should().Contain("Fulow Files");
        _api.Requests.Should().BeEmpty();
    }

    #endregion

    #region Refresh history

    [Fact]
    public async Task History_ReturnsTheRefreshesAndFailsOnAFailedNewestOneWhenAsked()
    {
        _api.Answer($"GET groups/{_workspaceId}/datasets/{_datasetId}/refreshes?$top=5",
            """{ "value": [ { "requestId": "r2", "refreshType": "Scheduled", "status": "Failed", "serviceExceptionJson": "{\"errorCode\":\"Timeout\"}" }, { "requestId": "r1", "status": "Completed" } ] }""");

        var data = new PowerBiRefreshHistoryJobData { ConnectionName = "Prod", Workspace = "Sales BI", Dataset = "Sales Model", Top = 5 };
        var job = new PowerBiRefreshHistoryJob(Factory(), Wrap(), new FakeTokens());

        var result = await job.ExecuteAsync(Context(data).Object);

        result.Output.Should().BeOfType<List<Dictionary<string, object>>>().Which.Should().HaveCount(2);
        result.Succeeded.Should().BeFalse();
        result.Details["lastStatus"].Should().Be("Failed");

        data.FailOnLastFailed = true;

        (await ((Func<Task>)(() => job.ExecuteAsync(Context(data).Object))).Should().ThrowAsync<RemoteRunFailedException>()).Which.Message.Should().Contain("Timeout");
    }

    #endregion

    #region Mapping

    [Theory]
    [InlineData("Unknown", RunPhase.Running)]
    [InlineData("NotStarted", RunPhase.Running)]
    [InlineData("InProgress", RunPhase.Running)]
    [InlineData("Completed", RunPhase.Succeeded)]
    [InlineData("Failed", RunPhase.Failed)]
    [InlineData("TimedOut", RunPhase.Failed)]
    [InlineData("Disabled", RunPhase.Failed)]
    [InlineData("Cancelled", RunPhase.Failed)]
    public void RefreshPhase_MapsEveryStatus(string status, RunPhase expected) => PowerBiMapping.RefreshPhase(status).Should().Be(expected);

    [Theory]
    [InlineData("Sales BI", "sales_bi")]
    [InlineData("Satış Raporu", "satis_raporu")]
    [InlineData("  Finance / 2026 (EU) ", "finance_2026_eu")]
    [InlineData("my-model_v2", "my-model_v2")]
    [InlineData("!!!", "unnamed")]
    public void AssetPart_MakesAValidKeyPart(string name, string expected) => PowerBiMapping.AssetPart(name).Should().Be(expected);

    [Theory]
    [InlineData("Sales[Amount]", "Amount")]
    [InlineData("'Sales Data'[Amount]", "Amount")]
    [InlineData("[Total]", "Total")]
    [InlineData("Plain", "Plain")]
    public void ShortColumnName_DropsTheTable(string name, string expected) => PowerBiMapping.ShortColumnName(name).Should().Be(expected);

    [Fact]
    public void RefreshBody_RejectsAnObjectWithoutTable()
    {
        var act = () => PowerBiMapping.RefreshBody(new PowerBiDatasetRefreshJobData { Objects = [new PowerBiRefreshObject { Partition = "p" }] });

        act.Should().Throw<PermanentJobException>();
    }

    [Fact]
    public void ExportFileName_KeepsAGivenExtensionAndAddsAMissingOne()
    {
        PowerBiMapping.ExportFileName("daily.pdf", "Sales", PowerBiExportFormat.PDF, null).Should().Be("daily.pdf");
        PowerBiMapping.ExportFileName("daily", "Sales", PowerBiExportFormat.PPTX, null).Should().Be("daily.pptx");
        PowerBiMapping.ExportFileName(null, "Sales/EU", PowerBiExportFormat.IMAGE, null).Should().Be("Sales_EU.tiff");
        PowerBiMapping.ExportFileName(null, "Sales", PowerBiExportFormat.PNG, "zip").Should().Be("Sales.zip");
    }

    [Fact]
    public void Options_PowerBiConnectionWithSecretNeedsTenantAndClient()
    {
        var options = new CloudJobsWorkerOptions { PowerBi = new() { ["Prod"] = new PowerBiConnection { ClientSecret = "s" } } };

        options.Validate().Should().ContainSingle().Which.Should().Contain("PowerBi:Prod");
    }

    #endregion
}
