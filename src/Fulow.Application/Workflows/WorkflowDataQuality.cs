using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Fulow.Application.Workflows;

/// <summary>
/// What a data quality check found.
/// </summary>
/// <param name="Result">The report, as JSON: <c>{ passed, rows, failed, warnings, checks: [...] }</c>.</param>
/// <param name="Error">Why the step fails: the checks of severity error that did not pass; null when it passes.</param>
public sealed record WorkflowDataQualityOutcome(string Result, string Error);

/// <summary>
/// The quality mode of a Transform node: checks on a list of rows that an earlier step returned (a query, a file, an
/// API), so a load stops before bad data goes further. Evaluated in the engine; no worker runs it.
/// </summary>
/// <remarks>
/// <para>The configuration is <c>{ mode: "quality", source, checks: [ { kind, field, min, max, values, pattern,
/// maxAgeMinutes, severity, name } ] }</c>. <c>source</c> is a dotted path to the rows, for example
/// <c>steps.load.result.rows</c>; a field is a dotted path inside a row.</para>
/// <list type="bullet">
/// <item><c>rowCount</c>: the number of rows is between <c>min</c> and <c>max</c> (either may be left out).</item>
/// <item><c>notNull</c>: every row has a value in <c>field</c>; an empty text counts as missing.</item>
/// <item><c>unique</c>: no two rows have the same value in <c>field</c>.</item>
/// <item><c>range</c>: the value in <c>field</c> is a number between <c>min</c> and <c>max</c>.</item>
/// <item><c>accepted</c>: the value in <c>field</c> is one of <c>values</c>.</item>
/// <item><c>pattern</c>: the value in <c>field</c> matches the regular expression <c>pattern</c>.</item>
/// <item><c>freshness</c>: the newest date in <c>field</c> is at most <c>maxAgeMinutes</c> old.</item>
/// </list>
/// <para>A check of severity <c>error</c> (the default) that fails fails the step, which then takes its error port; one of
/// severity <c>warn</c> is only reported. The report is the step's result either way. A missing value counts only in
/// <c>notNull</c>; the other field checks skip it.</para>
/// </remarks>
public static class WorkflowDataQuality
{
    /// <summary>The mode name.</summary>
    public const string Mode = "quality";

    /// <summary>The kinds of check.</summary>
    public static readonly IReadOnlyList<string> Kinds = ["rowCount", "notNull", "unique", "range", "accepted", "pattern", "freshness"];

    private const int _maxChecks = 50;
    private const int _maxSamples = 5;
    private const int _maxAcceptedValues = 200;
    private static readonly TimeSpan _patternTimeout = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Checks a configuration.
    /// </summary>
    /// <exception cref="FormatException">It is malformed.</exception>
    public static void Validate(JsonObject config) => ReadChecks(config);

    /// <summary>
    /// Runs the checks of a configuration on a document.
    /// </summary>
    /// <param name="config">Configuration of the node.</param>
    /// <param name="document">The document the run's expressions read, as JSON.</param>
    /// <param name="now">The time freshness is measured against.</param>
    /// <exception cref="FormatException">The configuration is malformed or the source is not a list.</exception>
    public static WorkflowDataQualityOutcome Run(JsonObject config, string document, DateTime now)
    {
        var (source, checks) = ReadChecks(config);

        JsonNode root;

        try
        {
            root = string.IsNullOrWhiteSpace(document) ? new JsonObject() : JsonNode.Parse(document);
        }
        catch (JsonException ex)
        {
            throw new FormatException($"The data the check reads is not valid JSON: {ex.Message}");
        }

        var rows = (source == null ? root : Navigate(root, source)) switch
        {
            JsonArray array => array,
            null => throw new FormatException($"Config.source: Nothing is at {source}. Run the step that returns the rows first."),
            _ => throw new FormatException($"Config.source: {source ?? "$"} is not a list of rows."),
        };

        var results = new JsonArray();
        var failures = new List<string>();
        var warnings = 0;

        foreach (var check in checks)
        {
            var (passed, failing, samples, message) = Evaluate(check, rows, now);

            results.Add(new JsonObject
            {
                ["name"] = check.Name,
                ["kind"] = check.Kind,
                ["field"] = check.Field,
                ["severity"] = check.Severity,
                ["passed"] = passed,
                ["failing"] = failing,
                ["samples"] = samples,
                ["message"] = message,
            });

            if (passed)
                continue;

            if (check.Severity == "warn")
                warnings++;
            else
                failures.Add($"{check.Name}: {message}");
        }

        var report = new JsonObject
        {
            ["passed"] = failures.Count == 0,
            ["rows"] = rows.Count,
            ["failed"] = failures.Count,
            ["warnings"] = warnings,
            ["checks"] = results,
        };

        var error = failures.Count == 0 ? null : $"{failures.Count} data quality check(s) failed. {string.Join(" ", failures)}";

        return new WorkflowDataQualityOutcome(report.ToJsonString(), error);
    }

