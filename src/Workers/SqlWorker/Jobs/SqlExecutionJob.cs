using Dapper;
using Microsoft.Data.SqlClient;
using Milvasoft.Fulow.Sdk.Worker.Abstractions;
using Milvasoft.Fulow.Sdk.Worker.Exceptions;
using MySqlConnector;
using Npgsql;
using SqlWorker.Options;
using SqlWorker.Services;
using System.Data;
using System.Data.Common;
using System.Text.Json;

namespace SqlWorker.Jobs;

/// <summary>
/// SQL execution job that supports multiple database providers.
/// Uses Dapper for lightweight, high-performance database operations.
/// </summary>
public class SqlExecutionJob(ISqlConnectionFactory connectionFactory, IWarehouseRunners warehouseRunners = null) : IAsyncJobWithResult<SqlJobData, string>
{
    private readonly ISqlConnectionFactory _connectionFactory = connectionFactory;

    public async Task<string> ExecuteAsync(IJobContext context)
    {
        // 1. Deserialize job data
        var jobData = context.GetRequiredData<SqlJobData>();

        // 2. The configured connection it names, or its own connection string
        var connectionConfig = _connectionFactory.Resolve(jobData);

        SqlStatementGuard.EnsureAllowed(jobData, connectionConfig);

        // The connection string itself is never logged: it holds the password.
        context.LogInformation($"Executing SQL on {SqlJobData.LabelOf(jobData)} ({connectionConfig.Provider})");
        context.LogInformation($"Query type: {jobData.QueryType}, Command type: {jobData.CommandType}");

        var timeout = jobData.TimeoutSeconds > 0 ? jobData.TimeoutSeconds : connectionConfig.DefaultTimeoutSeconds;

        // Values arrive as JSON elements; every database gets plain .NET values, with placeholders written its own way.
        var values = jobData.Parameters?.ToDictionary(p => p.Key, p => p.Value is JsonElement je ? ConvertJsonElement(je) : p.Value) ?? [];
        var rewritten = jobData.CommandType == SqlCommandType.StoredProcedure
            ? new SqlRewrittenQuery(jobData.Query, [.. values.Select(v => new SqlBoundParameter(v.Key, v.Value))])
            : SqlParameterRewriter.Rewrite(jobData.Query, connectionConfig.Provider, values);

        if (values.Count > 0)
            context.LogInformation($"Parameters: {values.Count} parameter(s)");

        try
        {
            // BigQuery and Databricks are not ADO.NET databases: they have runners of their own.
            if (!SqlProviders.IsAdoNet(connectionConfig.Provider))
            {
                var runners = warehouseRunners ?? throw new PermanentJobException($"{connectionConfig.Provider} is not set up on this worker.");

                return await runners.RunAsync(connectionConfig, jobData, rewritten, timeout, context);
            }

            // 3. Create connection
            using var connection = _connectionFactory.CreateConnection(connectionConfig);

            await connection.OpenAsync(context.CancellationToken);
            context.LogInformation("Database connection opened");

            if (connectionConfig.ReadOnly)
                await EnforceReadOnlySessionAsync(connection, connectionConfig.Provider, context.CancellationToken);

            // 4. Setup command parameters
            var commandType = jobData.CommandType == SqlCommandType.StoredProcedure ? CommandType.StoredProcedure : CommandType.Text;

            var parameters = new DynamicParameters();

            foreach (var parameter in rewritten.Parameters)
                parameters.Add(parameter.Name, parameter.Value);

            var query = rewritten.Sql;

            // 5. Execute with optional transaction. A read-only connection runs in a read-only transaction that is rolled back,
            // where the database has transactions; ClickHouse refuses writes itself (readonly=2).
            if (connectionConfig.ReadOnly && SqlProviders.SupportsTransactions(connectionConfig.Provider))
                return await ExecuteInReadOnlyTransactionAsync(connection, jobData, query, connectionConfig, commandType, timeout, parameters, context);

            if (jobData.UseTransaction)
            {
                return await ExecuteWithTransactionAsync(connection, jobData, query, connectionConfig, commandType, timeout, parameters, context);
            }

            return await ExecuteQueryAsync(connection, null, jobData, query, connectionConfig, commandType, timeout, parameters, context);
        }
        catch (Exception ex) when (ex is not PermanentJobException)
        {
            if (ex is OperationCanceledException && context.CancellationToken.IsCancellationRequested)
                throw;

            context.LogError($"SQL execution failed: {ex.Message}");

            // Determine if error is permanent (configuration/syntax) or transient (connection/timeout)
            if (IsPermanentError(ex))
            {
                throw new PermanentJobException($"SQL error: {ex.Message}", ex);
            }

            throw;
        }
    }

