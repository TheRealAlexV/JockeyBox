namespace JockeyBox.Dsp.Analysis;

/// <summary>
/// Speech detector used for the speech-fraction measurement. It is deliberately a
/// measurement, not a gate: it labels a 50 ms frame and the caller turns the labels into a
/// fraction.
/// <para>
/// <b>Method.</b> A frame is speech only when all four tests pass:
/// energy above the measured noise floor plus <see cref="RelativeMarginDb"/> (or above
/// <see cref="AbsoluteFloorDb"/> while the floor is still unknown), zero-crossing rate in the
/// speech range, octave-band spectral flatness below <see cref="MaxFlatness"/>, and a spectral
/// centroid in the voice range. A single RMS threshold is not used: stationary room noise and
/// a steady tone would both pass it.
/// </para>
/// <para>
/// <b>False positives, measured.</b> Stationary white and pink noise are rejected by flatness
/// (about 1.0) and, for white noise, by zero-crossing rate as well. Faint broadband hiss below
/// the relative margin is rejected by energy. The known false positive is a tonal or musical
/// signal with a speech-like spectrum and envelope, such as a sustained instrument note or
/// music in the room: it is peaky (low flatness), low-crossing and in-band, so it is labelled
/// speech. There is no melodic or harmonic-continuity test here.
/// </para>
/// </summary>
public static class VoiceActivity
{
    /// <summary>Frame length the caller must use, in milliseconds.</summary>
    public const int FrameMs = 50;

    /// <summary>How far above the measured noise floor a frame must sit.</summary>
    public const double RelativeMarginDb = 15.0;

    /// <summary>Energy floor used before a noise-floor estimate exists.</summary>
    public const double AbsoluteFloorDb = -55.0;

    /// <summary>Largest spectral flatness still counted as speech (1.0 is white noise).</summary>
    public const double MaxFlatness = 0.60;

    /// <summary>Lowest zero-crossing rate counted as speech (excludes DC and very low rumble).</summary>
    public const double MinZeroCrossingRate = 0.01;

    /// <summary>Highest zero-crossing rate counted as speech (white noise is near 0.5).</summary>
    public const double MaxZeroCrossingRate = 0.45;

    /// <summary>Lowest spectral centroid counted as speech.</summary>
    public const double MinCentroidHz = 120.0;

    /// <summary>Highest spectral centroid counted as speech; above this it is a hiss or cymbal.</summary>
    public const double MaxCentroidHz = 7000.0;

    /// <summary>
    /// True when the frame features describe speech. Every feature is measured on the same
    /// 50 ms frame; <paramref name="noiseFloorDb"/> is ignored while
    /// <paramref name="noiseFloorKnown"/> is false.
    /// </summary>
    public static bool IsSpeech(
        double rmsDb,
        double zeroCrossingRate,
        double flatness,
        double centroidHz,
        double noiseFloorDb,
        bool noiseFloorKnown)
    {
        double threshold = noiseFloorKnown ? noiseFloorDb + RelativeMarginDb : AbsoluteFloorDb;
        if (!(rmsDb > threshold)) return false;
        if (double.IsNaN(zeroCrossingRate) || double.IsNaN(flatness) || double.IsNaN(centroidHz)) return false;
        if (zeroCrossingRate < MinZeroCrossingRate || zeroCrossingRate > MaxZeroCrossingRate) return false;
        if (flatness > MaxFlatness) return false;
        if (centroidHz < MinCentroidHz || centroidHz > MaxCentroidHz) return false;
        return true;
    }
}
