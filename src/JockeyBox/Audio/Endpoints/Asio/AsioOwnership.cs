using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using JockeyBox.Audio.Graph;
using JockeyBox.Tools;
using NAudio.Wave;

namespace JockeyBox.Audio.Endpoints;

/// <summary>
/// The one thread that touches an ASIO driver.
///
/// <para><b>Why.</b> An ASIO driver is opened on the UI thread, at startup on a thread-pool
/// thread, and by the settings probe on its own STA thread. Every one of those call sites was a
/// native call that could block for seconds, and the render thread could end up disposing the
/// shared <see cref="AsioOut"/> while the driver callback was inside native code. A single
/// dedicated STA thread (<c>asio-owner</c>) now owns the whole control plane:
/// <c>new AsioOut</c>, <c>InitRecordAndPlayback</c>, <c>Play</c>, <c>Stop</c>, <c>Dispose</c>,
/// <c>ShowControlPanel</c> and every property read that reaches the driver
/// (<c>DriverInputChannelCount</c>, <c>FramesPerBuffer</c>, <c>AsioInputChannelName</c>).</para>
///
/// <para><b>What is not on it.</b> The <c>AudioAvailable</c> callback stays on the driver's own
/// thread and keeps writing into each strip's ring; the owner never touches audio data.
/// Waiting for audio in the owner would put a second clock on the control plane and make the
/// owner as jittery as the driver.</para>
///
/// <para><b>Synchronous acquire, bounded.</b> <see cref="Open"/> blocks the calling thread for
/// at most <see cref="DefaultTimeoutMs"/> and rethrows the owner's exception unchanged. A
/// timeout poisons that driver: later acquires fail fast with a clear message instead of
/// queueing behind a stuck owner. The render thread never calls <see cref="Open"/>.</para>
///
/// <para><b>Fire-and-forget release.</b> <see cref="Release"/> posts <c>Stop()</c> then
/// <c>Dispose()</c> and returns immediately, so a strip can be released from the render thread
/// without blocking on the driver.</para>
/// </summary>
internal sealed class AsioOwnership : IDisposable
{
    /// <summary>The process-wide owner: ASIO is a process-wide client, not a strip's.</summary>
    public static AsioOwnership Shared { get; } = new();

    /// <summary>Upper bound on any control-plane call. Never wait unbounded on a UI thread.</summary>
    public const int DefaultTimeoutMs = 10_000;

    /// <summary>
    /// A driver opened on the owner: its device plus the facts read once at open.
    /// <see cref="SampleRate"/> is the rate the driver actually runs at, read after
    /// init - it need not match the rate the engine asked for.
    /// </summary>
    public sealed record OpenedDriver(AsioOut Device, int Channels, int FramesPerBuffer, int SampleRate);

    private readonly BlockingCollection<Action> _queue = new(new ConcurrentQueue<Action>());

    /// <summary>Guards thread creation and the stopped flag; never held across native code.</summary>
    private readonly object _lifecycle = new();

    /// <summary>Guards the poisoned set only.</summary>
    private readonly object _poisonGate = new();
    private readonly HashSet<string> _poisoned = new(StringComparer.Ordinal);

    /// <summary>Devices the owner has opened and not yet disposed. Owner thread only.</summary>
    private readonly HashSet<AsioOut> _open = new();

    private Thread? _thread;
    private volatile bool _stopped;

    /// <summary>
    /// A previous control-plane call on this driver timed out, so the owner is stuck inside it.
    /// Later calls must not queue behind it.
    /// </summary>
    public bool IsPoisoned(string driverName)
    {
        lock (_poisonGate) return _poisoned.Contains(driverName);
    }

    private bool Poison(string driverName)
    {
        lock (_poisonGate) return _poisoned.Add(driverName);
    }

    private static InvalidOperationException PoisonedFailure(string driverName) =>
        new($"ASIO driver '{driverName}' is unavailable: an earlier operation on it timed out and the " +
            "ASIO owner thread stopped responding to it. Restart JockeyBox to retry this driver.");

    /// <summary>Starts the owner thread on first use; false once it has been shut down.</summary>
    private bool EnsureThread()
    {
        lock (_lifecycle)
        {
            if (_stopped) return false;
            if (_thread != null) return true;

            var thread = new Thread(Pump)
            {
                IsBackground = true,
                Name = "asio-owner",
            };
            try
            {
                // ASIO drivers expect the thread that opened them to be an STA, as the shells
                // that host them are.
                thread.SetApartmentState(ApartmentState.STA);
            }
            catch (PlatformNotSupportedException)
            {
                // Non-Windows test host: no ASIO driver is reachable from here anyway.
            }

            _thread = thread;
            thread.Start();
            return true;
        }
    }

    private void Pump()
    {
        foreach (Action work in _queue.GetConsumingEnumerable())
        {
            try
            {
                work();
            }
            catch (Exception ex)
            {
                // Every work item reports its own failure; this is the belt-and-braces case.
                Log.Warn($"asio-owner: work item threw outside its own guard ({ex.Message})");
            }
        }
    }

