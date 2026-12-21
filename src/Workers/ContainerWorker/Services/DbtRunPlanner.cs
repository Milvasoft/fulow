using ContainerWorker.Jobs;
using ContainerWorker.Options;
using Milvasoft.Fulow.Sdk.Worker.Exceptions;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ContainerWorker.Services;

/// <summary>
/// A planned dbt run: the container to run and where it leaves its results.
/// </summary>
/// <param name="Container">Container job data, checked by <see cref="ContainerRunPlanner"/> like any other run.</param>
/// <param name="Command">The dbt command, e.g. build.</param>
/// <param name="RunResultsPath">Path of run_results.json in the container.</param>
public sealed record DbtRunPlan(RunContainerJobData Container, string Command, string RunResultsPath);

/// <summary>
/// Turns DbtRunJob data into a container run: the image of the adapter, a shell script that fetches the project (git clone or a
/// copy of the mounted folder), runs <c>dbt deps</c> when the project has packages and then dbt itself, a generated profiles.yml
/// whose secrets are read from environment variables, and the dbt arguments passed as arguments (never through a shell).
/// </summary>
public static partial class DbtRunPlanner
{
    /// <summary>Where the worker's own files of the run live in the container.</summary>
    public const string WorkPath = "/tmp/fulow-dbt";

    /// <summary>Target path dbt writes run_results.json, manifest.json and compiled SQL to.</summary>
    public const string TargetPath = WorkPath + "/target";

    /// <summary>Mount point of <see cref="DbtRunJobData.ProjectPath"/>.</summary>
    public const string SourceMountPath = "/fulow/source";

    /// <summary>Profile name of the generated profiles.yml.</summary>
    public const string ProfileName = "fulow";

    // The project is fetched, packages are installed when the project has any, and dbt runs with the job's arguments ("$@").
    // Every value comes in through environment variables or arguments, so nothing of the job data is parsed by the shell.
    private const string Script = """
        set -eu
        work="$FULOW_DBT_WORK"
        mkdir -p "$work"
        if [ -n "${FULOW_DBT_GIT_URL:-}" ]; then
          if [ -n "${FULOW_DBT_GIT_REF:-}" ]; then
            if [ -n "${FULOW_DBT_GIT_AUTH:-}" ]; then
              git -c "http.extraHeader=$FULOW_DBT_GIT_AUTH" clone --quiet --depth 1 --branch "$FULOW_DBT_GIT_REF" -- "$FULOW_DBT_GIT_URL" "$work/project"
            else
              git clone --quiet --depth 1 --branch "$FULOW_DBT_GIT_REF" -- "$FULOW_DBT_GIT_URL" "$work/project"
            fi
          elif [ -n "${FULOW_DBT_GIT_AUTH:-}" ]; then
            git -c "http.extraHeader=$FULOW_DBT_GIT_AUTH" clone --quiet --depth 1 -- "$FULOW_DBT_GIT_URL" "$work/project"
          else
            git clone --quiet --depth 1 -- "$FULOW_DBT_GIT_URL" "$work/project"
          fi
        else
          mkdir -p "$work/project"
          cp -R "$FULOW_DBT_SOURCE/." "$work/project/"
        fi
        cd "$work/project/${FULOW_DBT_SUBDIR:-}"
        if [ -f packages.yml ] || [ -f dependencies.yml ]; then
          dbt deps --profiles-dir "$FULOW_DBT_PROFILES_DIR" ${FULOW_DBT_PROFILE:+--profile "$FULOW_DBT_PROFILE"}
        fi
        exec dbt "$@"
        """;

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_\-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex ProfileKeyRegex();

    [GeneratedRegex(@"^[A-Za-z0-9_][A-Za-z0-9_.\-/]*$", RegexOptions.CultureInvariant)]
    private static partial Regex RefRegex();

