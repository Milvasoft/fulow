using Milvasoft.Fulow.Sdk.Worker.Abstractions;
using Milvasoft.Fulow.Sdk.Worker.Exceptions;
using Milvasoft.Fulow.Sdk.Worker.KeyValue;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SqlWorker.Schema;

/// <summary>
/// What the key/value store holds for a snapshot key: when and of what the snapshot was taken, and the snapshot itself,
/// gzip-compressed and Base64-encoded, or the ref of a file that holds it when it is too large for a value.
/// </summary>
public sealed class StoredSchemaSnapshot
{
    /// <summary>Snapshot format version.</summary>
    public int FormatVersion { get; set; }

    /// <summary>When it was taken (UTC).</summary>
    public DateTime TakenAt { get; set; }

    /// <summary>Fingerprint.</summary>
    public string Fingerprint { get; set; }

    /// <summary>Provider.</summary>
    public string Provider { get; set; }

    /// <summary>Database.</summary>
    public string Database { get; set; }

    /// <summary>The comparable snapshot JSON, gzip-compressed, in Base64. Null when it is in a file.</summary>
    public string Data { get; set; }

    /// <summary>Ref of the file that holds the gzip-compressed snapshot JSON, when it did not fit in a value.</summary>
    public string FileRef { get; set; }
}

/// <summary>
/// A snapshot read back from the store.
/// </summary>
/// <param name="Stored">The stored entry.</param>
/// <param name="Snapshot">The snapshot, or null when it could not be read.</param>
/// <param name="Version">Version of the key/value entry; 0 when there is none.</param>
public sealed record LoadedSchemaSnapshot(StoredSchemaSnapshot Stored, SchemaSnapshot Snapshot, long Version);

/// <summary>
/// Keeps the last snapshot of each snapshot key in the project's key/value store (namespace <see cref="Namespace"/>), so the
/// next run finds it whichever worker instance takes it and after restarts. A snapshot whose compressed form is larger than
/// <see cref="MaxInlineChars"/> goes into a file of the project's file storage and the entry keeps its ref.
/// </summary>
public static partial class SchemaSnapshotStore
{
    /// <summary>Namespace of the entries.</summary>
    public const string Namespace = "schema-snapshots";

    /// <summary>Largest compressed snapshot kept in the entry itself; the store takes values up to 256 KB.</summary>
    public const int MaxInlineChars = 200_000;

    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// A snapshot key as the store accepts it: letters, digits and <c>. _ - : / @</c>, starting with a letter or digit, at most
    /// 200 characters. Other characters become '-'.
    /// </summary>
    public static string NormalizeKey(string key)
    {
        var cleaned = InvalidKeyChars().Replace(key?.Trim() ?? string.Empty, "-").TrimStart('.', '_', '-', ':', '/', '@');

        if (cleaned.Length > 200)
            cleaned = cleaned[..200];

        return cleaned.Length == 0 ? "schema" : cleaned;
    }

