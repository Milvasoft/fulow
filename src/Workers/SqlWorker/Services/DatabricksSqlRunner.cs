using Milvasoft.Fulow.Sdk.Worker.Abstractions;
using Milvasoft.Fulow.Sdk.Worker.Exceptions;
using SqlWorker.Jobs;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SqlWorker.Services;

/// <summary>
/// Runs a statement on a Databricks SQL warehouse with the SQL Statement Execution API (<c>/api/2.0/sql/statements</c>): submits it,
/// waits for it (polling), reads the inline JSON rows chunk by chunk up to the row limit, and cancels it when the job is cancelled
/// or times out. Databricks has no ADO.NET driver of its own; this API is its documented way to run SQL over HTTP.
/// </summary>
/// <param name="http">Client for the workspace.</param>
/// <param name="token">Returns the bearer token of the workspace connection.</param>
public sealed class DatabricksSqlRunner(HttpClient http, Func<DatabricksConnectionInfo, CancellationToken, Task<string>> token)
{
    /// <summary>How long to wait between polls of a running statement.</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(1);

    private static readonly string[] _finalStates = ["SUCCEEDED", "FAILED", "CANCELED", "CLOSED"];

    /// <summary>
    /// Runs the statement and returns the job's JSON result.
    /// </summary>
    public async Task<string> RunAsync(DatabricksConnectionInfo connection,
                                       SqlRewrittenQuery query,
                                       SqlQueryType queryType,
                                       int maxRows,
                                       long maxResultBytes,
                                       int timeoutSeconds,
                                       IJobContext context)
    {
        using var timeout = new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, timeout.Token);

        if (timeoutSeconds > 0)
            timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        var cancellationToken = linked.Token;
        var bearer = await token(connection, cancellationToken);

        var body = new JsonObject
        {
            ["warehouse_id"] = connection.WarehouseId,
            ["statement"] = query.Sql,
            ["wait_timeout"] = "10s",
            ["on_wait_timeout"] = "CONTINUE",
            ["disposition"] = "INLINE",
            ["format"] = "JSON_ARRAY",
        };

        if (!string.IsNullOrWhiteSpace(connection.Catalog))
            body["catalog"] = connection.Catalog;

        if (!string.IsNullOrWhiteSpace(connection.Schema))
            body["schema"] = connection.Schema;

        // One row more than kept tells whether the result was cut.
        if (queryType == SqlQueryType.Reader && maxRows > 0)
            body["row_limit"] = maxRows + 1;

        if (query.Parameters.Count > 0)
        {
            var parameters = new JsonArray();

            foreach (var parameter in query.Parameters)
            {
                var item = new JsonObject { ["name"] = parameter.Name, ["type"] = parameter.TypeName ?? "STRING" };

                // A parameter without a value is NULL.
                if (parameter.Value != null)
                    item["value"] = Convert.ToString(parameter.Value is bool b ? (b ? "true" : "false") : parameter.Value, CultureInfo.InvariantCulture);

                parameters.Add(item);
            }

            body["parameters"] = parameters;
        }

        string statementId = null;

