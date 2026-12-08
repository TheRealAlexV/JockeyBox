using System;
using System.Collections.Generic;
using JockeyBox.Audio.Coach;
using JockeyBox.Audio.Endpoints;
using JockeyBox.Dsp;
using JockeyBox.Tools;

namespace JockeyBox.Audio.Graph;

/// <summary>
/// One recording device in the mixer: its capture, its app-domain gain, its mute
/// and its monitor send. Volume, mute and monitor are all app-domain; the Windows
/// recording level (<c>IAudioEndpointVolume</c>) is never touched.
///
/// <para><b>Mute vs Monitor.</b> Mute removes the device from everywhere the
/// audience can hear (Recording, Bridge): a muted device is silent. Monitor is an
/// <i>additional</i> send to the operator's Monitor bus, and it survives mute -
/// muting your own vocal must not remove your own cue. A device with Monitor off
/// (the default) never reaches Monitor.</para>
/// </summary>
public sealed class MicStrip : IDisposable
{
    private readonly IMicSource? _source;
    private readonly MicCapture? _capture;

    /// <summary>
    /// This device's channel strip. Built in the constructor, so the render path never
    /// allocates; it processes the device block once, before both sends.
    /// </summary>
    private readonly InterleavedMixerStrip _strip;

    /// <summary>
    /// Alignment delay. Its ring is sized from the pad actually needed. It is written only on
    /// the render thread, from a posted recalculation, so the render path never allocates and a
    /// settings-thread write cannot be overwritten by the block in flight.
    /// </summary>
    private readonly PadRing _pad = new(AudioEngine.Channels);

    /// <summary>
    /// Echo cancellation for this device, or null until the mixer supplies the
    /// engine's reference. Created disabled; the per-device setting turns it on.
    /// </summary>
    private AecStage? _aec;

    private AecReference? _aecReference;
    private bool _aecEnabled;

    /// <summary>
    /// Raised when this strip's chain latency may have changed: the AEC was toggled or faulted,
    /// or the captured device latency changed. The mixer sets it and turns it into a posted
    /// recalculation, because the ledger and the pads are owned by the render thread. It may
    /// fire on the render thread (an AEC fault inside <see cref="Process"/>), which is safe: the
    /// handler only enqueues.
    /// </summary>
    internal Action? LatencyChanged { get; set; }

    private int _deviceLatencyFrames;

    private int _disposed;
    private int _padClampLogged;
    private volatile bool _mixerEnabled;
    private int _started;
    private int _failedLogged;
    private volatile float _volume = 1f;
    private volatile bool _muted;
    private volatile bool _monitor;
    private volatile float _peak;

    /// <param name="deviceId">Capture endpoint id; empty means "system default".</param>
    public MicStrip(string deviceId)
    {
        DeviceId = deviceId ?? "";

        // A composite key names one channel of a multi-channel source. Every strip of an ASIO
        // interface shares one client (ASIO is single-client) and reads its own channel from it.
        if (DeviceSourceKey.TryParse(
                DeviceId, out string kind, out string endpoint, out int channel, out AsioChannelMode mode) &&
            channel >= 0 && string.Equals(kind, AsioDriverRegistry.Kind, StringComparison.Ordinal))
        {
            try
            {
                var asio = new AsioInput(endpoint, channel, mode);
                _source = asio;
                DeviceLatencyFrames = asio.DeviceLatencyFrames;
            }
            catch (Exception ex)
            {
                // The shared driver could not be opened (unplugged, held by another client, or the
                // owner timed out and poisoned it). The strip still exists and reads silence, so a
                // settings apply never takes the whole device list down with one bad interface.
                Log.Warn($"mic: ASIO source '{DeviceId}' failed to open ({ex.Message}), skipped");
            }

            // Display only: the key stays DeviceId, byte for byte. Channel names come from the
            // driver when the strip opened, so an unopened interface still reads
            // "Focusrite USB ASIO · ch 1" instead of leaking "asio:…#ch0" to the operator.
            _displayName = DeviceSourceKey.DisplayName(
                DeviceId, kind, (_source as AsioInput)?.ChannelNames);

            _strip = new InterleavedMixerStrip(AudioEngine.Rate, AudioEngine.Channels, AudioEngine.BlockFrames);
            return;
        }

        _capture = new MicCapture(DeviceId);
        _source = _capture;
        _strip = new InterleavedMixerStrip(AudioEngine.Rate, AudioEngine.Channels, AudioEngine.BlockFrames);
    }

    /// <summary>Test hook: a synthetic source (no hardware, no thread).</summary>
    internal MicStrip(string deviceId, IMicSource source)
    {
        DeviceId = deviceId ?? "";
        _source = source;
        _strip = new InterleavedMixerStrip(AudioEngine.Rate, AudioEngine.Channels, AudioEngine.BlockFrames);
    }

