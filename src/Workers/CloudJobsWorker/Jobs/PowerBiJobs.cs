using CloudJobsWorker.Options;
using CloudJobsWorker.Services;
using Microsoft.Extensions.Options;
using Milvasoft.Fulow.Sdk.Worker.Abstractions;
using Milvasoft.Fulow.Sdk.Worker.Exceptions;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CloudJobsWorker.Jobs;

/// <summary>
/// Refreshes a Power BI semantic model (dataset) and waits until the refresh ends. A failed, cancelled or timed-out refresh
/// fails the job with Power BI's error messages. With any enhanced refresh option (tables and partitions, commit mode,
/// parallelism) the enhanced refresh API is used, which can also be stopped when the job is cancelled or times out.
/// </summary>
public class PowerBiDatasetRefreshJob(IHttpClientFactory httpClientFactory, IOptions<CloudJobsWorkerOptions> options, IPowerBiTokenSource tokenSource)
    : IAsyncJobWithResult<PowerBiDatasetRefreshJobData, CloudJobResult>
{
    private static readonly TimeSpan _clockSkew = TimeSpan.FromMinutes(2);

    private readonly CloudJobsWorkerOptions _options = options.Value;

    /// <inheritdoc/>
    public async Task<CloudJobResult> ExecuteAsync(IJobContext context)
    {
        var data = context.GetRequiredData<PowerBiDatasetRefreshJobData>();

        if (string.IsNullOrWhiteSpace(data.Dataset))
            throw new PermanentJobException("Dataset is required.");

        var settings = CloudJobMapping.PollSettingsFor(data, _options);
        var body = PowerBiMapping.RefreshBody(data);
        var enhanced = PowerBiMapping.IsEnhanced(data);
        var client = PowerBiClient.Create(data, _options, httpClientFactory, tokenSource);
        var ct = context.CancellationToken;
        var stopwatch = Stopwatch.StartNew();

        var workspace = await client.WorkspaceAsync(data.Workspace, ct);
        var dataset = await client.ItemAsync(workspace.Id, PowerBiItemKind.Dataset, data.Dataset, ct);
        var datasetPath = $"groups/{workspace.Id}/datasets/{dataset.Id}";
        var requestedAt = DateTimeOffset.UtcNow;

        var started = await client.SendAsync(HttpMethod.Post, $"{datasetPath}/refreshes", body, ct);
        var refreshId = (enhanced ? PowerBiMapping.IdFromLocation(started.Location) : null) ?? started.RequestId;

        context.LogInformation($"Started {(enhanced ? "an enhanced" : "a")} refresh of semantic model '{dataset.Name}' in workspace '{workspace.Name}'{(refreshId == null ? "" : $": {refreshId}")}");

        var assetKey = PowerBiMapping.AssetKey(workspace.Name, dataset.Name);
        var result = new CloudJobResult { Provider = "PowerBI", Operation = "DatasetRefresh", RunId = refreshId, State = "NotStarted", Waited = data.Wait };

        result.Details["workspaceId"] = workspace.Id;
        result.Details["workspace"] = workspace.Name;
        result.Details["datasetId"] = dataset.Id;
        result.Details["dataset"] = dataset.Name;
        result.Details["enhanced"] = enhanced;
        result.Details["assetKey"] = assetKey;

        if (!data.Wait)
        {
            result.DurationMs = stopwatch.ElapsedMilliseconds;
            return result;
        }

        if (enhanced && refreshId == null)
            throw new InvalidOperationException("Power BI did not return the id of the enhanced refresh.");

        var final = await RunPoller.WaitAsync($"Refresh of '{dataset.Name}'",
            async token =>
            {
                JsonNode refresh;

                if (enhanced)
                {
                    refresh = (await client.SendAsync(HttpMethod.Get, $"{datasetPath}/refreshes/{Uri.EscapeDataString(refreshId)}", null, token)).Body;
                }
                else
                {
                    var history = (await client.SendAsync(HttpMethod.Get, $"{datasetPath}/refreshes?$top=20", null, token)).Body;

                    refresh = PowerBiRefreshes.Find(history?["value"] as JsonArray, refreshId, requestedAt - _clockSkew);

                    if (refresh == null)
                        return new RunStatus(RunPhase.Running, "NotStarted");

                    refreshId ??= CloudJobMapping.Text(refresh["requestId"]);
                }

                var status = CloudJobMapping.Text(refresh?["status"]) ?? "Unknown";
                var phase = PowerBiMapping.RefreshPhase(status);

                // The history calls a running refresh Unknown; say what it is.
                var state = phase == RunPhase.Running && string.Equals(status, "Unknown", StringComparison.OrdinalIgnoreCase) ? "InProgress" : status;

                return new RunStatus(phase, state, phase == RunPhase.Failed ? PowerBiMapping.RefreshFailure(refresh) : CloudJobMapping.Text(refresh?["extendedStatus"]), PowerBiMapping.RefreshDetails(refresh));
            },
            settings,
            m => context.LogInformation(m),
            m => context.LogWarning(m),
            enhanced ? token => client.SendAsync(HttpMethod.Delete, $"{datasetPath}/refreshes/{Uri.EscapeDataString(refreshId)}", null, token) : null,
            ct);

        result.RunId = refreshId;
        result.State = final.State;
        result.Succeeded = true;
        result.DurationMs = stopwatch.ElapsedMilliseconds;

        foreach (var (key, value) in final.Details ?? new Dictionary<string, object>())
            result.Details[key] = value;

        if (result.Details.TryGetValue("warnings", out var warnings) && warnings is List<string> { Count: > 0 } list)
            context.LogWarning($"The refresh finished with warnings: {string.Join("; ", list)}");

        return result;
    }
}

