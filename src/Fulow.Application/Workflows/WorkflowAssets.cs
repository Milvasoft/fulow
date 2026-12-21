using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Fulow.Application.Workflows;

/// <summary>
/// The data assets steps declare: their keys and what a step that writes one reports about it.
/// </summary>
/// <remarks>
/// A key is a lowercase dotted name such as <c>dwh.staging.orders</c> or <c>s3.raw.events</c>: one to ten parts of
/// lowercase letters, digits, <c>_</c> and <c>-</c>, each starting with a letter or a digit, at most 200 characters.
/// </remarks>
public static partial class WorkflowAssets
{
    /// <summary>Most assets a step may read, and most it may write.</summary>
    public const int MaxPerList = 20;

    /// <summary>Longest key.</summary>
    public const int MaxKeyLength = 200;

    [GeneratedRegex(@"^[a-z0-9][a-z0-9_\-]*(\.[a-z0-9][a-z0-9_\-]*){0,9}$")]
    private static partial Regex KeyPattern();

    /// <summary>
    /// Whether a text is a valid asset key.
    /// </summary>
    public static bool IsValidKey(string key) => !string.IsNullOrEmpty(key) && key.Length <= MaxKeyLength && KeyPattern().IsMatch(key);

    /// <summary>
    /// Checks the assets of a step.
    /// </summary>
    /// <exception cref="FormatException">A list is too long, or a key is not valid or repeated.</exception>
    public static void Validate(WorkflowStepAssets assets)
    {
        if (assets == null)
            return;

        ValidateKeys(assets.Reads, "Assets.reads");
        ValidateKeys(assets.Writes, "Assets.writes");
    }

    /// <summary>
    /// Checks a list of asset keys.
    /// </summary>
    /// <param name="keys">The keys; null is an empty list.</param>
    /// <param name="path">Where they are, for the message.</param>
    /// <param name="max">Most keys.</param>
    /// <exception cref="FormatException">The list is too long, or a key is not valid or repeated.</exception>
    public static void ValidateKeys(IReadOnlyCollection<string> keys, string path, int max = MaxPerList)
    {
        if (keys == null)
            return;

        if (keys.Count > max)
            throw new FormatException($"{path}: At most {max} assets.");

        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var key in keys)
        {
            if (!IsValidKey(key))
                throw new FormatException($"{path}: '{key}' is not an asset key. Use lowercase dotted names such as dwh.mart.daily_sales: letters, digits, _ and -, parts separated by dots.");

            if (!seen.Add(key))
                throw new FormatException($"{path}: '{key}' is listed twice.");
        }
    }

    /// <summary>
    /// The assets as stored: empty lists dropped, null when nothing is left.
    /// </summary>
    public static WorkflowStepAssets Normalize(WorkflowStepAssets assets)
    {
        if (assets == null)
            return null;

        var reads = assets.Reads is { Count: > 0 } r ? r.Select(k => k?.Trim()).Where(k => !string.IsNullOrEmpty(k)).Distinct(StringComparer.Ordinal).ToList() : null;
        var writes = assets.Writes is { Count: > 0 } w ? w.Select(k => k?.Trim()).Where(k => !string.IsNullOrEmpty(k)).Distinct(StringComparer.Ordinal).ToList() : null;

        reads = reads is { Count: > 0 } ? reads : null;
        writes = writes is { Count: > 0 } ? writes : null;

        return reads == null && writes == null ? null : new WorkflowStepAssets { Reads = reads, Writes = writes };
    }

    /// <summary>
    /// The number of rows a step reports in its result: a <c>rowCount</c> (or <c>row_count</c>, <c>rowsAffected</c>)
    /// number, else the length of a <c>rows</c> list, else the length of the result when it is a list. Null when the
    /// result says nothing about rows.
    /// </summary>
    public static long? ReadRowCount(string result)
    {
        if (string.IsNullOrWhiteSpace(result) || result.Length > 4_000_000)
            return null;

        JsonNode node;

        try
        {
            node = JsonNode.Parse(result);
        }
        catch (JsonException)
        {
            return null;
        }

        switch (node)
        {
            case JsonArray array:
                return array.Count;

            case JsonObject obj:
                foreach (var name in (string[])["rowCount", "row_count", "rowsAffected", "affectedRows"])
                {
                    if (obj[name] is JsonValue value && value.TryGetValue<long>(out var count))
                        return count;

                    if (obj[name] is JsonValue d && d.TryGetValue<double>(out var real) && real >= 0 && real == Math.Floor(real))
                        return (long)real;
                }

                return obj["rows"] is JsonArray rows ? rows.Count : null;

            default:
                return null;
        }
    }
}
