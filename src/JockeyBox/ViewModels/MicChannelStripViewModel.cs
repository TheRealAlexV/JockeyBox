using System;
using System.Globalization;
using System.Runtime.CompilerServices;
using CommunityToolkit.Mvvm.ComponentModel;
using JockeyBox.Audio.Graph;
using JockeyBox.Dsp;
using JockeyBox.Dsp.Analysis;
using JockeyBox.Dsp.Reverb;

namespace JockeyBox.ViewModels;

/// <summary>
/// One capture device's channel strip, as the rack in the main window sees it: ten EQ bands,
/// the two band limits, gate, compressor, limiter, the reverb send and the per-strip bypass.
///
/// <para><b>Values.</b> Every property reads the last <see cref="StripParameters"/> the engine
/// reported through <see cref="MainViewModel.RefreshChannelStripsFromTick"/>. Nothing here is
/// invented: a strip that has never been touched holds <see cref="StripParameters.Neutral"/>,
/// which is what the engine applies for a device with no stored entry.</para>
///
/// <para><b>Writes.</b> A setter updates the local copy and hands one named field to
/// <see cref="MainViewModel.WriteStrip"/>, which queues a single guarded write on the
/// engine's render queue - the same path the HTTP API uses. This class never touches a
/// filter, and never rewrites a field the user did not move.</para>
/// </summary>
public sealed partial class MicChannelStripViewModel : ObservableObject
{
    private readonly Action<string, FieldWrite> _write;
    private StripParameters _p = StripParameters.Neutral;

    public MicChannelStripViewModel(string deviceId, string name, Action<string, FieldWrite> write)
    {
        DeviceId = deviceId;
        _write = write;
        _name = name;
    }

    public string DeviceId { get; }

    // ---------------------------------------------------------------- strip row

    [ObservableProperty] private string _name;
    [ObservableProperty] private bool _isSelected;

    /// <summary>True while the capture is running; false reads as "not connected" in the row.</summary>
    [ObservableProperty] private bool _isOpen;

    /// <summary>Peak, 0..1, decayed by the 20 Hz tick.</summary>
    [ObservableProperty] private double _peak;

    /// <summary>Frames this strip's own chain costs: 0 with every stage off, 240 with a limiter.</summary>
    [ObservableProperty] private int _chainFrames;

    /// <summary>Frames the mixer adds so this strip lines up with the slowest one.</summary>
    [ObservableProperty] private int _padFrames;

    /// <summary>Peak bar width in pixels; the 56 px track never moves, so the row never reflows.</summary>
    public double MeterWidth => Math.Clamp(Peak, 0, 1) * 56.0;

    /// <summary>"240 f · pad 0 f" is drawn as two reserved columns in XAML, not as this string.</summary>
    public bool HasLatency => ChainFrames > 0 || PadFrames > 0;

    partial void OnPeakChanged(double value) => OnPropertyChanged(nameof(MeterWidth));

    // ---------------------------------------------------------------- loudness

    /// <summary>
    /// Momentary loudness at or above this reads as hot. A vocal sitting comfortably sits
    /// near -15 LUFS momentary; -9 is 6 dB above that, where the next thing to happen is a
    /// clipped consonant rather than a louder singer.
    /// </summary>
    private const double HotMomentaryLufs = -9.0;

    /// <summary>Snapshot age past which the readout is marked stale rather than live.</summary>
    internal const long StaleAfterMs = 2_000;

    private long _analysisVersion = -1;

    /// <summary>True when the shown snapshot is older than <see cref="StaleAfterMs"/>: the
    /// numbers are the last known values, not a live reading.</summary>
    [ObservableProperty] private bool _isAnalysisStale;

    /// <summary>400 ms loudness, one decimal, or "n/a" until the analysis has a block.</summary>
    [ObservableProperty] private string _momentaryText = LoudnessFormat.Missing;

    /// <summary>3 s loudness, one decimal, or "n/a".</summary>
    [ObservableProperty] private string _shortTermText = LoudnessFormat.Missing;

    /// <summary>True peak in dBTP, one decimal, or "n/a".</summary>
    [ObservableProperty] private string _truePeakText = LoudnessFormat.Missing;

    /// <summary>True when the strip is running hot; the value also carries a "!" so the
    /// state survives a reader who cannot tell the warning colour from the normal one.</summary>
    [ObservableProperty] private bool _isHot;