/// <summary>
/// Refreshes a Power BI dataflow (Gen1) and waits until its refresh transaction ends.
/// </summary>
public class PowerBiDataflowRefreshJob(IHttpClientFactory httpClientFactory, IOptions<CloudJobsWorkerOptions> options, IPowerBiTokenSource tokenSource)
    : IAsyncJobWithResult<PowerBiDataflowRefreshJobData, CloudJobResult>
{
    private readonly CloudJobsWorkerOptions _options = options.Value;

    /// <inheritdoc/>
    public async Task<CloudJobResult> ExecuteAsync(IJobContext context)
    {
        var data = context.GetRequiredData<PowerBiDataflowRefreshJobData>();

        if (string.IsNullOrWhiteSpace(data.Dataflow))
            throw new PermanentJobException("Dataflow is required.");

        var settings = CloudJobMapping.PollSettingsFor(data, _options);
        var client = PowerBiClient.Create(data, _options, httpClientFactory, tokenSource);
        var ct = context.CancellationToken;
        var stopwatch = Stopwatch.StartNew();

        var workspace = await client.WorkspaceAsync(data.Workspace, ct);
        var dataflow = await client.ItemAsync(workspace.Id, PowerBiItemKind.Dataflow, data.Dataflow, ct);
        var dataflowPath = $"groups/{workspace.Id}/dataflows/{dataflow.Id}";

        // The refresh call returns no id: the new transaction is the one that was not there before.
        var before = PowerBiRefreshes.TransactionIds((await client.SendAsync(HttpMethod.Get, $"{dataflowPath}/transactions", null, ct)).Body);

        await client.SendAsync(HttpMethod.Post, $"{dataflowPath}/refreshes", new JsonObject { ["notifyOption"] = "NoNotification" }, ct);

        context.LogInformation($"Started a refresh of dataflow '{dataflow.Name}' in workspace '{workspace.Name}'");

        var result = new CloudJobResult { Provider = "PowerBI", Operation = "DataflowRefresh", State = "NotStarted", Waited = data.Wait };

        result.Details["workspaceId"] = workspace.Id;
        result.Details["workspace"] = workspace.Name;
        result.Details["dataflowId"] = dataflow.Id;
        result.Details["dataflow"] = dataflow.Name;
        result.Details["assetKey"] = PowerBiMapping.AssetKey(workspace.Name, dataflow.Name);

        if (!data.Wait)
        {
            result.DurationMs = stopwatch.ElapsedMilliseconds;
            return result;
        }

        string transactionId = null;

        var final = await RunPoller.WaitAsync($"Refresh of dataflow '{dataflow.Name}'",
            async token =>
            {
                var transactions = (await client.SendAsync(HttpMethod.Get, $"{dataflowPath}/transactions", null, token)).Body;
                var transaction = PowerBiRefreshes.NewTransaction(transactions, before);

                if (transaction == null)
                    return new RunStatus(RunPhase.Running, "NotStarted");

                transactionId = CloudJobMapping.Text(transaction["id"]);

                var status = CloudJobMapping.Text(transaction["status"]) ?? "Unknown";
                var phase = PowerBiMapping.DataflowPhase(status);

                return new RunStatus(phase, status, phase == RunPhase.Failed ? "the dataflow refresh failed; its refresh history in Power BI has the details" : null, new Dictionary<string, object>
                {
                    ["transactionId"] = transactionId,
                    ["refreshType"] = CloudJobMapping.Text(transaction["refreshType"]),
                    ["startTime"] = CloudJobMapping.Text(transaction["startTime"]),
                    ["endTime"] = CloudJobMapping.Text(transaction["endTime"])
                });
            },
            settings,
            m => context.LogInformation(m),
            m => context.LogWarning(m),
            async token =>
            {
                if (transactionId == null)
                    throw new InvalidOperationException("the refresh transaction is not known yet");

                await client.SendAsync(HttpMethod.Post, $"groups/{workspace.Id}/dataflows/transactions/{Uri.EscapeDataString(transactionId)}/cancel", null, token);
            },
            ct);

        result.RunId = transactionId;
        result.State = final.State;
        result.Succeeded = true;
        result.DurationMs = stopwatch.ElapsedMilliseconds;

        foreach (var (key, value) in final.Details ?? new Dictionary<string, object>())
            result.Details[key] = value;

        return result;
    }
}

