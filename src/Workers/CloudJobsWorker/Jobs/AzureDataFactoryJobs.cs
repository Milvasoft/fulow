using CloudJobsWorker.Options;
using CloudJobsWorker.Services;
using Microsoft.Extensions.Options;
using Milvasoft.Fulow.Sdk.Worker.Abstractions;
using Milvasoft.Fulow.Sdk.Worker.Exceptions;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;

namespace CloudJobsWorker.Jobs;

/// <summary>
/// Runs an Azure Data Factory pipeline through Azure Resource Manager (createRun), polls the run until it ends and returns its
/// activity runs. A failed run fails the job with the failed activities' errors; cancelling the job cancels the run.
/// </summary>
/// <remarks>
/// A retried occurrence first looks for the run an earlier attempt started: it attaches to it while it still runs, and with
/// <see cref="AzureDataFactoryPipelineRunJobData.RerunFromFailureOnRetry"/> reruns it from its failed activities when it failed.
/// </remarks>
public class AzureDataFactoryPipelineRunJob(IHttpClientFactory httpClientFactory, IOptions<CloudJobsWorkerOptions> options, IAzureTokenSource tokenSource)
    : IAsyncJobWithResult<AzureDataFactoryPipelineRunJobData, CloudJobResult>
{
    private readonly CloudJobsWorkerOptions _options = options.Value;

    /// <inheritdoc/>
    public async Task<CloudJobResult> ExecuteAsync(IJobContext context)
    {
        var data = context.GetRequiredData<AzureDataFactoryPipelineRunJobData>();

        if (string.IsNullOrWhiteSpace(data.PipelineName))
            throw new PermanentJobException("PipelineName is required.");

        var settings = CloudJobMapping.PollSettingsFor(data, _options);
        var factory = DataFactoryClient.Create(data, _options, httpClientFactory, tokenSource);
        var parametersJson = CloudJobMapping.ToJson(data.Parameters, "Parameters");
        var parameters = parametersJson == null ? new JsonObject() : JsonNode.Parse(parametersJson) as JsonObject ?? throw new PermanentJobException("Parameters must be a JSON object.");
        var pipeline = data.PipelineName.Trim();
        var stopwatch = Stopwatch.StartNew();

        // Checked before anything starts, so a wrong combination fails at once.
        CloudJobMapping.DataFactoryCreateRunQuery(data.ReferencePipelineRunId, data.StartFromFailure, data.StartActivityName);

        var memory = new DataFactoryRunMemory(context, data.RerunFromFailureOnRetry);
        var reference = data.ReferencePipelineRunId;
        var startFromFailure = data.StartFromFailure;
        var startActivity = data.StartActivityName;
        string runId = null;

        // A retry of this occurrence: the run an earlier attempt started decides what happens.
        if (await memory.RecallAsync() is { } earlier)
        {
            var earlierRun = await factory.TryGetRunAsync(earlier, context.CancellationToken);
            var earlierStatus = CloudJobMapping.Text(earlierRun?["status"]);

            switch (earlierRun == null ? (RunPhase?)null : RunStates.DataFactory(earlierStatus))
            {
                case RunPhase.Running or RunPhase.Succeeded:
                    runId = earlier;
                    context.LogInformation($"Attaching to pipeline run {earlier} ({earlierStatus}) that an earlier attempt of this occurrence started");
                    break;

                case RunPhase.Failed when data.RerunFromFailureOnRetry && string.Equals(earlierStatus, "Failed", StringComparison.OrdinalIgnoreCase):
                    reference = earlier;
                    startFromFailure = true;
                    startActivity = null;
                    context.LogInformation($"Pipeline run {earlier} of an earlier attempt failed; rerunning it from its failed activities");
                    break;
            }
        }

        if (runId == null)
        {
            var query = CloudJobMapping.DataFactoryCreateRunQuery(reference, startFromFailure, startActivity);
            var started = await factory.SendAsync(HttpMethod.Post, $"pipelines/{Uri.EscapeDataString(pipeline)}/createRun", query, parameters, context.CancellationToken);

            runId = CloudJobMapping.Text(started?["runId"]) ?? throw new InvalidOperationException("Data Factory did not return a run id.");

            await memory.RememberAsync(runId);

            context.LogInformation(string.IsNullOrWhiteSpace(reference)
                ? $"Started pipeline '{pipeline}' of factory '{data.FactoryName}': run {runId}"
                : $"Started pipeline '{pipeline}' of factory '{data.FactoryName}' as a rerun of {reference}{(startFromFailure ? " from its failed activities" : string.IsNullOrWhiteSpace(startActivity) ? "" : $" from activity '{startActivity}'")}: run {runId}");
        }

        var monitorUrl = CloudJobMapping.DataFactoryMonitorUrl(factory.FactoryPath, runId);

        context.LogInformation($"Monitor: {monitorUrl}");

        var result = new CloudJobResult { Provider = "Azure", Operation = "DataFactoryPipelineRun", RunId = runId, State = "Queued", Waited = data.Wait };

        result.Details["factory"] = data.FactoryName;
        result.Details["pipeline"] = pipeline;
        result.Details["monitorUrl"] = monitorUrl;

        if (!string.IsNullOrWhiteSpace(reference))
            result.Details["referencePipelineRunId"] = reference;

        if (!data.Wait)
        {
            result.DurationMs = stopwatch.ElapsedMilliseconds;
            return result;
        }

        DataFactoryRunReport report = null;

        RunStatus final;

        try
        {
            final = await RunPoller.WaitAsync($"Pipeline run {runId}",
                async ct =>
                {
                    var run = await factory.SendAsync(HttpMethod.Get, $"pipelineruns/{Uri.EscapeDataString(runId)}", null, null, ct);
                    var status = CloudJobMapping.Text(run?["status"]) ?? "Unknown";
                    var phase = RunStates.DataFactory(status);

                    if (phase == RunPhase.Running)
                        return new RunStatus(phase, status, CloudJobMapping.Text(run?["message"]));

                    // Finished: the activity runs give the result and, on failure, the reason.
                    report = await factory.ReportAsync(run, runId, data.IncludeActivityRuns || phase == RunPhase.Failed, data.MaxActivityRuns, ct);

                    return new RunStatus(phase, status, phase == RunPhase.Failed ? report.FailureMessage : null, report.Details);
                },
                settings,
                m => context.LogInformation(m),
                m => context.LogWarning(m),
                ct => factory.SendAsync(HttpMethod.Post, $"pipelineruns/{Uri.EscapeDataString(runId)}/cancel", "&isRecursive=true", null, ct),
                context.CancellationToken);
        }
        catch (RemoteRunFailedException ex) when (data.RerunFromFailureOnRetry && string.Equals(ex.Status.State, "Failed", StringComparison.OrdinalIgnoreCase))
        {
            // Not permanent, so the worker retries, and the retry reruns this run from its failed activities.
            throw new DataFactoryRunFailedException($"{ex.Message}. The retry reruns it from the failed activities.", ex);
        }

        await memory.ForgetAsync();

        result.State = final.State;
        result.Succeeded = true;
        result.DurationMs = stopwatch.ElapsedMilliseconds;

        foreach (var (key, value) in final.Details ?? new Dictionary<string, object>())
            result.Details[key] = value;

        if (data.IncludeActivityRuns && report != null)
        {
            result.Output = report.Activities;
            result.OutputTruncated = report.Truncated;
        }

        return result;
    }
}

