using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace JockeyBox.Lyrics;

/// <summary>
/// One fetched lyrics result as the ranker sees it: the names and length the
/// source claims, whether the lyrics carry timings, and the lyric text itself.
/// Distinct from <see cref="LyricsCandidate"/> (the search-hit struct): this one
/// carries the text the ranker scores. The ranker never touches network or disk.
/// </summary>
internal sealed record RankedLyricsCandidate(
    string Title,
    string Artist,
    string Album,
    TimeSpan Duration,
    bool HasSyncedTimings,
    string LyricText);

/// <summary>Why <see cref="LyricsRank.Rank"/> did or did not accept a candidate.</summary>
internal enum LyricsRejection
{
    None,
    Instrumental,
    DegenerateNames,
    WrongArtist,
    NoLyrics,
    DurationGap,
    NonLatin,
}

/// <summary>
/// The ranker's verdict for one candidate. <see cref="Rejected"/> candidates are
/// never preferred but are kept by callers so the UI can say why they lost; that
/// is the whole point of <see cref="Reason"/>.
/// </summary>
internal sealed record LyricsRankScore(
    LyricsRejection Rejection,
    string? Reason,
    double LatinShare,
    bool Timed,
    int NameLength,
    bool AllLatin,
    long GapMs)
{
    public bool Rejected => Rejection != LyricsRejection.None;

    /// <summary>First ordering component: timed lyrics of the right length.</summary>
    public bool TimedWithinTolerance =>
        Timed && GapMs <= LyricsRank.DurationToleranceMs;
}

/// <summary>
/// Port of OpenSing's lyric-result ranking (helper/make.py, latin_share/rank):
/// a pure scoring pass over provider results. It does not query anything and does
/// not change a <see cref="LyricsDocument"/>; callers use it to prefer the best
/// of several results and to explain the ones that lost.
/// </summary>
internal static class LyricsRank
{
    /// <summary>OpenSing rejects anything with fewer European letters than this.</summary>
    public const double MinLatinShare = 0.8;

    /// <summary>A timed hit further than this from the audio's length is a different edit.</summary>
    public const int DurationToleranceMs = 2000;

    /// <summary>
    /// Share of the letters in <paramref name="text"/> that are in the Latin block,
    /// 0 to 1. Bracketed tags (<c>[00:12.34]</c>, <c>[Chorus]</c>) are ignored, as in
    /// OpenSing, so LRC timestamps cannot dilute the measure.
    /// </summary>
    public static double LatinShare(string? text)
    {
        var (letters, latin) = CountLetters(text);
        return letters == 0 ? 0 : (double)latin / letters;
    }

    /// <summary>
    /// Score one candidate. Returns a rejected score (with a human reason) for
    /// instrumental entries, degenerate "Song - Artist" name pairs, hits whose
    /// artist is absent from the source title, results with no lyrics, timed hits
    /// more than two seconds off, and non-Latin lyrics below
    /// <see cref="MinLatinShare"/>. Any other candidate is accepted.
    /// </summary>
    public static LyricsRankScore Rank(RankedLyricsCandidate candidate, TimeSpan trackDuration)
    {
        var title = Norm(candidate.Title);
        var artist = Norm(candidate.Artist);
        var rawTitle = (candidate.Title ?? string.Empty).Trim();
        var text = candidate.LyricText ?? string.Empty;

        var (letters, latinLetters) = CountLetters(text);
        var latin = letters == 0 ? 0 : (double)latinLetters / letters;
        var timed = candidate.HasSyncedTimings;
        var gapMs = DurationGapMs(candidate.Duration, trackDuration);
        var nameLength = title.Length;
        var allLatin = letters > 0 && latinLetters == letters;

        LyricsRankScore Reject(LyricsRejection kind, string reason) =>
            new(kind, reason, latin, timed, nameLength, allLatin, gapMs);

        if (title.Length == 0 || artist.Length == 0)
            return Reject(LyricsRejection.DegenerateNames, "entry has no song name or artist");

        // "Song - Artist" stuffed into both fields, which OpenSing drops outright.
        if (title == artist && Regex.IsMatch(rawTitle, "\\s[-–—]\\s"))
            return Reject(LyricsRejection.DegenerateNames, "'Song - Artist' repeated in both name fields");

        if (string.IsNullOrWhiteSpace(text))
            return Reject(LyricsRejection.NoLyrics, "no lyric text");

        // Instrumental entries have no sung text: every letter is inside a tag or
        // a symbol. OpenSing sees an explicit flag; here it is derived from the text.
        if (letters == 0)
            return Reject(LyricsRejection.Instrumental, "instrumental entry (no sung text)");

        if (!ArtistInTitle(artist, title))
            return Reject(
                LyricsRejection.WrongArtist,
                $"artist '{candidate.Artist?.Trim()}' is not in the source title");

        if (latin < MinLatinShare)
            return Reject(
                LyricsRejection.NonLatin,
                $"lyrics are {DescribeScript(text)} ({latin:P0} Latin; needs {MinLatinShare:P0})");

        if (timed && gapMs > DurationToleranceMs)
            return Reject(
                LyricsRejection.DurationGap,
                $"timed hit is {gapMs / 1000.0:0.0}s off (max {DurationToleranceMs / 1000.0:0.0}s)");

        return new LyricsRankScore(LyricsRejection.None, null, latin, timed, nameLength, allLatin, gapMs);
    }

