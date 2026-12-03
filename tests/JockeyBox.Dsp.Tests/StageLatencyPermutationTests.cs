namespace JockeyBox.Dsp.Tests;

using JockeyBox.Dsp.RnNoise;

/// <summary>
/// Guards one defect class: a stage's <see cref="IAudioProcessor.LatencyFrames"/> disagreeing
/// with the delay <see cref="IAudioProcessor.Process"/> actually applies. It has happened twice
/// here already — a stage reporting zero while the RNNoise model delayed 960 samples, and a
/// bypassed denoiser reporting 960 while applying none — and both times the test re-used the
/// same constant the property returned, so it agreed with the bug.
/// <para>
/// Every figure below is measured from the stage's own impulse response instead. The delay a
/// ledger pad can cancel is the onset delay: the number of frames the output stays silent after
/// the input impulse. That is measurable for every integer-delay stage. The pitch shifter's
/// read head sweeps, so it has no single onset delay; its report is instead checked against the
/// read-head diagnostic in <c>PitchShiftTests</c> (impractical to measure by impulse, see the
/// note there).
/// </para>
/// </summary>
public class StageLatencyPermutationTests
{
    private const int SampleRate = 48000;
    private const int FrameSize = 480;
    private const int Frames = FrameSize * 20; // a whole number of denoiser frames
    private const int ImpulseIndex = 128;

    // ---------------------------------------------------------------- measurement helpers

    private static float[] Impulse()
    {
        var buffer = new float[Frames];
        buffer[ImpulseIndex] = 1f;
        return buffer;
    }

    /// <summary>
    /// Frames the output stays silent after the input impulse. A zero-latency causal stage
    /// writes the impulse's first sample at the same index; a delay of N writes nothing for N
    /// frames. Uses a threshold relative to the output peak so filter ringing is not mistaken
    /// for the onset.
    /// </summary>
    private static int MeasuredOnsetDelay(ReadOnlySpan<float> output)
    {
        float peak = 0f;
        for (int i = 0; i < output.Length; i++)
        {
            float magnitude = Math.Abs(output[i]);
            if (magnitude > peak) peak = magnitude;
        }

        if (peak == 0f) return -1;

        float threshold = peak * 1e-4f;
        for (int i = 0; i < output.Length; i++)
        {
            if (Math.Abs(output[i]) > threshold) return i - ImpulseIndex;
        }

        return -1;
    }

    private static void AssertMeasured(
        string name, IAudioProcessor processor, int expectedReported, int expectedDelivered)
    {
        var input = Impulse();
        var output = (float[])input.Clone();
        processor.Process(output);

        Assert.True(expectedReported == processor.LatencyFrames,
            $"{name}: reported {processor.LatencyFrames}, expected {expectedReported}");
        Assert.True(expectedDelivered == MeasuredOnsetDelay(output),
            $"{name}: delivered {MeasuredOnsetDelay(output)}, expected {expectedDelivered}");
    }

    /// <summary>An engine that really delays by <c>latencySamples</c>, at unity gain.</summary>
    private sealed class DelayedEngine : IDenoiseFrameProcessor
    {
        private readonly float[] _ring;
        private int _write;

        public DelayedEngine(int frameSize, int latencySamples)
        {
            FrameSize = frameSize;
            LatencySamples = latencySamples;
            _ring = new float[Math.Max(1, latencySamples)];
        }

        public int FrameSize { get; }

        public int LatencySamples { get; }

        public float ProcessFrame(float[] frame)
        {
            if (LatencySamples == 0) return 1f;

            for (int i = 0; i < frame.Length; i++)
            {
                float delayed = _ring[_write];
                _ring[_write] = frame[i];
                if (++_write == _ring.Length) _write = 0;
                frame[i] = delayed;
            }

            return 1f;
        }

        public void Dispose()
        {
        }
    }

    private static RnNoiseStage ActiveDenoiser() =>
        new(() => new DelayedEngine(FrameSize, 960));

    // ------------------------------------------------------------- delayed stages, measured

    [Fact]
    public void Neutral_denoiser_reports_zero_and_delivers_zero()
    {
        var stage = new RnNoiseStage();
        AssertMeasured("rnnoise neutral", stage, expectedReported: 0, expectedDelivered: 0);
    }

    [Fact]
    public void Active_denoiser_reports_the_delay_it_delivers()
    {
        var stage = ActiveDenoiser();
        stage.Apply(new NoiseSuppressionParameters(Enabled: true, Mix: 1.0));

        AssertMeasured("rnnoise active", stage, expectedReported: 960, expectedDelivered: 960);
    }

