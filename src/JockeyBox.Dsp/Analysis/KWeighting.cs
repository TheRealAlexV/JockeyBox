namespace JockeyBox.Dsp.Analysis;

/// <summary>
/// ITU-R BS.1770-4 K-weighting: a high-shelf pre-filter followed by the RLB high-pass.
/// <para>
/// The standard publishes the two stages as an analogue prototype (Hz, dB, Q), so the
/// biquad coefficients are derived from that prototype at whatever sample rate the meter
/// is constructed with. No coefficient is hardcoded for 48 kHz; a 44.1 kHz or 96 kHz meter
/// gets its own pair, and the response at 1 kHz still lands on the standard's +0.691 dB.
/// </para>
/// <para>
/// State is kept per channel in flat arrays allocated once in the constructor, so
/// <see cref="ProcessSample"/> is allocation-free and safe on a render thread.
/// </para>
/// </summary>
public sealed class KWeighting
{
    // BS.1770-4 stage 1 (pre-filter / high shelf) prototype.
    private const double ShelfFrequency = 1681.974450955533;
    private const double ShelfGainDb = 3.999843853973347;
    private const double ShelfQ = 0.7071752369554196;

    // BS.1770-4 stage 2 (RLB high-pass) prototype.
    private const double HighPassFrequency = 38.13547087602444;
    private const double HighPassQ = 0.5003270373238773;

    private readonly int _channels;

    private readonly double _shelfB0, _shelfB1, _shelfB2, _shelfA1, _shelfA2;
    private readonly double _highPassB0, _highPassB1, _highPassB2, _highPassA1, _highPassA2;

    private readonly double[] _shelfS1, _shelfS2, _highPassS1, _highPassS2;

    /// <summary>Builds the two-stage filter for <paramref name="sampleRate"/> and <paramref name="channels"/>.</summary>
    public KWeighting(int sampleRate, int channels)
    {
        if (sampleRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate));
        }

        if (channels <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(channels));
        }

        _channels = channels;

        // Bilinear transform of the BS.1770 shelf prototype (the same derivation the
        // reference implementations use). K = tan(pi * f0 / fs) folds the rate in.
        double k = Math.Tan(Math.PI * ShelfFrequency / sampleRate);
        double vh = Math.Pow(10.0, ShelfGainDb / 20.0);
        double vb = Math.Pow(vh, 0.4996667741545416);
        double a0 = 1.0 + k / ShelfQ + k * k;

        _shelfB0 = (vh + vb * k / ShelfQ + k * k) / a0;
        _shelfB1 = 2.0 * (k * k - vh) / a0;
        _shelfB2 = (vh - vb * k / ShelfQ + k * k) / a0;
        _shelfA1 = 2.0 * (k * k - 1.0) / a0;
        _shelfA2 = (1.0 - k / ShelfQ + k * k) / a0;

        // RLB high-pass: unity numerator with roots at z = 1, denominator from the
        // prototype's corner and Q.
        k = Math.Tan(Math.PI * HighPassFrequency / sampleRate);
        double highPassA0 = 1.0 + k / HighPassQ + k * k;

        _highPassB0 = 1.0;
        _highPassB1 = -2.0;
        _highPassB2 = 1.0;
        _highPassA1 = 2.0 * (k * k - 1.0) / highPassA0;
        _highPassA2 = (1.0 - k / HighPassQ + k * k) / highPassA0;

        _shelfS1 = new double[channels];
        _shelfS2 = new double[channels];
        _highPassS1 = new double[channels];
        _highPassS2 = new double[channels];
    }

    /// <summary>Number of independent channel states this filter carries.</summary>
    public int Channels => _channels;

    /// <summary>Clears every channel's state.</summary>
    public void Reset()
    {
        Array.Clear(_shelfS1);
        Array.Clear(_shelfS2);
        Array.Clear(_highPassS1);
        Array.Clear(_highPassS2);
    }

    /// <summary>
    /// Processes one sample for one channel through both stages. Allocation-free and
    /// stateless apart from the per-channel delay registers.
    /// </summary>
    public float ProcessSample(int channel, float input)
    {
        double x = input;

        // Stage 1, transposed direct form II.
        double y = _shelfB0 * x + _shelfS1[channel];
        _shelfS1[channel] = _shelfB1 * x - _shelfA1 * y + _shelfS2[channel];
        _shelfS2[channel] = _shelfB2 * x - _shelfA2 * y;

        // Stage 2, transposed direct form II.
        double z = _highPassB0 * y + _highPassS1[channel];
        _highPassS1[channel] = _highPassB1 * y - _highPassA1 * z + _highPassS2[channel];
        _highPassS2[channel] = _highPassB2 * y - _highPassA2 * z;

        return (float)z;
    }
}
