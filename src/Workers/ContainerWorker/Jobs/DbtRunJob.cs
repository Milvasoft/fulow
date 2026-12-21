using ContainerWorker.Options;
using ContainerWorker.Services;
using Microsoft.Extensions.Options;
using Milvasoft.Fulow.Sdk.Worker.Abstractions;
using System.Text.Json;

namespace ContainerWorker.Jobs;

/// <summary>
/// Runs dbt (build, run, test, seed or snapshot) in the dbt image of the adapter on the worker's Docker host, on a project cloned
/// from git or copied from a mounted folder, and turns <c>target/run_results.json</c> into the job result: every model, test, seed
/// and snapshot with its status, timing, rows and message. A node in error or fail fails the job with a summary of what failed;
/// warnings stay a success.
/// </summary>
public class DbtRunJob(IOptions<ContainerWorkerOptions> options, DockerClientFactory clientFactory) : IAsyncJobWithResult<DbtRunJobData, DbtRunResult>
{
    private readonly ContainerWorkerOptions _options = options.Value;

    public async Task<DbtRunResult> ExecuteAsync(IJobContext context)
    {
        var data = context.GetRequiredData<DbtRunJobData>();
        var plan = DbtRunPlanner.Plan(data, _options.Dbt, _options.Docker);
        var spec = ContainerRunPlanner.Plan(plan.Container, _options.Docker);
        var output = new OutputLogger(context, _options.MaxLoggedLines, _options.MaxOutputBytes, _options.MaxResultOutputChars);

        using var client = clientFactory.Create();

        // Profile values, the git token and the environment can carry secrets: only the shape of the run is logged.
        context.LogInformation($"Running dbt {plan.Command} ({data.Adapter}) in {spec.Image} on {(string.IsNullOrWhiteSpace(data.GitUrl) ? "a mounted folder" : "a git checkout")}");

        var outcome = await RunContainerJob.RunAsync(client, spec, data.RegistryCredentials, output, _options, context, [plan.RunResultsPath], _options.Dbt.MaxRunResultsBytes);

        var runResults = outcome.Files.GetValueOrDefault(plan.RunResultsPath);
        DbtRunResult result = null;

        if (!string.IsNullOrWhiteSpace(runResults))
        {
            try
            {
                result = DbtRunResults.Parse(runResults, plan.Command, _options.Dbt.MaxResultNodes);
            }
            catch (JsonException ex)
            {
                context.LogWarning($"run_results.json could not be read: {ex.Message}");
            }
        }

        if (result == null)
        {
            // dbt stopped before running any node: the project could not be fetched, parsed or compiled, or the profile is wrong.
            var message = $"dbt {plan.Command} exited with code {outcome.ExitCode} without run results.";
            var stderr = output.StandardErrorTail;
            var stdout = output.StandardOutputTail;
            var tail = !string.IsNullOrWhiteSpace(stderr) ? stderr : stdout;

            if (!string.IsNullOrWhiteSpace(tail))
                message += $" Output:\n{Tail(tail, 2000)}";

            throw new ContainerFailedException(message, outcome.ExitCode);
        }

        result.ExitCode = outcome.ExitCode;
        result.Image = spec.Image;
        result.DurationMs = outcome.DurationMs;
        result.Output = output.StandardOutputTail;

        context.LogInformation($"dbt {plan.Command}: {result.Summary}");

        if (!result.Success)
            throw new ContainerFailedException(DbtRunResults.DescribeFailure(result), outcome.ExitCode);

        if (outcome.ExitCode != 0)
        {
            // Every node passed but dbt still failed (for example --warn-error, or an on-run-end hook).
            var tail = output.StandardErrorTail;
            throw new ContainerFailedException($"dbt {plan.Command} exited with code {outcome.ExitCode} ({result.Summary}).{(string.IsNullOrWhiteSpace(tail) ? string.Empty : $" Output:\n{Tail(tail, 2000)}")}", outcome.ExitCode);
        }

        return result;
    }

    private static string Tail(string text, int chars) => text.Length <= chars ? text : text[^chars..];
}