    /// <summary>The capture endpoint id this strip is bound to.</summary>
    public string DeviceId { get; }

    /// <summary>Friendly label of an ASIO channel source; null for every other source.</summary>
    private readonly string? _displayName;

    /// <summary>The endpoint's friendly name once opened (the device list's label otherwise).</summary>
    public string DeviceName => _capture?.DeviceName ?? _displayName ?? DeviceId;

    /// <summary>
    /// The device's native rate, for the mixer's rate label. An ASIO source reports the rate its
    /// driver actually runs at (read when the owner opened it), not the engine's requested rate.
    /// Zero only when neither source opened.
    /// </summary>
    public int MixRate => _capture?.DeviceRate ?? (_source as AsioInput)?.DeviceRate ?? 0;

    /// <summary>True when the capture actually opened; false means "failed, skipped".</summary>
    public bool IsOpen => _capture == null || _capture.IsCapturing;

    /// <summary>The capture this strip owns (null for a synthetic test strip).</summary>
    public MicCapture? Capture => _capture;

    /// <summary>App-domain gain, 0..2 (0..200%).</summary>
    public float Volume
    {
        get => _volume;
        set => _volume = Math.Clamp(value, 0f, 2f);
    }

    /// <summary>Silences this device everywhere the audience hears it. Monitor is unaffected.</summary>
    public bool Muted
    {
        get => _muted;
        set => _muted = value;
    }

    /// <summary>Send this device to the Monitor bus (operator only). Default false.</summary>
    public bool Monitor
    {
        get => _monitor;
        set => _monitor = value;
    }

    /// <summary>Peak of the last block, post-gain (0..1+), for the mixer meter.</summary>
    public float Peak => _peak;

    /// <summary>Open the capture. Never throws; a device that fails is logged once and reads silence.</summary>
    public void Start()
    {
        if (_capture == null) return;
        if (System.Threading.Interlocked.Exchange(ref _started, 1) != 0) return;

        try
        {
            if (!_capture.Start())
            {
                if (VolatileFlag.First(ref _failedLogged))
                    Log.Warn($"mic: device '{DeviceId}' is not available, skipped");
            }
        }
        catch (Exception ex)
        {
            if (VolatileFlag.First(ref _failedLogged))
                Log.Warn($"mic: device '{DeviceId}' failed to open ({ex.Message}), skipped");
        }
    }

    internal void SetPeak(float peak) => _peak = peak;

    internal int Read(float[] buffer, int offset, int count)
    {
        if (_source == null)
        {
            Array.Clear(buffer, offset, count);
            return count;
        }

        Samples.ReadFull(_source, buffer, offset, count);
        return count;
    }

    internal void Maintain(int blockFrames) => _source?.Maintain(blockFrames);

    /// <summary>
    /// Chain latency this device declares, in frames: the strip's limiter lookahead
    /// plus the canceller's measured output delay when it is actually running.
    /// </summary>
    internal int ChainLatencyFrames =>
        _strip.LatencyFrames + (_aec?.Enabled == true ? AecStage.LatencyFrames : 0);

    /// <summary>The engine's program reference, once the mixer has one.</summary>
    internal AecReference? AecReference
    {
        get => _aecReference;
        set
        {
            _aecReference = value;
            if (value != null) _aec ??= new AecStage(DeviceId, value, DeviceLatencyFrames);
            _aec?.SetEnabled(_aecEnabled);
        }
    }

    /// <summary>
    /// Per-device opt-in echo cancellation. Default false: an upgrade never
    /// changes a microphone path the operator did not ask to change.
    /// </summary>
    internal bool AecEnabled
    {
        get => _aecEnabled;
        set
        {
            if (_aecEnabled == value) return;
            int before = ChainLatencyFrames;
            _aecEnabled = value;
            _aec?.SetEnabled(value);
            if (ChainLatencyFrames != before) LatencyChanged?.Invoke();
        }
    }

    /// <summary>
    /// Latency the capture device itself adds, in frames, before this strip ever sees a sample.
    /// Default 0: a WASAPI source does not report one and stays 0. The ASIO lane sets it from
    /// the driver's reported input latency, so a fast ASIO interface can be padded against a
    /// slower WASAPI mic instead of being aligned on chain latency alone.
    /// </summary>
    public int DeviceLatencyFrames
    {
        get => _deviceLatencyFrames;
        set
        {
            if (_deviceLatencyFrames == value) return;
            _deviceLatencyFrames = value;
            // The AEC far read is derived from this; a reopened ASIO device reports a new one.
            _aec?.UpdateDeviceLatency(value);
            LatencyChanged?.Invoke();
        }
    }

