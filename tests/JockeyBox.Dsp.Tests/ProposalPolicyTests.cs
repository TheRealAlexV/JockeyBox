using JockeyBox.Dsp;
using JockeyBox.Dsp.Analysis;
using JockeyBox.Dsp.Coach;
using Xunit;

namespace JockeyBox.Dsp.Tests;

/// <summary>
/// The Mic Coach rules, exercised directly on a snapshot and a strip record. Each test pins one
/// kind's trigger, direction, target parameter and the reason a non-engineer reads.
/// </summary>
public sealed class ProposalPolicyTests
{
    private const long Now = 1_000;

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
    public void A_well_set_up_strip_produces_nothing()
    {
        AnalysisSnapshot snapshot = Snap(
            shortTerm: -16.1, integrated: -16.2, integratedMeaningful: true,
            noiseFloor: -62, noiseKnown: true);
        StripParameters strip = Strip(gain: 0, gate: true, gateDb: -54);

        Assert.Null(ProposalPolicy.EvaluateGate("dev", snapshot, strip, CoachSettings.Default, Now));
        Assert.Null(ProposalPolicy.EvaluateGain("dev", snapshot, strip, CoachSettings.Default, Now));
    }

    [Fact]
    public void A_silent_evaluation_allocates_nothing()
    {
        AnalysisSnapshot snapshot = Snap(
            shortTerm: -16.1, noiseFloor: -62, noiseKnown: true);
        StripParameters strip = Strip(gain: 0, gate: true, gateDb: -54);

        long bytes = AllocationAssert.Measure(() =>
        {
            ProposalPolicy.EvaluateGate("dev", snapshot, strip, CoachSettings.Default, Now);
            ProposalPolicy.EvaluateGain("dev", snapshot, strip, CoachSettings.Default, Now);
        });

        Assert.Equal(0, bytes);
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
        double gateOpenRatio = 1.0) =>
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
            speechFraction: speech,
            speechKnown: true,
            compressorGainReductionMeanDb: compGr,
            gateOpenRatio: gateOpenRatio,
            stageStateKnown: stageKnown);

    private static StripParameters Strip(double gain = 0, bool gate = false, double gateDb = -40) =>
        StripParameters.Neutral with
        {
            InputGainDb = gain,
            Gate = StripParameters.Neutral.Gate with { Enabled = gate, ThresholdDb = gateDb },
        };
}
