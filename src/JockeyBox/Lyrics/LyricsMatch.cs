using System.Text.RegularExpressions;
using JockeyBox.Library;

namespace JockeyBox.Lyrics;

/// <summary>One search hit, reduced to what song matching needs.</summary>
internal readonly record struct LyricsCandidate(string Title, string Artist, TimeSpan Duration);

/// <summary>
/// Shared hit selection for the unofficial scraped sources. Their search
/// endpoints return whatever the service thinks is close, so the pick has to be
/// conservative: a wrong-song lyric is worse than no lyric. The duration gate
/// reuses <see cref="LyricsService.OverrunTolerance"/> so "different edit of the
/// song" means the same thing here as it does for the chain-level fit check.
/// </summary>
internal static partial class LyricsMatch
{
    private static readonly char[] ArtistSeparators = { '/', ',', '&', '、', '，' };

    [GeneratedRegex(@"<[^<>]*>")]
    private static partial Regex AngleTagRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"[\s\(\[]*(?:feat\.?|ft\.?)\s.*$")]
    private static partial Regex FeatureTailRegex();

    /// <summary>
    /// Case-folded, whitespace-collapsed display title/artist with the markup
    /// these endpoints embed ("&lt;em&gt;") and a trailing feature credit removed.
    /// </summary>
    internal static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var text = AngleTagRegex().Replace(value, " ");
        text = WhitespaceRegex().Replace(text, " ").Trim().ToLowerInvariant();
        return FeatureTailRegex().Replace(text, "").Trim();
    }

    internal static bool TitleMatches(string? hitTitle, string? trackTitle)
    {
        var hit = Normalize(hitTitle);
        var track = Normalize(trackTitle);
        if (hit.Length == 0 || track.Length == 0) return false;
        if (hit == track) return true;

        var (shorter, longer) = hit.Length <= track.Length ? (hit, track) : (track, hit);
        return shorter.Length >= 2 && longer.Contains(shorter);
    }

    internal static bool ArtistMatches(string? hitArtist, string? trackArtist)
    {
        var trackParts = SplitArtists(Normalize(trackArtist));
        if (trackParts.Length == 0) return false;

        foreach (var hitPart in SplitArtists(Normalize(hitArtist)))
        {
            foreach (var trackPart in trackParts)
            {
                if (hitPart == trackPart) return true;
                if (hitPart.Length >= 2 && trackPart.Length >= 2
                    && (hitPart.Contains(trackPart) || trackPart.Contains(hitPart))) return true;
            }
        }

        return false;
    }

    /// <summary>
    /// True when the hit's length can be the same recording as the local file.
    /// An unknown hit duration fails when the local duration is known: the point
    /// of the check is to reject a lookalike, so "cannot verify" is a miss.
    /// </summary>
    internal static bool DurationFits(TimeSpan hit, TimeSpan local)
    {
        if (local <= TimeSpan.Zero) return true;
        if (hit <= TimeSpan.Zero) return false;
        return (hit - local).Duration() <= LyricsService.OverrunTolerance(local);
    }

    /// <summary>
    /// Index of the acceptable hit with the closest duration, or -1. Artist must
    /// match unless the search returned a single hit; the title always must.
    /// <paramref name="requireArtistOverride"/> lets a caller that filtered its
    /// hits state the exemption from the unfiltered list.
    /// </summary>
    internal static int SelectBest(
        IReadOnlyList<LyricsCandidate> hits, TrackEntry track, bool? requireArtistOverride = null)
    {
        if (hits.Count == 0) return -1;

        // The artist exemption must be decided on the provider's UNFILTERED hit
        // list, not on whatever subset reached here: a caller that pre-filters
        // (Shazam drops hasLyrics:false covers) can leave one survivor and wrongly
        // look like a single unambiguous hit.
        var requireArtist = requireArtistOverride ?? hits.Count > 1;
        int best = -1;
        var bestDelta = TimeSpan.MaxValue;

        for (int i = 0; i < hits.Count; i++)
        {
            var hit = hits[i];
            if (!TitleMatches(hit.Title, track.Title)) continue;
            if (requireArtist && !ArtistMatches(hit.Artist, track.Artist)) continue;
            if (!DurationFits(hit.Duration, track.Duration)) continue;

            var delta = hit.Duration > TimeSpan.Zero && track.Duration > TimeSpan.Zero
                ? (hit.Duration - track.Duration).Duration()
                : TimeSpan.Zero;

            if (delta < bestDelta)
            {
                bestDelta = delta;
                best = i;
            }
        }

        return best;
    }

    private static string[] SplitArtists(string normalized) =>
        normalized.Split(ArtistSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
