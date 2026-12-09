using System.Net;
using System.Net.Http;
using JockeyBox.Spotify;

namespace JockeyBox.Lyrics;

/// <summary>
/// Shared Spotify 429 handling for the lyric providers. A rate limit used to
/// read as "no match" here, so the chain kept calling Spotify on every track
/// change and the log never said why. This records a named reason once per
/// quota window and lets the chain skip Spotify while the block is active,
/// using the same <see cref="SpotifyQuota"/> gate as the Web API client.
/// </summary>
internal static class SpotifyRateLimit
{
    /// <summary>
    /// True while a quota block is active: note the reason (once per window) and
    /// let the caller return null without any HTTP.
    /// </summary>
    public static bool Blocked(string providerId, string providerName)
    {
        if (!SpotifyQuota.TryGetBlocked(SpotifyQuota.WebApi, out var until)) return false;

        NoteWindow(providerId, until,
            $"{providerName} skipped: {SpotifyQuota.ResetText(until)}.");
        return true;
    }

    /// <summary>
    /// Inspect a response for a 429. Returns true when the caller must stop.
    /// A long Retry-After trips the shared gate (logged once by
    /// <see cref="SpotifyQuota.Trip"/>); a short one is only noted here.
    /// </summary>
    public static bool Check(string providerId, string providerName, HttpResponseMessage response)
    {
        if (response.StatusCode != HttpStatusCode.TooManyRequests) return false;

        var retryAfter = SpotifyQuota.ReadRetryAfter(response);
        var longBlock = retryAfter > SpotifyQuota.MaxRetryDelay;
        var until = longBlock
            ? SpotifyQuota.Trip(SpotifyQuota.WebApi, retryAfter)
            : DateTimeOffset.Now + retryAfter;

        LyricsTrace.Note(providerId, longBlock
            ? $"429 quota (retry after {retryAfter.TotalSeconds:0} s)"
            : $"429 rate limited (retry after {retryAfter.TotalSeconds:0} s)");

        NoteWindow(providerId, until,
            $"{providerName}: Spotify 429, retry after {retryAfter.TotalSeconds:0} s " +
            $"(resets {SpotifyQuota.FormatLocal(until)} local).");
        return true;
    }

    /// <summary>One line per provider per reset window, not per track change.</summary>
    private static void NoteWindow(string providerId, DateTimeOffset until, string message) =>
        ProviderLog.WarnOnce($"{providerId}|spotify-quota|{until.UtcTicks}", message);
}
