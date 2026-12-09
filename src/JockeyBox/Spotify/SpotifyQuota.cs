using System.Globalization;
using System.Net.Http;
using JockeyBox.Tools;

namespace JockeyBox.Spotify;

/// <summary>
/// Process-wide memory of a Spotify 429 whose <c>Retry-After</c> is too long to
/// wait out (a 24-hour Web API quota answered with ~14 hours, for example).
///
/// <para><b>Why a gate instead of a retry.</b> The client used to clamp every
/// <c>Retry-After</c> to 10 s, retry twice into the same wall and then give up -
/// three requests per call, all refused, and the log never showed the real
/// reset. A long value is not a rate limit to ride out; it means the endpoint
/// group is unavailable until then. Recording that once lets every later caller
/// short-circuit with a local check: no HTTP, no retry pair, no repeated WARN.</para>
///
/// <para>Values at or below <see cref="MaxRetryDelay"/> stay ordinary rate
/// limits and are still waited out by the caller.</para>
/// </summary>
public static class SpotifyQuota
{
    /// <summary>The Web API endpoint group Spotify answers 429/quota for.</summary>
    public const string WebApi = "web-api";

    /// <summary>Longest wait a caller will still perform; anything longer blocks the group.</summary>
    public static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan DefaultRetryDelay = TimeSpan.FromSeconds(1);

    private static readonly object Gate = new();
    private static readonly Dictionary<string, DateTimeOffset> Blocked = new(StringComparer.Ordinal);

    /// <summary>
    /// True while <paramref name="group"/> is blocked, with the local reset time.
    /// Clears an expired block as a side effect, so the next trip warns again.
    /// </summary>
    public static bool TryGetBlocked(string group, out DateTimeOffset until)
    {
        lock (Gate)
        {
            if (Blocked.TryGetValue(group, out until) && until > DateTimeOffset.Now)
                return true;

            Blocked.Remove(group);
            until = default;
            return false;
        }
    }

    /// <summary>
    /// Record that <paramref name="group"/> is unavailable for
    /// <paramref name="retryAfter"/>. Logs the real value once per window, at
    /// WARN, with the local reset time; a second 429 inside the same window
    /// extends the block silently. Returns the reset instant.
    /// </summary>
    public static DateTimeOffset Trip(string group, TimeSpan retryAfter)
    {
        if (retryAfter < TimeSpan.Zero) retryAfter = TimeSpan.Zero;

        var now = DateTimeOffset.Now;
        var until = now + retryAfter;
        var warn = false;

        lock (Gate)
        {
            if (!Blocked.TryGetValue(group, out var existing) || existing <= now)
            {
                Blocked[group] = until;
                warn = true;
            }
            else if (until > existing)
            {
                // Same window: extend the block, but do not repeat the warning.
                Blocked[group] = until;
            }
        }

        if (warn)
        {
            Log.Warn(
                "Spotify quota exhausted; retry after " +
                $"{retryAfter.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)} s " +
                $"(resets {FormatLocal(until)} local)");
        }

        return until;
    }

    /// <summary>The true <c>Retry-After</c> value, uncapped; the caller decides whether to wait.</summary>
    public static TimeSpan ReadRetryAfter(HttpResponseMessage response)
    {
        var retryAfter = response.Headers.RetryAfter;

        if (retryAfter?.Delta is { } delta) return delta;
        if (retryAfter?.Date is { } date) return date - DateTimeOffset.UtcNow;
        return DefaultRetryDelay;
    }

    /// <summary>Tab wording for a blocked group: <c>Spotify quota reached — resets at …</c>.</summary>
    public static string ResetText(DateTimeOffset until) =>
        $"Spotify quota reached \u2014 resets at {FormatLocal(until)}";

    /// <summary>Local wall-clock stamp used in the log line and the tab.</summary>
    public static string FormatLocal(DateTimeOffset until) =>
        until.LocalDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    /// <summary>Clear every block and warning. Tests only.</summary>
    public static void Reset()
    {
        lock (Gate)
        {
            Blocked.Clear();
        }
    }
}
