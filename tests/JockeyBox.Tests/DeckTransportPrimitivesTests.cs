using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using JockeyBox.Audio.Graph;
using Xunit;

namespace JockeyBox.Tests;

/// <summary>
/// Wave 1 transport primitives: the vocal gate and the loop. Both are read
/// directly off <see cref="DeckSource"/> with no device and no engine loop, so
/// the assertions are on the samples and the public playhead, not on a mock.
/// </summary>
public sealed class DeckTransportPrimitivesTests
{
    private const int Rate = 48_000;
    private const int Frames = 480;

    // The smallest allocation over several runs: a file reader's one-off refill
    // cannot hide a per-block allocation in the code being measured.
    private static long MinAllocated(Action body)
    {
        body();
        Thread.Sleep(100);
        long min = long.MaxValue;
        for (int i = 0; i < 5; i++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            body();
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            if (bytes < min) min = bytes;
        }
        return min;
    }

    private static async Task<DeckSource> VocalsDeckAsync(float level, double seconds = 3.0)
    {
        string primary = TestAudio.WriteConstantWav(level, seconds, Rate);
        string vocals = TestAudio.WriteConstantWav(level, seconds, Rate);
        var deck = new DeckSource(Rate, 2);
        await deck.LoadAsync(primary, karaokePath: null, vocalsPath: vocals);
        deck.SetStemMode(StemKind.Vocals, 0);
        deck.Play();
        return deck;
    }

    private static float[] Render(DeckSource deck, double seconds, out double[] mediaTime)
    {
        int frames = (int)Math.Round(seconds * Rate);
        var output = new float[frames * 2];
        mediaTime = new double[frames];
        int done = 0;
        while (done < frames)
        {
            int take = Math.Min(Frames, frames - done);
            deck.Read(output, done * 2, take * 2);
            for (int f = 0; f < take; f++) mediaTime[done + f] = deck.Position.SourceSeconds;
            done += take;
        }
        return output;
    }

    [Fact]
    public async Task Gate_ramps_monotonically_over_five_ms_instead_of_stepping()
    {
        using var deck = await VocalsDeckAsync(0.25f);
        deck.SetVocalGate(new[] { (0.5, 1.0) });
        float[] output = Render(deck, 1.2, out _);

        // Well outside and well inside are exact: the gate is a pure weight, not
        // another smoothing stage.
        for (int i = (int)(0.40 * Rate); i < 0.49 * Rate; i++)
            Assert.Equal(0.25f, output[i * 2]);
        for (int i = (int)(0.55 * Rate); i < 0.95 * Rate; i++)
            Assert.Equal(0f, output[i * 2]);

        int half = (int)Math.Round(DeckSource.VocalGateRampSeconds * 0.5 * Rate);
        int centre = (int)Math.Round(0.5 * Rate);

        // Half a ramp either side of the boundary is strictly between open and muted.
        int ramped = 0;
        float maxStep = 0f;
        float previous = output[(centre - half) * 2];
        for (int i = centre - half; i <= centre + half; i++)
        {
            float value = output[i * 2];
            if (value > 0f && value < 0.25f) ramped++;
            float step = Math.Abs(value - previous);
            if (step > maxStep) maxStep = step;
            Assert.True(value <= previous + 1e-6f, $"gate rose inside the fade-out at frame {i}");
            previous = value;
        }

        // 5 ms at 48 kHz = 240 samples (239 strictly between the two endpoints).
        Assert.InRange(ramped, 237, 241);
        // A step would move the whole 0.25 in one sample; the ramp moves it in ~240.
        Assert.True(maxStep < 0.005f, $"gate stepped by {maxStep} per sample, not ramped");

        // The gate opens again on the far boundary.
        for (int i = (int)(1.10 * Rate); i < 1.18 * Rate; i++)
            Assert.Equal(0.25f, output[i * 2]);
    }

