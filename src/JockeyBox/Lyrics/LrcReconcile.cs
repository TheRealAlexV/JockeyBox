using System;
using System.Collections.Generic;
using System.Linq;

namespace JockeyBox.Lyrics;

/// <summary>
/// Reconciles word-level alignment output against LRCLIB line starts, the same
/// way opensing's <c>make.py</c> does in <c>agree()</c> + <c>follow_lrclib()</c>:
/// find the offset most lines agree on, keep lines that already sit on their
/// LRCLIB window, and shift the rest by that offset inside the window.
///
/// <para>Pure: no I/O, no logging. <see cref="Agree"/> works on milliseconds;
/// <see cref="Reconcile"/> returns display timings and never mutates the input.</para>
/// </summary>
public static class LrcReconcile
{
    private const double DefaultWindowMs = 8000;

    /// <summary>
    /// The offset (ours − theirs) the largest group of lines agrees on, and that
    /// group's size. Uses the median of the biggest group so one badly placed line
    /// (a repeated chorus, an ad-lib) cannot pull the shift. Fewer than four
    /// comparable pairs is not evidence, so the answer is <c>(0, 0)</c>.
    /// </summary>
    public static (double shift, int support) Agree(
        IReadOnlyList<double> ours,
        IReadOnlyList<double?> theirs,
        double windowMs)
    {
        var gaps = new List<double>();
        int count = Math.Min(ours.Count, theirs.Count);
        for (int i = 0; i < count; i++)
        {
            double? other = theirs[i];
            if (other is double value && double.IsFinite(value) && double.IsFinite(ours[i]))
                gaps.Add(ours[i] - value);
        }

        if (gaps.Count < 4)
            return (0, 0);

        var best = new List<double>();
        foreach (double centre in gaps)
        {
            var group = gaps.Where(g => Math.Abs(g - centre) <= windowMs / 2).ToList();
            if (group.Count > best.Count)
                best = group;
        }

        return (Median(best), best.Count);
    }

    /// <summary>
    /// Applies the agreed offset to the lines that do not already fit LRCLIB.
    /// A line is kept exactly as aligned only when its first word is within
    /// <paramref name="acceptMs"/> of its LRCLIB start and its last word ends no
    /// later than <paramref name="acceptMs"/> past the next LRCLIB start; a line
    /// can start on time and still finish seconds late. Everything else is moved
    /// and marked <see cref="LyricLineTiming.Shifted"/>. The result never overlaps
    /// and always ends after it starts.
    /// </summary>
    public static IReadOnlyList<LyricLineTiming> Reconcile(
        IReadOnlyList<LyricLine> aligned,
        IReadOnlyList<double?> lrclibStarts,
        double acceptMs = 1000,
        double windowMs = 3000)
    {
        int count = aligned.Count;
        if (count == 0)
            return Array.Empty<LyricLineTiming>();

        var ours = new double[count];
        var ownEnds = new double[count];
        for (int i = 0; i < count; i++)
        {
            ours[i] = FirstWordMs(aligned[i]);
            ownEnds[i] = LastWordMs(aligned[i], ours[i]);
        }

        var (shift, _) = Agree(ours, lrclibStarts, windowMs);

        var result = new List<LyricLineTiming>(count);
        int floorMs = 0;
        for (int i = 0; i < count; i++)
        {
            double? lrc = i < lrclibStarts.Count ? lrclibStarts[i] : null;
            double start = ours[i];
            double end = ownEnds[i];
            bool shifted = false;

            if (lrc is double value)
            {
                double windowStart = value + shift;
                double windowEnd = NextStart(lrclibStarts, i) is double next
                    ? next + shift
                    : windowStart + DefaultWindowMs;
                if (windowEnd <= windowStart)
                    windowEnd = windowStart + DefaultWindowMs;

                bool startsOnTime = Math.Abs(ours[i] - windowStart) <= acceptMs;
                bool endsOnTime = ownEnds[i] <= windowEnd + acceptMs;

                if (startsOnTime && endsOnTime && ownEnds[i] > ours[i])
                {
                    start = ours[i];
                    end = ownEnds[i];
                }
                else if (startsOnTime)
                {
                    // Starts right, runs long: keep the onset, pull the tail in.
                    start = ours[i];
                    end = Math.Min(ownEnds[i], windowEnd);
                    shifted = true;
                }
                else
                {
                    start = ours[i] + shift;
                    start = Math.Clamp(start, windowStart, Math.Max(windowStart, windowEnd - 1));
                    end = Math.Min(ownEnds[i] + shift, windowEnd);
                    shifted = true;
                }
            }

            int startMs = (int)Math.Round(start);
            int endMs = (int)Math.Round(end);
            if (startMs < floorMs)
            {
                startMs = floorMs; // never overlap the previous line
                shifted = true;
            }
            if (endMs <= startMs)
                endMs = startMs + 1;

            floorMs = endMs;
            result.Add(new LyricLineTiming { TimeMs = startMs, EndMs = endMs, Shifted = shifted });
        }

        return result;
    }

    private static double FirstWordMs(LyricLine line)
    {
        var words = line.Words;
        if (words is { Count: > 0 })
            return words[0].Start.TotalMilliseconds;
        return line.Time.TotalMilliseconds;
    }

    private static double LastWordMs(LyricLine line, double startMs)
    {
        var words = line.Words;
        if (words is { Count: > 0 })
            return words[^1].End.TotalMilliseconds;
        return startMs + 2000; // no word timings: give the line a sane span
    }

    private static double? NextStart(IReadOnlyList<double?> starts, int after)
    {
        for (int i = after + 1; i < starts.Count; i++)
        {
            if (starts[i] is double value && double.IsFinite(value))
                return value;
        }
        return null;
    }

    private static double Median(List<double> values)
    {
        var ordered = values.OrderBy(v => v).ToList();
        int middle = ordered.Count / 2;
        return ordered.Count % 2 == 0
            ? (ordered[middle - 1] + ordered[middle]) / 2
            : ordered[middle];
    }
}
