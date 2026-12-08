using System;
using System.Collections.Generic;
using System.Linq;

namespace JockeyBox.Lyrics;

/// <summary>
/// One operator resize of a lyric line's timing. The line is named by its start
/// time in milliseconds — the same identity <see cref="LyricLineEdit"/> uses — and
/// <see cref="EndMs"/> is where the operator dragged its far edge. Nothing else on
/// the document moves: a line's end is display state, so the next line keeps the
/// start the provider gave it.
/// </summary>
public sealed record LyricLineTiming
{
    /// <summary>Start time of the line in milliseconds; the matching key.</summary>
    public int TimeMs { get; init; }

    /// <summary>Where the operator put the line's end, in milliseconds.</summary>
    public int EndMs { get; init; }

    /// <summary>
    /// True when <see cref="LrcReconcile"/> moved this line's timing off what the
    /// aligner produced (a shifted start or an end clamped to the next line).
    /// Operator resizes leave it false.
    /// </summary>
    public bool Shifted { get; init; }
}

/// <summary>
/// Applies <see cref="LyricLineTiming"/>s to a document's line spans. A span is
/// half-open [start, end) and comes from the operator's override when there is
/// one, otherwise from the next line's start (or the track's end for the last
/// line). Pure: the document is never mutated, so the provider's timings stay
/// intact underneath the edit and one call describes exactly what the Studio
/// draws.
/// </summary>
public static class LyricLineSpans
{
    /// <summary>Shortest span an operator may drag a line down to.</summary>
    public const double MinSeconds = 0.05;

    /// <summary>
    /// Every line's span in document order. <paramref name="trackSeconds"/> bounds
    /// the last line; a zero duration leaves the last span open-ended at
    /// <see cref="TimeSpan.MaxValue"/>.
    /// </summary>
    public static IReadOnlyList<(TimeSpan Start, TimeSpan End)> Spans(
        LyricsDocument? document,
        IReadOnlyList<LyricLineTiming>? timings,
        double trackSeconds)
    {
        if (document is null || document.Lines.Count == 0)
            return Array.Empty<(TimeSpan, TimeSpan)>();

        var lines = document.Lines;
        var spans = new List<(TimeSpan Start, TimeSpan End)>(lines.Count);
        for (int i = 0; i < lines.Count; i++)
        {
            var start = lines[i].Time;
            var end = i + 1 < lines.Count
                ? lines[i + 1].Time
                : trackSeconds > 0 ? TimeSpan.FromSeconds(trackSeconds) : TimeSpan.MaxValue;

            if (OverrideFor(lines[i], timings) is { } overridden && overridden > start)
                end = overridden;

            if (end < start) end = start;
            spans.Add((start, end));
        }

        return spans;
    }

    /// <summary>
    /// Record a resize of line <paramref name="timeMs"/> to end at
    /// <paramref name="endMs"/>, replacing any earlier override for that line.
    /// Clamped to <see cref="MinSeconds"/> past the line start; a result at or
    /// before the start is dropped instead of stored backwards.
    /// </summary>
    public static LyricLineTiming Resize(int timeMs, int endMs)
    {
        int minimum = timeMs + (int)Math.Round(MinSeconds * 1000);
        return new LyricLineTiming
        {
            TimeMs = timeMs,
            EndMs = Math.Max(endMs, minimum),
        };
    }

    /// <summary>
    /// The list with <paramref name="resize"/> replacing the entry for the same
    /// start time, sorted by start. Callers persist the whole list through
    /// <c>TrackMetadataStore.SetLyricLineTimings</c>.
    /// </summary>
    public static IReadOnlyList<LyricLineTiming> With(
        IEnumerable<LyricLineTiming>? timings,
        LyricLineTiming resize)
    {
        var list = (timings ?? Enumerable.Empty<LyricLineTiming>())
            .Where(t => t.TimeMs != resize.TimeMs && t.EndMs > t.TimeMs)
            .Append(resize)
            .OrderBy(t => t.TimeMs)
            .ToList();

        return list;
    }

    private static TimeSpan? OverrideFor(LyricLine line, IReadOnlyList<LyricLineTiming>? timings)
    {
        if (timings is null || timings.Count == 0) return null;

        int timeMs = (int)Math.Round(line.Time.TotalMilliseconds);
        foreach (var timing in timings)
        {
            if (timing.TimeMs == timeMs && timing.EndMs > timing.TimeMs)
                return TimeSpan.FromMilliseconds(timing.EndMs);
        }

        return null;
    }
}
