using CloudJobsWorker.Jobs;
using Milvasoft.Fulow.Sdk.Worker.Exceptions;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CloudJobsWorker.Services;

/// <summary>
/// Pure mapping of the Power BI REST API: request bodies, states, failure messages, query rows and asset keys.
/// </summary>
public static class PowerBiMapping
{
    /// <summary>Default REST endpoint (public cloud).</summary>
    public const string DefaultApiEndpoint = "https://api.powerbi.com";

    /// <summary>Default token scope (public cloud).</summary>
    public const string DefaultScope = "https://analysis.windows.net/powerbi/api/.default";

    /// <summary>
    /// A semantic model refresh, from the refresh history (Unknown, Completed, Failed, Disabled, Cancelled) or from the
    /// enhanced refresh details (NotStarted, InProgress, Completed, Failed, TimedOut, Disabled, Cancelled).
    /// </summary>
    public static RunPhase RefreshPhase(string status) => Upper(status) switch
    {
        "COMPLETED" => RunPhase.Succeeded,
        "FAILED" or "TIMEDOUT" or "DISABLED" or "CANCELLED" or "CANCELED" => RunPhase.Failed,
        _ => RunPhase.Running
    };

    /// <summary>
    /// A dataflow transaction: Success (or Succeeded, Completed); Failed, Cancelled, Error; otherwise (InProgress) running.
    /// </summary>
    public static RunPhase DataflowPhase(string status) => Upper(status) switch
    {
        "SUCCESS" or "SUCCEEDED" or "COMPLETED" => RunPhase.Succeeded,
        "FAILED" or "FAILURE" or "ERROR" or "CANCELLED" or "CANCELED" => RunPhase.Failed,
        _ => RunPhase.Running
    };

    /// <summary>
    /// A report export: Succeeded; Failed; otherwise (Undefined, NotStarted, Running) running.
    /// </summary>
    public static RunPhase ExportPhase(string status) => Upper(status) switch
    {
        "SUCCEEDED" => RunPhase.Succeeded,
        "FAILED" => RunPhase.Failed,
        _ => RunPhase.Running
    };

    /// <summary>
    /// Whether the refresh uses the enhanced refresh API: asked for, or any of its options is set.
    /// </summary>
    public static bool IsEnhanced(PowerBiDatasetRefreshJobData data)
        => data.Enhanced
           || data.Type != null
           || data.CommitMode != null
           || data.MaxParallelism != null
           || data.RetryCount != null
           || data.ApplyRefreshPolicy != null
           || !string.IsNullOrWhiteSpace(data.EffectiveDate)
           || data.Objects is { Count: > 0 };

