using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ContainerWorker.Jobs;

/// <summary>
/// Job data of DbtRunJob: runs a dbt command on a dbt project (from a git repository or a folder of the Docker host) in the
/// dbt image of the adapter, then reads <c>target/run_results.json</c> into the job result.
/// </summary>
/// <remarks>
/// String values of <see cref="Profile"/>, <see cref="GitToken"/>, <see cref="Environment"/> and <see cref="Files"/> may hold
/// <c>{{secret:name}}</c> references; Fulow puts the secret in only when it sends the job to this worker. Profile strings reach dbt
/// as environment variables read with <c>env_var()</c>, so they are never written into a file, and none of them is logged.
/// </remarks>
public class DbtRunJobData
{
    /// <summary>
    /// The dbt command.
    /// </summary>
    [DefaultValue(DbtCommand.Build)]
    [Description("dbt command: Build, Run, Test, Seed or Snapshot")]
    public DbtCommand Command { get; set; } = DbtCommand.Build;

    /// <summary>
    /// The dbt adapter: picks the image and the profile's type.
    /// </summary>
    [DefaultValue(DbtAdapter.Postgres)]
    [Description("dbt adapter: Postgres, Redshift, Snowflake, BigQuery, Databricks, SqlServer, Synapse, Fabric, ClickHouse or DuckDb")]
    public DbtAdapter Adapter { get; set; } = DbtAdapter.Postgres;

    /// <summary>
    /// Git repository of the dbt project (https). Either this or <see cref="ProjectPath"/>.
    /// </summary>
    [Description("Git repository of the dbt project, e.g. https://github.com/acme/analytics.git (or use ProjectPath)")]
    public string GitUrl { get; set; }

    /// <summary>
    /// Branch or tag to check out. Empty = the default branch.
    /// </summary>
    [Description("Branch or tag to check out (empty = default branch)")]
    public string GitRef { get; set; }

    /// <summary>
    /// Token for a private repository (GitHub, GitLab or Azure DevOps personal access token).
    /// </summary>
    [Description("Token for a private repository, e.g. {{secret:git-token}}")]
    public string GitToken { get; set; }

    /// <summary>
    /// User name sent with <see cref="GitToken"/>. Default: x-access-token (GitHub); Azure DevOps and GitLab accept any name.
    /// </summary>
    [Description("User name sent with GitToken (default x-access-token)")]
    public string GitUsername { get; set; }

    /// <summary>
    /// Folder of the Docker host holding the dbt project, mounted read-only. Needs ContainerWorker:Docker:AllowHostMounts and a
    /// path below AllowedHostPaths. The project is copied in the container, so dbt never writes into it.
    /// </summary>
    [Description("Folder of the Docker host with the dbt project, mounted read-only (needs AllowHostMounts); or use GitUrl")]
    public string ProjectPath { get; set; }

    /// <summary>
    /// Folder of the project inside the repository or folder, e.g. <c>transform/dbt</c>. Empty = its root.
    /// </summary>
    [Description("Folder of dbt_project.yml inside the repository or folder (empty = root)")]
    public string ProjectSubdirectory { get; set; }

    /// <summary>
    /// Node selection (<c>--select</c>), e.g. <c>tag:daily</c>, <c>+orders</c>, <c>state:modified+</c>.
    /// </summary>
    [Description("--select, e.g. [\"tag:daily\", \"+orders\"]")]
    public List<string> Select { get; set; }

    /// <summary>
    /// Nodes left out (<c>--exclude</c>).
    /// </summary>
    [Description("--exclude, e.g. [\"tag:slow\"]")]
    public List<string> Exclude { get; set; }

    /// <summary>
    /// A selector of the project's selectors.yml (<c>--selector</c>).
    /// </summary>
    [Description("--selector, a selector from selectors.yml")]
    public string Selector { get; set; }

    /// <summary>
    /// Target of the profile (<c>--target</c>). With <see cref="Profile"/> it is the name of the generated output.
    /// </summary>
    [Description("--target (empty = the profile's default)")]
    public string Target { get; set; }

    /// <summary>
    /// Variables (<c>--vars</c>).
    /// </summary>
    [Description("--vars, e.g. { \"run_date\": \"2026-01-31\" }")]
    public Dictionary<string, JsonElement> Vars { get; set; }

    /// <summary>
    /// Rebuilds incremental models and seeds from scratch (<c>--full-refresh</c>; build, run and seed).
    /// </summary>
    [DefaultValue(false)]
    [Description("--full-refresh (build, run, seed)")]
    public bool FullRefresh { get; set; }