    /// <summary>Everything this device's signal carries before the mix: chain plus device.</summary>
    internal int TotalLatencyFrames => ChainLatencyFrames + DeviceLatencyFrames;

    /// <summary>
    /// True when this device's alignment pad hit the ceiling and was clamped: the mix is
    /// knowingly misaligned by whatever it could not absorb. Read by the diagnostics window.
    /// </summary>
    public bool LatencyClamped => _pad.Clamped;

    /// <summary>Frames this strip is currently padded by. Read for diagnostics and tests; the
    /// value only moves on the render thread, from a posted recalculation.</summary>
    internal int PadTargetFrames => _pad.TargetFrames;

    /// <summary>
    /// Master gate. When false the strip and its pad are skipped entirely, so the device
    /// block reaches the sums byte-identical to a build without a mixer.
    /// </summary>
    internal bool MixerEnabled
    {
        get => _mixerEnabled;
        set => _mixerEnabled = value;
    }

    /// <summary>Apply this device's stored parameters. <see cref="StripParameters.Neutral"/> is a passthrough.</summary>
    internal void ApplyStripParameters(StripParameters parameters) => _strip.Apply(parameters);

    /// <summary>
    /// The parameters this strip is currently running, as last applied on the render thread.
    /// The guarded write path compares against this, never against a queued or cached copy.
    /// </summary>
    internal StripParameters Parameters => _strip.Parameters;

    /// <summary>
    /// This device's channel-0 stage, the one the latency ledger also reads. The Mic Coach
    /// binds it so <see cref="StripAnalysis"/> can report the gate and compressor actually
    /// doing work, instead of the "unknown" it reports with no strip attached.
    /// </summary>
    internal MixerStrip StageChannel => _strip[0];

    private AnalysisTap? _analysis;

    /// <summary>
    /// The Mic Coach tap for this strip, or null when analysis is off. Assigned by the mixer on
    /// the configuration thread before the strip is published; read on the render thread.
    /// </summary>
    internal AnalysisTap? Analysis
    {
        get => System.Threading.Volatile.Read(ref _analysis);
        set => System.Threading.Volatile.Write(ref _analysis, value);
    }

    /// <summary>
    /// Sets this device's alignment pad. The mix pads every device to the slowest total (chain
    /// + device) latency in the collection, so two devices cannot comb-filter. The change ramps
    /// in over the ring's fade rather than stepping. A pad past the ring's ceiling is clamped
    /// and logged once: a misaligned mix is never silent. Render thread only; every other
    /// caller posts a recalculation.
    /// </summary>
    internal void SetPadding(int frames)
    {
        _pad.SetPadding(frames);

        if (_pad.Clamped && VolatileFlag.First(ref _padClampLogged))
        {
            Log.Warn(
                $"mic: '{DeviceId}' needs {frames} frames of alignment, more than the " +
                $"{PadRing.MaxFrames}-frame ceiling; clamped, the mix stays misaligned");
        }
    }

    /// <summary>
    /// Processes one contiguous device block in place: alignment pad first, then the channel
    /// strip. Called between the device read and the app gain, once per block, so the
    /// recording and monitor sends both carry the processed block.
    /// <para>
    /// The strip sits <b>before</b> the sends on purpose: a console channel strip is not
    /// per-destination, so hearing an un-EQ'd version in the operator's own cue would be a
    /// bug. The consequence is that the gate (and every other stage) now shapes the
    /// operator's monitor cue too, not just the audience feed.
    /// </para>
    /// </summary>
    internal void Process(float[] buffer, int offset, int channels, int frames)
    {
        if (channels != AudioEngine.Channels) return;

        // Echo cancellation is not a creative effect: it runs on the captured block
        // even when the mixer's strip chain is bypassed. Disabled is a no-op branch.
        // A canceller that faults clears its own Enabled flag on this thread; tell the
        // mixer so the ledger stops charging its 430 frames and the peers get repadded.
        bool aecWasRunning = _aec?.Enabled == true;
        _aec?.Process(buffer, offset, channels, frames);
        if (aecWasRunning && _aec?.Enabled != true)
        {
            // A fault cleared only the stage's flag. Clear the strip's opt-in too, or the next
            // settings pass re-applies the same true value, hits the equality guard in the
            // setter and never calls SetEnabled(true) to recover.
            _aecEnabled = false;
            LatencyChanged?.Invoke();
        }

        if (!_mixerEnabled) return;
        if (_pad.Active) _pad.Process(buffer, offset, channels, frames);
        _strip.Process(buffer, offset, frames);
    }

