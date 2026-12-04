using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using JockeyBox.Audio;
using JockeyBox.Audio.Coach;
using JockeyBox.Audio.Endpoints;
using JockeyBox.Audio.Graph;
using NAudio.Wave;
using Xunit;

namespace JockeyBox.Tests;

/// <summary>
/// The echo-cancellation reference, proved aligned and free of side effects.
///
/// <para><b>What is measured.</b> A unit impulse in the program and the same impulse
/// in a mic, delayed by a simulated acoustic path, must land at the same frame when
/// the device reads its reference. The read is expressed the way the engine forces
/// it: the reference block a device asks for is measured from the current block
/// boundary, and because <c>Mics.Render</c> precedes the program mix it is always at
/// least one block old. The tests drive that exact order.</para>
///
/// <para><b>What is asserted unchanged.</b> Publication adds no latency to any strip
/// and allocates nothing on the render thread. Both are red-proofed by breaking them
/// on purpose in the lane that added this code; the assertions here are the gate.</para>
/// </summary>
[Collection(nameof(JockeyBoxHomeCollection))]
public sealed class AecReferenceTests
{
    private const int Rate = AudioEngine.Rate;
    private const int Channels = AudioEngine.Channels;
    private const int Block = AudioEngine.BlockFrames;

    /// <summary>The tolerance the integration allows: 2 ms at 48 kHz.</summary>
    private const int Tolerance = 96;

    [Theory]
    [InlineData(20)]
    [InlineData(40)]
    [InlineData(60)]
    [InlineData(120)]
    public void Reference_block_aligns_with_the_delayed_mic_impulse(int delayMs)
    {
        int delay = delayMs * Rate / 1000;
        int programImpulse = 10 * Block;                 // 100 ms in: past any warm-up
        int micImpulse = programImpulse + delay;
        int blocks = micImpulse / Block + 10;

        var reference = new AecReference(Rate, Channels, Block, capacityFrames: Rate);
        var refBlock = new float[Block * Channels];
        var program = new float[Block * Channels];

        int refImpulseFrame = -1;
        int naivelyAlignedFrame = -1;

        for (int k = 0; k < blocks; k++)
        {
            int baseFrame = k * Block;

            // 1. The device reads first, exactly as it would inside Mics.Render.
            if (reference.TryRead(delay, refBlock) && refImpulseFrame < 0)
                refImpulseFrame = FindImpulse(refBlock, baseFrame);

            // A read that forgot the one-block ordering floor would be early.
            if (naivelyAlignedFrame < 0 &&
                delay - Block >= Block &&
                reference.TryRead(delay - Block, refBlock))
                naivelyAlignedFrame = FindImpulse(refBlock, baseFrame);

            // 2. The program block is computed and published afterwards.
            Array.Clear(program);
            if (programImpulse >= baseFrame && programImpulse < baseFrame + Block)
            {
                int j = programImpulse - baseFrame;
                program[j * Channels] = 1f;
                program[j * Channels + 1] = 1f;
            }
            reference.Publish(program);
        }

        // The mic impulse (program impulse + acoustic delay) is what the canceller
        // holds. The reference must be at the same absolute frame.
        Assert.Equal(micImpulse, refImpulseFrame);

        // And the ordering matters: reading without the one-block floor lands a whole
        // block early, which is the bug this test exists to catch.
        Assert.Equal(micImpulse - Block, naivelyAlignedFrame);
    }

    [Fact]
    public void Reference_that_was_never_published_is_honestly_not_ready()
    {
        var reference = new AecReference(Rate, Channels, Block);
        var destination = new float[Block * Channels];
        Array.Fill(destination, 7f);

        Assert.False(reference.TryRead(Block, destination));
        foreach (float sample in destination) Assert.Equal(0f, sample);

        // A look-back shorter than one block is not answerable either: that block is
        // the one the render thread has not computed yet.
        reference.Publish(new float[Block * Channels]);
        Assert.False(reference.TryRead(Block - 1, destination));

        // Asking past the published history is also a clean "no", not garbage.
        Assert.False(reference.TryRead(2 * Block, destination));
        foreach (float sample in destination) Assert.Equal(0f, sample);

        // The one block that does exist is readable and silent.
        Assert.True(reference.TryRead(Block, destination));
        foreach (float sample in destination) Assert.Equal(0f, sample);
    }

