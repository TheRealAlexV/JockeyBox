namespace JockeyBox.Dsp.Analysis;

/// <summary>
/// Spectral balance for one analysis tap: a 2048-point Hann-windowed FFT reduced to the ten
/// ISO octave bands <see cref="TenBandEq"/> already uses, plus the 4-8 kHz / 500 Hz-2 kHz
/// sibilance ratio the de-esser needs.
/// <para>
/// <b>Why this FFT.</b> The design calls for a 2048-point Hann FFT. A plain in-place radix-2
/// Cooley-Tukey is used rather than <c>System.Numerics</c>: the size is a power of two, the
/// twiddles and bit-reversal indices are computed once in the constructor, and the per-block
/// path is a fixed loop over flat arrays, so it allocates nothing. <c>System.Numerics.Complex</c>
/// would only add a struct wrapper over the same two doubles.
/// </para>
/// <para>
/// <b>Scaling.</b> Band power is the mean-square contribution of that band, in dBFS, using
/// Parseval: <c>2 * sum|X[k]|^2 / (N * sum(w[n]^2))</c> for the one-sided bins. A
/// full-scale sine reads about -3 dBFS in the band that contains it.
/// </para>
/// <para>
/// <b>Resolution limit.</b> At 48 kHz a 2048-point transform has a 23.4 Hz bin. The 31.5 Hz
/// octave is one bin wide, so it is reported but is weak evidence; 63 Hz is two bins. The
/// 500 Hz and up bands, which the coach actually acts on, are 15 bins or wider.
/// </para>
/// </summary>
public sealed class SpectralBands
{
    /// <summary>Transform length. The design specifies 2048 points.</summary>
    public const int FftSize = 2048;

    /// <summary>Octave bands, matching <see cref="TenBandEq.CentresHz"/>.</summary>
    public const int BandCount = 10;

    private const int HalfSize = FftSize / 2;
    private const double SibilanceLowHz = 4000.0;
    private const double SibilanceHighHz = 8000.0;
    private const double SibilanceReferenceLowHz = 500.0;
    private const double SibilanceReferenceHighHz = 2000.0;
    private const double PowerEpsilon = 1e-20;

    private readonly double[] _window = new double[FftSize];
    private readonly double[] _re = new double[FftSize];
    private readonly double[] _im = new double[FftSize];
    private readonly int[] _bitReverse = new int[FftSize];
    private readonly double[] _cos = new double[HalfSize];
    private readonly double[] _sin = new double[HalfSize];
    private readonly double _windowSumSquares;

    private readonly double[] _bandPower = new double[BandCount];
    private readonly int[] _bandStart = new int[BandCount];
    private readonly int[] _bandEnd = new int[BandCount];

    private readonly int _sibilanceStart;
    private readonly int _sibilanceEnd;
    private readonly int _referenceStart;
    private readonly int _referenceEnd;
    private readonly double _hzPerBin;

    private double _sibilanceRatioDb;
    private double _sibilanceLevelDb;
    private double _flatness;
    private double _centroidHz;
    private double _totalPower;
    private bool _hasPower;

    public SpectralBands(int sampleRate = 48000)
    {
        if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        _hzPerBin = (double)sampleRate / FftSize;

        double sumSquares = 0;
        for (int n = 0; n < FftSize; n++)
        {
            // Periodic Hann: the denominator is N, not N-1, so the window is exactly
            // periodic across the analysis hop and leakage stays symmetric.
            _window[n] = 0.5 - 0.5 * Math.Cos(2.0 * Math.PI * n / FftSize);
            sumSquares += _window[n] * _window[n];
        }

        _windowSumSquares = sumSquares;

        for (int k = 0; k < HalfSize; k++)
        {
            _cos[k] = Math.Cos(2.0 * Math.PI * k / FftSize);
            _sin[k] = Math.Sin(2.0 * Math.PI * k / FftSize);
        }

        int bits = 0;
        while ((1 << bits) < FftSize) bits++;
        for (int i = 0; i < FftSize; i++)
        {
            int reversed = 0;
            for (int b = 0; b < bits; b++) reversed |= ((i >> b) & 1) << (bits - 1 - b);
            _bitReverse[i] = reversed;
        }

        double rootTwo = Math.Sqrt(2.0);
        for (int band = 0; band < BandCount; band++)
        {
            double centre = TenBandEq.CentresHz[band];
            _bandStart[band] = FirstBinAtOrAbove(centre / rootTwo);
            _bandEnd[band] = FirstBinAtOrAbove(centre * rootTwo);
        }

        _sibilanceStart = FirstBinAtOrAbove(SibilanceLowHz);
        _sibilanceEnd = FirstBinAtOrAbove(SibilanceHighHz);
        _referenceStart = FirstBinAtOrAbove(SibilanceReferenceLowHz);
        _referenceEnd = FirstBinAtOrAbove(SibilanceReferenceHighHz);
    }

    /// <summary>True when <see cref="Analyze"/> has seen non-zero energy.</summary>
    public bool HasPower => _hasPower;

    /// <summary>Mean-square level of one ISO band in dBFS; NaN before the first analysis.</summary>
    public double BandLevelDb(int band)
    {
        if ((uint)band >= BandCount) throw new ArgumentOutOfRangeException(nameof(band));
        double power = _bandPower[band];
        return power > PowerEpsilon ? 10.0 * Math.Log10(power) : double.NaN;
    }