/// <summary>
/// Runs a DAX query against a Power BI semantic model (executeQueries) and returns its rows, so later steps, the table view
/// and quality checks can use them.
/// </summary>
public class PowerBiExecuteDaxQueryJob(IHttpClientFactory httpClientFactory, IOptions<CloudJobsWorkerOptions> options, IPowerBiTokenSource tokenSource)
    : IAsyncJobWithResult<PowerBiExecuteDaxQueryJobData, CloudJobResult>
{
    private readonly CloudJobsWorkerOptions _options = options.Value;

    /// <inheritdoc/>
    public async Task<CloudJobResult> ExecuteAsync(IJobContext context)
    {
        var data = context.GetRequiredData<PowerBiExecuteDaxQueryJobData>();

        if (string.IsNullOrWhiteSpace(data.Query))
            throw new PermanentJobException("Query is required.");

        if (string.IsNullOrWhiteSpace(data.Dataset))
            throw new PermanentJobException("Dataset is required.");

        var client = PowerBiClient.Create(data, _options, httpClientFactory, tokenSource);
        var ct = context.CancellationToken;
        var stopwatch = Stopwatch.StartNew();

        var workspace = await client.WorkspaceAsync(data.Workspace, ct);
        var dataset = await client.ItemAsync(workspace.Id, PowerBiItemKind.Dataset, data.Dataset, ct);

        context.LogInformation($"Running a DAX query on semantic model '{dataset.Name}' in workspace '{workspace.Name}'");

        var answer = await client.SendAsync(HttpMethod.Post, $"groups/{workspace.Id}/datasets/{dataset.Id}/executeQueries",
                                            PowerBiMapping.DaxBody(data.Query, data.IncludeNulls, data.ImpersonatedUserName), ct);

        var (rows, truncated) = PowerBiMapping.DaxRows(answer.Body, Math.Min(Math.Max(1, data.MaxRows), _options.MaxDaxRows), data.ShortColumnNames);

        // The rows go into the job result: keep them under the worker's result size.
        while (rows.Count > 0 && JsonSerializer.SerializeToUtf8Bytes(rows).Length > _options.MaxResultBytes)
        {
            rows.RemoveRange(rows.Count / 2, rows.Count - rows.Count / 2);
            truncated = true;
        }

        context.LogInformation($"The query returned {rows.Count} row(s){(truncated ? " (cut to the limit)" : "")} in {stopwatch.ElapsedMilliseconds} ms");

        var result = new CloudJobResult
        {
            Provider = "PowerBI",
            Operation = "ExecuteDaxQuery",
            State = "Succeeded",
            Waited = true,
            Succeeded = true,
            DurationMs = stopwatch.ElapsedMilliseconds,
            Output = rows,
            OutputTruncated = truncated
        };

        result.Details["workspaceId"] = workspace.Id;
        result.Details["workspace"] = workspace.Name;
        result.Details["datasetId"] = dataset.Id;
        result.Details["dataset"] = dataset.Name;
        result.Details["rowCount"] = rows.Count;
        result.Details["columns"] = rows.Count == 0 ? new List<string>() : rows[0].Keys.ToList();

        return result;
    }
}