    private sealed record Check(string Name, string Kind, string Field, double? Min, double? Max, HashSet<string> Values, Regex Pattern, double? MaxAgeMinutes, string Severity);

    private static (string Source, List<Check> Checks) ReadChecks(JsonObject config)
    {
        var source = Text(config?["source"]);

        if (source is "" or "$")
            source = null;

        if (source != null && !IsPath(source))
            throw new FormatException("Config.source: Use a dotted path such as steps.load.result.rows.");

        if (config?["checks"] is not JsonArray list || list.Count == 0)
            throw new FormatException("Config.checks: Add at least one check.");

        if (list.Count > _maxChecks)
            throw new FormatException($"Config.checks: Use at most {_maxChecks} checks.");

        var checks = new List<Check>();
        var names = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < list.Count; i++)
        {
            var path = $"Config.checks[{i}]";

            if (list[i] is not JsonObject item)
                throw new FormatException($"{path}: It must be an object.");

            var kind = Text(item["kind"]);

            if (!Kinds.Contains(kind))
                throw new FormatException($"{path}.kind: Use one of {string.Join(", ", Kinds)}.");

            var field = Text(item["field"]);

            if (kind != "rowCount" && (string.IsNullOrEmpty(field) || !IsPath(field)))
                throw new FormatException($"{path}.field: Give the field the check reads, as a dotted path.");

            var severity = Text(item["severity"]) ?? "error";

            if (severity is not ("error" or "warn"))
                throw new FormatException($"{path}.severity: Use error or warn.");

            var min = Number(item["min"], $"{path}.min");
            var max = Number(item["max"], $"{path}.max");

            if (min > max)
                throw new FormatException($"{path}: min is larger than max.");

            if (kind is "rowCount" or "range" && min == null && max == null)
                throw new FormatException($"{path}: Give min, max or both.");

            HashSet<string> values = null;

            if (kind == "accepted")
            {
                if (item["values"] is not JsonArray accepted || accepted.Count == 0)
                    throw new FormatException($"{path}.values: List the accepted values.");

                if (accepted.Count > _maxAcceptedValues)
                    throw new FormatException($"{path}.values: Use at most {_maxAcceptedValues} values.");

                values = new HashSet<string>(accepted.Select(Key), StringComparer.Ordinal);
            }

            Regex pattern = null;

            if (kind == "pattern")
            {
                var text = Text(item["pattern"]);

                if (string.IsNullOrEmpty(text))
                    throw new FormatException($"{path}.pattern: Give the regular expression values must match.");

                try
                {
                    pattern = new Regex(text, RegexOptions.CultureInvariant, _patternTimeout);
                }
                catch (ArgumentException ex)
                {
                    throw new FormatException($"{path}.pattern: {ex.Message}");
                }
            }

            var maxAge = Number(item["maxAgeMinutes"], $"{path}.maxAgeMinutes");

            if (kind == "freshness" && maxAge is not > 0)
                throw new FormatException($"{path}.maxAgeMinutes: Give how old the newest row may be, in minutes.");

            var name = Text(item["name"]);

            if (string.IsNullOrEmpty(name))
                name = field == null ? kind : $"{kind} {field}";

            // Two checks of the same kind on the same field get a number, so every line of the report can be told apart.
            var unique = name;

            for (var n = 2; !names.Add(unique); n++)
                unique = $"{name} ({n})";

            checks.Add(new Check(unique, kind, field, min, max, values, pattern, maxAge, severity));
        }

