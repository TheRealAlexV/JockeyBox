using System;
using JockeyBox.Audio.Coach;
using JockeyBox.Dsp;
using JockeyBox.Dsp.Analysis;
using Xunit;

namespace JockeyBox.Tests;

/// <summary>
/// The Mic Coach service must hand the strip's channel-0 stage to its measurement state. With
/// no strip the snapshot reports stage state as unknown; with the strip it reports the gate and
/// compressor actually working. This is the red-proof for the wiring fix.
/// </summary>
public sealed class MicCoachWiringTests
{
    private const int Rate = 48_000;
    private const int Block = 480;

    [Fact]
    public void Bind_without_a_strip_reports_stage_state_as_unknown()
    {
        using var service = new MicCoachService(Rate, 1, Block);
        StripAnalysis analysis = service.Bind("dev").Analysis;

        for (int i = 0; i < 40; i++) analysis.Process(Tone(), 1);

        Assert.True(analysis.TryRead(out AnalysisSnapshot snapshot));
        Assert.False(snapshot.StageStateKnown, "a strip-less analysis cannot know stage state");
        Assert.True(double.IsNaN(snapshot.GateOpenRatio));
    }

    [Fact]
    public void Bind_with_a_strip_reports_live_gain_reduction_and_gate_open_ratio()
    {
        using var service = new MicCoachService(Rate, 1, Block);
        var strip = new MixerStrip(Rate, "wire");
        strip.Apply(StripParameters.Neutral with
        {
            Gate = new GateParameters(Enabled: true, ThresholdDb: -60, FloorDb: -60),
            Compressor = new CompressorParameters(
                Enabled: true, ThresholdDb: -20, Ratio: 2, AttackMs: 5, ReleaseMs: 50, KneeDb: 0),
            DeEsser = new DeEsserParameters(Enabled: true),
        });

        StripAnalysis analysis = service.Bind("dev", strip).Analysis;

        for (int i = 0; i < (Rate * 4) / Block; i++)
        {
            float[] block = Tone();
            strip.Process(block);
            analysis.Process(block, 1);
        }

        Assert.True(analysis.TryRead(out AnalysisSnapshot snapshot));
        Assert.True(snapshot.StageStateKnown, "the bound strip should report stage state");
        Assert.True(snapshot.GateOpenRatio >= 0.99, $"gate open ratio {snapshot.GateOpenRatio:P0}");
        Assert.True(snapshot.CompressorGainReductionMeanDb < -1.0,
            $"compressor mean {snapshot.CompressorGainReductionMeanDb:F2} dB");
    }

    private static float[] Tone()
    {
        var block = new float[Block];
        for (int i = 0; i < block.Length; i++)
        {
            block[i] = (float)(0.3 * Math.Sin(2 * Math.PI * 6000 * i / Rate));
        }

        return block;
    }
}
