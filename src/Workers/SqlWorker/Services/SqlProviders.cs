using SqlWorker.Options;
using System.Data;
using System.Data.Common;

namespace SqlWorker.Services;

/// <summary>
/// How a placeholder of a job's query (<c>@name</c>) is written for a database.
/// </summary>
public enum SqlParameterStyle
{
    /// <summary>
    /// <c>@name</c>, left as written (SQL Server family, PostgreSQL, MySQL, BigQuery).
    /// </summary>
    AtName,

    /// <summary>
    /// <c>?</c>, bound by position with parameters named 1, 2, ... (Snowflake).
    /// </summary>
    Positional,

    /// <summary>
    /// <c>$name</c> (DuckDB).
    /// </summary>
    DollarName,

    /// <summary>
    /// <c>{name:Type}</c>, with the ClickHouse type taken from the value (ClickHouse).
    /// </summary>
    ClickHouseTyped,

    /// <summary>
    /// <c>:name</c> (Databricks SQL).
    /// </summary>
    ColonName,
}

/// <summary>
/// What each database supports and how the worker talks to it. Knows no database driver.
/// </summary>
public static class SqlProviders
{
    /// <summary>
    /// Databases reached over the SQL Server protocol (TDS) with Microsoft.Data.SqlClient.
    /// </summary>
    public static bool IsSqlServerFamily(SqlProviderType provider) => provider is SqlProviderType.SqlServer or SqlProviderType.AzureSynapse or SqlProviderType.MicrosoftFabric;

    /// <summary>
    /// Databases the worker reaches through ADO.NET and Dapper; the others (BigQuery, Databricks) have their own runner.
    /// </summary>
    public static bool IsAdoNet(SqlProviderType provider) => provider is not (SqlProviderType.BigQuery or SqlProviderType.Databricks);

    /// <summary>
    /// Whether the database has transactions the worker can open and roll back.
    /// </summary>
    public static bool SupportsTransactions(SqlProviderType provider) => provider is not (SqlProviderType.ClickHouse or SqlProviderType.BigQuery or SqlProviderType.Databricks);

    /// <summary>
    /// Whether <see cref="Jobs.SqlCommandType.StoredProcedure"/> can be used. BigQuery, Databricks and Snowflake call procedures with
    /// <c>CALL name(...)</c> as a Text command; ClickHouse and DuckDB have none.
    /// </summary>
    public static bool SupportsStoredProcedureCommand(SqlProviderType provider) => IsSqlServerFamily(provider) || provider is SqlProviderType.PostgreSql or SqlProviderType.MySql;

    /// <summary>
    /// How placeholders are written for the database.
    /// </summary>
    public static SqlParameterStyle ParameterStyle(SqlProviderType provider) => provider switch
    {
        SqlProviderType.Snowflake => SqlParameterStyle.Positional,
        SqlProviderType.DuckDb => SqlParameterStyle.DollarName,
        SqlProviderType.ClickHouse => SqlParameterStyle.ClickHouseTyped,
        SqlProviderType.Databricks => SqlParameterStyle.ColonName,
        _ => SqlParameterStyle.AtName,
    };

    /// <summary>
    /// The SQL dialect whose strings, identifiers and comments the read-only check reads the query by: SQL Server (T-SQL),
    /// PostgreSQL (standard strings, dollar quoting) or MySQL (backticks, backslash escapes, # comments).
    /// </summary>
    public static SqlProviderType GuardDialect(SqlProviderType provider) => provider switch
    {
        SqlProviderType.AzureSynapse or SqlProviderType.MicrosoftFabric => SqlProviderType.SqlServer,
        SqlProviderType.Snowflake or SqlProviderType.DuckDb => SqlProviderType.PostgreSql,
        SqlProviderType.BigQuery or SqlProviderType.ClickHouse or SqlProviderType.Databricks => SqlProviderType.MySql,
        _ => provider,
    };

    /// <summary>
    /// Isolation level of the transaction a read-only job runs in. Synapse and Fabric choose their own (Synapse dedicated pools
    /// read uncommitted or with read committed snapshot, Fabric only has snapshot isolation), and DuckDB only knows snapshot.
    /// </summary>
    public static IsolationLevel ReadOnlyIsolation(SqlProviderType provider) => provider switch
    {
        SqlProviderType.AzureSynapse or SqlProviderType.MicrosoftFabric or SqlProviderType.DuckDb => IsolationLevel.Unspecified,
        _ => IsolationLevel.ReadCommitted,
    };

    // Entra ID modes that need a person at a browser or a device code; a worker has neither.
    private static readonly string[] _interactiveAuthentication = ["active directory interactive", "active directory device code flow"];

    /// <summary>
    /// Returns why a connection string cannot work for the database, or null. Never quotes the connection string.
    /// </summary>
    public static string FindConnectionStringProblem(SqlProviderType provider, string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString) || !IsSqlServerFamily(provider))
            return null;

        DbConnectionStringBuilder builder;

        try
        {
            builder = new DbConnectionStringBuilder { ConnectionString = connectionString };
        }
        catch (ArgumentException)
        {
            return "the connection string is not in key=value; form.";
        }

        if (builder.TryGetValue("Authentication", out var authentication) && authentication is string mode
            && _interactiveAuthentication.Contains(mode.Trim().ToLowerInvariant()))
            return $"Authentication={mode} needs a signed-in person; a worker can use SQL login, Active Directory Service Principal, Active Directory Managed Identity, Active Directory Workload Identity or Active Directory Default.";

        return null;
    }
}
