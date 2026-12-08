namespace JockeyBox.Dsp.Analysis;

/// <summary>
/// EBU R128 / ITU-R BS.1770-4 loudness meter (momentary, short-term, integrated).
/// <para>
/// K-weighted energy is accumulated per input frame into a preallocated ring large enough
/// for the 3 s short-term window; the 400 ms momentary window and the 100 ms block hop both
/// read from running sums over that ring. Gating follows BS.1770-4: 400 ms blocks with 75%
/// overlap, an absolute gate at -70 LUFS, then a relative gate at -10 LU below the mean of
/// the blocks that cleared the absolute gate. The -0.691 dB offset in the loudness formula
/// is included, which is what makes a 1 kHz sine read its own dBFS level.
/// </para>
/// <para>
/// <see cref="Add(ReadOnlySpan{float}, int)"/> is allocation-free: every buffer is sized in
/// the constructor. The only exception is a run longer than <c>maxIntegratedSeconds</c>, where
/// the block store doubles once; that is documented rather than hidden.
/// </para>
/// </summary>
public sealed class LoudnessMeter
{
    /// <summary>BS.1770-4 absolute gate.</summary>
    public const double AbsoluteGateLufs = -70.0;

    /// <summary>BS.1770-4 relative gate, below the absolute-gated mean.</summary>
    public const double RelativeGateLu = -10.0;

    /// <summary>Loudness offset in the BS.1770-4 formula.</summary>
    public const double LoudnessOffset = -0.691;

    private const double BlockSeconds = 0.400;
    private const double StepSeconds = 0.100;
    private const double ShortTermSeconds = 3.000;

    private readonly int _sampleRate;
    private readonly int _channels;
    private readonly int _blockFrames;
    private readonly int _stepFrames;
    private readonly int _shortTermFrames;

    private readonly KWeighting _kWeighting;
    private readonly double[] _channelWeights;

    // One weighted energy value per input frame, exactly the 3 s window.
    private readonly double[] _energyRing;

    private double _momentarySum;
    private double _shortTermSum;
    private long _totalFrames;
    private int _framesSinceBlock;

    // Per-block mean square of blocks that cleared the absolute gate. Sized so the
    // real-time path never grows it inside Add for a session-length run.
    private double[] _blockEnergy;
    private int _blockCount;

