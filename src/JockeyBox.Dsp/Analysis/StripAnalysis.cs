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
public class StripAnalysis
{
    private const int NoiseFrameMs = 50;
    private const int NoiseWindowFrames = 160;   // 8 s of 50 ms frames
    private const int NoiseMinimumFrames = 100;  // 5 s before a floor is offered
    private const double SilenceFloorDb = -200.0;
    private const double NoisePercentile = 0.10;
    private const int IntegratedSeconds = 60;
    private const int RingSeconds = 8;

    private const int SpeechWindowFrames = 60;        // 3 s of 50 ms frames
    private const int SpeechMinimumFrames = 20;       // 1 s before a fraction is offered
    private const int PercentileWindowFrames = 120;   // 6 s of speech frames: the spec's evidence floor
    private const int BandAverageMinimumFrames = 20;  // 1 s of speech frames
    private const int StageWindowSamples = 30;        // 3 s at 100 ms
    private const int StageMinimumSamples = 10;       // 1 s before stage state is offered
    private const double BandAverageAlpha = 0.05;     // 50 ms frame, ~10 s exponential window

    private readonly int _sampleRate;
    private readonly int _channels;
    private readonly int _frameInterleavedSamples;
    private readonly LoudnessMeter _loudness;
    private readonly TruePeakMeter _truePeak;
    private readonly SpectralBands _spectral;
    private readonly int _monoFrameSamples;
    private readonly float[] _monoFrame;
    private readonly float[] _spectralWindow = new float[SpectralBands.FftSize];
    private readonly int _stageIntervalSamples;

    private readonly int _blockSamples;
    private readonly int _ringBlocks;
    private readonly float[] _ring;
    private long _writeBlock;
    private long _readBlock;
    private long _droppedBlocks;
    private long _faults;

    private readonly double[] _noiseFrames = new double[NoiseWindowFrames];
    private readonly double[] _noiseScratch = new double[NoiseWindowFrames];
    private int _noiseWrite;
    private int _noiseCount;
    private double _noiseFloorDb = double.NaN;
    private bool _noiseKnown;

    private double _frameSumSquares;
    private int _frameSamples;

    private int _monoFill;
    private int _zeroCrossings;
    private float _previousMono;

    private readonly bool[] _speechFrames = new bool[SpeechWindowFrames];
    private int _speechWrite;
    private int _speechCount;
    private int _speechTrue;

    private readonly double[] _bandAverage = new double[SpectralBands.BandCount];
    private int _bandFrames;

    private readonly double[] _sibilanceFrames = new double[SpeechWindowFrames];
    private readonly double[] _sibilanceScratch = new double[SpeechWindowFrames];
    private int _sibilanceWrite;
    private int _sibilanceCount;
    private double _sibilanceMedianDb = double.NaN;
    private double _sibilanceExcessDb = double.NaN;

    private readonly double[] _momentaryFrames = new double[PercentileWindowFrames];
    private readonly double[] _momentaryScratch = new double[PercentileWindowFrames];
    private int _momentaryWrite;
    private int _momentaryCount;
    private double _momentaryP95Lufs = double.NaN;

    private readonly double[] _sibilanceLevelFrames = new double[PercentileWindowFrames];
    private readonly double[] _sibilanceLevelScratch = new double[PercentileWindowFrames];
    private int _sibilanceLevelWrite;
    private int _sibilanceLevelCount;
    private double _sibilanceP95Dbfs = double.NaN;

    private readonly double[] _gateGr = new double[StageWindowSamples];
    private readonly double[] _compressorGr = new double[StageWindowSamples];
    private readonly double[] _deEsserGr = new double[StageWindowSamples];
    private readonly double[] _limiterGr = new double[StageWindowSamples];
    private readonly bool[] _gateOpen = new bool[StageWindowSamples];
    private int _stageWrite;
    private int _stageCount;
    private int _stageSamples;
    private MixerStrip? _strip;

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
        : this(sampleRate, channels, null, blockFrames)
    {
    }