/// <summary>
/// Reads an Azure Data Factory pipeline run once: its status, times and activity runs. For workflows that start a run
/// without waiting and check on it later.
/// </summary>
public class AzureDataFactoryPipelineRunStatusJob(IHttpClientFactory httpClientFactory, IOptions<CloudJobsWorkerOptions> options, IAzureTokenSource tokenSource)
    : IAsyncJobWithResult<AzureDataFactoryPipelineRunStatusJobData, CloudJobResult>
{
    private readonly CloudJobsWorkerOptions _options = options.Value;

    /// <inheritdoc/>
    public async Task<CloudJobResult> ExecuteAsync(IJobContext context)
    {
        var data = context.GetRequiredData<AzureDataFactoryPipelineRunStatusJobData>();

        if (string.IsNullOrWhiteSpace(data.RunId))
            throw new PermanentJobException("RunId is required.");

        var factory = DataFactoryClient.Create(data, _options, httpClientFactory, tokenSource);
        var runId = data.RunId.Trim();
        var stopwatch = Stopwatch.StartNew();
        var run = await factory.SendAsync(HttpMethod.Get, $"pipelineruns/{Uri.EscapeDataString(runId)}", null, null, context.CancellationToken);
        var status = CloudJobMapping.Text(run?["status"]) ?? "Unknown";
        var phase = RunStates.DataFactory(status);
        var report = await factory.ReportAsync(run, runId, (data.IncludeActivityRuns && phase != RunPhase.Running) || phase == RunPhase.Failed, data.MaxActivityRuns, context.CancellationToken);

        context.LogInformation($"Pipeline run {runId}: {status}");

        if (phase == RunPhase.Failed && data.FailOnFailedRun)
            throw new RemoteRunFailedException($"Pipeline run {runId}", new RunStatus(phase, status, report.FailureMessage));

        var result = new CloudJobResult
        {
            Provider = "Azure",
            Operation = "DataFactoryPipelineRunStatus",
            RunId = runId,
            State = status,
            Waited = false,
            Succeeded = phase switch { RunPhase.Succeeded => true, RunPhase.Failed => false, _ => null },
            Message = phase == RunPhase.Failed ? report.FailureMessage : CloudJobMapping.Text(run?["message"]),
            DurationMs = stopwatch.ElapsedMilliseconds,
            Output = data.IncludeActivityRuns ? report.Activities : null,
            OutputTruncated = data.IncludeActivityRuns && report.Truncated
        };

        result.Details["factory"] = data.FactoryName;
        result.Details["monitorUrl"] = CloudJobMapping.DataFactoryMonitorUrl(factory.FactoryPath, runId);

        foreach (var (key, value) in report.Details)
            result.Details[key] = value;

        return result;
    }
}

