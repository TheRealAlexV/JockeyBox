using System.Diagnostics;
using JockeyBox.Dsp;
using JockeyBox.Dsp.Analysis;
using JockeyBox.Dsp.Coach;
using Xunit;
using Xunit.Abstractions;

namespace JockeyBox.Dsp.Tests;

/// <summary>
/// The Mic Coach rules, exercised directly on a snapshot and a strip record. Each test pins one
/// kind's trigger, direction, target parameter and the reason a non-engineer reads.
/// </summary>
public sealed class ProposalPolicyTests
{
    private const long Now = 1_000;

    private readonly ITestOutputHelper _output;

    public ProposalPolicyTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void Gate_kind_lowers_a_threshold_that_sits_above_the_floor()
    {
        MixProposal? p = ProposalPolicy.EvaluateGate(
            "dev", Snap(shortTerm: -18, noiseFloor: -62, noiseKnown: true),
            Strip(gate: true, gateDb: -40), CoachSettings.Default, Now);

        Assert.NotNull(p);
        Assert.Equal(ProposalKind.GateThreshold, p!.Kind);
        Assert.Equal("gate.threshold", p.Param);
        Assert.Equal(-40, p.Current);
        Assert.Equal(-54, p.Proposed);
        Assert.True(p.Proposed < p.Current, "a threshold 22 dB above the floor must come down");
        Assert.Contains("Noise floor is -62 dBFS", p.Reason);
        Assert.Contains("Lower it to -54 dB", p.Reason);
        Assert.NotNull(StripCatalogue.Find(p.Param));
    }

    [Fact]
    public void Gate_kind_raises_a_threshold_that_sits_below_the_floor()
    {
        MixProposal? p = ProposalPolicy.EvaluateGate(
            "dev", Snap(shortTerm: -18, noiseFloor: -58, noiseKnown: true),
            Strip(gate: true, gateDb: -70), CoachSettings.Default, Now);

        Assert.NotNull(p);
        Assert.Equal(-50, p!.Proposed);
        Assert.True(p.Proposed > p.Current);
        Assert.Contains("Raise it to -50 dB", p.Reason);
    }

    [Fact]
    public void Gate_kind_never_enables_a_gate()
    {
        MixProposal? p = ProposalPolicy.EvaluateGate(
            "dev", Snap(shortTerm: -18, noiseFloor: -62, noiseKnown: true),
            Strip(gate: false, gateDb: -40), CoachSettings.Default, Now);

        Assert.Null(p);
    }

    [Fact]
    public void Gate_kind_stays_silent_when_the_floor_is_really_a_quiet_passage()
    {
        MixProposal? p = ProposalPolicy.EvaluateGate(
            "dev", Snap(shortTerm: -45, noiseFloor: -30, noiseKnown: true),
            Strip(gate: true, gateDb: -40), CoachSettings.Default, Now);

        Assert.Null(p);
    }

    [Fact]
    public void Level_kind_raises_input_gain_toward_the_target()
    {
        MixProposal? p = ProposalPolicy.EvaluateGain(
            "dev", Snap(shortTerm: -28), Strip(gain: 0), CoachSettings.Default, Now);

        Assert.NotNull(p);
        Assert.Equal(ProposalKind.Level, p!.Kind);
        Assert.Equal("in.gain", p.Param);
        Assert.Equal(12, p.Proposed);
        Assert.True(p.Proposed > p.Current);
        Assert.Contains("raise input gain by 12.0 dB", p.Reason);
        Assert.Contains("LUFS", p.Reason);
        Assert.NotNull(StripCatalogue.Find(p.Param));
    }

    [Fact]
    public void Level_kind_lowers_input_gain_when_the_voice_is_hot()
    {
        MixProposal? p = ProposalPolicy.EvaluateGain(
            "dev", Snap(shortTerm: -8), Strip(gain: 0), CoachSettings.Default, Now);

        Assert.NotNull(p);
        Assert.Equal(-8, p!.Proposed);
        Assert.True(p.Proposed < p.Current);
        Assert.Contains("lower input gain by 8.0 dB", p.Reason);
    }

    [Fact]
    public void Level_kind_stays_silent_when_the_level_is_on_target()
    {
        MixProposal? p = ProposalPolicy.EvaluateGain(
            "dev", Snap(shortTerm: -16.2), Strip(gain: 0), CoachSettings.Default, Now);

        Assert.Null(p);
    }