    /// <summary>
    /// Runs <paramref name="work"/> on the owner and waits at most <paramref name="timeoutMs"/>.
    /// The owner's exception is rethrown unchanged (not wrapped in an AggregateException).
    /// </summary>
    private T Run<T>(string driverName, string operation, Func<T> work, int timeoutMs = DefaultTimeoutMs)
    {
        if (IsPoisoned(driverName)) throw PoisonedFailure(driverName);
        if (!EnsureThread())
            throw new InvalidOperationException("the ASIO owner thread has already stopped");

        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool queued;
        try
        {
            queued = _queue.TryAdd(() =>
            {
                try { completion.TrySetResult(work()); }
                catch (Exception ex) { completion.TrySetException(ex); }
            });
        }
        catch (InvalidOperationException)
        {
            queued = false; // the queue was completed by Shutdown
        }

        if (!queued)
            throw new InvalidOperationException("the ASIO owner thread is shutting down");

        if (!completion.Task.Wait(timeoutMs))
        {
            if (Poison(driverName))
            {
                Log.Warn($"asio: '{driverName}' {operation} did not finish within {timeoutMs / 1000.0:0.#} s; " +
                         "the owner thread is stuck in the driver, so this driver is now poisoned " +
                         "(further attempts fail without touching it)");
            }

            throw new TimeoutException(
                $"ASIO {operation} for '{driverName}' timed out after {timeoutMs} ms: the driver stopped " +
                "responding. This driver stays unavailable until JockeyBox restarts.");
        }

        return completion.Task.GetAwaiter().GetResult();
    }

    /// <summary>Posts a control-plane action and returns without waiting for it.</summary>
    private bool Post(string driverName, string operation, Action work)
    {
        if (IsPoisoned(driverName))
        {
            Log.Warn($"asio: '{driverName}' {operation} skipped: the driver is poisoned");
            return false;
        }

        if (!EnsureThread())
        {
            Log.Warn($"asio: '{driverName}' {operation} skipped: the ASIO owner thread has stopped");
            return false;
        }

        try
        {
            return _queue.TryAdd(() =>
            {
                try { work(); }
                catch (Exception ex) { Log.Warn($"asio: '{driverName}' {operation} failed ({ex.Message})"); }
            });
        }
        catch (InvalidOperationException)
        {
            Log.Warn($"asio: '{driverName}' {operation} skipped: the ASIO owner thread is shutting down");
            return false;
        }
    }

