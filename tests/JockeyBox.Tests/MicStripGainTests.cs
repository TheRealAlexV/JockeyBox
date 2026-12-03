using System.Collections.Generic;
using JockeyBox.Audio.Graph;
using JockeyBox.Dsp;
using JockeyBox.ViewModels;
using Xunit;

namespace JockeyBox.Tests;

/// <summary>
/// The strip row's gain control writes one field and can always come back to zero.
/// A step that lands beside zero (0.4 dB) leaves the stage in circuit for a change
/// nobody can hear, which is the one bug a gain control of this shape can hide.
/// </summary>
public sealed class MicStripGainTests
{
    private static (MicChannelStripViewModel Strip, List<FieldWrite> Writes) NewStrip()
    {
        var writes = new List<FieldWrite>();
        var strip = new MicChannelStripViewModel("mic:test", "Test", (_, write) => writes.Add(write));
        return (strip, writes);
    }

    [Fact]
    public void A_step_lands_exactly_on_zero_from_a_value_beside_it()
    {
        var (strip, writes) = NewStrip();
        strip.Apply(StripParameters.Neutral with { InputGainDb = 0.4 });

        strip.NudgeGain(-0.5);

        FieldWrite write = Assert.Single(writes);
        Assert.Equal("in.gain", write.Param);
        Assert.Null(write.Expected);
        Assert.Equal(0, write.Value);
    }

    [Fact]
    public void A_step_from_zero_writes_a_half_db_and_keeps_the_grid()
    {
        var (strip, writes) = NewStrip();
        strip.Apply(StripParameters.Neutral);

        strip.NudgeGain(0.5);
        strip.Apply(StripParameters.Neutral with { InputGainDb = 1.2 });
        strip.NudgeGain(0.5);

        Assert.Equal(2, writes.Count);
        Assert.Equal(0.5, writes[0].Value);
        Assert.Equal(1.5, writes[1].Value);
        Assert.All(writes, w => Assert.Null(w.Expected));
    }

    [Fact]
    public void A_step_never_leaves_the_catalogue_range()
    {
        var (strip, writes) = NewStrip();
        strip.Apply(StripParameters.Neutral with { InputGainDb = 24 });

        strip.NudgeGain(0.5);

        FieldWrite write = Assert.Single(writes);
        Assert.Equal(24, write.Value);
    }

    [Fact]
    public void The_value_says_it_is_on_and_whether_it_is_at_rest()
    {
        var (strip, _) = NewStrip();

        strip.Apply(StripParameters.Neutral);
        Assert.Equal("0.0", strip.GainText);
        Assert.False(strip.IsGainActive);

        strip.Apply(StripParameters.Neutral with { InputGainDb = 6 });
        Assert.Equal("+6.0", strip.GainText);
        Assert.True(strip.IsGainActive);

        strip.Apply(StripParameters.Neutral with { InputGainDb = -24 });
        Assert.Equal("-24.0", strip.GainText);
        Assert.True(strip.IsGainActive);
    }
}
