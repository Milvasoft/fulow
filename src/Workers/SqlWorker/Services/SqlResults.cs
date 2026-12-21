using System.Text.Json;
using System.Text.Json.Serialization;

namespace SqlWorker.Services;

/// <summary>
/// Collects the rows of a Reader job up to its row limit and its approximate size limit.
/// </summary>
/// <param name="maxRows">Most rows kept; 0 = no limit.</param>
/// <param name="maxResultBytes">Approximate most bytes of the rows as JSON; 0 = no limit.</param>
public sealed class SqlRowCollector(int maxRows, long maxResultBytes)
{
    private long _bytes;

    /// <summary>The rows kept.</summary>
    public List<Dictionary<string, object>> Rows { get; } = [];

    /// <summary>Whether rows were left out.</summary>
    public bool Truncated { get; private set; }

    /// <summary>
    /// Adds a row (normalized to JSON-safe values). Returns false when the row was not kept and reading should stop.
    /// </summary>
    public bool Add(object row)
    {
        if (maxRows > 0 && Rows.Count >= maxRows)
        {
            Truncated = true;
            return false;
        }

        var normalized = row as Dictionary<string, object> ?? SqlValueNormalizer.NormalizeRow(row);

        if (maxResultBytes > 0)
        {
            _bytes += JsonSerializer.SerializeToUtf8Bytes(normalized, SqlResults.JsonOptions).Length + 1;

            if (_bytes > maxResultBytes)
            {
                Truncated = true;
                return false;
            }
        }

        Rows.Add(normalized);

        return true;
    }

    /// <summary>
    /// Marks the result as cut short by the database (for example a server-side row limit).
    /// </summary>
    public void MarkTruncated() => Truncated = true;
}

/// <summary>
/// The JSON result of a SQL job, the same for every database.
/// </summary>
public static class SqlResults
{
    /// <summary>
    /// How results are written.
    /// </summary>
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };

    /// <summary>
    /// Result of a NonQuery job.
    /// </summary>
    public static string NonQuery(long affectedRows) => JsonSerializer.Serialize(new
    {
        QueryType = "NonQuery",
        AffectedRows = affectedRows,
        Success = true
    }, JsonOptions);

    /// <summary>
    /// Result of a Scalar job.
    /// </summary>
    public static string Scalar(object value) => JsonSerializer.Serialize(new
    {
        QueryType = "Scalar",
        Value = SqlValueNormalizer.Normalize(value),
        Success = true
    }, JsonOptions);

    /// <summary>
    /// Result of a Reader job.
    /// </summary>
    public static string Reader(SqlRowCollector rows) => JsonSerializer.Serialize(new
    {
        QueryType = "Reader",
        RowCount = rows.Rows.Count,
        Data = rows.Rows,
        Truncated = rows.Truncated ? true : (bool?)null,
        Success = true
    }, JsonOptions);
}