    [Fact]
    public void Gate_weight_is_exactly_zero_inside_and_one_outside()
    {
        var gate = VocalGate.Normalise(new[] { (0.5, 1.0) });
        Assert.Equal(1f, gate.GainAt(0.49));
        Assert.Equal(1f, gate.GainAt(0.0));
        Assert.Equal(0f, gate.GainAt(0.75));
        Assert.Equal(0f, gate.GainAt(0.99));
        Assert.Equal(1f, gate.GainAt(1.01));
    }

    [Fact]
    public void Gate_normalises_unsorted_and_overlapping_ranges_once()
    {
        var gate = VocalGate.Normalise(new List<(double, double)>
        {
            (2.0, 2.5),
            (0.5, 1.0),
            (0.75, 1.5), // overlaps the previous and extends it
            (5.0, 5.0),  // empty: dropped
        });

        Assert.Equal(0f, gate.GainAt(0.75));
        Assert.Equal(0f, gate.GainAt(1.4));
        Assert.Equal(1f, gate.GainAt(1.75));
        Assert.Equal(0f, gate.GainAt(2.1));
        Assert.Equal(1f, gate.GainAt(5.0));
    }

    [Fact]
    public void Gate_ranges_three_ms_apart_are_merged_so_the_weight_never_steps()
    {
        // Two ranges with 3 ms between them used to keep separate ramps whose
        // windows overlap: GainAt returned range A's tail, then continued into
        // range B's down-ramp and the gain stepped ~0.4 in one sample.
        var gate = VocalGate.Normalise(new[] { (1.000, 1.010), (1.013, 1.020) });

        const double from = 0.995, to = 1.025, dt = 1.0 / Rate;
        float previous = gate.GainAt(from);
        float maxStep = 0f;
        for (double t = from + dt; t <= to; t += dt)
        {
            float value = gate.GainAt(t);
            float step = Math.Abs(value - previous);
            if (step > maxStep) maxStep = step;
            Assert.True(step <= 0.005f,
                $"gate stepped by {step:0.000} at {t:0.0000}s (previous {previous:0.000}, now {value:0.000})");
            previous = value;
        }

        Assert.True(maxStep <= 0.005f, $"gate stepped by {maxStep:0.000} between samples");
    }

    [Fact]
    public async Task Loop_wraps_at_the_end_and_does_not_report_track_end()
    {
        using var deck = await VocalsDeckAsync(0.25f, seconds: 2.0);
        int ended = 0;
        deck.Ended += _ => ended++;
        deck.SetLoop(0.5, 1.004); // deliberately not on a 480-frame block edge

        var output = new float[Frames * 2];
        double previous = 0;
        double maxNow = 0;
        bool wrapped = false;
        for (int block = 0; block < 200; block++) // 2 s of output
        {
            deck.Read(output, 0, output.Length);
            double now = deck.Position.SourceSeconds;
            if (now > maxNow) maxNow = now;
            if (now < previous - 0.05) wrapped = true;
            previous = now;
        }

        Assert.True(wrapped, "the playhead never wrapped back to the loop start");
        // The old block-granular wrap played up to a whole 480-frame block past
        // the loop end (10 ms) and only then sought; the seam must land at the
        // boundary, within rounding.
        Assert.True(maxNow <= 1.004 + 2.0 / Rate,
            $"loop overshot by {(maxNow - 1.004) * Rate:0.0} frames ({maxNow:0.000000}s)");
        Assert.Equal(0, ended);
    }

    [Fact]
    public async Task SetLoop_refuses_a_start_within_five_ms_of_the_end()
    {
        using var deck = await VocalsDeckAsync(0.25f, seconds: 2.0);
        int ended = 0;
        deck.Ended += _ => ended++;
        deck.SetLoop(1.998, 2.0);

        var output = new float[Frames * 2];
        for (int block = 0; block < 300; block++) // 3 s of output, past the file
            deck.Read(output, 0, output.Length);

        // SeekInternal clamps to duration - 1 ms, so an enabled loop this close
        // to the end could never reach its start: it wrapped once per block and
        // Ended never fired. The loop is refused, so the track ends normally.
        Assert.Equal(1, ended);
        Assert.Equal(DeckSource.DeckState.Ended, deck.State);
    }