    /// <summary>
    /// Builds the state for one strip and binds the strip whose dynamics state is reported.
    /// The strip reference may also be supplied later with <see cref="AttachStrip"/>; until it
    /// is, the stage fields are unknown rather than zero.
    /// </summary>
    public StripAnalysis(int sampleRate, int channels, MixerStrip? strip, int blockFrames = 480)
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
        _spectral = new SpectralBands(sampleRate);
        // One FFT window must fit inside one voice frame; at the engine's 48 kHz a 50 ms frame
        // is 2400 samples, comfortably above 2048. The max keeps the class usable at lower
        // rates without a negative copy offset.
        _monoFrameSamples = Math.Max(sampleRate * NoiseFrameMs / 1000, SpectralBands.FftSize);
        _monoFrame = new float[_monoFrameSamples];
        _stageIntervalSamples = Math.Max(1, sampleRate / 10);
        _strip = strip;

        _ringBlocks = sampleRate * RingSeconds / blockFrames;
        if (_ringBlocks < 2) _ringBlocks = 2;
        _ring = new float[_ringBlocks * _blockSamples];
    }

    /// <summary>
    /// Binds or replaces the strip whose gate/compressor/de-esser/limiter state is sampled.
    /// Pass null to stop reporting stage state. Thread-safe with <see cref="Process"/>: the
    /// reference swap is atomic and the analysis thread only ever reads the strip.
    /// </summary>
    public void AttachStrip(MixerStrip? strip) => Volatile.Write(ref _strip, strip);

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
    /// A block whose <see cref="Process"/> throws is dropped: the ring head is advanced in a
    /// finally, so the same poisoned block is never retried and the strips drained next still
    /// see fresh data. <see cref="Faults"/> counts the drops for the owner's once-per-strip log.
    /// </summary>
    public int Drain(int maxBlocks = int.MaxValue)
    {
        int processed = 0;
        long read = _readBlock;
        long write = Volatile.Read(ref _writeBlock);
        while (read < write && processed < maxBlocks)
        {
            int slot = (int)(read % _ringBlocks);
            try
            {
                Process(_ring.AsSpan(slot * _blockSamples, _blockSamples), _channels);
            }
            catch
            {
                // A deterministic fault in this strip must not stop the ones after it, and the
                // block must be consumed rather than retried at 50 Hz for the session.
                Interlocked.Increment(ref _faults);
            }
            finally
            {
                read++;
                Volatile.Write(ref _readBlock, read);
                processed++;
            }
        }

        return processed;
    }

    /// <summary>Blocks this strip's drain dropped because <see cref="Process"/> threw.</summary>
    public long Faults => Interlocked.Read(ref _faults);

    /// <summary>
    /// Feeds one interleaved block through the meters. Allocates nothing and takes no lock.
    /// Call from the analysis thread only; one writer at a time. Overridable so a test can
    /// present a strip whose meter throws, which is the failure the drain must survive.
    /// </summary>
    public virtual void Process(ReadOnlySpan<float> interleaved, int channels)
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

        // Downmix one mono copy for the spectral and voice-activity frames. This is the only
        // per-sample work the new analysis adds to the analysis thread, never the render path.
        int frames = interleaved.Length / channels;
        for (int frame = 0; frame < frames; frame++)
        {
            int offset = frame * channels;
            float mono = 0f;
            for (int c = 0; c < channels; c++) mono += interleaved[offset + c];
            mono /= channels;

            if (_monoFill > 0 && ((mono >= 0f) != (_previousMono >= 0f))) _zeroCrossings++;
            _previousMono = mono;
            _monoFrame[_monoFill++] = mono;
            if (_monoFill == _monoFrameSamples)
            {
                ProcessVoiceFrame();
                _monoFill = 0;
                _zeroCrossings = 0;
                _previousMono = 0f;
            }
        }

        _loudness.Add(interleaved, channels);
        _truePeak.Add(interleaved, channels);

        _totalFrames += interleaved.Length / channels;

        _stageSamples += frames;
        while (_stageSamples >= _stageIntervalSamples)
        {
            _stageSamples -= _stageIntervalSamples;
            SampleStageState();
        }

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

    private void ProcessVoiceFrame()
    {
        double sum = 0;
        for (int i = 0; i < _monoFrame.Length; i++)
        {
            sum += (double)_monoFrame[i] * _monoFrame[i];
        }

        double meanSquare = sum / _monoFrame.Length;
        double rmsDb = meanSquare > 0 ? 10.0 * Math.Log10(meanSquare) : double.NaN;
        double zeroCrossingRate = _zeroCrossings / (double)(_monoFrame.Length - 1);

        Array.Copy(_monoFrame, _monoFrame.Length - SpectralBands.FftSize, _spectralWindow, 0,
            SpectralBands.FftSize);
        _spectral.Analyze(_spectralWindow);

        bool speech = VoiceActivity.IsSpeech(
            rmsDb,
            zeroCrossingRate,
            _spectral.SpectralFlatness,
            _spectral.CentroidHz,
            _noiseFloorDb,
            _noiseKnown);

        int slot = _speechWrite;
        if (_speechCount == SpeechWindowFrames && _speechFrames[slot]) _speechTrue--;
        _speechFrames[slot] = speech;
        if (speech) _speechTrue++;
        _speechWrite = slot + 1 == SpeechWindowFrames ? 0 : slot + 1;
        if (_speechCount < SpeechWindowFrames) _speechCount++;

        if (!speech) return;

        for (int band = 0; band < SpectralBands.BandCount; band++)
        {
            double levelDb = _spectral.BandLevelDb(band);
            double power = double.IsNaN(levelDb) ? 0.0 : Math.Pow(10.0, levelDb / 10.0);
            _bandAverage[band] = _bandFrames == 0
                ? power
                : _bandAverage[band] + BandAverageAlpha * (power - _bandAverage[band]);
        }

        _bandFrames++;

        if (_loudness.MomentaryLufs is double momentary && !double.IsNaN(momentary))
        {
            AddPercentileSample(
                _momentaryFrames, _momentaryScratch,
                ref _momentaryWrite, ref _momentaryCount, ref _momentaryP95Lufs, momentary);
        }

        double sibilanceLevel = _spectral.SibilanceLevelDbfs;
        if (!double.IsNaN(sibilanceLevel))
        {
            AddPercentileSample(
                _sibilanceLevelFrames, _sibilanceLevelScratch,
                ref _sibilanceLevelWrite, ref _sibilanceLevelCount, ref _sibilanceP95Dbfs,
                sibilanceLevel);
        }

        double ratio = _spectral.SibilanceRatioDb;
        if (double.IsNaN(ratio)) return;

        _sibilanceFrames[_sibilanceWrite] = ratio;
        _sibilanceWrite = _sibilanceWrite + 1 == SpeechWindowFrames ? 0 : _sibilanceWrite + 1;
        if (_sibilanceCount < SpeechWindowFrames) _sibilanceCount++;

        int count = _sibilanceCount;
        int oldest = count < SpeechWindowFrames ? 0 : _sibilanceWrite;
        for (int i = 0; i < count; i++)
        {
            _sibilanceScratch[i] = _sibilanceFrames[(oldest + i) % SpeechWindowFrames];
        }

        Span<double> sorted = _sibilanceScratch.AsSpan(0, count);
        sorted.Sort();
        double median = sorted[count / 2];
        int percentileIndex = (int)Math.Ceiling(0.95 * count) - 1;
        if (percentileIndex < 0) percentileIndex = 0;
        if (percentileIndex >= count) percentileIndex = count - 1;
        _sibilanceMedianDb = median;
        _sibilanceExcessDb = sorted[percentileIndex] - median;
    }

    /// <summary>
    /// Adds one speech-frame value to a trailing percentile ring. The p95 is NaN until the
    /// ring has held a full 6 s window; sorting a preallocated scratch array allocates nothing.
    /// </summary>
    private static void AddPercentileSample(
        double[] ring,
        double[] scratch,
        ref int write,
        ref int count,
        ref double p95,
        double value)
    {
        ring[write] = value;
        write = write + 1 == ring.Length ? 0 : write + 1;
        if (count < ring.Length) count++;

        if (count < ring.Length)
        {
            p95 = double.NaN;
            return;
        }

        int oldest = write; // the ring is full, so the next slot is the oldest sample
        for (int i = 0; i < count; i++)
        {
            scratch[i] = ring[(oldest + i) % ring.Length];
        }

        Span<double> sorted = scratch.AsSpan(0, count);
        sorted.Sort();
        int index = (int)Math.Ceiling(0.95 * count) - 1;
        if (index < 0) index = 0;
        if (index >= count) index = count - 1;
        p95 = sorted[index];
    }

    private double BandLevelOrNaN(int band)    {
        if (_bandFrames < BandAverageMinimumFrames) return double.NaN;
        double power = _bandAverage[band];
        return power > 0 ? 10.0 * Math.Log10(power) : double.NaN;
    }

    private void SampleStageState()
    {
        MixerStrip? strip = Volatile.Read(ref _strip);
        if (strip is null) return;

        MixerStrip.StageState stages = strip.ReadStageState();
        int slot = _stageWrite;
        _gateGr[slot] = stages.GateDb;
        _compressorGr[slot] = stages.CompressorDb;
        _deEsserGr[slot] = stages.DeEsserDb;
        _limiterGr[slot] = stages.LimiterDb;
        _gateOpen[slot] = stages.GateOpen;
        _stageWrite = slot + 1 == StageWindowSamples ? 0 : slot + 1;
        if (_stageCount < StageWindowSamples) _stageCount++;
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

        bool stageKnown = _stageCount >= StageMinimumSamples;
        double gateMean = double.NaN, gatePeak = double.NaN;
        double compressorMean = double.NaN, compressorPeak = double.NaN;
        double deEsserMean = double.NaN, deEsserPeak = double.NaN;
        double limiterMean = double.NaN, limiterPeak = double.NaN;
        double gateOpenRatio = double.NaN;

        if (stageKnown)
        {
            int oldest = _stageCount < StageWindowSamples ? 0 : _stageWrite;
            double gateSum = 0, gateMin = 0;
            double compressorSum = 0, compressorMin = 0;
            double deEsserSum = 0, deEsserMin = 0;
            double limiterSum = 0, limiterMin = 0;
            int open = 0;

            for (int i = 0; i < _stageCount; i++)
            {
                int index = (oldest + i) % StageWindowSamples;
                double gate = _gateGr[index];
                double compressor = _compressorGr[index];
                double deEsser = _deEsserGr[index];
                double limiter = _limiterGr[index];

                gateSum += gate;
                compressorSum += compressor;
                deEsserSum += deEsser;
                limiterSum += limiter;
                if (gate < gateMin) gateMin = gate;
                if (compressor < compressorMin) compressorMin = compressor;
                if (deEsser < deEsserMin) deEsserMin = deEsser;
                if (limiter < limiterMin) limiterMin = limiter;
                if (_gateOpen[index]) open++;
            }

            gateMean = gateSum / _stageCount;
            gatePeak = gateMin;
            compressorMean = compressorSum / _stageCount;
            compressorPeak = compressorMin;
            deEsserMean = deEsserSum / _stageCount;
            deEsserPeak = deEsserMin;
            limiterMean = limiterSum / _stageCount;
            limiterPeak = limiterMin;
            gateOpenRatio = (double)open / _stageCount;
        }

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
            crestDb,
            BandLevelOrNaN(0),
            BandLevelOrNaN(1),
            BandLevelOrNaN(2),
            BandLevelOrNaN(3),
            BandLevelOrNaN(4),
            BandLevelOrNaN(5),
            BandLevelOrNaN(6),
            BandLevelOrNaN(7),
            BandLevelOrNaN(8),
            BandLevelOrNaN(9),
            _bandFrames >= BandAverageMinimumFrames,
            _sibilanceCount >= SpeechMinimumFrames ? _sibilanceMedianDb : double.NaN,
            _sibilanceCount >= SpeechMinimumFrames ? _sibilanceExcessDb : double.NaN,
            _sibilanceCount >= SpeechMinimumFrames,
            _speechCount >= SpeechMinimumFrames ? (double)_speechTrue / _speechCount : double.NaN,
            _speechCount >= SpeechMinimumFrames,
            gateMean,
            gatePeak,
            compressorMean,
            compressorPeak,
            deEsserMean,
            deEsserPeak,
            limiterMean,
            limiterPeak,
            gateOpenRatio,
            stageKnown,
            _momentaryCount >= PercentileWindowFrames ? _momentaryP95Lufs : double.NaN,
            _momentaryCount >= PercentileWindowFrames,
            _sibilanceLevelCount >= PercentileWindowFrames ? _sibilanceP95Dbfs : double.NaN,
            _sibilanceLevelCount >= PercentileWindowFrames);
        Volatile.Write(ref _sequence, sequence + 2);
    }
}