    /// <summary>The full reading, for the tooltip: the three face values plus what does not
    /// earn space on a 110 px cell.</summary>
    [ObservableProperty] private string _analysisTip = "No measurement yet";

    /// <summary>
    /// Take the latest published snapshot for this strip. The coach publishes once per
    /// processed block and the UI ticks 20 times a second, so a snapshot already rendered is
    /// skipped by its version: no string is built for a reading that has not changed.
    /// <para>A null snapshot means the strip has not completed a block, which is a real
    /// state (just opened, or a device with no input) and reads "n/a", never zero.</para>
    /// </summary>
    public void ApplyAnalysis(AnalysisSnapshot? analysis)
    {
        if (analysis is not { } snapshot)
        {
            IsAnalysisStale = false;
            if (_analysisVersion == -1) return;
            _analysisVersion = -1;
            MomentaryText = ShortTermText = TruePeakText = LoudnessFormat.Missing;
            IsHot = false;
            AnalysisTip = "No measurement yet: this strip has not processed a block.";
            return;
        }

        // A frozen snapshot is not a live reading. The version dedupe below would otherwise
        // keep painting the last numbers as if they were current, which is exactly what a
        // stopped analysis thread looks like.
        bool stale = Environment.TickCount64 - snapshot.TimestampMs > StaleAfterMs;
        if (stale && !IsAnalysisStale)
        {
            AnalysisTip = $"No fresh analysis for over {StaleAfterMs / 1000} s: this reading is not live.\n" + AnalysisTip;
        }
        IsAnalysisStale = stale;

        if (snapshot.Version == _analysisVersion) return;
        _analysisVersion = snapshot.Version;

        IsHot = LoudnessFormat.IsNumber(snapshot.MomentaryLufs)
            && snapshot.MomentaryLufs >= HotMomentaryLufs;

        string momentary = LoudnessFormat.Number(snapshot.MomentaryLufs);
        MomentaryText = IsHot ? momentary + "!" : momentary;
        ShortTermText = LoudnessFormat.Number(snapshot.ShortTermLufs);
        TruePeakText = LoudnessFormat.Number(snapshot.TruePeakDbtp);

        AnalysisTip =
            $"Loudness {LoudnessFormat.WithUnit(snapshot.MomentaryLufs, "LUFS")} momentary (400 ms)"
            + $", {LoudnessFormat.WithUnit(snapshot.ShortTermLufs, "LUFS")} short-term (3 s)"
            + (snapshot.IntegratedMeaningful
                ? $", {LoudnessFormat.WithUnit(snapshot.IntegratedLufs, "LUFS")} integrated"
                : ", integrated n/a")
            + $"\nPeak {LoudnessFormat.WithUnit(snapshot.TruePeakDbtp, "dBTP")} true"
            + $", {LoudnessFormat.WithUnit(snapshot.SamplePeakDbfs, "dBFS")} sample"
            + $"\nNoise floor "
            + (snapshot.NoiseFloorKnown ? LoudnessFormat.WithUnit(snapshot.NoiseFloorDbfs, "dBFS") : LoudnessFormat.Missing)
            + $", crest {LoudnessFormat.WithUnit(snapshot.CrestFactorDb, "dB")}"
            + (IsHot ? "\nHot: momentary is at or above -9 LUFS" : string.Empty);
    }

    /// <summary>Take the engine's applied value. No-op when it is what we already show, so a
    /// slider drag does not get its own value written back over it mid-gesture.</summary>
    public void Apply(StripParameters parameters)
    {
        if (parameters == _p) return;
        _p = parameters;
        OnPropertyChanged(string.Empty);
    }

    // ---------------------------------------------------------------- writes

    private void Write(string param, bool value, [CallerMemberName] string? name = null) =>
        Write(param, value ? 1 : 0, name);

    /// <summary>One named field: update the local copy, then queue that field alone.</summary>
    private void Write(string param, double value, [CallerMemberName] string? name = null)
    {
        ParamDef? def = StripCatalogue.Find(param);
        if (def == null) return;

        _p = def.Set(_p, value);
        _write(DeviceId, new FieldWrite(param, null, value));
        OnPropertyChanged(name);
    }

    // ---------------------------------------------------------------- input gain

