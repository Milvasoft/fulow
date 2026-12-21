using ScriptWorker.Runners;

namespace ScriptWorker.Services;

/// <summary>
/// What a run left behind: its outcome, the outputs it returned and the end of its output.
/// </summary>
public sealed class ScriptExecution
{
    /// <summary>
    /// Outcome of the runner.
    /// </summary>
    public RunOutcome Outcome { get; init; }

    /// <summary>
    /// Outputs the code returned.
    /// </summary>
    public ScriptOutputs Outputs { get; init; }

    /// <summary>
    /// The end of the standard output.
    /// </summary>
    public string StdoutTail { get; init; }

    /// <summary>
    /// The end of the standard error.
    /// </summary>
    public string StderrTail { get; init; }

    /// <summary>
    /// Container image, for the Docker runner.
    /// </summary>
    public string Image { get; init; }

    /// <summary>
    /// The message a failed run fails its job with: the worker's step that failed (such as installing packages) or the
    /// exit code, and the end of the output.
    /// </summary>
    public string FailureMessage(string what)
    {
        if (Outcome.FailedStep != null)
        {
            // Installers write their errors with their progress, on standard output.
            var output = (StdoutTail.Length > 3000 ? StdoutTail[^3000..] : StdoutTail).Trim();
            var message = $"{Outcome.FailedStep} failed (exit code {Outcome.ExitCode}), so the {what} did not run.";

            if (output.Length > 0)
                message += $" Output:\n{output}";

            if (StderrTail.Length > 0)
                message += $"\nError output:\n{StderrTail}";

            return message;
        }

        var failed = $"The {what} exited with code {Outcome.ExitCode}.";

        if (StderrTail.Length > 0)
            failed += $" Error output:\n{StderrTail}";

        return failed;
    }
}
