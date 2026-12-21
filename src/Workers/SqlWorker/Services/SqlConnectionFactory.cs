using ClickHouse.Driver.ADO;
using DuckDB.NET.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using SqlWorker.Jobs;
using MySqlConnector;
using Npgsql;
using SqlWorker.Options;
using Snowflake.Data.Client;
using System.Data.Common;

namespace SqlWorker.Services;

/// <summary>
/// Factory for creating database connections based on configuration.
/// </summary>
public interface ISqlConnectionFactory
{
    /// <summary>
    /// Creates a database connection for the specified connection name.
    /// </summary>
    /// <param name="connectionName">The connection alias from configuration</param>
    /// <returns>An open database connection</returns>
    /// <exception cref="ArgumentException">If connection name is not found in configuration</exception>
    DbConnection CreateConnection(string connectionName);

    /// <summary>
    /// Gets the available connection names from configuration.
    /// </summary>
    IReadOnlyList<string> GetAvailableConnectionNames();

    /// <summary>
    /// Validates that a connection name exists in configuration.
    /// </summary>
    bool ConnectionExists(string connectionName);

    /// <summary>
    /// Gets the provider type for a connection.
    /// </summary>
    SqlProviderType GetProviderType(string connectionName);

    /// <summary>
    /// Gets the default timeout for a connection.
    /// </summary>
    int GetDefaultTimeout(string connectionName);

    /// <summary>
    /// Gets the configuration of a connection.
    /// </summary>
    SqlConnectionConfig GetConnectionConfig(string connectionName);

    /// <summary>
    /// The connection a job uses: the configured one it names, or its own connection string with the guardrails of
    /// <see cref="SqlWorkerOptions.ConnectionStringDefaults"/>.
    /// </summary>
    /// <exception cref="PermanentJobException">If the job names no usable connection.</exception>
    SqlConnectionConfig Resolve(SqlJobData jobData);

    /// <summary>
    /// The connection of a job that names a configured connection or brings its own connection string.
    /// </summary>
    /// <exception cref="PermanentJobException">If the job names no usable connection.</exception>
    SqlConnectionConfig Resolve(string connectionName, string connectionString, SqlProviderType? provider);

    /// <summary>
    /// Creates a (closed) connection for a resolved configuration.
    /// </summary>
    DbConnection CreateConnection(SqlConnectionConfig config);
}

/// <summary>
/// Default implementation of ISqlConnectionFactory.
/// </summary>
public class SqlConnectionFactory(IOptions<SqlWorkerOptions> options) : ISqlConnectionFactory
{
    private readonly SqlWorkerOptions _options = options.Value;

    public DbConnection CreateConnection(string connectionName)
    {
        if (!_options.Connections.TryGetValue(connectionName, out var config))
        {
            var available = string.Join(", ", _options.Connections.Keys);
            throw new ArgumentException(
                $"Connection '{connectionName}' not found in configuration. Available connections: {available}",
                nameof(connectionName));
        }

        return CreateConnection(config);
    }

    public SqlConnectionConfig Resolve(SqlJobData jobData) => SqlConnectionResolver.Resolve(_options, jobData);

    public SqlConnectionConfig Resolve(string connectionName, string connectionString, SqlProviderType? provider) => SqlConnectionResolver.Resolve(_options, connectionName, connectionString, provider);

    public DbConnection CreateConnection(SqlConnectionConfig config)
    {
        // Read-only connections ask the server for read-only sessions (see SqlStatementGuard.BuildConnectionString)
        var connectionString = SqlStatementGuard.BuildConnectionString(config);

        DbConnection connection = config.Provider switch
        {
            // Synapse and Fabric speak the SQL Server protocol; Microsoft.Data.SqlClient.Extensions.Azure adds the Entra ID sign-ins
            // (Authentication=Active Directory Service Principal, Managed Identity, Workload Identity, Default).
            SqlProviderType.SqlServer or SqlProviderType.AzureSynapse or SqlProviderType.MicrosoftFabric => new SqlConnection(connectionString),
            SqlProviderType.PostgreSql => new NpgsqlConnection(connectionString),
            SqlProviderType.MySql => new MySqlConnection(connectionString),
            SqlProviderType.Snowflake => new SnowflakeDbConnection(connectionString),
            SqlProviderType.ClickHouse => CreateClickHouseConnection(connectionString, config.ReadOnly),
            SqlProviderType.DuckDb => new DuckDBConnection(connectionString),
            SqlProviderType.BigQuery or SqlProviderType.Databricks => throw new NotSupportedException($"{config.Provider} is not reached through ADO.NET; the job runs it with its own runner."),
            _ => throw new NotSupportedException($"Database provider '{config.Provider}' is not supported")
        };

        return connection;
    }

    /// <summary>
    /// ClickHouse over HTTP. A read-only connection asks the server for readonly=2: no writes and no DDL, while the query may still
    /// carry settings (max_execution_time and the like).
    /// </summary>
    private static ClickHouseConnection CreateClickHouseConnection(string connectionString, bool readOnly)
    {
        var connection = new ClickHouseConnection(connectionString);

        if (readOnly)
            connection.CustomSettings["readonly"] = 2;

        return connection;
    }

    public IReadOnlyList<string> GetAvailableConnectionNames() => _options.GetConnectionNames();

    public bool ConnectionExists(string connectionName) => _options.Connections.ContainsKey(connectionName);

    public SqlProviderType GetProviderType(string connectionName)
    {
        if (!_options.Connections.TryGetValue(connectionName, out var config))
            throw new ArgumentException($"Connection '{connectionName}' not found", nameof(connectionName));

        return config.Provider;
    }

    public int GetDefaultTimeout(string connectionName)
    {
        if (!_options.Connections.TryGetValue(connectionName, out var config))
            throw new ArgumentException($"Connection '{connectionName}' not found", nameof(connectionName));

        return config.DefaultTimeoutSeconds;
    }

    public SqlConnectionConfig GetConnectionConfig(string connectionName)
    {
        if (!_options.Connections.TryGetValue(connectionName, out var config))
            throw new ArgumentException($"Connection '{connectionName}' not found", nameof(connectionName));

        return config;
    }
}