/// <summary>
/// The pipeline run failed and the job should be retried, which reruns it from its failed activities.
/// </summary>
public class DataFactoryRunFailedException(string message, Exception inner) : Exception(message, inner);

/// <summary>
/// Bearer tokens for Azure Resource Manager.
/// </summary>
public interface IAzureTokenSource
{
    /// <summary>
    /// A function that returns a bearer token of <paramref name="connection"/> for <paramref name="managementEndpoint"/>.
    /// </summary>
    /// <exception cref="PermanentJobException">Sign-in failed (thrown by the returned function).</exception>
    Func<CancellationToken, Task<string>> For(AzureConnection connection, Uri managementEndpoint);
}

/// <summary>
/// A finished pipeline run: its details, activity runs and why it failed.
/// </summary>
public sealed record DataFactoryRunReport(Dictionary<string, object> Details, List<Dictionary<string, object>> Activities, bool Truncated, string FailureMessage);

/// <summary>
/// Calls of one data factory through Azure Resource Manager.
/// </summary>
public sealed class DataFactoryClient
{
    private const string _defaultManagementEndpoint = "https://management.azure.com";
    private const int _maxActivityOutputBytes = 2048;
    private const int _maxActivityPages = 50;

    private readonly HttpClient _client;
    private readonly Uri _endpoint;
    private readonly string _apiVersion;
    private readonly Func<CancellationToken, Task<string>> _token;

