namespace SqlWorker.Schema;

/*
 * The schema of a database as SchemaSnapshotJob records it. SchemaNormalizer sorts every list, so that two equal schemas give
 * the same JSON and the same fingerprint. Names are as the database reports them; nothing is renamed or lower-cased.
 */

/// <summary>
/// The schema of one database at one point in time, without row counts or sizes (see <see cref="TableStatistics"/>).
/// </summary>
public sealed class SchemaSnapshot
{
    /// <summary>
    /// Version of this format. A stored snapshot of another version is not compared.
    /// </summary>
    public int FormatVersion { get; set; } = SchemaNormalizer.FormatVersion;

    /// <summary>
    /// SqlServer, PostgreSql or MySql.
    /// </summary>
    public string Provider { get; set; }

    /// <summary>
    /// Name of the database.
    /// </summary>
    public string Database { get; set; }

    /// <summary>
    /// The schemas that hold at least one captured object, by name.
    /// </summary>
    public List<SchemaNamespace> Schemas { get; set; } = [];

    /// <summary>
    /// What the database did not let the worker read: kinds of objects (trigger) or properties (column.default). The comparison
    /// skips them, so that a part that could not be read is not reported as removed.
    /// </summary>
    public List<string> Unread { get; set; } = [];
}

/// <summary>
/// A schema (a database on MySQL) and what it holds.
/// </summary>
public sealed class SchemaNamespace
{
    /// <summary>Name.</summary>
    public string Name { get; set; }

    /// <summary>Tables.</summary>
    public List<TableSchema> Tables { get; set; } = [];

    /// <summary>Views, materialized ones too.</summary>
    public List<ViewSchema> Views { get; set; } = [];

    /// <summary>Stored procedures and functions.</summary>
    public List<RoutineSchema> Routines { get; set; } = [];

    /// <summary>Sequences.</summary>
    public List<SequenceSchema> Sequences { get; set; } = [];
}

/// <summary>
/// A table.
/// </summary>
public sealed class TableSchema
{
    /// <summary>Name.</summary>
    public string Name { get; set; }

    /// <summary>Columns, in their order in the table.</summary>
    public List<ColumnSchema> Columns { get; set; } = [];

    /// <summary>Primary key, or null.</summary>
    public KeySchema PrimaryKey { get; set; }

    /// <summary>Foreign keys.</summary>
    public List<ForeignKeySchema> ForeignKeys { get; set; } = [];

    /// <summary>Unique constraints.</summary>
    public List<KeySchema> UniqueConstraints { get; set; } = [];

    /// <summary>Check constraints.</summary>
    public List<CheckSchema> CheckConstraints { get; set; } = [];

    /// <summary>Indexes that back no primary key or unique constraint.</summary>
    public List<IndexSchema> Indexes { get; set; } = [];

    /// <summary>Triggers on the table.</summary>
    public List<TriggerSchema> Triggers { get; set; } = [];
}

/// <summary>
/// A column.
/// </summary>
public sealed class ColumnSchema
{
    /// <summary>Name.</summary>
    public string Name { get; set; }

    /// <summary>Position among the table's columns, from 1, without gaps.</summary>
    public int Position { get; set; }

    /// <summary>Type with its length, precision and scale, as the database writes it (nvarchar(50), numeric(10,2)).</summary>
    public string Type { get; set; }

    /// <summary>Whether it takes NULL.</summary>
    public bool Nullable { get; set; }

    /// <summary>Default expression, or null.</summary>
    public string Default { get; set; }

    /// <summary>Identity or auto-increment: "identity(1,1)", "always", "by default", "auto_increment"; null when not.</summary>
    public string Identity { get; set; }

    /// <summary>Expression of a computed or generated column, or null.</summary>
    public string Generated { get; set; }

    /// <summary>Collation, when the database reports one for the column.</summary>
    public string Collation { get; set; }
}

/// <summary>
/// A primary key or unique constraint.
/// </summary>
public sealed class KeySchema
{
    /// <summary>Constraint name.</summary>
    public string Name { get; set; }

    /// <summary>Columns, in key order.</summary>
    public List<string> Columns { get; set; } = [];
}

/// <summary>
/// A foreign key.
/// </summary>
public sealed class ForeignKeySchema
{
    /// <summary>Constraint name.</summary>
    public string Name { get; set; }

    /// <summary>Columns, in key order.</summary>
    public List<string> Columns { get; set; } = [];

    /// <summary>Referenced table as schema.table.</summary>
    public string ReferencedTable { get; set; }

    /// <summary>Referenced columns, in key order.</summary>
    public List<string> ReferencedColumns { get; set; } = [];

    /// <summary>NO ACTION, CASCADE, SET NULL, SET DEFAULT or RESTRICT.</summary>
    public string OnDelete { get; set; }

    /// <summary>NO ACTION, CASCADE, SET NULL, SET DEFAULT or RESTRICT.</summary>
    public string OnUpdate { get; set; }

    /// <summary>True when the database does not enforce it; null otherwise.</summary>
    public bool? Disabled { get; set; }
}

