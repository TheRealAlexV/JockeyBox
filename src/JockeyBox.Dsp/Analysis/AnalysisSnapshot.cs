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
        double crestFactorDb)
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
}
