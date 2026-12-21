using Milvasoft.Fulow.Sdk.Worker.Abstractions;
using ScriptWorker.Services;

namespace ScriptWorker.Jobs;

/// <summary>
/// Runs inline code in a chosen language, in a new container (default) or on the worker's machine. Output lines go to
/// the occurrence log; outputs the code returns become the job result; the exit code decides the outcome.
/// </summary>
public class ScriptJob(ScriptExecutor executor) : IAsyncJobWithResult<ScriptJobData, ScriptResult>
{
    public async Task<ScriptResult> ExecuteAsync(IJobContext context)
    {
        var data = context.GetRequiredData<ScriptJobData>();

        var run = await executor.RunAsync(context, data, $"{data.Language} script");

        if (run.Outcome.ExitCode == 0)
        {
            return new ScriptResult
            {
                ExitCode = run.Outcome.ExitCode,
                Outputs = run.Outputs.ToDictionary(),
                Output = run.StdoutTail,
                DurationMs = run.Outcome.DurationMs,
                Runner = data.Runner.ToString(),
                Image = run.Image,
            };
        }

        throw new ScriptFailedException(run.FailureMessage("script"), run.Outcome.ExitCode);
    }
}

/// <summary>
/// A script exited with a non-zero code; the job is retried as the consumer's retry settings say.
/// </summary>
public class ScriptFailedException(string message, int exitCode) : Exception(message)
{
    /// <summary>
    /// Exit code of the script.
    /// </summary>
    public int ExitCode { get; } = exitCode;
}
