using System;
using System.Collections.Generic;
using JockeyBox.Audio.Graph;
using JockeyBox.Tools;
using NAudio.Wave;

namespace JockeyBox.Audio.Endpoints;

/// <summary>
/// One <see cref="AsioOut"/> per driver name, shared by every strip of that interface.
///
/// <para><b>Why sharing is not optional.</b> ASIO is single-client: a second
/// <c>InitRecordAndPlayback</c> on the same driver returns
/// <c>DRVERR_DEVICE_ALREADY_OPEN</c>, so a 4i4 exposing four inputs cannot be opened once per
/// channel. One client opens all channels and every strip fans out from its
/// <c>AudioAvailable</c> event, mapping only its own channel(s) out of the interleaved block.</para>
///
/// <para>The reference count is per driver name: the device is created on the first subscriber
/// and stopped and disposed when the last one releases, so removing the final channel of an
/// interface also gives it back to another application.</para>
///
/// <para><b>The owner thread.</b> Every native call — open, init, play, stop, dispose, control
/// panel, channel count, block size, channel names — runs on <see cref="AsioOwnership"/>'s
/// single STA thread. This class only tracks reference counts under <see cref="_gate"/>; it
/// never makes a native call while holding that lock. <see cref="Acquire"/> is synchronous and
/// bounded by the owner's timeout; <see cref="Release"/> only posts, so a strip may be released
/// from the render thread.</para>
/// </summary>
public sealed class AsioDriverRegistry : IDisposable
{
    /// <summary>The strip-key kind for an ASIO source: <c>asio:&lt;driver&gt;#ch&lt;n&gt;</c>.</summary>
    public const string Kind = "asio";

    /// <summary>The process-wide registry: the ASIO client belongs to the process, not a strip.</summary>
    public static AsioDriverRegistry Shared { get; } = new();

    private sealed class Entry
    {
        public Entry(AsioOut device, int sourceChannels, int framesPerBuffer, int sampleRate)
        {
            Device = device;
            SourceChannels = sourceChannels;
            FramesPerBuffer = framesPerBuffer;
            SampleRate = sampleRate;
        }

        public AsioOut Device { get; }
        public int SourceChannels { get; }
        public int FramesPerBuffer { get; }

        /// <summary>The rate the driver actually runs at (reported, never assumed).</summary>
        public int SampleRate { get; }
        public int References { get; set; }
    }

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    /// <summary>
    /// One monitor per driver name, used only to serialise openers of the same driver. Held
    /// across the native open (which is the point), never touched by the render thread.
    /// </summary>
    private readonly Dictionary<string, object> _openLocks = new(StringComparer.Ordinal);

    private readonly object _gate = new();
    private bool _disposed;

