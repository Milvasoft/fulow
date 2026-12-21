namespace SqlWorker.Schema;

/// <summary>
/// One property of an object that changed.
/// </summary>
public sealed class SchemaChangeDetail
{
    /// <summary>Property name: type, nullable, default, columns, definitionHash and so on.</summary>
    public string Property { get; set; }

    /// <summary>Value before; null when there was none.</summary>
    public object Before { get; set; }

    /// <summary>Value after; null when there is none.</summary>
    public object After { get; set; }
}

/// <summary>
/// An object that was added, removed or changed.
/// </summary>
public sealed class SchemaChange
{
    /// <summary>table, column, primaryKey, uniqueConstraint, foreignKey, checkConstraint, index, trigger, view, procedure, function or sequence.</summary>
    public string Kind { get; set; }

    /// <summary>Qualified name: schema.table, schema.table.column, schema.table.index_name.</summary>
    public string Object { get; set; }

    /// <summary>added, removed or changed.</summary>
    public string Change { get; set; }

    /// <summary>True when the change can break what uses the database; null otherwise.</summary>
    public bool? Breaking { get; set; }

    /// <summary>For a change: what changed. For an added or removed object: null.</summary>
    public List<SchemaChangeDetail> Details { get; set; }
}

/// <summary>
/// Counts of one kind of object.
/// </summary>
public sealed class SchemaKindSummary
{
    /// <summary>Added.</summary>
    public int Added { get; set; }

    /// <summary>Removed.</summary>
    public int Removed { get; set; }

    /// <summary>Changed.</summary>
    public int Changed { get; set; }
}

/// <summary>
/// Counts of a diff, in all and by kind of object. Every kind is present, with zeros when nothing of it changed.
/// </summary>
public sealed class SchemaDiffSummary
{
    /// <summary>Objects added.</summary>
    public int Added { get; set; }

    /// <summary>Objects removed.</summary>
    public int Removed { get; set; }

    /// <summary>Objects changed.</summary>
    public int Changed { get; set; }

    /// <summary>Changes marked breaking.</summary>
    public int Breaking { get; set; }