    public void Dispose()
    {
        // A strip can be retired onto the render queue and then disposed again by
        // MicMixer.Dispose when the engine stopped before the queue drained.
        if (System.Threading.Interlocked.Exchange(ref _disposed, 1) != 0) return;

        _aec?.Dispose();
        _aec = null;

        try { (_capture as IDisposable)?.Dispose(); } catch { }

        // An ASIO source is not a MicCapture; releasing it gives the shared driver back.
        if (!ReferenceEquals(_source, _capture))
        {
            try { (_source as IDisposable)?.Dispose(); } catch { }
        }
    }
}

/// <summary>
/// One named-field write for <see cref="MicMixer.ApplyGuarded"/>. <c>Expected</c> null is an
/// unconditional set; a value is a compare-and-set against the strip's live record at apply
/// time.
/// </summary>
public readonly record struct FieldWrite(string Param, double? Expected, double Value);

/// <summary>
/// The recording-device collection: one capture and one ring per enabled device,
/// summed into three destinations on the render thread.
///
/// <para>Devices may run at different native rates (a USB interface at 44.1 kHz
/// next to a 48 kHz codec); each <see cref="MicCapture"/> converts to the engine
/// format on its own thread, so the mixer only ever sums 48 kHz stereo.</para>
///
/// <para><b>Sums.</b> <c>recording = Σ(unmuted)</c>, <c>monitor = Σ(Monitor)</c>
/// (muted devices included: mute silences the audience, not the operator's cue),
/// and the Bridge's mic part is the same as recording. Main never receives any of
/// these.</para>
/// </summary>
public sealed class MicMixer : IDisposable
{
    private readonly object _gate = new();
    private MicStrip[] _strips = Array.Empty<MicStrip>();
    private float[] _scratch = new float[AudioEngine.BlockFrames * AudioEngine.Channels];

    /// <summary>
    /// One ledger for the whole mix: every device pads to the slowest chain. Owned by the
    /// render thread; its capacity covers the strip ceiling so registration never grows it.
    /// </summary>
    private readonly LatencyLedger _latency = new(32);

    /// <summary>Strips swapped out of <see cref="_strips"/> but still awaiting their posted
    /// disposal, so <see cref="Dispose"/> can reclaim them if the engine never renders again.</summary>
    private readonly List<MicStrip> _retired = new();

    /// <summary>Per-strip measurement state; the render thread feeds it through each strip's tap.</summary>
    private readonly MicCoachService _coach =
        new(AudioEngine.Rate, AudioEngine.Channels, AudioEngine.BlockFrames);

    /// <summary>
    /// Measurement state for every strip, for diagnostics today and the Mic Coach proposal
    /// engine later. Its reader accessors lock the configuration gate; the audio thread never
    /// calls them.
    /// </summary>
    public MicCoachService Coach => _coach;

    /// <summary>Applied strip settings keyed by capture endpoint id; reloaded on route changes.
    /// Pre-sized so an insertion on the render thread (a guarded write) does not allocate.</summary>
    private readonly Dictionary<string, StripParameters> _stored = new(32, StringComparer.Ordinal);

    /// <summary>
    /// Published immutable snapshot of strip parameters (stored settings plus neutral defaults
    /// for attached devices). It is rebuilt lazily by the first reader that sees
    /// <see cref="_storedVersion"/> move: the writer only bumps the version, so a guarded write
    /// on the render thread copies nothing. Readers still get a whole, immutable map.
    /// </summary>
    private volatile IReadOnlyDictionary<string, StripParameters> _snapshot =
        new Dictionary<string, StripParameters>(StringComparer.Ordinal);

    private long _storedVersion;
    private long _snapshotVersion;

    private volatile bool _mixerEnabled;

    /// <summary>The strips, in settings order. Replaced wholesale on route changes.</summary>
    public IReadOnlyList<MicStrip> Strips => _strips;

    public int Count => _strips.Length;

    /// <summary>
    /// The engine's program reference. Set once at construction, before any strip
    /// exists; <see cref="SetStrips"/> hands it to each strip it builds.
    /// </summary>
    public AecReference? AecReference { get; set; }

    /// <summary>
    /// True when any device's pad hit the ceiling and was clamped, so the mix is misaligned by
    /// more than it can compensate. Read by the diagnostics window.
    /// </summary>
    public bool LatencyClamped
    {
        get
        {
            var strips = _strips;
            for (int i = 0; i < strips.Length; i++)
                if (strips[i].LatencyClamped) return true;

            return false;
        }
    }