    [Fact]
    public async Task Loop_ending_at_track_end_suppresses_the_end_handler()
    {
        using var deck = await VocalsDeckAsync(0.25f, seconds: 2.0);
        int ended = 0;
        deck.Ended += _ => ended++;
        deck.SetLoop(1.5, 2.0);

        var output = new float[Frames * 2];
        bool wrapped = false;
        double previous = 0;
        for (int block = 0; block < 300; block++) // 3 s of output, past the file
        {
            deck.Read(output, 0, output.Length);
            double now = deck.Position.SourceSeconds;
            if (now < previous - 0.05) wrapped = true;
            previous = now;
        }

        Assert.True(wrapped, "the deck never wrapped at the track end");
        Assert.Equal(0, ended);
    }

    [Fact]
    public async Task Load_clears_the_previous_tracks_gate_and_loop()
    {
        using var deck = await VocalsDeckAsync(0.25f, seconds: 2.0);
        deck.SetVocalGate(new[] { (0.1, 1.9) });
        deck.SetLoop(0.5, 1.0);

        // Both are live on the first track: the gate silences the vocals at
        // 0.3 s, and the loop would keep 0.5..1.0 wrapping forever.
        float[] probe = Render(deck, 0.4, out _);
        Assert.Equal(0f, probe[(int)(0.3 * Rate) * 2]);

        int ended = 0;
        deck.Ended += _ => ended++;

        string primary = TestAudio.WriteConstantWav(0.25f, 2.0, Rate);
        string vocals = TestAudio.WriteConstantWav(0.25f, 2.0, Rate);
        await deck.LoadAsync(primary, karaokePath: null, vocalsPath: vocals);

        float[] output = Render(deck, 0.3, out _);
        for (int i = (int)(0.05 * Rate); i < output.Length / 2; i++)
            Assert.Equal(0.25f, output[i * 2]); // gate starts open on the new track

        // 2.8 s total on a 2 s file: without the old loop the deck ends once;
        // with the old loop still enabled it wraps at 1.0 forever and never ends.
        Render(deck, 2.5, out _);
        Assert.Equal(1, ended);
        Assert.Equal(DeckSource.DeckState.Ended, deck.State);
    }

    [Fact]
    public async Task Render_with_a_gate_installed_adds_no_allocation()
    {
        string primary = TestAudio.WriteConstantWav(0.25f, 3.0, Rate);
        string vocals = TestAudio.WriteConstantWav(0.25f, 3.0, Rate);

        using var plain = new DeckSource(Rate, 2);
        await plain.LoadAsync(primary, vocalsPath: vocals);
        plain.SetStemMode(StemKind.Vocals, 0);
        plain.Play();

        using var gated = new DeckSource(Rate, 2);
        await gated.LoadAsync(primary, vocalsPath: vocals);
        gated.SetStemMode(StemKind.Vocals, 0);
        gated.Play();
        gated.SetVocalGate(new[] { (0.25, 0.5), (0.75, 1.25) });

        var buffer = new float[Frames * 2];
        long noGate = MinAllocated(() => plain.Read(buffer, 0, buffer.Length));
        long withGate = MinAllocated(() => gated.Read(buffer, 0, buffer.Length));

        // The MediaFoundation file reader allocates a small fixed block per read
        // (32 bytes, present with and without a gate). The gate must add nothing.
        Assert.Equal(noGate, withGate);

        // The gate's own per-sample work, measured the same way, is allocation-free.
        var gate = VocalGate.Normalise(new[] { (0.25, 0.5) });
        var scratch = new float[Frames];
        long gateBytes = MinAllocated(() =>
        {
            for (int f = 0; f < Frames; f++)
                scratch[f] *= gate.GainAt(f / (double)Rate);
        });
        Assert.Equal(0, gateBytes);
    }
}