    [GeneratedRegex(@"^[A-Za-z0-9_][A-Za-z0-9_.\-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex NameRegex();

    /// <summary>
    /// The adapter's name in dbt (the profile's <c>type</c> and the key of <see cref="DbtOptions.Images"/>).
    /// </summary>
    public static string AdapterType(DbtAdapter adapter) => adapter switch
    {
        DbtAdapter.Postgres => "postgres",
        DbtAdapter.Redshift => "redshift",
        DbtAdapter.Snowflake => "snowflake",
        DbtAdapter.BigQuery => "bigquery",
        DbtAdapter.Databricks => "databricks",
        DbtAdapter.SqlServer => "sqlserver",
        DbtAdapter.Synapse => "synapse",
        DbtAdapter.Fabric => "fabric",
        DbtAdapter.ClickHouse => "clickhouse",
        DbtAdapter.DuckDb => "duckdb",
        _ => throw new PermanentJobException($"Adapter '{adapter}' is not known."),
    };

    /// <summary>
    /// Plans the run.
    /// </summary>
    public static DbtRunPlan Plan(DbtRunJobData data, DbtOptions dbt, DockerOptions docker)
    {
        if (data == null)
            throw new PermanentJobException("Job data is required.");

        dbt ??= new DbtOptions();
        docker ??= new DockerOptions();

        if (!dbt.Enabled)
            throw new PermanentJobException("DbtRunJob is turned off on this worker (ContainerWorker:Dbt:Enabled is false).");

        if (!Enum.IsDefined(data.Command))
            throw new PermanentJobException($"Command '{data.Command}' is not Build, Run, Test, Seed or Snapshot.");

        var adapterType = AdapterType(data.Adapter);
        var image = ResolveImage(data, dbt, adapterType);
        var command = data.Command.ToString().ToLowerInvariant();

        var hasGit = !string.IsNullOrWhiteSpace(data.GitUrl);
        var hasPath = !string.IsNullOrWhiteSpace(data.ProjectPath);

        if (hasGit == hasPath)
            throw new PermanentJobException("Give the dbt project either as GitUrl or as ProjectPath.");

        var environment = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var (name, value) in data.Environment ?? [])
        {
            if (name.StartsWith("FULOW_DBT_", StringComparison.OrdinalIgnoreCase))
                throw new PermanentJobException($"Environment variable '{name}' is reserved for the worker.");

            environment[name] = value;
        }

        environment["FULOW_DBT_WORK"] = WorkPath;
        environment["DBT_TARGET_PATH"] = TargetPath;
        environment["DBT_LOG_PATH"] = WorkPath + "/logs";
        environment["DBT_SEND_ANONYMOUS_USAGE_STATS"] = "false";
        environment["DO_NOT_TRACK"] = "1";
        environment["FULOW_DBT_SUBDIR"] = NormalizeSubdirectory(data.ProjectSubdirectory);

        var volumes = new List<string>();

        if (hasGit)
        {
            if (!Uri.TryCreate(data.GitUrl.Trim(), UriKind.Absolute, out var gitUri) || gitUri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(gitUri.UserInfo))
                throw new PermanentJobException("GitUrl must be an https URL without a user name or password in it; give the token as GitToken.");

            environment["FULOW_DBT_GIT_URL"] = gitUri.ToString();

            if (!string.IsNullOrWhiteSpace(data.GitRef))
            {
                var gitRef = data.GitRef.Trim();

                if (!RefRegex().IsMatch(gitRef) || gitRef.Contains("..", StringComparison.Ordinal))
                    throw new PermanentJobException($"GitRef '{data.GitRef}' is not a branch or tag name.");

                environment["FULOW_DBT_GIT_REF"] = gitRef;
            }

            if (!string.IsNullOrWhiteSpace(data.GitToken))
            {
                var user = string.IsNullOrWhiteSpace(data.GitUsername) ? "x-access-token" : data.GitUsername.Trim();
                var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{data.GitToken.Trim()}"));

                // Sent as a header so that the token never becomes part of a URL git could print.
                environment["FULOW_DBT_GIT_AUTH"] = $"Authorization: Basic {basic}";
            }
        }
        else
        {
            environment["FULOW_DBT_SOURCE"] = SourceMountPath;
            volumes.Add($"{data.ProjectPath.Trim()}:{SourceMountPath}:ro");
        }

        var inputFilesPath = string.IsNullOrWhiteSpace(docker.InputFilesPath) ? "/fulow/files" : docker.InputFilesPath.TrimEnd('/');
        var files = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var (path, content) in data.Files ?? [])
        {
            if (path?.Trim().TrimStart('/').StartsWith("profiles/", StringComparison.Ordinal) == true)
                throw new PermanentJobException("Files under profiles/ are reserved for the generated profiles.yml.");

            files[path] = content;
        }

        var arguments = new List<string> { command };
        var profilesDir = inputFilesPath + "/profiles";
        var hasProfile = data.Profile is { Count: > 0 };
        var hasProfilesYml = !string.IsNullOrWhiteSpace(data.ProfilesYml);

        if (hasProfile && hasProfilesYml)
            throw new PermanentJobException("Give either Profile or ProfilesYml, not both.");

        var target = string.IsNullOrWhiteSpace(data.Target) ? null : data.Target.Trim();

        if (target != null && !NameRegex().IsMatch(target))
            throw new PermanentJobException($"Target '{data.Target}' is not a plain name.");

        if (hasProfile)
        {
            target ??= ProfileName;
            files["profiles/profiles.yml"] = BuildProfilesYml(data.Adapter, target, data.Profile, environment);
            arguments.AddRange(["--profiles-dir", profilesDir, "--profile", ProfileName]);
        }
        else if (hasProfilesYml)
        {
            files["profiles/profiles.yml"] = data.ProfilesYml;
            arguments.AddRange(["--profiles-dir", profilesDir]);
        }
        else
        {
            // The project's own profiles.yml, next to dbt_project.yml.
            arguments.AddRange(["--profiles-dir", "."]);
        }

        if (target != null)
            arguments.AddRange(["--target", target]);

        AddList(arguments, "--select", data.Select);
        AddList(arguments, "--exclude", data.Exclude);

        if (!string.IsNullOrWhiteSpace(data.Selector))
            arguments.AddRange(["--selector", data.Selector.Trim()]);

        if (data.Vars is { Count: > 0 })
            arguments.AddRange(["--vars", JsonSerializer.Serialize(data.Vars)]);

        if (data.FullRefresh)
        {
            if (data.Command is not (DbtCommand.Build or DbtCommand.Run or DbtCommand.Seed))
                throw new PermanentJobException($"FullRefresh applies to build, run and seed, not {command}.");

            arguments.Add("--full-refresh");
        }

        if (data.FailFast)
            arguments.Add("--fail-fast");

        if (data.Threads < 0)
            throw new PermanentJobException("Threads cannot be negative.");

        if (data.Threads > 0)
            arguments.AddRange(["--threads", data.Threads.ToString(CultureInfo.InvariantCulture)]);

        foreach (var argument in data.ExtraArguments ?? [])
        {
            if (argument == null)
                throw new PermanentJobException("ExtraArguments items cannot be null.");

            if (argument.Trim() is "--profiles-dir" or "--project-dir" or "--target-path" or "--log-path")
                throw new PermanentJobException($"'{argument}' is set by the worker.");

            arguments.Add(argument);
        }

        // dbt deps reads the project with the same profile.
        environment["FULOW_DBT_PROFILES_DIR"] = arguments[arguments.IndexOf("--profiles-dir") + 1];

        if (hasProfile)
            environment["FULOW_DBT_PROFILE"] = ProfileName;

        var container = new RunContainerJobData
        {
            Image = image,
            Entrypoint = ["/bin/sh", "-c", Script, "fulow-dbt"],
            Command = arguments,
            Environment = environment,
            InputFiles = files.Count > 0 ? files : new Dictionary<string, string> { ["profiles/.keep"] = string.Empty },
            Volumes = volumes,
            PullPolicy = data.PullPolicy,
            RegistryCredentials = data.RegistryCredentials,
            Network = data.Network,
            CpuLimit = data.CpuLimit,
            MemoryLimit = data.MemoryLimit,
            TimeoutSeconds = data.TimeoutSeconds,
            // 0: success; 1: some nodes failed (read from run_results.json); 2: dbt itself failed
            SuccessExitCodes = [0, 1, 2],
        };

        return new DbtRunPlan(container, command, TargetPath + "/run_results.json");
    }