    /// <summary>
    /// Replace the collection. Old strips are disposed once the render thread has moved past
    /// them; new strips are started before this returns (opening a device is the caller's
    /// background work already, this is just the start call).
    /// </summary>
    public void SetStrips(IEnumerable<MicStrip> strips)
    {
        var next = new List<MicStrip>(strips).ToArray();
        foreach (var strip in next)
        {
            strip.AecReference = AecReference;
            strip.MixerEnabled = _mixerEnabled;
            strip.LatencyChanged = RequestLatencyRecalc;
            strip.ApplyStripParameters(ParametersFor(strip.DeviceId));
            strip.Analysis = _coach.Bind(strip.DeviceId, strip.StageChannel);
            strip.Start();
        }

        MicStrip[] old;
        lock (_gate)
        {
            old = _strips;
            _strips = next;
            _scratch = new float[AudioEngine.BlockFrames * AudioEngine.Channels];
            MarkSnapshotStaleUnderLock();
        }

        PostRecalculateLatency(next);

        foreach (var strip in old)
        {
            // A retained device's state is still used by its replacement strip; only a device
            // that disappeared from the collection loses its measurement history.
            bool retained = false;
            foreach (var kept in next)
            {
                if (string.Equals(kept.DeviceId, strip.DeviceId, StringComparison.Ordinal))
                {
                    retained = true;
                    break;
                }
            }

            if (!retained) _coach.Unbind(strip.DeviceId);
        }

        Retire(old);
    }

    /// <summary>Replace the collection from device ids (all freshly opened).</summary>
    public void SetDevices(IEnumerable<string> deviceIds)
    {
        var strips = new List<MicStrip>();
        foreach (var id in deviceIds) strips.Add(new MicStrip(id));
        SetStrips(strips);
    }

    /// <summary>Add one device to the end of the collection (returns the strip).</summary>
    public MicStrip Add(string deviceId)
    {
        var strip = new MicStrip(deviceId);
        strip.AecReference = AecReference;
        strip.MixerEnabled = _mixerEnabled;
        strip.LatencyChanged = RequestLatencyRecalc;
        strip.ApplyStripParameters(ParametersFor(strip.DeviceId));
        strip.Analysis = _coach.Bind(strip.DeviceId, strip.StageChannel);
        strip.Start();

        MicStrip[] next;
        lock (_gate)
        {
            next = new MicStrip[_strips.Length + 1];
            Array.Copy(_strips, next, _strips.Length);
            next[^1] = strip;
            _strips = next;
            MarkSnapshotStaleUnderLock();
        }

        PostRecalculateLatency(next);
        return strip;
    }

    /// <summary>Master gate for every strip; false leaves the render path untouched.</summary>
    public bool MixerEnabled
    {
        get => _mixerEnabled;
        set
        {
            _mixerEnabled = value;
            foreach (var strip in _strips) strip.MixerEnabled = value;
        }
    }

    /// <summary>
    /// Loads the stored per-device strips and the master gate, then re-aligns once. Never
    /// throws: a missing or broken file leaves every device neutral. Does not save.
    /// </summary>
    public MixerSettingsLoad LoadStoredSettings(string directory, bool mixerEnabled)
    {
        MixerSettingsLoad loaded;
        try
        {
            loaded = new MixerSettingsStore(directory).Load();
        }
        catch (Exception ex)
        {
            loaded = new MixerSettingsLoad(
                new Dictionary<string, StripParameters>(StringComparer.Ordinal), ex.Message);
        }

        _mixerEnabled = mixerEnabled;
        lock (_gate)
        {
            _stored.Clear();
            foreach (var pair in loaded.Devices) _stored[pair.Key] = pair.Value;
            MarkSnapshotStaleUnderLock();
        }

        var strips = _strips;
        foreach (var strip in strips)
        {
            strip.MixerEnabled = mixerEnabled;
            strip.ApplyStripParameters(ParametersFor(strip.DeviceId));
        }

        PostRecalculateLatency(strips);
        return loaded;
    }

    /// <summary>
    /// Render-thread queue. The HTTP API, hotkeys and presets post here and return at once;
    /// <see cref="Render"/> drains it at the top of the block, so nothing outside the render
    /// thread ever writes a filter, envelope or gain stage.
    /// </summary>
    public RenderCommands Commands { get; } = new();

    /// <summary>
    /// Applies a batch of strips on the render thread and re-aligns once, after the whole
    /// batch. Call only from a <see cref="Commands"/> action: one call per block is what keeps
    /// a preset atomic instead of staggering device by device across blocks. A preset that
    /// switches a limiter on re-pads every peer in the block it arrives in.
    /// </summary>
    public void ApplyAll(IReadOnlyList<KeyValuePair<string, StripParameters>> updates)
    {
        if (updates == null || updates.Count == 0) return;

        var byId = new Dictionary<string, StripParameters>(updates.Count, StringComparer.Ordinal);
        for (int i = 0; i < updates.Count; i++)
        {
            byId[updates[i].Key ?? ""] = updates[i].Value.Clamp();
        }

        MicStrip[] strips = _strips;
        for (int i = 0; i < strips.Length; i++)
        {
            if (byId.TryGetValue(strips[i].DeviceId ?? "", out StripParameters parameters))
            {
                strips[i].ApplyStripParameters(parameters);
            }
        }

        lock (_gate)
        {
            foreach (var pair in byId) _stored[pair.Key] = pair.Value;
            MarkSnapshotStaleUnderLock();
        }

        // After the batch, before the strips process in this same block: a preset that
        // switches a limiter on re-pads every peer in the block it arrives in.
        RecalculateLatency(strips);
    }

