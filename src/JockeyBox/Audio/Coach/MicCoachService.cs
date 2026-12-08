using System;
using System.Collections.Generic;
using System.Threading;
using JockeyBox.Dsp.Analysis;
using JockeyBox.Tools;

namespace JockeyBox.Audio.Coach;

/// <summary>
/// Owns the per-strip measurement state and publishes the latest snapshot for each strip. It
/// is the future home of the proposal engine; for now it only measures.
/// <para>
/// <b>Threading.</b> <see cref="Bind"/>, <see cref="Unbind"/> and the reader accessors take
/// <c>_gate</c> and run on the configuration or UI thread. The render thread never calls them:
/// it holds a direct <see cref="AnalysisTap"/> bound at strip creation and publishes through
/// <see cref="StripAnalysis"/>'s lock-free sequence. Publishing therefore never takes a lock
/// the audio thread could block on.
/// </para>
/// </summary>
public sealed class MicCoachService : IDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<string, StripAnalysis> _analyses = new(StringComparer.Ordinal);
    private readonly HashSet<string> _faultLogged = new(StringComparer.Ordinal);
    private readonly int _sampleRate;
    private readonly int _channels;
    private readonly int _blockFrames;

    private Thread? _worker;
    private volatile bool _running;
    private bool _started;
    private bool _workerStarted;
    private bool _disposed;

    /// <summary>Builds the service for the engine's rate, channel count and block size.</summary>
    public MicCoachService(int sampleRate, int channels, int blockFrames = 480)
    {
        if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        if (channels <= 0) throw new ArgumentOutOfRangeException(nameof(channels));
        if (blockFrames <= 0) throw new ArgumentOutOfRangeException(nameof(blockFrames));

        _sampleRate = sampleRate;
        _channels = channels;
        _blockFrames = blockFrames;
    }

    /// <summary>Number of strips currently measured.</summary>
    public int Count
    {
        get
        {
            lock (_gate) return _analyses.Count;
        }
    }

    /// <summary>
    /// Test seam: builds the per-device state. Null uses the real <see cref="StripAnalysis"/>.
    /// A substituted one is how a test presents a strip whose meters throw.
    /// </summary>
    internal Func<string, StripAnalysis>? AnalysisFactory { get; set; }

    /// <summary>
    /// Returns the tap for <paramref name="deviceId"/>, creating its state on first use. The
    /// same device keeps the same <see cref="StripAnalysis"/> (and so its history) across a
    /// strip rebuild.
    /// </summary>
    internal AnalysisTap Bind(string deviceId, JockeyBox.Dsp.MixerStrip? stage = null)
    {
        string id = deviceId ?? "";
        lock (_gate)
        {
            if (!_analyses.TryGetValue(id, out StripAnalysis? analysis))
            {
                analysis = AnalysisFactory != null
                    ? AnalysisFactory(id)
                    : new StripAnalysis(_sampleRate, _channels, stage, _blockFrames);
                _analyses[id] = analysis;
            }
            else if (stage != null)
            {
                // A retained device keeps its measurement history; rebind the current strip
                // so stage state follows a rebuilt strip rather than the disposed one.
                analysis.AttachStrip(stage);
            }

            EnsureWorkerUnderLock();
            return new AnalysisTap(analysis);
        }
    }

    /// <summary>Drops a strip's state; call only when no strip uses the device any more.</summary>
    internal void Unbind(string deviceId)
    {
        lock (_gate) _analyses.Remove(deviceId ?? "");
    }

    /// <summary>
    /// The latest complete snapshot for a device, or null when the device is not measured or
    /// has not processed a block yet. Never returns a torn snapshot and never blocks the render
    /// thread.
    /// </summary>
    public AnalysisSnapshot? SnapshotFor(string deviceId)
    {
        StripAnalysis? analysis;
        lock (_gate)
        {
            if (!_analyses.TryGetValue(deviceId ?? "", out analysis)) return null;
        }

        return analysis.TryRead(out AnalysisSnapshot snapshot) ? snapshot : null;
    }

    /// <summary>The device ids currently measured, in no particular order.</summary>
    public IReadOnlyList<string> DeviceIds
    {
        get
        {
            lock (_gate)
            {
                var ids = new string[_analyses.Count];
                _analyses.Keys.CopyTo(ids, 0);
                return ids;
            }
        }
    }

    /// <summary>
    /// Starts the analysis thread on first use, under the configuration gate. The render thread
    /// never reaches this: only <see cref="Bind"/> and <see cref="Unbind"/> do.
    /// </summary>
    private void EnsureWorkerUnderLock()
    {
        if (_started) return;

        _started = true;
        _running = true;
        _worker = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Name = "Mic Coach analysis",
            Priority = ThreadPriority.BelowNormal,
        };
        _worker.Start();
        _workerStarted = true;
    }

    private void WorkerLoop()
    {
        while (_running)
        {
            try
            {
                // The gate only serialises configuration and reader access; the audio thread
                // never takes it, so draining here cannot block a render block.
                lock (_gate)
                {
                    foreach (var pair in _analyses)
                    {
                        StripAnalysis analysis = pair.Value;
                        try
                        {
                            analysis.Drain();
                            if (analysis.Faults != 0) LogFaultOnceUnderLock(pair.Key, null);
                        }
                        catch (Exception ex)
                        {
                            // One strip's failure must not stop the strips after it: each gets its
                            // own pass, and Drain has already advanced past the poisoned block.
                            LogFaultOnceUnderLock(pair.Key, ex);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                // The process-level net that used to sit here: logging itself can throw (a full
                // disk, a closed output), and an escaping exception would kill the process.
                Log.Error("mic coach analysis failed", ex);
            }

            Thread.Sleep(20);
        }
    }

    /// <summary>One line per strip, ever: a meter that throws every block must not flood the
    /// log 50 times a second. Caller holds <see cref="_gate"/>.</summary>
    private void LogFaultOnceUnderLock(string deviceId, Exception? ex)
    {
        if (!_faultLogged.Add(deviceId)) return;
        Log.Error(
            ex == null
                ? $"mic coach: '{deviceId}' meters threw; dropped the poisoned block"
                : $"mic coach: '{deviceId}' analysis failed; dropped the strip's blocks",
            ex);
    }

    /// <summary>
    /// Stops the analysis thread. The thread is a background thread, so a forgotten dispose
    /// never keeps the process alive.
    /// </summary>
    public void Dispose()
    {
        Thread? worker;
        bool started;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _running = false;
            worker = _worker;
            started = _workerStarted;
            _worker = null;
        }

        // Join only a thread that actually reached Start(): an unstarted Thread has no state to
        // wait for and Join throws ThreadStateException. Join outside _gate because the worker
        // takes _gate on every pass, so holding it here would deadlock the shutdown. A second
        // Dispose sees _disposed and returns without touching the worker again.
        if (worker != null && started)
        {
            worker.Join();
        }
    }
}
