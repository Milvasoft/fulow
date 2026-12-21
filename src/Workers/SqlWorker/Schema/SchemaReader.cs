using SqlWorker.Options;
using System.Data.Common;
using System.Globalization;
using System.Text;

namespace SqlWorker.Schema;

/// <summary>
/// One row of a catalog query, by column name (any case). Database nulls are null.
/// </summary>
public sealed class SchemaRow(IReadOnlyDictionary<string, object> values)
{
    /// <summary>A value as text, or null.</summary>
    public string Str(string name)
        => values.TryGetValue(name, out var v) ? v switch
        {
            null or DBNull => null,
            string s => s,
            byte[] bytes => Encoding.UTF8.GetString(bytes),
            _ => Convert.ToString(v, CultureInfo.InvariantCulture),
        } : null;

    /// <summary>A value as a number, or null.</summary>
    public long? Long(string name)
        => values.TryGetValue(name, out var v) && v is not null and not DBNull ? Convert.ToInt64(v, CultureInfo.InvariantCulture) : null;

    /// <summary>A value as a number, 0 when null.</summary>
    public int Int(string name) => (int)(Long(name) ?? 0);

    /// <summary>A value as a boolean: true, or a number other than 0.</summary>
    public bool Bool(string name)
        => values.TryGetValue(name, out var v) && v switch
        {
            null or DBNull => false,
            bool b => b,
            string s => s is "1" or "YES" or "true" or "True" or "t",
            _ => Convert.ToInt64(v, CultureInfo.InvariantCulture) != 0,
        };
}

/// <summary>
/// Runs a catalog query and returns its rows.
/// </summary>
public delegate Task<List<SchemaRow>> SchemaQuery(string sql, CancellationToken cancellationToken);

/// <summary>
/// What a snapshot captures.
/// </summary>
public sealed class SchemaReadOptions
{
    /// <summary>Schemas and tables to keep.</summary>
    public SchemaFilter Filter { get; set; } = SchemaFilter.All;

    /// <summary>Read approximate row counts and sizes.</summary>
    public bool IncludeStatistics { get; set; }

    /// <summary>Keep the definition texts of views, procedures, functions and triggers in the snapshot, not only their hashes.</summary>
    public bool IncludeDefinitions { get; set; }
}

/// <summary>
/// Reads the schema of a SQL Server (and Azure SQL, Synapse, Fabric), PostgreSQL or MySQL database from its catalog. Only
/// reads; every statement is fixed text with no input in it. Tables and columns must be readable; any other part that the
/// database does not have or does not let the user read (a catalog view missing on Synapse, CHECK_CONSTRAINTS before MySQL
/// 8.0.16) is left out with a warning instead of failing the snapshot.
/// </summary>
public static class SchemaReader
{
    private const char _separator = '\u001f';

    /// <summary>
    /// Runs catalog queries on an open connection, each with <paramref name="timeoutSeconds"/> (0: the driver's default).
    /// </summary>
    public static SchemaQuery QueryOn(DbConnection connection, int timeoutSeconds) => async (sql, cancellationToken) =>
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;

        if (timeoutSeconds > 0)
            command.CommandTimeout = timeoutSeconds;

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        var rows = new List<SchemaRow>();

        while (await reader.ReadAsync(cancellationToken))
        {
            var values = new Dictionary<string, object>(reader.FieldCount, StringComparer.OrdinalIgnoreCase);

            for (var i = 0; i < reader.FieldCount; i++)
                values[reader.GetName(i)] = await reader.IsDBNullAsync(i, cancellationToken) ? null : reader.GetValue(i);

            rows.Add(new SchemaRow(values));
        }

