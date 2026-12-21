using Milvasoft.Fulow.Sdk.Worker.Exceptions;
using SqlWorker.Jobs;
using SqlWorker.Options;
using System.Data.Common;

namespace SqlWorker.Services;

/// <summary>
/// Picks the connection of a job: the configured one it names, or its own connection string (from a project secret) with the
/// guardrails of <see cref="SqlWorkerOptions.ConnectionStringDefaults"/>. Knows no database driver.
/// </summary>
public static class SqlConnectionResolver
{
    /// <summary>
    /// The connection a job uses.
    /// </summary>
    /// <exception cref="PermanentJobException">If the job names no usable connection.</exception>
    public static SqlConnectionConfig Resolve(SqlWorkerOptions options, SqlJobData jobData)
        => Resolve(options, jobData.ConnectionName, jobData.ConnectionString, jobData.Provider);

    /// <summary>
    /// The connection of a job that names a configured connection or brings its own connection string, whatever its job data class.
    /// </summary>
    /// <exception cref="PermanentJobException">If the job names no usable connection.</exception>
    public static SqlConnectionConfig Resolve(SqlWorkerOptions options, string connectionName, string connectionString, SqlProviderType? provider)
    {
        if (!string.IsNullOrWhiteSpace(connectionName))
        {
            if (options.Connections.TryGetValue(connectionName, out var configured))
                return configured;

            var available = string.Join(", ", options.Connections.Keys);

            throw new PermanentJobException($"Connection '{connectionName}' not found. Available: {available}");
        }

        if (string.IsNullOrWhiteSpace(connectionString))
            throw new PermanentJobException("Name a configured connection (ConnectionName) or give a connection string (ConnectionString).");

        if (!options.AllowConnectionStrings)
            throw new PermanentJobException("This worker runs only its configured connections (SqlExecutorConfig:AllowConnectionStrings is off).");

        // A reference the API could not resolve arrives as it was written; never try to connect with it.
        if (connectionString.Contains("{{secret:", StringComparison.OrdinalIgnoreCase))
            throw new PermanentJobException("The connection string's secret was not resolved. Check that the secret exists in the job's project.");

        if (provider is not { } resolvedProvider)
            throw new PermanentJobException($"Provider is required with a connection string: {string.Join(", ", Enum.GetNames<SqlProviderType>())}.");

        if (!Enum.IsDefined(resolvedProvider))
            throw new PermanentJobException($"Provider '{resolvedProvider}' is not known.");

        if (resolvedProvider == SqlProviderType.DuckDb && !options.AllowDuckDbConnectionStrings)
            throw new PermanentJobException("DuckDB runs inside the worker, so a job may bring its own DuckDB connection string only when SqlExecutorConfig:AllowDuckDbConnectionStrings is on. Use a configured connection instead.");

        var defaults = options.ConnectionStringDefaults ?? new SqlConnectionConfig();

        return new SqlConnectionConfig
        {
            ConnectionString = GuardJobConnectionString(resolvedProvider, connectionString),
            Provider = resolvedProvider,
            DefaultTimeoutSeconds = defaults.DefaultTimeoutSeconds,
            ReadOnly = defaults.ReadOnly,
            AllowStoredProcedures = defaults.AllowStoredProcedures,
            MaxRowsHardLimit = defaults.MaxRowsHardLimit,
            MaxResultBytes = defaults.MaxResultBytes,
            DuckDbExternalAccess = defaults.DuckDbExternalAccess,
        };
    }

    // Keywords, written without spaces, dashes or underscores and in lower case, that make a driver read or write files of
    // the worker, or reach it through a local socket or pipe. A job's own connection string may point at any server, so it
    // may not use them.
    private static readonly HashSet<string> _mySqlFileKeywords =
    [
        "allowloadlocalinfile", "allowloadlocalinfileinpath", "certificatefile", "certificatepassword", "sslca", "cacertificatefile",
        "sslcert", "sslkey", "serverrsapublickeyfile", "pipe", "pipename", "connectionprotocol", "connectprotocol", "protocol", "transport",
    ];

    private static readonly HashSet<string> _postgresFileKeywords = ["passfile", "rootcertificate", "sslcertificate", "sslkey", "sslpassword", "options"];

    private static readonly HashSet<string> _sqlServerFileKeywords = ["attachdbfilename", "extendedproperties", "initialfilename", "servercertificate"];

    private static readonly HashSet<string> _snowflakeFileKeywords = ["privatekeyfile", "privatekeypwd", "clientconfigfile"];

    /// <summary>
    /// A job's own connection string, without what would let the server it names reach the worker's files: keywords that
    /// name files on the worker (certificates, key and password files, sockets, pipes) are refused, and MySQL's
    /// <c>LOAD DATA LOCAL INFILE</c> is always turned off, so a server cannot ask the worker for a file.
    /// </summary>
    /// <exception cref="PermanentJobException">The connection string uses a keyword that is not allowed.</exception>
    public static string GuardJobConnectionString(SqlProviderType provider, string connectionString)
    {
        DbConnectionStringBuilder builder;

        try
        {
            builder = new DbConnectionStringBuilder { ConnectionString = connectionString };
        }
        catch (ArgumentException)
        {
            throw new PermanentJobException("The connection string could not be read.");
        }

        var refused = provider switch
        {
            SqlProviderType.MySql => _mySqlFileKeywords,
            SqlProviderType.PostgreSql => _postgresFileKeywords,
            SqlProviderType.SqlServer or SqlProviderType.AzureSynapse or SqlProviderType.MicrosoftFabric => _sqlServerFileKeywords,
            SqlProviderType.Snowflake => _snowflakeFileKeywords,
            _ => [],
        };

        foreach (string key in builder.Keys)
        {
            var normalized = string.Concat(key.Where(char.IsLetterOrDigit)).ToLowerInvariant();

            if (refused.Contains(normalized))
                throw new PermanentJobException($"'{key}' may not be set in a job's connection string: it makes the driver use files of the worker. Configure the connection on the worker instead.");

            // A MySQL or PostgreSQL host that is a path is a Unix socket on the worker.
            if (provider is SqlProviderType.MySql or SqlProviderType.PostgreSql && normalized is "host" or "server" or "datasource" or "address" or "addr" or "networkaddress"
                && builder[key]?.ToString()?.TrimStart().StartsWith('/') == true)
                throw new PermanentJobException("A job's connection string may not connect through a socket of the worker.");
        }

        // The keyword was refused above, so it is not there yet; the rest of the string stays as it was written.
        return provider == SqlProviderType.MySql ? connectionString.TrimEnd().TrimEnd(';') + ";AllowLoadLocalInfile=false" : connectionString;
    }
}