        return (source, checks);
    }

    private static (bool Passed, int Failing, JsonArray Samples, string Message) Evaluate(Check check, JsonArray rows, DateTime now)
    {
        if (check.Kind == "rowCount")
        {
            var count = rows.Count;
            var ok = (check.Min == null || count >= check.Min) && (check.Max == null || count <= check.Max);

            return (ok, ok ? 0 : 1, [], ok ? $"{count} rows." : $"{count} rows; expected {Bounds(check)}.");
        }

        var samples = new JsonArray();
        var failing = 0;

        void Fail(int index, JsonNode value)
        {
            failing++;

            if (samples.Count < _maxSamples)
                samples.Add(new JsonObject { ["row"] = index, ["value"] = value?.DeepClone() });
        }

        switch (check.Kind)
        {
            case "notNull":
                for (var i = 0; i < rows.Count; i++)
                {
                    var value = Navigate(rows[i], check.Field);

                    if (IsMissing(value))
                        Fail(i, value);
                }

                return (failing == 0, failing, samples, failing == 0 ? "Every row has a value." : $"{failing} row(s) have no {check.Field}.");

            case "unique":
                var seen = new Dictionary<string, int>(StringComparer.Ordinal);

                for (var i = 0; i < rows.Count; i++)
                {
                    var value = Navigate(rows[i], check.Field);

                    if (IsMissing(value))
                        continue;

                    if (!seen.TryAdd(Key(value), i))
                        Fail(i, value);
                }

                return (failing == 0, failing, samples, failing == 0 ? "Every value is unique." : $"{failing} row(s) repeat a {check.Field} of an earlier row.");

            case "range":
                for (var i = 0; i < rows.Count; i++)
                {
                    var value = Navigate(rows[i], check.Field);

                    if (IsMissing(value))
                        continue;

                    if (ToNumber(value) is not double number || (check.Min != null && number < check.Min) || (check.Max != null && number > check.Max))
                        Fail(i, value);
                }

                return (failing == 0, failing, samples, failing == 0 ? $"Every value is {Bounds(check)}." : $"{failing} row(s) have a {check.Field} that is not a number {Bounds(check)}.");

            case "accepted":
                for (var i = 0; i < rows.Count; i++)
                {
                    var value = Navigate(rows[i], check.Field);

                    if (!IsMissing(value) && !check.Values.Contains(Key(value)))
                        Fail(i, value);
                }

                return (failing == 0, failing, samples, failing == 0 ? "Every value is accepted." : $"{failing} row(s) have a {check.Field} that is not in the list.");

            case "pattern":
                for (var i = 0; i < rows.Count; i++)
                {
                    var value = Navigate(rows[i], check.Field);

                    if (IsMissing(value))
                        continue;

                    bool matches;

                    try
                    {
                        matches = check.Pattern.IsMatch(Key(value));
                    }
                    catch (RegexMatchTimeoutException)
                    {
                        matches = false;
                    }

                    if (!matches)
                        Fail(i, value);
                }

                return (failing == 0, failing, samples, failing == 0 ? "Every value matches." : $"{failing} row(s) have a {check.Field} that does not match the pattern.");

            case "freshness":
                DateTime? newest = null;

                for (var i = 0; i < rows.Count; i++)
                {
                    if (ToDate(Navigate(rows[i], check.Field)) is DateTime date && (newest == null || date > newest))
                        newest = date;
                }

                if (newest == null)
                    return (false, 1, [], $"No row has a date in {check.Field}.");

                var age = (now - newest.Value).TotalMinutes;
                var fresh = age <= check.MaxAgeMinutes;
                var text = newest.Value.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

                return (fresh, fresh ? 0 : 1, [], fresh
                    ? $"The newest row is from {text}."
                    : $"The newest row is from {text}, {Math.Round(age).ToString(CultureInfo.InvariantCulture)} minutes ago; at most {check.MaxAgeMinutes.Value.ToString(CultureInfo.InvariantCulture)} allowed.");

            default:
                throw new FormatException($"Unknown check kind {check.Kind}.");
        }
    }

    /// <summary>
    /// The node at a dotted path; numeric segments index lists.
    /// </summary>
    private static JsonNode Navigate(JsonNode node, string path)
    {
        foreach (var segment in path.Split('.'))
        {
            node = node switch
            {
                JsonObject obj => obj[segment],
                JsonArray array when int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index < array.Count => array[index],
                _ => null,
            };

            if (node == null)
                return null;
        }

        return node;
    }

    private static bool IsMissing(JsonNode value)
        => value == null || (value is JsonValue v && v.GetValueKind() == JsonValueKind.String && string.IsNullOrWhiteSpace(v.GetValue<string>()));

    /// <summary>
    /// A value as text for comparing: strings as they are, everything else as JSON, so 1 and "1" are different values.
    /// </summary>
    private static string Key(JsonNode value) => value is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : value?.ToJsonString() ?? "null";

    private static double? ToNumber(JsonNode value)
    {
        if (value is not JsonValue v)
            return null;

        return v.GetValueKind() switch
        {
            JsonValueKind.Number => v.GetValue<double>(),
            JsonValueKind.String when double.TryParse(v.GetValue<string>(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => null,
        };
    }

    private static DateTime? ToDate(JsonNode value)
    {
        if (value is not JsonValue v || v.GetValueKind() != JsonValueKind.String)
            return null;

        return DateTimeOffset.TryParse(v.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date) ? date.UtcDateTime : null;
    }

    private static string Bounds(Check check) => (check.Min, check.Max) switch
    {
        (double min, double max) => $"between {min.ToString(CultureInfo.InvariantCulture)} and {max.ToString(CultureInfo.InvariantCulture)}",
        (double min, null) => $"at least {min.ToString(CultureInfo.InvariantCulture)}",
        (null, double max) => $"at most {max.ToString(CultureInfo.InvariantCulture)}",
        _ => "any",
    };

    private static double? Number(JsonNode node, string path)
    {
        if (node == null || (node is JsonValue s && s.GetValueKind() == JsonValueKind.String && string.IsNullOrWhiteSpace(s.GetValue<string>())))
            return null;

        return ToNumber(node) ?? throw new FormatException($"{path}: It must be a number.");
    }

    private static bool IsPath(string path) => path.Split('.').All(s => s.Length > 0 && !s.Contains('`'));

    private static string Text(JsonNode node) => node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>().Trim() : null;
}