    /// <summary>
    /// Queues one action that writes named fields on one strip. On the render thread, against
    /// the strip's live record, each field is written only when <c>Expected</c> is null or the
    /// live value still equals it; a mismatch skips that field without failing the rest.
    /// Different-field writes therefore cannot overwrite each other, and a compare-and-set
    /// cannot resurrect a field another writer moved after the caller read it.
    /// </summary>
    /// <param name="onSkipped">Optional, called on the render thread with the writes that did
    /// not apply (compare-and-set mismatch, unknown field, or no such strip).</param>
    /// <param name="onApplied">Optional, called on the render thread with the record actually
    /// applied, for persistence and reporting.</param>
    /// <param name="onComplete">Optional, called once on the render thread after the whole
    /// batch, with the record in force and the writes that did not apply. This is the callback
    /// a multi-field accept uses, because it observes both halves of the outcome.</param>
    public void ApplyGuarded(
        string deviceId,
        IReadOnlyList<FieldWrite> writes,
        Action<IReadOnlyList<FieldWrite>>? onSkipped = null,
        Action<StripParameters>? onApplied = null,
        Action<StripParameters, IReadOnlyList<FieldWrite>>? onComplete = null)
    {
        if (writes == null || writes.Count == 0)
        {
            // An empty batch applies nothing, but a caller awaiting completion must not hang.
            onComplete?.Invoke(StripParameters.Neutral, Array.Empty<FieldWrite>());
            return;
        }

        string id = deviceId ?? "";

        // Build both closures on the posting thread. The completion callback must run on the
        // render thread, but allocating its closure there would make every guarded write
        // allocate on the audio path (the ownership test measures exactly that block).
        bool completed = false;
        Action<StripParameters, IReadOnlyList<FieldWrite>> markComplete = (applied, skipped) =>
        {
            completed = true;
            onComplete?.Invoke(applied, skipped);
        };

        Commands.Post(() =>
        {
            try
            {
                ApplyGuardedCore(id, writes, onSkipped, onApplied, markComplete);
            }
            finally
            {
                // RenderCommands.Drain catches a throwing action, so without this the
                // completion never runs and a caller awaiting the write (the coach card's
                // Accept) waits forever. Always resolve the task, even when the apply threw.
                if (!completed) onComplete?.Invoke(StripParameters.Neutral, writes);
            }
        });
    }

    private void ApplyGuardedCore(
        string deviceId,
        IReadOnlyList<FieldWrite> writes,
        Action<IReadOnlyList<FieldWrite>>? onSkipped,
        Action<StripParameters>? onApplied,
        Action<StripParameters, IReadOnlyList<FieldWrite>>? onComplete)
    {
        MicStrip[] strips = _strips;
        MicStrip? strip = null;
        for (int i = 0; i < strips.Length; i++)
        {
            if (string.Equals(strips[i].DeviceId, deviceId, StringComparison.Ordinal))
            {
                strip = strips[i];
                break;
            }
        }

        if (strip == null)
        {
            onSkipped?.Invoke(writes);
            onComplete?.Invoke(StripParameters.Neutral, writes);
            return;
        }

        // The live record, read on the thread that applies it. Never a cached or queued copy:
        // that difference is the whole point of the guarded write.
        StripParameters current = strip.Parameters;
        StripParameters next = current;
        List<FieldWrite>? skipped = null;

        for (int i = 0; i < writes.Count; i++)
        {
            FieldWrite write = writes[i];
            ParamDef? def = StripCatalogue.Find(write.Param);
            if (def == null ||
                (write.Expected is double expected && def.Get(current) != expected))
            {
                (skipped ??= new List<FieldWrite>()).Add(write);
                continue;
            }

            next = def.Set(next, write.Value);
        }

        StripParameters applied = current;
        if (next != current)
        {
            // Clamp the whole record so a field written out of range still lands in range;
            // Clamp() does not touch the fields this batch did not name.
            StripParameters clamped = next.Clamp();
            // Only a field that changes chain latency may move the ledger. Gain, EQ and
            // threshold writes cannot, and running the recalculation for them both wastes the
            // block and touches render-owned state for no reason.
            int chainBefore = strip.ChainLatencyFrames;
            strip.ApplyStripParameters(clamped);
            applied = clamped;

            lock (_gate)
            {
                _stored[deviceId] = clamped;
                MarkSnapshotStaleUnderLock();
            }

            if (strip.ChainLatencyFrames != chainBefore) RecalculateLatency(strips);
            onApplied?.Invoke(clamped);
        }

        if (skipped != null) onSkipped?.Invoke(skipped);
        onComplete?.Invoke(applied, (IReadOnlyList<FieldWrite>?)skipped ?? Array.Empty<FieldWrite>());
    }

