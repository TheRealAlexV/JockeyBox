using JockeyBox.Dsp.Analysis;
using JockeyBox.ViewModels;
using Xunit;

namespace JockeyBox.Tests;

/// <summary>
/// What a channel strip row shows for loudness. The row has room for three numbers and
/// the states that matter are the ugly ones: a strip that has not measured anything yet,
/// a measurement that is NaN, and a reading hot enough to want a mark.
/// </summary>
public sealed class MicChannelStripReadoutTests
{
    private static MicChannelStripViewModel Strip() =>
        new("dev-1", "SM7B", static (_, _) => { });

    private static AnalysisSnapshot Snapshot(
        double momentary = -23.0,
        double shortTerm = -21.4,
        double truePeak = -6.2,
        double integrated = -19.8,
        bool integratedMeaningful = true,
        double noiseFloor = -61.2,
        bool noiseFloorKnown = true,
        long version = 1) =>
        new(version, 0, 480, momentary, shortTerm, integrated, integratedMeaningful,
            truePeak, truePeak - 0.7, noiseFloor, noiseFloorKnown, 12.6);

    [Fact]
    public void A_strip_that_has_not_measured_anything_reads_na_not_zero()
    {
        var strip = Strip();

        Assert.Equal("n/a", strip.MomentaryText);
        Assert.Equal("n/a", strip.ShortTermText);
        Assert.Equal("n/a", strip.TruePeakText);
        Assert.False(strip.IsHot);
    }

    [Fact]
    public void A_null_snapshot_reads_na_and_never_zero()
    {
        var strip = Strip();
        strip.ApplyAnalysis(Snapshot());
        strip.ApplyAnalysis(null);

        Assert.Equal("n/a", strip.MomentaryText);
        Assert.Equal("n/a", strip.TruePeakText);
        Assert.DoesNotContain("0", strip.ShortTermText);
    }

    [Fact]
    public void Nan_loudness_reads_na_while_a_known_peak_still_shows()
    {
        var strip = Strip();
        strip.ApplyAnalysis(Snapshot(momentary: double.NaN, shortTerm: double.NaN, truePeak: -0.8));

        Assert.Equal("n/a", strip.MomentaryText);
        Assert.Equal("n/a", strip.ShortTermText);
        Assert.Equal("-0.8", strip.TruePeakText);
        Assert.False(strip.IsHot);
    }

    [Fact]
    public void Values_are_one_decimal_and_signed_like_the_diagnostics_page()
    {
        var strip = Strip();
        strip.ApplyAnalysis(Snapshot(momentary: -23.04, shortTerm: -21.36, truePeak: -6.24));

        Assert.Equal("-23.0", strip.MomentaryText);
        Assert.Equal("-21.4", strip.ShortTermText);
        Assert.Equal("-6.2", strip.TruePeakText);
    }

    [Fact]
    public void Hot_momentary_carries_a_mark_and_sets_the_flag()
    {
        var strip = Strip();
        strip.ApplyAnalysis(Snapshot(momentary: -7.4));

        Assert.True(strip.IsHot);
        Assert.Equal("-7.4!", strip.MomentaryText);
        Assert.Contains("at or above -9 LUFS", strip.AnalysisTip);
    }

    [Fact]
    public void A_reading_below_the_hot_threshold_is_plain()
    {
        var strip = Strip();
        strip.ApplyAnalysis(Snapshot(momentary: -9.1));

        Assert.False(strip.IsHot);
        Assert.Equal("-9.1", strip.MomentaryText);
    }

    [Fact]
    public void The_tooltip_carries_what_the_row_has_no_room_for()
    {
        var strip = Strip();
        strip.ApplyAnalysis(Snapshot(noiseFloorKnown: false));

        Assert.Contains("-23.0 LUFS", strip.AnalysisTip);
        Assert.Contains("-21.4 LUFS", strip.AnalysisTip);
        Assert.Contains("-19.8 LUFS", strip.AnalysisTip);
        Assert.Contains("-6.2 dBTP", strip.AnalysisTip);
        Assert.Contains("Noise floor n/a", strip.AnalysisTip);
        Assert.Contains("12.6 dB", strip.AnalysisTip);
    }

    [Fact]
    public void An_integrated_value_without_history_is_not_shown_as_a_number()
    {
        var strip = Strip();
        strip.ApplyAnalysis(Snapshot(integrated: double.NaN, integratedMeaningful: false));

        Assert.Contains("integrated n/a", strip.AnalysisTip);
    }

    [Fact]
    public void A_snapshot_already_rendered_is_not_rendered_again()
    {
        var strip = Strip();
        strip.ApplyAnalysis(Snapshot(momentary: -23.0));
        strip.AnalysisTip = "sentinel";

        strip.ApplyAnalysis(Snapshot(momentary: -23.0));

        Assert.Equal("sentinel", strip.AnalysisTip);
    }
}
