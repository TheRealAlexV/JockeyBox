using System;
using System.Threading;

namespace JockeyBox.Dsp.Analysis;

/// <summary>
/// Measurement state for one mic strip: it owns the K-weighted loudness meter and the
/// true-peak meter, estimates a noise floor and a per-block crest factor, and publishes an
/// <see cref="AnalysisSnapshot"/>.
/// <para>
/// <b>Two stages.</b> The render thread calls <see cref="Write"/>, which copies the block into
/// a preallocated 8 s ring and returns. A dedicated analysis thread calls <see cref="Drain"/>,
/// which runs the meters on the copied blocks and publishes the snapshot. Full-rate meter work
/// is therefore never on the audio thread: measured inline it costs roughly 60 us per 480-frame
/// block (Release, true peak dominates), which is why it is moved off that thread.
/// </para>
/// <para>
/// <b>Threading contract.</b> <see cref="Write"/> has one writer (the render thread) and one
/// reader, the ring indices are the only shared state, and neither side locks. <see cref="Drain"/>
/// and <see cref="Process"/> have one consumer (the analysis thread). <see cref="Process"/>
/// allocates nothing after construction and publishes the snapshot through a sequence lock; a
/// reader on any other thread copies the last complete snapshot, retrying while a publication is
/// in flight, so it can only ever observe a whole old snapshot or a whole new one.
/// </para>
/// <para>
/// <b>Noise floor.</b> The 10th percentile of 50 ms frame RMS values over a trailing 8 s
/// window, offered only once 5 s of frames exist. With a single post-chain tap (the stage this
/// phase measures) the floor is valid only when the gate is open or offline; a closed gate
/// hides the true pre-gate floor. A later phase that adds a pre-strip tap can feed a second
/// <see cref="StripAnalysis"/> from that point.
/// </para>
/// </summary>
public sealed class StripAnalysis
{
    private const int NoiseFrameMs = 50;
    private const int NoiseWindowFrames = 160;   // 8 s of 50 ms frames
    private const int NoiseMinimumFrames = 100;  // 5 s before a floor is offered
    private const double SilenceFloorDb = -200.0;
    private const double NoisePercentile = 0.10;
    private const int IntegratedSeconds = 60;
    private const int RingSeconds = 8;

    private readonly int _sampleRate;
    private readonly int _channels;
    private readonly int _frameInterleavedSamples;
    private readonly LoudnessMeter _loudness;
    private readonly TruePeakMeter _truePeak;

    private readonly int _blockSamples;
    private readonly int _ringBlocks;
    private readonly float[] _ring;
    private long _writeBlock;
    private long _readBlock;
    private long _droppedBlocks;

    private readonly double[] _noiseFrames = new double[NoiseWindowFrames];
    private readonly double[] _noiseScratch = new double[NoiseWindowFrames];
    private int _noiseWrite;
    private int _noiseCount;
    private double _noiseFloorDb = double.NaN;
    private bool _noiseKnown;

    private double _frameSumSquares;
    private int _frameSamples;

    private long _totalFrames;
    private long _version;
    private long _sequence;
    private AnalysisSnapshot _snapshot;

    /// <summary>
    /// Builds the state for one strip at the engine rate and channel count.
    /// <paramref name="blockFrames"/> is the fixed block the render thread writes into the
    /// hand-off ring; <see cref="Process"/> itself accepts any block size.
    /// </summary>
    public StripAnalysis(int sampleRate, int channels, int blockFrames = 480)
    {
        if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        if (channels <= 0) throw new ArgumentOutOfRangeException(nameof(channels));
        if (blockFrames <= 0) throw new ArgumentOutOfRangeException(nameof(blockFrames));

        _sampleRate = sampleRate;
        _channels = channels;
        _blockSamples = blockFrames * channels;
        _frameInterleavedSamples = sampleRate / (1000 / NoiseFrameMs) * channels;
        _loudness = new LoudnessMeter(sampleRate, channels);
        _truePeak = new TruePeakMeter(sampleRate, channels);

        _ringBlocks = sampleRate * RingSeconds / blockFrames;
        if (_ringBlocks < 2) _ringBlocks = 2;
        _ring = new float[_ringBlocks * _blockSamples];
    }

    /// <summary>Engine sample rate this analysis was built for.</summary>
    public int SampleRate => _sampleRate;

    /// <summary>Channel count this analysis was built for.</summary>
    public int Channels => _channels;

    /// <summary>Latest published version; 0 until the first block.</summary>
    public long Version => TryRead(out AnalysisSnapshot snapshot) ? snapshot.Version : 0;

    /// <summary>Blocks discarded because the hand-off ring was full or the size mismatched.</summary>
    public long DroppedBlocks => Interlocked.Read(ref _droppedBlocks);

    /// <summary>
    /// Copies one fixed-size block into the hand-off ring. Render thread only: it allocates
    /// nothing, takes no lock and never waits. Returns false when the block size does not match
    /// or the ring is full, in which case the caller drops the block rather than running the
    /// meters on the audio thread.
    /// </summary>
    public bool Write(ReadOnlySpan<float> interleaved, int channels)
    {
        if (channels != _channels || interleaved.Length != _blockSamples)
        {
            Interlocked.Increment(ref _droppedBlocks);
            return false;
        }

        long write = Volatile.Read(ref _writeBlock);
        long read = Volatile.Read(ref _readBlock);
        if (write - read >= _ringBlocks)
        {
            Interlocked.Increment(ref _droppedBlocks);
            return false;
        }

        int slot = (int)(write % _ringBlocks);
        interleaved.CopyTo(_ring.AsSpan(slot * _blockSamples, _blockSamples));
        Volatile.Write(ref _writeBlock, write + 1);
        return true;
    }

