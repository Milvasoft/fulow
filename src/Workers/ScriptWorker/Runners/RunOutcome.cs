namespace ScriptWorker.Runners;

/// <summary>
/// Outcome of a run.
/// </summary>
/// <param name="ExitCode">Exit code of the last step that ran.</param>
/// <param name="OutputsFileContent">Content of the outputs file, or null when the code wrote none.</param>
/// <param name="DurationMs">How long the run took.</param>
public sealed record RunOutcome(int ExitCode, string OutputsFileContent, long DurationMs)
{
    /// <summary>
    /// Label of the worker's step that failed, such as "Installing Python packages"; null when the job's own code failed
    /// or nothing failed.
    /// </summary>
    public string FailedStep { get; init; }

    /// <summary>
    /// Content of the plan's result files that were read back, by relative path. A file the run did not write, or one
    /// past the size limit, is missing.
    /// </summary>
    public IReadOnlyDictionary<string, string> ResultFiles { get; init; } = new Dictionary<string, string>();
}

/// <summary>
/// Receives the output of a run, line by line.
/// </summary>
/// <param name="line">The line, without its line break.</param>
/// <param name="isError">Whether it was written to standard error.</param>
public delegate void OutputLineHandler(string line, bool isError);

/// <summary>
/// Receives messages of the runner itself, such as pulling an image.
/// </summary>
public delegate void RunnerLogHandler(string message);
