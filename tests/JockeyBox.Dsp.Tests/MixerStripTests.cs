namespace JockeyBox.Dsp.Tests;

public class MixerStripTests
{
    private const int SampleRate = 48000;

    // Band 5 (0-based) is the 1 kHz ISO octave centre.
    private const int Band1kHz = 5;

    [Fact]
    public void Populated_but_neutral_strip_is_bit_exact()
    {
        var strip = new MixerStrip(SampleRate, "mic.test");

        Assert.Equal(StripParameters.Neutral, strip.Parameters);
        Assert.True(strip.IsPassthrough);
        Assert.Equal(0, strip.LatencyFrames);
        Assert.Equal(8, strip.ProcessorCount);

        var input = TestSignals.WhiteNoise(4096, seed: 31);
        var output = (float[])input.Clone();

        strip.Process(output, 0, output.Length);

        TestSignals.AssertBitExact(input, output, "a neutral strip must leave the buffer untouched");
    }

    [Fact]
    public void Latency_includes_an_active_denoiser()
    {
        var strip = new MixerStrip(SampleRate, "mic.denoise", () => new FixedDenoiseEngine(480, 960));
        strip.Apply(StripParameters.Neutral with
        {
            Noise = new NoiseSuppressionParameters(Enabled: true, Mix: 1.0),
        });

        // 960 from the denoiser, 0 from the limiter. Removing the denoise term reads 0 here.
        Assert.Equal(960, strip.LatencyFrames);
        Assert.False(strip.IsPassthrough);

        strip.Apply(strip.Parameters with { Limiter = new LimiterParameters(Enabled: true) });

        // Additive: the denoiser's 960 plus the limiter's 240.
        Assert.Equal(1200, strip.LatencyFrames);
    }

    [Fact]
    public void Twelve_dB_on_the_1kHz_band_raises_a_1kHz_tone_by_12dB()
    {
        var strip = new MixerStrip(SampleRate);
        strip.Apply(strip.Parameters with
        {
            Eq = StripParameters.Neutral.Eq with { Gain1kDb = 12 },
        });

        Assert.False(strip.IsPassthrough);

        var input = TestSignals.Sine(SampleRate, 1000, SampleRate, 0.25);
        var output = (float[])input.Clone();
        strip.Process(output, 0, output.Length);

        // Skip the first half: the biquad needs a few cycles to settle.
        int from = SampleRate / 2;
        double gainDb = TestSignals.RmsDb(output.AsSpan(from)) - TestSignals.RmsDb(input.AsSpan(from));

        Assert.InRange(gainDb, 11.5, 12.5);
    }

    [Fact]
    public void Gate_on_attenuates_a_minus_60dBFS_signal_by_at_least_20dB()
    {
        var strip = new MixerStrip(SampleRate);
        strip.Apply(StripParameters.Neutral with
        {
            Gate = new GateParameters(Enabled: true, ThresholdDb: -40, FloorDb: -60),
        });

        Assert.False(strip.IsPassthrough);

        // 0.001 peak = -60 dBFS, i.e. 20 dB below the gate's threshold.
        var input = TestSignals.Sine(SampleRate * 2, 440, SampleRate, 0.001);
        var output = (float[])input.Clone();
        strip.Process(output, 0, output.Length);

        int from = SampleRate; // attack, hold and release have long since settled
        double attenuationDb = TestSignals.RmsDb(output.AsSpan(from)) - TestSignals.RmsDb(input.AsSpan(from));

        Assert.True(attenuationDb <= -20, $"the gate only attenuated by {attenuationDb:F1} dB");
    }

    [Fact]
    public void Compressor_on_reduces_the_peak_of_a_0dBFS_signal_at_20dB_and_4to1()
    {
        var strip = new MixerStrip(SampleRate);
        strip.Apply(StripParameters.Neutral with
        {
            Compressor = new CompressorParameters(Enabled: true, ThresholdDb: -20, Ratio: 4),
        });

        Assert.False(strip.IsPassthrough);

        var input = TestSignals.Sine(SampleRate, 1000, SampleRate, 1.0);
        var output = (float[])input.Clone();
        strip.Process(output, 0, output.Length);

        int from = SampleRate / 2;
        double inPeak = Peak(input.AsSpan(from));
        double outPeak = Peak(output.AsSpan(from));
        double reductionDb = TestSignals.Db(outPeak / inPeak);

        // 0 dBFS peak is 17 dB over a -20 dB threshold; at 4:1 that is ~12.8 dB of reduction.
        Assert.InRange(reductionDb, -20, -8);
        Assert.True(outPeak < inPeak, "the compressor must lower the peak");
    }

