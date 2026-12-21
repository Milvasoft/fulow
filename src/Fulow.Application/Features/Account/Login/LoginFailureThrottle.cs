using System.Collections.Concurrent;

namespace Fulow.Application.Features.Account.Login;

/// <summary>
/// Slows down password guessing against accounts that cannot be locked out, such as the root user: after
/// <see cref="MaxFailures"/> wrong passwords within <see cref="Window"/> the account takes no password until the window
/// has passed. Kept per API instance, in memory; the per-client rate limit applies on top.
/// </summary>
public static class LoginFailureThrottle
{
    /// <summary>Wrong passwords allowed in a window.</summary>
    public const int MaxFailures = 10;

    /// <summary>The window the failures are counted in.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);

    private static readonly ConcurrentDictionary<string, (int Count, DateTime Since)> _failures = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether the account takes passwords at <paramref name="now"/>.</summary>
    public static bool IsBlocked(string userName, DateTime now)
        => _failures.TryGetValue(userName, out var entry) && now - entry.Since < Window && entry.Count >= MaxFailures;

    /// <summary>Counts a wrong password.</summary>
    public static void Fail(string userName, DateTime now)
        => _failures.AddOrUpdate(userName, _ => (1, now), (_, e) => now - e.Since >= Window ? (1, now) : (e.Count + 1, e.Since));

    /// <summary>Forgets the failures after a right password.</summary>
    public static void Succeed(string userName) => _failures.TryRemove(userName, out _);
}