    /// <summary>
    /// The defect this file was written for: bypassed while the parameters are still active.
    /// Before the fix the stage reported 960 and applied 0, so the mixer padded it by 20 ms
    /// the wrong way round.
    /// </summary>
    [Fact]
    public void Bypassed_denoiser_reports_zero_and_delivers_zero()
    {
        var stage = ActiveDenoiser();
        stage.Apply(new NoiseSuppressionParameters(Enabled: true, Mix: 1.0));
        Assert.True(stage.HasEngine, "the engine must exist, otherwise this is the neutral case");
        stage.Bypass = true;

        var input = Impulse();
        var output = (float[])input.Clone();
        stage.Process(output);

        Assert.Equal(0, stage.LatencyFrames);
        Assert.Equal(0, MeasuredOnsetDelay(output));
        TestSignals.AssertBitExact(input, output, "a bypassed denoiser must not touch the block");
    }

    [Fact]
    public void Active_limiter_reports_the_delay_it_delivers()
    {
        var limiter = new Limiter(SampleRate, thresholdDb: 0, lookaheadMs: 5);
        AssertMeasured("limiter active", limiter, expectedReported: 240, expectedDelivered: 240);
    }

    [Fact]
    public void Bypassed_limiter_reports_zero_and_delivers_zero()
    {
        var limiter = new Limiter(SampleRate, thresholdDb: 0, lookaheadMs: 5);
        limiter.Bypass = true;
        AssertMeasured("limiter bypassed", limiter, expectedReported: 0, expectedDelivered: 0);
    }

    [Fact]
    public void Bypassed_pitch_shift_reports_zero_and_delivers_zero()
    {
        var stage = new PitchShiftStage(SampleRate, parameters: new PitchShiftParameters(true, 5));
        Assert.NotEqual(0, stage.LatencyFrames);

        stage.Bypass = true;

        var input = Impulse();
        var output = (float[])input.Clone();
        stage.Process(output);

        Assert.Equal(0, stage.LatencyFrames);
        Assert.Equal(0, MeasuredOnsetDelay(output));
        TestSignals.AssertBitExact(input, output, "a bypassed pitch shifter must not touch the block");
    }

    // ------------------------------------------------------ every stage, bypass permutation

    /// <summary>
    /// Every <see cref="IAudioProcessor"/> stage in the chain, built with non-neutral
    /// parameters. Bypassed, it must report zero and deliver zero.
    /// </summary>
    [Theory]
    [InlineData("highpass")]
    [InlineData("lowpass")]
    [InlineData("eq")]
    [InlineData("gate")]
    [InlineData("compressor")]
    [InlineData("deesser")]
    [InlineData("gain")]
    [InlineData("peaking")]
    [InlineData("limiter")]
    [InlineData("rnnoise")]
    [InlineData("pitchshift")]
    public void Bypassed_stage_reports_zero_and_delivers_zero(string stage)
    {
        IAudioProcessor processor = CreateActive(stage);
        try
        {
            processor.Bypass = true;

            var input = Impulse();
            var output = (float[])input.Clone();
            processor.Process(output);

            Assert.True(0 == processor.LatencyFrames, $"{stage}: reports {processor.LatencyFrames}");
            Assert.True(0 == MeasuredOnsetDelay(output), $"{stage}: delivers a delay");
            TestSignals.AssertBitExact(input, output, $"a bypassed {stage} must not touch the block");
        }
        finally
        {
            (processor as IDisposable)?.Dispose();
        }
    }

    /// <summary>
    /// Every stage sitting in its own neutral state. The neutral permutations have no bypass
    /// flag of their own (the compressor's neutral <i>is</i> Bypass, covered above), so they
    /// are measured here.
    /// </summary>
    [Theory]
    [InlineData("highpass")]
    [InlineData("lowpass")]
    [InlineData("eq")]
    [InlineData("gate")]
    [InlineData("deesser")]
    [InlineData("gain")]
    [InlineData("peaking")]
    [InlineData("rnnoise")]
    [InlineData("pitchshift")]
    public void Neutral_stage_reports_zero_and_delivers_zero(string stage)
    {
        IAudioProcessor processor = CreateNeutral(stage);
        try
        {
            Assert.True(0 == processor.LatencyFrames, $"{stage}: reports {processor.LatencyFrames}");
            Assert.True(0 == MeasuredOnsetDelay(Processed(processor)), $"{stage}: delivers a delay");
        }
        finally
        {
            (processor as IDisposable)?.Dispose();
        }
    }