    /// <summary>
    /// The body of <c>POST datasets/{id}/refreshes</c>. A service principal may not send e-mail notifications, so
    /// <c>notifyOption</c> is always NoNotification.
    /// </summary>
    /// <exception cref="PermanentJobException">An object has no table, or the effective date is not a date.</exception>
    public static JsonObject RefreshBody(PowerBiDatasetRefreshJobData data)
    {
        var body = new JsonObject { ["notifyOption"] = "NoNotification" };

        if (!IsEnhanced(data))
            return body;

        if (data.Type != null)
            body["type"] = data.Type.ToString();

        if (data.CommitMode != null)
            body["commitMode"] = data.CommitMode.ToString();

        if (data.MaxParallelism != null)
            body["maxParallelism"] = data.MaxParallelism.Value;

        if (data.RetryCount != null)
            body["retryCount"] = data.RetryCount.Value;

        if (data.ApplyRefreshPolicy != null)
            body["applyRefreshPolicy"] = data.ApplyRefreshPolicy.Value;

        if (!string.IsNullOrWhiteSpace(data.EffectiveDate))
        {
            if (!DateTime.TryParse(data.EffectiveDate.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date))
                throw new PermanentJobException($"EffectiveDate '{data.EffectiveDate}' is not a date (yyyy-MM-dd).");

            body["effectiveDate"] = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        if (data.Objects is { Count: > 0 })
        {
            var objects = new JsonArray();

            foreach (var item in data.Objects)
            {
                if (string.IsNullOrWhiteSpace(item?.Table))
                    throw new PermanentJobException("Every entry of Objects needs a Table.");

                var entry = new JsonObject { ["table"] = item.Table.Trim() };

                if (!string.IsNullOrWhiteSpace(item.Partition))
                    entry["partition"] = item.Partition.Trim();

                objects.Add(entry);
            }

            body["objects"] = objects;
        }

        // An empty enhanced body still needs a type to be taken as enhanced.
        if (body.Count == 1)
            body["type"] = nameof(PowerBiRefreshType.Full);

        return body;
    }

    /// <summary>
    /// The last path segment of a Location header (the enhanced refresh id), or null.
    /// </summary>
    public static string IdFromLocation(Uri location)
    {
        if (location == null)
            return null;

        var path = location.IsAbsoluteUri ? location.AbsolutePath : location.OriginalString.Split('?')[0];
        var last = path.TrimEnd('/').Split('/').LastOrDefault();

        return string.IsNullOrWhiteSpace(last) ? null : Uri.UnescapeDataString(last);
    }

    /// <summary>
    /// Why a refresh failed: the error messages of an enhanced refresh, or the <c>serviceExceptionJson</c> of a history entry.
    /// </summary>
    public static string RefreshFailure(JsonNode refresh)
    {
        var parts = new List<string>();

        foreach (var message in refresh?["messages"] as JsonArray ?? [])
        {
            var type = CloudJobMapping.Text(message?["type"]);

            if (type != null && !string.Equals(type, "Error", StringComparison.OrdinalIgnoreCase))
                continue;

            var code = CloudJobMapping.Text(message?["code"]);
            var text = CloudJobMapping.Text(message?["message"]);

            if (!string.IsNullOrWhiteSpace(code) || !string.IsNullOrWhiteSpace(text))
                parts.Add(string.IsNullOrWhiteSpace(code) ? text : string.IsNullOrWhiteSpace(text) ? code : $"{code}: {text}");
        }

        foreach (var item in refresh?["objects"] as JsonArray ?? [])
        {
            if (!string.Equals(CloudJobMapping.Text(item?["status"]), "Failed", StringComparison.OrdinalIgnoreCase))
                continue;

            var table = CloudJobMapping.Text(item?["table"]);
            var partition = CloudJobMapping.Text(item?["partition"]);

            parts.Add($"table '{table}'{(string.IsNullOrWhiteSpace(partition) ? "" : $" partition '{partition}'")} failed");
        }

        var exception = CloudJobMapping.Text(refresh?["serviceExceptionJson"]);

        if (!string.IsNullOrWhiteSpace(exception))
        {
            try
            {
                var parsed = JsonNode.Parse(exception);
                var code = CloudJobMapping.Text(parsed?["errorCode"]);
                var description = CloudJobMapping.Text(parsed?["errorDescription"]);

                parts.Add(string.IsNullOrWhiteSpace(description) ? code ?? exception : string.IsNullOrWhiteSpace(code) ? description : $"{code}: {description}");
            }
            catch (JsonException)
            {
                parts.Add(exception);
            }
        }

        var extended = CloudJobMapping.Text(refresh?["extendedStatus"]);

        if (parts.Count == 0 && !string.IsNullOrWhiteSpace(extended))
            parts.Add(extended);

        return parts.Count == 0 ? null : CloudJobMapping.CutToBytes(string.Join("; ", parts.Distinct()), 4096);
    }

    /// <summary>
    /// Warnings of an enhanced refresh.
    /// </summary>
    public static List<string> RefreshWarnings(JsonNode refresh)
        => (refresh?["messages"] as JsonArray ?? [])
           .Where(m => string.Equals(CloudJobMapping.Text(m?["type"]), "Warning", StringComparison.OrdinalIgnoreCase))
           .Select(m => CloudJobMapping.Text(m?["message"]))
           .Where(m => !string.IsNullOrWhiteSpace(m))
           .ToList();

    /// <summary>
    /// The details of a finished (or running) refresh for the job result.
    /// </summary>
    public static Dictionary<string, object> RefreshDetails(JsonNode refresh)
    {
        var details = new Dictionary<string, object>
        {
            ["status"] = CloudJobMapping.Text(refresh?["status"]),
            ["extendedStatus"] = CloudJobMapping.Text(refresh?["extendedStatus"]),
            ["refreshType"] = CloudJobMapping.Text(refresh?["refreshType"]) ?? CloudJobMapping.Text(refresh?["type"]),
            ["startTime"] = CloudJobMapping.Text(refresh?["startTime"]),
            ["endTime"] = CloudJobMapping.Text(refresh?["endTime"]),
            ["numberOfAttempts"] = CloudJobMapping.Number(refresh?["numberOfAttempts"])
        };

        if (refresh?["objects"] is JsonArray objects && objects.Count > 0)
        {
            details["objects"] = objects.Select(o => new Dictionary<string, object>
            {
                ["table"] = CloudJobMapping.Text(o?["table"]),
                ["partition"] = CloudJobMapping.Text(o?["partition"]),
                ["status"] = CloudJobMapping.Text(o?["status"])
            }).ToList();
        }

        var warnings = RefreshWarnings(refresh);

        if (warnings.Count > 0)
            details["warnings"] = warnings;

        if (DateTimeOffset.TryParse(CloudJobMapping.Text(refresh?["startTime"]), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var start)
            && DateTimeOffset.TryParse(CloudJobMapping.Text(refresh?["endTime"]), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var end)
            && end >= start)
            details["refreshDurationMs"] = (long)(end - start).TotalMilliseconds;

        return details;
    }

    /// <summary>
    /// One history entry for the refresh history job.
    /// </summary>
    public static Dictionary<string, object> HistoryEntry(JsonNode refresh) => new()
    {
        ["requestId"] = CloudJobMapping.Text(refresh?["requestId"]),
        ["id"] = CloudJobMapping.Number(refresh?["id"]),
        ["refreshType"] = CloudJobMapping.Text(refresh?["refreshType"]),
        ["status"] = CloudJobMapping.Text(refresh?["status"]),
        ["phase"] = RefreshPhase(CloudJobMapping.Text(refresh?["status"])).ToString(),
        ["startTime"] = CloudJobMapping.Text(refresh?["startTime"]),
        ["endTime"] = CloudJobMapping.Text(refresh?["endTime"]),
        ["error"] = RefreshFailure(new JsonObject { ["serviceExceptionJson"] = CloudJobMapping.Text(refresh?["serviceExceptionJson"]) })
    };

    /// <summary>
    /// The body of <c>POST datasets/{id}/executeQueries</c>.
    /// </summary>
    public static JsonObject DaxBody(string query, bool includeNulls, string impersonatedUserName)
    {
        var body = new JsonObject
        {
            ["queries"] = new JsonArray(new JsonObject { ["query"] = query }),
            ["serializerSettings"] = new JsonObject { ["includeNulls"] = includeNulls }
        };

        if (!string.IsNullOrWhiteSpace(impersonatedUserName))
            body["impersonatedUserName"] = impersonatedUserName.Trim();

        return body;
    }

    /// <summary>
    /// The rows of an executeQueries answer, at most <paramref name="maxRows"/>.
    /// </summary>
    /// <exception cref="PermanentJobException">The answer carries an error.</exception>
    public static (List<Dictionary<string, object>> Rows, bool Truncated) DaxRows(JsonObject answer, int maxRows, bool shortColumnNames)
    {
        if (DaxError(answer?["error"]) is { } top)
            throw new PermanentJobException($"The DAX query failed: {top}");

        var result = (answer?["results"] as JsonArray)?.FirstOrDefault();

        if (DaxError(result?["error"]) is { } inner)
            throw new PermanentJobException($"The DAX query failed: {inner}");

        var rows = new List<Dictionary<string, object>>();
        var truncated = false;
        var limit = Math.Max(1, maxRows);

        foreach (var row in (result?["tables"] as JsonArray)?.FirstOrDefault()?["rows"] as JsonArray ?? [])
        {
            if (rows.Count >= limit)
            {
                truncated = true;
                break;
            }

            var item = new Dictionary<string, object>(StringComparer.Ordinal);

            foreach (var (name, value) in row as JsonObject ?? [])
            {
                var column = shortColumnNames ? ShortColumnName(name) : name;

                // Two tables with the same column name: the longer name keeps them apart.
                if (item.ContainsKey(column))
                    column = name;

                item[column] = Value(value);
            }

            rows.Add(item);
        }

        return (rows, truncated);
    }

    /// <summary>
    /// <c>Sales[Amount]</c> and <c>'Sales Data'[Amount]</c> become <c>Amount</c>, <c>[Total]</c> becomes <c>Total</c>.
    /// </summary>
    public static string ShortColumnName(string name)
    {
        if (string.IsNullOrEmpty(name))
            return name;

        var open = name.LastIndexOf('[');

        if (open < 0 || !name.EndsWith(']'))
            return name;

        var inner = name[(open + 1)..^1];

        return string.IsNullOrWhiteSpace(inner) ? name : inner;
    }

    /// <summary>
    /// The body of <c>POST reports/{id}/ExportTo</c>.
    /// </summary>
    public static JsonObject ExportBody(PowerBiExportReportJobData data, bool paginated)
    {
        var body = new JsonObject { ["format"] = data.Format.ToString() };
        JsonArray identities = null;

        if (!string.IsNullOrWhiteSpace(data.ImpersonatedUserName))
            identities = new JsonArray(new JsonObject { ["username"] = data.ImpersonatedUserName.Trim() });

        if (paginated)
        {
            var configuration = new JsonObject();

            if (data.Parameters is { Count: > 0 })
                configuration["parameterValues"] = new JsonArray(data.Parameters.Select(p => (JsonNode)new JsonObject { ["name"] = p.Key, ["value"] = p.Value }).ToArray());

            if (identities != null)
                configuration["identities"] = identities;

            if (configuration.Count > 0)
                body["paginatedReportConfiguration"] = configuration;

            return body;
        }

        if (data.Format is not (PowerBiExportFormat.PDF or PowerBiExportFormat.PPTX or PowerBiExportFormat.PNG))
            throw new PermanentJobException($"A Power BI report exports to PDF, PPTX or PNG; {data.Format} is for paginated reports.");

        var report = new JsonObject();

        var pages = data.Pages?.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()).ToList();

        if (pages is { Count: > 0 })
            report["pages"] = new JsonArray(pages.Select(p => (JsonNode)new JsonObject { ["pageName"] = p }).ToArray());

        if (!string.IsNullOrWhiteSpace(data.Filter))
            report["reportLevelFilters"] = new JsonArray(new JsonObject { ["filter"] = data.Filter.Trim() });

        if (!string.IsNullOrWhiteSpace(data.Bookmark))
            report["defaultBookmark"] = new JsonObject { ["name"] = data.Bookmark.Trim() };

        if (identities != null)
            report["identities"] = identities;

        if (report.Count > 0)
            body["powerBIReportConfiguration"] = report;

        return body;
    }

