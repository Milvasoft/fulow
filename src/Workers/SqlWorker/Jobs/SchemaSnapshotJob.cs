using Milvasoft.Fulow.Sdk.Worker.Abstractions;
using Milvasoft.Fulow.Sdk.Worker.Exceptions;
using SqlWorker.Options;
using SqlWorker.Schema;
using SqlWorker.Services;
using System.Data.Common;

namespace SqlWorker.Jobs;

/// <summary>
/// Takes a snapshot of a database's schema (tables, columns, keys, indexes, views, procedures, functions, triggers,
/// sequences), compares it with the snapshot of the previous run under the same key, and stores it for the next one. The
/// result says whether anything changed and what, so a workflow started after a deploy can report or stop on it.
/// </summary>
/// <remarks>
/// Only reads the database's catalog. The previous snapshot is kept in the project's key/value store (namespace
/// <c>schema-snapshots</c>), or in a file when it is large; see <see cref="SchemaSnapshotStore"/>.
/// </remarks>
public class SchemaSnapshotJob(ISqlConnectionFactory connectionFactory) : IAsyncJobWithResult<SchemaSnapshotJobData, string>
{
    private const int _breakingInError = 20;

    /// <inheritdoc/>
    public async Task<string> ExecuteAsync(IJobContext context)
    {
        var jobData = context.GetDataOrNew<SchemaSnapshotJobData>();
        var connectionConfig = connectionFactory.Resolve(jobData.ConnectionName, jobData.ConnectionString, jobData.Provider);

        if (connectionConfig.Provider is not (SqlProviderType.SqlServer or SqlProviderType.PostgreSql or SqlProviderType.MySql))
            throw new PermanentJobException($"Schema snapshots support SqlServer, PostgreSql and MySql, not {connectionConfig.Provider}.");

        var filter = SchemaFilter.Create(jobData.IncludeSchemas, jobData.ExcludeSchemas, jobData.IncludeTables, jobData.ExcludeTables);
        var timeout = jobData.TimeoutSeconds > 0 ? jobData.TimeoutSeconds : connectionConfig.DefaultTimeoutSeconds;
        var takenAt = DateTime.UtcNow;

        context.LogInformation($"Taking a schema snapshot of {LabelOf(jobData)} ({connectionConfig.Provider})");

        SchemaReadResult read;
        string server;

        await using (var connection = connectionFactory.CreateConnection(connectionConfig))
        {
            try
            {
                await connection.OpenAsync(context.CancellationToken);

                if (connectionConfig.ReadOnly)
                    await EnforceReadOnlySessionAsync(connection, connectionConfig.Provider, context.CancellationToken);

                read = await SchemaReader.ReadAsync(connectionConfig.Provider,
                                                    SchemaReader.QueryOn(connection, timeout),
                                                    new SchemaReadOptions { Filter = filter, IncludeStatistics = jobData.IncludeStatistics, IncludeDefinitions = jobData.IncludeDefinitions },
                                                    context.CancellationToken);
            }
            catch (DbException ex) when (IsPermanent(ex))
            {
                throw new PermanentJobException($"The schema could not be read: {ex.Message}", ex);
            }

            server = connection.DataSource;
        }

        var snapshot = read.Snapshot;
        var warnings = read.Warnings;

        foreach (var warning in warnings)
            context.LogWarning(warning);

        var fingerprint = SchemaNormalizer.Fingerprint(snapshot);
        var key = string.IsNullOrWhiteSpace(jobData.SnapshotKey)
            ? SchemaSnapshotStore.DefaultKey(jobData.ConnectionName, connectionConfig.Provider.ToString(), server, snapshot.Database, filter.Describe)
            : SchemaSnapshotStore.NormalizeKey(jobData.SnapshotKey);

        context.LogInformation($"Read {snapshot.Schemas.Sum(s => s.Tables.Count)} table(s) in {snapshot.Schemas.Count} schema(s); fingerprint {fingerprint}; key '{key}'");

        // What to compare with: the snapshot given in the job data, else the stored one.
        SchemaSnapshot previous = null;
        DateTime? previousTakenAt = null;
        string comparedWith = null;
        var given = SchemaSnapshotStore.ReadCompareTo(jobData.CompareTo);
        LoadedSchemaSnapshot stored = null;

        if (given.Snapshot != null)
        {
            (previous, previousTakenAt, comparedWith) = (given.Snapshot, given.TakenAt, "compareTo");
        }

        if (jobData.Save || given.Snapshot == null)
        {
            try
            {
                stored = await SchemaSnapshotStore.LoadAsync(context, key, warnings);
            }
            catch (PermanentJobException ex) when (!jobData.Save)
            {
                // Nothing is to be stored: the snapshot is still read and returned, only without a comparison.
                warnings.Add($"Not compared with a stored snapshot: {ex.Message.Replace(SchemaSnapshotStore.WithoutStore, string.Empty).TrimEnd()}");
            }

            if (previous == null && stored?.Snapshot != null)
                (previous, previousTakenAt, comparedWith) = (stored.Snapshot, stored.Stored.TakenAt, "stored");
        }

        var diff = SchemaDiff.Compare(previous, snapshot, jobData.MaxChanges);

        string storedAs = null;

        if (jobData.Save)
            storedAs = await SchemaSnapshotStore.SaveAsync(context, key, snapshot, fingerprint, takenAt, stored?.Version ?? 0, warnings);

        var result = new SchemaSnapshotResult
        {
            SnapshotKey = key,
            Provider = snapshot.Provider,
            Database = snapshot.Database,
            TakenAt = takenAt,
            Changed = diff.Changed,
            Breaking = diff.Summary.Breaking > 0,
            FirstSnapshot = previous == null,
            Fingerprint = fingerprint,
            PreviousFingerprint = previous == null ? null : SchemaNormalizer.Fingerprint(previous),
            PreviousTakenAt = previousTakenAt,
            ComparedWith = comparedWith,
            Saved = storedAs != null,
            StoredAs = storedAs,
            Summary = diff.Summary,
            Changes = diff.Changes,
            Truncated = diff.Truncated,
            NotCompared = diff.NotCompared.Count > 0 ? diff.NotCompared : null,
            Counts = SchemaSnapshotResult.CountObjects(snapshot),
            Statistics = SchemaSnapshotResult.Summarize(read.Statistics),
            Warnings = warnings.Count > 0 ? warnings : null,
            Snapshot = jobData.IncludeSnapshot ? snapshot : null,
        };

        context.LogInformation(previous == null
            ? "First snapshot of this key: nothing to compare with"
            : diff.Changed
                ? $"Schema changed: {diff.Summary.Added} added, {diff.Summary.Removed} removed, {diff.Summary.Changed} changed, {diff.Summary.Breaking} breaking"
                : "Schema unchanged");

        if (jobData.FailOnBreaking && diff.Summary.Breaking > 0)
        {
            var listed = diff.Changes.Where(c => c.Breaking == true).Take(_breakingInError).Select(c => $"{c.Kind} {c.Object} {c.Change}");
            var more = diff.Summary.Breaking > _breakingInError ? $" and {diff.Summary.Breaking - _breakingInError} more" : string.Empty;

            throw new PermanentJobException($"{diff.Summary.Breaking} breaking schema change(s) in {snapshot.Database}: {string.Join("; ", listed)}{more}.");
        }

        return result.ToJson();
    }

