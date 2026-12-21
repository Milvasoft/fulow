using System.Collections;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;

namespace SqlWorker.Schema;

/// <summary>
/// Puts a snapshot in its one canonical form (every list sorted, column positions without gaps), turns it into JSON and a
/// fingerprint, and packs it for storage. Free of I/O so the tests can use it directly.
/// </summary>
public static partial class SchemaNormalizer
{
    /// <summary>
    /// Version of the snapshot format. Raise it when a change of the format would make equal schemas compare as different.
    /// </summary>
    public const int FormatVersion = 1;

    private static readonly StringComparer _order = StringComparer.Ordinal;

    /// <summary>
    /// JSON of a snapshot: camelCase, no nulls, no empty lists, not indented.
    /// </summary>
    public static readonly JsonSerializerOptions JsonOptions = CreateOptions(keepDefinitions: true);

    /// <summary>
    /// JSON of the part of a snapshot that is compared and stored: without definition texts (their hashes stay).
    /// </summary>
    private static readonly JsonSerializerOptions _comparableOptions = CreateOptions(keepDefinitions: false);

    private static JsonSerializerOptions CreateOptions(bool keepDefinitions)
    {
        var resolver = new DefaultJsonTypeInfoResolver();

        resolver.Modifiers.Add(info =>
        {
            // The job result keeps its lists, so that expressions can read changes even when there are none.
            if (info.Kind != JsonTypeInfoKind.Object || info.Type == typeof(SchemaSnapshotResult))
                return;

            foreach (var property in info.Properties)
            {
                // Empty lists are left out: most tables have no triggers or checks, and the stored snapshot stays small.
                if (typeof(IList).IsAssignableFrom(property.PropertyType))
                    property.ShouldSerialize = (_, value) => value is IList list && list.Count > 0;

                if (!keepDefinitions && property.Name == "definition" && info.Type != typeof(CheckSchema))
                    property.ShouldSerialize = (_, _) => false;
            }
        });

        return new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            WriteIndented = false,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            TypeInfoResolver = resolver,
        };
    }

    /// <summary>
    /// Sorts every list of the snapshot by name (ordinal), keeps the column order of each table and numbers it from 1, drops
    /// schemas that hold nothing, and sorts trigger events. Key, index and foreign key columns keep their key order.
    /// </summary>
    public static SchemaSnapshot Normalize(SchemaSnapshot snapshot)
    {
        snapshot.Schemas = [.. (snapshot.Schemas ?? []).Where(s => s != null).OrderBy(s => s.Name, _order)];

        foreach (var schema in snapshot.Schemas)
        {
            schema.Tables = [.. (schema.Tables ?? []).OrderBy(t => t.Name, _order)];
            schema.Views = [.. (schema.Views ?? []).OrderBy(v => v.Name, _order)];
            schema.Routines = [.. (schema.Routines ?? []).OrderBy(r => r.Name, _order).ThenBy(r => r.Kind, _order)];
            schema.Sequences = [.. (schema.Sequences ?? []).OrderBy(s => s.Name, _order)];

            foreach (var table in schema.Tables)
            {
                table.Columns = [.. (table.Columns ?? []).OrderBy(c => c.Position).ThenBy(c => c.Name, _order)];

                for (var i = 0; i < table.Columns.Count; i++)
                    table.Columns[i].Position = i + 1;

                table.ForeignKeys = [.. (table.ForeignKeys ?? []).OrderBy(f => f.Name, _order)];
                table.UniqueConstraints = [.. (table.UniqueConstraints ?? []).OrderBy(u => u.Name, _order)];
                table.CheckConstraints = [.. (table.CheckConstraints ?? []).OrderBy(c => c.Name, _order)];
                table.Indexes = [.. (table.Indexes ?? []).OrderBy(i => i.Name, _order)];
                table.Triggers = [.. (table.Triggers ?? []).OrderBy(t => t.Name, _order)];

                foreach (var trigger in table.Triggers)
                    trigger.Events = [.. (trigger.Events ?? []).Distinct().OrderBy(e => e, _order)];

                if (table.PrimaryKey is { Columns.Count: 0 })
                    table.PrimaryKey = null;
            }
        }

        snapshot.Unread = [.. (snapshot.Unread ?? []).Distinct().OrderBy(u => u, _order)];

        snapshot.Schemas.RemoveAll(s => s.Tables.Count == 0 && s.Views.Count == 0 && s.Routines.Count == 0 && s.Sequences.Count == 0);

        return snapshot;
    }

    /// <summary>
    /// The snapshot as JSON, definitions included when it has them.
    /// </summary>
    public static string ToJson(SchemaSnapshot snapshot) => JsonSerializer.Serialize(snapshot, JsonOptions);

    /// <summary>
    /// The JSON that is compared and stored: the snapshot without definition texts. Equal schemas give equal text.
    /// </summary>
    public static string ToComparableJson(SchemaSnapshot snapshot) => JsonSerializer.Serialize(snapshot, _comparableOptions);

    /// <summary>
    /// Reads a snapshot written by <see cref="ToJson"/> or <see cref="ToComparableJson"/>.
    /// </summary>
    public static SchemaSnapshot FromJson(string json) => JsonSerializer.Deserialize<SchemaSnapshot>(json, JsonOptions);

    /// <summary>
    /// Reads a snapshot from a JSON element.
    /// </summary>
    public static SchemaSnapshot FromJson(JsonElement element) => element.Deserialize<SchemaSnapshot>(JsonOptions);

    /// <summary>
    /// SHA-256 of the comparable JSON, as "sha256:" and lower-case hex.
    /// </summary>
    public static string Fingerprint(SchemaSnapshot snapshot) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(ToComparableJson(snapshot))));

    /// <summary>
    /// A definition (view, procedure, function, trigger) in the form that is hashed: line ends unified, every run of white
    /// space one space, no leading or trailing space. So re-indenting or a different line ending is not a change.
    /// </summary>
    public static string NormalizeDefinition(string definition)
        => string.IsNullOrWhiteSpace(definition) ? null : WhiteSpace().Replace(definition, " ").Trim();

    /// <summary>
    /// First 32 hex characters of the SHA-256 of the normalized definition; null when there is no definition.
    /// </summary>
    public static string HashDefinition(string definition)
    {
        var normalized = NormalizeDefinition(definition);

        return normalized == null ? null : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..32];
    }

    /// <summary>
    /// Text gzip-compressed and written as Base64.
    /// </summary>
    public static string Compress(string text)
    {
        using var output = new MemoryStream();

        using (var gzip = new GZipStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
            gzip.Write(Encoding.UTF8.GetBytes(text));

        return Convert.ToBase64String(output.ToArray());
    }

    /// <summary>
    /// The text that <see cref="Compress"/> packed.
    /// </summary>
    public static string Decompress(string base64)
    {
        using var input = new MemoryStream(Convert.FromBase64String(base64));
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var reader = new StreamReader(gzip, Encoding.UTF8);

        return reader.ReadToEnd();
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhiteSpace();
}
