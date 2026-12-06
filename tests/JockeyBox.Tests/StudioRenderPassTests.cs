using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using JockeyBox.Audio.Graph;
using JockeyBox.Data;
using JockeyBox.Library;
using JockeyBox.Settings;
using JockeyBox.Views.Studio;
using Xunit;

namespace JockeyBox.Tests;

/// <summary>
/// The Studio drives the gate through <see cref="AudioEngine"/>'s offline loop
/// rather than calling <c>DeckSource.Read</c> itself. Wave 1 proved the gate at
/// the deck; these tests prove the same gate is audible (and measurable) when the
/// engine is the one pulling the deck — which is the path the render uses.
/// </summary>
public sealed class StudioRenderPassTests
{
    private const int Rate = 48_000;

    [Fact]
    public async Task EngineOffline_Gate_mutes_the_vocals_lane_inside_the_range()
    {
        string vocals = TestAudio.WriteConstantWav(0.25f, 2.0, Rate);

        var samples = await RenderAsync(vocals, 2.0, gate: new[] { (0.6, 1.4) });
        double inside = Rms(samples, 0.75, 1.25);
        double outside = Rms(samples, 0.05, 0.45);

        var profile = new System.Text.StringBuilder();
        for (double t = 0; t < 1.9; t += 0.1)
            profile.Append($"{t:0.0}:{Rms(samples, t, t + 0.1):0.0000} ");
        Assert.True(outside > 0.05, $"expected audio before the range, got {outside:0.0000}; {profile}");
        Assert.True(inside < outside * 0.05,
            $"gate did not mute: inside {inside:0.0000} vs outside {outside:0.0000}; profile {profile}");
    }

    [Fact]
    public async Task EngineOffline_No_gate_leaves_the_vocals_lane_at_full_level()
    {
        string vocals = TestAudio.WriteConstantWav(0.25f, 2.0, Rate);

        var samples = await RenderAsync(vocals, 2.0, gate: Array.Empty<(double, double)>());
        double inside = Rms(samples, 0.75, 1.25);
        double outside = Rms(samples, 0.05, 0.45);

        Assert.InRange(inside / outside, 0.95, 1.05);
    }

    /// <summary>
    /// The measurement the render reports, end to end: an equal-level bed and
    /// vocal gated over a window must read about −3 dB inside it (power halves).
    /// A gate that reached only part of the lane would read near 0 dB here, which
    /// is what makes this the regression test for the reported number.
    /// </summary>
    [Fact]
    public void MeasureDelta_Equal_levels_gated_over_half_the_window_reads_about_minus_3_db()
    {
        const int frames = Rate * 2;
        var bed = new float[frames * 2];
        var vocals = new float[frames * 2];
        // Different tones so the two stems add as uncorrelated audio (halving the
        // power, -3 dB) rather than as a coherent double (-6 dB), which is what a
        // real vocal and backing do.
        for (int f = 0; f < frames; f++)
        {
            float b = (float)(0.2 * Math.Sin(2 * Math.PI * 220 * f / Rate));
            float v = (float)(0.2 * Math.Sin(2 * Math.PI * 440 * f / Rate));
            bed[f * 2] = bed[f * 2 + 1] = b;
            vocals[f * 2] = vocals[f * 2 + 1] = v;
        }

        var gatedVocals = (float[])vocals.Clone();
        for (int i = Rate * 2; i < Rate * 4; i++) gatedVocals[i] = 0f;

        var open = StudioRenderMath.Sum(bed, vocals);
        var gated = StudioRenderMath.Sum(bed, gatedVocals);
        var delta = StudioRenderMath.MeasureDelta(gated, open, 2, Rate, new[] { (1.0, 2.0) });

        Assert.True(delta.Measured);
        Assert.InRange(delta.DeltaDb, -3.3, -2.7);
        Assert.Contains("RMS delta inside gated ranges", delta.Describe());
    }

    private static async Task<float[]> RenderAsync(string vocals, double seconds,
                                                   IReadOnlyList<(double, double)> gate)
    {
        using var engine = new AudioEngine();
        var deck = engine.DeckA;
        deck.SetTempo(1.0);
        await deck.LoadAsync(vocals, karaokePath: null, karaokeSyncOffsetMs: 0,
            startSeconds: 0, playWhenReady: false, vocalsPath: vocals);
        deck.SetStemMode(StemKind.Vocals, rampMs: 0);
        deck.SetVocalsGain(1f);
        if (gate.Count > 0) deck.SetVocalGate(gate);
        deck.Play();

        var blocks = new List<float[]>();
        engine.StartOffline((buffer, count) =>
        {
            int samples = count * AudioEngine.Channels;
            var copy = new float[samples];
            Array.Copy(buffer, copy, samples);
            blocks.Add(copy);
        }, seconds);

        var spin = new SpinWait();
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (engine.IsRunning && DateTime.UtcNow < deadline) spin.SpinOnce();
        Assert.False(engine.IsRunning, "offline render did not finish");

        int length = 0;
        foreach (var block in blocks) length += block.Length;
        var output = new float[length];
        int at = 0;
        foreach (var block in blocks)
        {
            Array.Copy(block, 0, output, at, block.Length);
            at += block.Length;
        }

        return output;
    }