    /// <summary>
    /// Stops at the first failure (<c>--fail-fast</c>).
    /// </summary>
    [DefaultValue(false)]
    [Description("--fail-fast")]
    public bool FailFast { get; set; }

    /// <summary>
    /// Threads (<c>--threads</c>). 0 = the profile's.
    /// </summary>
    [DefaultValue(0)]
    [Description("--threads (0 = the profile's)")]
    public int Threads { get; set; }

    /// <summary>
    /// Connection of the generated profile: the adapter's fields, e.g. for Postgres
    /// <c>{ "host": "db", "port": 5432, "user": "dbt", "password": "{{secret:dwh-password}}", "dbname": "dwh", "schema": "analytics" }</c>.
    /// The type comes from <see cref="Adapter"/>. Empty = the project brings its own profiles.yml (or use <see cref="ProfilesYml"/>).
    /// </summary>
    [Description("Profile fields of the adapter, e.g. { \"host\": \"db\", \"user\": \"dbt\", \"password\": \"{{secret:dwh-password}}\", \"schema\": \"analytics\" }")]
    public Dictionary<string, JsonElement> Profile { get; set; }

    /// <summary>
    /// A whole profiles.yml instead of <see cref="Profile"/>. Use <c>{{ env_var('NAME') }}</c> with <see cref="Environment"/> for secrets.
    /// </summary>
    [Description("A whole profiles.yml instead of Profile (use env_var() with Environment for secrets)")]
    public string ProfilesYml { get; set; }

    /// <summary>
    /// Environment variables of the run (for <c>env_var()</c> in the project or <see cref="ProfilesYml"/>).
    /// </summary>
    [Description("Environment variables, e.g. { \"DBT_ENV_SECRET_KEY\": \"{{secret:key}}\" }")]
    public Dictionary<string, string> Environment { get; set; }

    /// <summary>
    /// Files written before the run, by path relative to <c>/fulow/files</c>, e.g. a BigQuery key file at <c>keyfile.json</c>
    /// referred to as <c>/fulow/files/keyfile.json</c>.
    /// </summary>
    [Description("Files written before the run under /fulow/files, e.g. { \"keyfile.json\": \"{{secret:bq-key}}\" }")]
    public Dictionary<string, string> Files { get; set; }

    /// <summary>
    /// Further dbt arguments, one item each, e.g. <c>["--defer", "--state", "prod-artifacts"]</c>. Passed as arguments, never to a shell.
    /// </summary>
    [Description("More dbt arguments, one per item, e.g. [\"--warn-error\"]")]
    public List<string> ExtraArguments { get; set; }

    /// <summary>
    /// Image instead of the adapter's (if the worker allows it).
    /// </summary>
    [Description("Image instead of the adapter's default, e.g. ghcr.io/dbt-labs/dbt-postgres:1.9.latest")]
    public string Image { get; set; }

    /// <summary>
    /// Docker network to join instead of the worker's default (for a database on a compose network).
    /// </summary>
    [Description("Docker network to join (empty = worker default; must be allowed by the worker)")]
    public string Network { get; set; }

    /// <summary>
    /// CPUs for the container. 0 = the worker's default.
    /// </summary>
    [DefaultValue(0)]
    [Description("CPUs for the container (0 = worker default)")]
    public double CpuLimit { get; set; }

    /// <summary>
    /// Memory for the container, e.g. <c>2g</c>. Empty = the worker's default.
    /// </summary>
    [Description("Memory for the container, e.g. 2g (empty = worker default)")]
    public string MemoryLimit { get; set; }

    /// <summary>
    /// Seconds before the run is killed. 0 = only the job's execution timeout.
    /// </summary>
    [DefaultValue(0)]
    [Description("Seconds before the run is killed (0 = only the job's execution timeout)")]
    public int TimeoutSeconds { get; set; }

    /// <summary>
    /// When to pull the image.
    /// </summary>
    [DefaultValue(ContainerPullPolicy.IfNotPresent)]
    [Description("When to pull the image: IfNotPresent, Always or Never")]
    public ContainerPullPolicy PullPolicy { get; set; } = ContainerPullPolicy.IfNotPresent;

    /// <summary>
    /// Credentials for a private registry holding the image.
    /// </summary>
    [Description("Credentials for a private registry holding the image")]
    public RegistryCredentials RegistryCredentials { get; set; }
}

