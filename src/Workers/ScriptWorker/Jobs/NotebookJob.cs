using Milvasoft.Fulow.Sdk.Worker.Abstractions;
using Milvasoft.Fulow.Sdk.Worker.Exceptions;
using ScriptWorker.Options;
using ScriptWorker.Services;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ScriptWorker.Jobs;

/// <summary>
/// Runs a Jupyter notebook with papermill, in a new container (default) or on the worker's machine. Parameters are
/// injected after the cell tagged <c>parameters</c>; papermill and ipykernel are installed with uv next to the job's
/// packages. The executed notebook is kept as a Fulow file; a failed cell fails the job with its number and error.
/// </summary>
public class NotebookJob(ScriptExecutor executor) : IAsyncJobWithResult<NotebookJobData, NotebookResult>
{
    private const string _contentType = "application/x-ipynb+json";

    public async Task<NotebookResult> ExecuteAsync(IJobContext context)
    {
        var data = context.GetRequiredData<NotebookJobData>();
        var options = executor.Options;

        var (source, name) = await ReadNotebookAsync(context, data, options.MaxInputBytes);
        var notebook = NotebookDocument.Parse(source);
        var parameters = NotebookRun.ToElements(data.Parameters);
        var hasParametersCell = NotebookDocument.InjectParameters(notebook, parameters);

        if (parameters.Count > 0)
        {
            if (hasParametersCell)
                context.LogInformation($"Parameters injected after the cell tagged 'parameters': {string.Join(", ", parameters.Keys)}");
            else
                context.LogWarning($"The notebook has no cell tagged 'parameters'; the parameters were put in a cell at the top: {string.Join(", ", parameters.Keys)}");
        }

        var run = await executor.RunAsync(context, NotebookRun.ToScriptData(data), "notebook", NotebookRun.BuildExtras(data, options, notebook.ToJsonString()));
        var outcome = run.Outcome;

        if (outcome.ExitCode != 0 && outcome.FailedStep != null)
            throw new ScriptFailedException(run.FailureMessage("notebook"), outcome.ExitCode);

        outcome.ResultFiles.TryGetValue(NotebookRun.ExecutedNotebook, out var executed);

        NotebookSummary summary = null;

        if (executed != null)
        {
            try
            {
                summary = NotebookDocument.Summarize(executed);
            }
            catch (InvalidDataException ex)
            {
                context.LogWarning(ex.Message);
            }
        }
        else
        {
            context.LogWarning("The executed notebook was not written or could not be read back.");
        }

        // Cells write output lines to their own output; those not already taken from the log are taken from the notebook.
        if (summary != null)
        {
            foreach (var line in summary.StdoutLines)
            {
                if (!ScriptOutputs.IsOutputLine(line))
                    continue;

                var probe = new ScriptOutputs(0);

                if (probe.TryCaptureLine(line).Status == OutputCaptureStatus.Captured && probe.Values.Keys.All(run.Outputs.Values.ContainsKey))
                    continue;

                var capture = run.Outputs.TryCaptureLine(line);

                if (capture.Status == OutputCaptureStatus.Captured)
                    context.LogInformation($"Output set: {string.Join(", ", capture.Keys)}");
            }
        }

        var result = new NotebookResult
        {
            ExitCode = outcome.ExitCode,
            Outputs = run.Outputs.ToDictionary(),
            CodeCells = summary?.CodeCells ?? 0,
            CellsRun = summary?.CellsRun ?? 0,
            LastOutput = summary?.LastOutput,
            HasParametersCell = hasParametersCell,
            DurationMs = outcome.DurationMs,
            Runner = data.Runner.ToString(),
            Image = run.Image,
        };

        if (executed != null)
            await KeepExecutedNotebookAsync(context, data, options.Notebook, executed, name, result);

        if (outcome.ExitCode == 0)
        {
            context.LogInformation($"Notebook finished: {result.CellsRun} of {result.CodeCells} code cells ran.");
            return result;
        }

        throw new NotebookFailedException(NotebookRun.FailureMessage(summary, run, result.NotebookFile), outcome.ExitCode, summary?.FailedCellIndex);
    }

