using System.Text.Json;
using System.Text.Json.Serialization;

namespace SqlWorker.Schema;

/// <summary>
/// The result of SchemaSnapshotJob: whether and what changed since the previous snapshot, kept small enough for workflow
/// expressions (<c>steps.schema.result.changed</c>, <c>steps.schema.result.summary.breaking</c>).
/// </summary>
public sealed class SchemaSnapshotResult
{
    /// <summary>Most tables listed under statistics.</summary>
    public const int MaxStatisticsTables = 100;

    /// <summary>Key the snapshot is kept under.</summary>
    public string SnapshotKey { get; set; }

    /// <summary>Provider.</summary>
    public string Provider { get; set; }

    /// <summary>Database.</summary>
    public string Database { get; set; }

    /// <summary>When this snapshot was taken (UTC).</summary>
    public DateTime TakenAt { get; set; }

    /// <summary>Whether anything changed since the previous snapshot. False on the first run.</summary>
    public bool Changed { get; set; }

    /// <summary>Whether at least one change is breaking.</summary>
    public bool Breaking { get; set; }

    /// <summary>True when there was no previous snapshot to compare with.</summary>
    public bool FirstSnapshot { get; set; }

    /// <summary>Fingerprint of this snapshot; equal schemas have equal fingerprints.</summary>
    public string Fingerprint { get; set; }

    /// <summary>Fingerprint of the snapshot compared with.</summary>
    public string PreviousFingerprint { get; set; }

    /// <summary>When the snapshot compared with was taken, when known.</summary>
    public DateTime? PreviousTakenAt { get; set; }

    /// <summary>stored (the previous run's), compareTo (given in the job data) or null.</summary>
    public string ComparedWith { get; set; }

    /// <summary>Whether this snapshot was stored for the next run.</summary>
    public bool Saved { get; set; }

    /// <summary>Where it was stored: kv or file.</summary>
    public string StoredAs { get; set; }

    /// <summary>Counts of the changes.</summary>
    public SchemaDiffSummary Summary { get; set; }

    /// <summary>The changes, breaking first.</summary>
    public List<SchemaChange> Changes { get; set; }

    /// <summary>Whether changes were left out because of MaxChanges.</summary>
    public bool Truncated { get; set; }

    /// <summary>Kinds or properties that were not compared because a snapshot could not read them.</summary>
    public List<string> NotCompared { get; set; }

    /// <summary>How many objects of each kind the database has.</summary>
    public SortedDictionary<string, int> Counts { get; set; }

    /// <summary>Row counts and sizes, with IncludeStatistics.</summary>
    public SchemaStatisticsSummary Statistics { get; set; }

    /// <summary>What could not be read or stored.</summary>
    public List<string> Warnings { get; set; }

    /// <summary>The whole snapshot, with IncludeSnapshot.</summary>
    public SchemaSnapshot Snapshot { get; set; }

    private static readonly JsonSerializerOptions _json = new(SchemaNormalizer.JsonOptions) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>
    /// The result as JSON: camelCase, without nulls or empty lists.
    /// </summary>
    public string ToJson() => JsonSerializer.Serialize(this, _json);

    /// <summary>
    /// How many objects of each kind a snapshot holds.
    /// </summary>
    public static SortedDictionary<string, int> CountObjects(SchemaSnapshot snapshot)
    {
        var counts = new SortedDictionary<string, int>(StringComparer.Ordinal) { ["schema"] = snapshot.Schemas.Count };

        foreach (var kind in SchemaDiff.Kinds)
            counts[kind] = 0;

        foreach (var o in SchemaDiff.Flatten(snapshot))
            counts[o.Kind]++;

        return counts;
    }

    /// <summary>
    /// The statistics summary: totals and the largest tables.
    /// </summary>
    public static SchemaStatisticsSummary Summarize(List<TableStatistics> statistics)
    {
        if (statistics == null)
            return null;

        var largest = statistics.OrderByDescending(s => s.SizeBytes ?? -1).ThenByDescending(s => s.Rows ?? -1).ThenBy(s => s.Schema, StringComparer.Ordinal).ThenBy(s => s.Table, StringComparer.Ordinal).ToList();

        return new SchemaStatisticsSummary
        {
            TableCount = statistics.Count,
            TotalRows = statistics.Sum(s => s.Rows ?? 0),
            TotalSizeBytes = statistics.Sum(s => s.SizeBytes ?? 0),
            Tables = [.. largest.Take(MaxStatisticsTables)],
            TablesTruncated = largest.Count > MaxStatisticsTables,
        };
    }
}

/// <summary>
/// Approximate size of the captured tables.
/// </summary>
public sealed class SchemaStatisticsSummary
{
    /// <summary>Tables with statistics.</summary>
    public int TableCount { get; set; }

    /// <summary>Sum of the approximate row counts.</summary>
    public long TotalRows { get; set; }

    /// <summary>Sum of the sizes, in bytes.</summary>
    public long TotalSizeBytes { get; set; }

    /// <summary>The largest tables first, at most <see cref="SchemaSnapshotResult.MaxStatisticsTables"/>.</summary>
    public List<TableStatistics> Tables { get; set; }

    /// <summary>Whether tables were left out.</summary>
    public bool TablesTruncated { get; set; }
}