    /// <summary>
    /// Ordering key, highest first, exactly OpenSing's:
    /// <c>(timed &amp;&amp; gapMs &lt;= 2000, len(name), latin == 1, timed, -gapMs)</c>.
    /// Rejected scores sort below every accepted one; ties are left to the caller's
    /// stable ordering.
    /// </summary>
    public static int Compare(LyricsRankScore x, LyricsRankScore y)
    {
        if (x.Rejected != y.Rejected) return x.Rejected ? -1 : 1;
        if (x.Rejected) return 0;

        var c = x.TimedWithinTolerance.CompareTo(y.TimedWithinTolerance);
        if (c != 0) return c;
        c = x.NameLength.CompareTo(y.NameLength);
        if (c != 0) return c;
        c = x.AllLatin.CompareTo(y.AllLatin);
        if (c != 0) return c;
        c = x.Timed.CompareTo(y.Timed);
        if (c != 0) return c;
        // Smaller gap wins: compare the gaps descending.
        return y.GapMs.CompareTo(x.GapMs);
    }

    /// <summary>
    /// The five query shapes OpenSing escalates through, in order:
    /// <c>artist title</c>, <c>title</c>, <c>title lyrics</c>,
    /// <c>artist title lyrics</c>, <c>title mm:ss</c>. Trimmed, de-duplicated
    /// (first spelling wins) and never more than five.
    /// </summary>
    public static IReadOnlyList<string> QueryLadder(string artist, string title, TimeSpan duration)
    {
        var ladder = new List<string>(5);
        var name = (title ?? string.Empty).Trim();
        var who = (artist ?? string.Empty).Trim();

        void Add(string query)
        {
            var trimmed = string.Join(' ', query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (trimmed.Length == 0) return;
            if (ladder.Contains(trimmed, StringComparer.OrdinalIgnoreCase)) return;
            ladder.Add(trimmed);
        }

        if (who.Length > 0) Add($"{who} {name}");
        Add(name);
        Add($"{name} lyrics");
        if (who.Length > 0) Add($"{who} {name} lyrics");
        if (duration > TimeSpan.Zero)
        {
            var minutes = (int)Math.Floor(duration.TotalMinutes);
            Add($"{name} {minutes}:{duration.Seconds:00}");
        }

        return ladder;
    }

    /// <summary>
    /// Normalisation shared by the name comparisons: compatibility-folded,
    /// lower-cased, combining marks dropped, punctuation collapsed to single
    /// spaces (OpenSing's <c>norm</c>).
    /// </summary>
    internal static string Norm(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;

        var folded = text.Normalize(NormalizationForm.FormKD).ToLowerInvariant();
        var builder = new StringBuilder(folded.Length);
        foreach (var ch in folded)
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (category is UnicodeCategory.NonSpacingMark
                or UnicodeCategory.SpacingCombiningMark
                or UnicodeCategory.EnclosingMark)
                continue;
            builder.Append(char.IsLetterOrDigit(ch) ? ch : ' ');
        }
        return string.Join(' ', builder.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    private static (int Letters, int Latin) CountLetters(string? text)
    {
        if (string.IsNullOrEmpty(text)) return (0, 0);

        var stripped = Regex.Replace(text, @"\[[^\]]*\]", " ");
        int letters = 0, latin = 0;
        foreach (var ch in stripped)
        {
            if (!char.IsLetter(ch)) continue;
            letters++;
            if (IsLatinLetter(ch)) latin++;
        }
        return (letters, latin);
    }

    /// <summary>
    /// Latin-block letters: ASCII, Latin-1/Extended-A/B, IPA, Latin Extended
    /// Additional/C/D/E, ligatures and fullwidth forms. Greek and Cyrillic are
    /// deliberately not Latin, exactly as OpenSing's Unicode-name test has it.
    /// </summary>
    private static bool IsLatinLetter(char ch) => ch switch
    {
        >= '\u0041' and <= '\u005A' => true,
        >= '\u0061' and <= '\u007A' => true,
        '\u00AA' or '\u00BA' => true,
        >= '\u00C0' and <= '\u00D6' => true,
        >= '\u00D8' and <= '\u00F6' => true,
        >= '\u00F8' and <= '\u02AF' => true,
        >= '\u1E00' and <= '\u1EFF' => true,
        >= '\u2C60' and <= '\u2C7F' => true,
        >= '\uA720' and <= '\uA7FF' => true,
        >= '\uAB30' and <= '\uAB6F' => true,
        >= '\uFB00' and <= '\uFB06' => true,
        >= '\uFF21' and <= '\uFF3A' => true,
        >= '\uFF41' and <= '\uFF5A' => true,
        _ => false,
    };

    private static long DurationGapMs(TimeSpan candidate, TimeSpan track)
    {
        // An unknown length (zero, as a pinned query drops it) cannot contradict
        // the audio, so it neither rejects nor penalises the hit.
        if (candidate <= TimeSpan.Zero || track <= TimeSpan.Zero) return 0;
        return Math.Abs(candidate.Ticks - track.Ticks) / TimeSpan.TicksPerMillisecond;
    }

    private static bool ArtistInTitle(string artist, string title)
    {
        var squashed = title.Replace(" ", string.Empty);
        var full = artist.Replace(" ", string.Empty);
        if (full.Length > 0 && squashed.Contains(full, StringComparison.Ordinal)) return true;

        var first = Norm(FirstArtist(artist)).Replace(" ", string.Empty);
        return first.Length > 0 && squashed.Contains(first, StringComparison.Ordinal);
    }

    private static string FirstArtist(string names) =>
        Regex.Split(names ?? string.Empty, @"\s*(?:,|&|/|feat\.?|ft\.?|x)\s*", RegexOptions.IgnoreCase)[0];

    /// <summary>Name the dominant non-Latin script, so the rejection reads "Korean", not "bad".</summary>
    private static string DescribeScript(string text)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var ch in text)
        {
            if (!char.IsLetter(ch) || IsLatinLetter(ch)) continue;
            var script = ScriptOf(ch);
            counts[script] = counts.TryGetValue(script, out var n) ? n + 1 : 1;
        }

        return counts.Count == 0
            ? "non-Latin script"
            : counts.OrderByDescending(kv => kv.Value).First().Key;
    }

    private static string ScriptOf(char ch) => ch switch
    {
        >= '\uAC00' and <= '\uD7AF' => "Korean",
        >= '\u1100' and <= '\u11FF' => "Korean",
        >= '\u3130' and <= '\u318F' => "Korean",
        >= '\u3040' and <= '\u309F' => "Japanese",
        >= '\u30A0' and <= '\u30FF' => "Japanese",
        >= '\u4E00' and <= '\u9FFF' => "Chinese",
        >= '\u3400' and <= '\u4DBF' => "Chinese",
        >= '\u0400' and <= '\u04FF' => "Cyrillic",
        >= '\u0370' and <= '\u03FF' => "Greek",
        >= '\u0600' and <= '\u06FF' => "Arabic",
        >= '\u0590' and <= '\u05FF' => "Hebrew",
        >= '\u0E00' and <= '\u0E7F' => "Thai",
        >= '\u0900' and <= '\u097F' => "Devanagari",
        _ => "non-Latin script",
    };
}
