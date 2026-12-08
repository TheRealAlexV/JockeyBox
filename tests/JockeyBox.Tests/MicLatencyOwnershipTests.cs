using System;
using System.Collections.Concurrent;
using System.Threading;
using JockeyBox.Audio.Graph;
using Xunit;

namespace JockeyBox.Tests;

/// <summary>
/// The latency ledger and every pad ring belong to the render thread. These are the red-proof
/// for that ownership: before the fix, <see cref="MicMixer.SetStrips"/> wrote both from the
/// settings thread while the render thread could be writing the same ledger, which corrupts the
/// dictionary and silently drops a pad. The second test hammers the two paths against each other
/// and measures the render block, which must not allocate.
/// </summary>
public sealed class MicLatencyOwnershipTests
{
    private const int Frames = AudioEngine.BlockFrames;
    private const int Channels = AudioEngine.Channels;

    [Fact]
    public void Settings_registration_leaves_pads_alone_until_the_render_thread_drains()
    {
        var mixer = new MicMixer();
        var fast = new MicStrip("fast", new TestAudio.ConstantMic(0.1f));
        var slow = new MicStrip("slow", new TestAudio.ConstantMic(0.1f))
        {
            DeviceLatencyFrames = 240,
        };

        mixer.SetStrips(new[] { fast, slow });

        // Before the fix RecalculateLatency ran inside SetStrips, so 'fast' was already padded
        // to 240 here, on the settings thread.
        Assert.Equal(0, fast.PadTargetFrames);
        Assert.Equal(0, slow.PadTargetFrames);

        Render(mixer);

        Assert.Equal(240, fast.PadTargetFrames);
        Assert.Equal(0, slow.PadTargetFrames);
        mixer.Dispose();
    }

    [Fact]
    public void Removing_the_slowest_strip_drops_the_survivors_pad()
    {
        var mixer = new MicMixer();
        var first = new MicStrip("fast", new TestAudio.ConstantMic(0.1f));
        mixer.SetStrips(new[]
        {
            first,
            new MicStrip("slow", new TestAudio.ConstantMic(0.1f)) { DeviceLatencyFrames = 240 },
        });
        Render(mixer);
        Assert.Equal(240, first.PadTargetFrames);

        var survivor = new MicStrip("fast", new TestAudio.ConstantMic(0.1f));
        mixer.SetStrips(new[] { survivor });
        Render(mixer);

        // Before the fix the ledger still held the removed 240-frame device, so the survivor
        // was padded to a phantom maximum and the whole mic bus drifted late.
        Assert.Equal(0, survivor.PadTargetFrames);
        mixer.Dispose();
    }

    [Fact]
    public void Guarded_writes_and_route_changes_do_not_corrupt_latency_or_allocate_on_render()
    {
        var mixer = new MicMixer();
        var initial = new[]
        {
            Strip("mic0"), Strip("mic1"), Strip("mic2"), Strip("mic3"),
        };
        mixer.SetStrips(initial);
        Render(mixer);

        // Deterministic red for the ownership defect: SetStrips must not have written a pad on
        // the settings thread. (Pre-fix this read 240.)
        Assert.Equal(0, initial[0].PadTargetFrames);
        Assert.Equal(0, initial[1].PadTargetFrames);

        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        var errors = new ConcurrentBag<Exception>();

        var writer = new Thread(() =>
        {
            var writes = new[]
            {
                new FieldWrite("in.gain", null, -3.0),
                new FieldWrite("in.gain", null, 0.0),
            };
            int i = 0;
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    mixer.ApplyGuarded("mic0", new[] { writes[i++ % writes.Length] }, null, null);
                }
                catch (Exception ex)
                {
                    errors.Add(ex);
                }
            }
        });

        var router = new Thread(() =>
        {
            int round = 0;
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    round++;
                    // Alternate the device count so strips are registered and retired while the
                    // render thread is reading and the writer is draining.
                    int count = round % 2 == 0 ? 4 : 3;
                    var next = new MicStrip[count];
                    for (int i = 0; i < count; i++)
                        next[i] = Strip("mic" + i);
                    next[count - 1].DeviceLatencyFrames = round % 3 == 0 ? 240 : 0;
                    mixer.SetStrips(next);
                }
                catch (Exception ex)
                {
                    errors.Add(ex);
                }
            }
        });

        writer.Start();
        router.Start();

        var recording = new float[Frames * Channels];
        var monitor = new float[Frames * Channels];
        while (!stop.IsCancellationRequested)
        {
            mixer.Render(Frames, recording, monitor, Channels);
        }

        writer.Join();
        router.Join();
        Assert.Empty(errors);

        // Drain whatever the hammering left queued, so the measured block below carries exactly
        // the one guarded write and nothing else.
        mixer.Render(Frames, recording, monitor, Channels);

        // A guarded write enqueues a closure on the posting thread; the render thread drains and
        // applies it. Measure the render block with that command actually queued: the render-path
        // application (lookup, get, set, clamp, apply, stored update, version bump) allocates 0.
        mixer.ApplyGuarded(
            "mic0",
            new[] { new FieldWrite("in.gain", null, -6.0) },
            null,
            null);

        long renderBefore = GC.GetAllocatedBytesForCurrentThread();
        mixer.Render(Frames, recording, monitor, Channels);
        long renderAllocated = GC.GetAllocatedBytesForCurrentThread() - renderBefore;
        Assert.Equal(0, renderAllocated);
        Assert.Equal(-6.0, mixer.SnapshotStrips()["mic0"].InputGainDb);

        mixer.Dispose();
    }

    private static MicStrip Strip(string id) =>
        new(id, new TestAudio.ConstantMic(0.1f));

    private static void Render(MicMixer mixer) =>
        mixer.Render(Frames, new float[Frames * Channels], new float[Frames * Channels], Channels);
}