    private static async Task<(string Json, string Name)> ReadNotebookAsync(IJobContext context, NotebookJobData data, int maxBytes)
    {
        var hasInline = !string.IsNullOrWhiteSpace(data.Notebook);
        var hasFile = !string.IsNullOrWhiteSpace(data.NotebookFile);

        if (hasInline == hasFile)
            throw new PermanentJobException("Set either Notebook (the .ipynb content) or NotebookFile (a fulow:// file), not both or neither.");

        if (hasInline)
            return (data.Notebook, "notebook");

        if (!context.Files.IsAvailable)
            throw new PermanentJobException("NotebookFile needs Fulow Files, which this worker is not set up for (Worker:Files:ApiBaseUrl and ApiKey). Put the notebook in Notebook instead.");

        await using var stream = await context.Files.DownloadAsync(data.NotebookFile.Trim(), context.CancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[64 * 1024];
        int read;

        while ((read = await stream.ReadAsync(chunk, context.CancellationToken)) > 0)
        {
            if (maxBytes > 0 && buffer.Length + read > maxBytes)
                throw new PermanentJobException($"The notebook file is larger than the worker's limit of {maxBytes} bytes (Script:MaxInputBytes).");

            buffer.Write(chunk, 0, read);
        }

        var name = data.NotebookFile.TrimEnd('/');
        name = name[(name.LastIndexOf('/') + 1)..];

        if (name.EndsWith(".ipynb", StringComparison.OrdinalIgnoreCase))
            name = name[..^6];

        return (Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length), string.IsNullOrWhiteSpace(name) ? "notebook" : Uri.UnescapeDataString(name));
    }

    private static async Task KeepExecutedNotebookAsync(IJobContext context, NotebookJobData data, NotebookOptions options, string executed, string name, NotebookResult result)
    {
        if (!data.SaveExecutedNotebook)
            return;

        if (context.Files.IsAvailable)
        {
            try
            {
                using var content = new MemoryStream(Encoding.UTF8.GetBytes(executed));
                var file = await context.Files.UploadAsync(content, $"{name}-executed.ipynb", _contentType, new FileUploadOptions { RetentionDays = options?.RetentionDays }, context.CancellationToken);
                result.NotebookFile = file.Ref;
                context.LogInformation($"Executed notebook stored as {file.Ref}");

                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                context.LogWarning($"The executed notebook could not be stored as a file: {ex.Message}");
            }
        }

        var limit = options?.MaxInlineNotebookBytes ?? 0;
        var size = Encoding.UTF8.GetByteCount(executed);

        if (limit > 0 && size <= limit)
        {
            using var document = JsonDocument.Parse(executed);
            result.ExecutedNotebook = document.RootElement.Clone();
            context.LogInformation("The executed notebook is in the result (ExecutedNotebook); set up Worker:Files to keep it as a file instead.");
        }
        else
        {
            context.LogWarning($"The executed notebook ({size} bytes) was not kept: files are not set up (Worker:Files) and it is larger than Script:Notebook:MaxInlineNotebookBytes ({limit}).");
        }
    }
}

/// <summary>
/// A notebook run failed: a cell raised, papermill could not start, or the run was stopped.
/// </summary>
public class NotebookFailedException(string message, int exitCode, int? failedCellIndex) : Exception(message)
{
    /// <summary>
    /// Exit code of papermill.
    /// </summary>
    public int ExitCode { get; } = exitCode;

    /// <summary>
    /// Index of the failed cell in the notebook as given; -1 for the injected parameters cell; null when no cell failed.
    /// </summary>
    public int? FailedCellIndex { get; } = failedCellIndex;
}
