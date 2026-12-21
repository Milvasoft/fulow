using Microsoft.Extensions.Options;
using Milvasoft.Fulow.Sdk.Worker.Abstractions;
using ScriptWorker.Jobs;
using ScriptWorker.Options;
using ScriptWorker.Runners;
using System.Text;

namespace ScriptWorker.Services;

/// <summary>
/// Runs a plan built from script job data with the runner the data asks for: streams the output into the occurrence log,
/// collects the outputs, and stops the run at its timeout. Shared by the script and notebook jobs.
/// </summary>
public class ScriptExecutor(IOptions<ScriptWorkerOptions> options, DockerScriptRunner dockerRunner, ProcessScriptRunner processRunner)
{
    private const int _stdoutTailChars = 8192;
    private const int _stderrTailChars = 4096;

    private readonly ScriptWorkerOptions _options = options.Value;

    /// <summary>
    /// Worker options.
    /// </summary>
    public ScriptWorkerOptions Options => _options;

    /// <summary>
    /// Runs <paramref name="data"/> with <paramref name="extras"/>.
    /// </summary>
    /// <param name="context">Job context.</param>
    /// <param name="data">Job data.</param>
    /// <param name="what">What runs, for the log: "Python script", "notebook".</param>
    /// <param name="extras">What the job adds to the plan.</param>
    public async Task<ScriptExecution> RunAsync(IJobContext context, ScriptJobData data, string what, ScriptPlanExtras extras = null)
    {
        ScriptRunSettings.EnsureRunnerAllowed(data, _options);

        var timeoutSeconds = ScriptRunSettings.ResolveTimeoutSeconds(data, _options);

        using var timeout = new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, timeout.Token);

        if (timeoutSeconds > 0)
            timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        var outputs = new ScriptOutputs(_options.MaxOutputBytes);
        var stdoutTail = new StringBuilder();
        var stderrTail = new StringBuilder();
        var logged = 0;
        var skipped = 0;
        var gate = new Lock();

        void OnLine(string line, bool isError)
        {
            if (!isError)
            {
                var capture = outputs.TryCaptureLine(line);

                switch (capture.Status)
                {
                    case OutputCaptureStatus.Captured:
                        // The values are not logged: they can carry data the job should not put in logs.
                        context.LogInformation($"Output set: {string.Join(", ", capture.Keys)}");
                        return;
                    case OutputCaptureStatus.Invalid:
                    case OutputCaptureStatus.TooLarge:
                        context.LogWarning($"Output line ignored: {capture.Error}");
                        return;
                }
            }
            else if (line.Contains(ScriptOutputs.LinePrefix, StringComparison.Ordinal))
            {
                // An output line on standard error is not an output, but its values stay out of the log all the same.
                context.LogWarning("An output line was written to standard error and ignored; write outputs to standard output.");
                return;
            }

            lock (gate)
            {
                Append(isError ? stderrTail : stdoutTail, line, isError ? _stderrTailChars : _stdoutTailChars);

                if (_options.MaxLoggedLines > 0 && logged >= _options.MaxLoggedLines)
                {
                    skipped++;
                    return;
                }

                logged++;
            }

            if (isError)
                context.LogWarning(line, new Dictionary<string, object> { ["Stream"] = "stderr" });
            else
                context.LogInformation(line);
        }

        void Log(string message) => context.LogInformation(message);

        RunOutcome outcome;
        string image = null;

        try
        {
            if (data.Runner == ScriptRunnerKind.Docker)
            {
                var plan = ScriptPlanBuilder.Build(data, _options, DockerScriptRunner.ContainerWorkDir, posix: true, isContainer: true, extras);
                var settings = ScriptRunSettings.ResolveDocker(data, _options, plan);
                image = settings.Image;

                if (settings.OfflineInstall)
                {
                    plan.Environment["UV_OFFLINE"] = "1";
                    context.LogWarning("The run has no network: Python packages are installed from the worker's uv cache only, so each must have been installed by an earlier run.");
                }

                context.LogInformation($"Running {what} in container image {settings.Image} (network: {settings.NetworkMode})");

                outcome = await dockerRunner.RunAsync(plan, settings, context.OccurrenceId, _options.MaxOutputBytes, OnLine, Log, linked.Token);
            }
            else
            {
                var workDir = ProcessScriptRunner.CreateWorkDir(_options, context.OccurrenceId);

                try
                {
                    var plan = ScriptPlanBuilder.Build(data, _options, workDir, posix: !OperatingSystem.IsWindows(), isContainer: false, extras);

                    context.LogWarning($"Running {what} directly on the worker's machine (Process runner)");

                    outcome = await processRunner.RunAsync(plan, _options.Process, _options.MaxOutputBytes, OnLine, Log, linked.Token);
                }
                finally
                {
                    ProcessScriptRunner.DeleteWorkDir(workDir, Log);
                }
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !context.CancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The {what} did not finish within {timeoutSeconds} seconds and was stopped.");
        }

        if (skipped > 0)
            context.LogWarning($"{skipped} more output line(s) were not logged (Script:MaxLoggedLines is {_options.MaxLoggedLines}).");

        if (outcome.OutputsFileContent != null)
        {
            var capture = outputs.CaptureFile(outcome.OutputsFileContent);

            if (capture.Status == OutputCaptureStatus.Captured && capture.Keys.Count > 0)
                context.LogInformation($"Outputs file set: {string.Join(", ", capture.Keys)}");
            else if (capture.Status is OutputCaptureStatus.Invalid or OutputCaptureStatus.TooLarge)
                context.LogWarning($"Outputs file ignored: {capture.Error}");
        }

        context.LogInformation($"The {what} exited with code {outcome.ExitCode} after {outcome.DurationMs} ms");

        return new ScriptExecution
        {
            Outcome = outcome,
            Outputs = outputs,
            StdoutTail = stdoutTail.ToString(),
            StderrTail = stderrTail.ToString(),
            Image = image,
        };
    }

    private static void Append(StringBuilder builder, string line, int capacity)
    {
        if (builder.Length > 0)
            builder.Append('\n');

        builder.Append(line);

        if (builder.Length > capacity)
            builder.Remove(0, builder.Length - capacity);
    }
}