/// <summary>
/// Exports a Power BI report (PDF, PPTX, PNG) or a paginated report (also XLSX, DOCX, CSV and more) to a file, waits for the
/// export and stores the file as a file of the run.
/// </summary>
public class PowerBiExportReportJob(IHttpClientFactory httpClientFactory, IOptions<CloudJobsWorkerOptions> options, IPowerBiTokenSource tokenSource)
    : IAsyncJobWithResult<PowerBiExportReportJobData, CloudJobResult>
{
    private readonly CloudJobsWorkerOptions _options = options.Value;

    /// <inheritdoc/>
    public async Task<CloudJobResult> ExecuteAsync(IJobContext context)
    {
        var data = context.GetRequiredData<PowerBiExportReportJobData>();

        if (string.IsNullOrWhiteSpace(data.Report))
            throw new PermanentJobException("Report is required.");

        if (data.Wait && !context.Files.IsAvailable)
            throw new PermanentJobException("Storing the exported file needs Fulow Files, which this worker is not set up for (Worker:Files:ApiBaseUrl and ApiKey, or the HTTP/gRPC transport).");

        var settings = CloudJobMapping.PollSettingsFor(data, _options);
        var client = PowerBiClient.Create(data, _options, httpClientFactory, tokenSource);
        var ct = context.CancellationToken;
        var stopwatch = Stopwatch.StartNew();

        var workspace = await client.WorkspaceAsync(data.Workspace, ct);
        var report = await client.ItemAsync(workspace.Id, PowerBiItemKind.Report, data.Report, ct);
        var paginated = string.Equals(report.Type, "PaginatedReport", StringComparison.OrdinalIgnoreCase);
        var reportPath = $"groups/{workspace.Id}/reports/{report.Id}";
        var body = PowerBiMapping.ExportBody(data, paginated);

        var started = await client.SendAsync(HttpMethod.Post, $"{reportPath}/ExportTo", body, ct);
        var exportId = CloudJobMapping.Text(started.Body?["id"]) ?? throw new InvalidOperationException("Power BI did not return the id of the export.");

        context.LogInformation($"Started exporting {(paginated ? "paginated report" : "report")} '{report.Name}' to {data.Format}: export {exportId}");

        var result = new CloudJobResult { Provider = "PowerBI", Operation = "ExportReport", RunId = exportId, State = "NotStarted", Waited = data.Wait };

        result.Details["workspaceId"] = workspace.Id;
        result.Details["workspace"] = workspace.Name;
        result.Details["reportId"] = report.Id;
        result.Details["report"] = report.Name;
        result.Details["reportType"] = report.Type;
        result.Details["format"] = data.Format.ToString();

        if (!data.Wait)
        {
            result.DurationMs = stopwatch.ElapsedMilliseconds;
            return result;
        }

        JsonNode export = null;

        // Power BI has no call that stops an export; it ends on its own.
        var final = await RunPoller.WaitAsync($"Export of '{report.Name}'",
            async token =>
            {
                export = (await client.SendAsync(HttpMethod.Get, $"{reportPath}/exports/{Uri.EscapeDataString(exportId)}", null, token)).Body;

                var status = CloudJobMapping.Text(export?["status"]) ?? "Undefined";
                var phase = PowerBiMapping.ExportPhase(status);
                var percent = CloudJobMapping.Number(export?["percentComplete"]);
                var message = phase == RunPhase.Failed
                    ? CloudJobMapping.Text(export?["error"]?["message"]) ?? CloudJobMapping.Text(export?["error"]) ?? "the export failed"
                    : percent == null ? null : $"{percent}%";

                return new RunStatus(phase, status, message);
            },
            settings,
            m => context.LogInformation(m),
            m => context.LogWarning(m),
            null,
            ct);

        var fileName = PowerBiMapping.ExportFileName(data.FileName, CloudJobMapping.Text(export?["reportName"]) ?? report.Name, data.Format, CloudJobMapping.Text(export?["resourceFileExtension"]));

        await using var content = await client.DownloadAsync($"{reportPath}/exports/{Uri.EscapeDataString(exportId)}/file", ct);

        var file = await context.Files.UploadAsync(content, fileName, PowerBiMapping.ContentType(fileName), new FileUploadOptions { RetentionDays = data.RetentionDays }, ct);

        context.LogInformation($"Stored {fileName} ({file.Size} bytes) as {file.Ref}");

        result.State = final.State;
        result.Succeeded = true;
        result.DurationMs = stopwatch.ElapsedMilliseconds;
        result.Output = new Dictionary<string, object>
        {
            ["file"] = file.Ref,
            ["name"] = file.Name,
            ["size"] = file.Size,
            ["contentType"] = file.ContentType
        };
        result.Details["file"] = file.Ref;

        return result;
    }
}