    [Fact]
    public void Publishing_and_reading_allocate_nothing()
    {
        var reference = new AecReference(Rate, Channels, Block, capacityFrames: Rate);
        var block = new float[Block * Channels];
        var destination = new float[Block * Channels];

        for (int i = 0; i < 200; i++)
        {
            reference.Publish(block);
            reference.TryRead(Block, destination);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            reference.Publish(block);
            reference.TryRead(Block, destination);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(allocated == 0, $"reference publish/read allocated {allocated} bytes over 1000 blocks");
    }

    [Fact]
    public async System.Threading.Tasks.Task Engine_publishes_program_and_mic_read_aligns()
    {
        const int delayMs = 60;
        int delay = delayMs * Rate / 1000;
        int programImpulse = 10 * Block;
        int micImpulse = programImpulse + delay;

        // Loopback fixture: a click on deck A at a known program frame, and a mic
        // that receives the same click `delay` frames later (the acoustic path).
        string wav = WriteImpulseWav(programImpulse, 0.8f, seconds: 0.6);
        try
        {
            using var engine = new AudioEngine();
            engine.Fader.Snap(0.5, 0);
            engine.OutputDelayMs = 0;
            var strip = new MicStrip("aec-loopback", new DelayedImpulseMic(micImpulse, 0.5f));
            engine.Mics.SetStrips(new[] { strip });
            int latencyBefore = strip.TotalLatencyFrames;

            await engine.DeckA.LoadAsync(wav);

            var referenceBlocks = new List<float[]>();
            var micBlocks = new List<float[]>();
            var gate = new object();

            engine.StartOffline(
                (buffer, frames) =>
                {
                    // Capture runs after publication for this block, so look back one
                    // extra block to reproduce what the AEC stage reads inside
                    // Mics.Render: program[k*B + j - delay].
                    var block = new float[Block * Channels];
                    bool ready = engine.Aec.TryRead(Block + delay, block);
                    if (!ready) Array.Clear(block);
                    lock (gate) referenceBlocks.Add(block);
                },
                seconds: 0.6,
                monitorCapture: null,
                busCapture: (kind, buffer, frames) =>
                {
                    if (kind != BusKind.Recording) return;
                    var copy = new float[frames * Channels];
                    Array.Copy(buffer, copy, copy.Length);
                    lock (gate) micBlocks.Add(copy);
                });

            while (engine.IsRunning) Thread.Sleep(1);

            int refFrame = FirstImpulse(referenceBlocks);
            int micFrame = FirstImpulse(micBlocks);

            Console.WriteLine($"delay {delayMs} ms ({delay} frames): reference {refFrame}, mic {micFrame}, " +
                              $"margin {Math.Abs(refFrame - micFrame)} frames");

            Assert.True(refFrame >= 0, "no reference impulse was found");
            Assert.True(micFrame >= 0, "no mic impulse was found");
            Assert.True(Math.Abs(refFrame - micFrame) <= Tolerance,
                $"reference is {Math.Abs(refFrame - micFrame)} frames off, limit {Tolerance}");

            // Publication must not shift the strip's own latency ledger.
            Assert.Equal(latencyBefore, strip.TotalLatencyFrames);
        }
        finally
        {
            File.Delete(wav);
        }
    }

    [Fact]
    public void Engine_render_path_publishes_without_allocating()
    {
        using var engine = new AudioEngine();
        var marks = new long[2];
        int index = 0;

        engine.StartOffline(
            (buffer, frames) =>
            {
                if (index == 5) marks[0] = GC.GetAllocatedBytesForCurrentThread();
                if (index == 105) marks[1] = GC.GetAllocatedBytesForCurrentThread();
                index++;
            },
            seconds: 2.0);

        while (engine.IsRunning) Thread.Sleep(1);

        long allocated = marks[1] - marks[0];
        Console.WriteLine($"render path allocated {allocated} bytes over 100 blocks");
        Assert.True(allocated <= 0, $"render path allocated {allocated} bytes over 100 blocks");
    }

    /// <summary>
    /// The reference is the program only. A microphone strip carrying a constant tone must
    /// never appear in it: if the mic sum leaked in, a canceller would subtract the talker
    /// from itself. No deck content, so any non-zero sample is the leak.
    /// </summary>
    [Fact]
    public void Reference_never_carries_the_microphone_sum()
    {
        using var engine = new AudioEngine();
        engine.OutputDelayMs = 0;
        engine.Mics.SetStrips(new[]
        {
            new MicStrip("aec-mic-leak", new TestAudio.ConstantMic(0.25f)),
        });

        int reads = 0;
        int nonZero = 0;
        engine.StartOffline(
            (buffer, frames) =>
            {
                var block = new float[Block * Channels];
                if (!engine.Aec.TryRead(2 * Block, block)) return;
                reads++;
                foreach (float sample in block)
                    if (sample != 0f) nonZero++;
            },
            seconds: 0.2);

        while (engine.IsRunning) Thread.Sleep(1);

        Assert.True(reads > 0, "the reference was never readable");
        Assert.Equal(0, nonZero);
    }

    /// <summary>
    /// The reference is composed after the output delay, not before it. One program impulse,
    /// run once at 0 ms and once at 120 ms: the delayed case must land 120 ms (5760 frames)
    /// later in what the canceller reads.
    /// </summary>
    [Fact]
    public async System.Threading.Tasks.Task Reference_is_composed_after_the_output_delay()
    {
        const int delayMs = 120;
        int plain = await ImpulseReferenceFrame(outputDelayMs: 0);
        int delayed = await ImpulseReferenceFrame(outputDelayMs: delayMs);

        Assert.True(plain >= 0, "no reference impulse at 0 ms");
        Assert.True(delayed >= 0, "no reference impulse at 120 ms");
        Assert.Equal(delayMs * Rate / 1000, delayed - plain);
    }

    private static async System.Threading.Tasks.Task<int> ImpulseReferenceFrame(int outputDelayMs)
    {
        const int programImpulse = 10 * Block;
        string wav = WriteImpulseWav(programImpulse, 0.8f, seconds: 0.6);
        try
        {
            using var engine = new AudioEngine();
            engine.Fader.Snap(0.5, 0);
            engine.OutputDelayMs = outputDelayMs;

            await engine.DeckA.LoadAsync(wav);

            var blocks = new List<float[]>();
            var gate = new object();
            engine.StartOffline(
                (buffer, frames) =>
                {
                    var block = new float[Block * Channels];
                    if (!engine.Aec.TryRead(2 * Block, block)) Array.Clear(block);
                    lock (gate) blocks.Add(block);
                },
                seconds: 0.6);

            while (engine.IsRunning) Thread.Sleep(1);

            return FirstImpulse(blocks);
        }
        finally
        {
            File.Delete(wav);
        }
    }

    // ---------------------------------------------------------------- helpers

    private static int FindImpulse(float[] block, int baseFrame, float floor = 0.1f)
    {
        for (int j = 0; j < block.Length / Channels; j++)
            if (Math.Abs(block[j * Channels]) > floor) return baseFrame + j;
        return -1;
    }

    private static int FirstImpulse(IReadOnlyList<float[]> blocks, float floor = 0.1f)
    {
        for (int k = 0; k < blocks.Count; k++)
        {
            var block = blocks[k];
            if (block == null) continue;
            for (int j = 0; j < block.Length / Channels; j++)
                if (Math.Abs(block[j * Channels]) > floor) return k * Block + j;
        }
        return -1;
    }

    /// <summary>A 48 kHz stereo WAV with one full impulse at <paramref name="offsetFrames"/>.</summary>
    private static string WriteImpulseWav(int offsetFrames, float amplitude, double seconds)
    {
        string path = Path.Combine(Path.GetTempPath(), $"jb-aec-{Guid.NewGuid():N}.wav");
        var format = WaveFormat.CreateIeeeFloatWaveFormat(Rate, Channels);
        var data = new float[(int)(seconds * Rate) * Channels];
        int sample = offsetFrames * Channels;
        data[sample] = amplitude;
        data[sample + 1] = amplitude;
        using (var writer = new WaveFileWriter(path, format))
            writer.WriteSamples(data, 0, data.Length);
        return path;
    }

    /// <summary>Silence with one impulse at an absolute frame: the delayed mic of a loopback.</summary>
    private sealed class DelayedImpulseMic : IMicSource
    {
        private readonly int _impulseFrame;
        private readonly float _amplitude;
        private int _position;

        public DelayedImpulseMic(int impulseFrame, float amplitude)
        {
            _impulseFrame = impulseFrame;
            _amplitude = amplitude;
        }

        public WaveFormat WaveFormat { get; } =
            WaveFormat.CreateIeeeFloatWaveFormat(Rate, Channels);

        public int Read(float[] buffer, int offset, int count)
        {
            int frames = count / Channels;
            for (int f = 0; f < frames; f++)
            {
                float value = _position == _impulseFrame ? _amplitude : 0f;
                buffer[offset + f * Channels] = value;
                buffer[offset + f * Channels + 1] = value;
                _position++;
            }
            return count;
        }

        public void Maintain(int blockFrames) { }
    }
}
