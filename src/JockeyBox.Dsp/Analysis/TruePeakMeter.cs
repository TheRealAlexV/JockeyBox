namespace JockeyBox.Dsp.Analysis;

/// <summary>
/// True-peak meter using 4x oversampling (the BS.1770 minimum), reporting dBTP.
/// <para>
/// Each input sample is pushed through a 4-phase polyphase interpolation filter: a
/// windowed-sinc prototype split into four phases, 16 taps each, designed once in the
/// constructor. The interpolated samples between input samples expose the inter-sample
/// peaks that a plain sample-peak meter misses.
/// </para>
/// <para>
/// All buffers are flat arrays allocated once, so <see cref="Add(ReadOnlySpan{float}, int)"/>
/// is allocation-free. Only the magnitude matters, so the filter's constant group delay is
/// deliberately ignored.
/// </para>
/// </summary>
public sealed class TruePeakMeter
{
    /// <summary>Oversampling factor applied to the input.</summary>
    public const int Oversampling = 4;

    /// <summary>FIR taps used per phase.</summary>
    public const int TapsPerPhase = 16;

    private const int FilterLength = Oversampling * TapsPerPhase;
    private const double KaiserBeta = 8.0;

    private readonly int _channels;
    private readonly double[][] _phaseCoefficients;
    private readonly float[][] _history;
    private readonly int[] _writeIndex;

    private double _maxInterpolatedPeak;
    private double _maxSamplePeak;
    private bool _hasSamples;

    /// <summary>Builds a meter for <paramref name="sampleRate"/> and <paramref name="channels"/>.</summary>
    public TruePeakMeter(int sampleRate, int channels)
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
        _phaseCoefficients = BuildCoefficients();
        _history = new float[channels][];
        _writeIndex = new int[channels];

        for (int ch = 0; ch < channels; ch++)
        {
            _history[ch] = new float[FilterLength];
        }
    }

    /// <summary>Peak of the raw input samples in dBFS, or <c>null</c> before any input.</summary>
    public double? SamplePeakDbfs => _hasSamples ? ToDb(_maxSamplePeak) : null;

    /// <summary>Interpolated true peak in dBTP, or <c>null</c> before any input.</summary>
    public double? Dbtp => _hasSamples ? ToDb(_maxInterpolatedPeak) : null;

    /// <summary>Number of channels this meter was built for.</summary>
    public int Channels => _channels;

    /// <summary>Clears all history and the running peaks.</summary>
    public void Reset()
    {
        for (int ch = 0; ch < _channels; ch++)
        {
            Array.Clear(_history[ch]);
            _writeIndex[ch] = 0;
        }

        _maxInterpolatedPeak = 0;
        _maxSamplePeak = 0;
        _hasSamples = false;
    }

    /// <summary>Feeds one interleaved block. Allocation-free.</summary>
    public void Add(ReadOnlySpan<float> interleaved, int channels)
    {
        if (channels != _channels)
        {
            throw new ArgumentException($"Expected {_channels} channels, got {channels}.", nameof(channels));
        }

        if (interleaved.Length % channels != 0)
        {
            throw new ArgumentException("Interleaved length must be a multiple of the channel count.", nameof(interleaved));
        }

        int frames = interleaved.Length / channels;

        for (int frame = 0; frame < frames; frame++)
        {
            int offset = frame * channels;

            for (int ch = 0; ch < channels; ch++)
            {
                float sample = interleaved[offset + ch];
                double magnitude = Math.Abs(sample);
                if (magnitude > _maxSamplePeak)
                {
                    _maxSamplePeak = magnitude;
                }

                float[] history = _history[ch];
                int write = _writeIndex[ch];
                history[write] = sample;

                for (int phase = 0; phase < Oversampling; phase++)
                {
                    double[] coefficients = _phaseCoefficients[phase];
                    double sum = 0;
                    for (int tap = 0; tap < TapsPerPhase; tap++)
                    {
                        sum += coefficients[tap] * history[(write - tap) & (FilterLength - 1)];
                    }

                    double interpolated = Math.Abs(sum);
                    if (interpolated > _maxInterpolatedPeak)
                    {
                        _maxInterpolatedPeak = interpolated;
                    }
                }

                _writeIndex[ch] = (write + 1) & (FilterLength - 1);
            }
        }

        _hasSamples = true;
    }

    /// <summary>Feeds one interleaved block using the constructor's channel count.</summary>
    public void Add(ReadOnlySpan<float> interleaved) => Add(interleaved, _channels);

    private static double[][] BuildCoefficients()
    {
        // Linear-phase unity-gain interpolation prototype: sinc at the oversampled rate,
        // windowed to keep the phase sums near 1. The constant delay is irrelevant to a
        // peak magnitude.
        double[] prototype = new double[FilterLength];
        double center = (FilterLength - 1) / 2.0;
        double i0Beta = BesselI0(KaiserBeta);

        for (int n = 0; n < FilterLength; n++)
        {
            double x = (n - center) / Oversampling;
            double sinc = x == 0 ? 1.0 : Math.Sin(Math.PI * x) / (Math.PI * x);

            double r = 2.0 * n / (FilterLength - 1) - 1.0;
            double windowed = BesselI0(KaiserBeta * Math.Sqrt(Math.Max(0.0, 1.0 - r * r))) / i0Beta;
            prototype[n] = sinc * windowed;
        }

        var phases = new double[Oversampling][];
        for (int phase = 0; phase < Oversampling; phase++)
        {
            var coefficients = new double[TapsPerPhase];
            for (int tap = 0; tap < TapsPerPhase; tap++)
            {
                coefficients[tap] = prototype[tap * Oversampling + phase];
            }

            phases[phase] = coefficients;
        }

        return phases;
    }

    private static double BesselI0(double x)
    {
        double sum = 1.0;
        double term = 1.0;
        double y = x * x / 4.0;

        for (int k = 1; k < 32; k++)
        {
            term *= y / (k * k);
            sum += term;
            if (term < 1e-16 * sum)
            {
                break;
            }
        }

        return sum;
    }

    private static double ToDb(double linear) =>
        linear > 0 ? 20.0 * Math.Log10(linear) : double.NegativeInfinity;
}