/// <summary>
/// Reads the refresh history of a Power BI semantic model, newest first.
/// </summary>
public class PowerBiRefreshHistoryJob(IHttpClientFactory httpClientFactory, IOptions<CloudJobsWorkerOptions> options, IPowerBiTokenSource tokenSource)
    : IAsyncJobWithResult<PowerBiRefreshHistoryJobData, CloudJobResult>
{
    private readonly CloudJobsWorkerOptions _options = options.Value;

    /// <inheritdoc/>
    public async Task<CloudJobResult> ExecuteAsync(IJobContext context)
    {
        var data = context.GetRequiredData<PowerBiRefreshHistoryJobData>();

        if (string.IsNullOrWhiteSpace(data.Dataset))
            throw new PermanentJobException("Dataset is required.");

        var client = PowerBiClient.Create(data, _options, httpClientFactory, tokenSource);
        var ct = context.CancellationToken;
        var stopwatch = Stopwatch.StartNew();

        var workspace = await client.WorkspaceAsync(data.Workspace, ct);
        var dataset = await client.ItemAsync(workspace.Id, PowerBiItemKind.Dataset, data.Dataset, ct);
        var top = Math.Clamp(data.Top, 1, 100);
        var history = (await client.SendAsync(HttpMethod.Get, $"groups/{workspace.Id}/datasets/{dataset.Id}/refreshes?$top={top.ToString(CultureInfo.InvariantCulture)}", null, ct)).Body;
        var entries = (history?["value"] as JsonArray ?? []).Select(PowerBiMapping.HistoryEntry).ToList();
        var last = entries.FirstOrDefault();
        var lastStatus = last?["status"] as string;

        context.LogInformation($"Semantic model '{dataset.Name}': {entries.Count} refresh(es); the newest is {lastStatus ?? "none"}");

        if (data.FailOnLastFailed && last != null && PowerBiMapping.RefreshPhase(lastStatus) == RunPhase.Failed)
            throw new RemoteRunFailedException($"The newest refresh of '{dataset.Name}'", new RunStatus(RunPhase.Failed, lastStatus, last["error"] as string));

        var result = new CloudJobResult
        {
            Provider = "PowerBI",
            Operation = "RefreshHistory",
            RunId = last?["requestId"] as string,
            State = lastStatus,
            Waited = false,
            Succeeded = last == null ? null : PowerBiMapping.RefreshPhase(lastStatus) switch { RunPhase.Succeeded => true, RunPhase.Failed => false, _ => null },
            DurationMs = stopwatch.ElapsedMilliseconds,
            Output = entries
        };

        result.Details["workspaceId"] = workspace.Id;
        result.Details["workspace"] = workspace.Name;
        result.Details["datasetId"] = dataset.Id;
        result.Details["dataset"] = dataset.Name;
        result.Details["lastStatus"] = lastStatus;
        result.Details["lastEndTime"] = last?["endTime"];

        return result;
    }
}