    /// <summary>
    /// Head of the chain: <c>GainStage</c> is the first stage, so this number is the first
    /// thing the signal meets. 0 dB takes the stage out of circuit and is bit-identical to
    /// not having it, which is why the value snaps to a 0.5 dB lattice - zero is a step the
    /// arrows land on, not a position a drag has to hit.
    /// </summary>
    public double InputGainDb
    {
        get => _p.InputGainDb;
        set
        {
            // Clamp, then land on the 0.5 grid, then take the zero detent: 0 dB is the
            // stage out of circuit, so it has to be reachable in one step from beside it
            // rather than only by dragging past it.
            double stepped = Math.Clamp(value, StripParameters.MinInputGainDb, StripParameters.MaxInputGainDb);
            stepped = Math.Round(stepped * 2, MidpointRounding.AwayFromZero) / 2;
            if (Math.Abs(stepped) < 0.25) stepped = 0;
            Write("in.gain", stepped);
            OnPropertyChanged(nameof(GainText));
            OnPropertyChanged(nameof(IsGainActive));
        }
    }

    /// <summary>"0.0" at rest, otherwise always signed: the sign, not the colour, is what says the stage is in.</summary>
    public string GainText => _p.InputGainDb == 0
        ? "0.0"
        : _p.InputGainDb.ToString("+0.0;-0.0", CultureInfo.InvariantCulture);

    /// <summary>True when the stage changes the signal. Colour is the second cue here, never the only one.</summary>
    public bool IsGainActive => _p.InputGainDb != 0;

    /// <summary>One step, 0.5 dB by default; a held nudge button repeats it and the arrow keys call it.</summary>
    public void NudgeGain(double delta) => InputGainDb = _p.InputGainDb + delta;

    // ---------------------------------------------------------------- bypass

    public bool Bypass
    {
        get => _p.MasterBypass;
        set => Write("bypass", value);
    }

    // ---------------------------------------------------------------- EQ (10 ISO octave bands)

    public double Eq31Db { get => _p.Eq.Gain31Db; set => Write("eq.band0", value); }
    public double Eq63Db { get => _p.Eq.Gain63Db; set => Write("eq.band1", value); }
    public double Eq125Db { get => _p.Eq.Gain125Db; set => Write("eq.band2", value); }
    public double Eq250Db { get => _p.Eq.Gain250Db; set => Write("eq.band3", value); }
    public double Eq500Db { get => _p.Eq.Gain500Db; set => Write("eq.band4", value); }
    public double Eq1kDb { get => _p.Eq.Gain1kDb; set => Write("eq.band5", value); }
    public double Eq2kDb { get => _p.Eq.Gain2kDb; set => Write("eq.band6", value); }
    public double Eq4kDb { get => _p.Eq.Gain4kDb; set => Write("eq.band7", value); }
    public double Eq8kDb { get => _p.Eq.Gain8kDb; set => Write("eq.band8", value); }
    public double Eq16kDb { get => _p.Eq.Gain16kDb; set => Write("eq.band9", value); }

    // ---------------------------------------------------------------- band limits

    public bool HighPassOn { get => _p.HighPass.Enabled; set => Write("hp.on", value); }
    public double HighPassHz { get => _p.HighPass.FrequencyHz; set => Write("hp.freq", value); }
    public bool LowPassOn { get => _p.LowPass.Enabled; set => Write("lp.on", value); }
    public double LowPassHz { get => _p.LowPass.FrequencyHz; set => Write("lp.freq", value); }

    /// <summary>
    /// Fader positions for the corners and the millisecond times. These are the only controls
    /// whose useful range spans more than two decades (20..24000 Hz, 0.01..5000 ms); on a
    /// linear throw the whole useful band of a voice filter sits in the first two pixels. The
    /// fader is logarithmic, the readout still shows the value the engine holds.
    /// </summary>
    public double HighPassSlider
    {
        get => PositionOf(_p.HighPass.FrequencyHz, FilterParameters.MinFrequencyHz, FilterParameters.MaxFrequencyHz);
        set => HighPassHz = ValueOf(value, FilterParameters.MinFrequencyHz, FilterParameters.MaxFrequencyHz);
    }