    /// <summary>
    /// Creates a meter. <paramref name="maxIntegratedSeconds"/> bounds the preallocated
    /// block store (default one hour); a longer run grows it once on demand.
    /// </summary>
    public LoudnessMeter(int sampleRate, int channels, double maxIntegratedSeconds = 3600.0)
    {
        if (sampleRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate));
        }

        if (channels <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(channels));
        }

        if (maxIntegratedSeconds <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxIntegratedSeconds));
        }

        _sampleRate = sampleRate;
        _channels = channels;

        _blockFrames = (int)Math.Round(BlockSeconds * sampleRate);
        _stepFrames = (int)Math.Round(StepSeconds * sampleRate);
        _shortTermFrames = (int)Math.Round(ShortTermSeconds * sampleRate);

        _energyRing = new double[_shortTermFrames];

        _kWeighting = new KWeighting(sampleRate, channels);
        _channelWeights = new double[channels];
        for (int i = 0; i < channels; i++)
        {
            // BS.1770-4: L, R, C weigh 1.0; surrounds 1.41 (not relevant to a stereo meter).
            _channelWeights[i] = 1.0;
        }

        int blockCapacity = (int)Math.Ceiling(maxIntegratedSeconds / StepSeconds) + 2;
        _blockEnergy = new double[blockCapacity];
    }

    /// <summary>Sample rate this meter was built for.</summary>
    public int SampleRate => _sampleRate;

    /// <summary>Channel count this meter was built for.</summary>
    public int Channels => _channels;

    /// <summary>
    /// The 400 ms sliding loudness, or <c>null</c> until a full window of samples has arrived.
    /// </summary>
    public double? MomentaryLufs =>
        _totalFrames >= _blockFrames ? ToLufs(_momentarySum / _blockFrames) : null;

    /// <summary>
    /// The 3 s sliding loudness, or <c>null</c> until a full window of samples has arrived.
    /// </summary>
    public double? ShortTermLufs =>
        _totalFrames >= _shortTermFrames ? ToLufs(_shortTermSum / _shortTermFrames) : null;

    /// <summary>
    /// The gated integrated loudness over everything added since construction or
    /// <see cref="Reset"/>, or <c>null</c> before the first complete block.
    /// </summary>
    public double? IntegratedLufs
    {
        get
        {
            int count = _blockCount;
            if (count == 0)
            {
                return null;
            }

            // Relative gate: ungated mean of the absolute-gated blocks, 10 LU down.
            double sum = 0;
            for (int i = 0; i < count; i++)
            {
                sum += _blockEnergy[i];
            }

            double mean = sum / count;
            double relativeGate = ToLufs(mean) + RelativeGateLu;

            double gatedSum = 0;
            int gatedCount = 0;
            for (int i = 0; i < count; i++)
            {
                double energy = _blockEnergy[i];
                if (ToLufs(energy) >= relativeGate)
                {
                    gatedSum += energy;
                    gatedCount++;
                }
            }

            return gatedCount > 0 ? ToLufs(gatedSum / gatedCount) : null;
        }
    }

    /// <summary>
    /// Feeds one interleaved block. Does not allocate for any run inside the preallocated
    /// block-store window.
    /// </summary>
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
            double energy = 0;

            for (int ch = 0; ch < channels; ch++)
            {
                double weighted = _channelWeights[ch] * _kWeighting.ProcessSample(ch, interleaved[offset + ch]);
                energy += weighted * weighted;
            }

            // Insert into the 3 s ring, dropping the frame it evicts from the short-term sum.
            int index = (int)(_totalFrames % _shortTermFrames);
            _shortTermSum += energy - _energyRing[index];
            _energyRing[index] = energy;

            long total = _totalFrames + 1;

            // Momentary sum slides by the frame leaving the 400 ms window.
            if (total > _blockFrames)
            {
                int leaving = (int)((total - 1 - _blockFrames) % _shortTermFrames);
                _momentarySum += energy - _energyRing[leaving];
            }
            else
            {
                _momentarySum += energy;
            }

            _totalFrames = total;

            if (total == _blockFrames)
            {
                EmitBlock();
            }
            else if (total > _blockFrames)
            {
                _framesSinceBlock++;
                if (_framesSinceBlock >= _stepFrames)
                {
                    _framesSinceBlock = 0;
                    EmitBlock();
                }
            }
        }
    }

    /// <summary>Feeds one interleaved block using the constructor's channel count.</summary>
    public void Add(ReadOnlySpan<float> interleaved) => Add(interleaved, _channels);

    /// <summary>Clears all history, returning the meter to its just-constructed state.</summary>
    public void Reset()
    {
        _kWeighting.Reset();
        Array.Clear(_energyRing);
        _momentarySum = 0;
        _shortTermSum = 0;
        _totalFrames = 0;
        _framesSinceBlock = 0;
        _blockCount = 0;
    }

    private void EmitBlock()
    {
        double energy = _momentarySum / _blockFrames;
        if (energy <= 0)
        {
            return;
        }

        double loudness = ToLufs(energy);
        if (loudness < AbsoluteGateLufs)
        {
            return;
        }

        if (_blockCount == _blockEnergy.Length)
        {
            // Only reachable past maxIntegratedSeconds; not on the real-time path.
            Array.Resize(ref _blockEnergy, _blockEnergy.Length * 2);
        }

        _blockEnergy[_blockCount++] = energy;
    }

    private static double ToLufs(double meanSquare) =>
        meanSquare > 0 ? LoudnessOffset + 10.0 * Math.Log10(meanSquare) : double.NegativeInfinity;
}