    /// <summary>
    /// The default key: the connection name, or the provider and server of a connection string, then the database, then a
    /// short hash of the schema and table patterns when there are any.
    /// </summary>
    public static string DefaultKey(string connectionName, string provider, string server, string database, string patterns)
    {
        var source = string.IsNullOrWhiteSpace(connectionName) ? $"{provider}-{server}" : connectionName;
        var key = $"{source}/{database}";

        if (!string.IsNullOrEmpty(patterns))
            key += "@" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(patterns)))[..8];

        return NormalizeKey(key);
    }

    /// <summary>
    /// The entry for a packed snapshot, without a file: whether it fits is decided by the caller with <see cref="MaxInlineChars"/>.
    /// </summary>
    public static StoredSchemaSnapshot Pack(SchemaSnapshot snapshot, string fingerprint, DateTime takenAt) => new()
    {
        FormatVersion = SchemaNormalizer.FormatVersion,
        TakenAt = takenAt,
        Fingerprint = fingerprint,
        Provider = snapshot.Provider,
        Database = snapshot.Database,
        Data = SchemaNormalizer.Compress(SchemaNormalizer.ToComparableJson(snapshot)),
    };

    /// <summary>
    /// Reads the snapshot of a key. Null when there is none. A stored snapshot that cannot be used (another format version,
    /// a file that has expired) comes back without its snapshot, with a warning.
    /// </summary>
    public static async Task<LoadedSchemaSnapshot> LoadAsync(IJobContext context, string key, List<string> warnings)
    {
        var entry = await Kv(() => context.Kv.GetEntryAsync(key, Namespace, context.CancellationToken));

        if (entry?.Value is null)
            return null;

        StoredSchemaSnapshot stored;

        try
        {
            stored = entry.Value.Deserialize<StoredSchemaSnapshot>(_json);
        }
        catch (JsonException)
        {
            warnings.Add($"The stored snapshot '{key}' is not a schema snapshot; it is replaced.");
            return new LoadedSchemaSnapshot(null, null, entry.Version);
        }

        if (stored == null || stored.FormatVersion != SchemaNormalizer.FormatVersion)
        {
            warnings.Add($"The stored snapshot '{key}' has format version {stored?.FormatVersion}; this worker writes {SchemaNormalizer.FormatVersion}. It is replaced and not compared.");
            return new LoadedSchemaSnapshot(stored, null, entry.Version);
        }

        try
        {
            string json;

            if (stored.Data != null)
            {
                json = SchemaNormalizer.Decompress(stored.Data);
            }
            else
            {
                await using var file = await context.Files.DownloadAsync(stored.FileRef, context.CancellationToken);
                using var buffer = new MemoryStream();
                await file.CopyToAsync(buffer, context.CancellationToken);
                json = SchemaNormalizer.Decompress(Convert.ToBase64String(buffer.ToArray()));
            }

            return new LoadedSchemaSnapshot(stored, SchemaNormalizer.Normalize(SchemaNormalizer.FromJson(json)), entry.Version);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            warnings.Add($"The stored snapshot '{key}' could not be read ({ex.Message}); this run counts as the first.");
            return new LoadedSchemaSnapshot(stored, null, entry.Version);
        }
    }

    /// <summary>
    /// Stores the snapshot as the one the next run compares with, only while the entry is still at <paramref name="expectedVersion"/>
    /// (0: only while there is none), so that two runs of the same key at the same time do not overwrite each other. Returns
    /// where it went: "kv" or "file", or null when another run stored one meanwhile.
    /// </summary>
    public static async Task<string> SaveAsync(IJobContext context, string key, SchemaSnapshot snapshot, string fingerprint, DateTime takenAt, long expectedVersion, List<string> warnings)
    {
        var stored = Pack(snapshot, fingerprint, takenAt);
        var storedAs = "kv";

        if (stored.Data.Length > MaxInlineChars)
        {
            if (!context.Files.IsAvailable)
                throw new PermanentJobException($"The snapshot is {stored.Data.Length / 1024} KB compressed, more than the key/value store holds, and this worker has no file storage (Worker:Files). Narrow it with IncludeSchemas or ExcludeTables, or set up files.");

            using var content = new MemoryStream(Convert.FromBase64String(stored.Data));
            var file = await context.Files.UploadAsync(content, $"{NormalizeKey(key).Replace('/', '_').Replace(':', '_')}.schema.json.gz", "application/gzip",
                                                       new FileUploadOptions { RetentionDays = 0 }, context.CancellationToken);

            stored.Data = null;
            stored.FileRef = file.Ref;
            storedAs = "file";
        }

        try
        {
            await Kv(() => context.Kv.SetAsync(key, stored, expectedVersion: expectedVersion, @namespace: Namespace, cancellationToken: context.CancellationToken));
        }
        catch (KvVersionConflictException)
        {
            warnings.Add($"Another run stored a snapshot under '{key}' while this one ran; that one is kept.");
            return null;
        }

        return storedAs;
    }

    /// <summary>
    /// The snapshot of a job's CompareTo: a job result (its snapshot), a snapshot, a stored entry, or any of them as JSON text.
    /// </summary>
    public static (SchemaSnapshot Snapshot, DateTime? TakenAt) ReadCompareTo(JsonElement? compareTo)
    {
        if (compareTo is not { } element || element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return (null, null);

        try
        {
            if (element.ValueKind == JsonValueKind.String)
            {
                var text = element.GetString();

                if (string.IsNullOrWhiteSpace(text))
                    return (null, null);

                using var document = JsonDocument.Parse(text);
                return ReadCompareTo(document.RootElement.Clone());
            }

            if (element.ValueKind != JsonValueKind.Object)
                throw new JsonException("it is not a JSON object");

            DateTime? takenAt = Property(element, "takenAt") is { ValueKind: JsonValueKind.String } t && t.TryGetDateTime(out var at) ? at.ToUniversalTime() : null;
            SchemaSnapshot snapshot;

            if (Property(element, "snapshot") is { ValueKind: JsonValueKind.Object } inner)
                snapshot = SchemaNormalizer.FromJson(inner);
            else if (Property(element, "data") is { ValueKind: JsonValueKind.String } data)
                snapshot = SchemaNormalizer.FromJson(SchemaNormalizer.Decompress(data.GetString()));
            else if (Property(element, "schemas") is { ValueKind: JsonValueKind.Array })
                snapshot = SchemaNormalizer.FromJson(element);
            else
                throw new JsonException("it holds no snapshot; give a result of this job run with IncludeSnapshot, or its snapshot");

            if (snapshot.FormatVersion != SchemaNormalizer.FormatVersion)
                throw new JsonException($"its format version is {snapshot.FormatVersion}, this worker reads {SchemaNormalizer.FormatVersion}");

            return (SchemaNormalizer.Normalize(snapshot), takenAt);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidDataException)
        {
            throw new PermanentJobException($"CompareTo cannot be used: {ex.Message}.", ex);
        }
    }

    private static JsonElement? Property(JsonElement element, string name)
    {
        foreach (var property in element.EnumerateObject())
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                return property.Value;

        return null;
    }

    /// <summary>The end of the message when the store cannot be used; a job with Save off leaves it out of its warning.</summary>
    public const string WithoutStore = "To run without the store, turn Save off.";

    /// <summary>
    /// Runs a call of the key/value store. A store the worker cannot use at all (no API address or key, or a key without the
    /// permission) fails the job without retries; a store that is down fails it with retries.
    /// </summary>
    private static async Task<T> Kv<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (FulowKvException ex) when (ex is not KvVersionConflictException && (ex.StatusCode is null && ex.InnerException is null || ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.BadRequest))
        {
            // A key without the permission is the usual case: the worker's own transport key, which only connects workers.
            var fix = ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                ? "Its API key lacks the permission: in Fulow, give that key (the worker's Worker:Kv:ApiKey, else its Http or Grpc key) the permissions KvStoreManagement.List and KvStoreManagement.Update, or give the worker another key that has them as Worker:Kv:ApiKey."
                : "Give the worker Worker:Kv:ApiBaseUrl and Worker:Kv:ApiKey, an API key of the project with the permissions KvStoreManagement.List and KvStoreManagement.Update.";

            throw new PermanentJobException($"The previous snapshot is kept in the project's key/value store, which this worker cannot use: {ex.Message} {fix} {WithoutStore}", ex);
        }
    }

    [GeneratedRegex(@"[^A-Za-z0-9._:/@-]")]
    private static partial Regex InvalidKeyChars();
}