    /// <summary>
    /// Feeds up to <paramref name="maxBlocks"/> written blocks through the meters and publishes
    /// the result. Analysis thread only, single consumer; it never runs on the audio thread.
    /// </summary>
    public int Drain(int maxBlocks = int.MaxValue)
    {
        int processed = 0;
        long read = _readBlock;
        long write = Volatile.Read(ref _writeBlock);
        while (read < write && processed < maxBlocks)
        {
            int slot = (int)(read % _ringBlocks);
            Process(_ring.AsSpan(slot * _blockSamples, _blockSamples), _channels);
            read++;
            Volatile.Write(ref _readBlock, read);
            processed++;
        }

        return processed;
    }

    /// <summary>
    /// Feeds one interleaved block through the meters. Allocates nothing and takes no lock.
    /// Call from the analysis thread only; one writer at a time.
    /// </summary>
    public void Process(ReadOnlySpan<float> interleaved, int channels)
    {
        if (channels != _channels)
        {
            throw new ArgumentException($"Expected {_channels} channels, got {channels}.", nameof(channels));
        }

        if (interleaved.Length == 0 || interleaved.Length % channels != 0) return;

        double sumSquares = 0;
        double peak = 0;
        for (int i = 0; i < interleaved.Length; i++)
        {
            float value = interleaved[i];
            sumSquares += (double)value * value;
            double magnitude = Math.Abs(value);
            if (magnitude > peak) peak = magnitude;
        }

        _loudness.Add(interleaved, channels);
        _truePeak.Add(interleaved, channels);

        _totalFrames += interleaved.Length / channels;

        // Fold the block into the 50 ms noise frames. At the engine's fixed 480-frame block
        // every block divides a 50 ms frame exactly, so no partial frame is ever dropped.
        _frameSumSquares += sumSquares;
        _frameSamples += interleaved.Length;
        bool noiseFrameAdded = false;
        while (_frameSamples >= _frameInterleavedSamples)
        {
            double meanSquare = _frameSumSquares / _frameSamples;
            AddNoiseFrame(meanSquare);
            _frameSumSquares = 0;
            _frameSamples = 0;
            noiseFrameAdded = true;
        }

        if (noiseFrameAdded) RecomputeNoiseFloor();

        double peakDb = peak > 0 ? 20.0 * Math.Log10(peak) : double.NaN;
        double rmsDb = sumSquares > 0 ? 10.0 * Math.Log10(sumSquares / interleaved.Length) : double.NaN;
        double crestDb = peakDb - rmsDb;

        Publish(crestDb);
    }

    /// <summary>
    /// Copies the latest complete snapshot. Returns false until the first block has been
    /// processed. Safe to call from any thread while <see cref="Process"/> runs.
    /// </summary>
    public bool TryRead(out AnalysisSnapshot snapshot)
    {
        var spin = new SpinWait();
        while (true)
        {
            long before = Volatile.Read(ref _sequence);
            if ((before & 1) != 0)
            {
                spin.SpinOnce();
                continue;
            }

            AnalysisSnapshot copy = _snapshot;
            long after = Volatile.Read(ref _sequence);
            if (before == after)
            {
                snapshot = copy;
                return copy.Version > 0;
            }

            spin.SpinOnce();
        }
    }

    private void AddNoiseFrame(double meanSquare)
    {
        _noiseFrames[_noiseWrite] = meanSquare > 0 ? 10.0 * Math.Log10(meanSquare) : SilenceFloorDb;
        _noiseWrite++;
        if (_noiseWrite == NoiseWindowFrames) _noiseWrite = 0;
        if (_noiseCount < NoiseWindowFrames) _noiseCount++;
    }

    private void RecomputeNoiseFloor()
    {
        _noiseKnown = _noiseCount >= NoiseMinimumFrames;
        if (!_noiseKnown)
        {
            _noiseFloorDb = double.NaN;
            return;
        }

        Array.Copy(_noiseFrames, _noiseScratch, _noiseCount);
        Span<double> values = _noiseScratch.AsSpan(0, _noiseCount);
        values.Sort();
        int index = (int)(_noiseCount * NoisePercentile);
        if (index >= _noiseCount) index = _noiseCount - 1;
        _noiseFloorDb = values[index];
    }

    private void Publish(double crestDb)
    {
        long version = ++_version;
        long sequence = Volatile.Read(ref _sequence);

        Volatile.Write(ref _sequence, sequence + 1);
        _snapshot = new AnalysisSnapshot(
            version,
            Environment.TickCount64,
            _totalFrames,
            _loudness.MomentaryLufs ?? double.NaN,
            _loudness.ShortTermLufs ?? double.NaN,
            _loudness.IntegratedLufs ?? double.NaN,
            _totalFrames >= (long)IntegratedSeconds * _sampleRate,
            _truePeak.Dbtp ?? double.NaN,
            _truePeak.SamplePeakDbfs ?? double.NaN,
            _noiseFloorDb,
            _noiseKnown,
            crestDb);
        Volatile.Write(ref _sequence, sequence + 2);
    }
}