    private DataFactoryClient(HttpClient client, Uri endpoint, string factoryPath, string apiVersion, Func<CancellationToken, Task<string>> token)
    {
        _client = client;
        _endpoint = endpoint;
        _apiVersion = apiVersion;
        _token = token;
        FactoryPath = factoryPath;
    }

    /// <summary>Resource path of the factory.</summary>
    public string FactoryPath { get; }

    /// <summary>
    /// The client of the job's factory and connection.
    /// </summary>
    public static DataFactoryClient Create(IAzureDataFactoryJobData data, CloudJobsWorkerOptions options, IHttpClientFactory httpClientFactory, IAzureTokenSource tokenSource)
    {
        var connection = ConnectionResolver.Resolve("Azure", options.Azure, data.ConnectionName, data.Connection, options.AllowInlineConnections);
        var factoryPath = CloudJobMapping.DataFactoryPath(connection.SubscriptionId, data.ResourceGroup, data.FactoryName);
        var apiVersion = string.IsNullOrWhiteSpace(data.ApiVersion) ? "2018-06-01" : data.ApiVersion.Trim();

        if (!Uri.TryCreate((string.IsNullOrWhiteSpace(connection.ManagementEndpoint) ? _defaultManagementEndpoint : connection.ManagementEndpoint.Trim()).TrimEnd('/') + "/", UriKind.Absolute, out var endpoint)
            || (endpoint.Scheme != Uri.UriSchemeHttps && endpoint.Scheme != Uri.UriSchemeHttp))
            throw new PermanentJobException("ManagementEndpoint must be an absolute http(s) URL.");

        return new DataFactoryClient(httpClientFactory.CreateClient(CloudHttp.ClientName), endpoint, factoryPath, apiVersion, tokenSource.For(connection, endpoint));
    }

    /// <summary>
    /// Sends a request to <c>{factory}/{path}</c>; <paramref name="query"/> starts with '&amp;' and follows the API version.
    /// </summary>
    public async Task<JsonObject> SendAsync(HttpMethod method, string path, string query, JsonObject body, CancellationToken cancellationToken)
    {
        var token = await _token(cancellationToken);
        var uri = new Uri(_endpoint, $"{FactoryPath.TrimStart('/')}/{path}?api-version={Uri.EscapeDataString(_apiVersion)}{query}");

        return await CloudHttp.SendJsonAsync(_client, method, uri, body, r => r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token), "Azure Data Factory", cancellationToken);
    }

    /// <summary>
    /// The run, or null when Data Factory does not know it (any refusal).
    /// </summary>
    public async Task<JsonObject> TryGetRunAsync(string runId, CancellationToken cancellationToken)
    {
        try
        {
            return await SendAsync(HttpMethod.Get, $"pipelineruns/{Uri.EscapeDataString(runId)}", null, null, cancellationToken);
        }
        catch (PermanentJobException)
        {
            return null;
        }
    }

    /// <summary>
    /// The run's details and, when asked, its activity runs (at most <paramref name="maxActivities"/>).
    /// </summary>
    public async Task<DataFactoryRunReport> ReportAsync(JsonObject run, string runId, bool withActivities, int maxActivities, CancellationToken cancellationToken)
    {
        var details = new Dictionary<string, object>
        {
            ["status"] = CloudJobMapping.Text(run?["status"]),
            ["runStart"] = CloudJobMapping.Text(run?["runStart"]),
            ["runEnd"] = CloudJobMapping.Text(run?["runEnd"]),
            ["durationInMs"] = CloudJobMapping.Number(run?["durationInMs"]),
            ["runGroupId"] = CloudJobMapping.Text(run?["runGroupId"]),
            ["invokedBy"] = CloudJobMapping.Text(run?["invokedBy"]?["name"]),
            ["message"] = CloudJobMapping.Text(run?["message"])
        };

        var activities = new List<Dictionary<string, object>>();
        var truncated = false;

        if (withActivities)
        {
            var after = DateTimeOffset.TryParse(CloudJobMapping.Text(run?["runStart"]), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var start)
                ? start.AddHours(-1)
                : DateTimeOffset.UtcNow.AddDays(-45);
            string continuation = null;
            var limit = Math.Max(1, maxActivities);

            for (var page = 0; page < _maxActivityPages; page++)
            {
                var body = new JsonObject
                {
                    ["lastUpdatedAfter"] = after.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                    ["lastUpdatedBefore"] = DateTimeOffset.UtcNow.AddDays(1).UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                    ["orderBy"] = new JsonArray(new JsonObject { ["orderBy"] = "ActivityRunStart", ["order"] = "ASC" })
                };

                if (continuation != null)
                    body["continuationToken"] = continuation;

                var answer = await SendAsync(HttpMethod.Post, $"pipelineruns/{Uri.EscapeDataString(runId)}/queryActivityruns", null, body, cancellationToken);

                foreach (var item in answer?["value"] as JsonArray ?? [])
                {
                    if (activities.Count >= limit)
                    {
                        truncated = true;
                        break;
                    }

                    activities.Add(CloudJobMapping.DataFactoryActivity(item, _maxActivityOutputBytes));
                }

                continuation = CloudJobMapping.Text(answer?["continuationToken"]);

                if (truncated || string.IsNullOrWhiteSpace(continuation))
                    break;

                if (activities.Count >= limit)
                {
                    truncated = true;
                    break;
                }
            }

            details["activityCount"] = activities.Count;
            details["failedActivities"] = activities.Count(a => string.Equals(a["status"] as string, "Failed", StringComparison.OrdinalIgnoreCase));
        }

        return new DataFactoryRunReport(details, activities, truncated, CloudJobMapping.DataFactoryFailure(activities, CloudJobMapping.Text(run?["message"])));
    }
}