    // ---------------------------------------------------------------- whole-strip latency

    [Fact]
    public void Strip_with_an_active_denoiser_reports_and_delivers_960()
    {
        var strip = new MixerStrip(SampleRate, "mic", () => new DelayedEngine(FrameSize, 960));
        strip.Apply(StripParameters.Neutral with
        {
            Noise = new NoiseSuppressionParameters(Enabled: true, Mix: 1.0),
        });

        var output = Impulse();
        strip.Process(output);

        Assert.Equal(960, strip.LatencyFrames);
        Assert.Equal(960, MeasuredOnsetDelay(output));
    }

    /// <summary>
    /// The failing state from the report: master bypass on while the denoiser's parameters say
    /// enabled with full mix. The strip measured 0 before the fix only because its
    /// <see cref="MixerStrip.IsPassthrough"/> short-circuits; its reported latency still said
    /// 960, and the ledger padded every other channel by 20 ms that cancelled nothing.
    /// </summary>
    [Fact]
    public void Master_bypassed_strip_with_an_active_denoiser_reports_zero_and_delivers_zero()
    {
        var strip = new MixerStrip(SampleRate, "mic", () => new DelayedEngine(FrameSize, 960));
        strip.Apply(StripParameters.Neutral with
        {
            MasterBypass = true,
            Noise = new NoiseSuppressionParameters(Enabled: true, Mix: 1.0),
        });
        Assert.True(strip.IsPassthrough);

        var input = Impulse();
        var output = (float[])input.Clone();
        strip.Process(output);

        Assert.Equal(0, strip.LatencyFrames);
        Assert.Equal(0, MeasuredOnsetDelay(output));
        TestSignals.AssertBitExact(input, output, "a master-bypassed strip must not touch the block");
    }

    // ------------------------------------------------------------------ stage construction

    private static float[] Processed(IAudioProcessor processor)
    {
        var output = Impulse();
        processor.Process(output);
        return output;
    }

    private static IAudioProcessor CreateActive(string stage) => stage switch
    {
        "highpass" => new HighPassFilter(SampleRate, 400),
        "lowpass" => new LowPassFilter(SampleRate, 6000),
        "eq" => WithGain(new TenBandEq(SampleRate), 6),
        "gate" => new NoiseGate(SampleRate, thresholdDb: -20, floorDb: -60),
        "compressor" => new Compressor(SampleRate, thresholdDb: -40, ratio: 8),
        "deesser" => new DeEsser(SampleRate, new DeEsserParameters(Enabled: true)),
        "gain" => new GainStage { GainDb = 6 },
        "peaking" => new PeakingEq(SampleRate, 1000, 1.41, 6),
        "limiter" => new Limiter(SampleRate),
        "rnnoise" => AppliedDenoiser(),
        "pitchshift" => new PitchShiftStage(SampleRate, parameters: new PitchShiftParameters(true, 5)),
        _ => throw new ArgumentOutOfRangeException(nameof(stage), stage, "unknown stage"),
    };

    private static IAudioProcessor CreateNeutral(string stage) => stage switch
    {
        "highpass" => new HighPassFilter(SampleRate, HighPassFilter.TransparentFrequencyHz),
        "lowpass" => new LowPassFilter(SampleRate, LowPassFilter.TransparentFrequencyHz),
        "eq" => new TenBandEq(SampleRate),
        "gate" => new NoiseGate(SampleRate, floorDb: 0),
        "deesser" => new DeEsser(SampleRate),
        "gain" => new GainStage(),
        "peaking" => new PeakingEq(SampleRate),
        "rnnoise" => new RnNoiseStage(),
        "pitchshift" => new PitchShiftStage(SampleRate),
        _ => throw new ArgumentOutOfRangeException(nameof(stage), stage, "unknown stage"),
    };

    private static TenBandEq WithGain(TenBandEq eq, double gainDb)
    {
        eq.SetGainDb(5, gainDb); // band 5 is 1 kHz
        return eq;
    }

    private static RnNoiseStage AppliedDenoiser()
    {
        var stage = ActiveDenoiser();
        stage.Apply(new NoiseSuppressionParameters(Enabled: true, Mix: 1.0));
        return stage;
    }
}