    /// <summary>
    /// Joins the driver's client, opening it on the first subscriber. The caller must subscribe
    /// to the returned <see cref="AsioOut.AudioAvailable"/> before the device can raise it, which
    /// is why this stays synchronous: the strip builds its buffers and its handler before the
    /// registry has a chance to hand the device to anyone else.
    ///
    /// <para>Blocks for at most <see cref="AsioOwnership.DefaultTimeoutMs"/>. Never call this on
    /// the UI or render thread. <paramref name="sampleRate"/> is the rate the driver reported at
    /// init, which is not necessarily the rate the engine requested.</para>
    /// </summary>
    public AsioOut Acquire(string driverName, out int sourceChannels, out int framesPerBuffer,
                           out int sampleRate)
    {
        if (string.IsNullOrWhiteSpace(driverName))
        {
            throw new ArgumentException("an ASIO driver name is required", nameof(driverName));
        }

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_entries.TryGetValue(driverName, out Entry? joined))
            {
                joined.References++;
                sourceChannels = joined.SourceChannels;
                framesPerBuffer = joined.FramesPerBuffer;
                sampleRate = joined.SampleRate;
                return joined.Device;
            }
        }

        // Nothing open yet. Serialise openers of this driver, but never under _gate: opening is
        // a native call that can block for seconds and must not stall an unrelated Acquire or a
        // render-thread Release.
        object openLock = OpenLock(driverName);
        lock (openLock)
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_entries.TryGetValue(driverName, out Entry? raced))
                {
                    raced.References++;
                    sourceChannels = raced.SourceChannels;
                    framesPerBuffer = raced.FramesPerBuffer;
                    sampleRate = raced.SampleRate;
                    return raced.Device;
                }
            }

            AsioOwnership.OpenedDriver opened;
            try
            {
                opened = AsioOwnership.Shared.Open(driverName);
            }
            catch (TimeoutException)
            {
                // Already carries the driver name and the poison explanation; keep it intact so
                // the caller can tell a stuck driver from a missing one.
                throw;
            }
            catch (Exception ex) when (IsDeviceAlreadyOpen(ex))
            {
                throw new InvalidOperationException(
                    $"ASIO driver '{driverName}' is open in another application. ASIO is single-client, " +
                    "so close the other application's ASIO client (or its host) and re-enable this device.", ex);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    $"ASIO driver '{driverName}' could not be opened at {AudioEngine.Rate} Hz: {ex.Message}", ex);
            }

            lock (_gate)
            {
                if (_disposed)
                {
                    AsioOwnership.Shared.Release(driverName, opened.Device);
                    throw new ObjectDisposedException(nameof(AsioDriverRegistry));
                }

                var entry = new Entry(opened.Device, opened.Channels, opened.FramesPerBuffer,
                                      opened.SampleRate) { References = 1 };
                _entries.Add(driverName, entry);
                sourceChannels = entry.SourceChannels;
                framesPerBuffer = entry.FramesPerBuffer;
                sampleRate = entry.SampleRate;
                return entry.Device;
            }
        }
    }

    /// <summary>
    /// Drops one subscriber; the last one gives the driver back. The decrement and removal
    /// happen under the lock, then <c>Stop()</c> then <c>Dispose()</c> are posted to the owner.
    /// This never blocks: it is safe on the render thread.
    /// </summary>
    internal void Release(string driverName)
    {
        AsioOut? device;
        lock (_gate)
        {
            if (!_entries.TryGetValue(driverName, out Entry? entry)) return;
            if (--entry.References > 0) return;
            _entries.Remove(driverName);
            device = entry.Device;
        }

        AsioOwnership.Shared.Release(driverName, device);
    }

    /// <summary>
    /// The driver's buffer size in frames, or 0 when it is not open. ASIO publishes no input
    /// latency, so this is the figure a strip reports as the device's own delay. Cached at open:
    /// this is a dictionary read, not a driver call.
    /// </summary>
    public int FramesPerBuffer(string driverName)
    {
        lock (_gate)
        {
            return _entries.TryGetValue(driverName, out Entry? entry) ? entry.FramesPerBuffer : 0;
        }
    }

    /// <summary>
    /// The live device for a driver, if this process already holds it. The settings probe uses
    /// this to answer from the running client instead of opening a second one on a single-client
    /// driver. No native call is made here.
    /// </summary>
    internal bool TryGetLive(string driverName, out AsioOut device, out int sourceChannels)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(driverName, out Entry? entry))
            {
                device = entry.Device;
                sourceChannels = entry.SourceChannels;
                return true;
            }
        }

        device = null!;
        sourceChannels = 0;
        return false;
    }

    /// <summary>
    /// App shutdown: gives every remaining device back to the owner, then has the owner stop and
    /// dispose whatever is left and join its thread with a bound. The render thread must already
    /// be stopped when this is called.
    /// </summary>
    public void Shutdown(TimeSpan timeout)
    {
        Dispose();
        AsioOwnership.Shared.Shutdown(timeout);
    }

    public void Dispose()
    {
        List<KeyValuePair<string, Entry>> open;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            open = new List<KeyValuePair<string, Entry>>(_entries);
            _entries.Clear();
            _openLocks.Clear();
        }

        foreach (var pair in open)
        {
            pair.Value.References = 0;
            AsioOwnership.Shared.Release(pair.Key, pair.Value.Device);
        }
    }

    private object OpenLock(string driverName)
    {
        lock (_gate)
        {
            if (!_openLocks.TryGetValue(driverName, out object? gate))
            {
                _openLocks[driverName] = gate = new object();
            }

            return gate;
        }
    }

    /// <summary>
    /// True only for a genuine single-client collision: <c>DRVERR_DEVICE_ALREADY_OPEN</c> or
    /// "already open" anywhere in the exception chain. Shared with the settings probe, which
    /// must not call any other failure <c>InUse</c>.
    /// </summary>
    internal static bool IsDeviceAlreadyOpen(Exception ex)
    {
        for (Exception? e = ex; e != null; e = e.InnerException)
        {
            if (e.Message.Contains("DRVERR_DEVICE_ALREADY_OPEN", StringComparison.OrdinalIgnoreCase) ||
                e.Message.Contains("already open", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
