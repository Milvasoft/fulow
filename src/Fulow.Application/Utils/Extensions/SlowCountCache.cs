using Microsoft.Extensions.Caching.Memory;
using System.Diagnostics;

namespace Fulow.Application.Utils.Extensions;

/// <summary>
/// Remembers the total of a list for a few seconds, but only when counting it was slow.
/// </summary>
/// <remarks>
/// A list page counts every row that matches. On a small table that is free and the total is always exact. On a large
/// one the count is most of what the page costs, and a total that is a few seconds old serves as well.
/// </remarks>
public static class SlowCountCache
{
    /// <summary>
    /// A count that took at least this long is remembered.
    /// </summary>
    public static readonly TimeSpan SlowAfter = TimeSpan.FromMilliseconds(20);

    /// <summary>
    /// How long it is remembered.
    /// </summary>
    public static readonly TimeSpan KeepFor = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Returns the remembered count of <paramref name="key"/>, or counts.
    /// </summary>
    /// <param name="cache"></param>
    /// <param name="key">Everything the count depends on, the project included.</param>
    /// <param name="count"></param>
    public static async Task<int> CountAsync(this IMemoryCache cache, object key, Func<Task<int>> count)
    {
        if (cache.TryGetValue(key, out int remembered))
            return remembered;

        var started = Stopwatch.GetTimestamp();

        var total = await count();

        if (Stopwatch.GetElapsedTime(started) >= SlowAfter)
            cache.Set(key, total, KeepFor);

        return total;
    }
}
