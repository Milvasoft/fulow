using Milvasoft.Fulow.Sdk.Worker.Exceptions;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ScriptWorker.Services;

/// <summary>
/// The error of a notebook cell.
/// </summary>
public sealed class NotebookCellError
{
    /// <summary>
    /// Exception type, e.g. <c>ValueError</c>.
    /// </summary>
    public string Name { get; init; }

    /// <summary>
    /// Exception message.
    /// </summary>
    public string Value { get; init; }

    /// <summary>
    /// The traceback, without terminal colours.
    /// </summary>
    public string Traceback { get; init; }
}

/// <summary>
/// What an executed notebook says about its run.
/// </summary>
public sealed class NotebookSummary
{
    /// <summary>
    /// Code cells of the notebook, the injected parameters cell included.
    /// </summary>
    public int CodeCells { get; init; }

    /// <summary>
    /// Code cells that ran, the failed one included.
    /// </summary>
    public int CellsRun { get; init; }

    /// <summary>
    /// Index of the failed cell in the notebook as it was given (0-based, the injected parameters cell and papermill's
    /// error notes not counted); null when no cell failed.
    /// </summary>
    public int? FailedCellIndex { get; init; }

    /// <summary>
    /// Execution count of the failed cell, the N of <c>In [N]</c>.
    /// </summary>
    public int? FailedExecutionCount { get; init; }

    /// <summary>
    /// The error of the failed cell.
    /// </summary>
    public NotebookCellError Error { get; init; }

    /// <summary>
    /// Text output of the last cell that ran (standard output and its result), without output lines.
    /// </summary>
    public string LastOutput { get; init; }

    /// <summary>
    /// Every line the cells wrote to standard output, in order; output lines are taken from these.
    /// </summary>
    public List<string> StdoutLines { get; init; } = [];
}

/// <summary>
/// Reads, checks and changes Jupyter notebooks (nbformat 4): injects parameters the way papermill does and reads the
/// outcome of an executed notebook.
/// </summary>
public static partial class NotebookDocument
{
    /// <summary>
    /// Tag of the cell that holds a notebook's default parameters.
    /// </summary>
    public const string ParametersTag = "parameters";

    /// <summary>
    /// Tag of the cell the parameters are injected in.
    /// </summary>
    public const string InjectedParametersTag = "injected-parameters";

    /// <summary>
    /// Tag papermill gives the notes it adds about a failure.
    /// </summary>
    public const string PapermillErrorTag = "papermill-error-cell-tag";

    private const int _maxTextChars = 8192;

