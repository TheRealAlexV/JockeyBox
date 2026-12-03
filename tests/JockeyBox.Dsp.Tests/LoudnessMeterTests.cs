using JockeyBox.Dsp.Analysis;

namespace JockeyBox.Dsp.Tests;

public class LoudnessMeterTests
{
    private const double SampleRate = 48000;

    private static float[] Stereo(float[] mono)
    {
        var interleaved = new float[mono.Length * 2];
        for (int i = 0; i < mono.Length; i++)
        {
            interleaved[2 * i] = mono[i];
            interleaved[2 * i + 1] = mono[i];
        }

        return interleaved;
    }

    private static float[] StereoWithSilentRight(float[] mono)
    {
        var interleaved = new float[mono.Length * 2];
        for (int i = 0; i < mono.Length; i++)
        {
            interleaved[2 * i] = mono[i];
        }

        return interleaved;
    }

    // EBU Tech 3341 defines "a sine at X dBFS" by its peak sample amplitude.
    private static double Amplitude(double dbfs) => Math.Pow(10.0, dbfs / 20.0);

    private static double MeasureIntegrated(float[] interleaved, double sampleRate)
    {
        var meter = new LoudnessMeter((int)sampleRate, 2);
        meter.Add(interleaved);
        return meter.IntegratedLufs ?? double.NaN;
    }

    [Fact]
    public void Case1_stereo_sine_at_minus_23_dbfs_reads_minus_23_lufs()
    {
        var mono = TestSignals.Sine((int)SampleRate * 5, 1000, SampleRate, Amplitude(-23));
        double loudness = MeasureIntegrated(Stereo(mono), SampleRate);

        Assert.True(Math.Abs(loudness - -23.0) <= 0.1, $"Case 1 read {loudness:F3} LUFS");
    }

    [Fact]
    public void Case2_stereo_sine_at_minus_33_dbfs_reads_minus_33_lufs()
    {
        var mono = TestSignals.Sine((int)SampleRate * 5, 1000, SampleRate, Amplitude(-33));
        double loudness = MeasureIntegrated(Stereo(mono), SampleRate);

        Assert.True(Math.Abs(loudness - -33.0) <= 0.1, $"Case 2 read {loudness:F3} LUFS");
    }

    [Fact]
    public void Case1_holds_at_44_1_khz()
    {
        const double rate = 44100;
        var mono = TestSignals.Sine((int)rate * 5, 1000, rate, Amplitude(-23));
        double loudness = MeasureIntegrated(Stereo(mono), rate);

        Assert.True(Math.Abs(loudness - -23.0) <= 0.1, $"44.1 kHz case 1 read {loudness:F3} LUFS");
    }

    [Fact]
    public void Case1_holds_at_96_khz()
    {
        const double rate = 96000;
        var mono = TestSignals.Sine((int)rate * 5, 1000, rate, Amplitude(-23));
        double loudness = MeasureIntegrated(Stereo(mono), rate);

        Assert.True(Math.Abs(loudness - -23.0) <= 0.1, $"96 kHz case 1 read {loudness:F3} LUFS");
    }

    [Fact]
    public void Case3_relative_gate_excludes_the_quiet_segments()
    {
        int quiet = (int)SampleRate * 10;
        int loud = (int)SampleRate * 60;

        var mono = new float[quiet * 2 + loud];
        var quietTone = TestSignals.Sine(quiet, 1000, SampleRate, Amplitude(-36));
        var loudTone = TestSignals.Sine(loud, 1000, SampleRate, Amplitude(-23));

        Array.Copy(quietTone, 0, mono, 0, quiet);
        Array.Copy(loudTone, 0, mono, quiet, loud);
        Array.Copy(quietTone, 0, mono, quiet + loud, quiet);

        double loudness = MeasureIntegrated(Stereo(mono), SampleRate);

        Assert.True(Math.Abs(loudness - -23.0) <= 0.1, $"Case 3 read {loudness:F3} LUFS");
    }

    [Fact]
    public void Case4_channel_weighting_stereo_pair_is_3_lu_above_one_channel()
    {
        var mono = TestSignals.Sine((int)SampleRate * 5, 1000, SampleRate, Amplitude(-23));

        double dual = MeasureIntegrated(Stereo(mono), SampleRate);
        double single = MeasureIntegrated(StereoWithSilentRight(mono), SampleRate);

        Assert.True(Math.Abs(dual - -23.0) <= 0.1, $"Dual-mono read {dual:F3} LUFS");
        Assert.True(Math.Abs(single - -26.0) <= 0.1, $"Single channel read {single:F3} LUFS");
        Assert.True(Math.Abs((dual - single) - 3.01) <= 0.1, $"Channel weighting difference was {dual - single:F3} LU");
    }

    [Fact]
    public void K_weighting_gain_at_1_khz_is_the_standard_plus_0_691_db()
    {
        var filter = new KWeighting((int)SampleRate, 1);
        var input = TestSignals.Sine((int)SampleRate * 2, 1000, SampleRate, 0.25);

        var output = new float[input.Length];
        for (int i = 0; i < input.Length; i++)
        {
            output[i] = filter.ProcessSample(0, input[i]);
        }

        // Ignore the first half second so the filter is in steady state.
        int start = (int)SampleRate / 2;
        double inputRms = TestSignals.Rms(input.AsSpan(start));
        double outputRms = TestSignals.Rms(output.AsSpan(start));
        double gainDb = TestSignals.Db(outputRms / inputRms);

        Assert.True(Math.Abs(gainDb - 0.691) <= 0.1, $"1 kHz K-weighting gain was {gainDb:F3} dB");
    }

    [Fact]
    public void Momentary_is_null_before_400_ms_and_present_at_400_ms()
    {
        var meter = new LoudnessMeter((int)SampleRate, 2);
        var block = Stereo(TestSignals.Sine((int)SampleRate, 1000, SampleRate, 0.1));

        meter.Add(block.AsSpan(0, 19199 * 2));
        Assert.Null(meter.MomentaryLufs);

        meter.Add(block.AsSpan(0, 1 * 2));
        Assert.NotNull(meter.MomentaryLufs);
    }

    [Fact]
    public void Short_term_is_null_before_3_s_and_present_at_3_s()
    {
        var meter = new LoudnessMeter((int)SampleRate, 2);
        var block = Stereo(TestSignals.Sine(3 * (int)SampleRate, 1000, SampleRate, 0.1));

        meter.Add(block.AsSpan(0, (3 * (int)SampleRate - 1) * 2));
        Assert.Null(meter.ShortTermLufs);

        meter.Add(block.AsSpan(0, 1 * 2));
        Assert.NotNull(meter.ShortTermLufs);
    }

    [Fact]
    public void Integrated_is_null_before_the_first_complete_block()
    {
        var meter = new LoudnessMeter((int)SampleRate, 2);
        var block = Stereo(TestSignals.Sine((int)SampleRate, 1000, SampleRate, 0.1));

        meter.Add(block.AsSpan(0, 19199 * 2));
        Assert.Null(meter.IntegratedLufs);
    }

    [Fact]
    public void Ten_thousand_render_blocks_allocate_nothing_after_construction()
    {
        var meter = new LoudnessMeter((int)SampleRate, 2);
        var block = new float[480 * 2];

        long bytes = AllocationAssert.Measure(() =>
        {
            for (int i = 0; i < 10_000; i++)
            {
                meter.Add(block, 2);
            }
        });

        Assert.Equal(0, bytes);
    }
}
