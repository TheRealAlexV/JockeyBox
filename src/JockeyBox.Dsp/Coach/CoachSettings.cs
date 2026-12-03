namespace JockeyBox.Dsp.Coach;

/// <summary>
/// The tunable numbers behind the Mic Coach rules. They live in one record so tests can pin
/// them and a later lane can retune without touching the policy. Every value that the design
/// spec names is here, with the spec's rationale kept next to it.
/// </summary>
public sealed record CoachSettings
{
    /// <summary>
    /// EBU R128 programme target. The design's worked example uses -16 LUFS, which is the
    /// streaming target; -23 LUFS is the broadcast target. This is a user-facing number, so it
    /// is one field, not a hidden constant.
    /// </summary>
    public double LevelTargetLufs { get; init; } = -16.0;

    /// <summary>Below this difference no level proposal is worth a card.</summary>
    public double LevelDeadbandDb { get; init; } = 1.5;

    /// <summary>
    /// Corrections larger than this are not proposed: amplifying a badly set preamp raises the
    /// noise floor with the signal, and that is the operator's problem to solve at the source.
    /// </summary>
    public double LevelMaxCorrectionDb { get; init; } = 12.0;

    /// <summary>Corrections above this are proposed but flagged as large (check the preamp).</summary>
    public double LevelLargeCorrectionDb { get; init; } = 9.0;

    /// <summary>
    /// When the compressor is already reducing this much, more input gain buys nothing and
    /// raises the noise floor. The gain kind stays silent.
    /// </summary>
    public double CompressorPinnedGrDb { get; init; } = 8.0;

    /// <summary>Consensus gate threshold is 6-10 dB above the floor; 8 dB is the middle.</summary>
    public double GateMarginDb { get; init; } = 8.0;

    /// <summary>Gate threshold proposals smaller than this are noise, not a fix.</summary>
    public double GateDeadbandDb { get; init; } = 3.0;

    /// <summary>
    /// A "floor" less than this far below speech is a quiet passage, not a floor. Gating above
    /// it chews the ends of words, so no gate proposal is made.
    /// </summary>
    public double GateFloorBelowSpeechDb { get; init; } = 20.0;

    /// <summary>The strip only speaks when it is reasonably sure there is a voice to measure.</summary>
    public double MinSpeechFraction { get; init; } = 0.4;

    /// <summary>Short-term loudness at or below this is treated as silence, not a level.</summary>
    public double MinShortTermLufs { get; init; } = -50.0;

    // ---- EQ tilt (design §4.4) ----

    /// <summary>250 Hz or 500 Hz this far above the 1-2 kHz region is boxy.</summary>
    public double EqBoxinessExcessDb { get; init; } = 4.0;

    /// <summary>2 kHz or 4 kHz this far above the 500 Hz-1 kHz region is harsh.</summary>
    public double EqHarshnessExcessDb { get; init; } = 5.0;

    /// <summary>8 kHz this far below 2 kHz is dull.</summary>
    public double EqDullnessDeficitDb { get; init; } = 18.0;

    /// <summary>A proposal below this total correction is not worth a card.</summary>
    public double EqMinCorrectionDb { get; init; } = 1.5;

    /// <summary>Cut cap per band; the spec's `min(3, excess * 0.5)`.</summary>
    public double EqMaxCutDb { get; init; } = 3.0;

    /// <summary>Boost cap per band; the spec's `min(2, deficit * 0.25)`.</summary>
    public double EqMaxBoostDb { get; init; } = 2.0;

    /// <summary>Cap on the sum of absolute corrections in one proposal (design §4.4).</summary>
    public double EqMaxTotalCorrectionDb { get; init; } = 6.0;

    // ---- De-esser (design §4.6) ----

    /// <summary>Music guard: cymbals look like sibilance to an energy ratio.</summary>
    public double DeEsserSpeechFraction { get; init; } = 0.6;

    /// <summary>p95 minus median of the sibilance ratio below this is not peaky.</summary>
    public double DeEsserMinExcessDb { get; init; } = 6.0;

    /// <summary>
    /// Ours, not the spec's: sibilance must also sit this far above the 500 Hz-2 kHz body.
    /// A band that is merely noisy is not sibilance, so the ratio is a gate, never the trigger.
    /// </summary>
    public double DeEsserMinRatioDb { get; init; } = 3.0;

    /// <summary>Amount floor; 3:1 is the gentle end of the 2:1-4:1 speech consensus.</summary>
    public double DeEsserMinAmount { get; init; } = 3.0;

    /// <summary>The spec's de-ess cap; above this is a lisp.</summary>
    public double DeEsserMaxAmount { get; init; } = 6.0;

    /// <summary>Threshold is the p95 sibilance frame level minus this much (design §4.6).</summary>
    public double DeEsserThresholdOffsetDb { get; init; } = 4.0;

    /// <summary>
    /// Ours: each dB of peak-over-median buys half a point of ratio, so the excess magnitude
    /// drives the amount instead of a fixed 4:1.
    /// </summary>
    public double DeEsserAmountPerExcessDb { get; init; } = 0.5;

    // ---- Compressor (design §4.5) ----

    /// <summary>Pre-strip crest factor below this is already controlled.</summary>
    public double CompressorMinCrestDb { get; init; } = 14.0;

    /// <summary>
    /// Mean gain reduction at or beyond this means the compressor is already working; raising
    /// the threshold would only add more. The spec's "below 1 dB" trigger, stated as magnitude.
    /// </summary>
    public double CompressorAlreadyCompressingDb { get; init; } = 1.0;

    /// <summary>4 dB of GR at 3:1 needs 6 dB over threshold; the spec's -6 arithmetic.</summary>
    public double CompressorThresholdOffsetDb { get; init; } = 6.0;

    /// <summary>Ratio never above this on spoken word (design §4.5 hard rule).</summary>
    public double CompressorMaxRatio { get; init; } = 4.0;

    /// <summary>Release never below this on programme (design §4.5 hard rule).</summary>
    public double CompressorMinReleaseMs { get; init; } = 50.0;

    /// <summary>One instance with the spec defaults.</summary>
    public static CoachSettings Default { get; } = new();
}
