using System;
using System.Linq;
using JockeyBox.Lyrics;
using Xunit;

namespace JockeyBox.Tests;

/// <summary>
/// The OpenSing rank port: ordering, rejections and their reasons, and the query
/// ladder. Pure fixtures, no network and no UI, but the repo rule serialises the
/// lyrics tests onto the UI thread collection, so this one follows it too.
/// </summary>
[Collection(UiThreadCollection.Name)]
public sealed class LyricsRankTests
{
    private static readonly TimeSpan TrackLength = TimeSpan.FromSeconds(200);
    private const string Latin = "And all I am is a man";

    private static RankedLyricsCandidate Hit(
        string title, string artist, string lyrics, bool timed, double seconds) =>
        new(title, artist, "", TimeSpan.FromSeconds(seconds), timed, lyrics);

    [Fact]
    public void TimedHitOnePointNineSecondsOff_BeatsUntimedExactLengthHit()
    {
        var timed = LyricsRank.Rank(
            Hit("The Neighbourhood - Sweater Weather", "The Neighbourhood", Latin, timed: true, 201.9),
            TrackLength);
        var untimed = LyricsRank.Rank(
            Hit("The Neighbourhood - Sweater Weather", "The Neighbourhood", Latin, timed: false, 200),
            TrackLength);

        Assert.False(timed.Rejected);
        Assert.False(untimed.Rejected);
        Assert.Equal(1900, timed.GapMs);
        Assert.Equal(0, untimed.GapMs);
        // First ordering component is "timed and within 2 s", so the 1.9 s-off
        // timed hit wins even though the untimed one is the exact same length.
        Assert.True(LyricsRank.Compare(timed, untimed) > 0);
    }

    [Fact]
    public void SeventeenSecondOffHit_LosesToZeroPointFourSecondOffHit()
    {
        var close = LyricsRank.Rank(
            Hit("The Neighbourhood - Sweater Weather", "The Neighbourhood", Latin, timed: true, 200.4),
            TrackLength);
        var far = LyricsRank.Rank(
            Hit("The Neighbourhood - Sweater Weather", "The Neighbourhood", Latin, timed: true, 217),
            TrackLength);

        Assert.False(close.Rejected);
        Assert.Equal(400, close.GapMs);
        // Beyond the two-second tolerance the far hit is a different edit: it is
        // rejected, with the gap named, not silently dropped.
        Assert.True(far.Rejected);
        Assert.Equal(LyricsRejection.DurationGap, far.Rejection);
        Assert.Contains("17.0", far.Reason);
        Assert.True(LyricsRank.Compare(close, far) > 0);
    }

    [Fact]
    public void KoreanLyrics_UnderLatinShare_AreRejectedWithTheLanguageReason()
    {
        var score = LyricsRank.Rank(
            Hit("PSY - Gangnam Style", "PSY", "강남스타일 오빤 강남스타일", timed: true, 200),
            TrackLength);

        Assert.True(score.Rejected);
        Assert.Equal(LyricsRejection.NonLatin, score.Rejection);
        Assert.NotNull(score.Reason);
        Assert.Contains("Korean", score.Reason);
        Assert.Contains("Latin", score.Reason);
        Assert.Equal(0, score.LatinShare);
    }

    [Fact]
    public void InstrumentalEntry_IsRejected()
    {
        var score = LyricsRank.Rank(
            Hit("PSY - Gangnam Style", "PSY", "[Instrumental]", timed: true, 200),
            TrackLength);

        Assert.True(score.Rejected);
        Assert.Equal(LyricsRejection.Instrumental, score.Rejection);
        Assert.Contains("instrumental", score.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SongArtistInBothFields_IsRejected()
    {
        var score = LyricsRank.Rank(
            Hit("Hello - Adele", "Hello - Adele", Latin, timed: true, 200),
            TrackLength);

        Assert.True(score.Rejected);
        Assert.Equal(LyricsRejection.DegenerateNames, score.Rejection);
        Assert.Contains("Song - Artist", score.Reason);
    }

    [Fact]
    public void ArtistAbsentFromSourceTitle_IsRejected()
    {
        var score = LyricsRank.Rank(
            Hit("Hello (Official Video)", "Adele", Latin, timed: true, 200),
            TrackLength);

        Assert.True(score.Rejected);
        Assert.Equal(LyricsRejection.WrongArtist, score.Rejection);
        Assert.Contains("Adele", score.Reason);
    }

    [Fact]
    public void QueryLadder_IsFiveEntriesDeduplicatedInOrder()
    {
        var ladder = LyricsRank.QueryLadder("Adele", "Hello", TimeSpan.FromSeconds(225));

        Assert.Equal(
            new[]
            {
                "Adele Hello",
                "Hello",
                "Hello lyrics",
                "Adele Hello lyrics",
                "Hello 3:45",
            },
            ladder);
        Assert.Equal(5, ladder.Count);
        Assert.Equal(ladder.Count, ladder.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void QueryLadder_DropsEmptyShapesAndDuplicates()
    {
        var ladder = LyricsRank.QueryLadder("  ", " Hello ", TimeSpan.Zero);

        Assert.Equal(new[] { "Hello", "Hello lyrics" }, ladder);
        Assert.Equal(ladder.Count, ladder.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }
}