/// <summary>
/// Finding a refresh in the lists Power BI returns.
/// </summary>
public static class PowerBiRefreshes
{
    /// <summary>
    /// The refresh with <paramref name="requestId"/>; without an id, the oldest one that started after <paramref name="after"/>.
    /// </summary>
    public static JsonNode Find(JsonArray refreshes, string requestId, DateTimeOffset after)
    {
        if (refreshes == null)
            return null;

        if (!string.IsNullOrWhiteSpace(requestId))
            return refreshes.FirstOrDefault(r => string.Equals(CloudJobMapping.Text(r?["requestId"]), requestId, StringComparison.OrdinalIgnoreCase));

        return refreshes.Where(r => DateTimeOffset.TryParse(CloudJobMapping.Text(r?["startTime"]), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var start) && start >= after)
                        .LastOrDefault();
    }

    /// <summary>The ids of a dataflow's transactions.</summary>
    public static HashSet<string> TransactionIds(JsonObject transactions)
        => (transactions?["value"] as JsonArray ?? []).Select(t => CloudJobMapping.Text(t?["id"])).Where(id => id != null).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>The transaction that is not among <paramref name="before"/>, the newest when there are several.</summary>
    public static JsonObject NewTransaction(JsonObject transactions, HashSet<string> before)
        => (transactions?["value"] as JsonArray ?? [])
           .OfType<JsonObject>()
           .Where(t => CloudJobMapping.Text(t["id"]) is { } id && !before.Contains(id))
           .OrderByDescending(t => DateTimeOffset.TryParse(CloudJobMapping.Text(t["startTime"]), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var start) ? start : DateTimeOffset.MinValue)
           .FirstOrDefault();
}

/// <summary>
/// Kinds of Power BI items a job names.
/// </summary>
public enum PowerBiItemKind
{
    /// <summary>Semantic model.</summary>
    Dataset,

    /// <summary>Report (Power BI or paginated).</summary>
    Report,

    /// <summary>Dataflow (Gen1).</summary>
    Dataflow
}

/// <summary>
/// A workspace or an item: its id, name and, for reports, type.
/// </summary>
public sealed record PowerBiItem(string Id, string Name, string Type = null);

/// <summary>
/// An answer of the Power BI REST API.
/// </summary>
/// <param name="Body">The JSON body, or null.</param>
/// <param name="Location">The Location header, or null.</param>
/// <param name="RequestId">The RequestId header, or null.</param>
public sealed record PowerBiAnswer(JsonObject Body, Uri Location, string RequestId);

/// <summary>
/// Bearer tokens for the Power BI REST API.
/// </summary>
public interface IPowerBiTokenSource
{
    /// <summary>
    /// A function that returns a bearer token of <paramref name="connection"/>.
    /// </summary>
    /// <exception cref="PermanentJobException">Sign-in failed (thrown by the returned function).</exception>
    Func<CancellationToken, Task<string>> For(PowerBiConnection connection);
}

/// <summary>
/// Calls of the Power BI REST API (<c>{endpoint}/v1.0/myorg/...</c>) with a connection's token.
/// </summary>
public sealed class PowerBiClient
{
    private const string _service = "Power BI";

    private readonly HttpClient _client;
    private readonly Uri _base;
    private readonly Func<CancellationToken, Task<string>> _token;

    private PowerBiClient(HttpClient client, Uri apiBase, Func<CancellationToken, Task<string>> token)
    {
        _client = client;
        _base = apiBase;
        _token = token;
    }

