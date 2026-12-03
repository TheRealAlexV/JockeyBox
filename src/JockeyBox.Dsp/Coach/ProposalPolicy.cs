using System;
using System.Globalization;
using System.Text;
using JockeyBox.Dsp.Analysis;

namespace JockeyBox.Dsp.Coach;

/// <summary>
/// The pure rules. Given one snapshot and one live strip record, decide whether a specific
/// change is worth showing. It never writes, never reads the mixer, and allocates nothing when
/// it has nothing to say (the common case), so it can run on the analysis thread.
/// <para>
/// <b>One proposal per kind.</b> <see cref="EvaluateGate"/> (gate.threshold),
/// <see cref="EvaluateGain"/> (in.gain), <see cref="EvaluateEq"/> (a set of eq.bandN fields),
/// <see cref="EvaluateDeEsser"/> (the de-esser set) and <see cref="EvaluateCompressor"/> (the
/// compressor set). Each takes the same snapshot and strip and returns at most one proposal,
/// whose <see cref="MixProposal.Changes"/> is the ordered set of field writes the card shows.
/// The engine's publish/dedupe/rate-limit/dismiss/expiry path stays the only lifecycle.
/// <see cref="EvaluateGain"/> prefers the short-term level signal and falls back to integrated
/// loudness only when short-term is already on target, so the two gain kinds never fight over
/// the same knob.
/// </para>
/// <para>
/// The EQ, de-esser and compressor rules each describe their whole set in one
/// <see cref="MixProposal.Reason"/> and <see cref="MixProposal.Evidence"/>: the card never
/// hides a field it is about to move.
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
    private const double CompressorRatio = 3.0;       // spec consensus for spoken word
    private const double CompressorAttackMs = 10.0;
    private const double CompressorReleaseMs = 100.0;
    private const double CompressorKneeDb = 6.0;
    private const double CompressorMakeupDb = 0.0;
    private const double MinDeEsserThresholdDb = -60;
    private const double MaxDeEsserThresholdDb = 0;
    private const double DeEsserSplitHz = 6500.0;
    private const double DeEsserRatio = 4.0;
    private const double DeEsserMaxReductionDb = 6.0;
    private const double DeEsserAttackMs = 0.5;
    private const double DeEsserReleaseMs = 50.0;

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
            MixProposal.IdFor(deviceId, ProposalKind.GateThreshold),
            ProposalKind.GateThreshold,
            deviceId,
            new[] { new FieldChange("gate.threshold", current.Gate.ThresholdDb, target) },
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
        long observedAtMs,
        bool deEsserProposalLive = false)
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
        // cannot see the engine's live set, so the caller says whether one is live; an enabled
        // stage is the conservative fallback.
        bool deEsserBusy = deEsserProposalLive || current.DeEsser.Enabled;

        Span<int> bands = stackalloc int[6];
        Span<double> corrections = stackalloc double[6];
        int count = 0;

        AddCut(bands, corrections, ref count, 3,
            snapshot.Band250HzDb - mean1k2k, settings.EqBoxinessExcessDb, settings.EqMaxCutDb);
        AddCut(bands, corrections, ref count, 4,
            snapshot.Band500HzDb - mean1k2k, settings.EqBoxinessExcessDb, settings.EqMaxCutDb);
        AddCut(bands, corrections, ref count, 6,
            snapshot.Band2kHzDb - mean5001k, settings.EqHarshnessExcessDb, settings.EqMaxCutDb);
        if (!deEsserBusy)
        {
            AddCut(bands, corrections, ref count, 7,
                snapshot.Band4kHzDb - mean5001k, settings.EqHarshnessExcessDb, settings.EqMaxCutDb);
            // Dullness moves both air bands; each one carries a different deficit.
            AddBoost(bands, corrections, ref count, 8,
                snapshot.Band2kHzDb - snapshot.Band8kHzDb,
                settings.EqDullnessDeficitDb, settings.EqMaxBoostDb);
            if (!double.IsNaN(snapshot.Band16kHzDb))
            {
                AddBoost(bands, corrections, ref count, 9,
                    snapshot.Band2kHzDb - snapshot.Band16kHzDb,
                    settings.EqDullnessDeficitDb, settings.EqMaxBoostDb);
            }
        }

        if (count == 0) return null;

        // The spec caps one proposal at 6 dB of total absolute correction. Scaling preserves
        // the relative weight of the rules; truncating in rule order would silently prefer
        // boxiness over harshness because of the order they happen to be checked in.
        double total = 0;
        for (int i = 0; i < count; i++) total += Math.Abs(corrections[i]);
        if (total > settings.EqMaxTotalCorrectionDb)
        {
            double scale = settings.EqMaxTotalCorrectionDb / total;
            for (int i = 0; i < count; i++) corrections[i] *= scale;
        }

        Span<int> outBands = stackalloc int[6];
        Span<double> outFrom = stackalloc double[6];
        Span<double> outTo = stackalloc double[6];
        int outCount = 0;
        double applied = 0;
        for (int i = 0; i < count; i++)
        {
            double correction = TruncateTo(corrections[i], 0.5);
            if (Math.Abs(correction) < 0.5) continue;

            double from = current.Eq[bands[i]];
            double to = Math.Clamp(
                RoundTo(from + correction, 0.5),
                EqParameters.MinGainDb, EqParameters.MaxGainDb);
            if (Math.Abs(to - from) < 0.5) continue;

            outBands[outCount] = bands[i];
            outFrom[outCount] = from;
            outTo[outCount] = to;
            outCount++;
            applied += Math.Abs(to - from);
        }

        if (outCount == 0 || applied < settings.EqMinCorrectionDb) return null;

        var changes = new FieldChange[outCount];
        for (int i = 0; i < outCount; i++)
        {
            changes[i] = new FieldChange($"eq.band{outBands[i]}", outFrom[i], outTo[i]);
        }

        string reason = DescribeEqSound(changes, snapshot, mean1k2k, mean5001k);
        string evidence = DescribeEqEvidence(changes, snapshot, mean1k2k, mean5001k);
        double confidence = Math.Clamp(applied / settings.EqMaxCutDb, 0.4, 1.0);

        return new MixProposal(
            MixProposal.IdFor(deviceId, ProposalKind.EqTilt),
            ProposalKind.EqTilt,
            deviceId,
            changes,
            reason,
            evidence,
            confidence,
            observedAtMs);
    }

    /// <summary>
    /// Propose the de-esser set from peaky sibilance. The trigger is p95 minus median of the
    /// 4-8 kHz / 500 Hz-2 kHz ratio: steady hiss and cymbals raise the average ratio but not the
    /// excess, and the speech-fraction floor is the music guard. The derivation is the spec's:
    /// split 6.5 kHz, threshold p95 sibilance frame level - 4 dB, 4:1, max 6 dB, 0.5 ms attack,
    /// 50 ms release.
    /// </summary>
    public static MixProposal? EvaluateDeEsser(
        string deviceId,
        in AnalysisSnapshot snapshot,
        in StripParameters current,
        CoachSettings settings,
        long observedAtMs)
    {
        if (!snapshot.SibilanceKnown) return null;
        if (double.IsNaN(snapshot.SibilanceExcessDb) || double.IsNaN(snapshot.SibilanceRatioDb)) return null;
        if (snapshot.SpeechFraction < settings.DeEsserSpeechFraction) return null;
        if (snapshot.SibilanceExcessDb < settings.DeEsserMinExcessDb) return null;
        if (!snapshot.SibilanceP95Known || double.IsNaN(snapshot.SibilanceP95Dbfs)) return null;

        DeEsserParameters now = current.DeEsser;
        double threshold = Math.Clamp(
            RoundTo(snapshot.SibilanceP95Dbfs - settings.DeEsserThresholdOffsetDb, 0.5),
            MinDeEsserThresholdDb, MaxDeEsserThresholdDb);
        double amount = Math.Clamp(DeEsserRatio, 1.0, settings.DeEsserMaxAmount);
        double maxReduction = Math.Clamp(DeEsserMaxReductionDb, 0.0, 60.0);
        double split = Math.Clamp(DeEsserSplitHz, 1000.0, 20000.0);
        double attack = Math.Clamp(DeEsserAttackMs, 0.01, 1000.0);
        double release = Math.Clamp(DeEsserReleaseMs, 0.01, 5000.0);

        int count = 0;
        if (!now.Enabled) count++;
        if (Differs(threshold, now.ThresholdDb)) count++;
        if (Differs(amount, now.Ratio)) count++;
        if (Differs(maxReduction, now.MaxReductionDb)) count++;
        if (Differs(split, now.FrequencyHz)) count++;
        if (Differs(attack, now.AttackMs)) count++;
        if (Differs(release, now.ReleaseMs)) count++;
        if (count == 0) return null;

        var changes = new FieldChange[count];
        int i = 0;
        if (!now.Enabled) changes[i++] = new FieldChange("deess.on", 0, 1);
        if (Differs(threshold, now.ThresholdDb)) changes[i++] = new FieldChange("deess.threshold", now.ThresholdDb, threshold);
        if (Differs(amount, now.Ratio)) changes[i++] = new FieldChange("deess.amount", now.Ratio, amount);
        if (Differs(maxReduction, now.MaxReductionDb)) changes[i++] = new FieldChange("deess.maxred", now.MaxReductionDb, maxReduction);
        if (Differs(split, now.FrequencyHz)) changes[i++] = new FieldChange("deess.split", now.FrequencyHz, split);
        if (Differs(attack, now.AttackMs)) changes[i++] = new FieldChange("deess.attack", now.AttackMs, attack);
        if (Differs(release, now.ReleaseMs)) changes[i++] = new FieldChange("deess.release", now.ReleaseMs, release);

        string enable = now.Enabled ? "" : "The de-esser is off; enable it. ";
        string reason =
            $"Sibilance peaks sit {Fmt1(snapshot.SibilanceExcessDb)} dB above their median in the " +
            $"4-8 kHz band (p95 level {Fmt1(snapshot.SibilanceP95Dbfs)} dBFS). {enable}" +
            $"De-ess at {Fmt1(split / 1000.0)} kHz: {Fmt1(amount)}:1, threshold {Fmt1(threshold)} dB, " +
            $"max {Fmt1(maxReduction)} dB, {Fmt1(attack)} ms attack, {Fmt1(release)} ms release.";
        string evidence =
            $"sibilance excess {Fmt1(snapshot.SibilanceExcessDb)} dB (p95 minus median), ratio " +
            $"{Fmt1(snapshot.SibilanceRatioDb)} dB, p95 sibilance level " +
            $"{Fmt1(snapshot.SibilanceP95Dbfs)} dBFS, speech " +
            $"{snapshot.SpeechFraction.ToString("P0", CultureInfo.InvariantCulture)} of the window";
        double confidence = Math.Clamp(
            (snapshot.SibilanceExcessDb - settings.DeEsserMinExcessDb) / 6.0 + 0.4, 0.4, 1.0);

        return new MixProposal(
            MixProposal.IdFor(deviceId, ProposalKind.DeEsser),
            ProposalKind.DeEsser,
            deviceId,
            changes,
            reason,
            evidence,
            confidence,
            observedAtMs);
    }

    /// <summary>
    /// Propose the compressor set when pre-strip crest is high and the stage is either off or
    /// barely working. The derivation is the spec's: threshold = p95(momentary loudness over
    /// speech frames) - 6 dB, 3:1, 10 ms attack, 100 ms release, 6 dB knee, 0 dB makeup.
    /// Enabling an off compressor is part of the proposal and is said out loud in the reason.
    /// </summary>
    public static MixProposal? EvaluateCompressor(
        string deviceId,
        in AnalysisSnapshot snapshot,
        in StripParameters current,
        CoachSettings settings,
        long observedAtMs)
    {
        if (!snapshot.HasCrestFactor || !snapshot.HasShortTerm) return null;
        if (snapshot.ShortTermLufs <= settings.MinShortTermLufs) return null;
        if (snapshot.SpeechFraction < settings.MinSpeechFraction) return null;
        if (snapshot.CrestFactorDb < settings.CompressorMinCrestDb) return null;
        if (!snapshot.MomentaryP95Known || double.IsNaN(snapshot.MomentaryP95Lufs)) return null;

        bool enabled = current.Compressor.Enabled;
        double gainReduction = snapshot.CompressorGainReductionMeanDb;
        if (enabled)
        {
            if (!snapshot.StageStateKnown) return null;
            if (gainReduction <= -settings.CompressorAlreadyCompressingDb) return null;
        }

        CompressorParameters now = current.Compressor;
        double threshold = Math.Clamp(
            RoundTo(snapshot.MomentaryP95Lufs - settings.CompressorThresholdOffsetDb, 0.5),
            MinCompressorThresholdDb, MaxCompressorThresholdDb);
        double ratio = Math.Clamp(CompressorRatio, 1.0, settings.CompressorMaxRatio);
        double attack = Math.Clamp(CompressorAttackMs, 0.01, 1000.0);
        double release = Math.Clamp(
            CompressorReleaseMs, settings.CompressorMinReleaseMs, 5000.0);
        double knee = Math.Clamp(CompressorKneeDb, 0.0, 24.0);
        double makeup = Math.Clamp(CompressorMakeupDb, -12.0, 24.0);

        int count = 0;
        if (!enabled) count++;
        if (Differs(threshold, now.ThresholdDb)) count++;
        if (Differs(ratio, now.Ratio)) count++;
        if (Differs(attack, now.AttackMs)) count++;
        if (Differs(release, now.ReleaseMs)) count++;
        if (Differs(knee, now.KneeDb)) count++;
        if (Differs(makeup, now.MakeupDb)) count++;
        if (count == 0) return null;

        var changes = new FieldChange[count];
        int i = 0;
        if (!enabled) changes[i++] = new FieldChange("comp.on", 0, 1);
        if (Differs(threshold, now.ThresholdDb)) changes[i++] = new FieldChange("comp.threshold", now.ThresholdDb, threshold);
        if (Differs(ratio, now.Ratio)) changes[i++] = new FieldChange("comp.ratio", now.Ratio, ratio);
        if (Differs(attack, now.AttackMs)) changes[i++] = new FieldChange("comp.attack", now.AttackMs, attack);
        if (Differs(release, now.ReleaseMs)) changes[i++] = new FieldChange("comp.release", now.ReleaseMs, release);
        if (Differs(knee, now.KneeDb)) changes[i++] = new FieldChange("comp.knee", now.KneeDb, knee);
        if (Differs(makeup, now.MakeupDb)) changes[i++] = new FieldChange("comp.makeup", now.MakeupDb, makeup);

        string state = enabled
            ? $"the compressor is taking only {Fmt1(Math.Abs(gainReduction))} dB, so peaks are passing"
            : "the compressor is off";
        string enable = enabled ? "" : " Enable it and";
        string reason =
            $"Crest factor is {Fmt1(snapshot.CrestFactorDb)} dB and {state}.{enable} set {Fmt1(ratio)}:1, " +
            $"{Fmt1(attack)} ms attack, {Fmt1(release)} ms release, threshold {Fmt1(threshold)} dB " +
            $"(momentary p95 {Fmt1(snapshot.MomentaryP95Lufs)} LUFS minus {Fmt1(settings.CompressorThresholdOffsetDb)} dB), " +
            $"knee {Fmt1(knee)} dB, makeup {Fmt1(makeup)} dB.";
        string evidence =
            $"crest {Fmt1(snapshot.CrestFactorDb)} dB, momentary p95 {Fmt1(snapshot.MomentaryP95Lufs)} LUFS, " +
            (enabled ? $"compressor GR {Fmt1(gainReduction)} dB, " : "compressor off, ") +
            $"speech {snapshot.SpeechFraction.ToString("P0", CultureInfo.InvariantCulture)} of the window";
        double confidence = Math.Clamp(
            (snapshot.CrestFactorDb - settings.CompressorMinCrestDb) / 6.0 + 0.4, 0.4, 1.0);

        return new MixProposal(
            MixProposal.IdFor(deviceId, ProposalKind.Compressor),
            ProposalKind.Compressor,
            deviceId,
            changes,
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
            MixProposal.IdFor(deviceId, kind),
            kind,
            deviceId,
            new[] { new FieldChange("in.gain", current.InputGainDb, proposed) },
            reason,
            evidence,
            confidence,
            observedAtMs);
    }

    private static void AddCut(
        Span<int> bands,
        Span<double> corrections,
        ref int count,
        int band,
        double excessDb,
        double thresholdDb,
        double maxCutDb)
    {
        if (excessDb < thresholdDb) return;
        AddCandidate(bands, corrections, ref count, band,
            -Math.Min(maxCutDb, excessDb * 0.5));
    }

    private static void AddBoost(
        Span<int> bands,
        Span<double> corrections,
        ref int count,
        int band,
        double deficitDb,
        double thresholdDb,
        double maxBoostDb)
    {
        if (deficitDb < thresholdDb) return;
        AddCandidate(bands, corrections, ref count, band,
            Math.Min(maxBoostDb, deficitDb * 0.25));
    }

    private static void AddCandidate(
        Span<int> bands,
        Span<double> corrections,
        ref int count,
        int band,
        double correction)
    {
        bands[count] = band;
        corrections[count] = correction;
        count++;
    }

    /// <summary>Two field values are the same when they are the same catalogue number.</summary>
    private static bool Differs(double a, double b) => Math.Abs(a - b) > 1e-9;

    private static string DescribeEqSound(
        IReadOnlyList<FieldChange> changes,
        in AnalysisSnapshot snapshot,
        double mean1k2k,
        double mean5001k)
    {
        var text = new StringBuilder("On the 10 s speech average, ");
        for (int i = 0; i < changes.Count; i++)
        {
            int band = BandOf(changes[i].Param);
            bool boost = changes[i].Proposed > changes[i].Current;
            double measured = EqMeasurement(band, snapshot, mean1k2k, mean5001k);
            string reference = boost ? "2 kHz" : band <= 4 ? "1-2 kHz" : "500 Hz-1 kHz";

            if (i > 0) text.Append(i == changes.Count - 1 ? " and " : ", ");
            text.Append(BandLabel(band)).Append(" sits ").Append(Fmt1(Math.Abs(measured)))
                .Append(" dB ").Append(boost ? "below the " : "above the ").Append(reference).Append(" region");
        }

        text.Append(". ");
        for (int i = 0; i < changes.Count; i++)
        {
            int band = BandOf(changes[i].Param);
            bool boost = changes[i].Proposed > changes[i].Current;
            if (i == 0) text.Append(boost ? "Raise " : "Cut ");
            else text.Append(i == changes.Count - 1 ? " and " : ", ").Append(boost ? "raise " : "cut ");
            text.Append(BandLabel(band)).Append(" by ")
                .Append(Fmt1(Math.Abs(changes[i].Proposed - changes[i].Current)))
                .Append(" dB, from ").Append(Fmt1(changes[i].Current))
                .Append(" to ").Append(Fmt1(changes[i].Proposed)).Append(" dB");
        }

        text.Append('.');
        return text.ToString();
    }

    private static string DescribeEqEvidence(
        IReadOnlyList<FieldChange> changes,
        in AnalysisSnapshot snapshot,
        double mean1k2k,
        double mean5001k)
    {
        var text = new StringBuilder();
        for (int i = 0; i < changes.Count; i++)
        {
            int band = BandOf(changes[i].Param);
            bool boost = changes[i].Proposed > changes[i].Current;
            double measured = EqMeasurement(band, snapshot, mean1k2k, mean5001k);
            string reference = boost ? "2 kHz" : band <= 4 ? "1-2 kHz" : "500 Hz-1 kHz";
            if (i > 0) text.Append(", ");
            text.Append(BandLabel(band)).Append(' ')
                .Append(Fmt1(Math.Abs(measured))).Append(" dB ")
                .Append(boost ? "below the " : "above the ").Append(reference).Append(" region");
        }

        text.Append(", speech ")
            .Append(snapshot.SpeechFraction.ToString("P0", CultureInfo.InvariantCulture))
            .Append(" of the window, 10 s speech average (not a transient); current ");
        for (int i = 0; i < changes.Count; i++)
        {
            if (i > 0) text.Append(", ");
            text.Append(BandLabel(BandOf(changes[i].Param))).Append(' ')
                .Append(Fmt1(changes[i].Current)).Append(" dB");
        }

        return text.ToString();
    }

    private static double EqMeasurement(
        int band,
        in AnalysisSnapshot snapshot,
        double mean1k2k,
        double mean5001k) => band switch
        {
            3 => snapshot.Band250HzDb - mean1k2k,
            4 => snapshot.Band500HzDb - mean1k2k,
            6 => snapshot.Band2kHzDb - mean5001k,
            7 => snapshot.Band4kHzDb - mean5001k,
            8 => snapshot.Band2kHzDb - snapshot.Band8kHzDb,
            9 => snapshot.Band2kHzDb - snapshot.Band16kHzDb,
            _ => 0,
        };

    private static int BandOf(string param) => param.Length > 0 ? param[^1] - '0' : -1;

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

    /// <summary>Rounds toward zero, so a scaled EQ set can never round past its 6 dB cap.</summary>
    private static double TruncateTo(double value, double step) =>
        Math.Truncate(value / step) * step;

    private static string Fmt0(double value) =>
        value.ToString("0", CultureInfo.InvariantCulture);

    private static string Fmt1(double value) =>
        value.ToString("0.0", CultureInfo.InvariantCulture);
}