    [Fact]
    public void Level_kind_stays_silent_when_the_correction_is_too_large()
    {
        MixProposal? p = ProposalPolicy.EvaluateGain(
            "dev", Snap(shortTerm: -32), Strip(gain: 0), CoachSettings.Default, Now);

        Assert.Null(p);
    }

    [Fact]
    public void Level_kind_stays_silent_when_the_compressor_is_pinned()
    {
        MixProposal? p = ProposalPolicy.EvaluateGain(
            "dev", Snap(shortTerm: -28, compGr: -10, stageKnown: true),
            Strip(gain: 0), CoachSettings.Default, Now);

        Assert.Null(p);
    }

    [Fact]
    public void Loudness_kind_uses_integrated_when_short_term_is_already_on_target()
    {
        MixProposal? p = ProposalPolicy.EvaluateGain(
            "dev", Snap(shortTerm: -16.1, integrated: -24, integratedMeaningful: true),
            Strip(gain: 0), CoachSettings.Default, Now);

        Assert.NotNull(p);
        Assert.Equal(ProposalKind.Loudness, p!.Kind);
        Assert.Equal("in.gain", p.Param);
        Assert.Equal(8, p.Proposed);
        Assert.Contains("Integrated loudness is -24.0 LUFS", p.Reason);
    }

    [Fact]
    public void Eq_kind_cuts_the_dominant_boxy_band()
    {
        MixProposal? p = ProposalPolicy.EvaluateEq(
            "dev",
            Snap(spectralKnown: true, band250: 6, band500: 0, band1k: 0, band2k: 0),
            Strip(), CoachSettings.Default, Now);

        Assert.NotNull(p);
        Assert.Equal(ProposalKind.EqTilt, p!.Kind);
        Assert.Equal("eq.band3", p.Param);
        Assert.Equal(0, p.Current);
        Assert.Equal(-3, p.Proposed);
        Assert.True(p.Proposed < p.Current);
        Assert.Contains("250 Hz sits 6.0 dB above the 1-2 kHz region", p.Reason);
        Assert.Contains("Cut it by 3.0 dB", p.Reason);
        Assert.Contains("10 s speech average", p.Reason);
        Assert.NotNull(StripCatalogue.Find(p.Param));
    }

    [Fact]
    public void Eq_kind_never_moves_on_the_single_31hz_bin_alone()
    {
        MixProposal? only31 = ProposalPolicy.EvaluateEq(
            "dev",
            Snap(spectralKnown: true, band31: 40, band250: 0, band500: 0, band1k: 0, band2k: 0),
            Strip(), CoachSettings.Default, Now);
        Assert.Null(only31);

        // Even with 63 Hz alongside it: low-frequency EQ is the high-pass's job.
        MixProposal? lowPair = ProposalPolicy.EvaluateEq(
            "dev",
            Snap(spectralKnown: true, band31: 40, band63: 30, band250: 0, band500: 0, band1k: 0, band2k: 0),
            Strip(), CoachSettings.Default, Now);
        Assert.Null(lowPair);
    }

    [Fact]
    public void Eq_kind_is_boundary_sensitive_at_the_boxiness_threshold()
    {
        MixProposal? below = ProposalPolicy.EvaluateEq(
            "dev",
            Snap(spectralKnown: true, band250: 3.9, band500: 0, band1k: 0, band2k: 0),
            Strip(), CoachSettings.Default, Now);
        Assert.Null(below);

        MixProposal? above = ProposalPolicy.EvaluateEq(
            "dev",
            Snap(spectralKnown: true, band250: 4.1, band500: 0, band1k: 0, band2k: 0),
            Strip(), CoachSettings.Default, Now);
        Assert.NotNull(above);
        Assert.Equal(-2, above!.Proposed);
    }

    [Fact]
    public void Eq_kind_leaves_the_sibilance_band_alone_when_a_deesser_is_enabled()
    {
        // 4 kHz sits 12 dB over the 500 Hz-1 kHz region: harsh enough to cut, but the
        // de-esser owns 4-8 kHz and two cards there would contradict each other.
        MixProposal? p = ProposalPolicy.EvaluateEq(
            "dev",
            Snap(spectralKnown: true, band250: 0, band500: 0, band1k: 0, band2k: 0, band4k: 12, band8k: 0),
            Strip(deess: true), CoachSettings.Default, Now);

        Assert.Null(p);
    }