    /// <summary>
    /// The stored file's name: the given one (with the format's extension added when it has none), or the report's name.
    /// </summary>
    public static string ExportFileName(string fileName, string reportName, PowerBiExportFormat format, string resourceFileExtension)
    {
        var extension = !string.IsNullOrWhiteSpace(resourceFileExtension)
            ? "." + resourceFileExtension.Trim().TrimStart('.')
            : format switch
            {
                PowerBiExportFormat.ACCESSIBLEPDF => ".pdf",
                PowerBiExportFormat.IMAGE => ".tiff",
                PowerBiExportFormat.MHTML => ".mhtml",
                _ => "." + format.ToString().ToLowerInvariant()
            };

        var name = string.IsNullOrWhiteSpace(fileName) ? (string.IsNullOrWhiteSpace(reportName) ? "report" : reportName.Trim()) : fileName.Trim();

        foreach (var c in Path.GetInvalidFileNameChars().Concat(['/', '\\']))
            name = name.Replace(c, '_');

        return Path.HasExtension(name) && !string.IsNullOrWhiteSpace(fileName) ? name : name + extension;
    }

    /// <summary>
    /// MIME type of an exported file.
    /// </summary>
    public static string ContentType(string fileName) => Path.GetExtension(fileName)?.ToLowerInvariant() switch
    {
        ".pdf" => "application/pdf",
        ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        ".png" => "image/png",
        ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".csv" => "text/csv",
        ".xml" => "application/xml",
        ".mhtml" => "message/rfc822",
        ".tif" or ".tiff" => "image/tiff",
        ".zip" => "application/zip",
        _ => "application/octet-stream"
    };