        return rows;
    };

    /// <summary>
    /// Reads the snapshot. <paramref name="query"/> runs each catalog query on the open connection.
    /// </summary>
    /// <exception cref="NotSupportedException">The provider has no reader.</exception>
    public static async Task<SchemaReadResult> ReadAsync(SqlProviderType provider, SchemaQuery query, SchemaReadOptions options, CancellationToken cancellationToken)
    {
        options ??= new SchemaReadOptions();

        var builder = new Builder(options);
        var catalog = provider switch
        {
            SqlProviderType.SqlServer => (ICatalog)new SqlServerCatalog(),
            SqlProviderType.PostgreSql => new PostgreSqlCatalog(),
            SqlProviderType.MySql => new MySqlCatalog(options.Filter.HasSchemaIncludes),
            _ => throw new NotSupportedException($"Schema snapshots support SqlServer, PostgreSql and MySql, not {provider}."),
        };

        var databaseRows = await query(catalog.DatabaseSql, cancellationToken);
        builder.Snapshot.Provider = provider.ToString();
        builder.Snapshot.Database = databaseRows.FirstOrDefault()?.Str("database_name");

        await catalog.ReadAsync(new Reader(query, builder, cancellationToken));

        options.Filter.Apply(builder.Snapshot, builder.Statistics);

        return new SchemaReadResult
        {
            Snapshot = SchemaNormalizer.Normalize(builder.Snapshot),
            Statistics = options.IncludeStatistics ? [.. builder.Statistics.OrderBy(s => s.Schema, StringComparer.Ordinal).ThenBy(s => s.Table, StringComparer.Ordinal)] : null,
            Warnings = builder.Warnings,
        };
    }

    /// <summary>
    /// A SQL Server type with its length, precision or scale: nvarchar(50), varchar(max), decimal(18,2), datetime2(7).
    /// </summary>
    public static string SqlServerType(string name, long maxLength, long precision, long scale)
    {
        var type = name?.ToLowerInvariant();

        return type switch
        {
            "varchar" or "char" or "varbinary" or "binary" => $"{name}({(maxLength < 0 ? "max" : maxLength.ToString(CultureInfo.InvariantCulture))})",
            "nvarchar" or "nchar" => $"{name}({(maxLength < 0 ? "max" : (maxLength / 2).ToString(CultureInfo.InvariantCulture))})",
            "decimal" or "numeric" => $"{name}({precision},{scale})",
            "datetime2" or "time" or "datetimeoffset" => $"{name}({scale})",
            "float" => $"{name}({precision})",
            _ => name,
        };
    }

    /// <summary>
    /// Timing and events of a PostgreSQL trigger from its tgtype bits.
    /// </summary>
    public static (string Timing, List<string> Events) PostgreSqlTriggerType(int type)
    {
        var timing = (type & 64) != 0 ? "INSTEAD OF" : (type & 2) != 0 ? "BEFORE" : "AFTER";
        var events = new List<string>();

        if ((type & 4) != 0) events.Add("INSERT");
        if ((type & 8) != 0) events.Add("DELETE");
        if ((type & 16) != 0) events.Add("UPDATE");
        if ((type & 32) != 0) events.Add("TRUNCATE");

        return ($"{timing} EACH {((type & 1) != 0 ? "ROW" : "STATEMENT")}", events);
    }

    /// <summary>
    /// A referential action of PostgreSQL by its letter.
    /// </summary>
    public static string PostgreSqlAction(string code) => code switch
    {
        "a" => "NO ACTION",
        "r" => "RESTRICT",
        "c" => "CASCADE",
        "n" => "SET NULL",
        "d" => "SET DEFAULT",
        _ => code,
    };

    private static List<string> Split(string text) => string.IsNullOrEmpty(text) ? [] : [.. text.Split(_separator)];

    #region Building

    private sealed class Builder(SchemaReadOptions options)
    {
        private readonly Dictionary<string, SchemaNamespace> _schemas = new(StringComparer.Ordinal);
        private readonly Dictionary<(string, string), TableSchema> _tables = [];

        public SchemaSnapshot Snapshot { get; } = new();

        public List<TableStatistics> Statistics { get; } = [];

        public List<string> Warnings { get; } = [];

        public SchemaReadOptions Options { get; } = options;

        public SchemaNamespace Schema(string name)
        {
            if (!_schemas.TryGetValue(name, out var schema))
            {
                schema = new SchemaNamespace { Name = name };
                _schemas[name] = schema;
                Snapshot.Schemas.Add(schema);
            }

            return schema;
        }

        public TableSchema AddTable(string schema, string name)
        {
            if (!_tables.TryGetValue((schema, name), out var table))
            {
                table = new TableSchema { Name = name };
                _tables[(schema, name)] = table;
                Schema(schema).Tables.Add(table);
            }

            return table;
        }

        /// <summary>A table read before, or null for one that was not (a view, a partition, a system table).</summary>
        public TableSchema Table(string schema, string name) => _tables.GetValueOrDefault((schema ?? string.Empty, name ?? string.Empty));

        public string Definition(string text) => Options.IncludeDefinitions ? text : null;
    }

    private sealed class Reader(SchemaQuery query, Builder builder, CancellationToken cancellationToken)
    {
        public Builder Builder { get; } = builder;

        /// <summary>A part that must be read: its failure fails the snapshot.</summary>
        public async Task RequiredAsync(string sql, Action<SchemaRow> map)
        {
            foreach (var row in await query(sql, cancellationToken))
                map(row);
        }

        /// <summary>
        /// A part that may be missing: tries each statement in turn and keeps the first that runs, and returns its index, or
        /// -1 when none runs. Then the part is left out with a warning, and <paramref name="unread"/> (kinds of objects, or
        /// kind.property) goes into the snapshot so that the comparison skips them instead of reporting them as removed.
        /// Timeouts and lost connections are not a missing part: they fail the job, which can be retried.
        /// </summary>
        public async Task<int> OptionalAsync(string part, Action<SchemaRow> map, string[] unread, params string[] statements)
        {
            DbException last = null;

            for (var i = 0; i < statements.Length; i++)
            {
                List<SchemaRow> rows;

                try
                {
                    rows = await query(statements[i], cancellationToken);
                }
                catch (DbException ex) when (!IsTransient(ex))
                {
                    last = ex;
                    continue;
                }

                foreach (var row in rows)
                    map(row);

                return i;
            }

            Builder.Warnings.Add($"{part} were not read: {last?.Message}");
            Unread(unread);

            return -1;
        }

        /// <summary>Marks kinds or properties as not read.</summary>
        public void Unread(params string[] markers) => Builder.Snapshot.Unread.AddRange(markers);

        private static bool IsTransient(DbException ex)
            => ex.IsTransient || ex.InnerException is TimeoutException or IOException || ex.Message.Contains("timeout", StringComparison.OrdinalIgnoreCase);
    }

    private interface ICatalog
    {
        string DatabaseSql { get; }

        Task ReadAsync(Reader reader);
    }

    #endregion

    #region SQL Server

    private sealed class SqlServerCatalog : ICatalog
    {
        public string DatabaseSql => "SELECT DB_NAME() AS database_name";

        private const string _columns = """
            SELECT s.name AS schema_name, t.name AS table_name, c.name AS column_name, c.column_id AS position,
                   ty.name AS type_name, c.max_length, c.precision, c.scale, c.is_nullable, c.collation_name,
                   dc.definition AS default_definition, c.is_identity,
                   CAST(ic.seed_value AS nvarchar(100)) AS identity_seed, CAST(ic.increment_value AS nvarchar(100)) AS identity_increment,
                   cc.definition AS generated_definition
            FROM sys.tables t
            JOIN sys.schemas s ON s.schema_id = t.schema_id
            JOIN sys.columns c ON c.object_id = t.object_id
            JOIN sys.types ty ON ty.user_type_id = c.user_type_id
            LEFT JOIN sys.default_constraints dc ON dc.object_id = c.default_object_id
            LEFT JOIN sys.identity_columns ic ON ic.object_id = c.object_id AND ic.column_id = c.column_id
            LEFT JOIN sys.computed_columns cc ON cc.object_id = c.object_id AND cc.column_id = c.column_id
            WHERE t.is_ms_shipped = 0
            """;

        // Where the joins above are not there (some Synapse and Fabric endpoints): the columns without default and identity.
        private const string _columnsBasic = """
            SELECT s.name AS schema_name, t.name AS table_name, c.name AS column_name, c.column_id AS position,
                   ty.name AS type_name, c.max_length, c.precision, c.scale, c.is_nullable, c.collation_name, c.is_identity
            FROM sys.tables t
            JOIN sys.schemas s ON s.schema_id = t.schema_id
            JOIN sys.columns c ON c.object_id = t.object_id
            JOIN sys.types ty ON ty.user_type_id = c.user_type_id
            WHERE t.is_ms_shipped = 0
            """;

        private const string _indexes = """
            SELECT s.name AS schema_name, t.name AS table_name, i.name AS index_name, i.type_desc AS index_type, i.is_unique,
                   i.is_primary_key, i.is_unique_constraint, i.filter_definition, i.is_disabled,
                   c.name AS column_name, ic.key_ordinal, ic.is_included_column, ic.is_descending_key, ic.index_column_id
            FROM sys.indexes i
            JOIN sys.tables t ON t.object_id = i.object_id
            JOIN sys.schemas s ON s.schema_id = t.schema_id
            JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
            JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
            WHERE t.is_ms_shipped = 0 AND i.type > 0 AND i.is_hypothetical = 0
            """;

        private const string _indexesBasic = """
            SELECT s.name AS schema_name, t.name AS table_name, i.name AS index_name, i.type_desc AS index_type, i.is_unique,
                   i.is_primary_key, i.is_unique_constraint, c.name AS column_name, ic.key_ordinal, ic.is_included_column,
                   ic.is_descending_key, ic.index_column_id
            FROM sys.indexes i
            JOIN sys.tables t ON t.object_id = i.object_id
            JOIN sys.schemas s ON s.schema_id = t.schema_id
            JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
            JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
            WHERE t.is_ms_shipped = 0 AND i.type > 0
            """;

        private const string _foreignKeys = """
            SELECT s.name AS schema_name, t.name AS table_name, fk.name AS constraint_name, rs.name AS ref_schema, rt.name AS ref_table,
                   pc.name AS column_name, rc.name AS ref_column, fkc.constraint_column_id AS ordinal,
                   fk.delete_referential_action_desc AS on_delete, fk.update_referential_action_desc AS on_update, fk.is_disabled
            FROM sys.foreign_keys fk
            JOIN sys.tables t ON t.object_id = fk.parent_object_id
            JOIN sys.schemas s ON s.schema_id = t.schema_id
            JOIN sys.objects rt ON rt.object_id = fk.referenced_object_id
            JOIN sys.schemas rs ON rs.schema_id = rt.schema_id
            JOIN sys.foreign_key_columns fkc ON fkc.constraint_object_id = fk.object_id
            JOIN sys.columns pc ON pc.object_id = fkc.parent_object_id AND pc.column_id = fkc.parent_column_id
            JOIN sys.columns rc ON rc.object_id = fkc.referenced_object_id AND rc.column_id = fkc.referenced_column_id
            WHERE t.is_ms_shipped = 0
            """;

        private const string _checks = """
            SELECT s.name AS schema_name, t.name AS table_name, cc.name AS constraint_name, cc.definition, cc.is_disabled
            FROM sys.check_constraints cc
            JOIN sys.tables t ON t.object_id = cc.parent_object_id
            JOIN sys.schemas s ON s.schema_id = t.schema_id
            WHERE t.is_ms_shipped = 0
            """;

        private const string _views = """
            SELECT s.name AS schema_name, v.name AS view_name, m.definition
            FROM sys.views v
            JOIN sys.schemas s ON s.schema_id = v.schema_id
            LEFT JOIN sys.sql_modules m ON m.object_id = v.object_id
            WHERE v.is_ms_shipped = 0
            """;

        private const string _routines = """
            SELECT s.name AS schema_name, o.name AS routine_name, RTRIM(o.type) AS routine_type, m.definition
            FROM sys.objects o
            JOIN sys.schemas s ON s.schema_id = o.schema_id
            LEFT JOIN sys.sql_modules m ON m.object_id = o.object_id
            WHERE o.is_ms_shipped = 0 AND o.type IN ('P', 'PC', 'X', 'FN', 'IF', 'TF', 'FS', 'FT')
            """;

        private const string _parameters = """
            SELECT s.name AS schema_name, o.name AS routine_name, p.parameter_id, p.name AS parameter_name, ty.name AS type_name,
                   p.max_length, p.precision, p.scale, p.is_output, p.is_readonly
            FROM sys.parameters p
            JOIN sys.objects o ON o.object_id = p.object_id
            JOIN sys.schemas s ON s.schema_id = o.schema_id
            JOIN sys.types ty ON ty.user_type_id = p.user_type_id
            WHERE o.is_ms_shipped = 0 AND o.type IN ('P', 'PC', 'X', 'FN', 'IF', 'TF', 'FS', 'FT')
            """;

        private const string _triggers = """
            SELECT s.name AS schema_name, t.name AS table_name, tr.name AS trigger_name, tr.is_disabled, tr.is_instead_of_trigger,
                   m.definition, te.type_desc AS event_name
            FROM sys.triggers tr
            JOIN sys.tables t ON t.object_id = tr.parent_id
            JOIN sys.schemas s ON s.schema_id = t.schema_id
            LEFT JOIN sys.sql_modules m ON m.object_id = tr.object_id
            LEFT JOIN sys.trigger_events te ON te.object_id = tr.object_id
            WHERE tr.parent_class = 1 AND t.is_ms_shipped = 0
            """;

        private const string _sequences = """
            SELECT s.name AS schema_name, sq.name AS sequence_name, ty.name AS type_name,
                   CAST(sq.start_value AS nvarchar(100)) AS start_value, CAST(sq.increment AS nvarchar(100)) AS increment_value,
                   CAST(sq.minimum_value AS nvarchar(100)) AS min_value, CAST(sq.maximum_value AS nvarchar(100)) AS max_value, sq.is_cycling
            FROM sys.sequences sq
            JOIN sys.schemas s ON s.schema_id = sq.schema_id
            JOIN sys.types ty ON ty.user_type_id = sq.user_type_id
            """;

        private const string _statistics = """
            SELECT s.name AS schema_name, t.name AS table_name,
                   SUM(CASE WHEN ps.index_id IN (0, 1) THEN ps.row_count ELSE 0 END) AS row_count,
                   SUM(ps.reserved_page_count) * CAST(8192 AS bigint) AS size_bytes
            FROM sys.dm_db_partition_stats ps
            JOIN sys.tables t ON t.object_id = ps.object_id
            JOIN sys.schemas s ON s.schema_id = t.schema_id
            WHERE t.is_ms_shipped = 0
            GROUP BY s.name, t.name
            """;

        // Without VIEW DATABASE STATE: row counts from sys.partitions, no sizes.
        private const string _statisticsBasic = """
            SELECT s.name AS schema_name, t.name AS table_name, SUM(p.rows) AS row_count, CAST(NULL AS bigint) AS size_bytes
            FROM sys.partitions p
            JOIN sys.tables t ON t.object_id = p.object_id
            JOIN sys.schemas s ON s.schema_id = t.schema_id
            WHERE t.is_ms_shipped = 0 AND p.index_id IN (0, 1)
            GROUP BY s.name, t.name
            """;

        public async Task ReadAsync(Reader r)
        {
            var b = r.Builder;

            if (await r.OptionalAsync("Column defaults and identities", MapColumn, [], _columns) < 0)
            {
                r.Unread("column.default", "column.identity", "column.generated");
                await r.RequiredAsync(_columnsBasic, MapColumn);
            }

            void MapColumn(SchemaRow row)
            {
                b.AddTable(row.Str("schema_name"), row.Str("table_name")).Columns.Add(new ColumnSchema
                {
                    Name = row.Str("column_name"),
                    Position = row.Int("position"),
                    Type = SqlServerType(row.Str("type_name"), row.Long("max_length") ?? 0, row.Long("precision") ?? 0, row.Long("scale") ?? 0),
                    Nullable = row.Bool("is_nullable"),
                    Default = row.Str("default_definition"),
                    Identity = row.Bool("is_identity") ? $"identity({row.Str("identity_seed") ?? "1"},{row.Str("identity_increment") ?? "1"})" : null,
                    Generated = row.Str("generated_definition"),
                    Collation = row.Str("collation_name"),
                });
            }

            var indexRows = new List<SchemaRow>();
            if (await r.OptionalAsync("Indexes and keys", indexRows.Add, ["index", "primaryKey", "uniqueConstraint"], _indexes, _indexesBasic) == 1)
                r.Unread("index.filter", "index.disabled");

            foreach (var group in indexRows.GroupBy(x => (Schema: x.Str("schema_name"), Table: x.Str("table_name"), Name: x.Str("index_name"))))
            {
                var table = b.Table(group.Key.Schema, group.Key.Table);

                if (table == null)
                    continue;

                var first = group.First();
                var keys = group.Where(x => !x.Bool("is_included_column")).OrderBy(x => x.Int("key_ordinal")).ThenBy(x => x.Int("index_column_id"))
                                .Select(x => x.Str("column_name") + (x.Bool("is_descending_key") ? " DESC" : string.Empty)).ToList();

                if (first.Bool("is_primary_key"))
                    table.PrimaryKey = new KeySchema { Name = group.Key.Name, Columns = keys };
                else if (first.Bool("is_unique_constraint"))
                    table.UniqueConstraints.Add(new KeySchema { Name = group.Key.Name, Columns = keys });
                else
                    table.Indexes.Add(new IndexSchema
                    {
                        Name = group.Key.Name,
                        Columns = keys,
                        Include = [.. group.Where(x => x.Bool("is_included_column")).OrderBy(x => x.Int("index_column_id")).Select(x => x.Str("column_name"))],
                        Unique = first.Bool("is_unique"),
                        Filter = first.Str("filter_definition"),
                        Type = first.Str("index_type"),
                        Disabled = first.Bool("is_disabled") ? true : null,
                    });
            }

            var fkRows = new List<SchemaRow>();
            await r.OptionalAsync("Foreign keys", fkRows.Add, ["foreignKey"], _foreignKeys);

            foreach (var group in fkRows.GroupBy(x => (Schema: x.Str("schema_name"), Table: x.Str("table_name"), Name: x.Str("constraint_name"))))
            {
                var first = group.First();
                var ordered = group.OrderBy(x => x.Int("ordinal")).ToList();

                b.Table(group.Key.Schema, group.Key.Table)?.ForeignKeys.Add(new ForeignKeySchema
                {
                    Name = group.Key.Name,
                    Columns = [.. ordered.Select(x => x.Str("column_name"))],
                    ReferencedTable = $"{first.Str("ref_schema")}.{first.Str("ref_table")}",
                    ReferencedColumns = [.. ordered.Select(x => x.Str("ref_column"))],
                    OnDelete = first.Str("on_delete")?.Replace('_', ' '),
                    OnUpdate = first.Str("on_update")?.Replace('_', ' '),
                    Disabled = first.Bool("is_disabled") ? true : null,
                });
            }

            await r.OptionalAsync("Check constraints", row => b.Table(row.Str("schema_name"), row.Str("table_name"))?.CheckConstraints.Add(new CheckSchema
            {
                Name = row.Str("constraint_name"),
                Definition = row.Str("definition"),
                Disabled = row.Bool("is_disabled") ? true : null,
            }), ["checkConstraint"], _checks);

            await r.OptionalAsync("Views", row => b.Schema(row.Str("schema_name")).Views.Add(new ViewSchema
            {
                Name = row.Str("view_name"),
                DefinitionHash = SchemaNormalizer.HashDefinition(row.Str("definition")),
                Definition = b.Definition(row.Str("definition")),
            }), ["view"], _views);

            var parameterRows = new List<SchemaRow>();
            await r.OptionalAsync("Procedure and function parameters", parameterRows.Add, ["procedure.signature", "procedure.returns", "function.signature", "function.returns"], _parameters);
            var parameters = parameterRows.ToLookup(x => (x.Str("schema_name"), x.Str("routine_name")));

            await r.OptionalAsync("Procedures and functions", row =>
            {
                var type = row.Str("routine_type");
                var own = parameters[(row.Str("schema_name"), row.Str("routine_name"))].ToList();
                var returnRow = own.FirstOrDefault(x => x.Int("parameter_id") == 0);

                b.Schema(row.Str("schema_name")).Routines.Add(new RoutineSchema
                {
                    Name = row.Str("routine_name"),
                    Kind = type is "P" or "PC" or "X" ? "procedure" : "function",
                    Signature = "(" + string.Join(", ", own.Where(x => x.Int("parameter_id") > 0).OrderBy(x => x.Int("parameter_id")).Select(x =>
                        $"{x.Str("parameter_name")} {SqlServerType(x.Str("type_name"), x.Long("max_length") ?? 0, x.Long("precision") ?? 0, x.Long("scale") ?? 0)}"
                        + (x.Bool("is_output") ? " OUTPUT" : string.Empty) + (x.Bool("is_readonly") ? " READONLY" : string.Empty))) + ")",
                    Returns = type is "IF" or "TF" or "FT" ? "table" : returnRow == null ? null : SqlServerType(returnRow.Str("type_name"), returnRow.Long("max_length") ?? 0, returnRow.Long("precision") ?? 0, returnRow.Long("scale") ?? 0),
                    DefinitionHash = SchemaNormalizer.HashDefinition(row.Str("definition")),
                    Definition = b.Definition(row.Str("definition")),
                });
            }, ["procedure", "function"], _routines);

            var triggerRows = new List<SchemaRow>();
            await r.OptionalAsync("Triggers", triggerRows.Add, ["trigger"], _triggers);

            foreach (var group in triggerRows.GroupBy(x => (Schema: x.Str("schema_name"), Table: x.Str("table_name"), Name: x.Str("trigger_name"))))
            {
                var first = group.First();

                b.Table(group.Key.Schema, group.Key.Table)?.Triggers.Add(new TriggerSchema
                {
                    Name = group.Key.Name,
                    Timing = first.Bool("is_instead_of_trigger") ? "INSTEAD OF" : "AFTER",
                    Events = [.. group.Select(x => x.Str("event_name")).Where(e => e != null)],
                    Enabled = !first.Bool("is_disabled"),
                    DefinitionHash = SchemaNormalizer.HashDefinition(first.Str("definition")),
                    Definition = b.Definition(first.Str("definition")),
                });
            }

            await r.OptionalAsync("Sequences", row => b.Schema(row.Str("schema_name")).Sequences.Add(new SequenceSchema
            {
                Name = row.Str("sequence_name"),
                Type = row.Str("type_name"),
                Start = row.Str("start_value"),
                Increment = row.Str("increment_value"),
                Min = row.Str("min_value"),
                Max = row.Str("max_value"),
                Cycle = row.Bool("is_cycling"),
            }), ["sequence"], _sequences);

            if (b.Options.IncludeStatistics)
                await r.OptionalAsync("Table statistics", row => b.Statistics.Add(new TableStatistics
                {
                    Schema = row.Str("schema_name"),
                    Table = row.Str("table_name"),
                    Rows = row.Long("row_count"),
                    SizeBytes = row.Long("size_bytes"),
                }), [], _statistics, _statisticsBasic);
        }
    }

    #endregion

    #region PostgreSQL

    private sealed class PostgreSqlCatalog : ICatalog
    {
        public string DatabaseSql => "SELECT current_database() AS database_name";

        private const string _userSchema = "n.nspname NOT IN ('pg_catalog', 'information_schema') AND n.nspname NOT LIKE 'pg\\_toast%' AND n.nspname NOT LIKE 'pg\\_temp\\_%'";

        // Objects an extension created belong to the extension, not to the schema being watched.
        private const string _notFromExtension = "NOT EXISTS (SELECT 1 FROM pg_depend d WHERE d.classid = 'pg_class'::regclass AND d.objid = c.oid AND d.deptype = 'e')";

        // Partitions come and go with the data (a new one each month); the partitioned table stands for them.
        private const string _tables = "c.relkind IN ('r', 'p') AND NOT c.relispartition";

        private static readonly string _columns = $"""
            SELECT n.nspname AS schema_name, c.relname AS table_name, a.attname AS column_name, a.attnum AS position,
                   format_type(a.atttypid, a.atttypmod) AS type_name, NOT a.attnotnull AS is_nullable,
                   CASE WHEN a.attgenerated = '' THEN pg_get_expr(d.adbin, d.adrelid) END AS default_definition,
                   CASE a.attidentity WHEN 'a' THEN 'always' WHEN 'd' THEN 'by default' END AS identity_kind,
                   CASE WHEN a.attgenerated <> '' THEN pg_get_expr(d.adbin, d.adrelid) END AS generated_definition,
                   CASE WHEN a.attcollation <> 0 AND a.attcollation <> t.typcollation THEN co.collname END AS collation_name
            FROM pg_attribute a
            JOIN pg_class c ON c.oid = a.attrelid
            JOIN pg_namespace n ON n.oid = c.relnamespace
            JOIN pg_type t ON t.oid = a.atttypid
            LEFT JOIN pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
            LEFT JOIN pg_collation co ON co.oid = a.attcollation
            WHERE {_tables} AND a.attnum > 0 AND NOT a.attisdropped AND {_userSchema} AND {_notFromExtension}
            """;

        private static readonly string _constraints = $"""
            SELECT n.nspname AS schema_name, c.relname AS table_name, con.conname AS constraint_name, con.contype::text AS constraint_type,
                   pg_get_constraintdef(con.oid, true) AS definition,
                   array_to_string(ARRAY(SELECT a.attname FROM unnest(con.conkey) WITH ORDINALITY AS k(attnum, ord)
                                         JOIN pg_attribute a ON a.attrelid = con.conrelid AND a.attnum = k.attnum ORDER BY k.ord), chr(31)) AS column_names,
                   rn.nspname AS ref_schema, rc.relname AS ref_table,
                   array_to_string(ARRAY(SELECT a.attname FROM unnest(con.confkey) WITH ORDINALITY AS k(attnum, ord)
                                         JOIN pg_attribute a ON a.attrelid = con.confrelid AND a.attnum = k.attnum ORDER BY k.ord), chr(31)) AS ref_column_names,
                   con.confdeltype::text AS on_delete, con.confupdtype::text AS on_update
            FROM pg_constraint con
            JOIN pg_class c ON c.oid = con.conrelid
            JOIN pg_namespace n ON n.oid = c.relnamespace
            LEFT JOIN pg_class rc ON rc.oid = con.confrelid
            LEFT JOIN pg_namespace rn ON rn.oid = rc.relnamespace
            WHERE con.contype IN ('p', 'u', 'f', 'c') AND {_tables} AND {_userSchema}
            """;

        private static readonly string _indexes = $"""
            SELECT n.nspname AS schema_name, c.relname AS table_name, ic.relname AS index_name, am.amname AS index_type,
                   i.indisunique AS is_unique, pg_get_expr(i.indpred, i.indrelid) AS filter_definition, NOT i.indisvalid AS is_invalid,
                   array_to_string(ARRAY(SELECT pg_get_indexdef(i.indexrelid, k, true) || CASE WHEN (i.indoption[k - 1] & 1) = 1 THEN ' DESC' ELSE '' END
                                         FROM generate_series(1, i.indnkeyatts) AS k ORDER BY k), chr(31)) AS column_names,
                   array_to_string(ARRAY(SELECT pg_get_indexdef(i.indexrelid, k, true)
                                         FROM generate_series(i.indnkeyatts + 1, i.indnatts) AS k ORDER BY k), chr(31)) AS include_names
            FROM pg_index i
            JOIN pg_class ic ON ic.oid = i.indexrelid
            JOIN pg_class c ON c.oid = i.indrelid
            JOIN pg_namespace n ON n.oid = c.relnamespace
            JOIN pg_am am ON am.oid = ic.relam
            WHERE {_tables} AND {_userSchema}
              AND NOT EXISTS (SELECT 1 FROM pg_constraint con WHERE con.conindid = i.indexrelid AND con.contype IN ('p', 'u', 'x'))
            """;

        private static readonly string _views = $"""
            SELECT n.nspname AS schema_name, c.relname AS view_name, c.relkind = 'm' AS is_materialized, pg_get_viewdef(c.oid, true) AS definition
            FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE c.relkind IN ('v', 'm') AND {_userSchema} AND {_notFromExtension}
            """;

        private static readonly string _routines = $"""
            SELECT n.nspname AS schema_name, p.proname AS routine_name, p.prokind::text AS routine_kind,
                   oidvectortypes(p.proargtypes) AS identity_arguments, pg_get_function_arguments(p.oid) AS arguments,
                   pg_get_function_result(p.oid) AS result_type, pg_get_functiondef(p.oid) AS definition
            FROM pg_proc p
            JOIN pg_namespace n ON n.oid = p.pronamespace
            WHERE p.prokind IN ('f', 'p') AND {_userSchema}
              AND NOT EXISTS (SELECT 1 FROM pg_depend d WHERE d.classid = 'pg_proc'::regclass AND d.objid = p.oid AND d.deptype = 'e')
            """;

        private static readonly string _triggers = $"""
            SELECT n.nspname AS schema_name, c.relname AS table_name, t.tgname AS trigger_name, t.tgtype::int AS trigger_type,
                   t.tgenabled::text AS enabled_state, pg_get_triggerdef(t.oid, true) AS definition
            FROM pg_trigger t
            JOIN pg_class c ON c.oid = t.tgrelid
            JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE NOT t.tgisinternal AND {_tables} AND {_userSchema}
            """;

        // Sequences of identity columns belong to the column and are not listed.
        private static readonly string _sequences = $"""
            SELECT s.schemaname AS schema_name, s.sequencename AS sequence_name, s.data_type::text AS type_name,
                   s.start_value::text AS start_value, s.increment_by::text AS increment_value, s.min_value::text AS min_value,
                   s.max_value::text AS max_value, s.cycle AS is_cycling
            FROM pg_sequences s
            JOIN pg_namespace n ON n.nspname = s.schemaname
            JOIN pg_class c ON c.relname = s.sequencename AND c.relnamespace = n.oid
            WHERE {_userSchema}
              AND NOT EXISTS (SELECT 1 FROM pg_depend d WHERE d.classid = 'pg_class'::regclass AND d.objid = c.oid AND d.deptype IN ('i', 'e'))
            """;

        private static readonly string _statistics = $"""
            SELECT n.nspname AS schema_name, c.relname AS table_name,
                   CASE WHEN c.reltuples < 0 THEN NULL ELSE c.reltuples::bigint END AS row_count, pg_total_relation_size(c.oid) AS size_bytes
            FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE {_tables} AND {_userSchema}
            """;

        public async Task ReadAsync(Reader r)
        {
            var b = r.Builder;

            await r.RequiredAsync(_columns, row => b.AddTable(row.Str("schema_name"), row.Str("table_name")).Columns.Add(new ColumnSchema
            {
                Name = row.Str("column_name"),
                Position = row.Int("position"),
                Type = row.Str("type_name"),
                Nullable = row.Bool("is_nullable"),
                Default = row.Str("default_definition"),
                Identity = row.Str("identity_kind"),
                Generated = row.Str("generated_definition"),
                Collation = row.Str("collation_name"),
            }));

            await r.OptionalAsync("Keys and constraints", row =>
            {
                var table = b.Table(row.Str("schema_name"), row.Str("table_name"));

                if (table == null)
                    return;

                var name = row.Str("constraint_name");
                var columns = Split(row.Str("column_names"));

                switch (row.Str("constraint_type"))
                {
                    case "p":
                        table.PrimaryKey = new KeySchema { Name = name, Columns = columns };
                        break;
                    case "u":
                        table.UniqueConstraints.Add(new KeySchema { Name = name, Columns = columns });
                        break;
                    case "c":
                        table.CheckConstraints.Add(new CheckSchema { Name = name, Definition = row.Str("definition") });
                        break;
                    case "f":
                        table.ForeignKeys.Add(new ForeignKeySchema
                        {
                            Name = name,
                            Columns = columns,
                            ReferencedTable = $"{row.Str("ref_schema")}.{row.Str("ref_table")}",
                            ReferencedColumns = Split(row.Str("ref_column_names")),
                            OnDelete = PostgreSqlAction(row.Str("on_delete")),
                            OnUpdate = PostgreSqlAction(row.Str("on_update")),
                        });
                        break;
                }
            }, ["primaryKey", "uniqueConstraint", "checkConstraint", "foreignKey"], _constraints);

            await r.OptionalAsync("Indexes", row => b.Table(row.Str("schema_name"), row.Str("table_name"))?.Indexes.Add(new IndexSchema
            {
                Name = row.Str("index_name"),
                Columns = Split(row.Str("column_names")),
                Include = Split(row.Str("include_names")),
                Unique = row.Bool("is_unique"),
                Filter = row.Str("filter_definition"),
                Type = row.Str("index_type"),
                Disabled = row.Bool("is_invalid") ? true : null,
            }), ["index"], _indexes);

            await r.OptionalAsync("Views", row => b.Schema(row.Str("schema_name")).Views.Add(new ViewSchema
            {
                Name = row.Str("view_name"),
                Materialized = row.Bool("is_materialized") ? true : null,
                DefinitionHash = SchemaNormalizer.HashDefinition(row.Str("definition")),
                Definition = b.Definition(row.Str("definition")),
            }), ["view"], _views);

            await r.OptionalAsync("Procedures and functions", row =>
            {
                var procedure = row.Str("routine_kind") == "p";

                b.Schema(row.Str("schema_name")).Routines.Add(new RoutineSchema
                {
                    Name = $"{row.Str("routine_name")}({row.Str("identity_arguments")})",
                    Kind = procedure ? "procedure" : "function",
                    Signature = $"({row.Str("arguments")})",
                    Returns = procedure ? null : row.Str("result_type"),
                    DefinitionHash = SchemaNormalizer.HashDefinition(row.Str("definition")),
                    Definition = b.Definition(row.Str("definition")),
                });
            }, ["procedure", "function"], _routines);

            await r.OptionalAsync("Triggers", row =>
            {
                var (timing, events) = PostgreSqlTriggerType(row.Int("trigger_type"));

                b.Table(row.Str("schema_name"), row.Str("table_name"))?.Triggers.Add(new TriggerSchema
                {
                    Name = row.Str("trigger_name"),
                    Timing = timing,
                    Events = events,
                    Enabled = row.Str("enabled_state") != "D",
                    DefinitionHash = SchemaNormalizer.HashDefinition(row.Str("definition")),
                    Definition = b.Definition(row.Str("definition")),
                });
            }, ["trigger"], _triggers);

            await r.OptionalAsync("Sequences", row => b.Schema(row.Str("schema_name")).Sequences.Add(new SequenceSchema
            {
                Name = row.Str("sequence_name"),
                Type = row.Str("type_name"),
                Start = row.Str("start_value"),
                Increment = row.Str("increment_value"),
                Min = row.Str("min_value"),
                Max = row.Str("max_value"),
                Cycle = row.Bool("is_cycling"),
            }), ["sequence"], _sequences);

            if (b.Options.IncludeStatistics)
                await r.OptionalAsync("Table statistics", row => b.Statistics.Add(new TableStatistics
                {
                    Schema = row.Str("schema_name"),
                    Table = row.Str("table_name"),
                    Rows = row.Long("row_count"),
                    SizeBytes = row.Long("size_bytes"),
                }), [], _statistics);
        }
    }

    #endregion

    #region MySQL

    /// <summary>
    /// MySQL and MariaDB. A schema is a database: without schema patterns only the connection's own database is read.
    /// </summary>
    private sealed class MySqlCatalog(bool allSchemas) : ICatalog
    {
        public string DatabaseSql => "SELECT DATABASE() AS database_name";

        private string Schema(string column)
            => $"{column} NOT IN ('mysql', 'information_schema', 'performance_schema', 'sys')" + (allSchemas ? string.Empty : $" AND (DATABASE() IS NULL OR {column} = DATABASE())");

        public async Task ReadAsync(Reader r)
        {
            var b = r.Builder;

            var columns = $"""
                SELECT c.TABLE_SCHEMA AS schema_name, c.TABLE_NAME AS table_name, c.COLUMN_NAME AS column_name, c.ORDINAL_POSITION AS position,
                       c.COLUMN_TYPE AS type_name, c.IS_NULLABLE AS is_nullable, c.COLUMN_DEFAULT AS default_definition, c.EXTRA AS extra,
                       c.GENERATION_EXPRESSION AS generated_definition, c.COLLATION_NAME AS collation_name
                FROM information_schema.COLUMNS c
                JOIN information_schema.TABLES t ON t.TABLE_SCHEMA = c.TABLE_SCHEMA AND t.TABLE_NAME = c.TABLE_NAME
                WHERE t.TABLE_TYPE = 'BASE TABLE' AND {Schema("c.TABLE_SCHEMA")}
                """;

            // Before MySQL 5.7 and MariaDB 10.2 there is no GENERATION_EXPRESSION.
            var columnsBasic = columns.Replace("c.GENERATION_EXPRESSION AS generated_definition", "NULL AS generated_definition");

            if (await r.OptionalAsync("Generated column expressions", MapColumn, [], columns) < 0)
            {
                r.Unread("column.generated");
                await r.RequiredAsync(columnsBasic, MapColumn);
            }

            void MapColumn(SchemaRow row)
            {
                var extra = row.Str("extra") ?? string.Empty;
                var onUpdate = extra.IndexOf("on update ", StringComparison.OrdinalIgnoreCase);
                var generated = row.Str("generated_definition");
                var @default = row.Str("default_definition");

                if (onUpdate >= 0)
                    @default = $"{@default} {extra[onUpdate..]}".Trim();

                b.AddTable(row.Str("schema_name"), row.Str("table_name")).Columns.Add(new ColumnSchema
                {
                    Name = row.Str("column_name"),
                    Position = row.Int("position"),
                    Type = row.Str("type_name"),
                    Nullable = row.Bool("is_nullable"),
                    Default = @default,
                    Identity = extra.Contains("auto_increment", StringComparison.OrdinalIgnoreCase) ? "auto_increment" : null,
                    Generated = string.IsNullOrEmpty(generated) ? null : $"{generated} {(extra.Contains("STORED", StringComparison.OrdinalIgnoreCase) ? "STORED" : "VIRTUAL")}",
                    Collation = row.Str("collation_name"),
                });
            }

            var constraintRows = new List<SchemaRow>();
            await r.OptionalAsync("Keys", constraintRows.Add, ["primaryKey", "uniqueConstraint", "foreignKey", "index"], $"""
                SELECT tc.TABLE_SCHEMA AS schema_name, tc.TABLE_NAME AS table_name, tc.CONSTRAINT_NAME AS constraint_name, tc.CONSTRAINT_TYPE AS constraint_type,
                       k.COLUMN_NAME AS column_name, k.ORDINAL_POSITION AS ordinal, k.REFERENCED_TABLE_SCHEMA AS ref_schema,
                       k.REFERENCED_TABLE_NAME AS ref_table, k.REFERENCED_COLUMN_NAME AS ref_column, rc.UPDATE_RULE AS on_update, rc.DELETE_RULE AS on_delete
                FROM information_schema.TABLE_CONSTRAINTS tc
                JOIN information_schema.KEY_COLUMN_USAGE k ON k.CONSTRAINT_SCHEMA = tc.CONSTRAINT_SCHEMA AND k.CONSTRAINT_NAME = tc.CONSTRAINT_NAME
                     AND k.TABLE_SCHEMA = tc.TABLE_SCHEMA AND k.TABLE_NAME = tc.TABLE_NAME
                LEFT JOIN information_schema.REFERENTIAL_CONSTRAINTS rc ON rc.CONSTRAINT_SCHEMA = tc.CONSTRAINT_SCHEMA AND rc.CONSTRAINT_NAME = tc.CONSTRAINT_NAME
                     AND rc.TABLE_NAME = tc.TABLE_NAME
                WHERE tc.CONSTRAINT_TYPE IN ('PRIMARY KEY', 'UNIQUE', 'FOREIGN KEY') AND {Schema("tc.TABLE_SCHEMA")}
                """);

            foreach (var group in constraintRows.GroupBy(x => (Schema: x.Str("schema_name"), Table: x.Str("table_name"), Name: x.Str("constraint_name"), Type: x.Str("constraint_type"))))
            {
                var table = b.Table(group.Key.Schema, group.Key.Table);

                if (table == null)
                    continue;

                var ordered = group.OrderBy(x => x.Int("ordinal")).ToList();
                var cols = ordered.Select(x => x.Str("column_name")).ToList();
                var first = ordered[0];

                switch (group.Key.Type)
                {
                    case "PRIMARY KEY":
                        table.PrimaryKey = new KeySchema { Name = group.Key.Name, Columns = cols };
                        break;
                    case "UNIQUE":
                        table.UniqueConstraints.Add(new KeySchema { Name = group.Key.Name, Columns = cols });
                        break;
                    default:
                        table.ForeignKeys.Add(new ForeignKeySchema
                        {
                            Name = group.Key.Name,
                            Columns = cols,
                            ReferencedTable = $"{first.Str("ref_schema")}.{first.Str("ref_table")}",
                            ReferencedColumns = [.. ordered.Select(x => x.Str("ref_column"))],
                            OnDelete = first.Str("on_delete"),
                            OnUpdate = first.Str("on_update"),
                        });
                        break;
                }
            }

            // CHECK_CONSTRAINTS came with MySQL 8.0.16 and MariaDB 10.2.
            await r.OptionalAsync("Check constraints", row => b.Table(row.Str("schema_name"), row.Str("table_name"))?.CheckConstraints.Add(new CheckSchema
            {
                Name = row.Str("constraint_name"),
                Definition = row.Str("definition"),
            }), ["checkConstraint"], $"""
                SELECT tc.TABLE_SCHEMA AS schema_name, tc.TABLE_NAME AS table_name, tc.CONSTRAINT_NAME AS constraint_name, cc.CHECK_CLAUSE AS definition
                FROM information_schema.TABLE_CONSTRAINTS tc
                JOIN information_schema.CHECK_CONSTRAINTS cc ON cc.CONSTRAINT_SCHEMA = tc.CONSTRAINT_SCHEMA AND cc.CONSTRAINT_NAME = tc.CONSTRAINT_NAME
                WHERE tc.CONSTRAINT_TYPE = 'CHECK' AND {Schema("tc.TABLE_SCHEMA")}
                """);

            var indexes = $"""
                SELECT s.TABLE_SCHEMA AS schema_name, s.TABLE_NAME AS table_name, s.INDEX_NAME AS index_name, s.NON_UNIQUE AS non_unique,
                       s.SEQ_IN_INDEX AS ordinal, s.COLUMN_NAME AS column_name, s.COLLATION AS sort_order, s.SUB_PART AS sub_part,
                       s.INDEX_TYPE AS index_type, s.EXPRESSION AS expression
                FROM information_schema.STATISTICS s
                WHERE s.INDEX_NAME <> 'PRIMARY' AND {Schema("s.TABLE_SCHEMA")}
                """;

            // Functional index parts (EXPRESSION) came with MySQL 8.0.13.
            var indexRows = new List<SchemaRow>();
            await r.OptionalAsync("Indexes", indexRows.Add, ["index"], indexes, indexes.Replace("s.EXPRESSION AS expression", "NULL AS expression"));

            foreach (var group in indexRows.GroupBy(x => (Schema: x.Str("schema_name"), Table: x.Str("table_name"), Name: x.Str("index_name"))))
            {
                var table = b.Table(group.Key.Schema, group.Key.Table);

                // A unique constraint is an index in MySQL; it is listed once, as the constraint.
                if (table == null || table.UniqueConstraints.Any(u => u.Name == group.Key.Name))
                    continue;

                var first = group.First();

                table.Indexes.Add(new IndexSchema
                {
                    Name = group.Key.Name,
                    Columns = [.. group.OrderBy(x => x.Int("ordinal")).Select(x =>
                        (x.Str("column_name") ?? $"({x.Str("expression")})")
                        + (x.Long("sub_part") is { } part ? $"({part})" : string.Empty)
                        + (x.Str("sort_order") == "D" ? " DESC" : string.Empty))],
                    Unique = !first.Bool("non_unique"),
                    Type = first.Str("index_type"),
                });
            }

            await r.OptionalAsync("Views", row => b.Schema(row.Str("schema_name")).Views.Add(new ViewSchema
            {
                Name = row.Str("view_name"),
                DefinitionHash = SchemaNormalizer.HashDefinition(row.Str("definition")),
                Definition = b.Definition(row.Str("definition")),
            }), ["view"], $"""
                SELECT v.TABLE_SCHEMA AS schema_name, v.TABLE_NAME AS view_name, v.VIEW_DEFINITION AS definition
                FROM information_schema.VIEWS v
                WHERE {Schema("v.TABLE_SCHEMA")}
                """);

            var parameterRows = new List<SchemaRow>();
            await r.OptionalAsync("Procedure and function parameters", parameterRows.Add, ["procedure.signature", "procedure.returns", "function.signature", "function.returns"], $"""
                SELECT p.SPECIFIC_SCHEMA AS schema_name, p.SPECIFIC_NAME AS routine_name, p.ROUTINE_TYPE AS routine_type, p.ORDINAL_POSITION AS ordinal,
                       p.PARAMETER_MODE AS parameter_mode, p.PARAMETER_NAME AS parameter_name, p.DTD_IDENTIFIER AS type_name
                FROM information_schema.PARAMETERS p
                WHERE p.ORDINAL_POSITION > 0 AND {Schema("p.SPECIFIC_SCHEMA")}
                """);
            var parameters = parameterRows.ToLookup(x => (x.Str("schema_name"), x.Str("routine_name"), x.Str("routine_type")));

            await r.OptionalAsync("Procedures and functions", row =>
            {
                var type = row.Str("routine_type");
                var procedure = string.Equals(type, "PROCEDURE", StringComparison.OrdinalIgnoreCase);
                var own = parameters[(row.Str("schema_name"), row.Str("routine_name"), type)].OrderBy(x => x.Int("ordinal"));

                b.Schema(row.Str("schema_name")).Routines.Add(new RoutineSchema
                {
                    Name = row.Str("routine_name"),
                    Kind = procedure ? "procedure" : "function",
                    Signature = "(" + string.Join(", ", own.Select(x => $"{(procedure ? x.Str("parameter_mode") + " " : string.Empty)}{x.Str("parameter_name")} {x.Str("type_name")}")) + ")",
                    Returns = procedure ? null : row.Str("result_type"),
                    DefinitionHash = SchemaNormalizer.HashDefinition(row.Str("definition")),
                    Definition = b.Definition(row.Str("definition")),
                });
            }, ["procedure", "function"], $"""
                SELECT r.ROUTINE_SCHEMA AS schema_name, r.ROUTINE_NAME AS routine_name, r.ROUTINE_TYPE AS routine_type,
                       r.DTD_IDENTIFIER AS result_type, r.ROUTINE_DEFINITION AS definition
                FROM information_schema.ROUTINES r
                WHERE {Schema("r.ROUTINE_SCHEMA")}
                """);

            await r.OptionalAsync("Triggers", row => b.Table(row.Str("schema_name"), row.Str("table_name"))?.Triggers.Add(new TriggerSchema
            {
                Name = row.Str("trigger_name"),
                Timing = $"{row.Str("timing")} EACH {row.Str("orientation") ?? "ROW"}",
                Events = [row.Str("event_name")],
                Enabled = true,
                DefinitionHash = SchemaNormalizer.HashDefinition(row.Str("definition")),
                Definition = b.Definition(row.Str("definition")),
            }), ["trigger"], $"""
                SELECT t.EVENT_OBJECT_SCHEMA AS schema_name, t.EVENT_OBJECT_TABLE AS table_name, t.TRIGGER_NAME AS trigger_name,
                       t.EVENT_MANIPULATION AS event_name, t.ACTION_TIMING AS timing, t.ACTION_ORIENTATION AS orientation, t.ACTION_STATEMENT AS definition
                FROM information_schema.TRIGGERS t
                WHERE {Schema("t.EVENT_OBJECT_SCHEMA")}
                """);

            if (b.Options.IncludeStatistics)
                await r.OptionalAsync("Table statistics", row => b.Statistics.Add(new TableStatistics
                {
                    Schema = row.Str("schema_name"),
                    Table = row.Str("table_name"),
                    Rows = row.Long("row_count"),
                    SizeBytes = row.Long("size_bytes"),
                }), [], $"""
                    SELECT t.TABLE_SCHEMA AS schema_name, t.TABLE_NAME AS table_name, t.TABLE_ROWS AS row_count,
                           t.DATA_LENGTH + t.INDEX_LENGTH AS size_bytes
                    FROM information_schema.TABLES t
                    WHERE t.TABLE_TYPE = 'BASE TABLE' AND {Schema("t.TABLE_SCHEMA")}
                    """);
        }
    }

    #endregion
}
