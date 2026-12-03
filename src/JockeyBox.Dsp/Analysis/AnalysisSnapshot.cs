namespace JockeyBox.Dsp.Analysis;

/// <summary>
/// One immutable reading of a single mic strip, as published by
/// <see cref="StripAnalysis"/>. It is a value type so a reader can copy the latest published
/// value without heap traffic; unknown measurements are <see cref="double.NaN"/>, never zero.
/// <para>
/// <see cref="Version"/> advances once per processed block and <see cref="TimestampMs"/> is
/// monotonic (<see cref="System.Environment.TickCount64"/>), so a consumer can tell a fresh
/// snapshot from a stale one. <see cref="FramesProcessed"/> is the cumulative frame count and
/// is written in the same publication as <see cref="Version"/>, which lets a concurrent reader
/// prove it copied one whole snapshot rather than a torn mix of two.
/// </para>
/// </summary>
public readonly struct AnalysisSnapshot
{
    public AnalysisSnapshot(
        long version,
        long timestampMs,
        long framesProcessed,
        double momentaryLufs,
        double shortTermLufs,
        double integratedLufs,
        bool integratedMeaningful,
        double truePeakDbtp,
        double samplePeakDbfs,
        double noiseFloorDbfs,
        bool noiseFloorKnown,
        double crestFactorDb,
        double band31HzDb = double.NaN,
        double band63HzDb = double.NaN,
        double band125HzDb = double.NaN,
        double band250HzDb = double.NaN,
        double band500HzDb = double.NaN,
        double band1kHzDb = double.NaN,
        double band2kHzDb = double.NaN,
        double band4kHzDb = double.NaN,
        double band8kHzDb = double.NaN,
        double band16kHzDb = double.NaN,
        bool spectralBandsKnown = false,
        double sibilanceRatioDb = double.NaN,
        double sibilanceExcessDb = double.NaN,
        bool sibilanceKnown = false,
        double speechFraction = double.NaN,
        bool speechKnown = false,
        double gateGainReductionMeanDb = double.NaN,
        double gateGainReductionPeakDb = double.NaN,
        double compressorGainReductionMeanDb = double.NaN,
        double compressorGainReductionPeakDb = double.NaN,
        double deEsserGainReductionMeanDb = double.NaN,
        double deEsserGainReductionPeakDb = double.NaN,
        double limiterGainReductionMeanDb = double.NaN,
        double limiterGainReductionPeakDb = double.NaN,
        double gateOpenRatio = double.NaN,
        bool stageStateKnown = false,
        double momentaryP95Lufs = double.NaN,
        bool momentaryP95Known = false,
        double sibilanceP95Dbfs = double.NaN,
        bool sibilanceP95Known = false)
    {
        Version = version;
        TimestampMs = timestampMs;
        FramesProcessed = framesProcessed;
        MomentaryLufs = momentaryLufs;
        ShortTermLufs = shortTermLufs;
        IntegratedLufs = integratedLufs;
        IntegratedMeaningful = integratedMeaningful;
        TruePeakDbtp = truePeakDbtp;
        SamplePeakDbfs = samplePeakDbfs;
        NoiseFloorDbfs = noiseFloorDbfs;
        NoiseFloorKnown = noiseFloorKnown;
        CrestFactorDb = crestFactorDb;
        Band31HzDb = band31HzDb;
        Band63HzDb = band63HzDb;
        Band125HzDb = band125HzDb;
        Band250HzDb = band250HzDb;
        Band500HzDb = band500HzDb;
        Band1kHzDb = band1kHzDb;
        Band2kHzDb = band2kHzDb;
        Band4kHzDb = band4kHzDb;
        Band8kHzDb = band8kHzDb;
        Band16kHzDb = band16kHzDb;
        SpectralBandsKnown = spectralBandsKnown;
        SibilanceRatioDb = sibilanceRatioDb;
        SibilanceExcessDb = sibilanceExcessDb;
        SibilanceKnown = sibilanceKnown;
        SpeechFraction = speechFraction;
        SpeechKnown = speechKnown;
        GateGainReductionMeanDb = gateGainReductionMeanDb;
        GateGainReductionPeakDb = gateGainReductionPeakDb;
        CompressorGainReductionMeanDb = compressorGainReductionMeanDb;
        CompressorGainReductionPeakDb = compressorGainReductionPeakDb;
        DeEsserGainReductionMeanDb = deEsserGainReductionMeanDb;
        DeEsserGainReductionPeakDb = deEsserGainReductionPeakDb;
        LimiterGainReductionMeanDb = limiterGainReductionMeanDb;
        LimiterGainReductionPeakDb = limiterGainReductionPeakDb;
        GateOpenRatio = gateOpenRatio;
        StageStateKnown = stageStateKnown;
        MomentaryP95Lufs = momentaryP95Lufs;
        MomentaryP95Known = momentaryP95Known;
        SibilanceP95Dbfs = sibilanceP95Dbfs;
        SibilanceP95Known = sibilanceP95Known;
    }

    /// <summary>Monotonic publication counter; advances once per processed block.</summary>
    public long Version { get; }

    /// <summary>Monotonic timestamp of the publication (<see cref="System.Environment.TickCount64"/>).</summary>
    public long TimestampMs { get; }

    /// <summary>Cumulative frames fed to the strip at publication time.</summary>
    public long FramesProcessed { get; }

    /// <summary>400 ms momentary loudness in LUFS, or NaN before the first block.</summary>
    public double MomentaryLufs { get; }

    /// <summary>3 s short-term loudness in LUFS, or NaN before the first block.</summary>
    public double ShortTermLufs { get; }

    /// <summary>Gated integrated loudness in LUFS, or NaN before the first block.</summary>
    public double IntegratedLufs { get; }

    /// <summary>
    /// True once at least 60 s of audio has been measured: below that the integrated figure is
    /// not meaningful for a live mic (EBU Tech 3342 does not define loudness range under 60 s).
    /// </summary>
    public bool IntegratedMeaningful { get; }

    /// <summary>True peak in dBTP, or NaN before the first block.</summary>
    public double TruePeakDbtp { get; }

    /// <summary>Sample peak in dBFS, or NaN before the first block.</summary>
    public double SamplePeakDbfs { get; }

    /// <summary>Noise-floor estimate in dBFS; only valid when <see cref="NoiseFloorKnown"/>.</summary>
    public double NoiseFloorDbfs { get; }

    /// <summary>True when enough history (>= 5 s of 50 ms frames) exists for a floor estimate.</summary>
    public bool NoiseFloorKnown { get; }

    /// <summary>Crest factor of the last block in dB (sample peak minus RMS), or NaN.</summary>
    public double CrestFactorDb { get; }

    /// <summary>True when the momentary figure is a real measurement.</summary>
    public bool HasMomentary => !double.IsNaN(MomentaryLufs);

    /// <summary>True when the short-term figure is a real measurement.</summary>
    public bool HasShortTerm => !double.IsNaN(ShortTermLufs);

    /// <summary>True when a true-peak figure exists.</summary>
    public bool HasTruePeak => !double.IsNaN(TruePeakDbtp);

    /// <summary>True when a crest factor exists.</summary>
    public bool HasCrestFactor => !double.IsNaN(CrestFactorDb);

    /// <summary>Octave band level in dBFS, or NaN; only valid when <see cref="SpectralBandsKnown"/>.</summary>
    public double Band31HzDb { get; }

    /// <summary>Octave band level in dBFS, or NaN; only valid when <see cref="SpectralBandsKnown"/>.</summary>
    public double Band63HzDb { get; }

    /// <summary>Octave band level in dBFS, or NaN; only valid when <see cref="SpectralBandsKnown"/>.</summary>
    public double Band125HzDb { get; }

    /// <summary>Octave band level in dBFS, or NaN; only valid when <see cref="SpectralBandsKnown"/>.</summary>
    public double Band250HzDb { get; }

    /// <summary>Octave band level in dBFS, or NaN; only valid when <see cref="SpectralBandsKnown"/>.</summary>
    public double Band500HzDb { get; }

    /// <summary>Octave band level in dBFS, or NaN; only valid when <see cref="SpectralBandsKnown"/>.</summary>
    public double Band1kHzDb { get; }

    /// <summary>Octave band level in dBFS, or NaN; only valid when <see cref="SpectralBandsKnown"/>.</summary>
    public double Band2kHzDb { get; }

    /// <summary>Octave band level in dBFS, or NaN; only valid when <see cref="SpectralBandsKnown"/>.</summary>
    public double Band4kHzDb { get; }

    /// <summary>Octave band level in dBFS, or NaN; only valid when <see cref="SpectralBandsKnown"/>.</summary>
    public double Band8kHzDb { get; }

    /// <summary>Octave band level in dBFS, or NaN; only valid when <see cref="SpectralBandsKnown"/>.</summary>
    public double Band16kHzDb { get; }

    /// <summary>True once >= 1 s of speech frames has populated the 10 s band average.</summary>
    public bool SpectralBandsKnown { get; }

    /// <summary>Median per-frame 4-8 kHz / 500 Hz-2 kHz ratio over the trailing 3 s, in dB, or NaN.</summary>
    public double SibilanceRatioDb { get; }

    /// <summary>p95 minus median of the per-frame 4-8 kHz / 500 Hz-2 kHz ratio, in dB, or NaN.</summary>
    public double SibilanceExcessDb { get; }

    /// <summary>True when enough (>= 1 s) speech frames exist for a sibilance figure.</summary>
    public bool SibilanceKnown { get; }

    /// <summary>Fraction of the trailing 3 s of 50 ms frames marked speech, or NaN.</summary>
    public double SpeechFraction { get; }

    /// <summary>True once >= 1 s of frames exists for a speech fraction.</summary>
    public bool SpeechKnown { get; }

    /// <summary>Mean gate gain reduction over the trailing 3 s in dB, or NaN.</summary>
    public double GateGainReductionMeanDb { get; }

    /// <summary>Peak (most negative) gate gain reduction over the trailing 3 s in dB, or NaN.</summary>
    public double GateGainReductionPeakDb { get; }

    /// <summary>Mean compressor gain reduction over the trailing 3 s in dB, or NaN.</summary>
    public double CompressorGainReductionMeanDb { get; }

    /// <summary>Peak (most negative) compressor gain reduction over the trailing 3 s in dB, or NaN.</summary>
    public double CompressorGainReductionPeakDb { get; }

    /// <summary>Mean de-esser gain reduction over the trailing 3 s in dB, or NaN.</summary>
    public double DeEsserGainReductionMeanDb { get; }

    /// <summary>Peak (most negative) de-esser gain reduction over the trailing 3 s in dB, or NaN.</summary>
    public double DeEsserGainReductionPeakDb { get; }

    /// <summary>Mean limiter gain reduction over the trailing 3 s in dB, or NaN.</summary>
    public double LimiterGainReductionMeanDb { get; }

    /// <summary>Peak (most negative) limiter gain reduction over the trailing 3 s in dB, or NaN.</summary>
    public double LimiterGainReductionPeakDb { get; }

    /// <summary>Fraction of the trailing 3 s the gate was open, or NaN.</summary>
    public double GateOpenRatio { get; }

    /// <summary>True when a <see cref="MixerStrip"/> was attached and >= 1 s of stage state exists.</summary>
    public bool StageStateKnown { get; }

    /// <summary>
    /// 95th percentile of momentary loudness over the trailing 6 s of speech frames, in LUFS,
    /// or NaN. The compressor threshold is derived from this value.
    /// </summary>
    public double MomentaryP95Lufs { get; }

    /// <summary>True when >= 6 s of speech frames has been collected for <see cref="MomentaryP95Lufs"/>.</summary>
    public bool MomentaryP95Known { get; }

    /// <summary>
    /// 95th percentile of the 4-8 kHz sibilance band level over the trailing 6 s of speech
    /// frames, in dBFS, or NaN. The de-esser threshold is derived from this value.
    /// </summary>
    public double SibilanceP95Dbfs { get; }

    /// <summary>True when >= 6 s of speech frames has been collected for <see cref="SibilanceP95Dbfs"/>.</summary>
    public bool SibilanceP95Known { get; }

    /// <summary>True when the spectral bands are a real measurement.</summary>
    public bool HasSpectralBands => SpectralBandsKnown && !double.IsNaN(Band1kHzDb);

    /// <summary>True when the sibilance figure is a real measurement.</summary>
    public bool HasSibilance => SibilanceKnown && !double.IsNaN(SibilanceExcessDb);

    /// <summary>True when the speech fraction is a real measurement.</summary>
    public bool HasSpeech => SpeechKnown && !double.IsNaN(SpeechFraction);

    /// <summary>True when per-stage gain reduction is a real measurement.</summary>
    public bool HasStageState => StageStateKnown && !double.IsNaN(CompressorGainReductionMeanDb);
}
