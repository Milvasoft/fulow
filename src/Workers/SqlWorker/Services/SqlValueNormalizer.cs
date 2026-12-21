using System.Collections;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace SqlWorker.Services;

/// <summary>
/// Turns values read from a database into values JSON can hold. Drivers return their own types for some columns (DuckDB and
/// ClickHouse big integers, ClickHouse decimals, DuckDB dates, IP addresses); those become numbers where they fit and text
/// otherwise, so that a result never fails to serialize.
/// </summary>
public static class SqlValueNormalizer
{
    /// <summary>
    /// A row as column name to JSON-safe value. Accepts Dapper's rows and any dictionary.
    /// </summary>
    public static Dictionary<string, object> NormalizeRow(object row)
    {
        var result = new Dictionary<string, object>(StringComparer.Ordinal);

        switch (row)
        {
            case IDictionary<string, object> generic:
                foreach (var (key, value) in generic)
                    result[key] = Normalize(value);
                break;

            case IDictionary plain:
                foreach (DictionaryEntry entry in plain)
                    result[Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? string.Empty] = Normalize(entry.Value);
                break;
        }

        return result;
    }

    /// <summary>
    /// A JSON-safe form of a value.
    /// </summary>
    public static object Normalize(object value, int depth = 0)
    {
        switch (value)
        {
            case null or DBNull:
                return null;

            case string or bool or char or Guid or DateTime or DateTimeOffset or DateOnly or TimeOnly or TimeSpan or byte[] or JsonElement:
                return value;

            case byte or sbyte or short or ushort or int or uint or long or float or double or decimal:
                return value;

            case ulong u:
                return u <= long.MaxValue ? (long)u : u.ToString(CultureInfo.InvariantCulture);

            case BigInteger big:
                return big >= long.MinValue && big <= long.MaxValue ? (long)big : big.ToString(CultureInfo.InvariantCulture);

            case Int128 i128:
                return i128 >= long.MinValue && i128 <= long.MaxValue ? (long)i128 : i128.ToString(CultureInfo.InvariantCulture);

            case UInt128 u128:
                return u128 <= long.MaxValue ? (long)u128 : u128.ToString(CultureInfo.InvariantCulture);

            case Half half:
                return (double)half;

            case Enum e:
                return e.ToString();
        }

        if (depth > 16)
            return Convert.ToString(value, CultureInfo.InvariantCulture);

        switch (value)
        {
            case IDictionary<string, object> generic:
                return generic.ToDictionary(p => p.Key, p => Normalize(p.Value, depth + 1), StringComparer.Ordinal);

            case IDictionary plain:
            {
                var map = new Dictionary<string, object>(StringComparer.Ordinal);

                foreach (DictionaryEntry entry in plain)
                    map[Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? string.Empty] = Normalize(entry.Value, depth + 1);

                return map;
            }

            case ITuple tuple:
            {
                var items = new List<object>(tuple.Length);

                for (var i = 0; i < tuple.Length; i++)
                    items.Add(Normalize(tuple[i], depth + 1));

                return items;
            }

            case IEnumerable sequence:
                return sequence.Cast<object>().Select(item => Normalize(item, depth + 1)).ToList();
        }

        // A driver's own type: its text form is what a person would read (a decimal of ClickHouse, an IP address, a DuckDB date).
        return Convert.ToString(value, CultureInfo.InvariantCulture);
    }
}
