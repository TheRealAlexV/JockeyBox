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

    /// <summary>One instance with the spec defaults.</summary>
    public static CoachSettings Default { get; } = new();
}