    /// <summary>
    /// The data asset key of a semantic model: <c>powerbi.&lt;workspace&gt;.&lt;dataset&gt;</c>, each part lower-cased with
    /// everything but letters, digits, '_' and '-' turned into '_'.
    /// </summary>
    public static string AssetKey(string workspace, string dataset) => $"powerbi.{AssetPart(workspace)}.{AssetPart(dataset)}";

    /// <summary>
    /// One part of an asset key: "Satış Raporu" becomes "satis_raporu".
    /// </summary>
    public static string AssetPart(string text)
    {
        var normalized = (text ?? "").Trim().Replace('ı', 'i').Replace('İ', 'I').Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder();

        foreach (var c in normalized)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
                continue;

            var lower = char.ToLowerInvariant(c);

            if (lower is >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-')
                builder.Append(lower);
            else if (builder.Length > 0 && builder[^1] != '_')
                builder.Append('_');
        }

        var part = builder.ToString().Trim('_');

        return part.Length == 0 ? "unnamed" : part;
    }

    /// <summary>Whether the text is an id (a GUID) rather than a name.</summary>
    public static bool IsId(string text) => Guid.TryParse(text?.Trim(), out _);

    /// <summary>
    /// The OData filter literal of a name: quotes doubled.
    /// </summary>
    public static string ODataString(string text) => "'" + (text ?? "").Replace("'", "''") + "'";

    private static string DaxError(JsonNode error)
    {
        if (error == null)
            return null;

        var details = error["pbi.error"]?["details"] as JsonArray;
        var detail = details?.Select(d => CloudJobMapping.Text(d?["detail"]?["value"])).FirstOrDefault(d => !string.IsNullOrWhiteSpace(d));
        var code = CloudJobMapping.Text(error["code"]) ?? CloudJobMapping.Text(error["pbi.error"]?["code"]);
        var message = detail ?? CloudJobMapping.Text(error["message"]);

        return string.IsNullOrWhiteSpace(message) ? code ?? error.ToJsonString() : string.IsNullOrWhiteSpace(code) ? message : $"{code}: {message}";
    }

    private static object Value(JsonNode node) => node switch
    {
        null => null,
        JsonValue value when value.TryGetValue<bool>(out var b) => b,
        JsonValue value when value.TryGetValue<long>(out var l) => l,
        JsonValue value when value.TryGetValue<decimal>(out var d) => d,
        JsonValue value when value.TryGetValue<double>(out var f) => f,
        JsonValue value when value.TryGetValue<string>(out var s) => s,
        _ => node.ToJsonString()
    };

    private static string Upper(string value) => (value ?? "").Trim().ToUpperInvariant();
}