    public double LowPassSlider
    {
        get => PositionOf(_p.LowPass.FrequencyHz, FilterParameters.MinFrequencyHz, FilterParameters.MaxFrequencyHz);
        set => LowPassHz = ValueOf(value, FilterParameters.MinFrequencyHz, FilterParameters.MaxFrequencyHz);
    }

    public double GateAttackSlider
    {
        get => PositionOf(_p.Gate.AttackMs, 0.01, 1000);
        set => GateAttackMs = ValueOf(value, 0.01, 1000);
    }

    public double GateReleaseSlider
    {
        get => PositionOf(_p.Gate.ReleaseMs, 0.01, 5000);
        set => GateReleaseMs = ValueOf(value, 0.01, 5000);
    }

    public double CompAttackSlider
    {
        get => PositionOf(_p.Compressor.AttackMs, 0.01, 1000);
        set => CompAttackMs = ValueOf(value, 0.01, 1000);
    }

    public double CompReleaseSlider
    {
        get => PositionOf(_p.Compressor.ReleaseMs, 0.01, 5000);
        set => CompReleaseMs = ValueOf(value, 0.01, 5000);
    }

    public double LimiterReleaseSlider
    {
        get => PositionOf(_p.Limiter.ReleaseMs, 1, 1000);
        set => LimiterReleaseMs = ValueOf(value, 1, 1000);
    }

    public double DeEsserSplitSlider
    {
        get => PositionOf(_p.DeEsser.FrequencyHz, 1000, 20000);
        set => DeEsserFrequencyHz = ValueOf(value, 1000, 20000);
    }

    public double DeEsserAttackSlider
    {
        get => PositionOf(_p.DeEsser.AttackMs, 0.01, 1000);
        set => DeEsserAttackMs = ValueOf(value, 0.01, 1000);
    }

    public double DeEsserReleaseSlider
    {
        get => PositionOf(_p.DeEsser.ReleaseMs, 0.01, 5000);
        set => DeEsserReleaseMs = ValueOf(value, 0.01, 5000);
    }

    /// <summary>
    /// The sidechain band, as two sliders that cannot cross. Each slider's bound is derived
    /// from the other's current value, so WPF's own coercion stops an overlap before it is
    /// written; the setter clamps once more for the drag that lands exactly on the bound.
    /// The panel has no dual-handle slider, and adding one would mean a new control template,
    /// so the pair is two ordinary RackRows with a moving bound.
    /// </summary>
    public double DeEsserSidechainLowSlider
    {
        get => PositionOf(_p.DeEsser.SidechainLowHz, 20, 20000);
        set
        {
            DeEsserSidechainLowHz = Math.Min(ValueOf(value, 20, 20000), _p.DeEsser.SidechainHighHz);
            OnPropertyChanged(nameof(DeEsserSidechainHighSliderMin));
        }
    }

    public double DeEsserSidechainLowSliderMax => PositionOf(_p.DeEsser.SidechainHighHz, 20, 20000);

    public double DeEsserSidechainHighSlider
    {
        get => PositionOf(_p.DeEsser.SidechainHighHz, 20, 24000);
        set
        {
            DeEsserSidechainHighHz = Math.Max(ValueOf(value, 20, 24000), _p.DeEsser.SidechainLowHz);
            OnPropertyChanged(nameof(DeEsserSidechainLowSliderMax));
        }
    }

    public double DeEsserSidechainHighSliderMin => PositionOf(_p.DeEsser.SidechainLowHz, 20, 24000);

    private static double PositionOf(double value, double min, double max) =>
        Math.Log(Math.Clamp(value, min, max) / min) / Math.Log(max / min);

    private static double ValueOf(double position, double min, double max) =>
        min * Math.Pow(max / min, Math.Clamp(position, 0, 1));

    // ---------------------------------------------------------------- gate

    public bool GateOn { get => _p.Gate.Enabled; set => Write("gate.on", value); }
    public double GateThresholdDb { get => _p.Gate.ThresholdDb; set => Write("gate.threshold", value); }
    public double GateHysteresisDb { get => _p.Gate.HysteresisDb; set => Write("gate.hysteresis", value); }
    public double GateAttackMs { get => _p.Gate.AttackMs; set => Write("gate.attack", value); }
    public double GateReleaseMs { get => _p.Gate.ReleaseMs; set => Write("gate.release", value); }
    public double GateHoldMs { get => _p.Gate.HoldMs; set => Write("gate.hold", value); }
    public double GateFloorDb { get => _p.Gate.FloorDb; set => Write("gate.floor", value); }

