using ContainerWorker.Jobs;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace ContainerWorker.Services;

/// <summary>
/// Reads dbt's <c>target/run_results.json</c> into a <see cref="DbtRunResult"/> and writes the failure summary of a run.
/// </summary>
public static class DbtRunResults
{
    // Statuses of a node that make the run fail. A warning ("warn") is a success.
    private static readonly HashSet<string> _failedStatuses = new(StringComparer.OrdinalIgnoreCase) { "error", "fail", "runtime error" };

    /// <summary>
    /// Whether a node status is a failure.
    /// </summary>
    public static bool IsFailure(string status) => status != null && _failedStatuses.Contains(status);

    /// <summary>
    /// Reads run_results.json. Nodes are listed failures first, then warnings, then the rest in dbt's order, up to
    /// <paramref name="maxNodes"/> (0 = all); the counts cover every node.
    /// </summary>
    /// <exception cref="JsonException">If the file is not run_results.json.</exception>
    public static DbtRunResult Parse(string json, string command, int maxNodes)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            throw new JsonException("The file has no results list; it is not dbt's run_results.json.");

        var result = new DbtRunResult
        {
            Command = command,
            ElapsedSeconds = Number(root, "elapsed_time") ?? 0,
            DbtVersion = root.TryGetProperty("metadata", out var metadata) ? Text(metadata, "dbt_version") : null,
            InvocationId = metadata.ValueKind == JsonValueKind.Object ? Text(metadata, "invocation_id") : null,
        };

        var nodes = new List<DbtNodeResult>();

        foreach (var item in results.EnumerateArray())
        {
            var uniqueId = Text(item, "unique_id") ?? string.Empty;
            var parts = uniqueId.Split('.');
            var status = Text(item, "status") ?? "unknown";

            var node = new DbtNodeResult
            {
                UniqueId = uniqueId,
                ResourceType = parts.Length > 0 ? parts[0] : null,
                Name = parts.Length > 2 ? string.Join('.', parts.Skip(2)) : uniqueId,
                Status = status,
                ExecutionTimeSeconds = Math.Round(Number(item, "execution_time") ?? 0, 3),
                Failures = item.TryGetProperty("failures", out var failures) && failures.ValueKind == JsonValueKind.Number ? failures.GetInt64() : null,
                Message = Text(item, "message"),
                RelationName = Text(item, "relation_name"),
            };

            if (item.TryGetProperty("adapter_response", out var adapterResponse) && adapterResponse.ValueKind == JsonValueKind.Object
                && adapterResponse.TryGetProperty("rows_affected", out var rows) && rows.ValueKind == JsonValueKind.Number && rows.TryGetInt64(out var count))
                node.RowsAffected = count;

            if (item.TryGetProperty("timing", out var timing) && timing.ValueKind == JsonValueKind.Array)
            {
                foreach (var step in timing.EnumerateArray())
                {
                    // "compile" then "execute": the node's span is the start of the first and the end of the last.
                    node.StartedAt ??= Date(step, "started_at");
                    node.CompletedAt = Date(step, "completed_at") ?? node.CompletedAt;
                }
            }

            result.StatusCounts[status] = result.StatusCounts.GetValueOrDefault(status) + 1;
            nodes.Add(node);
        }

        result.Total = nodes.Count;
        result.Success = !nodes.Any(n => IsFailure(n.Status));

        var ordered = nodes.Select((n, i) => (Node: n, Index: i))
                           .OrderBy(x => IsFailure(x.Node.Status) ? 0 : string.Equals(x.Node.Status, "warn", StringComparison.OrdinalIgnoreCase) ? 1 : 2)
                           .ThenBy(x => x.Index)
                           .Select(x => x.Node);

        result.Results = maxNodes > 0 ? [.. ordered.Take(maxNodes)] : [.. ordered];
        result.ResultsTruncated = result.Results.Count < nodes.Count;
        result.Summary = Summarize(result.StatusCounts, result.Total);

        return result;
    }

    /// <summary>
    /// A line such as "PASS=40 WARN=1 ERROR=0 SKIP=0 TOTAL=41", the way dbt ends its own output.
    /// </summary>
    public static string Summarize(IReadOnlyDictionary<string, int> counts, int total)
    {
        int Count(params string[] statuses) => statuses.Sum(s => counts.GetValueOrDefault(s));

        return $"PASS={Count("success", "pass")} WARN={Count("warn")} ERROR={Count("error", "fail", "runtime error")} SKIP={Count("skipped")} TOTAL={total}";
    }

    /// <summary>
    /// The message of a failed run: the summary and each failed node with dbt's message, at most <paramref name="maxNodes"/> of them.
    /// </summary>
    public static string DescribeFailure(DbtRunResult result, int maxNodes = 10)
    {
        var failed = result.Results.Where(n => IsFailure(n.Status)).ToList();
        var text = new StringBuilder();

        text.Append(CultureInfo.InvariantCulture, $"dbt {result.Command} failed: {failed.Count} node(s) failed ({result.Summary}).");

        foreach (var node in failed.Take(maxNodes))
        {
            var message = string.IsNullOrWhiteSpace(node.Message) ? node.Status : node.Message.Trim();

            if (message.Length > 500)
                message = message[..500] + "...";

            text.Append('\n').Append(CultureInfo.InvariantCulture, $"- {node.ResourceType} {node.Name}: {node.Status}: {message}");
        }

        if (failed.Count > maxNodes)
            text.Append('\n').Append(CultureInfo.InvariantCulture, $"... and {failed.Count - maxNodes} more.");

        return text.ToString();
    }

    private static string Text(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static double? Number(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDouble() : null;

    private static DateTimeOffset? Date(JsonElement element, string name)
        => Text(element, name) is { } text && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date) ? date : null;
}