    private static string LabelOf(SchemaSnapshotJobData jobData) => string.IsNullOrWhiteSpace(jobData.ConnectionName) ? "the connection string" : $"connection '{jobData.ConnectionName}'";

    /// <summary>
    /// Makes the database itself refuse writes where it can, like SqlExecutionJob does for a read-only connection.
    /// </summary>
    private static async Task EnforceReadOnlySessionAsync(DbConnection connection, SqlProviderType provider, CancellationToken cancellationToken)
    {
        var sql = provider switch
        {
            SqlProviderType.PostgreSql => "SET SESSION CHARACTERISTICS AS TRANSACTION READ ONLY",
            SqlProviderType.MySql => "SET SESSION TRANSACTION READ ONLY",
            _ => null
        };

        if (sql == null)
            return;

        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// A failed login, a missing database or a refused permission does not get better with a retry; a timeout may.
    /// </summary>
    private static bool IsPermanent(DbException ex)
    {
        if (ex.IsTransient || ex.InnerException is TimeoutException)
            return false;

        var message = ex.Message.ToLowerInvariant();

        return message.Contains("login failed") || message.Contains("password authentication failed") || message.Contains("access denied")
               || message.Contains("permission") || message.Contains("does not exist") || message.Contains("cannot open database")
               || message.Contains("unknown database");
    }
}