/// <summary>
/// dbt commands DbtRunJob runs.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DbtCommand
{
    /// <summary><c>dbt build</c>: seeds, models, snapshots and tests in order.</summary>
    Build,

    /// <summary><c>dbt run</c>: models.</summary>
    Run,

    /// <summary><c>dbt test</c>: tests.</summary>
    Test,

    /// <summary><c>dbt seed</c>: seeds.</summary>
    Seed,

    /// <summary><c>dbt snapshot</c>: snapshots.</summary>
    Snapshot,
}

/// <summary>
/// dbt adapters DbtRunJob knows.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DbtAdapter
{
    /// <summary>dbt-postgres.</summary>
    Postgres,

    /// <summary>dbt-redshift.</summary>
    Redshift,

    /// <summary>dbt-snowflake.</summary>
    Snowflake,

    /// <summary>dbt-bigquery.</summary>
    BigQuery,

    /// <summary>dbt-databricks.</summary>
    Databricks,

    /// <summary>dbt-sqlserver (SQL Server, Azure SQL).</summary>
    SqlServer,

    /// <summary>dbt-synapse (Azure Synapse dedicated SQL pools).</summary>
    Synapse,

    /// <summary>dbt-fabric (Microsoft Fabric Warehouse).</summary>
    Fabric,

    /// <summary>dbt-clickhouse.</summary>
    ClickHouse,

    /// <summary>dbt-duckdb.</summary>
    DuckDb,
}

/// <summary>
/// Result of a dbt run.
/// </summary>
public class DbtRunResult
{
    /// <summary>The dbt command that ran, e.g. build.</summary>
    public string Command { get; set; }

    /// <summary>True when no node ended in error or fail (warnings are a success).</summary>
    public bool Success { get; set; }

    /// <summary>A one-line summary, e.g. "PASS=40 WARN=1 ERROR=0 SKIP=0 TOTAL=41".</summary>
    public string Summary { get; set; }

    /// <summary>Nodes per status (success, pass, warn, error, fail, skipped, ...).</summary>
    public Dictionary<string, int> StatusCounts { get; set; } = [];

    /// <summary>Number of nodes dbt reported.</summary>
    public int Total { get; set; }

    /// <summary>Seconds dbt reported for the whole run.</summary>
    public double ElapsedSeconds { get; set; }

    /// <summary>dbt version from the run results.</summary>
    public string DbtVersion { get; set; }

    /// <summary>dbt invocation id.</summary>
    public string InvocationId { get; set; }

    /// <summary>The nodes (failures and warnings first), up to the worker's limit.</summary>
    public List<DbtNodeResult> Results { get; set; } = [];

    /// <summary>Whether nodes were left out of <see cref="Results"/>.</summary>
    public bool ResultsTruncated { get; set; }

    /// <summary>Exit code of dbt.</summary>
    public long ExitCode { get; set; }

    /// <summary>Image that ran.</summary>
    public string Image { get; set; }

    /// <summary>How long the container ran.</summary>
    public long DurationMs { get; set; }

    /// <summary>The end of dbt's output.</summary>
    public string Output { get; set; }
}

/// <summary>
/// One model, test, seed or snapshot of a dbt run.
/// </summary>
public class DbtNodeResult
{
    /// <summary>dbt's id, e.g. model.shop.orders.</summary>
    public string UniqueId { get; set; }

    /// <summary>Node name, e.g. orders.</summary>
    public string Name { get; set; }

    /// <summary>model, test, seed, snapshot, ...</summary>
    public string ResourceType { get; set; }

    /// <summary>success, pass, warn, error, fail, skipped, ...</summary>
    public string Status { get; set; }

    /// <summary>Seconds it took.</summary>
    public double ExecutionTimeSeconds { get; set; }

    /// <summary>Rows the adapter reported, where it does.</summary>
    public long? RowsAffected { get; set; }

    /// <summary>Failing rows of a test.</summary>
    public long? Failures { get; set; }

    /// <summary>dbt's message (the error of a failed node).</summary>
    public string Message { get; set; }

    /// <summary>The table or view, e.g. "analytics"."orders".</summary>
    public string RelationName { get; set; }

    /// <summary>When it started (UTC), where dbt reported it.</summary>
    public DateTimeOffset? StartedAt { get; set; }

    /// <summary>When it finished (UTC), where dbt reported it.</summary>
    public DateTimeOffset? CompletedAt { get; set; }
}