    // ---------------------------------------------------------------- compressor

    public bool CompressorOn { get => _p.Compressor.Enabled; set => Write("comp.on", value); }
    public double CompThresholdDb { get => _p.Compressor.ThresholdDb; set => Write("comp.threshold", value); }
    public double CompRatio { get => _p.Compressor.Ratio; set => Write("comp.ratio", value); }
    public double CompAttackMs { get => _p.Compressor.AttackMs; set => Write("comp.attack", value); }
    public double CompReleaseMs { get => _p.Compressor.ReleaseMs; set => Write("comp.release", value); }
    public double CompKneeDb { get => _p.Compressor.KneeDb; set => Write("comp.knee", value); }
    public double CompMakeupDb { get => _p.Compressor.MakeupDb; set => Write("comp.makeup", value); }

    // ---------------------------------------------------------------- de-esser

    public bool DeEsserOn { get => _p.DeEsser.Enabled; set => Write("deess.on", value); }
    public double DeEsserFrequencyHz { get => _p.DeEsser.FrequencyHz; set => Write("deess.split", value); }
    public double DeEsserThresholdDb { get => _p.DeEsser.ThresholdDb; set => Write("deess.threshold", value); }
    public double DeEsserRatio { get => _p.DeEsser.Ratio; set => Write("deess.amount", value); }
    public double DeEsserAttackMs { get => _p.DeEsser.AttackMs; set => Write("deess.attack", value); }
    public double DeEsserReleaseMs { get => _p.DeEsser.ReleaseMs; set => Write("deess.release", value); }
    public double DeEsserMaxReductionDb { get => _p.DeEsser.MaxReductionDb; set => Write("deess.maxred", value); }
    public double DeEsserSidechainLowHz { get => _p.DeEsser.SidechainLowHz; set => Write("deess.sidechain.low", value); }
    public double DeEsserSidechainHighHz { get => _p.DeEsser.SidechainHighHz; set => Write("deess.sidechain.high", value); }

    // ---------------------------------------------------------------- limiter

    public bool LimiterOn { get => _p.Limiter.Enabled; set => Write("limiter.on", value); }
    public double LimiterCeilingDb { get => _p.Limiter.CeilingDb; set => Write("limiter.ceiling", value); }
    public double LimiterReleaseMs { get => _p.Limiter.ReleaseMs; set => Write("limiter.release", value); }

    // ---------------------------------------------------------------- reverb send

    public bool ReverbOn { get => _p.Reverb.On; set => Write("rev.on", value); }
    public double ReverbSize { get => _p.Reverb.Size; set => Write("rev.size", value); }
    public double ReverbWet { get => _p.Reverb.Wet; set => Write("rev.wet", value); }

    // ---------------------------------------------------------------- pitch shifter

    public bool PitchShiftOn { get => _p.PitchShift.On; set => Write("pitch.on", value); }
    public double PitchShiftSemitones { get => _p.PitchShift.Semitones; set => Write("pitch.semitones", value); }

    // ---------------------------------------------------------------- noise suppression

    public bool NoiseSuppressionOn { get => _p.Noise.Enabled; set => Write("denoise.on", value); }
    public double NoiseSuppressionMix { get => _p.Noise.Mix; set => Write("denoise.mix", value); }

    // ---------------------------------------------------------------- reset to neutral