    /// <summary>
    /// Makes the database itself refuse writes where it can. Reset when the connection returns to the pool.
    /// </summary>
    private static async Task EnforceReadOnlySessionAsync(DbConnection connection, SqlProviderType provider, CancellationToken cancellationToken)
    {
        var sql = provider switch
        {
            SqlProviderType.PostgreSql => "SET SESSION CHARACTERISTICS AS TRANSACTION READ ONLY",
            SqlProviderType.MySql => "SET SESSION TRANSACTION READ ONLY",
            _ => null
        };

        if (sql != null)
            await connection.ExecuteAsync(new CommandDefinition(sql, cancellationToken: cancellationToken));
    }

    /// <summary>
    /// Runs the query in a transaction the database itself keeps read-only where it can, and rolls it back whatever happened:
    /// PostgreSQL gets SET TRANSACTION READ ONLY, MySQL a START TRANSACTION READ ONLY, and on SQL Server, which has no read-only
    /// transaction, the rollback undoes any data change while BACKUP, RESTORE, KILL and RECONFIGURE refuse to run in a transaction.
    /// None of this replaces a database user that can only read.
    /// </summary>
    private static async Task<string> ExecuteInReadOnlyTransactionAsync(DbConnection connection,
                                                                        SqlJobData jobData,
                                                                        string query,
                                                                        SqlConnectionConfig connectionConfig,
                                                                        CommandType commandType,
                                                                        int timeout,
                                                                        DynamicParameters parameters,
                                                                        IJobContext context)
    {
        var isolationLevel = jobData.UseTransaction ? ToIsolationLevel(jobData.IsolationLevel) : SqlProviders.ReadOnlyIsolation(connectionConfig.Provider);

        await using var transaction = connection is MySqlConnection mySql
            ? await mySql.BeginTransactionAsync(isolationLevel, isReadOnly: true, context.CancellationToken)
            : await connection.BeginTransactionAsync(isolationLevel, context.CancellationToken);

        try
        {
            if (connectionConfig.Provider == SqlProviderType.PostgreSql)
                await connection.ExecuteAsync(new CommandDefinition("SET TRANSACTION READ ONLY", transaction: transaction, cancellationToken: context.CancellationToken));

            return await ExecuteQueryAsync(connection, transaction, jobData, query, connectionConfig, commandType, timeout, parameters, context);
        }
        finally
        {
            try
            {
                await transaction.RollbackAsync(CancellationToken.None);
            }
            catch (InvalidOperationException)
            {
                // Already completed by the server (for example after a failed statement); nothing to undo
            }
        }
    }

    private static IsolationLevel ToIsolationLevel(SqlIsolationLevel level) => level switch
    {
        SqlIsolationLevel.ReadUncommitted => IsolationLevel.ReadUncommitted,
        SqlIsolationLevel.ReadCommitted => IsolationLevel.ReadCommitted,
        SqlIsolationLevel.RepeatableRead => IsolationLevel.RepeatableRead,
        SqlIsolationLevel.Serializable => IsolationLevel.Serializable,
        SqlIsolationLevel.Snapshot => IsolationLevel.Snapshot,
        _ => IsolationLevel.ReadCommitted
    };

    private static async Task<string> ExecuteWithTransactionAsync(DbConnection connection,
                                                                  SqlJobData jobData,
                                                                  string query,
                                                                  SqlConnectionConfig connectionConfig,
                                                                  CommandType commandType,
                                                                  int timeout,
                                                                  DynamicParameters parameters,
                                                                  IJobContext context)
    {
        var isolationLevel = ToIsolationLevel(jobData.IsolationLevel);

        using var transaction = await connection.BeginTransactionAsync(isolationLevel, context.CancellationToken);
        context.LogInformation($"Transaction started with isolation level: {isolationLevel}");

        try
        {
            var result = await ExecuteQueryAsync(connection, transaction, jobData, query, connectionConfig, commandType, timeout, parameters, context);

            transaction.Commit();
            context.LogInformation("Transaction committed");

            return result;
        }
        catch
        {
            transaction.Rollback();
            context.LogWarning("Transaction rolled back due to error");
            throw;
        }
    }