/// <summary>
/// Which pipeline run an occurrence started, so its retry finds it. Kept in the worker's memory, and with
/// <c>RerunFromFailureOnRetry</c> also in the project's key/value store, so a retry on another worker instance finds it too.
/// </summary>
internal sealed class DataFactoryRunMemory(IJobContext context, bool useKv)
{
    /// <summary>Namespace of the key/value entries.</summary>
    public const string KvNamespace = "fulow-cloud-jobs";

    private static readonly ConcurrentDictionary<Guid, (string RunId, DateTime At)> _runs = new();
    private static readonly TimeSpan _keep = TimeSpan.FromDays(2);

    private string Key => $"adf-run:{context.OccurrenceId:N}";

    /// <summary>The run an earlier attempt started; null when none.</summary>
    public async Task<string> RecallAsync()
    {
        if (_runs.TryGetValue(context.OccurrenceId, out var known))
            return known.RunId;

        if (!useKv || context.Kv is not { } kv)
            return null;

        try
        {
            return await kv.GetAsync<string>(Key, KvNamespace, context.CancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>Notes the run this attempt started.</summary>
    public async Task RememberAsync(string runId)
    {
        var now = DateTime.UtcNow;

        foreach (var (key, value) in _runs)
        {
            if (now - value.At > _keep)
                _runs.TryRemove(key, out _);
        }

        _runs[context.OccurrenceId] = (runId, now);

        if (!useKv || context.Kv is not { } kv)
            return;

        try
        {
            await kv.SetAsync(Key, runId, TimeSpan.FromDays(7), null, KvNamespace, context.CancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            context.LogWarning($"Could not keep the run id in the key/value store ({ex.Message}); only a retry on this worker instance reruns it from its failed activities.");
        }
    }

    /// <summary>Drops the note once the run succeeded.</summary>
    public async Task ForgetAsync()
    {
        _runs.TryRemove(context.OccurrenceId, out _);

        if (!useKv || context.Kv is not { } kv)
            return;

        try
        {
            await kv.DeleteAsync(Key, null, KvNamespace, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // It expires on its own.
        }
    }
}
