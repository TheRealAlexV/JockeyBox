using System;
using System.Collections.Generic;
using System.Linq;
using JockeyBox.Lyrics;
using Xunit;

namespace JockeyBox.Tests;

/// <summary>
/// The strict, answer-first button: last line of <see cref="LrcReconcile"/>.
/// Its job is to trust a global offset only when most lines agree, and to never
/// let a line that starts on time but runs seconds long swallow the next one.
/// </summary>
[Collection(UiThreadCollection.Name)]
public sealed class LrcReconcileTests
{
    [Fact]
    public void WorstOutlierDoesNotMoveTheShift()
    {
        // Nine lines sit 500 ms late; one is 17 s off. The median of the big
        // group must win, so that single line cannot drag every other line.
        var theirs = new double?[10];
        var ours = new double[10];
        for (int i = 0; i < 10; i++)
        {
            theirs[i] = 10_000 + i * 5_000;
            ours[i] = theirs[i]!.Value + 500;
        }
        ours[5] = theirs[5]!.Value + 17_500;

        var (shift, support) = LrcReconcile.Agree(ours, theirs, windowMs: 3000);

        Assert.Equal(500, shift, 3);
        Assert.Equal(9, support);
    }

    [Fact]
    public void FewerThanFourPairsIsNoEvidence()
    {
        var ours = new[] { 11_000.0, 21_000.0, 31_000.0 };
        var theirs = new double?[] { 10_000, 20_000, 30_000 };

        var (shift, support) = LrcReconcile.Agree(ours, theirs, windowMs: 3000);

        Assert.Equal(0, shift);
        Assert.Equal(0, support);
    }

    [Fact]
    public void LineThatStartsOnTimeButEndsLateIsShiftedAndClamped()
    {
        var aligned = new[]
        {
            Line("first", startMs: 10_000, endMs: 14_000),
            // Starts exactly on LRCLIB but its last word runs 6 s past the next start.
            Line("second", startMs: 20_000, endMs: 46_000),
            Line("third", startMs: 40_000, endMs: 44_000),
        };
        var lrclib = new double?[] { 10_000, 20_000, 40_000 };

        var result = LrcReconcile.Reconcile(aligned, lrclib);

        Assert.True(result[1].Shifted, "an end-late line must be marked shifted");
        Assert.Equal(20_000, result[1].TimeMs);
        Assert.True(result[1].EndMs <= 40_000, "the tail must be pulled inside the window");
        Assert.False(result[0].Shifted);
    }

    [Fact]
    public void TimingInvariantsHoldOverGeneratedLineSets()
    {
        var random = new Random(20261208);
        for (int set = 0; set < 200; set++)
        {
            int count = random.Next(4, 30);
            var lrclib = new double?[count];
            var aligned = new LyricLine[count];
            double cursor = random.Next(0, 5_000);

            for (int i = 0; i < count; i++)
            {
                cursor += random.Next(500, 9_000);
                bool hasLrc = random.Next(0, 5) != 0;
                lrclib[i] = hasLrc ? cursor : null;

                // The aligner can drift, run long, or miss a line entirely.
                double start = cursor + random.Next(-4_000, 18_000);
                double end = start + random.Next(-300, 6_000);
                aligned[i] = random.Next(0, 6) == 0
                    ? new LyricLine(TimeSpan.FromMilliseconds(start), $"line {i}")
                    : WordsLine($"line {i}", (int)start, (int)end);
            }

            var result = LrcReconcile.Reconcile(aligned, lrclib);

            Assert.Equal(count, result.Count);
            int previousEnd = 0;
            foreach (var timing in result)
            {
                Assert.True(timing.EndMs > timing.TimeMs,
                    $"set {set}: a line must end after it starts ({timing.TimeMs}/{timing.EndMs})");
                Assert.True(timing.TimeMs >= previousEnd,
                    $"set {set}: lines must not overlap ({timing.TimeMs} < {previousEnd})");
                previousEnd = timing.EndMs;
            }
        }
    }

    private static LyricLine Line(string text, int startMs, int endMs) => WordsLine(text, startMs, endMs);

    private static LyricLine WordsLine(string text, int startMs, int endMs)
    {
        var mid = startMs + Math.Max(1, (endMs - startMs) / 2);
        return new LyricLine(TimeSpan.FromMilliseconds(startMs), text)
        {
            Words = new List<LyricWord>
            {
                new(TimeSpan.FromMilliseconds(startMs), TimeSpan.FromMilliseconds(mid), "a", false),
                new(TimeSpan.FromMilliseconds(mid), TimeSpan.FromMilliseconds(Math.Max(mid + 1, endMs)), "b", false),
            },
        };
    }
}