    /// <summary>4-8 kHz power relative to 500 Hz-2 kHz power, in dB; NaN before the first analysis.</summary>
    public double SibilanceRatioDb => _sibilanceRatioDb;

    /// <summary>Mean-square level of the 4-8 kHz sibilance band in dBFS; NaN before the first analysis.</summary>
    public double SibilanceLevelDbfs => _sibilanceLevelDb;

    /// <summary>Geometric-mean over arithmetic-mean of the ten band powers, 0..1; NaN before first analysis.</summary>
    public double SpectralFlatness => _flatness;

    /// <summary>Band-power-weighted spectral centroid in Hz; NaN before the first analysis.</summary>
    public double CentroidHz => _centroidHz;

    /// <summary>Total mean-square power across all bins, in dBFS; NaN before the first analysis.</summary>
    public double TotalLevelDb => _totalPower > PowerEpsilon ? 10.0 * Math.Log10(_totalPower) : double.NaN;

    /// <summary>Runs the windowed FFT and refreshes every derived figure. Allocation-free.</summary>
    public void Analyze(ReadOnlySpan<float> samples)
    {
        if (samples.Length != FftSize)
        {
            throw new ArgumentException($"Expected {FftSize} samples, got {samples.Length}.", nameof(samples));
        }

        for (int n = 0; n < FftSize; n++)
        {
            _re[n] = samples[n] * _window[n];
            _im[n] = 0.0;
        }

        Fft();

        double scale = 2.0 / (FftSize * _windowSumSquares);
        double total = 0;
        for (int band = 0; band < BandCount; band++)
        {
            double power = 0;
            for (int k = _bandStart[band]; k < _bandEnd[band]; k++)
            {
                double re = _re[k];
                double im = _im[k];
                power += re * re + im * im;
            }

            power *= scale;
            _bandPower[band] = power;
            total += power;
        }

        double sibilance = SumPower(_sibilanceStart, _sibilanceEnd) * scale;
        double reference = SumPower(_referenceStart, _referenceEnd) * scale;
        _totalPower = total;
        _hasPower = total > PowerEpsilon;

        if (!_hasPower)
        {
            _sibilanceRatioDb = double.NaN;
            _sibilanceLevelDb = double.NaN;
            _flatness = double.NaN;
            _centroidHz = double.NaN;
            return;
        }

        // Sibilance is the level difference of two bands, which is exactly the ratio the
        // de-esser proposal needs. Clamp the reference so a silent low band cannot push the
        // figure to +inf; the clamp is documented in the report as a known boundary.
        double referenceSafe = Math.Max(reference, PowerEpsilon);
        _sibilanceLevelDb = 10.0 * Math.Log10(Math.Max(sibilance, PowerEpsilon));
        _sibilanceRatioDb = Clamp(10.0 * Math.Log10(Math.Max(sibilance, PowerEpsilon) / referenceSafe), -60.0, 60.0);

        // Flatness over octave bands, not raw bins: robust to single-bin tonals and cheap.
        double logSum = 0;
        double sum = 0;
        int used = 0;
        for (int band = 0; band < BandCount; band++)
        {
            double power = Math.Max(_bandPower[band], PowerEpsilon);
            logSum += Math.Log(power);
            sum += power;
            used++;
        }

        _flatness = Math.Exp(logSum / used) / (sum / used);

        double weighted = 0;
        for (int band = 0; band < BandCount; band++)
        {
            weighted += TenBandEq.CentresHz[band] * _bandPower[band];
        }

        _centroidHz = sum > PowerEpsilon ? weighted / sum : double.NaN;
    }

    private double SumPower(int start, int end)
    {
        double sum = 0;
        for (int k = start; k < end; k++)
        {
            double re = _re[k];
            double im = _im[k];
            sum += re * re + im * im;
        }

        return sum;
    }

    private void Fft()
    {
        for (int i = 0; i < FftSize; i++)
        {
            int j = _bitReverse[i];
            if (j > i)
            {
                (_re[i], _re[j]) = (_re[j], _re[i]);
                (_im[i], _im[j]) = (_im[j], _im[i]);
            }
        }

        for (int length = 2; length <= FftSize; length <<= 1)
        {
            int half = length >> 1;
            int step = FftSize / length;
            for (int i = 0; i < FftSize; i += length)
            {
                for (int j = 0; j < half; j++)
                {
                    int k = j * step;
                    double wr = _cos[k];
                    double wi = -_sin[k];
                    int a = i + j;
                    int b = a + half;
                    double re = _re[b] * wr - _im[b] * wi;
                    double im = _re[b] * wi + _im[b] * wr;
                    _re[b] = _re[a] - re;
                    _im[b] = _im[a] - im;
                    _re[a] += re;
                    _im[a] += im;
                }
            }
        }
    }

    private int FirstBinAtOrAbove(double frequencyHz)
    {
        int bin = (int)Math.Ceiling(frequencyHz / _hzPerBin);
        if (bin < 1) bin = 1;
        if (bin > HalfSize - 1) bin = HalfSize - 1;
        return bin;
    }

    private static double Clamp(double value, double min, double max) =>
        value < min ? min : value > max ? max : value;
}