/// <summary>
/// A check constraint.
/// </summary>
public sealed class CheckSchema
{
    /// <summary>Constraint name.</summary>
    public string Name { get; set; }

    /// <summary>The condition, as the database writes it.</summary>
    public string Definition { get; set; }

    /// <summary>True when the database does not enforce it; null otherwise.</summary>
    public bool? Disabled { get; set; }
}

/// <summary>
/// An index.
/// </summary>
public sealed class IndexSchema
{
    /// <summary>Name.</summary>
    public string Name { get; set; }

    /// <summary>Key columns or expressions in key order, " DESC" after a descending one.</summary>
    public List<string> Columns { get; set; } = [];

    /// <summary>Included (non-key) columns, or empty.</summary>
    public List<string> Include { get; set; } = [];

    /// <summary>Whether it is unique.</summary>
    public bool Unique { get; set; }

    /// <summary>Filter (partial index predicate), or null.</summary>
    public string Filter { get; set; }

    /// <summary>Kind: CLUSTERED, NONCLUSTERED, btree, gin, BTREE, FULLTEXT and so on.</summary>
    public string Type { get; set; }

    /// <summary>True when it is disabled; null otherwise.</summary>
    public bool? Disabled { get; set; }
}

/// <summary>
/// A view or materialized view.
/// </summary>
public sealed class ViewSchema
{
    /// <summary>Name.</summary>
    public string Name { get; set; }

    /// <summary>True for a materialized view; null for a view.</summary>
    public bool? Materialized { get; set; }

    /// <summary>Hash of the normalized definition; null when the database did not show the definition.</summary>
    public string DefinitionHash { get; set; }

    /// <summary>The definition itself, only with IncludeDefinitions.</summary>
    public string Definition { get; set; }
}

/// <summary>
/// A stored procedure or function.
/// </summary>
public sealed class RoutineSchema
{
    /// <summary>
    /// Name. On PostgreSQL, where routines can be overloaded, it carries the argument types: add(integer, integer).
    /// </summary>
    public string Name { get; set; }

    /// <summary>procedure or function.</summary>
    public string Kind { get; set; }

    /// <summary>Parameters with their types and modes.</summary>
    public string Signature { get; set; }

    /// <summary>Return type of a function, or null.</summary>
    public string Returns { get; set; }

    /// <summary>Hash of the normalized definition; null when the database did not show the definition.</summary>
    public string DefinitionHash { get; set; }

    /// <summary>The definition itself, only with IncludeDefinitions.</summary>
    public string Definition { get; set; }
}

/// <summary>
/// A trigger.
/// </summary>
public sealed class TriggerSchema
{
    /// <summary>Name.</summary>
    public string Name { get; set; }

    /// <summary>BEFORE, AFTER or INSTEAD OF, with " EACH ROW" or " EACH STATEMENT" where the database tells.</summary>
    public string Timing { get; set; }

    /// <summary>INSERT, UPDATE, DELETE, TRUNCATE, or DDL events, sorted.</summary>
    public List<string> Events { get; set; } = [];

    /// <summary>Whether it fires.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Hash of the normalized definition; null when the database did not show the definition.</summary>
    public string DefinitionHash { get; set; }

    /// <summary>The definition itself, only with IncludeDefinitions.</summary>
    public string Definition { get; set; }
}

/// <summary>
/// A sequence.
/// </summary>
public sealed class SequenceSchema
{
    /// <summary>Name.</summary>
    public string Name { get; set; }

    /// <summary>Data type.</summary>
    public string Type { get; set; }

    /// <summary>Start value.</summary>
    public string Start { get; set; }

    /// <summary>Increment.</summary>
    public string Increment { get; set; }

    /// <summary>Minimum value.</summary>
    public string Min { get; set; }

    /// <summary>Maximum value.</summary>
    public string Max { get; set; }

    /// <summary>Whether it starts over after the maximum.</summary>
    public bool Cycle { get; set; }
}

/// <summary>
/// Approximate size of a table, from the database's own statistics (never a COUNT(*)).
/// </summary>
public sealed class TableStatistics
{
    /// <summary>Schema.</summary>
    public string Schema { get; set; }

    /// <summary>Table.</summary>
    public string Table { get; set; }

    /// <summary>Approximate number of rows; null when the database has no estimate yet.</summary>
    public long? Rows { get; set; }

    /// <summary>Size on disk with indexes, in bytes; null when not known.</summary>
    public long? SizeBytes { get; set; }
}

/// <summary>
/// A snapshot as the job reads it: the schema, the statistics beside it and what could not be read.
/// </summary>
public sealed class SchemaReadResult
{
    /// <summary>The schema.</summary>
    public SchemaSnapshot Snapshot { get; set; }

    /// <summary>Table statistics, when asked for.</summary>
    public List<TableStatistics> Statistics { get; set; }

    /// <summary>Parts the database did not let the worker read, such as a catalog view missing on Synapse.</summary>
    public List<string> Warnings { get; set; } = [];
}