    private static readonly HashSet<string> _pythonKeywords =
    [
        "False", "None", "True", "and", "as", "assert", "async", "await", "break", "class", "continue", "def", "del", "elif", "else", "except",
        "finally", "for", "from", "global", "if", "import", "in", "is", "lambda", "nonlocal", "not", "or", "pass", "raise", "return", "try",
        "while", "with", "yield"
    ];

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant)]
    private static partial Regex IdentifierRegex();

    [GeneratedRegex(@"\x1B\[[0-9;?]*[ -/]*[@-~]", RegexOptions.CultureInvariant)]
    private static partial Regex AnsiRegex();

    /// <summary>
    /// Parses <paramref name="json"/> as a Python notebook in nbformat 4.
    /// </summary>
    public static JsonObject Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new PermanentJobException("The notebook is empty.");

        JsonNode node;

        try
        {
            node = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { MaxDepth = 256 });
        }
        catch (JsonException ex)
        {
            throw new PermanentJobException($"The notebook is not valid JSON: {ex.Message}");
        }

        if (node is not JsonObject notebook || notebook["cells"] is not JsonArray)
            throw new PermanentJobException("The notebook is not a Jupyter notebook: it has no 'cells' list.");

        if (notebook["nbformat"] is not JsonValue format || !format.TryGetValue<int>(out var version) || version != 4)
            throw new PermanentJobException("Only notebooks in nbformat 4 can be run; save the notebook with a current Jupyter.");

        var language = Str(notebook["metadata"]?["kernelspec"]?["language"]) ?? Str(notebook["metadata"]?["language_info"]?["name"]);

        if (language != null && !language.Equals("python", StringComparison.OrdinalIgnoreCase))
            throw new PermanentJobException($"The notebook is in {language}; only Python notebooks can be run.");

        return notebook;
    }

    /// <summary>
    /// Injects <paramref name="parameters"/> as a code cell tagged <c>injected-parameters</c> right after the cell tagged
    /// <c>parameters</c>, as papermill does, so they override its defaults. Without such a cell the parameters go first.
    /// A cell injected by an earlier run is replaced. Returns whether the notebook had a parameters cell.
    /// </summary>
    public static bool InjectParameters(JsonObject notebook, IReadOnlyDictionary<string, JsonElement> parameters)
    {
        var cells = notebook["cells"].AsArray();

        for (var i = cells.Count - 1; i >= 0; i--)
        {
            if (HasTag(cells[i], InjectedParametersTag))
                cells.RemoveAt(i);
        }

        var parametersCell = -1;

        for (var i = 0; i < cells.Count; i++)
        {
            if (HasTag(cells[i], ParametersTag))
            {
                parametersCell = i;
                break;
            }
        }

        if (parameters == null || parameters.Count == 0)
            return parametersCell >= 0;

        var source = new StringBuilder("# Parameters\n");

        foreach (var (name, value) in parameters)
        {
            if (name == null || !IdentifierRegex().IsMatch(name) || _pythonKeywords.Contains(name))
                throw new PermanentJobException($"Parameter '{name}' is not a Python variable name.");

            source.Append(name).Append(" = ").Append(ToPythonLiteral(value)).Append('\n');
        }

        var cell = new JsonObject
        {
            ["cell_type"] = "code",
            ["execution_count"] = null,
            ["metadata"] = new JsonObject { ["tags"] = new JsonArray(InjectedParametersTag) },
            ["outputs"] = new JsonArray(),
            ["source"] = source.ToString(),
        };

        // nbformat 4.5 and later need an id on every cell.
        if (notebook["nbformat_minor"] is JsonValue minor && minor.TryGetValue<int>(out var minorVersion) && minorVersion >= 5)
            cell["id"] = "injected-parameters-" + Guid.NewGuid().ToString("N")[..8];

        cells.Insert(parametersCell + 1, cell);

        return parametersCell >= 0;
    }

    /// <summary>
    /// A Python literal of a JSON value: <c>"text"</c>, <c>42</c>, <c>True</c>, <c>None</c>, <c>[1, 2]</c>, <c>{"a": 1}</c>.
    /// </summary>
    public static string ToPythonLiteral(JsonElement value)
    {
        var builder = new StringBuilder();
        WriteLiteral(builder, value);

        return builder.ToString();
    }

    /// <summary>
    /// Reads the outcome of an executed notebook: how many cells ran, the cell that failed and its error, the output of
    /// the last cell and every standard output line.
    /// </summary>
    public static NotebookSummary Summarize(string executedJson)
    {
        JsonObject notebook;

        try
        {
            notebook = JsonNode.Parse(executedJson, documentOptions: new JsonDocumentOptions { MaxDepth = 256 }) as JsonObject;
        }
        catch (JsonException)
        {
            notebook = null;
        }

        if (notebook?["cells"] is not JsonArray cells)
            throw new InvalidDataException("The executed notebook could not be read.");

        var codeCells = 0;
        var ran = 0;
        var authorIndex = -1;
        int? failedIndex = null;
        int? failedCount = null;
        NotebookCellError error = null;
        JsonNode lastRan = null;
        var stdout = new List<string>();

        foreach (var cell in cells)
        {
            if (cell is not JsonObject)
                continue;

            var papermillNote = HasTag(cell, PapermillErrorTag);
            var injected = HasTag(cell, InjectedParametersTag);

            // Indexes are those of the notebook as given: without the injected cell and papermill's notes.
            if (!papermillNote && !injected)
                authorIndex++;

            if (Str(cell["cell_type"]) != "code")
                continue;

            codeCells++;

            var status = Str(cell["metadata"]?["papermill"]?["status"]);
            var executionCount = cell["execution_count"] is JsonValue count && count.TryGetValue<int>(out var n) ? n : (int?)null;
            var outputs = cell["outputs"] as JsonArray ?? [];
            var errorOutput = outputs.FirstOrDefault(o => Str(o?["output_type"]) == "error");
            var hasRun = status is "completed" or "failed" || executionCount != null || errorOutput != null;

            if (!hasRun)
                continue;

            ran++;
            lastRan = cell;

            foreach (var output in outputs)
            {
                if (Str(output?["output_type"]) == "stream" && Str(output["name"]) == "stdout")
                    stdout.AddRange(SplitLines(TextOf(output["text"])));
            }

            if (failedIndex == null && (errorOutput != null || status == "failed"))
            {
                // The injected cell failing is a bad parameter value, not a cell of the notebook: it is reported as -1.
                failedIndex = injected ? -1 : authorIndex;
                failedCount = executionCount;
                error = errorOutput == null ? null : new NotebookCellError
                {
                    Name = Str(errorOutput["ename"]),
                    Value = Str(errorOutput["evalue"]),
                    Traceback = Tail(StripAnsi(string.Join('\n', (errorOutput["traceback"] as JsonArray ?? []).Select(l => Str(l))))),
                };
            }
        }

        return new NotebookSummary
        {
            CodeCells = codeCells,
            CellsRun = ran,
            FailedCellIndex = failedIndex,
            FailedExecutionCount = failedCount,
            Error = error,
            LastOutput = lastRan == null ? null : LastTextOf(lastRan),
            StdoutLines = stdout,
        };
    }

    private static string LastTextOf(JsonNode cell)
    {
        var text = new StringBuilder();

        foreach (var output in cell["outputs"] as JsonArray ?? [])
        {
            var type = Str(output?["output_type"]);

            var part = type switch
            {
                "stream" when Str(output["name"]) == "stdout" => TextOf(output["text"]),
                "execute_result" or "display_data" => TextOf(output["data"]?["text/plain"]),
                _ => null,
            };

            if (string.IsNullOrEmpty(part))
                continue;

            foreach (var line in SplitLines(part))
            {
                if (!ScriptOutputs.IsOutputLine(line))
                    text.Append(line).Append('\n');
            }
        }

        var result = text.ToString().TrimEnd('\n');

        return result.Length == 0 ? null : Tail(result);
    }

    private static string Str(JsonNode node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static bool HasTag(JsonNode cell, string tag)
        => cell?["metadata"]?["tags"] is JsonArray tags && tags.Any(t => t is JsonValue v && v.TryGetValue<string>(out var s) && s == tag);

    /// <summary>
    /// Multi-line text of nbformat: a string or a list of strings.
    /// </summary>
    private static string TextOf(JsonNode node) => node switch
    {
        JsonValue value when value.TryGetValue<string>(out var text) => text,
        JsonArray parts => string.Concat(parts.Select(p => p is JsonValue v && v.TryGetValue<string>(out var s) ? s : string.Empty)),
        _ => null,
    };

    private static IEnumerable<string> SplitLines(string text) => string.IsNullOrEmpty(text) ? [] : text.Replace("\r\n", "\n").TrimEnd('\n').Split('\n');

    private static string StripAnsi(string text) => AnsiRegex().Replace(text ?? string.Empty, string.Empty);

    private static string Tail(string text) => text.Length > _maxTextChars ? text[^_maxTextChars..] : text;

    private static void WriteLiteral(StringBuilder builder, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                WriteString(builder, value.GetString());
                break;
            case JsonValueKind.Number:
                builder.Append(value.GetRawText());
                break;
            case JsonValueKind.True:
                builder.Append("True");
                break;
            case JsonValueKind.False:
                builder.Append("False");
                break;
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                builder.Append("None");
                break;
            case JsonValueKind.Array:
                builder.Append('[');
                var first = true;

                foreach (var item in value.EnumerateArray())
                {
                    if (!first)
                        builder.Append(", ");

                    WriteLiteral(builder, item);
                    first = false;
                }

                builder.Append(']');
                break;
            case JsonValueKind.Object:
                builder.Append('{');
                var firstProperty = true;

                foreach (var property in value.EnumerateObject())
                {
                    if (!firstProperty)
                        builder.Append(", ");

                    WriteString(builder, property.Name);
                    builder.Append(": ");
                    WriteLiteral(builder, property.Value);
                    firstProperty = false;
                }

                builder.Append('}');
                break;
        }
    }

    private static void WriteString(StringBuilder builder, string text)
    {
        builder.Append('"');

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];

            switch (c)
            {
                case '\\': builder.Append(@"\\"); break;
                case '"': builder.Append("\\\""); break;
                case '\n': builder.Append(@"\n"); break;
                case '\r': builder.Append(@"\r"); break;
                case '\t': builder.Append(@"\t"); break;
                default:
                    if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                    {
                        builder.Append(c).Append(text[++i]);
                    }
                    else if (c < ' ' || c == '\x7f' || char.IsSurrogate(c) || c is '\u2028' or '\u2029' or '\u0085')
                    {
                        builder.Append(@"\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        builder.Append(c);
                    }

                    break;
            }
        }

        builder.Append('"');
    }
}
