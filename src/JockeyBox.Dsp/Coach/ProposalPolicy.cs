using System;
using System.Globalization;
using JockeyBox.Dsp.Analysis;

namespace JockeyBox.Dsp.Coach;

/// <summary>
/// The pure rules. Given one snapshot and one live strip record, decide whether a specific
/// change is worth showing. It never writes, never reads the mixer, and allocates nothing when
/// it has nothing to say (the common case), so it can run on the analysis thread.
/// <para>
/// Two entry points, one per target parameter: <see cref="EvaluateGate"/> (gate.threshold) and
/// <see cref="EvaluateGain"/> (in.gain). The engine calls both and keeps at most one live
/// proposal per parameter. <see cref="EvaluateGain"/> prefers the short-term level signal and
/// falls back to integrated loudness only when short-term is already on target, so the two gain
/// kinds never fight over the same knob.
/// </para>
/// <para>
/// Kinds deliberately left out: high-pass, EQ tilt, compressor and de-esser. The analysis has
/// the evidence for them, but their curves and multi-field writes belong to the next lane. The
/// seam is <see cref="EvaluateGain"/> / <see cref="EvaluateGate"/>: a new kind is a new
/// <c>Evaluate*</c> method plus one catalogue target, not a change to this contract.
/// </para>
/// </summary>
public static class ProposalPolicy
{
    private const double GainStepDb = 0.5;
    private const double MinGainDb = StripParameters.MinInputGainDb;
    private const double MaxGainDb = StripParameters.MaxInputGainDb;
    private const double MinGateThresholdDb = -80;
    private const double MaxGateThresholdDb = 0;
    private const double GateStepDb = 0.5;

    /// <summary>
    /// Propose a gate-threshold change from the measured noise floor. Only fires when the gate
    /// is already on: the coach never enables a gate, because a gate on a music-fed input chops
    /// reverb tails and quiet phrases.
    /// </summary>
    public static MixProposal? EvaluateGate(
        string deviceId,
        in AnalysisSnapshot snapshot,
        in StripParameters current,
        CoachSettings settings,
        long observedAtMs)
    {
        if (!current.Gate.Enabled) return null;
        if (!snapshot.NoiseFloorKnown || double.IsNaN(snapshot.NoiseFloorDbfs)) return null;
        if (double.IsNaN(snapshot.ShortTermLufs) || snapshot.ShortTermLufs <= settings.MinShortTermLufs) return null;
        if (snapshot.SpeechFraction < settings.MinSpeechFraction) return null;

        // A "floor" that is only a little below speech is a quiet passage. Gating above it
        // would chew the ends of words.
        double speechOverFloor = snapshot.ShortTermLufs - snapshot.NoiseFloorDbfs;
        if (speechOverFloor < settings.GateFloorBelowSpeechDb) return null;

        double rawTarget = snapshot.NoiseFloorDbfs + settings.GateMarginDb;
        double target = Math.Clamp(RoundTo(rawTarget, GateStepDb), MinGateThresholdDb, MaxGateThresholdDb);
        double diff = target - current.Gate.ThresholdDb;
        if (Math.Abs(diff) < settings.GateDeadbandDb) return null;
        if (Math.Abs(target - current.Gate.ThresholdDb) < GateStepDb) return null;

        bool lower = target < current.Gate.ThresholdDb;
        string direction = lower ? "Lower" : "Raise";
        string reason =
            $"Noise floor is {Fmt0(snapshot.NoiseFloorDbfs)} dBFS; the gate opens at " +
            $"{Fmt0(current.Gate.ThresholdDb)} dB, {Fmt0(Math.Abs(diff))} dB too " +
            $"{(lower ? "high" : "low")}. {direction} it to {Fmt0(target)} dB.";

        string evidence =
            $"noise floor {Fmt1(snapshot.NoiseFloorDbfs)} dBFS, speech short-term " +
            $"{Fmt1(snapshot.ShortTermLufs)} LUFS ({Fmt0(speechOverFloor)} dB above the floor), " +
            $"gate open {snapshot.GateOpenRatio.ToString("P0", CultureInfo.InvariantCulture)} of the window";

        double confidence = Math.Clamp(Math.Abs(diff) / 12.0, 0.3, 1.0);

        return new MixProposal(
            MixProposal.IdFor(deviceId, ProposalKind.GateThreshold, "gate.threshold"),
            ProposalKind.GateThreshold,
            deviceId,
            "gate.threshold",
            current.Gate.ThresholdDb,
            target,
            reason,
            evidence,
            confidence,
            observedAtMs);
    }

