using Milvasoft.Fulow.Sdk.Worker.Exceptions;
using SqlWorker.Options;
using System.Text;
using System.Text.RegularExpressions;

namespace SqlWorker.Services;

/// <summary>
/// A parameter as the database receives it.
/// </summary>
/// <param name="Name">Name the driver binds it by (for <see cref="SqlParameterStyle.Positional"/>: 1, 2, ...).</param>
/// <param name="Value">The value, already converted from JSON.</param>
/// <param name="TypeName">The database type where the placeholder names one (ClickHouse, Databricks), otherwise null.</param>
public sealed record SqlBoundParameter(string Name, object Value, string TypeName = null);

/// <summary>
/// A query with its placeholders written the way the database expects them.
/// </summary>
public sealed record SqlRewrittenQuery(string Sql, IReadOnlyList<SqlBoundParameter> Parameters);

/// <summary>
/// Jobs write parameters as <c>@name</c> for every database. This turns them into the placeholders of databases that use another
/// form (<c>?</c>, <c>$name</c>, <c>{name:Type}</c>, <c>:name</c>). Strings, quoted identifiers and comments are left alone, and so
/// is any <c>@word</c> that is not one of the job's parameters (a Snowflake stage such as <c>@my_stage</c>, a T-SQL
/// <c>@@ROWCOUNT</c>).
/// </summary>
public static partial class SqlParameterRewriter
{
    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant)]
    private static partial Regex NameRegex();

    /// <summary>
    /// Rewrites <paramref name="sql"/> for <paramref name="provider"/>. Parameters the query does not use are dropped for the databases
    /// whose placeholders are rewritten; for the others every parameter is passed, as before.
    /// </summary>
    public static SqlRewrittenQuery Rewrite(string sql, SqlProviderType provider, IReadOnlyDictionary<string, object> parameters)
    {
        sql ??= string.Empty;
        parameters ??= new Dictionary<string, object>();

        var style = SqlProviders.ParameterStyle(provider);

        if (style == SqlParameterStyle.AtName)
            return new SqlRewrittenQuery(sql, [.. parameters.Select(p => new SqlBoundParameter(p.Key, p.Value))]);

        var byName = new Dictionary<string, KeyValuePair<string, object>>(StringComparer.OrdinalIgnoreCase);

        foreach (var parameter in parameters)
        {
            var name = parameter.Key?.TrimStart('@', ':', '$') ?? string.Empty;

            if (!NameRegex().IsMatch(name))
                throw new PermanentJobException($"Parameter name '{parameter.Key}' is not a plain name (letters, digits and _).");

            byName[name] = new KeyValuePair<string, object>(name, parameter.Value);
        }

        var dialect = SqlProviders.GuardDialect(provider);
        // DuckDB strings are standard: a backslash is just a character. Snowflake, BigQuery, ClickHouse and Databricks escape with it.
        var backslashEscapes = provider != SqlProviderType.DuckDb;
        var result = new StringBuilder(sql.Length);
        var bound = new List<SqlBoundParameter>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var i = 0;

        while (i < sql.Length)
        {
            var c = sql[i];
            var next = i + 1 < sql.Length ? sql[i + 1] : '\0';
            var skipTo = SkipNonCode(sql, i, dialect, backslashEscapes);

            if (skipTo > i)
            {
                result.Append(sql, i, skipTo - i);
                i = skipTo;
                continue;
            }

            if (c == '@' && next != '@' && (i == 0 || !IsIdentifierChar(sql[i - 1]) && sql[i - 1] != '@'))
            {
                var end = i + 1;

                while (end < sql.Length && IsIdentifierChar(sql[end]))
                    end++;

                var name = sql[(i + 1)..end];

                if (name.Length > 0 && byName.TryGetValue(name, out var parameter))
                {
                    result.Append(Placeholder(style, parameter.Key, parameter.Value, bound, seen));
                    i = end;
                    continue;
                }
            }

            result.Append(c);
            i++;
        }

        return new SqlRewrittenQuery(result.ToString(), bound);
    }

    private static string Placeholder(SqlParameterStyle style, string name, object value, List<SqlBoundParameter> bound, HashSet<string> seen)
    {
        switch (style)
        {
            case SqlParameterStyle.Positional:
                bound.Add(new SqlBoundParameter((bound.Count + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), value));
                return "?";

            case SqlParameterStyle.DollarName:
                if (seen.Add(name))
                    bound.Add(new SqlBoundParameter(name, value));

                return "$" + name;

            case SqlParameterStyle.ClickHouseTyped:
                var clickHouseType = ClickHouseTypeOf(value);

                if (seen.Add(name))
                    bound.Add(new SqlBoundParameter(name, value, clickHouseType));

                return $"{{{name}:{clickHouseType}}}";

            case SqlParameterStyle.ColonName:
                if (seen.Add(name))
                    bound.Add(new SqlBoundParameter(name, value, DatabricksTypeOf(value)));

                return ":" + name;

            default:
                return "@" + name;
        }
    }

    /// <summary>
    /// ClickHouse type of a value from job data.
    /// </summary>
    public static string ClickHouseTypeOf(object value) => value switch
    {
        null => "Nullable(String)",
        bool => "Bool",
        int or short or byte => "Int32",
        long => "Int64",
        double or float => "Float64",
        decimal => "Decimal(38, 10)",
        DateTime => "DateTime64(3)",
        _ => "String",
    };

    /// <summary>
    /// Databricks SQL type of a value from job data.
    /// </summary>
    public static string DatabricksTypeOf(object value) => value switch
    {
        null => "STRING",
        bool => "BOOLEAN",
        int or short or byte => "INT",
        long => "BIGINT",
        double or float => "DOUBLE",
        decimal => "DECIMAL(38,10)",
        DateTime => "TIMESTAMP",
        _ => "STRING",
    };

    /// <summary>
    /// Index after a string, quoted identifier or comment that starts at <paramref name="start"/>, or <paramref name="start"/>.
    /// </summary>
    private static int SkipNonCode(string sql, int start, SqlProviderType dialect, bool backslashEscapes)
    {
        var c = sql[start];
        var next = start + 1 < sql.Length ? sql[start + 1] : '\0';

        if (c == '-' && next == '-' || c == '#' && dialect == SqlProviderType.MySql)
        {
            var end = sql.IndexOf('\n', start);
            return end < 0 ? sql.Length : end;
        }

        if (c == '/' && next == '*')
        {
            var end = sql.IndexOf("*/", start + 2, StringComparison.Ordinal);
            return end < 0 ? sql.Length : end + 2;
        }

        if (dialect == SqlProviderType.PostgreSql && c == '$' && (start == 0 || !IsIdentifierChar(sql[start - 1])))
        {
            var tagEnd = start + 1;

            while (tagEnd < sql.Length && IsIdentifierChar(sql[tagEnd]) && !char.IsDigit(sql[start + 1]))
                tagEnd++;

            if (tagEnd < sql.Length && sql[tagEnd] == '$' && !(tagEnd > start + 1 && char.IsDigit(sql[start + 1])))
            {
                var tag = sql[start..(tagEnd + 1)];
                var end = sql.IndexOf(tag, tagEnd + 1, StringComparison.Ordinal);
                return end < 0 ? sql.Length : end + tag.Length;
            }

            return start;
        }

        if (c is '\'' or '"' or '`' || c == '[' && dialect == SqlProviderType.SqlServer)
        {
            var close = c == '[' ? ']' : c;
            var escapes = backslashEscapes && dialect != SqlProviderType.SqlServer && c != '`';
            var i = start + 1;

            while (i < sql.Length)
            {
                if (escapes && sql[i] == '\\')
                    i += 2;
                else if (sql[i] != close)
                    i++;
                else if (i + 1 < sql.Length && sql[i + 1] == close)
                    i += 2;
                else
                    return i + 1;
            }

            return sql.Length;
        }

        return start;
    }

    private static bool IsIdentifierChar(char c) => char.IsLetterOrDigit(c) || c is '_' or '$';
}
