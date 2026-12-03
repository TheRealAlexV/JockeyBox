using System;
using System.Diagnostics;
using JockeyBox.Audio.Coach;
using JockeyBox.Audio.Endpoints;
using JockeyBox.Audio.Graph;
using JockeyBox.Dsp.Analysis;
using JockeyBox.ViewModels;
using NAudio.Wave;

namespace JockeyBox.Tests;

public class AnalysisTapTests
{
    private const int Rate = 48000;
    private const int Channels = 2;
    private const int BlockFrames = 480;

    private static long AllocatedBytes(Action body)
    {
        body();
        long before = GC.GetAllocatedBytesForCurrentThread();
        body();
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    private static double Microseconds(long ticks) => ticks * 1_000_000.0 / Stopwatch.Frequency;

    private static double Percentile(double[] sorted, double percentile)
    {
        int index = (int)Math.Ceiling(percentile * sorted.Length) - 1;
        if (index < 0) index = 0;
        if (index >= sorted.Length) index = sorted.Length - 1;
        return sorted[index];
    }

    private static float[] Stereo(float[] mono)
    {
        var interleaved = new float[mono.Length * Channels];
        for (int i = 0; i < mono.Length; i++)
        {
            interleaved[2 * i] = mono[i];
            interleaved[2 * i + 1] = mono[i];
        }

        return interleaved;
    }

    [Fact]
    public void A_minus_23_dbfs_1khz_sine_reads_minus_23_lufs_through_the_tap()
    {
        var analysis = new StripAnalysis(Rate, Channels);
        var tap = new AnalysisTap(analysis);

        var mono = new float[Rate * 5];
        double step = 2.0 * Math.PI * 1000.0 / Rate;
        double amplitude = Math.Pow(10.0, -23.0 / 20.0);
        for (int i = 0; i < mono.Length; i++) mono[i] = (float)(amplitude * Math.Sin(step * i));

        var interleaved = Stereo(mono);
        int samplesPerBlock = BlockFrames * Channels;
        for (int offset = 0; offset + samplesPerBlock <= interleaved.Length; offset += samplesPerBlock)
        {
            tap.Capture(interleaved.AsSpan(offset, samplesPerBlock), Channels);
        }

        // In production the service's analysis thread drains the ring; here the test drains it.
        Assert.Equal(500, tap.Analysis.Drain());
        Assert.True(tap.TryRead(out AnalysisSnapshot snapshot));
        Assert.True(Math.Abs(snapshot.MomentaryLufs - -23.0) <= 0.15,
            $"momentary read {snapshot.MomentaryLufs:F3} LUFS");
    }

    [Fact]
    public void Capturing_one_block_allocates_nothing()
    {
        var tap = new AnalysisTap(new StripAnalysis(Rate, Channels));
        var block = new float[BlockFrames * Channels];

        long bytes = AllocatedBytes(() => tap.Capture(block, Channels));

        Assert.Equal(0, bytes);
    }

    [Fact]
    public void Rendering_with_the_tap_attached_allocates_nothing()
    {
        using var mixer = new MicMixer();
        var strip = new MicStrip("tap-alloc", new ConstantSource(0.1f));
        mixer.SetStrips(new[] { strip });
        Assert.NotNull(strip.Analysis);

        var recording = new float[BlockFrames * Channels];
        var monitor = new float[BlockFrames * Channels];

        long bytes = AllocatedBytes(() => mixer.Render(BlockFrames, recording, monitor, Channels));

        Assert.Equal(0, bytes);
    }

    [Fact]
    public void Attaching_the_tap_leaves_every_latency_figure_identical()
    {
        using var mixer = new MicMixer();
        var strip = new MicStrip("tap-latency", new ConstantSource(0f));
        mixer.SetStrips(new[] { strip });

        // A non-zero figure so "unchanged" is a real assertion, not 0 == 0.
        strip.DeviceLatencyFrames = 37;

        AnalysisTap? tap = strip.Analysis;
        Assert.NotNull(tap);

        var recording = new float[BlockFrames * Channels];
        var monitor = new float[BlockFrames * Channels];

        strip.Analysis = null;
        int beforeDevice = strip.DeviceLatencyFrames;
        int beforeChain = strip.ChainLatencyFrames;
        int beforeTotal = strip.TotalLatencyFrames;
        mixer.Render(BlockFrames, recording, monitor, Channels);

        strip.Analysis = tap;
        mixer.Render(BlockFrames, recording, monitor, Channels);

        int afterDevice = strip.DeviceLatencyFrames;
        int afterChain = strip.ChainLatencyFrames;
        int afterTotal = strip.TotalLatencyFrames;

        Assert.True(
            beforeDevice == afterDevice && beforeChain == afterChain && beforeTotal == afterTotal,
            $"latency changed: device {beforeDevice}/{afterDevice}, chain {beforeChain}/{afterChain}, " +
            $"total {beforeTotal}/{afterTotal}");
    }

    [Fact]
    public void The_tap_adds_less_than_50us_to_the_p99_block_time()
    {
        using var mixer = new MicMixer();
        mixer.MixerEnabled = true;
        var strip = new MicStrip("tap-timing", new ConstantSource(0.05f));
        mixer.SetStrips(new[] { strip });
        AnalysisTap? tap = strip.Analysis;
        Assert.NotNull(tap);

        var recording = new float[BlockFrames * Channels];
        var monitor = new float[BlockFrames * Channels];

        for (int i = 0; i < 300; i++) mixer.Render(BlockFrames, recording, monitor, Channels);

        const int Samples = 2000;
        var without = new double[Samples];
        var with = new double[Samples];
        for (int i = 0; i < Samples; i++)
        {
            strip.Analysis = null;
            long start = Stopwatch.GetTimestamp();
            mixer.Render(BlockFrames, recording, monitor, Channels);
            without[i] = Microseconds(Stopwatch.GetTimestamp() - start);

            strip.Analysis = tap;
            start = Stopwatch.GetTimestamp();
            mixer.Render(BlockFrames, recording, monitor, Channels);
            with[i] = Microseconds(Stopwatch.GetTimestamp() - start);
        }

        Array.Sort(without);
        Array.Sort(with);
        double p50Without = Percentile(without, 0.50);
        double p99Without = Percentile(without, 0.99);
        double p50With = Percentile(with, 0.50);
        double p99With = Percentile(with, 0.99);

        Assert.True(p99With - p99Without <= 50.0,
            $"p99 without {p99Without:F2} us, with {p99With:F2} us, delta {p99With - p99Without:F2} us " +
            $"(p50 without {p50Without:F2} us, with {p50With:F2} us)");
    }

    [Fact]
    public void Diagnostics_empty_state_is_honest_and_rows_show_no_fabricated_zeros()
    {
        Assert.Equal(
            "No microphone strips attached; nothing is being measured.",
            DiagnosticsViewModel.EmptyStateFor(0));
        Assert.Equal("", DiagnosticsViewModel.EmptyStateFor(2));

        var row = new DiagnosticsViewModel.MicRow("device");
        row.ApplyAnalysis(null);

        Assert.Equal("n/a", row.MomentaryLufs);
        Assert.Equal("n/a", row.ShortTermLufs);
        Assert.Equal("n/a", row.TruePeak);
        Assert.Equal("n/a", row.NoiseFloor);
        Assert.Equal("n/a", row.CrestFactor);
    }

    [Fact]
    public void Diagnostics_row_formats_a_real_snapshot()
    {
        var row = new DiagnosticsViewModel.MicRow("device");
        var snapshot = new AnalysisSnapshot(
            version: 7,
            timestampMs: 1234,
            framesProcessed: 33600,
            momentaryLufs: -23.0,
            shortTermLufs: -19.5,
            integratedLufs: -20.0,
            integratedMeaningful: false,
            truePeakDbtp: -18.2,
            samplePeakDbfs: -19.0,
            noiseFloorDbfs: -61.0,
            noiseFloorKnown: true,
            crestFactorDb: 3.0);

        row.ApplyAnalysis(snapshot);

        Assert.Equal("-23.0 LUFS", row.MomentaryLufs);
        Assert.Equal("-19.5 LUFS", row.ShortTermLufs);
        Assert.Equal("-18.2 dBTP", row.TruePeak);
        Assert.Equal("-61.0 dBFS", row.NoiseFloor);
        Assert.Equal("3.0 dB", row.CrestFactor);
    }

    private sealed class ConstantSource : IMicSource
    {
        private readonly float _value;

        public ConstantSource(float value)
        {
            _value = value;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(Rate, Channels);
        }

        public WaveFormat WaveFormat { get; }

        public void Maintain(int blockFrames)
        {
        }

        public int Read(float[] buffer, int offset, int count)
        {
            for (int i = 0; i < count; i++) buffer[offset + i] = _value;
            return count;
        }
    }
}
