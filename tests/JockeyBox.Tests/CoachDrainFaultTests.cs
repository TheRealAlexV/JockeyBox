using System;
using System.Threading;
using JockeyBox.Audio.Coach;
using JockeyBox.Dsp.Analysis;
using Xunit;

namespace JockeyBox.Tests;

/// <summary>
/// One strip's meter throwing must not stop the strips drained after it. Before the fix the
/// service wrapped the whole loop in one try and <see cref="StripAnalysis.Drain"/> advanced its
/// ring head only after <c>Process</c> returned, so a deterministic throw in the first strip was
/// retried every tick and every later strip went permanently stale.
/// </summary>
public sealed class CoachDrainFaultTests
{
    private const int Rate = 48_000;
    private const int Block = 480;

    [Fact]
    public void One_strip_meter_throwing_does_not_starve_the_strips_after_it()
    {
        using var service = new MicCoachService(Rate, 1, Block);
        service.AnalysisFactory = id => id == "bad"
            ? new ThrowingStripAnalysis(Rate, 1, Block)
            : new StripAnalysis(Rate, 1, Block);

        StripAnalysis bad = service.Bind("bad").Analysis;
        StripAnalysis good = service.Bind("good").Analysis;

        for (int round = 1; round <= 6; round++)
        {
            bad.Write(Tone(), 1);
            good.Write(Tone(), 1);

            // The worker drains every 20 ms; poll rather than assume a fixed sleep so a loaded
            // test host cannot make this look like the bug.
            long deadline = Environment.TickCount64 + 2_000;
            AnalysisSnapshot snapshot = default;
            while (Environment.TickCount64 < deadline)
            {
                if (good.TryRead(out snapshot) && snapshot.Version >= round) break;
                Thread.Sleep(10);
            }

            Assert.True(good.TryRead(out snapshot),
                $"strip 'good' produced no snapshot on round {round}");
            Assert.True(snapshot.Version >= round,
                $"strip 'good' froze at version {snapshot.Version} on round {round} " +
                $"(bad faults {bad.Faults}, good faults {good.Faults}, bound {service.Count})");
        }

        Assert.True(bad.Faults > 0, "the drain should have dropped the poisoned blocks");
    }

    private static float[] Tone()
    {
        var block = new float[Block];
        for (int i = 0; i < block.Length; i++)
            block[i] = (float)(0.25 * Math.Sin(2 * Math.PI * 440 * i / Rate));
        return block;
    }

    private sealed class ThrowingStripAnalysis : StripAnalysis
    {
        public ThrowingStripAnalysis(int sampleRate, int channels, int blockFrames)
            : base(sampleRate, channels, blockFrames)
        {
        }

        public override void Process(ReadOnlySpan<float> interleaved, int channels) =>
            throw new InvalidOperationException("meter fault");
    }
}
