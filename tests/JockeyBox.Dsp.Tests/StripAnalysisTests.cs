using System;
using System.Threading;
using System.Threading.Tasks;
using JockeyBox.Dsp.Analysis;

namespace JockeyBox.Dsp.Tests;

public class StripAnalysisTests
{
    private const int SampleRate = 48000;
    private const int Channels = 2;
    private const int BlockFrames = 480;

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

    private static void Feed(StripAnalysis analysis, float[] interleaved, int framesPerBlock)
    {
        int samplesPerBlock = framesPerBlock * Channels;
        for (int offset = 0; offset + samplesPerBlock <= interleaved.Length; offset += samplesPerBlock)
        {
            analysis.Process(interleaved.AsSpan(offset, samplesPerBlock), Channels);
        }
    }

    [Fact]
    public void A_minus_23_dbfs_1khz_sine_reads_minus_23_lufs()
    {
        var analysis = new StripAnalysis(SampleRate, Channels);
        var mono = TestSignals.Sine(SampleRate * 5, 1000, SampleRate, Math.Pow(10.0, -23.0 / 20.0));
        Feed(analysis, Stereo(mono), BlockFrames);

        Assert.True(analysis.TryRead(out AnalysisSnapshot snapshot), "no snapshot after 5 s");
        Assert.True(Math.Abs(snapshot.MomentaryLufs - -23.0) <= 0.15,
            $"momentary read {snapshot.MomentaryLufs:F3} LUFS");
        Assert.True(Math.Abs(snapshot.ShortTermLufs - -23.0) <= 0.15,
            $"short-term read {snapshot.ShortTermLufs:F3} LUFS");
        Assert.True(Math.Abs(snapshot.SamplePeakDbfs - -23.0) <= 0.1,
            $"sample peak read {snapshot.SamplePeakDbfs:F3} dBFS");
        Assert.Equal(0, snapshot.CrestFactorDb - 3.01, 1);
    }

    [Fact]
    public void Version_and_frame_count_advance_once_per_block()
    {
        var analysis = new StripAnalysis(SampleRate, Channels);
        var block = new float[BlockFrames * Channels];

        Assert.False(analysis.TryRead(out _), "a fresh strip must not report a measurement");

        for (int i = 0; i < 10; i++) analysis.Process(block, Channels);

        Assert.True(analysis.TryRead(out AnalysisSnapshot snapshot));
        Assert.Equal(10, snapshot.Version);
        Assert.Equal(10L * BlockFrames, snapshot.FramesProcessed);
    }

    [Fact]
    public void Processing_a_block_allocates_nothing()
    {
        var analysis = new StripAnalysis(SampleRate, Channels);
        var block = new float[BlockFrames * Channels];

        long bytes = AllocationAssert.Measure(() => analysis.Process(block, Channels));

        Assert.Equal(0, bytes);
    }

    [Fact]
    public async Task A_concurrent_reader_never_sees_a_torn_snapshot()
    {
        // 32-frame blocks keep the run fast enough to put many publications behind one reader.
        const int Frames = 32;
        var analysis = new StripAnalysis(SampleRate, Channels);
        var block = new float[Frames * Channels];
        for (int i = 0; i < block.Length; i++) block[i] = 0.1f;

        using var stop = new CancellationTokenSource();
        Exception? failure = null;
        int reads = 0;

        var reader = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                if (!analysis.TryRead(out AnalysisSnapshot snapshot)) continue;
                reads++;

                // Version and FramesProcessed are written in the same publication. If a reader
                // ever copies Version from one block and FramesProcessed from another, the
                // snapshot was torn.
                if (snapshot.FramesProcessed != snapshot.Version * Frames)
                {
                    failure = new InvalidOperationException(
                        $"torn snapshot: version {snapshot.Version}, frames {snapshot.FramesProcessed}");
                    return;
                }
            }
        });

        for (int i = 0; i < 200_000 && failure == null; i++) analysis.Process(block, Channels);

        stop.Cancel();
        Task finished = await Task.WhenAny(reader, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.Same(reader, finished);
        await reader;

        Assert.Null(failure);
        Assert.True(reads > 0, "the reader never observed a snapshot");
    }
}