    /// <summary>
    /// Opens the driver on the owner: <c>new AsioOut</c>, channel count, init at the engine rate,
    /// <c>Play</c>, block size. Blocks the caller for at most <see cref="DefaultTimeoutMs"/> and
    /// rethrows the owner's exception unchanged.
    /// </summary>
    public OpenedDriver Open(string driverName)
    {
        return Run(driverName, "open", () =>
        {
            string[] names;
            try
            {
                names = AsioOut.GetDriverNames();
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"ASIO is not available on this machine ({ex.Message}).", ex);
            }

            if (Array.IndexOf(names, driverName) < 0)
            {
                string available = names.Length == 0 ? "none installed" : string.Join(", ", names);
                throw new ArgumentException(
                    $"ASIO driver '{driverName}' was not found. Installed ASIO drivers: {available}.",
                    nameof(driverName));
            }

            AsioOut? device = null;
            try
            {
                // The ctor opens the driver vtable: ASIO is single-client, so this is the call
                // that fails while another application already holds the interface.
                device = new AsioOut(driverName);

                int channels = device.DriverInputChannelCount;
                if (channels <= 0)
                {
                    throw new InvalidOperationException($"ASIO driver '{driverName}' exposes no input channels.");
                }

                // Capture only: no playback provider, every input channel, the engine's rate.
                device.InitRecordAndPlayback(null, channels, AudioEngine.Rate);
                device.Play();

                int framesPerBuffer = device.FramesPerBuffer;
                int sampleRate = ReadSampleRate(device);
                _open.Add(device);
                return new OpenedDriver(device, channels, framesPerBuffer, sampleRate);
            }
            catch
            {
                try { device?.Dispose(); } catch { }
                throw;
            }
        });
    }

    /// <summary>
    /// Fire-and-forget: posts <c>Stop()</c> then <c>Dispose()</c>, in that order, after every
    /// control-plane call already queued for this driver. Never blocks the caller, so it is safe
    /// on the render thread.
    /// </summary>
    public void Release(string driverName, AsioOut device)
    {
        Post(driverName, "release", () =>
        {
            _open.Remove(device);

            try { device.Stop(); }
            catch (Exception ex) { Log.Warn($"asio: '{driverName}' stop failed ({ex.Message})"); }

            try { device.Dispose(); }
            catch (Exception ex) { Log.Warn($"asio: '{driverName}' dispose failed ({ex.Message})"); }
        });
    }

    /// <summary>Channel count of an open device, read on the owner.</summary>
    public int InputChannelCount(string driverName, AsioOut device) =>
        Run(driverName, "read channel count", () => device.DriverInputChannelCount);

    /// <summary>Block size of an open device, read on the owner.</summary>
    public int FramesPerBuffer(string driverName, AsioOut device) =>
        Run(driverName, "read frames per buffer", () => device.FramesPerBuffer);

    /// <summary>Every input channel name of an open device, read on the owner.</summary>
    public IReadOnlyList<string> InputChannelNames(string driverName, AsioOut device, int channels) =>
        Run(driverName, "read channel names", () => ReadNames(device, channels));

    /// <summary>
    /// Names of a driver that is not open in this process: opens a temporary device on the owner,
    /// reads the names, closes it. Nothing else is started.
    /// </summary>
    public IReadOnlyList<string> ProbeChannelNames(string driverName)
    {
        return Run(driverName, "probe channel names", () =>
        {
            AsioOut? device = null;
            try
            {
                // The constructor loads the driver and builds its capabilities without starting
                // playback, so this is a read of what the driver reports, not a capture.
                device = new AsioOut(driverName);
                return ReadNames(device, device.DriverInputChannelCount);
            }
            finally
            {
                try { device?.Dispose(); } catch { /* disposal must not mask the answer */ }
            }
        });
    }

    private static IReadOnlyList<string> ReadNames(AsioOut device, int channels)
    {
        int count = Math.Max(channels, 0);
        var names = new string[count];
        for (int i = 0; i < count; i++)
        {
            string? name = null;
            try { name = device.AsioInputChannelName(i); } catch { /* index-only fallback below */ }
            names[i] = name ?? "";
        }

        return names;
    }

    /// <summary>
    /// The rate the driver actually runs at, read on the owner after init. NAudio 2.2.1's
    /// <see cref="AsioOut"/> exposes no input format or sample-rate property, so its private
    /// driver is asked through ASIO's own <c>GetSampleRate</c> (falling back to the
    /// capabilities struct). 0 means the driver did not report one; it is never a guess.
    /// </summary>
    private static int ReadSampleRate(AsioOut device)
    {
        foreach (string fieldName in new[] { "driver", "asioDriver" })
        {
            object? driver = null;
            try
            {
                driver = typeof(AsioOut)
                    .GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)
                    ?.GetValue(device);
            }
            catch { }

            if (driver == null) continue;

            try
            {
                if (driver.GetType().GetMethod("GetSampleRate", Type.EmptyTypes)
                        ?.Invoke(driver, null) is double direct && direct > 0)
                {
                    return (int)Math.Round(direct);
                }
            }
            catch { }

            try
            {
                Type type = driver.GetType();
                object? capabilities = type.GetProperty("Capabilities")?.GetValue(driver)
                    ?? type.GetField("Capabilities",
                            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                        ?.GetValue(driver);
                if (capabilities == null) continue;

                Type caps = capabilities.GetType();
                object? value = caps.GetProperty("SampleRate")?.GetValue(capabilities)
                    ?? caps.GetField("SampleRate",
                            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                        ?.GetValue(capabilities);
                if (value is double rate && rate > 0) return (int)Math.Round(rate);
            }
            catch { }
        }

        return 0;
    }

    /// <summary>Opens the driver's own control panel on the owner. Fire-and-forget.</summary>
    public void ShowControlPanel(string driverName, AsioOut device) =>
        Post(driverName, "show control panel", () => device.ShowControlPanel());

    /// <summary>
    /// Stops and disposes every device still open, then drains and joins the owner thread with a
    /// bound. Anything already queued (including fire-and-forget releases) runs first.
    /// </summary>
    public void Shutdown(TimeSpan timeout)
    {
        Thread? thread;
        lock (_lifecycle)
        {
            thread = _thread;
            if (!_stopped)
            {
                _stopped = true;
                if (thread == null)
                {
                    try { _queue.CompleteAdding(); } catch (ObjectDisposedException) { }
                }
                else
                {
                    try
                    {
                        _queue.TryAdd(StopAll);
                        _queue.CompleteAdding();
                    }
                    catch (ObjectDisposedException) { }
                    catch (InvalidOperationException) { }
                }
            }
        }

        if (thread == null) return;
        if (!thread.Join(timeout))
        {
            Log.Warn($"asio: the owner thread did not exit within {timeout.TotalSeconds:0.#} s; " +
                     "leaving it as a background thread");
        }
    }

    /// <summary>Owner thread only: Stop then Dispose for every device it still holds.</summary>
    private void StopAll()
    {
        foreach (AsioOut device in new List<AsioOut>(_open))
        {
            try { device.Stop(); } catch { }
            try { device.Dispose(); } catch { }
        }

        _open.Clear();
    }

    public void Dispose() => Shutdown(TimeSpan.FromSeconds(2));
}
