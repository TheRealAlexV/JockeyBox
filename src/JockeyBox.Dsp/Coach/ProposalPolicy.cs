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
/// The spectral kinds are additive: <see cref="EvaluateEq"/> (one eq.bandN),
/// <see cref="EvaluateDeEsser"/> (deess.amount) and <see cref="EvaluateCompressor"/>
/// (comp.threshold). Each takes the same snapshot and strip and returns at most one proposal,
/// so the engine's publish/dedupe/rate-limit/dismiss/expiry path stays the only lifecycle.
/// A new kind is a new <c>Evaluate*</c> method plus one catalogue target.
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
    private const double MinCompressorThresholdDb = -60;
    private const double MaxCompressorThresholdDb = 0;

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

    /// <summary>
    /// Propose one EQ bell from a measured spectral defect. There is no target curve: every
    /// candidate is a ratio between bands of the same 10 s speech average, so mic choice and
    /// distance cancel. Only the largest correction is proposed, because the engine is one
    /// proposal per catalogue parameter.
    /// <para>
    /// 31 Hz and 63 Hz are never candidates. The spec sends rumble to the high-pass, and a
    /// boost there is how a strip gets a boom; the 31 Hz band is also a single FFT bin, so it
    /// is not evidence for any low-frequency rule at all.
    /// </para>
    /// </summary>
    public static MixProposal? EvaluateEq(
        string deviceId,
        in AnalysisSnapshot snapshot,
        in StripParameters current,
        CoachSettings settings,
        long observedAtMs)
    {
        if (!snapshot.SpectralBandsKnown) return null;
        if (snapshot.SpeechFraction < settings.MinSpeechFraction) return null;
        if (double.IsNaN(snapshot.Band250HzDb) || double.IsNaN(snapshot.Band500HzDb) ||
            double.IsNaN(snapshot.Band1kHzDb) || double.IsNaN(snapshot.Band2kHzDb) ||
            double.IsNaN(snapshot.Band4kHzDb) || double.IsNaN(snapshot.Band8kHzDb))
        {
            return null;
        }

        double mean1k2k = (snapshot.Band1kHzDb + snapshot.Band2kHzDb) * 0.5;
        double mean5001k = (snapshot.Band500HzDb + snapshot.Band1kHzDb) * 0.5;

        // A live de-esser card and an EQ card on 4-8 kHz contradict each other. The policy
        // cannot see the engine's live set, so an enabled de-esser is the conservative proxy.
        bool deEsserBusy = current.DeEsser.Enabled;

        int band = -1;
        double correction = 0;
        double measured = 0;

        ConsiderCut(3, snapshot.Band250HzDb - mean1k2k,
            settings.EqBoxinessExcessDb, settings.EqMaxCutDb, ref band, ref correction, ref measured);
        ConsiderCut(4, snapshot.Band500HzDb - mean1k2k,
            settings.EqBoxinessExcessDb, settings.EqMaxCutDb, ref band, ref correction, ref measured);
        ConsiderCut(6, snapshot.Band2kHzDb - mean5001k,
            settings.EqHarshnessExcessDb, settings.EqMaxCutDb, ref band, ref correction, ref measured);
        if (!deEsserBusy)
        {
            ConsiderCut(7, snapshot.Band4kHzDb - mean5001k,
                settings.EqHarshnessExcessDb, settings.EqMaxCutDb, ref band, ref correction, ref measured);
            // Dullness boosts both 8 kHz and 16 kHz; with one parameter per proposal we take
            // 8 kHz, the band that carries the audible air.
            ConsiderBoost(8, snapshot.Band2kHzDb - snapshot.Band8kHzDb,
                settings.EqDullnessDeficitDb, settings.EqMaxBoostDb, ref band, ref correction, ref measured);
        }

        if (band < 0) return null;

        correction = RoundTo(correction, 0.5);
        if (Math.Abs(correction) < settings.EqMinCorrectionDb) return null;

        double currentGain = current.Eq[band];
        double proposed = Math.Clamp(
            RoundTo(currentGain + correction, 0.5),
            EqParameters.MinGainDb, EqParameters.MaxGainDb);
        if (Math.Abs(proposed - currentGain) < 0.5) return null;

        bool boost = correction > 0;
        string label = BandLabel(band);
        string reference = boost ? "2 kHz" : band <= 4 ? "1-2 kHz" : "500 Hz-1 kHz";
        string reason = boost
            ? $"On the 10 s speech average, {label} sits {Fmt1(measured)} dB below 2 kHz. " +
              $"Raise it by {Fmt1(correction)} dB, from {Fmt1(currentGain)} to {Fmt1(proposed)} dB."
            : $"On the 10 s speech average, {label} sits {Fmt1(measured)} dB above the {reference} region. " +
              $"Cut it by {Fmt1(-correction)} dB, from {Fmt1(currentGain)} to {Fmt1(proposed)} dB.";
        string evidence =
            $"{label} {Fmt1(measured)} dB {(boost ? "below" : "above")} the {reference} region, speech " +
            $"{snapshot.SpeechFraction.ToString("P0", CultureInfo.InvariantCulture)} of the window, " +
            $"10 s speech average (not a transient), current {label} {Fmt1(currentGain)} dB";
        double confidence = Math.Clamp(Math.Abs(correction) / settings.EqMaxCutDb, 0.4, 1.0);

        return new MixProposal(
            MixProposal.IdFor(deviceId, ProposalKind.EqTilt, $"eq.band{band}"),
            ProposalKind.EqTilt,
            deviceId,
            $"eq.band{band}",
            currentGain,
            proposed,
            reason,
            evidence,
            confidence,
            observedAtMs);
    }

    /// <summary>
    /// Propose a de-esser amount from peaky sibilance, never from a high average ratio alone.
    /// Steady hiss and cymbals raise the 4-8 kHz / 500 Hz-2 kHz ratio but not the p95-minus-median
    /// excess, so the excess is the trigger and the ratio is a second gate. The stage is never
    /// switched on.
    /// </summary>
    public static MixProposal? EvaluateDeEsser(
        string deviceId,
        in AnalysisSnapshot snapshot,
        in StripParameters current,
        CoachSettings settings,
        long observedAtMs)
    {
        if (!current.DeEsser.Enabled) return null;
        if (!snapshot.SibilanceKnown) return null;
        if (double.IsNaN(snapshot.SibilanceExcessDb) || double.IsNaN(snapshot.SibilanceRatioDb)) return null;
        if (snapshot.SpeechFraction < settings.DeEsserSpeechFraction) return null;
        if (snapshot.SibilanceExcessDb < settings.DeEsserMinExcessDb) return null;
        if (snapshot.SibilanceRatioDb < settings.DeEsserMinRatioDb) return null;

        double currentAmount = current.DeEsser.Ratio;
        double amount = Math.Clamp(
            RoundTo(snapshot.SibilanceExcessDb * settings.DeEsserAmountPerExcessDb, 0.1),
            settings.DeEsserMinAmount,
            settings.DeEsserMaxAmount);
        if (Math.Abs(amount - currentAmount) < 0.1) return null;

        bool raise = amount > currentAmount;
        string reason =
            $"Sibilance peaks sit {Fmt1(snapshot.SibilanceExcessDb)} dB above their median in the " +
            $"4-8 kHz band, and that band is {Fmt1(snapshot.SibilanceRatioDb)} dB over the 500 Hz-2 kHz body. " +
            $"{(raise ? "Raise" : "Lower")} the de-esser amount to {Fmt1(amount)}:1, " +
            $"from {Fmt1(currentAmount)}:1.";
        string evidence =
            $"sibilance excess {Fmt1(snapshot.SibilanceExcessDb)} dB (p95 minus median), ratio " +
            $"{Fmt1(snapshot.SibilanceRatioDb)} dB, speech " +
            $"{snapshot.SpeechFraction.ToString("P0", CultureInfo.InvariantCulture)} of the window";
        double confidence = Math.Clamp(
            (snapshot.SibilanceExcessDb - settings.DeEsserMinExcessDb) / 6.0 + 0.4, 0.4, 1.0);

        return new MixProposal(
            MixProposal.IdFor(deviceId, ProposalKind.DeEsser, "deess.amount"),
            ProposalKind.DeEsser,
            deviceId,
            "deess.amount",
            currentAmount,
            amount,
            reason,
            evidence,
            confidence,
            observedAtMs);
    }

    /// <summary>
    /// Propose a compressor threshold only when the stage is on and barely working. A compressor
    /// already taking more than 1 dB is compressing, so a threshold change is not the fix; that
    /// is the "do not compress an already compressed signal" rule.
    /// <para>
    /// The amount is the spec's p95-minus-6 arithmetic applied to the 3 s short-term level.
    /// The snapshot does not carry p95(momentary), so this is the one substitution in the rule;
    /// it is stated in the report rather than hidden behind an invented curve.
    /// </para>
    /// </summary>
    public static MixProposal? EvaluateCompressor(
        string deviceId,
        in AnalysisSnapshot snapshot,
        in StripParameters current,
        CoachSettings settings,
        long observedAtMs)
    {
        if (!current.Compressor.Enabled) return null;
        if (!snapshot.StageStateKnown) return null;
        if (!snapshot.HasCrestFactor || !snapshot.HasShortTerm) return null;
        if (snapshot.ShortTermLufs <= settings.MinShortTermLufs) return null;
        if (snapshot.SpeechFraction < settings.MinSpeechFraction) return null;
        if (snapshot.CrestFactorDb < settings.CompressorMinCrestDb) return null;

        double gainReduction = snapshot.CompressorGainReductionMeanDb;
        if (gainReduction <= -settings.CompressorAlreadyCompressingDb) return null;

        double proposed = Math.Clamp(
            RoundTo(snapshot.ShortTermLufs - settings.CompressorThresholdOffsetDb, 0.5),
            MinCompressorThresholdDb,
            MaxCompressorThresholdDb);
        double currentThreshold = current.Compressor.ThresholdDb;
        if (Math.Abs(proposed - currentThreshold) < 0.5) return null;

        bool raise = proposed > currentThreshold;
        string reason =
            $"Crest factor is {Fmt1(snapshot.CrestFactorDb)} dB and the compressor is taking only " +
            $"{Fmt1(Math.Abs(gainReduction))} dB, so peaks are passing. On the 3 s speech level " +
            $"({Fmt1(snapshot.ShortTermLufs)} LUFS), {(raise ? "raise" : "lower")} the threshold to " +
            $"{Fmt1(proposed)} dB, from {Fmt1(currentThreshold)} dB.";
        string evidence =
            $"crest {Fmt1(snapshot.CrestFactorDb)} dB, compressor GR {Fmt1(gainReduction)} dB, " +
            $"3 s short-term {Fmt1(snapshot.ShortTermLufs)} LUFS, speech " +
            $"{snapshot.SpeechFraction.ToString("P0", CultureInfo.InvariantCulture)} of the window";
        double confidence = Math.Clamp(
            (snapshot.CrestFactorDb - settings.CompressorMinCrestDb) / 6.0 + 0.4, 0.4, 1.0);

        return new MixProposal(
            MixProposal.IdFor(deviceId, ProposalKind.Compressor, "comp.threshold"),
            ProposalKind.Compressor,
            deviceId,
            "comp.threshold",
            currentThreshold,
            proposed,
            reason,
            evidence,
            confidence,
            observedAtMs);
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

    private static void ConsiderCut(
        int candidate,
        double excessDb,
        double thresholdDb,
        double maxCutDb,
        ref int band,
        ref double correction,
        ref double measured)
    {
        if (excessDb < thresholdDb) return;
        double cut = Math.Min(maxCutDb, excessDb * 0.5);
        if (cut <= Math.Abs(correction)) return;
        band = candidate;
        correction = -cut;
        measured = excessDb;
    }

    private static void ConsiderBoost(
        int candidate,
        double deficitDb,
        double thresholdDb,
        double maxBoostDb,
        ref int band,
        ref double correction,
        ref double measured)
    {
        if (deficitDb < thresholdDb) return;
        double boost = Math.Min(maxBoostDb, deficitDb * 0.25);
        if (boost <= Math.Abs(correction)) return;
        band = candidate;
        correction = boost;
        measured = deficitDb;
    }

    private static string BandLabel(int band) => band switch
    {
        0 => "31 Hz",
        1 => "63 Hz",
        2 => "125 Hz",
        3 => "250 Hz",
        4 => "500 Hz",
        5 => "1 kHz",
        6 => "2 kHz",
        7 => "4 kHz",
        8 => "8 kHz",
        _ => "16 kHz",
    };

    private static double RoundTo(double value, double step) =>
        Math.Round(value / step, MidpointRounding.AwayFromZero) * step;

    private static string Fmt0(double value) =>
        value.ToString("0", CultureInfo.InvariantCulture);

    private static string Fmt1(double value) =>
        value.ToString("0.0", CultureInfo.InvariantCulture);
}