    /// <summary>
    /// The client of the job's connection.
    /// </summary>
    public static PowerBiClient Create(IPowerBiJobData data, CloudJobsWorkerOptions options, IHttpClientFactory httpClientFactory, IPowerBiTokenSource tokenSource)
    {
        if (string.IsNullOrWhiteSpace(data.Workspace))
            throw new PermanentJobException("Workspace is required.");

        var connection = ConnectionResolver.Resolve("Power BI", options.PowerBi, data.ConnectionName, data.Connection, options.AllowInlineConnections);
        var endpointText = string.IsNullOrWhiteSpace(connection.ApiEndpoint) ? PowerBiMapping.DefaultApiEndpoint : connection.ApiEndpoint.Trim();

        if (!Uri.TryCreate(endpointText.TrimEnd('/') + "/v1.0/myorg/", UriKind.Absolute, out var apiBase)
            || (apiBase.Scheme != Uri.UriSchemeHttps && apiBase.Scheme != Uri.UriSchemeHttp))
            throw new PermanentJobException("ApiEndpoint must be an absolute http(s) URL.");

        return new PowerBiClient(httpClientFactory.CreateClient(CloudHttp.ClientName), apiBase, tokenSource.For(connection));
    }

    /// <summary>
    /// Sends a request to <c>v1.0/myorg/{path}</c>. 4xx answers other than 408 and 429 fail the job permanently; other
    /// failures are left to retries.
    /// </summary>
    public async Task<PowerBiAnswer> SendAsync(HttpMethod method, string path, JsonObject body, CancellationToken cancellationToken)
    {
        using var request = await RequestAsync(method, path, cancellationToken);

        if (body != null)
            request.Content = JsonContent.Create(body);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(CloudHttp.RequestTimeout);

        HttpResponseMessage response;
        string text;

        try
        {
            response = await _client.SendAsync(request, timeout.Token);
            text = await response.Content.ReadAsStringAsync(timeout.Token);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"{_service} did not answer {method} {request.RequestUri!.AbsolutePath} within {CloudHttp.RequestTimeout.TotalSeconds:0} s.", ex);
        }

        using var _ = response;

        Check(response, method, request.RequestUri, text);

        JsonObject json = null;

        if (!string.IsNullOrWhiteSpace(text))
        {
            try
            {
                json = JsonNode.Parse(text) as JsonObject;
            }
            catch (JsonException)
            {
                json = null;
            }
        }

        var requestId = response.Headers.TryGetValues("RequestId", out var ids) ? ids.FirstOrDefault()
                      : response.Headers.TryGetValues("x-ms-request-id", out var msIds) ? msIds.FirstOrDefault()
                      : null;