    /// <summary>
    /// Propose an input-gain change toward the loudness target. Uses short-term loudness as the
    /// level signal (a 400 ms momentary window may be a pause or a breath) and falls back to
    /// integrated loudness only when it is meaningful and short-term is already on target.
    /// </summary>
    public static MixProposal? EvaluateGain(
        string deviceId,
        in AnalysisSnapshot snapshot,
        in StripParameters current,
        CoachSettings settings,
        long observedAtMs)
    {
        if (double.IsNaN(snapshot.ShortTermLufs) || snapshot.ShortTermLufs <= settings.MinShortTermLufs) return null;
        if (snapshot.SpeechFraction < settings.MinSpeechFraction) return null;

        // More input into a pinned compressor buys nothing and raises the noise floor.
        if (snapshot.StageStateKnown &&
            snapshot.CompressorGainReductionMeanDb <= -settings.CompressorPinnedGrDb)
        {
            return null;
        }

        double levelDelta = settings.LevelTargetLufs - snapshot.ShortTermLufs;
        if (IsActionable(levelDelta, settings))
        {
            return BuildGain(
                deviceId, ProposalKind.Level, current, levelDelta, settings, observedAtMs,
                shortTerm: true, snapshot);
        }

        // Integrated is only defined and useful after roughly a minute; when it is, it can
        // correct a level the 3 s short-term window has already averaged to target.
        if (snapshot.IntegratedMeaningful && !double.IsNaN(snapshot.IntegratedLufs))
        {
            double integratedDelta = settings.LevelTargetLufs - snapshot.IntegratedLufs;
            if (IsActionable(integratedDelta, settings))
            {
                return BuildGain(
                    deviceId, ProposalKind.Loudness, current, integratedDelta, settings, observedAtMs,
                    shortTerm: false, snapshot);
            }
        }

        return null;
    }

    private static bool IsActionable(double delta, CoachSettings settings) =>
        Math.Abs(delta) >= settings.LevelDeadbandDb && Math.Abs(delta) <= settings.LevelMaxCorrectionDb;

    private static MixProposal? BuildGain(
        string deviceId,
        ProposalKind kind,
        in StripParameters current,
        double delta,
        CoachSettings settings,
        long observedAtMs,
        bool shortTerm,
        in AnalysisSnapshot snapshot)
    {
        double proposed = Math.Clamp(RoundTo(current.InputGainDb + delta, GainStepDb), MinGainDb, MaxGainDb);
        if (Math.Abs(proposed - current.InputGainDb) < GainStepDb) return null;

        double amount = Math.Abs(proposed - current.InputGainDb);
        bool raise = proposed > current.InputGainDb;
        string direction = raise ? "raise" : "lower";

        string reason;
        if (shortTerm)
        {
            reason =
                $"Your voice sits at {Fmt1(snapshot.ShortTermLufs)} LUFS; {direction} input gain by " +
                $"{Fmt1(amount)} dB to reach {Fmt1(settings.LevelTargetLufs)} LUFS.";
        }
        else
        {
            reason =
                $"Integrated loudness is {Fmt1(snapshot.IntegratedLufs)} LUFS; {direction} input gain by " +
                $"{Fmt1(amount)} dB to reach {Fmt1(settings.LevelTargetLufs)} LUFS.";
        }

        if (amount > settings.LevelLargeCorrectionDb)
        {
            reason += " This is a large correction; check the interface preamp gain.";
        }

        string evidence = shortTerm
            ? $"short-term {Fmt1(snapshot.ShortTermLufs)} LUFS, crest {Fmt1(snapshot.CrestFactorDb)} dB, " +
              $"compressor gain reduction {Fmt1(snapshot.CompressorGainReductionMeanDb)} dB"
            : $"integrated {Fmt1(snapshot.IntegratedLufs)} LUFS, short-term " +
              $"{Fmt1(snapshot.ShortTermLufs)} LUFS, crest {Fmt1(snapshot.CrestFactorDb)} dB";

        double baseConfidence = Math.Clamp(Math.Abs(delta) / 12.0, 0.2, 1.0);
        double confidence = shortTerm ? 0.9 * baseConfidence : 0.6 * baseConfidence;

        return new MixProposal(
            MixProposal.IdFor(deviceId, kind, "in.gain"),
            kind,
            deviceId,
            "in.gain",
            current.InputGainDb,
            proposed,
            reason,
            evidence,
            confidence,
            observedAtMs);
    }

    private static double RoundTo(double value, double step) =>
        Math.Round(value / step, MidpointRounding.AwayFromZero) * step;

    private static string Fmt0(double value) =>
        value.ToString("0", CultureInfo.InvariantCulture);

    private static string Fmt1(double value) =>
        value.ToString("0.0", CultureInfo.InvariantCulture);
}
