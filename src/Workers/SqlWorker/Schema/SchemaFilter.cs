using System.Text.RegularExpressions;

namespace SqlWorker.Schema;

/// <summary>
/// Which schemas and tables a snapshot holds. Patterns use <c>*</c> (any text) and <c>?</c> (one character) and ignore case.
/// A table pattern with a dot matches <c>schema.table</c>, one without a dot matches the table name alone. Include lists that
/// are empty include everything; an exclude wins over an include. Table patterns apply to tables and views; procedures,
/// functions and sequences follow their schema only.
/// </summary>
public sealed class SchemaFilter
{
    private readonly List<Regex> _includeSchemas;
    private readonly List<Regex> _excludeSchemas;
    private readonly List<(Regex Pattern, bool Qualified)> _includeTables;
    private readonly List<(Regex Pattern, bool Qualified)> _excludeTables;

    /// <summary>
    /// A filter from the patterns. Null lists mean no patterns.
    /// </summary>
    private SchemaFilter(IEnumerable<string> includeSchemas, IEnumerable<string> excludeSchemas, IEnumerable<string> includeTables, IEnumerable<string> excludeTables)
    {
        _includeSchemas = [.. Clean(includeSchemas).Select(ToRegex)];
        _excludeSchemas = [.. Clean(excludeSchemas).Select(ToRegex)];
        _includeTables = [.. Clean(includeTables).Select(p => (ToRegex(p), p.Contains('.')))];
        _excludeTables = [.. Clean(excludeTables).Select(p => (ToRegex(p), p.Contains('.')))];
    }

    /// <summary>
    /// A filter that keeps everything.
    /// </summary>
    public static SchemaFilter All { get; } = new(null, null, null, null);

    /// <summary>
    /// Whether any include pattern names schemas.
    /// </summary>
    public bool HasSchemaIncludes => _includeSchemas.Count > 0;

    /// <summary>
    /// The patterns as one line, for the default snapshot key; empty when there are none.
    /// </summary>
    public string Describe { get; private init; } = string.Empty;

    /// <summary>
    /// A filter with <see cref="Describe"/> set.
    /// </summary>
    public static SchemaFilter Create(IList<string> includeSchemas, IList<string> excludeSchemas, IList<string> includeTables, IList<string> excludeTables)
    {
        static string Part(string name, IEnumerable<string> list) => Clean(list).Any() ? $"{name}={string.Join(',', Clean(list))};" : string.Empty;

        return new SchemaFilter(includeSchemas, excludeSchemas, includeTables, excludeTables)
        {
            Describe = Part("is", includeSchemas) + Part("xs", excludeSchemas) + Part("it", includeTables) + Part("xt", excludeTables),
        };
    }

    /// <summary>
    /// Whether the schema is kept.
    /// </summary>
    public bool KeepsSchema(string schema)
        => (_includeSchemas.Count == 0 || _includeSchemas.Any(r => r.IsMatch(schema ?? string.Empty)))
           && !_excludeSchemas.Any(r => r.IsMatch(schema ?? string.Empty));

    /// <summary>
    /// Whether the table or view is kept (its schema is checked separately).
    /// </summary>
    public bool KeepsTable(string schema, string name)
    {
        bool Matches((Regex Pattern, bool Qualified) p) => p.Pattern.IsMatch(p.Qualified ? $"{schema}.{name}" : name ?? string.Empty);

        return (_includeTables.Count == 0 || _includeTables.Any(Matches)) && !_excludeTables.Any(Matches);
    }

    /// <summary>
    /// Removes from the snapshot, and from the statistics, what the filter does not keep.
    /// </summary>
    public void Apply(SchemaSnapshot snapshot, List<TableStatistics> statistics)
    {
        snapshot.Schemas.RemoveAll(s => !KeepsSchema(s.Name));

        foreach (var schema in snapshot.Schemas)
        {
            schema.Tables.RemoveAll(t => !KeepsTable(schema.Name, t.Name));
            schema.Views.RemoveAll(v => !KeepsTable(schema.Name, v.Name));
        }

        statistics?.RemoveAll(s => !KeepsSchema(s.Schema) || !KeepsTable(s.Schema, s.Table));
    }

    private static IEnumerable<string> Clean(IEnumerable<string> patterns) => (patterns ?? []).Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim());

    private static Regex ToRegex(string pattern)
        => new("^" + Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".") + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
}