        return new PowerBiAnswer(json, response.Headers.Location, string.IsNullOrWhiteSpace(requestId) ? null : requestId.Trim());
    }

    /// <summary>
    /// Opens a file the API returns, such as an export. Dispose the stream.
    /// </summary>
    public async Task<Stream> DownloadAsync(string path, CancellationToken cancellationToken)
    {
        using var request = await RequestAsync(HttpMethod.Get, path, cancellationToken);

        var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            using (response)
                Check(response, HttpMethod.Get, request.RequestUri, await response.Content.ReadAsStringAsync(cancellationToken));
        }

        return new ResponseStream(response, await response.Content.ReadAsStreamAsync(cancellationToken));
    }

    /// <summary>
    /// The workspace by its id or name. A name is looked up among the workspaces the identity can see.
    /// </summary>
    /// <exception cref="PermanentJobException">No such workspace, or more than one with the name.</exception>
    public async Task<PowerBiItem> WorkspaceAsync(string workspace, CancellationToken cancellationToken)
    {
        var text = workspace?.Trim();

        if (string.IsNullOrWhiteSpace(text))
            throw new PermanentJobException("Workspace is required.");

        if (PowerBiMapping.IsId(text))
        {
            // The name is only for messages and the asset key; an id that cannot be listed still works.
            try
            {
                var found = (await SendAsync(HttpMethod.Get, $"groups?$filter={Uri.EscapeDataString($"id eq {PowerBiMapping.ODataString(text)}")}", null, cancellationToken)).Body;
                var name = CloudJobMapping.Text((found?["value"] as JsonArray)?.FirstOrDefault()?["name"]);

                return new PowerBiItem(text, name ?? text);
            }
            catch (PermanentJobException)
            {
                return new PowerBiItem(text, text);
            }
        }

        var answer = (await SendAsync(HttpMethod.Get, $"groups?$filter={Uri.EscapeDataString($"name eq {PowerBiMapping.ODataString(text)}")}", null, cancellationToken)).Body;
        var matches = (answer?["value"] as JsonArray ?? []).Where(w => string.Equals(CloudJobMapping.Text(w?["name"]), text, StringComparison.OrdinalIgnoreCase)).ToList();

        return matches.Count switch
        {
            0 => throw new PermanentJobException($"Workspace '{text}' was not found, or the Power BI identity is not a member of it."),
            1 => new PowerBiItem(CloudJobMapping.Text(matches[0]?["id"]), CloudJobMapping.Text(matches[0]?["name"])),
            _ => throw new PermanentJobException($"{matches.Count} workspaces are named '{text}'; give the workspace id instead.")
        };
    }

    /// <summary>
    /// A semantic model, report or dataflow of the workspace by its id or name.
    /// </summary>
    /// <exception cref="PermanentJobException">No such item, or more than one with the name.</exception>
    public async Task<PowerBiItem> ItemAsync(string workspaceId, PowerBiItemKind kind, string item, CancellationToken cancellationToken)
    {
        var text = item?.Trim();
        var (segment, idField, label) = kind switch
        {
            PowerBiItemKind.Dataset => ("datasets", "id", "Semantic model"),
            PowerBiItemKind.Report => ("reports", "id", "Report"),
            _ => ("dataflows", "objectId", "Dataflow")
        };

        var answer = (await SendAsync(HttpMethod.Get, $"groups/{Uri.EscapeDataString(workspaceId)}/{segment}", null, cancellationToken)).Body;
        var all = (answer?["value"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var isId = PowerBiMapping.IsId(text);
        var matches = all.Where(i => string.Equals(CloudJobMapping.Text(i[isId ? idField : "name"]), text, StringComparison.OrdinalIgnoreCase)).ToList();

        if (matches.Count == 1)
            return new PowerBiItem(CloudJobMapping.Text(matches[0][idField]), CloudJobMapping.Text(matches[0]["name"]), CloudJobMapping.Text(matches[0]["reportType"]));

        if (matches.Count > 1)
            throw new PermanentJobException($"{matches.Count} items are named '{text}' in the workspace; give the {label.ToLowerInvariant()} id instead.");

        // An id the list does not show may still be usable (the list can be limited); a name cannot.
        if (isId)
            return new PowerBiItem(text, text);

        throw new PermanentJobException($"{label} '{text}' was not found in the workspace.");
    }

    private async Task<HttpRequestMessage> RequestAsync(HttpMethod method, string path, CancellationToken cancellationToken)
    {
        var token = await _token(cancellationToken);
        var request = new HttpRequestMessage(method, new Uri(_base, path));

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        return request;
    }

    private static void Check(HttpResponseMessage response, HttpMethod method, Uri uri, string text)
    {
        if (response.IsSuccessStatusCode)
            return;

        var status = (int)response.StatusCode;
        var message = $"{_service} answered {status} {response.ReasonPhrase} for {method} {uri.AbsolutePath}: {CloudJobMapping.CutToBytes(text ?? "", 1024)}";

        if (status is 401 or 403)
            message += " (the service principal needs the tenant setting that allows it to use the Power BI APIs and a role in the workspace)";

        if (status is >= 400 and < 500 and not 408 and not 429)
            throw new PermanentJobException(message);

        throw new HttpRequestException(message, null, response.StatusCode);
    }

    /// <summary>
    /// A response body that disposes its response with it.
    /// </summary>
    private sealed class ResponseStream(HttpResponseMessage response, Stream inner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                response.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
