using Microsoft.EntityFrameworkCore;
using Milvasoft.DataAccess.EfCore.Bulk;
using Fulow.Application.Interfaces.Coordination;
using Milvasoft.Components.Rest.Enums;
using Milvasoft.Components.Rest.Request;
using System.Linq.Expressions;
using System.Text.Json;

namespace Fulow.Application.Features.ScheduledJobs;

/// <summary>
/// Search and count logic shared by the paged and cursor based occurrence lists.
/// </summary>
internal static class JobOccurrenceListSearch
{
    /// <summary>
    /// Matches of a search are counted up to this many.
    /// </summary>
    public const int SearchCountCap = 100_000;

    // More names than this are matched row by row: a list this long would no longer be the faster way.
    private const int _maxNames = 1_000;

    // The table holds millions of rows and few different names. This steps from one name to the next in the index on
    // JobName, one lookup per name, instead of reading the rows.
    private const string _matchingNamesSql = """
        WITH RECURSIVE names AS (
            (SELECT "JobName" FROM "JobOccurrences" WHERE "JobName" IS NOT NULL ORDER BY "JobName" LIMIT 1)
            UNION ALL
            SELECT (SELECT o."JobName" FROM "JobOccurrences" o WHERE o."JobName" > n."JobName" ORDER BY o."JobName" LIMIT 1)
            FROM names n WHERE n."JobName" IS NOT NULL
        )
        SELECT "JobName" AS "Value" FROM names WHERE "JobName" ILIKE {0} ESCAPE {1} LIMIT {2}
        """;

    /// <summary>
    /// Builds the search predicate for a term. A job name search first finds the names that match and then the rows with
    /// those names: comparing the text of every row took seconds once there were millions of them.
    /// </summary>
    public static async Task<Expression<Func<JobOccurrence, bool>>> BuildPredicateAsync(IMilvaBulkDbContextBase context, string searchTerm, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(searchTerm) || Guid.TryParse(searchTerm, out _))
            return BuildPredicate(searchTerm);

        var names = await context.Database
                                 .SqlQueryRaw<string>(_matchingNamesSql, searchTerm.ToContainsPattern(), FulowExtensions.LikeEscapeCharacter, _maxNames + 1)
                                 .ToListAsync(cancellationToken);

        return names.Count > _maxNames ? BuildPredicate(searchTerm) : c => names.Contains(c.JobName);
    }

    /// <summary>
    /// Counts up to <see cref="SearchCountCap"/> rows when there is a search term, all of them otherwise.
    /// </summary>
    public static Task<int> CountAsync(IQueryable<JobOccurrence> filtered, string searchTerm, CancellationToken cancellationToken)
        => string.IsNullOrWhiteSpace(searchTerm) ? filtered.CountAsync(cancellationToken) : filtered.OrderBy(o => 0).Take(SearchCountCap).CountAsync(cancellationToken);

    /// <summary>
    /// Builds the search predicate: an exact id match for a guid, otherwise a job name search.
    /// </summary>
    public static Expression<Func<JobOccurrence, bool>> BuildPredicate(string searchTerm)
    {
        if (string.IsNullOrWhiteSpace(searchTerm))
            return _ => true;

        if (Guid.TryParse(searchTerm, out var guid))
            return c => c.Id == guid;

        var pattern = searchTerm.ToContainsPattern();

        return c => EF.Functions.ILike(c.JobName, pattern, FulowExtensions.LikeEscapeCharacter);
    }

    /// <summary>
    /// Returns the total from the Redis counters when they answer exactly this query, or null when the database has
    /// to count. The counters only know the grand total and a total per status.
    /// </summary>
    /// <remarks>
    /// The counters cover every project, so they are used only while the project filter is bypassed (projects disabled).
    /// </remarks>
    public static async Task<int?> GetCountFromStatsAsync(FilterRequest filtering, string searchTerm, IStatsStore statsService, CancellationToken cancellationToken, IProjectContext projectContext = null)
    {
        if (!string.IsNullOrWhiteSpace(searchTerm) || projectContext?.BypassFilter == false)
            return null;

        var criterias = filtering?.Criterias ?? [];

        string counterName;

        if (criterias.Count == 0)
            counterName = "Total";
        else if (criterias.Count == 1 && criterias[0].FilterBy == nameof(JobOccurrence.Status) && criterias[0].Type == FilterType.EqualTo)
            counterName = Enum.GetName(ConvertValue<JobOccurrenceStatus>(criterias[0].Value));
        else
            return null;

        if (counterName is null)
            return null;

        var stats = await statsService.GetStatisticsAsync(cancellationToken);

        return stats.GetValueOrDefault(counterName, 0).ToSaturatedInt();
    }

    private static TActualType ConvertValue<TActualType>(object value)
    {
        try
        {
            if (value is TActualType typedValue)
                return typedValue;

            if (value is JsonElement jsonElement)
                return jsonElement.Deserialize<TActualType>();

            return (TActualType)Convert.ChangeType(value, typeof(TActualType));
        }
        catch
        {
            return default;
        }
    }
}