    /// <summary>Counts by kind of object.</summary>
    public SortedDictionary<string, SchemaKindSummary> Kinds { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>
/// The difference between two snapshots.
/// </summary>
public sealed class SchemaDiffResult
{
    /// <summary>Whether anything differs. False for a first snapshot.</summary>
    public bool Changed { get; set; }

    /// <summary>Counts.</summary>
    public SchemaDiffSummary Summary { get; set; } = new();

    /// <summary>The changes, breaking ones first, at most the limit given.</summary>
    public List<SchemaChange> Changes { get; set; } = [];

    /// <summary>Whether changes were left out because of the limit.</summary>
    public bool Truncated { get; set; }

    /// <summary>Kinds (trigger) or properties (column.default) that one of the snapshots could not read and that were not compared.</summary>
    public List<string> NotCompared { get; set; } = [];
}

/// <summary>
/// Compares two snapshots. Pure: no I/O, so every rule is unit-tested.
/// </summary>
/// <remarks>
/// <para>Objects are matched by kind and qualified name; a rename is reported as a removal and an addition, never guessed.</para>
/// <para>When a table is added or removed, its columns, keys, indexes and triggers are not listed separately.</para>
/// <para>Column order counts only when the order of the columns both snapshots have differs, so adding or dropping a column
/// does not mark every column after it as moved.</para>
/// <para>Breaking: a removed table, column, view, procedure or function; a column that becomes NOT NULL; a narrower column
/// type (see <see cref="SchemaTypes.IsNarrowing"/>); a NOT NULL column added to an existing table without a default, identity
/// or generated value.</para>
/// </remarks>
public static class SchemaDiff
{
    /// <summary>Changes listed at most when no limit is given.</summary>
    public const int DefaultMaxChanges = 500;

    /// <summary>The kinds of objects, in the order changes are listed.</summary>
    public static readonly string[] Kinds = ["table", "column", "primaryKey", "uniqueConstraint", "foreignKey", "checkConstraint", "index", "trigger", "view", "procedure", "function", "sequence"];

    private static readonly StringComparer _order = StringComparer.Ordinal;

    /// <summary>
    /// What changed from <paramref name="previous"/> to <paramref name="current"/>. Without a previous snapshot nothing changed.
    /// </summary>
    public static SchemaDiffResult Compare(SchemaSnapshot previous, SchemaSnapshot current, int maxChanges = DefaultMaxChanges)
    {
        var result = new SchemaDiffResult();

        foreach (var kind in Kinds)
            result.Summary.Kinds[kind] = new SchemaKindSummary();

        if (previous == null)
            return result;

        var unread = (previous.Unread ?? []).Union(current?.Unread ?? [], _order).OrderBy(u => u, _order).ToList();
        var skippedKinds = unread.Where(u => !u.Contains('.')).ToHashSet(_order);
        var skippedProps = unread.Where(u => u.Contains('.')).ToHashSet(_order);

        result.NotCompared = unread;

        var before = ToMap(Flatten(previous).Where(o => !skippedKinds.Contains(o.Kind)));
        var after = ToMap(Flatten(current).Where(o => !skippedKinds.Contains(o.Kind)));

        var removedTables = before.Keys.Where(k => k.Kind == "table" && !after.ContainsKey(k)).Select(k => k.Name).ToHashSet(_order);
        var addedTables = after.Keys.Where(k => k.Kind == "table" && !before.ContainsKey(k)).Select(k => k.Name).ToHashSet(_order);

        var changes = new List<SchemaChange>();

        foreach (var (key, old) in before)
        {
            if (after.TryGetValue(key, out var now))
            {
                var details = Compare(old.Props, now.Props).Where(d => !skippedProps.Contains($"{key.Kind}.{d.Property}")).ToList();

                if (details.Count > 0)
                    changes.Add(new SchemaChange { Kind = key.Kind, Object = key.Name, Change = "changed", Details = details, Breaking = IsBreakingChange(key.Kind, details) ? true : null });
            }
            else if (old.Parent == null || !removedTables.Contains(old.Parent))
            {
                var breaking = key.Kind is "table" or "column" or "view" or "procedure" or "function";
                changes.Add(new SchemaChange { Kind = key.Kind, Object = key.Name, Change = "removed", Breaking = breaking ? true : null });
            }
        }

        foreach (var (key, now) in after)
        {
            if (before.ContainsKey(key) || (now.Parent != null && addedTables.Contains(now.Parent)))
                continue;

            var breaking = key.Kind == "column" && IsRequiredWithoutValue(now.Props) && !skippedProps.Contains("column.default");
            changes.Add(new SchemaChange { Kind = key.Kind, Object = key.Name, Change = "added", Breaking = breaking ? true : null });
        }

        AddColumnMoves(previous, current, changes);

        foreach (var change in changes)
        {
            var kind = result.Summary.Kinds.TryGetValue(change.Kind, out var k) ? k : result.Summary.Kinds[change.Kind] = new SchemaKindSummary();

            switch (change.Change)
            {
                case "added": kind.Added++; result.Summary.Added++; break;
                case "removed": kind.Removed++; result.Summary.Removed++; break;
                default: kind.Changed++; result.Summary.Changed++; break;
            }

            if (change.Breaking == true)
                result.Summary.Breaking++;
        }

        var ordered = changes.OrderBy(c => c.Breaking == true ? 0 : 1)
                             .ThenBy(c => Array.IndexOf(Kinds, c.Kind))
                             .ThenBy(c => c.Object, _order)
                             .ThenBy(c => c.Change, _order)
                             .ToList();

        var limit = maxChanges > 0 ? maxChanges : DefaultMaxChanges;

        result.Changed = ordered.Count > 0;
        result.Truncated = ordered.Count > limit;
        result.Changes = result.Truncated ? ordered.Take(limit).ToList() : ordered;

        return result;
    }

    /// <summary>
    /// A changed column breaks callers when it becomes NOT NULL or its type narrows.
    /// </summary>
    private static bool IsBreakingChange(string kind, List<SchemaChangeDetail> details)
        => kind == "column" && details.Any(d => (d.Property == "nullable" && Equals(d.Before, true) && Equals(d.After, false))
                                                || (d.Property == "type" && SchemaTypes.IsNarrowing(d.Before as string, d.After as string)));

    /// <summary>
    /// A new NOT NULL column with no default, identity or generated value: inserts that do not name it now fail.
    /// </summary>
    private static bool IsRequiredWithoutValue(SortedDictionary<string, object> props)
        => Equals(props.GetValueOrDefault("nullable"), false) && props.GetValueOrDefault("default") == null && props.GetValueOrDefault("identity") == null && props.GetValueOrDefault("generated") == null;

    private static List<SchemaChangeDetail> Compare(SortedDictionary<string, object> before, SortedDictionary<string, object> after)
    {
        var details = new List<SchemaChangeDetail>();

        foreach (var property in before.Keys.Union(after.Keys).Distinct().OrderBy(k => k, _order))
        {
            var b = before.GetValueOrDefault(property);
            var a = after.GetValueOrDefault(property);

            if (!Equals(b, a))
                details.Add(new SchemaChangeDetail { Property = property, Before = b, After = a });
        }

        return details;
    }

    /// <summary>
    /// Columns whose place among the columns both snapshots have changed.
    /// </summary>
    private static void AddColumnMoves(SchemaSnapshot previous, SchemaSnapshot current, List<SchemaChange> changes)
    {
        var tablesBefore = Tables(previous).ToDictionary(t => t.Name, t => t.Table, _order);

        foreach (var (name, table) in Tables(current))
        {
            if (!tablesBefore.TryGetValue(name, out var old))
                continue;

            var oldNames = old.Columns.Select(c => c.Name).ToList();
            var newNames = table.Columns.Select(c => c.Name).ToList();
            var commonOld = oldNames.Where(n => newNames.Contains(n, _order)).ToList();
            var commonNew = newNames.Where(n => oldNames.Contains(n, _order)).ToList();

            for (var i = 0; i < commonNew.Count; i++)
            {
                if (_order.Equals(commonNew[i], commonOld[i]))
                    continue;

                var column = commonNew[i];
                var detail = new SchemaChangeDetail { Property = "position", Before = old.Columns.First(c => c.Name == column).Position, After = table.Columns.First(c => c.Name == column).Position };
                var objectName = $"{name}.{column}";
                var existing = changes.FirstOrDefault(c => c.Kind == "column" && c.Change == "changed" && c.Object == objectName);

                if (existing != null)
                    existing.Details = [.. existing.Details.Append(detail).OrderBy(d => d.Property, _order)];
                else
                    changes.Add(new SchemaChange { Kind = "column", Object = objectName, Change = "changed", Details = [detail] });
            }
        }
    }

    // A name the database allowed twice (it should not) keeps its first object instead of failing the comparison.
    private static Dictionary<(string Kind, string Name), SchemaObject> ToMap(IEnumerable<SchemaObject> objects)
    {
        var map = new Dictionary<(string Kind, string Name), SchemaObject>();

        foreach (var o in objects)
            map.TryAdd((o.Kind, o.Name), o);

        return map;
    }

    private static IEnumerable<(string Name, TableSchema Table)> Tables(SchemaSnapshot snapshot)
        => (snapshot?.Schemas ?? []).SelectMany(s => s.Tables.Select(t => ($"{s.Name}.{t.Name}", t)));

    /// <summary>
    /// An object of a snapshot with the properties that are compared.
    /// </summary>
    /// <param name="Kind">Kind.</param>
    /// <param name="Name">Qualified name.</param>
    /// <param name="Parent">Qualified name of its table, for objects that belong to one.</param>
    /// <param name="Props">Compared properties: strings, booleans or null.</param>
    public sealed record SchemaObject(string Kind, string Name, string Parent, SortedDictionary<string, object> Props);

    /// <summary>
    /// Every object of a snapshot with its compared properties. Lists become one text ("a, b DESC").
    /// </summary>
    public static IEnumerable<SchemaObject> Flatten(SchemaSnapshot snapshot)
    {
        foreach (var schema in snapshot?.Schemas ?? [])
        {
            foreach (var table in schema.Tables)
            {
                var tableName = $"{schema.Name}.{table.Name}";

                yield return new SchemaObject("table", tableName, null, Props());

                foreach (var column in table.Columns)
                    yield return new SchemaObject("column", $"{tableName}.{column.Name}", tableName, Props(
                        ("type", column.Type), ("nullable", column.Nullable), ("default", column.Default), ("identity", column.Identity),
                        ("generated", column.Generated), ("collation", column.Collation)));

                if (table.PrimaryKey != null)
                    yield return new SchemaObject("primaryKey", tableName, tableName, Props(("name", table.PrimaryKey.Name), ("columns", Join(table.PrimaryKey.Columns))));

                foreach (var unique in table.UniqueConstraints)
                    yield return new SchemaObject("uniqueConstraint", $"{tableName}.{unique.Name}", tableName, Props(("columns", Join(unique.Columns))));

                foreach (var fk in table.ForeignKeys)
                    yield return new SchemaObject("foreignKey", $"{tableName}.{fk.Name}", tableName, Props(
                        ("columns", Join(fk.Columns)), ("referencedTable", fk.ReferencedTable), ("referencedColumns", Join(fk.ReferencedColumns)),
                        ("onDelete", fk.OnDelete), ("onUpdate", fk.OnUpdate), ("disabled", fk.Disabled == true ? true : null)));

                foreach (var check in table.CheckConstraints)
                    yield return new SchemaObject("checkConstraint", $"{tableName}.{check.Name}", tableName, Props(
                        ("definition", SchemaNormalizer.NormalizeDefinition(check.Definition)), ("disabled", check.Disabled == true ? true : null)));

                foreach (var index in table.Indexes)
                    yield return new SchemaObject("index", $"{tableName}.{index.Name}", tableName, Props(
                        ("columns", Join(index.Columns)), ("include", Join(index.Include)), ("unique", index.Unique), ("filter", index.Filter),
                        ("type", index.Type), ("disabled", index.Disabled == true ? true : null)));

                foreach (var trigger in table.Triggers)
                    yield return new SchemaObject("trigger", $"{tableName}.{trigger.Name}", tableName, Props(
                        ("timing", trigger.Timing), ("events", Join(trigger.Events)), ("enabled", trigger.Enabled), ("definitionHash", trigger.DefinitionHash)));
            }

            foreach (var view in schema.Views)
                yield return new SchemaObject("view", $"{schema.Name}.{view.Name}", null, Props(("materialized", view.Materialized == true ? true : null), ("definitionHash", view.DefinitionHash)));

            foreach (var routine in schema.Routines)
                yield return new SchemaObject(routine.Kind == "procedure" ? "procedure" : "function", $"{schema.Name}.{routine.Name}", null, Props(
                    ("signature", routine.Signature), ("returns", routine.Returns), ("definitionHash", routine.DefinitionHash)));

            foreach (var sequence in schema.Sequences)
                yield return new SchemaObject("sequence", $"{schema.Name}.{sequence.Name}", null, Props(
                    ("type", sequence.Type), ("start", sequence.Start), ("increment", sequence.Increment), ("min", sequence.Min), ("max", sequence.Max), ("cycle", sequence.Cycle)));
        }
    }

    private static string Join(List<string> values) => values is { Count: > 0 } ? string.Join(", ", values) : null;

    private static SortedDictionary<string, object> Props(params (string Name, object Value)[] values)
    {
        var props = new SortedDictionary<string, object>(_order);

        foreach (var (name, value) in values)
            props[name] = value;

        return props;
    }
}