    /// <summary>
    /// The profiles.yml of a <see cref="DbtRunJobData.Profile"/>. String values become <c>{{ env_var('FULOW_DBT_P_...') }}</c> with
    /// the value in <paramref name="environment"/>: secrets stay out of the file and Jinja in a password cannot break it. Numbers and
    /// booleans are written as they are, objects and lists as JSON (which YAML reads).
    /// </summary>
    public static string BuildProfilesYml(DbtAdapter adapter, string target, IReadOnlyDictionary<string, JsonElement> profile, IDictionary<string, string> environment)
    {
        var fields = new SortedDictionary<string, string>(StringComparer.Ordinal);

        foreach (var (key, value) in profile)
        {
            if (string.IsNullOrWhiteSpace(key) || !ProfileKeyRegex().IsMatch(key))
                throw new PermanentJobException($"Profile key '{key}' is not a plain name.");

            if (key is "type")
                throw new PermanentJobException("Profile type comes from Adapter; leave it out of Profile.");

            switch (value.ValueKind)
            {
                case JsonValueKind.String:
                    var variable = "FULOW_DBT_P_" + key.ToUpperInvariant().Replace('-', '_');
                    environment[variable] = value.GetString();
                    fields[key] = $"\"{{{{ env_var('{variable}') }}}}\"";
                    break;

                case JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False:
                    fields[key] = value.GetRawText();
                    break;

                case JsonValueKind.Null or JsonValueKind.Undefined:
                    break;

                default:
                    fields[key] = value.GetRawText();
                    break;
            }
        }

        // The Microsoft adapters talk to the database through ODBC and need the driver's name.
        if (adapter is DbtAdapter.SqlServer or DbtAdapter.Synapse or DbtAdapter.Fabric && !fields.ContainsKey("driver"))
            fields["driver"] = "\"ODBC Driver 18 for SQL Server\"";

        if (!fields.ContainsKey("threads"))
            fields["threads"] = "4";

        var yaml = new StringBuilder();

        yaml.Append(ProfileName).Append(":\n");
        yaml.Append("  target: ").Append(target).Append('\n');
        yaml.Append("  outputs:\n");
        yaml.Append("    ").Append(target).Append(":\n");
        yaml.Append("      type: ").Append(AdapterType(adapter)).Append('\n');

        foreach (var (key, value) in fields)
            yaml.Append("      ").Append(key).Append(": ").Append(value).Append('\n');

        return yaml.ToString();
    }