    private static async Task<string> ExecuteQueryAsync(DbConnection connection,
                                                        DbTransaction transaction,
                                                        SqlJobData jobData,
                                                        string query,
                                                        SqlConnectionConfig connectionConfig,
                                                        CommandType commandType,
                                                        int timeout,
                                                        DynamicParameters parameters,
                                                        IJobContext context)
    {
        var commandDefinition = new CommandDefinition(query,
                                                      parameters,
                                                      transaction,
                                                      timeout,
                                                      commandType,
                                                      cancellationToken: context.CancellationToken);

        return jobData.QueryType switch
        {
            SqlQueryType.NonQuery => await ExecuteNonQueryAsync(connection, commandDefinition, context),
            SqlQueryType.Scalar => await ExecuteScalarAsync(connection, commandDefinition, context),
            SqlQueryType.Reader => await ExecuteReaderAsync(connection, commandDefinition, SqlStatementGuard.GetEffectiveMaxRows(jobData.MaxRows, connectionConfig.MaxRowsHardLimit), connectionConfig.MaxResultBytes, context),
            _ => throw new PermanentJobException($"Unknown query type: {jobData.QueryType}")
        };
    }

    private static async Task<string> ExecuteNonQueryAsync(IDbConnection connection,
                                                           CommandDefinition command,
                                                           IJobContext context)
    {
        var affectedRows = await connection.ExecuteAsync(command);

        context.LogInformation($"NonQuery executed: {affectedRows} row(s) affected");

        return SqlResults.NonQuery(affectedRows);
    }

    private static async Task<string> ExecuteScalarAsync(IDbConnection connection,
                                                         CommandDefinition command,
                                                         IJobContext context)
    {
        var result = await connection.ExecuteScalarAsync(command);

        context.LogInformation($"Scalar executed: {result ?? "null"}");

        return SqlResults.Scalar(result);
    }

    private static async Task<string> ExecuteReaderAsync(DbConnection connection,
                                                         CommandDefinition command,
                                                         int maxRows,
                                                         long maxResultBytes,
                                                         IJobContext context)
    {
        // Streamed so that only the rows being kept are ever held in memory
        var rows = new SqlRowCollector(maxRows, maxResultBytes);

        var reader = connection.QueryUnbufferedAsync(command.CommandText, command.Parameters, (DbTransaction)command.Transaction, command.CommandTimeout, command.CommandType);

        await foreach (object row in reader.WithCancellation(context.CancellationToken))
        {
            if (!rows.Add(row))
                break;
        }

        context.LogInformation($"Reader executed: {rows.Rows.Count} row(s) returned{(maxRows > 0 ? $" (max: {maxRows})" : "")}{(rows.Truncated ? " (truncated)" : "")}");

        return SqlResults.Reader(rows);
    }

    private static object ConvertJsonElement(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString(),
        JsonValueKind.Number when element.TryGetInt32(out var i) => i,
        JsonValueKind.Number when element.TryGetInt64(out var l) => l,
        JsonValueKind.Number => element.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null => null,
        _ => element.GetRawText()
    };

    /// <summary>
    /// Whether retrying cannot help: a syntax error, a missing object, a refused sign-in or permission, a broken constraint.
    /// </summary>
    internal static bool IsPermanentError(Exception ex)
    {
        // Error codes first: server messages can be localized, which would make the text match below miss them
        var isPermanentCode = ex switch
        {
            PostgresException pg => pg.SqlState.Length >= 2 && pg.SqlState[..2] is "22" or "23" or "28" or "3D" or "3F" or "42",
            SqlException sql => sql.Number is 102 or 105 or 156 or 207 or 208 or 229 or 230 or 262 or 515 or 547 or 2601 or 2627 or 2812 or 18456
                                // Entra ID sign-in refused (no access to the server or database, unknown principal)
                                or 33155 or 33134 or 33156 or 40532 or 15151 or 15247 or 24528,
            MySqlException my => my.Number is 1044 or 1045 or 1049 or 1054 or 1062 or 1064 or 1142 or 1143 or 1146 or 1216 or 1217 or 1364 or 1406 or 1451 or 1452,
            // Snowflake and other drivers that report a SQLSTATE: syntax/access (42), authorization (28), data (22), constraints (23)
            DbException db when db.SqlState is { Length: >= 2 } state => state[..2] is "22" or "23" or "28" or "42",
            _ => false
        };

        if (isPermanentCode)
            return true;

        var message = ex.Message.ToLowerInvariant();

        // SQL syntax errors, permission errors, invalid object names are permanent
        return message.Contains("syntax") ||
               message.Contains("permission") ||
               message.Contains("denied") ||
               message.Contains("invalid object") ||
               message.Contains("does not exist") ||
               message.Contains("unknown column") ||
               message.Contains("constraint") ||
               message.Contains("duplicate") ||
               message.Contains("violation") ||
               // DuckDB and ClickHouse name the kind of error
               message.Contains("parser error") ||
               message.Contains("binder error") ||
               message.Contains("catalog error") ||
               message.Contains("unknown_table") ||
               message.Contains("unknown_identifier") ||
               message.Contains("readonly");
    }
}