        try
        {
            var response = await SendAsync(HttpMethod.Post, connection, "/api/2.0/sql/statements/", body, bearer, cancellationToken);
            statementId = response["statement_id"]?.GetValue<string>();

            context.LogInformation($"Databricks statement {statementId} submitted to warehouse {connection.WarehouseId}");

            while (!_finalStates.Contains(StateOf(response)))
            {
                await Task.Delay(PollInterval, cancellationToken);
                response = await SendAsync(HttpMethod.Get, connection, $"/api/2.0/sql/statements/{Uri.EscapeDataString(statementId ?? string.Empty)}", null, bearer, cancellationToken);
            }

            var state = StateOf(response);

            if (state != "SUCCEEDED")
            {
                var error = response["status"]?["error"];
                var message = error?["message"]?.GetValue<string>() ?? $"the statement ended {state}";
                var code = error?["error_code"]?.GetValue<string>();

                // Errors of the statement itself (syntax, missing table, no access) do not go away on retry.
                if (state == "FAILED" && code is "BAD_REQUEST" or "INVALID_PARAMETER_VALUE" or "PERMISSION_DENIED" or "NOT_FOUND" or "RESOURCE_DOES_NOT_EXIST" or "INVALID_STATE")
                    throw new PermanentJobException($"Databricks: {message}");

                throw new InvalidOperationException($"Databricks: {message}");
            }

            statementId = null; // finished: nothing to cancel any more

            return await ReadResultAsync(connection, response, queryType, maxRows, maxResultBytes, bearer, context, cancellationToken);
        }
        catch (OperationCanceledException) when (statementId != null)
        {
            await CancelQuietlyAsync(connection, statementId, bearer);

            if (timeout.IsCancellationRequested && !context.CancellationToken.IsCancellationRequested)
                throw new TimeoutException($"The Databricks statement did not finish within {timeoutSeconds} seconds and was cancelled.");

            throw;
        }
    }

    private async Task<string> ReadResultAsync(DatabricksConnectionInfo connection,
                                               JsonNode response,
                                               SqlQueryType queryType,
                                               int maxRows,
                                               long maxResultBytes,
                                               string bearer,
                                               IJobContext context,
                                               CancellationToken cancellationToken)
    {
        var columns = response["manifest"]?["schema"]?["columns"]?.AsArray()
                                                                  .Select(c => (Name: c?["name"]?.GetValue<string>() ?? string.Empty, Type: c?["type_name"]?.GetValue<string>() ?? "STRING"))
                                                                  .ToList() ?? [];

        var rows = new SqlRowCollector(queryType == SqlQueryType.Reader ? maxRows : 0, queryType == SqlQueryType.Reader ? maxResultBytes : 0);
        var result = response["result"];
        var stop = false;

        while (result != null && !stop)
        {
            foreach (var data in result["data_array"]?.AsArray() ?? [])
            {
                var row = new Dictionary<string, object>(StringComparer.Ordinal);
                var values = data?.AsArray();

                for (var i = 0; i < columns.Count; i++)
                    row[columns[i].Name] = ConvertValue(values != null && i < values.Count ? values[i] : null, columns[i].Type);

                if (!rows.Add(row))
                {
                    stop = true;
                    break;
                }

                if (queryType != SqlQueryType.Reader)
                {
                    stop = true; // NonQuery and Scalar read the first row only
                    break;
                }
            }

            var next = result["next_chunk_internal_link"]?.GetValue<string>();

            if (stop || string.IsNullOrEmpty(next))
                break;

            result = await SendAsync(HttpMethod.Get, connection, next, null, bearer, cancellationToken);
        }

        if (response["manifest"]?["truncated"]?.GetValue<bool>() == true)
            rows.MarkTruncated();

        switch (queryType)
        {
            case SqlQueryType.NonQuery:
            {
                var first = rows.Rows.FirstOrDefault();
                var affected = first != null && first.TryGetValue("num_affected_rows", out var value) && value != null ? Convert.ToInt64(value, CultureInfo.InvariantCulture) : 0;

                context.LogInformation($"NonQuery executed: {affected} row(s) affected");

                return SqlResults.NonQuery(affected);
            }

            case SqlQueryType.Scalar:
            {
                var value = rows.Rows.FirstOrDefault()?.Values.FirstOrDefault();

                context.LogInformation($"Scalar executed: {value ?? "null"}");

                return SqlResults.Scalar(value);
            }

            default:
                context.LogInformation($"Reader executed: {rows.Rows.Count} row(s) returned{(maxRows > 0 ? $" (max: {maxRows})" : "")}{(rows.Truncated ? " (truncated)" : "")}");

                return SqlResults.Reader(rows);
        }
    }

    /// <summary>
    /// A value of the JSON_ARRAY format (always text, or null) as the column's type.
    /// </summary>
    public static object ConvertValue(JsonNode node, string typeName)
    {
        if (node == null)
            return null;

        var text = node.GetValueKind() == JsonValueKind.String ? node.GetValue<string>() : node.ToJsonString();

        switch (typeName?.ToUpperInvariant())
        {
            case "BYTE" or "SHORT" or "INT" or "LONG" when long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var whole):
                return whole;

            case "FLOAT" or "DOUBLE" when double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var real):
                return real;

            case "DECIMAL" when decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var exact):
                return exact;

            case "BOOLEAN" when bool.TryParse(text, out var flag):
                return flag;

            case "ARRAY" or "MAP" or "STRUCT" when text.Length > 0 && text[0] is '[' or '{':
                try
                {
                    return JsonDocument.Parse(text).RootElement.Clone();
                }
                catch (JsonException)
                {
                    return text;
                }

            default:
                return text;
        }
    }

    private static string StateOf(JsonNode response) => response?["status"]?["state"]?.GetValue<string>() ?? "PENDING";

    private async Task<JsonNode> SendAsync(HttpMethod method, DatabricksConnectionInfo connection, string path, JsonNode body, string bearer, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, new Uri(connection.Host, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);

        if (body != null)
            request.Content = JsonContent.Create(body);

        using var response = await http.SendAsync(request, cancellationToken);
        var text = await response.Content.ReadAsStringAsync(cancellationToken);

        if (response.IsSuccessStatusCode)
            return string.IsNullOrWhiteSpace(text) ? new JsonObject() : JsonNode.Parse(text);

        string message;

        try
        {
            message = JsonNode.Parse(text)?["message"]?.GetValue<string>() ?? text;
        }
        catch (JsonException)
        {
            message = text;
        }

        if (message?.Length > 500)
            message = message[..500];

        var error = $"Databricks returned {(int)response.StatusCode} {response.StatusCode}: {message}";

        // A wrong token, missing access or an unknown warehouse do not change on retry; rate limits and outages do.
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
            throw new PermanentJobException(error);

        throw new HttpRequestException(error, null, response.StatusCode);
    }

    private async Task CancelQuietlyAsync(DatabricksConnectionInfo connection, string statementId, string bearer)
    {
        try
        {
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await SendAsync(HttpMethod.Post, connection, $"/api/2.0/sql/statements/{Uri.EscapeDataString(statementId)}/cancel", new JsonObject(), bearer, cancel.Token);
        }
        catch (Exception)
        {
            // Best effort: the warehouse also stops it when it times out on its side.
        }
    }
}