    /// <summary>
    /// Copy of the applied map for a caller on another thread (the HTTP read side, the coach
    /// and the debounced writer). Every attached device is present, neutral when it has no
    /// entry. Rebuilt lazily on this thread only when a write moved the version, so the
    /// render thread never copies the map.
    /// </summary>
    public IReadOnlyDictionary<string, StripParameters> SnapshotStrips()
    {
        if (Volatile.Read(ref _snapshotVersion) == Volatile.Read(ref _storedVersion)) return _snapshot;

        lock (_gate)
        {
            if (_snapshotVersion == _storedVersion) return _snapshot;

            var copy = new Dictionary<string, StripParameters>(_stored, StringComparer.Ordinal);
            foreach (var strip in _strips)
            {
                string id = strip.DeviceId ?? "";
                if (!copy.ContainsKey(id)) copy[id] = StripParameters.Neutral;
            }

            _snapshot = copy;
            Volatile.Write(ref _snapshotVersion, _storedVersion);
            return copy;
        }
    }

    /// <summary>Marks the published snapshot out of date. Allocation-free, so the render thread
    /// can call it after a guarded write; the next reader rebuilds.</summary>
    private void MarkSnapshotStaleUnderLock() => _storedVersion++;

    /// <summary>
    /// Applies one device's strip and persists the whole map: the entry point the settings
    /// API lane calls. The render path itself never writes the file.
    /// </summary>
    public void ApplyAndPersist(string directory, string deviceId, StripParameters parameters)
    {
        parameters = parameters.Clamp();
        lock (_gate)
        {
            _stored[deviceId ?? ""] = parameters;
            MarkSnapshotStaleUnderLock();
        }

        var strip = Array.Find(_strips, s => string.Equals(s.DeviceId, deviceId, StringComparison.Ordinal));
        strip?.ApplyStripParameters(parameters);
        PostRecalculateLatency(_strips);

        try
        {
            Dictionary<string, StripParameters> snapshotToSave;
            lock (_gate)
            {
                snapshotToSave = new Dictionary<string, StripParameters>(_stored, StringComparer.Ordinal);
            }
            new MixerSettingsStore(directory).Save(snapshotToSave);
        }
        catch (Exception ex)
        {
            Log.Warn($"mixer settings not saved: {ex.Message}");
        }
    }

    private StripParameters ParametersFor(string deviceId)
    {
        // _stored is replaced by the render thread under _gate; a bare read here can observe
        // half of one record and half of another.
        lock (_gate)
        {
            return _stored.TryGetValue(deviceId ?? "", out var parameters)
                ? parameters
                : StripParameters.Neutral;
        }
    }

    /// <summary>
    /// Registers every strip in the ledger and pads all of them to the slowest total latency
    /// (chain + device), in one pass. Render thread only: the ledger and every pad ring are
    /// owned by the render thread, and every settings-path caller enqueues
    /// <see cref="PostRecalculateLatency"/> instead of calling this. With no limiter engaged,
    /// no AEC running and no device latency reported, every pad is 0.
    /// </summary>
    private void RecalculateLatency(MicStrip[] strips)
    {
        // The ledger is mic-only, and the collection is the whole truth: a removed device must
        // stop padding the survivors. Without the prune its 430-1630 frame total outlives it
        // and every remaining mic stays late against the decks until restart.
        _latency.Clear();

        for (int i = 0; i < strips.Length; i++)
        {
            string id = string.IsNullOrWhiteSpace(strips[i].DeviceId)
                ? "device." + i.ToString(System.Globalization.CultureInfo.InvariantCulture)
                : strips[i].DeviceId;
            _latency.Set(id, strips[i].ChainLatencyFrames, strips[i].DeviceLatencyFrames, 0);
        }

        int max = _latency.MaxLatencyFrames;
        for (int i = 0; i < strips.Length; i++)
            strips[i].SetPadding(max - strips[i].TotalLatencyFrames);
    }

    /// <summary>
    /// Enqueues a recalculation for the render thread. Every settings-path caller uses this:
    /// the ledger and the pad rings belong to the render thread, and a settings-thread write to
    /// either races the audio thread (a concurrent dictionary write corrupts it; a pad write is
    /// silently overwritten by the block in flight).
    /// </summary>
    private void PostRecalculateLatency(MicStrip[] strips) =>
        Commands.Post(() => RecalculateLatency(strips));

