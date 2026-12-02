using System;
using System.Collections.Generic;
using JockeyBox.Library;
using JockeyBox.Lyrics;
using Xunit;

namespace JockeyBox.Tests;

/// <summary>
/// Hit selection for the scraped sources. The tolerance is the chain's
/// <see cref="LyricsService.OverrunTolerance"/> (5% of the track, at least 5 s),
/// so a lookalike longer than that is rejected outright rather than accepted
/// with a warning: wrong-song lyrics are worse than none.
/// </summary>
public class LyricsMatchTests
{
    [Fact]
    public void HitInsideTolerance_IsAccepted()
    {
        // 269 s track: tolerance is 13.45 s, so an 11 s difference still fits.
        var hits = new List<LyricsCandidate> { new("晴天", "周杰伦", TimeSpan.FromSeconds(280)) };

        Assert.Equal(0, LyricsMatch.SelectBest(hits, Track()));
    }

    [Fact]
    public void HitBeyondTolerance_IsRejected()
    {
        var hits = new List<LyricsCandidate> { new("晴天", "周杰伦", TimeSpan.FromSeconds(290)) };

        Assert.Equal(-1, LyricsMatch.SelectBest(hits, Track()));
    }

    [Fact]
    public void ClosestFit_WinsAmongAcceptableHits()
    {
        var hits = new List<LyricsCandidate>
        {
            new("晴天", "周杰伦", TimeSpan.FromSeconds(275)),
            new("晴天", "周杰伦", TimeSpan.FromSeconds(269)),
        };

        Assert.Equal(1, LyricsMatch.SelectBest(hits, Track()));
    }

    [Fact]
    public void ArtistMustMatch_WhenTheSearchReturnsSeveralHits()
    {
        var hits = new List<LyricsCandidate>
        {
            new("晴天", "Someone Else", TimeSpan.FromSeconds(269)),
            new("晴天", "周杰伦", TimeSpan.FromSeconds(269)),
        };

        Assert.Equal(1, LyricsMatch.SelectBest(hits, Track()));
    }

    [Fact]
    public void TitleMiss_IsRejected()
    {
        var hits = new List<LyricsCandidate> { new("七里香", "周杰伦", TimeSpan.FromSeconds(269)) };

        Assert.Equal(-1, LyricsMatch.SelectBest(hits, Track()));
    }

    [Fact]
    public void MarkupAndFeatureCredits_DoNotBlockTheMatch()
    {
        var hits = new List<LyricsCandidate>
        {
            new("<em>晴天</em> (feat. 杨瑞代)", "周杰伦", TimeSpan.FromSeconds(269)),
        };

        Assert.Equal(0, LyricsMatch.SelectBest(hits, Track()));
    }

    [Fact]
    public void UnknownHitDuration_FailsWhenTheLocalDurationIsKnown()
    {
        var hits = new List<LyricsCandidate> { new("晴天", "周杰伦", TimeSpan.Zero) };

        Assert.Equal(-1, LyricsMatch.SelectBest(hits, Track()));
    }

    private static TrackEntry Track() => new()
    {
        RelativeKey = "qing-tian",
        RelativePath = "qing-tian.mp3",
        Title = "晴天",
        Artist = "周杰伦",
        Duration = TimeSpan.FromSeconds(269),
    };
}
