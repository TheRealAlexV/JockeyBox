using System;
using System.Collections.Generic;
using JockeyBox.Audio.Graph;
using Xunit;

namespace JockeyBox.Tests;

/// <summary>
/// The recording-device mixer: per-device volume, mute and monitor, summed into
/// the Recording and Monitor buses. No hardware: strips are fed a synthetic
/// source, which is the same <see cref="IMicSource"/> seam the live capture uses.
/// </summary>
public sealed class MicMixerTests
{
    private const int Frames = AudioEngine.BlockFrames;
    private const int Channels = AudioEngine.Channels;

    [Fact]
    public void Recording_sums_only_unmuted_devices()
    {
        var mixer = new MicMixer();
        mixer.SetStrips(new[]
        {
            Strip("a", 0.10f),
            Strip("b", 0.20f),
            Strip("c", 0.40f, muted: true),
        });

        var recording = new float[Frames * Channels];
        var monitor = new float[Frames * Channels];
        mixer.Render(Frames, recording, monitor, Channels);

        Assert.Equal(0.30f, recording[0], 5);
        Assert.Equal(0f, monitor[0], 5);
    }

    [Fact]
    public void Monitor_includes_a_muted_device_and_excludes_unflagged_ones()
    {
        var mixer = new MicMixer();
        mixer.SetStrips(new[]
        {
            Strip("audience", 0.30f),
            Strip("cue", 0.10f, muted: true, monitor: true),
        });

        var recording = new float[Frames * Channels];
        var monitor = new float[Frames * Channels];
        mixer.Render(Frames, recording, monitor, Channels);

        Assert.Equal(0.30f, recording[0], 5);
        Assert.Equal(0.10f, monitor[0], 5);
    }

    [Fact]
    public void Volume_is_app_domain_and_scales_both_sends()
    {
        var mixer = new MicMixer();
        mixer.SetStrips(new[] { Strip("a", 0.40f, volume: 0.5f, monitor: true) });

        var recording = new float[Frames * Channels];
        var monitor = new float[Frames * Channels];
        mixer.Render(Frames, recording, monitor, Channels);

        Assert.Equal(0.20f, recording[0], 5);
        Assert.Equal(0.20f, monitor[0], 5);
    }

    [Fact]
    public void Volume_is_clamped_to_the_app_range()
    {
        var strip = Strip("a", 0.40f, volume: 9f);
        Assert.Equal(2f, strip.Volume, 5);

        strip.Volume = -1f;
        Assert.Equal(0f, strip.Volume, 5);
    }

    [Fact]
    public void Peak_is_post_gain_and_unaffected_by_mute()
    {
        var mixer = new MicMixer();
        mixer.SetStrips(new[] { Strip("a", 0.25f, volume: 2f, muted: true) });

        var recording = new float[Frames * Channels];
        var monitor = new float[Frames * Channels];
        mixer.Render(Frames, recording, monitor, Channels);

        Assert.Equal(0f, recording[0], 5);      // muted
        Assert.Equal(0.50f, mixer.PeakAt(0), 5); // metered before mute
        Assert.Equal(0f, mixer.PeakAt(3), 5);    // out of range
    }

    [Fact]
    public void Empty_mixer_is_silence_and_zero_blocks()
    {
        var mixer = new MicMixer();
        var recording = new float[Frames * Channels];
        var monitor = new float[Frames * Channels];
        Array.Fill(recording, 1f);
        Array.Fill(monitor, 1f);
        mixer.Render(Frames, recording, monitor, Channels);

        Assert.Equal(0f, recording[0], 5);
        Assert.Equal(0f, monitor[0], 5);
        Assert.Equal(0, mixer.Count);
    }

    [Fact]
    public void SnapshotStrips_is_consistent_and_thread_safe_during_concurrent_writes()
    {
        var mixer = new MicMixer();
        mixer.SetStrips(new[]
        {
            Strip("mic1", 0.1f),
            Strip("mic2", 0.2f),
            Strip("mic3", 0.3f),
        });

        var cts = new System.Threading.CancellationTokenSource();
        cts.CancelAfter(TimeSpan.FromSeconds(1));

        var writeExceptions = new System.Collections.Concurrent.ConcurrentBag<Exception>();
        var readExceptions = new System.Collections.Concurrent.ConcurrentBag<Exception>();

        var writeThread = new System.Threading.Thread(() =>
        {
            int counter = 0;
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    counter++;
                    double gain = counter % 2 == 0 ? 6.0 : -6.0;
                    var update = new KeyValuePair<string, JockeyBox.Dsp.StripParameters>[]
                    {
                        new("mic1", JockeyBox.Dsp.StripParameters.Neutral with
                        {
                            Eq = JockeyBox.Dsp.EqParameters.Flat with { Gain31Db = gain }
                        }),
                        new("mic2", JockeyBox.Dsp.StripParameters.Neutral with
                        {
                            Eq = JockeyBox.Dsp.EqParameters.Flat with { Gain31Db = -gain }
                        }),
                    };
                    mixer.ApplyAll(update);
                }
                catch (Exception ex)
                {
                    writeExceptions.Add(ex);
                    break;
                }
            }
        });

        var readThread = new System.Threading.Thread(() =>
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    var snapshot = mixer.SnapshotStrips();
                    Assert.NotNull(snapshot);
                    Assert.True(snapshot.ContainsKey("mic1"));
                    Assert.True(snapshot.ContainsKey("mic2"));
                    Assert.True(snapshot.ContainsKey("mic3"));

                    // Verify each record is intact and never torn
                    var p1 = snapshot["mic1"];
                    var p2 = snapshot["mic2"];
                    var p3 = snapshot["mic3"];
                    Assert.True(p3.Eq.IsFlat, "mic3 is never written, so its snapshot value must stay neutral");
                    Assert.True(p1.Eq.Gain31Db == -p2.Eq.Gain31Db,
                        "mic1 and mic2 gains must stay opposite: a torn snapshot would mix two writes");
                }
                catch (Exception ex)
                {
                    readExceptions.Add(ex);
                    break;
                }
            }
        });

        writeThread.Start();
        readThread.Start();

        writeThread.Join();
        readThread.Join();

        Assert.Empty(writeExceptions);
        Assert.Empty(readExceptions);
    }

    private static MicStrip Strip(string id, float value, float volume = 1f, bool muted = false, bool monitor = false)
    {
        var strip = new MicStrip(id, new TestAudio.ConstantMic(value));
        strip.Volume = volume;
        strip.Muted = muted;
        strip.Monitor = monitor;
        return strip;
    }
}