    /// <summary>
    /// Double-click on a value: return that one parameter to the value it has in the
    /// transparent strip. <paramref name="key"/> is the control's Tag, so the XAML stays
    /// declarative and the mapping lives in one switch.
    /// </summary>
    public void ResetParameter(string? key)
    {
        switch (key)
        {
            case "eq.0": Eq31Db = 0; break;
            case "eq.1": Eq63Db = 0; break;
            case "eq.2": Eq125Db = 0; break;
            case "eq.3": Eq250Db = 0; break;
            case "eq.4": Eq500Db = 0; break;
            case "eq.5": Eq1kDb = 0; break;
            case "eq.6": Eq2kDb = 0; break;
            case "eq.7": Eq4kDb = 0; break;
            case "eq.8": Eq8kDb = 0; break;
            case "eq.9": Eq16kDb = 0; break;

            // The band limits are neutral wide open, and their neutral corners are the
            // frequencies StripParameters.Neutral parks them at.
            case "hp.freq": HighPassHz = HighPassFilter.TransparentFrequencyHz; break;
            case "lp.freq": LowPassHz = LowPassFilter.TransparentFrequencyHz; break;

            // Gate and compressor values reset to their shipped defaults; the on/off is a
            // switch, not a value, and double-clicking it does nothing.
            case "gate.threshold": GateThresholdDb = new GateParameters(Enabled: false).ThresholdDb; break;
            case "gate.hysteresis": GateHysteresisDb = new GateParameters(Enabled: false).HysteresisDb; break;
            case "gate.attack": GateAttackMs = new GateParameters(Enabled: false).AttackMs; break;
            case "gate.release": GateReleaseMs = new GateParameters(Enabled: false).ReleaseMs; break;
            case "gate.hold": GateHoldMs = new GateParameters(Enabled: false).HoldMs; break;
            case "gate.floor": GateFloorDb = new GateParameters(Enabled: false).FloorDb; break;

            case "comp.threshold": CompThresholdDb = new CompressorParameters(Enabled: false).ThresholdDb; break;
            case "comp.ratio": CompRatio = new CompressorParameters(Enabled: false).Ratio; break;
            case "comp.attack": CompAttackMs = new CompressorParameters(Enabled: false).AttackMs; break;
            case "comp.release": CompReleaseMs = new CompressorParameters(Enabled: false).ReleaseMs; break;
            case "comp.knee": CompKneeDb = new CompressorParameters(Enabled: false).KneeDb; break;
            case "comp.makeup": CompMakeupDb = new CompressorParameters(Enabled: false).MakeupDb; break;

            // De-essing ships off, splitting at 6 kHz and holding 4:1, so a double-click
            // returns a stage someone has pulled back to where the strip ships.
            case "deess.on": DeEsserOn = DeEsserParameters.Neutral.Enabled; break;
            case "deess.threshold": DeEsserThresholdDb = DeEsserParameters.Neutral.ThresholdDb; break;
            case "deess.amount": DeEsserRatio = DeEsserParameters.Neutral.Ratio; break;
            case "deess.split": DeEsserFrequencyHz = DeEsserParameters.Neutral.FrequencyHz; break;
            case "deess.attack": DeEsserAttackMs = DeEsserParameters.Neutral.AttackMs; break;
            case "deess.release": DeEsserReleaseMs = DeEsserParameters.Neutral.ReleaseMs; break;
            case "deess.maxred": DeEsserMaxReductionDb = DeEsserParameters.Neutral.MaxReductionDb; break;
            case "deess.sidechain.low": DeEsserSidechainLowHz = DeEsserParameters.Neutral.SidechainLowHz; break;
            case "deess.sidechain.high": DeEsserSidechainHighHz = DeEsserParameters.Neutral.SidechainHighHz; break;

            case "limiter.ceiling": LimiterCeilingDb = new LimiterParameters(Enabled: false).CeilingDb; break;
            case "limiter.release": LimiterReleaseMs = new LimiterParameters(Enabled: false).ReleaseMs; break;

            // The reverb send's neutral state is off at size 0.5 and wet 0, so a double-click
            // returns a stage someone has pulled back to where the strip ships.
            case "rev.on": ReverbOn = ReverbParameters.Neutral.On; break;
            case "rev.size": ReverbSize = ReverbParameters.Neutral.Size; break;
            case "rev.wet": ReverbWet = ReverbParameters.Neutral.Wet; break;

            // Pitch ships off and centred: zero semitones is the bit-transparent state.
            case "pitch.on": PitchShiftOn = PitchShiftParameters.Neutral.On; break;
            case "pitch.semitones": PitchShiftSemitones = PitchShiftParameters.Neutral.Semitones; break;

            // The denoiser ships off with the blend fully wet, so a double-click gives back
            // the stage as the strip ships it: a plain on/off until someone dials it back.
            case "denoise.on": NoiseSuppressionOn = NoiseSuppressionParameters.Neutral.Enabled; break;
            case "denoise.mix": NoiseSuppressionMix = NoiseSuppressionParameters.Neutral.Mix; break;
        }
    }
}