    private static string ResolveImage(DbtRunJobData data, DbtOptions dbt, string adapterType)
    {
        if (!string.IsNullOrWhiteSpace(data.Image))
        {
            if (!dbt.AllowCustomImage)
                throw new PermanentJobException("This worker does not let job data choose the dbt image (ContainerWorker:Dbt:AllowCustomImage is off).");

            return data.Image.Trim();
        }

        if (dbt.Images?.TryGetValue(adapterType, out var configured) == true && !string.IsNullOrWhiteSpace(configured))
            return configured.Trim();

        if (DbtOptions.DefaultImages.TryGetValue(adapterType, out var image))
            return image;

        throw new PermanentJobException($"No dbt image is set for the {adapterType} adapter. Build one from build/dbt/Dockerfile (DBT_ADAPTER=dbt-{adapterType}) and set ContainerWorker:Dbt:Images:{adapterType}, or give Image.");
    }

    private static string NormalizeSubdirectory(string subdirectory)
    {
        if (string.IsNullOrWhiteSpace(subdirectory))
            return string.Empty;

        var parts = subdirectory.Trim().Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);

        if (parts.Any(p => p is "." or ".."))
            throw new PermanentJobException("ProjectSubdirectory must stay inside the project (no '..').");

        return string.Join('/', parts);
    }

    private static void AddList(List<string> arguments, string flag, List<string> values)
    {
        var items = values?.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.Trim()).ToList();

        if (items is not { Count: > 0 })
            return;

        arguments.Add(flag);
        arguments.AddRange(items);
    }
}
