using Milvasoft.Fulow.Sdk.Worker.Attributes;
using SqlWorker.Options;
using System.ComponentModel;
using System.Text.Json;

namespace SqlWorker.Jobs;

/// <summary>
/// Job data of <c>SchemaSnapshotJob</c>: which database, what to capture, and what to compare it with.
/// </summary>
[JobDataForm(JobDataForms.SchemaSnapshot)]
public class SchemaSnapshotJobData
{
    /// <summary>
    /// Connection alias from the worker's configuration. Leave empty to use <see cref="ConnectionString"/>.
    /// </summary>
    [Description("Database connection alias (configured in worker's appsettings.json). Leave empty to use ConnectionString")]
    [DynamicEnum(SqlJobData.ConnectionsConfigKey)]
    public string ConnectionName { get; set; }

    /// <summary>
    /// A connection string from a project secret, such as <c>{{secret:orders-db}}</c>. Used when ConnectionName is empty; needs <see cref="Provider"/>.
    /// </summary>
    [Description("Connection string from a project secret, e.g. {{secret:orders-db}}. Used when ConnectionName is empty; needs Provider")]
    public string ConnectionString { get; set; }

    /// <summary>
    /// The database of <see cref="ConnectionString"/>.
    /// </summary>
    [Description("Database of the connection string: PostgreSql, SqlServer or MySql")]
    public SqlProviderType? Provider { get; set; }

    /// <summary>
    /// Name under which the snapshot is kept, to be compared with on the next run. Default: the connection name (or the server)
    /// and the database, plus a short hash of the patterns when there are any.
    /// </summary>
    [Description("Name the snapshot is kept under for the next run's comparison. Default: connection and database name")]
    public string SnapshotKey { get; set; }

    /// <summary>
    /// Schemas to capture (MySQL: databases), with * and ? wildcards. Empty: every user schema (MySQL: the connection's database).
    /// </summary>
    [Description("Schemas to capture, with * and ? wildcards (MySQL: databases). Empty: all user schemas")]
    public List<string> IncludeSchemas { get; set; }

    /// <summary>
    /// Schemas to leave out, with * and ? wildcards.
    /// </summary>
    [Description("Schemas to leave out, with * and ? wildcards")]
    public List<string> ExcludeSchemas { get; set; }

    /// <summary>
    /// Tables and views to capture, with * and ? wildcards; a pattern with a dot matches schema.table. Empty: all.
    /// </summary>
    [Description("Tables and views to capture, with * and ? wildcards; a pattern with a dot matches schema.table. Empty: all")]
    public List<string> IncludeTables { get; set; }

    /// <summary>
    /// Tables and views to leave out, with * and ? wildcards.
    /// </summary>
    [Description("Tables and views to leave out, with * and ? wildcards (e.g. tmp_*, *.__EFMigrationsHistory)")]
    public List<string> ExcludeTables { get; set; }

    /// <summary>
    /// Adds approximate row counts and sizes of the tables from the database's statistics (never a COUNT(*)).
    /// </summary>
    [DefaultValue(false)]
    [Description("Add approximate row counts and sizes per table from the database's statistics")]
    public bool IncludeStatistics { get; set; }

    /// <summary>
    /// Keeps the text of view, procedure, function and trigger definitions in the returned snapshot, not only their hashes.
    /// </summary>
    [DefaultValue(false)]
    [Description("Include the definition text of views, procedures, functions and triggers in the returned snapshot")]
    public bool IncludeDefinitions { get; set; }

    /// <summary>
    /// Stores this snapshot as the one the next run compares with. False: only compare (a dry check).
    /// </summary>
    [DefaultValue(true)]
    [Description("Store this snapshot for the next run's comparison. False compares only")]
    public bool Save { get; set; } = true;

    /// <summary>
    /// Returns the whole snapshot in the result, not only the differences.
    /// </summary>
    [DefaultValue(false)]
    [Description("Return the whole snapshot in the result")]
    public bool IncludeSnapshot { get; set; }

    /// <summary>
    /// A snapshot to compare with instead of the stored one: the result of an earlier run (its snapshot is used), a snapshot,
    /// or either as JSON text.
    /// </summary>
    [Description("Snapshot to compare with instead of the stored one, e.g. {{ steps.before.result.snapshot }}")]
    public JsonElement? CompareTo { get; set; }

    /// <summary>
    /// Changes listed at most; the summary still counts all of them.
    /// </summary>
    [DefaultValue(500)]
    [Description("Changes listed at most (the summary counts all). 0 = 500")]
    public int MaxChanges { get; set; } = 500;

    /// <summary>
    /// Fails the job, after storing the snapshot, when a change is breaking.
    /// </summary>
    [DefaultValue(false)]
    [Description("Fail the job when a change is breaking (dropped table or column, narrower type, NOT NULL)")]
    public bool FailOnBreaking { get; set; }

    /// <summary>
    /// Timeout of each catalog query in seconds. 0: the connection's default.
    /// </summary>
    [DefaultValue(0)]
    [Description("Timeout of each catalog query in seconds (0 = use connection default)")]
    public int TimeoutSeconds { get; set; }
}