    /// <summary>Handler for <see cref="MicStrip.LatencyChanged"/>: a strip's chain latency moved
    /// (AEC toggled or faulted, device latency changed), so re-align every peer.</summary>
    private void RequestLatencyRecalc() => PostRecalculateLatency(_strips);

    /// <summary>
    /// Disposes strips the render thread may still be holding. The pointer swap in
    /// <see cref="SetStrips"/> happens on the settings thread, but a block can already be
    /// iterating the old array, so freeing a strip's native canceller there is a
    /// use-after-free. The disposal is posted, which runs at the top of a later block, after
    /// that block has finished. If the engine never renders again <see cref="Dispose"/>
    /// reclaims them.
    /// </summary>
    private void Retire(MicStrip[] strips)
    {
        if (strips.Length == 0) return;

        lock (_gate) _retired.AddRange(strips);
        Commands.Post(() =>
        {
            foreach (var strip in strips)
            {
                lock (_gate) _retired.Remove(strip);
                strip.Dispose();
            }
        });
    }

    /// <summary>Peak of strip <paramref name="index"/>, or 0 when out of range.</summary>
    public float PeakAt(int index)
    {
        var strips = _strips;
        return index >= 0 && index < strips.Length ? strips[index].Peak : 0f;
    }

    /// <summary>
    /// Read every strip once and sum it into <paramref name="recording"/> and
    /// <paramref name="monitor"/>. Both destinations are cleared first. Called only
    /// from the render thread.
    /// </summary>
    public void Render(int frames, float[] recording, float[] monitor, int channels)
    {
        // Everything the API, a hotkey or a preset asked for lands here, at the top of the
        // block, before any strip processes: one block sees one consistent set of targets.
        Commands.Drain();

        int samples = frames * channels;
        Array.Clear(recording, 0, samples);
        Array.Clear(monitor, 0, samples);

        var strips = _strips;
        if (strips.Length == 0) return;

        if (_scratch.Length < samples) _scratch = new float[samples];

        foreach (var strip in strips)
        {
            strip.Read(_scratch, 0, samples);

            // The one point where this device's block exists contiguously and has not been
            // summed anywhere yet. Pad + channel strip run here, once per device, so both
            // sends below carry the processed block.
            strip.Process(_scratch, 0, channels, frames);

            float gain = strip.Volume;
            if (gain != 1f)
                for (int i = 0; i < samples; i++) _scratch[i] *= gain;

            // The Mic Coach tap sees the post-chain, post-gain block that the sends are about
            // to carry. One null check when nothing is bound; it never alters the block.
            strip.Analysis?.Capture(new ReadOnlySpan<float>(_scratch, 0, samples), channels);

            // The meter is post-gain and independent of mute: muting must not make
            // the operator think the device went dead.
            strip.SetPeak(Samples.Peak(_scratch, 0, samples));

            if (!strip.Muted)
            {
                for (int i = 0; i < samples; i++) recording[i] += _scratch[i];
            }

            if (strip.Monitor)
            {
                // Monitor wins over mute: this is the operator's own cue.
                for (int i = 0; i < samples; i++) monitor[i] += _scratch[i];
            }
        }
    }

    /// <summary>Drift correction for every device ring, once per maintain tick.</summary>
    public void Maintain(int blockFrames)
    {
        foreach (var strip in _strips) strip.Maintain(blockFrames);
    }

    /// <summary>
    /// Disposes the strips still parked on the retired list. Called at shutdown after the engine
    /// has stopped, when no render block can still hold them. Idempotent with <see cref="Dispose"/>.
    /// </summary>
    public void DrainRetired()
    {
        MicStrip[] retired;
        lock (_gate)
        {
            retired = _retired.ToArray();
            _retired.Clear();
        }

        foreach (var strip in retired)
        {
            try { strip.Dispose(); } catch { }
        }
    }

    public void Dispose()
    {
        MicStrip[] strips;
        lock (_gate)
        {
            strips = _strips;
            _strips = Array.Empty<MicStrip>();
        }

        DrainRetired();

        foreach (var strip in strips)
        {
            strip.Dispose();
            _coach.Unbind(strip.DeviceId);
        }

        // Retire actions still in the render queue refer to strips already reclaimed above. Drop
        // them so a live render loop cannot run one against a disposed strip (and so a stopped
        // engine does not leave them holding the device open).
        Commands.Clear();
        _coach.Dispose();
    }
}

internal static class VolatileFlag
{
    /// <summary>Set once; returns true only for the first caller (used for one-shot logs).</summary>
    public static bool First(ref int flag) => System.Threading.Interlocked.Exchange(ref flag, 1) == 0;
}