    [Fact]
    public void DeEsser_kind_raises_amount_for_peaky_sibilance()
    {
        MixProposal? p = ProposalPolicy.EvaluateDeEsser(
            "dev",
            Snap(sibKnown: true, sibRatio: 14, sibExcess: 10, speech: 0.8),
            Strip(deess: true, deessAmount: 4), CoachSettings.Default, Now);

        Assert.NotNull(p);
        Assert.Equal(ProposalKind.DeEsser, p!.Kind);
        Assert.Equal("deess.amount", p.Param);
        Assert.Equal(4, p.Current);
        Assert.Equal(5, p.Proposed);
        Assert.True(p.Proposed > p.Current);
        Assert.Contains("10.0 dB above their median", p.Reason);
        Assert.Contains("Raise the de-esser amount to 5.0:1", p.Reason);
        Assert.NotNull(StripCatalogue.Find(p.Param));
    }

    [Fact]
    public void DeEsser_kind_stays_silent_on_steady_hiss()
    {
        // A high ratio with a flat p95-to-median profile is hiss or cymbals, not sibilance.
        MixProposal? p = ProposalPolicy.EvaluateDeEsser(
            "dev",
            Snap(sibKnown: true, sibRatio: 14, sibExcess: 1.5, speech: 0.8),
            Strip(deess: true, deessAmount: 4), CoachSettings.Default, Now);

        Assert.Null(p);
    }

    [Fact]
    public void DeEsser_kind_stays_silent_when_the_ratio_does_not_support_it()
    {
        // Peaky high band, but it is not above the voice body enough to be sibilance.
        MixProposal? p = ProposalPolicy.EvaluateDeEsser(
            "dev",
            Snap(sibKnown: true, sibRatio: 1, sibExcess: 10, speech: 0.8),
            Strip(deess: true, deessAmount: 4), CoachSettings.Default, Now);

        Assert.Null(p);
    }

    [Fact]
    public void DeEsser_kind_stays_silent_when_the_stage_is_off()
    {
        MixProposal? p = ProposalPolicy.EvaluateDeEsser(
            "dev",
            Snap(sibKnown: true, sibRatio: 14, sibExcess: 10, speech: 0.8),
            Strip(deess: false), CoachSettings.Default, Now);

        Assert.Null(p);
    }

    [Fact]
    public void DeEsser_kind_is_boundary_sensitive_at_6db_excess()
    {
        MixProposal? below = ProposalPolicy.EvaluateDeEsser(
            "dev",
            Snap(sibKnown: true, sibRatio: 14, sibExcess: 5.9, speech: 0.8),
            Strip(deess: true, deessAmount: 4), CoachSettings.Default, Now);
        Assert.Null(below);

        MixProposal? above = ProposalPolicy.EvaluateDeEsser(
            "dev",
            Snap(sibKnown: true, sibRatio: 14, sibExcess: 6.2, speech: 0.8),
            Strip(deess: true, deessAmount: 4), CoachSettings.Default, Now);
        Assert.NotNull(above);
        Assert.True(above!.Proposed < above.Current, "mild excess should call for less than the current 4:1");
    }

    [Fact]
    public void Compressor_kind_raises_threshold_when_crest_is_high_and_the_stage_is_idle()
    {
        MixProposal? p = ProposalPolicy.EvaluateCompressor(
            "dev",
            Snap(shortTerm: -24, crest: 17, compGr: -0.4, stageKnown: true),
            Strip(comp: true, compDb: -40), CoachSettings.Default, Now);

        Assert.NotNull(p);
        Assert.Equal(ProposalKind.Compressor, p!.Kind);
        Assert.Equal("comp.threshold", p.Param);
        Assert.Equal(-40, p.Current);
        Assert.Equal(-30, p.Proposed);
        Assert.True(p.Proposed > p.Current);
        Assert.Contains("Crest factor is 17.0 dB", p.Reason);
        Assert.Contains("raise the threshold to -30.0 dB", p.Reason);
        Assert.NotNull(StripCatalogue.Find(p.Param));
    }

    [Fact]
    public void Compressor_kind_stays_silent_when_already_compressing_hard()
    {
        MixProposal? p = ProposalPolicy.EvaluateCompressor(
            "dev",
            Snap(shortTerm: -24, crest: 17, compGr: -12, stageKnown: true),
            Strip(comp: true, compDb: -40), CoachSettings.Default, Now);

        Assert.Null(p);
    }