    [Fact]
    public void Ceiling_change_on_a_built_strip_applies_without_changing_latency()
    {
        var strip = new MixerStrip(SampleRate);
        strip.Apply(StripParameters.Neutral with { Limiter = new LimiterParameters(Enabled: true) });

        Assert.Equal(240, strip.Limiter!.LatencyFrames);

        // 6 dB over the 0 dBFS ceiling, so the limiter is firmly limiting before the retune.
        var before = TestSignals.Sine(4800, 1000, SampleRate, 2.0);
        strip.Process(before);
        Assert.InRange(Peak(before), 0.95, 1.05);

        // Same strip, same already-built limiter: only the ceiling moves, through Apply's retune.
        strip.Apply(strip.Parameters with
        {
            Limiter = new LimiterParameters(Enabled: true, CeilingDb: -6),
        });

        var after = TestSignals.Sine(4800, 1000, SampleRate, 2.0);
        strip.Process(after);

        // Dropping the two retune assignments leaves the output at ~0 dBFS and this fails.
        double peak = Peak(after);
        Assert.True(peak <= 0.5012 * 1.01, $"peak after a -6 dB ceiling change was {peak:F4}, expected <= -6 dBFS");

        // The half that pins "latency does not move": the lookahead buffers were never resized.
        Assert.Equal(240, strip.Limiter!.LatencyFrames);
    }

    [Fact]
    public void Limiter_latency_is_240_frames_at_48kHz()
    {
        Assert.Equal(240, new Limiter(SampleRate).LatencyFrames);
    }

    [Fact]
    public void Limiter_is_built_lazily_only_when_switched_on()
    {
        var strip = new MixerStrip(SampleRate);

        Assert.Null(strip.Limiter);
        Assert.Equal(0, strip.LatencyFrames);
        Assert.Equal(8, strip.ProcessorCount);

        strip.Apply(StripParameters.Neutral with { Limiter = new LimiterParameters(Enabled: true) });

        Assert.NotNull(strip.Limiter);
        Assert.Equal(240, strip.Limiter!.LatencyFrames);
        Assert.Equal(240, strip.LatencyFrames);
        Assert.Equal(9, strip.ProcessorCount);

        // Switching it back off restores zero latency and the transparent fast path, without
        // freeing the limiter (so toggling does not churn the heap).
        strip.Apply(StripParameters.Neutral);
        Assert.NotNull(strip.Limiter);
        Assert.Equal(0, strip.LatencyFrames);
        Assert.True(strip.IsPassthrough);
    }

    [Fact]
    public void Latency_ledger_pads_a_fast_channel_up_to_the_slowest()
    {
        var ledger = new LatencyLedger();
        ledger.Set("fast", chainFrames: 0, deviceFrames: 0, userOffsetFrames: 0);
        ledger.Set("slow", chainFrames: 240, deviceFrames: 0, userOffsetFrames: 0);

        Assert.Equal(240, ledger.PaddingFor("fast"));
        Assert.Equal(0, ledger.PaddingFor("slow"));

        ledger.Set("faster", chainFrames: 0, deviceFrames: 0, userOffsetFrames: 0);
        Assert.True(ledger.PaddingFor("faster") >= 0, "padding must never be negative");
    }

    [Fact]
    public void Master_bypass_makes_the_strip_a_passthrough()
    {
        var strip = new MixerStrip(SampleRate);
        strip.Apply(strip.Parameters with
        {
            Eq = StripParameters.Neutral.Eq with { Gain1kDb = 12 },
        });
        Assert.False(strip.IsPassthrough);

        strip.Apply(strip.Parameters with { MasterBypass = true });
        Assert.True(strip.IsPassthrough);

        var input = TestSignals.Sine(2048, 1000, SampleRate, 0.25);
        var output = (float[])input.Clone();
        strip.Process(output, 0, output.Length);

        TestSignals.AssertBitExact(input, output, "master bypass must leave the buffer untouched");
    }

    [Fact]
    public void Reset_clears_filter_and_envelope_state()
    {
        var strip = new MixerStrip(SampleRate);
        strip.Apply(StripParameters.Neutral with
        {
            Gate = new GateParameters(Enabled: true, ThresholdDb: -20, FloorDb: -60),
            Compressor = new CompressorParameters(Enabled: true),
            Limiter = new LimiterParameters(Enabled: true),
        });

        var loud = TestSignals.Sine(4096, 1000, SampleRate, 0.8);
        strip.Process(loud, 0, loud.Length);

        strip.Reset();

        // After Reset the gate is closed at its floor and the compressor has no reduction.
        Assert.Equal(0, strip.Compressor.GainReductionDb, 6);
        Assert.True(strip.Gate.GainReductionDb <= -30, $"gate gain after reset was {strip.Gate.GainReductionDb:F1} dB");
    }

    [Fact]
    public void Process_and_Apply_allocate_nothing()
    {
        // Method: AllocationAssert.Measure runs the loop twice and counts the second run, so
        // JIT and first-touch costs land outside the measured window.
        var strip = new MixerStrip(SampleRate);

        // The limiter is the one legitimately allocating path (built off the render thread), so
        // build it before measuring.
        strip.Apply(StripParameters.Neutral with { Limiter = new LimiterParameters(Enabled: true) });

        var boosted = StripParameters.Neutral with
        {
            Eq = StripParameters.Neutral.Eq with { Gain1kDb = 6 },
            Gate = new GateParameters(Enabled: true),
        };

        var buffer = TestSignals.WhiteNoise(512, seed: 5);

        // Both measured paths are warmed by the helper's first pass.
        long allocated = AllocationAssert.Measure(() =>
        {
            for (int i = 0; i < 64; i++)
            {
                strip.Apply(i % 2 == 0 ? boosted : StripParameters.Neutral);
                strip.Process(buffer, 0, buffer.Length);
                strip.Process(buffer.AsSpan());
            }
        });

        Assert.Equal(0, allocated);
    }

