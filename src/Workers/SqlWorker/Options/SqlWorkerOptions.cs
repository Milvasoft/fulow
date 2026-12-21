namespace SqlWorker.Options;

/// <summary>
/// Configuration options for SQL Worker.
/// </summary>
public class SqlWorkerOptions
{
    /// <summary>
    /// Configuration section key in appsettings.json.
    /// </summary>
    public const string SectionKey = "SqlExecutorConfig";

    /// <summary>
    /// Named database connections available to jobs.
    /// Key is the connection alias (e.g., "MainDatabase"), value is the connection configuration.
    /// </summary>
    public Dictionary<string, SqlConnectionConfig> Connections { get; set; } = [];

    /// <summary>
    /// Whether a job may bring its own connection string (from a project secret) instead of naming a configured connection.
    /// Default: true. Turn it off to limit the worker to <see cref="Connections"/>.
    /// </summary>
    public bool AllowConnectionStrings { get; set; } = true;

    /// <summary>
    /// The guardrails of jobs that bring their own connection string. The connection string and provider of this entry are
    /// not used. Default: a connection that can write, with stored procedures, 30 s timeout and no row limit.
    /// </summary>
    public SqlConnectionConfig ConnectionStringDefaults { get; set; } = new() { DuckDbExternalAccess = false };

    /// <summary>
    /// Whether a job may bring its own DuckDB connection string. DuckDB runs inside the worker, so such a job opens database
    /// files on the worker's disk and, unless <see cref="SqlConnectionConfig.DuckDbExternalAccess"/> of
    /// <see cref="ConnectionStringDefaults"/> is on, cannot read or write other files or URLs. Default: false; configured
    /// DuckDB connections are not affected.
    /// </summary>
    public bool AllowDuckDbConnectionStrings { get; set; }

    /// <summary>
    /// Gets the list of available connection names (aliases).
    /// </summary>
    public IReadOnlyList<string> GetConnectionNames() => [.. Connections.Keys];
}

/// <summary>
/// Individual database connection configuration.
/// </summary>
public class SqlConnectionConfig
{
    /// <summary>
    /// Database connection string.
    /// </summary>
    public string ConnectionString { get; set; }

    /// <summary>
    /// Database provider type.
    /// </summary>
    public SqlProviderType Provider { get; set; }

    /// <summary>
    /// Default command timeout in seconds.
    /// </summary>
    public int DefaultTimeoutSeconds { get; set; } = 30;

    /// <summary>
    /// Allows only single read-only statements, run in a transaction that is always rolled back and that PostgreSQL and MySQL
    /// also keep read-only. Stored procedures and NonQuery jobs are refused. Default: false.
    /// The real boundary is a database user that can only read: give a read-only connection such a user.
    /// </summary>
    public bool ReadOnly { get; set; }

    /// <summary>
    /// Whether jobs may call stored procedures on this connection. Default: true.
    /// </summary>
    public bool AllowStoredProcedures { get; set; } = true;

    /// <summary>
    /// Most rows a Reader job can return, whatever its own MaxRows says. 0 = no limit. Default: 0.
    /// </summary>
    public int MaxRowsHardLimit { get; set; }

    /// <summary>
    /// Approximate limit on the size of a Reader job's rows as JSON; rows past it are left out and the result is marked
    /// as truncated. 0 = no limit. Default: 0.
    /// </summary>
    public long MaxResultBytes { get; set; }

    /// <summary>
    /// DuckDB only: whether queries may read and write files and URLs outside the database (read_parquet, COPY, ATTACH,
    /// httpfs). Default: true for configured connections; a job's own connection string uses the value of
    /// <see cref="SqlWorkerOptions.ConnectionStringDefaults"/>, set to false there unless changed.
    /// </summary>
    public bool DuckDbExternalAccess { get; set; } = true;
}

/// <summary>
/// Supported SQL database providers. Job data names them as text, like the other enums of the job.
/// </summary>
[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter))]
public enum SqlProviderType
{
    /// <summary>
    /// Microsoft SQL Server (Microsoft.Data.SqlClient)
    /// </summary>
    SqlServer,

    /// <summary>
    /// PostgreSQL (Npgsql)
    /// </summary>
    PostgreSql,

    /// <summary>
    /// MySQL/MariaDB (MySqlConnector)
    /// </summary>
    MySql,

    /// <summary>
    /// Azure Synapse Analytics, dedicated or serverless SQL pool (Microsoft.Data.SqlClient; SQL login or Microsoft Entra ID).
    /// </summary>
    AzureSynapse,

    /// <summary>
    /// Microsoft Fabric Warehouse or a lakehouse's SQL analytics endpoint (Microsoft.Data.SqlClient; Microsoft Entra ID).
    /// </summary>
    MicrosoftFabric,

    /// <summary>
    /// Snowflake (Snowflake.Data).
    /// </summary>
    Snowflake,

    /// <summary>
    /// Google BigQuery (Google.Cloud.BigQuery.V2; not ADO.NET, run by the worker's BigQuery runner).
    /// </summary>
    BigQuery,

    /// <summary>
    /// ClickHouse over HTTP(S) (ClickHouse.Driver, the official client).
    /// </summary>
    ClickHouse,

    /// <summary>
    /// DuckDB, in memory or a database file on the worker (DuckDB.NET).
    /// </summary>
    DuckDb,

    /// <summary>
    /// Databricks SQL warehouse (Databricks SQL Statement Execution API; personal access token or Microsoft Entra ID).
    /// </summary>
    Databricks
}