    [Fact]
    public void Compressor_kind_stays_silent_when_the_stage_is_off()
    {
        MixProposal? p = ProposalPolicy.EvaluateCompressor(
            "dev",
            Snap(shortTerm: -24, crest: 17, compGr: 0, stageKnown: true),
            Strip(comp: false, compDb: -40), CoachSettings.Default, Now);

        Assert.Null(p);
    }

    [Fact]
    public void Compressor_kind_is_boundary_sensitive_at_14db_crest()
    {
        MixProposal? below = ProposalPolicy.EvaluateCompressor(
            "dev",
            Snap(shortTerm: -24, crest: 13.9, compGr: 0, stageKnown: true),
            Strip(comp: true, compDb: -40), CoachSettings.Default, Now);
        Assert.Null(below);

        MixProposal? above = ProposalPolicy.EvaluateCompressor(
            "dev",
            Snap(shortTerm: -24, crest: 14.1, compGr: 0, stageKnown: true),
            Strip(comp: true, compDb: -40), CoachSettings.Default, Now);
        Assert.NotNull(above);
    }

    [Fact]
    public void A_well_set_up_strip_produces_nothing()
    {
        AnalysisSnapshot snapshot = Snap(
            shortTerm: -16.1, integrated: -16.2, integratedMeaningful: true,
            noiseFloor: -62, noiseKnown: true,
            crest: 10, stageKnown: true, spectralKnown: true,
            band250: 0, band500: 0, band1k: 0, band2k: 0, band4k: 0, band8k: 0,
            sibKnown: true, sibRatio: 6, sibExcess: 1);
        StripParameters strip = Strip(
            gain: 0, gate: true, gateDb: -54,
            comp: true, compDb: -24, deess: true, deessAmount: 4);

        Assert.Null(ProposalPolicy.EvaluateGate("dev", snapshot, strip, CoachSettings.Default, Now));
        Assert.Null(ProposalPolicy.EvaluateGain("dev", snapshot, strip, CoachSettings.Default, Now));
        Assert.Null(ProposalPolicy.EvaluateEq("dev", snapshot, strip, CoachSettings.Default, Now));
        Assert.Null(ProposalPolicy.EvaluateDeEsser("dev", snapshot, strip, CoachSettings.Default, Now));
        Assert.Null(ProposalPolicy.EvaluateCompressor("dev", snapshot, strip, CoachSettings.Default, Now));
    }

    [Fact]
    public void A_silent_evaluation_allocates_nothing()
    {
        AnalysisSnapshot snapshot = Snap(
            shortTerm: -16.1, noiseFloor: -62, noiseKnown: true,
            spectralKnown: true, sibKnown: true, sibRatio: 6, sibExcess: 1,
            band250: 0, band500: 0, band1k: 0, band2k: 0, band4k: 0, band8k: 0, crest: 10);
        StripParameters strip = Strip(gate: true, gateDb: -54, comp: true, compDb: -24, deess: true);

        long bytes = AllocationAssert.Measure(() =>
        {
            ProposalPolicy.EvaluateGate("dev", snapshot, strip, CoachSettings.Default, Now);
            ProposalPolicy.EvaluateGain("dev", snapshot, strip, CoachSettings.Default, Now);
            ProposalPolicy.EvaluateEq("dev", snapshot, strip, CoachSettings.Default, Now);
            ProposalPolicy.EvaluateDeEsser("dev", snapshot, strip, CoachSettings.Default, Now);
            ProposalPolicy.EvaluateCompressor("dev", snapshot, strip, CoachSettings.Default, Now);
        });

        Assert.Equal(0, bytes);
    }