    [Fact]
    public void De_esser_on_hands_the_limiter_less_high_band_energy()
    {
        // Sibilant-heavy: full-scale white noise has as much energy at 6-9 kHz as anywhere else.
        var input = TestSignals.WhiteNoise(SampleRate * 2, seed: 63);

        var off = new MixerStrip(SampleRate);
        var on = new MixerStrip(SampleRate);
        on.Apply(StripParameters.Neutral with
        {
            DeEsser = new DeEsserParameters(Enabled: true, ThresholdDb: -30),
        });

        var offOutput = (float[])input.Clone();
        var onOutput = (float[])input.Clone();
        off.Process(offOutput, 0, offOutput.Length);
        on.Process(onOutput, 0, onOutput.Length);

        // Every other stage is neutral and no limiter exists, so each output *is* what the
        // limiter would receive.
        double offHighDb = HighBandRmsDb(offOutput);
        double onHighDb = HighBandRmsDb(onOutput);

        Assert.True(onHighDb < offHighDb - 3,
            $"the de-esser only took {offHighDb - onHighDb:F1} dB off the high band " +
            $"(off {offHighDb:F1} dBFS, on {onHighDb:F1} dBFS)");
    }

    [Fact]
    public void Input_gain_at_zero_db_is_bit_transparent()
    {
        var strip = new MixerStrip(SampleRate, "mic.gain0");
        strip.Apply(strip.Parameters with { InputGainDb = 0 });

        Assert.True(strip.IsPassthrough);
        Assert.Equal(0, strip.LatencyFrames);

        var input = TestSignals.Sine(4096, 440, SampleRate, 0.3);
        var output = (float[])input.Clone();

        strip.Process(output, 0, output.Length);

        TestSignals.AssertBitExact(input, output, "0 dB input gain must leave the buffer untouched");
    }

    [Theory]
    [InlineData(6.0, 2.0)]
    [InlineData(-6.0, 0.5)]
    public void Input_gain_scales_a_sine_by_the_requested_db(double gainDb, double factor)
    {
        var strip = new MixerStrip(SampleRate, "mic.gain");
        strip.Apply(strip.Parameters with { InputGainDb = gainDb });

        var input = TestSignals.Sine(SampleRate, 1000, SampleRate, 0.2);
        var output = (float[])input.Clone();

        strip.Process(output, 0, output.Length);

        // Past the 64-frame ramp, the steady-state ratio is the linear gain.
        double inRms = TestSignals.Rms(input.AsSpan(1000));
        double outRms = TestSignals.Rms(output.AsSpan(1000));
        Assert.Equal(factor, outRms / inRms, 2);
    }

    [Fact]
    public void Input_gain_does_not_change_latency()
    {
        var strip = new MixerStrip(SampleRate, "mic.gain-latency");
        Assert.Equal(0, strip.LatencyFrames);

        strip.Apply(strip.Parameters with { InputGainDb = 6 });

        // GainStage reports constant zero; +6 dB must not move the ledger.
        Assert.Equal(0, strip.LatencyFrames);
    }

    [Fact]
    public void Input_gain_beyond_the_catalogue_max_is_clamped()
    {
        var strip = new MixerStrip(SampleRate, "mic.gain-clamp");
        strip.Apply(strip.Parameters with { InputGainDb = 999 });

        Assert.Equal(StripParameters.MaxInputGainDb, strip.Parameters.InputGainDb);
    }

    [Fact]
    public void Input_gain_is_a_writable_catalogue_parameter()
    {
        ParamDef? def = StripCatalogue.Find("in.gain");

        Assert.NotNull(def);
        Assert.Equal("in.gain", def!.Name);
        Assert.Equal("dB", def.Unit);
        Assert.Equal(0, def.Default);
        Assert.Equal(StripParameters.MinInputGainDb, def.Min);
        Assert.Equal(StripParameters.MaxInputGainDb, def.Max);

        StripParameters written = def.Set(StripParameters.Neutral, 6);
        Assert.Equal(6, written.InputGainDb);
    }

    /// <summary>RMS of the band above 5 kHz, after a second of settling.</summary>
    private static double HighBandRmsDb(float[] samples)
    {
        var filter = new HighPassFilter(SampleRate, 5000);
        filter.Process(samples);
        return TestSignals.RmsDb(samples.AsSpan(SampleRate / 4));
    }

    private static double Peak(ReadOnlySpan<float> samples)
    {
        double peak = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            double value = Math.Abs(samples[i]);
            if (value > peak) peak = value;
        }

        return peak;
    }
}