    private static double Rms(float[] interleaved, double from, double to)
    {
        int start = (int)(from * Rate) * 2;
        int end = Math.Min(interleaved.Length / 2, (int)(to * Rate)) * 2;
        double power = 0;
        int n = 0;
        for (int i = start; i < end; i++, n++) power += interleaved[i] * (double)interleaved[i];
        return n == 0 ? 0 : Math.Sqrt(power / n);
    }

    // ---------------------------------------------------------------- B1 / B2

    [Fact]
    public async Task Render_refuses_a_vocals_only_track_whose_backing_is_the_source()
    {
        string song = TestAudio.WriteConstantWav(0.2f, 1.0, Rate);
        string vocals = TestAudio.WriteConstantWav(0.2f, 1.0, Rate);
        try
        {
            bool registered = false;
            var request = new StudioRenderRequest(
                SourcePath: song,
                BackingPath: song, // what ResolvePaths does when there is no instrumental stem
                VocalsPath: vocals,
                Ranges: new List<StudioRangeItem> { new(0.2, 0.8) },
                Title: "Song",
                TrackId: 1,
                SetAsset: _ => registered = true);

            var result = await StudioRenderer.RenderAsync(request, null, CancellationToken.None);

            Assert.False(result.Ok);
            Assert.Contains("no instrumental stem", result.Error ?? "", StringComparison.OrdinalIgnoreCase);
            Assert.False(registered, "a refused render must not register a manifest row");
            Assert.False(File.Exists(KaraokeNaming.GatedPathFor(song)),
                "a refused render must not write a file");
        }
        finally
        {
            TestAudio.TryDelete(song);
            TestAudio.TryDelete(vocals);
        }
    }

    [Fact]
    public async Task Studio_preview_installs_the_gate_after_the_deck_swap()
    {
        string backing = TestAudio.WriteConstantWav(0.0f, 1.0, Rate);
        string vocals = TestAudio.WriteConstantWav(0.25f, 1.0, Rate);
        try
        {
            var settings = new AppSettings { MainOutputDeviceId = "", MonitorOutputDeviceId = "" };
            using var host = new StudioAudioHost(settings);
            host.UseOfflineOutputForTest();

            await host.OpenAsync(backing, vocals,
                new[] { (TimeSpan.FromSeconds(0.2), TimeSpan.FromSeconds(0.8)) },
                CancellationToken.None);
            host.PumpPreviewForTest(); // drain the swap and then the gate, in order

            float inside = host.PreviewGateGainAt(0.5);
            Assert.True(inside < 0.1f,
                $"the deck reports no gate in effect at 0.5 s (gain {inside:0.000}); the swap cleared it");
            Assert.Equal(1f, host.PreviewGateGainAt(0.95), precision: 3);
        }
        finally
        {
            TestAudio.TryDelete(backing);
            TestAudio.TryDelete(vocals);
        }
    }

    // ---------------------------------------------------------------- shipped render path

    [Fact]
    public async Task RenderAsync_registers_the_gated_take_with_duration_version_ranges_and_hashes()
    {
        string backing = TestAudio.WriteConstantWav(0.1f, 1.0, Rate);
        string vocals = TestAudio.WriteConstantWav(0.1f, 1.0, Rate);
        string source = Path.Combine(Path.GetDirectoryName(backing)!, "Song.mp3");
        KaraokeAsset? asset = null;

        StudioRenderer.EncoderOverride = (_, path, _) =>
        {
            File.WriteAllText(path, "encoded");
            return Task.CompletedTask;
        };

        try
        {
            var ranges = new List<StudioRangeItem>
            {
                new(0.2, 0.8, enabled: true),
                new(0.1, 0.15, enabled: false),
            };
            var request = new StudioRenderRequest(
                SourcePath: source,
                BackingPath: backing,
                VocalsPath: vocals,
                Ranges: ranges,
                Title: "Song",
                TrackId: 7,
                SetAsset: a => asset = a);

            var result = await StudioRenderer.RenderAsync(request, null, CancellationToken.None);

            Assert.True(result.Ok, result.Error);
            Assert.NotNull(asset);
            Assert.Equal(AudioVariant.Gated, asset!.Variant);
            Assert.Equal(StudioRenderer.Model, asset.Model);
            Assert.Equal("ready", asset.Status);
            Assert.True(asset.DurationMs > 500, $"duration_ms was {asset.DurationMs}");

            using var doc = JsonDocument.Parse(asset.SettingsJson!);
            Assert.Equal(StudioRanges.SettingsVersion, doc.RootElement.GetProperty("Version").GetInt32());
            Assert.Equal(2, doc.RootElement.GetProperty("Ranges").GetArrayLength());

            var hashes = doc.RootElement.GetProperty("SourceHashes");
            Assert.Equal(64, hashes.GetProperty("Backing").GetString()!.Length);
            Assert.Equal(64, hashes.GetProperty("Vocals").GetString()!.Length);
            Assert.Equal(64, asset.SourceHash!.Length);

            Assert.True(File.Exists(KaraokeNaming.GatedPathFor(source)));
        }
        finally
        {
            StudioRenderer.EncoderOverride = null;
            TestAudio.TryDelete(KaraokeNaming.GatedPathFor(source));
            TestAudio.TryDelete(backing);
            TestAudio.TryDelete(vocals);
        }
    }
}