    [Fact]
    public void Five_evaluations_cost_well_under_a_millisecond_per_tick()
    {
        AnalysisSnapshot snapshot = Snap(
            shortTerm: -16.1, noiseFloor: -62, noiseKnown: true,
            spectralKnown: true, sibKnown: true, sibRatio: 6, sibExcess: 1,
            band250: 0, band500: 0, band1k: 0, band2k: 0, band4k: 0, band8k: 0,
            crest: 10, stageKnown: true);
        StripParameters strip = Strip(gate: true, gateDb: -54, comp: true, compDb: -24, deess: true);

        for (int i = 0; i < 1_000; i++)
        {
            ProposalPolicy.EvaluateGate("dev", snapshot, strip, CoachSettings.Default, Now);
            ProposalPolicy.EvaluateGain("dev", snapshot, strip, CoachSettings.Default, Now);
            ProposalPolicy.EvaluateEq("dev", snapshot, strip, CoachSettings.Default, Now);
            ProposalPolicy.EvaluateDeEsser("dev", snapshot, strip, CoachSettings.Default, Now);
            ProposalPolicy.EvaluateCompressor("dev", snapshot, strip, CoachSettings.Default, Now);
        }

        const int ticks = 200_000;
        var watch = Stopwatch.StartNew();
        int proposals = 0;
        for (int i = 0; i < ticks; i++)
        {
            if (ProposalPolicy.EvaluateGate("dev", snapshot, strip, CoachSettings.Default, Now) != null) proposals++;
            if (ProposalPolicy.EvaluateGain("dev", snapshot, strip, CoachSettings.Default, Now) != null) proposals++;
            if (ProposalPolicy.EvaluateEq("dev", snapshot, strip, CoachSettings.Default, Now) != null) proposals++;
            if (ProposalPolicy.EvaluateDeEsser("dev", snapshot, strip, CoachSettings.Default, Now) != null) proposals++;
            if (ProposalPolicy.EvaluateCompressor("dev", snapshot, strip, CoachSettings.Default, Now) != null) proposals++;
        }

        watch.Stop();
        double microsPerTick = watch.Elapsed.TotalMilliseconds * 1_000.0 / ticks;
        _output.WriteLine(
            $"{microsPerTick:F3} us per tick for all five rules ({proposals} proposals over {ticks} ticks)");

        Assert.Equal(0, proposals);
        Assert.True(microsPerTick < 50.0,
            $"five evaluations took {microsPerTick:F3} us, expected well under 50");
    }

    private static AnalysisSnapshot Snap(
        double shortTerm = -16.0,
        double integrated = -16.0,
        bool integratedMeaningful = false,
        double noiseFloor = -70,
        bool noiseKnown = false,
        double crest = 10,
        double speech = 0.8,
        double compGr = 0,
        bool stageKnown = false,
        double gateOpenRatio = 1.0,
        bool spectralKnown = false,
        double band31 = 0,
        double band63 = 0,
        double band250 = 0,
        double band500 = 0,
        double band1k = 0,
        double band2k = 0,
        double band4k = 0,
        double band8k = 0,
        double sibRatio = 0,
        double sibExcess = 0,
        bool sibKnown = false) =>
        new(
            version: 1,
            timestampMs: 10_000,
            framesProcessed: 48_000 * 10,
            momentaryLufs: shortTerm,
            shortTermLufs: shortTerm,
            integratedLufs: integrated,
            integratedMeaningful: integratedMeaningful,
            truePeakDbtp: -6,
            samplePeakDbfs: -6,
            noiseFloorDbfs: noiseFloor,
            noiseFloorKnown: noiseKnown,
            crestFactorDb: crest,
            band31HzDb: band31,
            band63HzDb: band63,
            band250HzDb: band250,
            band500HzDb: band500,
            band1kHzDb: band1k,
            band2kHzDb: band2k,
            band4kHzDb: band4k,
            band8kHzDb: band8k,
            spectralBandsKnown: spectralKnown,
            sibilanceRatioDb: sibRatio,
            sibilanceExcessDb: sibExcess,
            sibilanceKnown: sibKnown,
            speechFraction: speech,
            speechKnown: true,
            compressorGainReductionMeanDb: compGr,
            gateOpenRatio: gateOpenRatio,
            stageStateKnown: stageKnown);

    private static StripParameters Strip(
        double gain = 0,
        bool gate = false,
        double gateDb = -40,
        bool comp = false,
        double compDb = -20,
        bool deess = false,
        double deessAmount = 4) =>
        StripParameters.Neutral with
        {
            InputGainDb = gain,
            Gate = StripParameters.Neutral.Gate with { Enabled = gate, ThresholdDb = gateDb },
            Compressor = StripParameters.Neutral.Compressor with { Enabled = comp, ThresholdDb = compDb },
            DeEsser = StripParameters.Neutral.DeEsser with { Enabled = deess, Ratio = deessAmount },
        };
}
