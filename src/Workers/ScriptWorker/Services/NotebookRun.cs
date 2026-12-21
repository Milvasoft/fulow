using Milvasoft.Fulow.Sdk.Worker.Exceptions;
using ScriptWorker.Jobs;
using ScriptWorker.Options;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace ScriptWorker.Services;

/// <summary>
/// How a notebook job becomes a script run: the papermill step, the files and packages it adds, and the message a
/// failed notebook fails with.
/// </summary>
public static class NotebookRun
{
    /// <summary>
    /// The notebook as given, with the parameters injected, relative to the working folder.
    /// </summary>
    public const string InputNotebook = ScriptPlanBuilder.InternalFolder + "/notebook.ipynb";

    /// <summary>
    /// The executed notebook papermill writes, relative to the working folder.
    /// </summary>
    public const string ExecutedNotebook = ScriptPlanBuilder.InternalFolder + "/executed.ipynb";

    /// <summary>
    /// The message a failed notebook fails its job with: the cell that failed and its error when papermill got that far.
    /// </summary>
    public static string FailureMessage(NotebookSummary summary, ScriptExecution run, string notebookFile)
    {
        var message = new StringBuilder();

        if (summary?.FailedCellIndex is { } index)
        {
            var count = summary.FailedExecutionCount is { } n ? $", In [{n}]" : string.Empty;
            var where = index < 0 ? "The injected parameters cell" : $"Cell #{index + 1} of the notebook (index {index}{count})";
            var error = summary.Error == null ? "an error" : $"{summary.Error.Name}: {summary.Error.Value}";

            message.Append($"{where} failed with {error}.");

            if (!string.IsNullOrWhiteSpace(summary.Error?.Traceback))
                message.Append('\n').Append(summary.Error.Traceback);
        }
        else
        {
            message.Append(run.FailureMessage("notebook"));

            if (run.StdoutTail.Length > 0 && run.StderrTail.Length == 0)
                message.Append(" Output:\n").Append(run.StdoutTail.Length > 3000 ? run.StdoutTail[^3000..] : run.StdoutTail);
        }

        if (notebookFile != null)
            message.Append("\nExecuted notebook: ").Append(notebookFile);

        return message.ToString();
    }

    /// <summary>
    /// What the notebook run adds to the plan: the notebook, the papermill step and the executed notebook to read back.
    /// </summary>
    public static ScriptPlanExtras BuildExtras(NotebookJobData data, ScriptWorkerOptions options, string notebookJson)
    {
        if (data.CellTimeoutSeconds < 0)
            throw new PermanentJobException("CellTimeoutSeconds cannot be negative.");

        var notebookOptions = options.Notebook ?? new NotebookOptions();
        List<string> arguments = ["-m", "papermill", InputNotebook, ExecutedNotebook, "--kernel", "python3", "--log-output", "--no-progress-bar"];

        if (data.CellTimeoutSeconds > 0)
            arguments.AddRange(["--execution-timeout", data.CellTimeoutSeconds.ToString(CultureInfo.InvariantCulture)]);

        return new ScriptPlanExtras
        {
            InternalFiles = new(StringComparer.Ordinal) { [InputNotebook] = notebookJson },
            PythonPackages = notebookOptions.InstallPackages ? [.. notebookOptions.Packages ?? []] : [],
            // papermill logs each cell's output on standard error: it is the notebook's output, logged as information.
            RunStep = new ScriptStep("python", arguments, null) { MergeErrorOutput = true },
            ResultFiles = [ExecutedNotebook],
            ResultFileMaxBytes = notebookOptions.MaxNotebookBytes,
        };
    }

    /// <summary>
    /// The script job data a notebook runs with: Python, the job's packages, files, environment and limits.
    /// </summary>
    public static ScriptJobData ToScriptData(NotebookJobData data) => new()
    {
        Language = ScriptLanguage.Python,
        Dependencies = data.Dependencies,
        Requirements = data.Requirements,
        Environment = data.Environment,
        InputFiles = data.InputFiles,
        Runner = data.Runner,
        Image = data.Image,
        NetworkEnabled = data.NetworkEnabled,
        CpuLimit = data.CpuLimit,
        MemoryLimit = data.MemoryLimit,
        TimeoutSeconds = data.TimeoutSeconds,
    };

    /// <summary>
    /// Parameters as JSON values.
    /// </summary>
    public static Dictionary<string, JsonElement> ToElements(Dictionary<string, object> parameters)
    {
        var elements = new Dictionary<string, JsonElement>(StringComparer.Ordinal);

        foreach (var (key, value) in parameters ?? [])
            elements[key] = value is JsonElement element ? element : JsonSerializer.SerializeToElement(value);

        return elements;
    }
}
