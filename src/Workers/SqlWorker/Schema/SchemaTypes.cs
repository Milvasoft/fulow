using System.Globalization;
using System.Text.RegularExpressions;

namespace SqlWorker.Schema;

/// <summary>
/// Whether a column type change can lose data or refuse values that fit before: a narrowing. Knows the common widenings
/// (int to bigint, varchar(50) to varchar(100) or text, numeric(10,2) to numeric(12,2), real to double); any other change of
/// type counts as narrowing, so an unknown change is reported as breaking rather than missed.
/// </summary>
public static partial class SchemaTypes
{
    private static readonly Dictionary<string, int> _integerRank = new(StringComparer.Ordinal)
    {
        ["bit"] = 0, ["boolean"] = 0, ["bool"] = 0,
        ["tinyint"] = 1,
        ["smallint"] = 2, ["int2"] = 2,
        ["mediumint"] = 3,
        ["int"] = 4, ["integer"] = 4, ["int4"] = 4, ["serial"] = 4,
        ["bigint"] = 5, ["int8"] = 5, ["bigserial"] = 5,
    };

    private static readonly Dictionary<string, int> _floatRank = new(StringComparer.Ordinal)
    {
        ["real"] = 1, ["float4"] = 1,
        ["float"] = 2, ["float8"] = 2, ["double"] = 2, ["double precision"] = 2,
    };

    private static readonly HashSet<string> _exact = new(StringComparer.Ordinal) { "decimal", "numeric", "number", "money", "smallmoney" };

    // Strings with a length, and whether they hold Unicode (SQL Server's n-types; elsewhere every string does).
    private static readonly Dictionary<string, bool> _boundedText = new(StringComparer.Ordinal)
    {
        ["char"] = false, ["varchar"] = false, ["character"] = true, ["character varying"] = true, ["bpchar"] = true,
        ["nchar"] = true, ["nvarchar"] = true, ["varchar2"] = true, ["nvarchar2"] = true,
    };

    // Strings without a length, by how much they hold.
    private static readonly Dictionary<string, (long Max, bool Unicode)> _unboundedText = new(StringComparer.Ordinal)
    {
        ["tinytext"] = (255, true), ["text"] = (long.MaxValue, true), ["mediumtext"] = (long.MaxValue, true), ["longtext"] = (long.MaxValue, true),
        ["ntext"] = (long.MaxValue, true), ["citext"] = (long.MaxValue, true), ["clob"] = (long.MaxValue, true), ["nclob"] = (long.MaxValue, true),
    };

    /// <summary>
    /// Whether changing a column from <paramref name="before"/> to <paramref name="after"/> narrows it.
    /// </summary>
    public static bool IsNarrowing(string before, string after)
    {
        if (string.Equals(before, after, StringComparison.OrdinalIgnoreCase))
            return false;

        if (string.IsNullOrWhiteSpace(before) || string.IsNullOrWhiteSpace(after))
            return true;

        var b = Parse(before);
        var a = Parse(after);

        // Integers: the display width of MySQL's int(11) is not a size, so the arguments do not count.
        if (_integerRank.TryGetValue(b.Base, out var bRank) && _integerRank.TryGetValue(a.Base, out var aRank))
        {
            if (b.Unsigned && !a.Unsigned)
                return aRank <= bRank;

            if (!b.Unsigned && a.Unsigned)
                return true;

            return aRank < bRank;
        }

        if (_integerRank.TryGetValue(b.Base, out bRank) && bRank > 0 && (_exact.Contains(a.Base) || _floatRank.ContainsKey(a.Base)))
            return _exact.Contains(a.Base) && a.Args.Count > 0 && IntegerDigits(a) < IntegerDigitsOf(bRank);

        if (_floatRank.TryGetValue(b.Base, out bRank) && _floatRank.TryGetValue(a.Base, out aRank))
            return aRank < bRank;

        if (_exact.Contains(b.Base) && _exact.Contains(a.Base) && (b.Base == a.Base || (b.Base is "decimal" or "numeric" && a.Base is "decimal" or "numeric")))
        {
            // numeric without arguments holds any value
            if (a.Args.Count == 0)
                return false;

            if (b.Args.Count == 0)
                return true;

            return IntegerDigits(a) < IntegerDigits(b) || Scale(a) < Scale(b);
        }

        var bText = TextLimit(b);
        var aText = TextLimit(a);

        if (bText is { } bt && aText is { } at)
            return at.Max < bt.Max || (bt.Unicode && !at.Unicode);

        // MySQL enum and set: a value that is no longer allowed
        if (b.Base == a.Base && b.Base is "enum" or "set")
            return b.Args.Except(a.Args, StringComparer.Ordinal).Any();

        // Same type with other arguments: datetime2(7) to datetime2(3), varbinary(100) to varbinary(50)
        if (b.Base == a.Base)
            return ArgsNarrower(b, a);

        return true;
    }

    private sealed record ParsedType(string Base, List<string> Args, bool Unsigned);

    private static ParsedType Parse(string type)
    {
        var text = type.Trim().ToLowerInvariant();
        var unsigned = text.Contains(" unsigned");
        text = text.Replace(" unsigned", string.Empty).Replace(" zerofill", string.Empty).Trim();

        var match = TypePattern().Match(text);

        if (!match.Success)
            return new ParsedType(text, [], unsigned);

        // "timestamp(3) without time zone": the words after the arguments belong to the name
        var name = (match.Groups["name"].Value.Trim() + " " + match.Groups["rest"].Value.Trim()).Trim();
        var args = match.Groups["args"].Success ? match.Groups["args"].Value.Split(',').Select(a => a.Trim()).ToList() : [];

        return new ParsedType(name, args, unsigned);
    }

    private static (long Max, bool Unicode)? TextLimit(ParsedType type)
    {
        if (_unboundedText.TryGetValue(type.Base, out var unbounded))
            return unbounded;

        if (!_boundedText.TryGetValue(type.Base, out var unicode))
            return null;

        if (type.Args.Count == 0)
            return (type.Base is "varchar" or "character varying" or "nvarchar" ? long.MaxValue : 1, unicode);

        return (Number(type.Args[0]) ?? long.MaxValue, unicode);
    }

    private static bool ArgsNarrower(ParsedType before, ParsedType after)
    {
        for (var i = 0; i < Math.Max(before.Args.Count, after.Args.Count); i++)
        {
            var b = i < before.Args.Count ? Number(before.Args[i]) ?? long.MaxValue : long.MaxValue;
            var a = i < after.Args.Count ? Number(after.Args[i]) ?? long.MaxValue : long.MaxValue;

            if (a < b)
                return true;
        }

        return false;
    }

    private static long IntegerDigits(ParsedType type) => (type.Args.Count > 0 ? Number(type.Args[0]) ?? 38 : 38) - Scale(type);

    private static long Scale(ParsedType type) => type.Args.Count > 1 ? Number(type.Args[1]) ?? 0 : 0;

    private static long IntegerDigitsOf(int rank) => rank switch { 1 => 3, 2 => 5, 3 => 8, 4 => 10, _ => 19 };

    // "max" (SQL Server) and other words count as no limit
    private static long? Number(string text) => long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n >= 0 ? n : null;

    [GeneratedRegex(@"^(?<name>[a-z_][a-z0-9_ ]*)(\((?<args>[^)]*)\))?\s*(?<rest>[a-z ]*)$")]
    private static partial Regex TypePattern();
}
