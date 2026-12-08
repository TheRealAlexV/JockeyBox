using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JockeyBox.Audio.Coach;
using JockeyBox.Audio.Endpoints;
using JockeyBox.Audio.Virtual;
using JockeyBox.Settings;
using JockeyBox.Tools;

namespace JockeyBox.Audio.Graph;

/// <summary>
/// Which device each of the five buses is routed to. A null id means "None"
/// (the bus is silent and costs one block of copies).
///
/// <para>Two buses naming the same device are summed into <b>one</b> session for
/// that device - never two sessions carrying the same signal.</para>
/// </summary>
public sealed record AudioRoute(
    string? DeckADeviceId = null,
    string? DeckBDeviceId = null,
    string? RecordingDeviceId = null,
    string? SoundboardDeviceId = null,
    string? MonitorDeviceId = null)
{
    /// <summary>
    /// Buses that <b>also</b> publish to the virtual ASIO ring, so the native driver
    /// has audio to serve. Empty means nobody writes the ring. This is not a device:
    /// a bus can be both a physical output and the ring.
    /// </summary>
    public IReadOnlyList<BusKind> VirtualBuses { get; init; } = Array.Empty<BusKind>();

    /// <summary>
    /// The virtual device's ordered lines. This is the geometry: when it is non-empty
    /// the ring is <c>sum of line widths</c> channels wide and each line's source
    /// binding decides what lands where - the <see cref="VirtualBuses"/> flags are then
    /// irrelevant. Empty keeps the legacy stereo pair fed by the first flagged bus.
    /// </summary>
    public IReadOnlyList<VirtualLine> VirtualLines { get; init; } = Array.Empty<VirtualLine>();

    /// <summary>
    /// Section name of the ring, without the <c>Local\JockeyBox.Bus.</c> prefix.
    /// The driver reads the same name (its <c>JOCKEYBOX_ASIO_BUS</c> default is "main").
    /// </summary>
    public string VirtualBusName { get; init; } = "main";

    /// <summary>The device id for a bus, or null for None.</summary>
    public string? DeviceFor(BusKind kind) => kind switch
    {
        BusKind.DeckA => DeckADeviceId,
        BusKind.DeckB => DeckBDeviceId,
        BusKind.Recording => RecordingDeviceId,
        BusKind.Soundboard => SoundboardDeviceId,
        BusKind.Monitor => MonitorDeviceId,
        _ => null,
    };

    /// <summary>True when at least one bus has a device.</summary>
    public bool AnyOutput =>
        !string.IsNullOrWhiteSpace(DeckADeviceId) ||
        !string.IsNullOrWhiteSpace(DeckBDeviceId) ||
        !string.IsNullOrWhiteSpace(RecordingDeviceId) ||
        !string.IsNullOrWhiteSpace(SoundboardDeviceId) ||
        !string.IsNullOrWhiteSpace(MonitorDeviceId);
}

/// <summary>
/// The 2.1 playback engine: one clock, one graph, six named buses.
///
/// <para><b>Why one clock.</b> The 1.x design opened a <c>WasapiOut</c> per stem —
/// up to four independent clocks per deck pair — and drove crossfades from a 30 Hz
/// dispatcher timer. The 2.0 design reduced that to one render thread and a fixed
/// set of sinks that all received the same block. The 2.1 routing model needs six
/// <i>different</i> signals, so the fixed sinks became <see cref="AudioBus"/>
/// objects: each owns its staging buffer, its delay line and its device ring, and
/// all of them are fed from the same 480-frame block on the same render thread.
/// Nothing here opens a second clock or a parallel render loop.</para>
///
/// <para><b>Bus content</b> (this is the whole routing model in one place):
/// <list type="bullet">
/// <item><b>Main</b> — decks (karaoke stem while Karaoke mode is on) plus the
/// soundboard when it has no device of its own. Never any microphone.</item>
/// <item><b>KaraokeAid</b> — the original stems while Karaoke mode is on, silence
/// otherwise. Not delayed: it is the operator's cue.</item>
/// <item><b>Recording</b> — the sum of unmuted recording devices.</item>
/// <item><b>Soundboard</b> — the soundboard alone, when it has a device.</item>
/// <item><b>Monitor</b> — recording devices whose <c>Monitor</c> flag is on,
/// including muted ones. Never delayed, never on Main.</item>
/// <item><b>Bridge</b> — Main's deck content + soundboard + unmuted microphones,
/// i.e. everything except monitor audio, on an ordinary <i>render</i> endpoint.</item>
/// </list></para>
///
/// <para><b>The Bridge caveat.</b> Windows has no user-mode API to expose a
/// <i>capture</i> endpoint, so the Bridge is a normal render device: the operator
/// points it at a virtual cable (VB-Audio Cable / Matrix) and other applications
/// select the cable's capture side as their microphone. JockeyBox does not create
/// a virtual device.</para>
///
/// <para><b>Signal order.</b> Decks → sum → soft limiter → master fader. The
/// microphones are summed after the master fader (the music fader must not duck a
/// voice) and never enter Main. Delay: Main, Recording, Soundboard and Bridge use
/// <c>OutputDelayMs</c>; KaraokeAid and Monitor are cue buses and are pre-delay.
/// The UI clock reports the delayed (audible) position.</para>
/// </summary>
public sealed class AudioEngine : IDisposable
{
    /// <summary>Engine sample rate. Fixed so every deck shares one frame index; sinks convert.</summary>
    public const int Rate = 48_000;

    /// <summary>Engine channel count (stereo).</summary>
    public const int Channels = 2;

    /// <summary>Frames per render block (10 ms at 48 kHz).</summary>
    public const int BlockFrames = 480;

    private static readonly BusKind[] BusOrder =
    {
        BusKind.DeckA, BusKind.DeckB, BusKind.Recording,
        BusKind.Soundboard, BusKind.Monitor,
    };

    private readonly object _sinkLock = new();
    private readonly AudioBus[] _buses;

    private readonly float[] _deckABuffer = new float[BlockFrames * Channels];
    private readonly float[] _deckBBuffer = new float[BlockFrames * Channels];

    // Per-deck output delay. One delay line per deck, applied to the deck's Main
    // block right after the read (see RenderDeck) and therefore before the two
    // decks are summed at step 4. It cannot be a bus delay: the decks share one
    // program sum and AudioBus.Input is the pre-delay signal by contract.
    private readonly DelayBuffer _deckADelay = new(Rate, Channels);
    private readonly DelayBuffer _deckBDelay = new(Rate, Channels);
    private readonly float[] _karaokeABuffer = new float[BlockFrames * Channels];
    private readonly float[] _karaokeBBuffer = new float[BlockFrames * Channels];
    private readonly float[] _deckMix = new float[BlockFrames * Channels];

    // The echo-cancellation reference is this block's program sum, staged here so
    // the publication is one contiguous copy into the ring: no allocation on the
    // render thread, no lifetime question about the bus buffers.
    private readonly float[] _aecProgram = new float[BlockFrames * Channels];
    private readonly float[] _soundboardBlock = new float[BlockFrames * Channels];
    private readonly float[] _soundboardScaled = new float[BlockFrames * Channels];
    private readonly float[] _micRecording = new float[BlockFrames * Channels];
    private readonly float[] _micMonitor = new float[BlockFrames * Channels];
    private readonly float[] _programTap = new float[BlockFrames * Channels];

    // The operator's three-band mix EQ. Applied to both deck blocks before the
    // crossfade fan-out (see RenderBlock), so every bus fed from those blocks hears
    // the same equalisation.
    private readonly MixEq _eq = new();

    private Thread? _thread;
    private volatile bool _running;
    private long _frameIndex;

    /// <summary>
    /// One entry per distinct physical device, in routing order. Each holds the
    /// single <c>WasapiOut</c> session opened for that device and every bus summed
    /// into it.
    /// </summary>
    private readonly List<DeviceOutput> _outputs = new();

    /// <summary>
    /// Per-endpoint output delays (ms), keyed by resolved device id. Kept on the
    /// engine, not on DeviceOutput alone, so a route rebuild (device unplugged,
    /// route change) recreates the session at the delay the operator set instead
    /// of silently snapping back to 0.
    /// </summary>
    private readonly Dictionary<string, int> _deviceDelays =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly object _deviceDelayLock = new();

    /// <summary>
    /// The first open sink. Only used as the "is there any output at all?" sentinel
    /// for Start()/failure detection - it is no longer a program sink. A device is
    /// not required: a bus routed only to the virtual ASIO ring keeps the engine up.
    /// </summary>
    private IAudioSink? _firstSink;

    /// <summary>The virtual ASIO ring producer, or null when nothing feeds it.</summary>
    private VirtualBusSink? _virtualSink;

    /// <summary>
    /// The bus the legacy (empty line list) plan takes its stereo pair from. Only
    /// meaningful while <see cref="_virtualSink"/> is set and the plan is legacy.
    /// </summary>
    private BusKind _virtualBus = BusKind.Monitor;

    /// <summary>Non-zero when a flagged bus exists but its ring could not be opened.</summary>
    private int _virtualRingFailed;

    /// <summary>
    /// One published plan for the render thread: the sink, the precomputed tap table
    /// and the interleaved buffer it mixes into. Immutable apart from the buffer, which
    /// only the render thread writes; allocated once per geometry, never per block.
    /// A tap-only change republishes a new plan that shares the same sink and buffer,
    /// so the render thread's one volatile read is enough.
    /// </summary>
    public sealed record VirtualPublish(VirtualBusSink Sink, VirtualTapTable Taps, float[] Mix)
    {
        public int Channels => Taps.Channels;
    }

    private VirtualPublish? _virtualPublish;

    /// <summary>Render-thread state: which table was mixed last, for the one-block ramp.</summary>
    private readonly VirtualTapMixer _virtualMixer = new();

    /// <summary>
    /// True when a bus is flagged for the virtual ring but the section did not open
    /// (bad name, missing section, single-writer claim taken). The operator needs
    /// this to be distinguishable from "every bus is set to None".
    /// </summary>
    public bool VirtualRingFailed => Volatile.Read(ref _virtualRingFailed) != 0;

    /// <summary>The plan the render thread is publishing to, or null.</summary>
    public VirtualPublish? Ring => Volatile.Read(ref _virtualPublish);

    /// <summary>
    /// When the render thread started, in <see cref="Stopwatch"/> ticks. A route with
    /// no device has no device clock, so the block cadence is measured against this.
    /// </summary>
    private long _clockStart;
    private AudioRoute _route = new();

    private readonly ScheduledActions _scheduled = new();

    private volatile float _masterVolume = 1f;
    private float _soundboardVolume = 1f;
    private float _duck = 1f;
    private volatile float _deckAVolume = 1f;
    private volatile float _deckBVolume = 1f;
    private double _lastMaintainSeconds;

    private volatile bool _soundboardFollowsMain = true;

    // Monitor (operator cue) deck sends. Both decks default to -3 dB, i.e. audible
    // but not the same level as what the audience hears; MON is off by default so
    // an install with no headphones does not send deck audio to the cue device.
    private volatile bool _monitorEnabled;
    private float _monitorAGain = 0.7f;
    private float _monitorBGain = 0.7f;

    // ---- audio trace -------------------------------------------------------
    // "Nothing in the process ever proves a non-zero sample reached a device"
    // was the 2.1 blind spot. These counters are cheap (one pass per block),
    // always on, and reported once a second, so a silent player says where it
    // went silent instead of leaving the operator with a moving clock.
    /// <summary>
    /// Opt-in switch for the per-second trace below. Off in a normal launch: the
    /// line is emitted once a second for the life of the process (~86 000 a day
    /// into a 2 MB log), which buries the lines it was meant to help read. Set
    /// <c>JOCKEYBOX_AUDIO_TRACE</c>, or run a headless probe (<c>--audiotrace</c>,
    /// <c>--selftest</c>, the capture modes), to turn it on.
    /// </summary>
    public const string TraceVariable = "JOCKEYBOX_AUDIO_TRACE";

    /// <summary>Emit <see cref="TraceIfDue"/>'s line. See <see cref="TraceVariable"/>.</summary>
    public static bool TraceEnabled { get; set; } =
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(TraceVariable));

    private long _traceLastFrame;
    private float _traceDeckPre;
    private float _traceDeckPost;
    private float _traceDeckA;
    private float _traceDeckB;
    private readonly float[] _traceBusPeak = new float[5];

    public AudioEngine()
    {
        DeckA = new DeckSource(Rate, Channels);
        DeckB = new DeckSource(Rate, Channels);
        Soundboard = new SoundboardBus(Rate, Channels);
        Fader = new FaderEnvelope();
        Mics = new MicMixer();
        Aec = new AecReference(Rate, Channels, BlockFrames);
        Mics.AecReference = Aec;

        // Each deck is read once per block, dry of the program fader: deck volume and
        // duck are applied per frame at fan-out (RenderBlock step 4), next to the
        // crossfade. That is what lets the cue tap read the same block and hear a deck
        // the fader has turned down - no deck is rendered twice and nothing divides
        // the volume back out. PreFader keeps its meaning for the deck's own fader
        // envelope; the engine supplies no gain source, so the deck block stays at the
        // level its readers produced.
        DeckA.PreFader = true;
        DeckB.PreFader = true;

        _buses = new AudioBus[BusOrder.Length];
        foreach (var kind in BusOrder) _buses[(int)kind] = new AudioBus(kind, Rate, Channels, BlockFrames);
    }

    public DeckSource DeckA { get; }

    public DeckSource DeckB { get; }

    /// <summary>Soundboard voices. Rendered into the Soundboard bus and/or Main/Bridge.</summary>
    public SoundboardBus Soundboard { get; }

    /// <summary>The crossfader: 0 = deck A, 1 = deck B. Ramped in engine frames.</summary>
    public FaderEnvelope Fader { get; }

    /// <summary>The recording-device collection: one strip per enabled device.</summary>
    public MicMixer Mics { get; }

    /// <summary>
    /// What the program output is sending to the speakers, kept for echo
    /// cancellation. Published once per block after the microphones are read (see
    /// <c>RenderBlock</c> step 10b); each mic reads it back with its own delay.
    /// </summary>
    public AecReference Aec { get; }

    /// <summary>One deck plus which side of the crossfader it is on.</summary>
    public readonly record struct DeckSlot(DeckSource Deck, bool IsA);

    /// <summary>Deck A as a slot (for the transition scheduler).</summary>
    public DeckSlot SlotA => new(DeckA, true);

    /// <summary>Deck B as a slot.</summary>
    public DeckSlot SlotB => new(DeckB, false);

    /// <summary>Frame-scheduled actions owned by the render thread.</summary>
    public ScheduledActions ScheduledActions => _scheduled;

    /// <summary>Current engine frame; monotonic while the engine runs.</summary>
    public long FrameIndex => Interlocked.Read(ref _frameIndex);

    /// <summary>True while the render thread is alive.</summary>
    public bool IsRunning => _running;

    /// <summary>The route currently applied.</summary>
    public AudioRoute Route => _route;

    /// <summary>A bus by kind (its content is only meaningful on the render thread).</summary>
    public AudioBus Bus(BusKind kind) => _buses[(int)kind];

    /// <summary>
    /// When true (the default) the soundboard is mixed into Main if it has no
    /// device of its own; when it does have a device it goes there instead.
    /// </summary>
    public bool SoundboardFollowsMain
    {
        get => _soundboardFollowsMain;
        set => _soundboardFollowsMain = value;
    }

    /// <summary>Raised when an output disappears mid-session (unplugged device).</summary>
    public event Action<string>? OutputFault;

    // ------------------------------------------------------------------ levels

    /// <summary>Master fader (0..1.2). Applies to decks, soundboard and karaoke aid - never to voices.</summary>
    public float MasterVolume
    {
        get => _masterVolume;
        set => _masterVolume = Math.Clamp(value, 0f, 1.2f);
    }

    /// <summary>Soundboard bus gain (0..1.2).</summary>
    public float SoundboardVolume
    {
        get => _soundboardVolume;
        set => _soundboardVolume = Math.Clamp(value, 0f, 1.2f);
    }

    /// <summary>End-of-track ducking factor applied to both decks (soundboard / monitor dim).</summary>
    public float Duck
    {
        get => _duck;
        set => _duck = Math.Clamp(value, 0f, 1f);
    }

    public float DeckAVolume
    {
        get => _deckAVolume;
        set => _deckAVolume = Math.Clamp(value, 0f, 1.2f);
    }

    public float DeckBVolume
    {
        get => _deckBVolume;
        set => _deckBVolume = Math.Clamp(value, 0f, 1.2f);
    }

    /// <summary>
    /// MON: when true the Monitor bus carries deck A × <see cref="MonitorAGain"/>
    /// plus deck B × <see cref="MonitorBGain"/> (and monitored recording devices);
    /// when false the cue device gets the monitored microphones only. A view model
    /// binds this and the two gains.
    /// </summary>
    public bool MonitorEnabled
    {
        get => _monitorEnabled;
        set => _monitorEnabled = value;
    }

    /// <summary>Deck A's send into the Monitor bus (0..1.2). Audible by default.</summary>
    public float MonitorAGain
    {
        get => _monitorAGain;
        set => _monitorAGain = Math.Clamp(value, 0f, 1.2f);
    }

    /// <summary>Deck B's send into the Monitor bus (0..1.2). Audible by default.</summary>
    public float MonitorBGain
    {
        get => _monitorBGain;
        set => _monitorBGain = Math.Clamp(value, 0f, 1.2f);
    }

    /// <summary>
    /// Per-deck cue gate (settings <c>DeckACueEnabled</c>): when false deck A never
    /// reaches the Monitor bus, even with MON on and its send above zero. Defaults
    /// to true so an install that has never written the flag keeps cueing both decks.
    /// </summary>
    public bool DeckACueEnabled { get; set; } = true;

    /// <summary>Per-deck cue gate for deck B. See <see cref="DeckACueEnabled"/>.</summary>
    public bool DeckBCueEnabled { get; set; } = true;

    /// <summary>
    /// Global output delay in ms. Applies to Deck A, Deck B, Recording and
    /// Soundboard; Monitor is the operator's cue and stays pre-delay.
    /// </summary>
    public int OutputDelayMs
    {
        get => _buses[(int)BusKind.DeckA].DelayMs;
        set
        {
            foreach (var bus in _buses)
                if (bus.Delayed) bus.SetDelayMs(value);
        }
    }

    /// <summary>
    /// One deck's own output delay in ms (0…2000). Unlike <see cref="OutputDelayMs"/>
    /// this shifts a single deck: it is applied to the deck block before the decks
    /// are summed, so deck A's offset never moves deck B.
    /// </summary>
    public int DeckOutputDelayMs(bool isDeckA) => DeckDelayLine(isDeckA).DelayMs;

    /// <summary>
    /// Set one deck's output delay. The change is crossfaded over
    /// <see cref="DelayBuffer.CrossfadeMs"/> like the global one, so moving it
    /// mid-song cannot click.
    /// </summary>
    public void SetDeckOutputDelayMs(bool isDeckA, int milliseconds)
    {
        var line = DeckDelayLine(isDeckA);
        var deck = isDeckA ? DeckA : DeckB;
        // A playing deck has history to fade between; anything else has none, so the
        // value is snapped in rather than faded in from the head of the track.
        if (deck.State == DeckSource.DeckState.Playing) line.SetDelayMs(milliseconds);
        else line.SnapDelayMs(milliseconds);
    }

    private DelayBuffer DeckDelayLine(bool isDeckA) => isDeckA ? _deckADelay : _deckBDelay;

    /// <summary>
    /// One endpoint's output delay in ms (0…2000), 0 for a device with none.
    /// </summary>
    public int DeviceDelayMs(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return 0;
        lock (_deviceDelayLock)
            return _deviceDelays.TryGetValue(deviceId, out var ms) ? ms : 0;
    }

    /// <summary>
    /// Set one endpoint's output delay. The value is kept even while no session is
    /// open (a route rebuild reopens every device) and pushed into the live
    /// <see cref="DeviceOutput"/> with the same id, where a 50 ms equal-power
    /// crossfade makes a change inaudible on a playing device. No other device and
    /// no bus is touched.
    /// </summary>
    public void SetDeviceDelay(string? deviceId, int milliseconds)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return;
        int clamped = Math.Clamp(milliseconds, 0, DelayBuffer.MaxDelayMs);

        lock (_deviceDelayLock) _deviceDelays[deviceId] = clamped;

        lock (_sinkLock)
            foreach (var output in _outputs)
                if (string.Equals(output.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
                    output.SetDelayMs(clamped);
    }

    /// <summary>
    /// Replace the whole per-device delay map (settings save). Devices omitted from
    /// the map are returned to 0; every other device's value is applied unchanged,
    /// so one edited field cannot move another device.
    /// </summary>
    public void SetDeviceDelays(IReadOnlyDictionary<string, int>? delays)
    {
        var wanted = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (delays != null)
            foreach (var (id, ms) in delays)
                if (!string.IsNullOrWhiteSpace(id))
                    wanted[id] = Math.Clamp(ms, 0, DelayBuffer.MaxDelayMs);

        lock (_deviceDelayLock)
        {
            _deviceDelays.Clear();
            foreach (var (id, ms) in wanted) _deviceDelays[id] = ms;
        }

        lock (_sinkLock)
            foreach (var output in _outputs)
                output.SetDelayMs(
                    wanted.TryGetValue(output.DeviceId, out var ms) ? ms : 0);
    }

    /// <summary>
    /// Test seam: install a route without opening devices, so the offline render
    /// can assert clocks that depend on where a deck is routed.
    /// </summary>
    internal void SetRouteForTest(AudioRoute route) => _route = route;

    /// <summary>
    /// The mix equaliser: low shelf 70 Hz, mid bell 1 kHz (Q 0.6), high shelf
    /// 13 kHz, each -50…+50 dB. Its output is applied to both deck blocks before the
    /// crossfade fan-out, so it equalises every bus fed from the decks.
    /// </summary>
    public MixEq Eq => _eq;

    /// <summary>Peak of every recording device's last block, index-stable for the mixer meters.</summary>
    public IReadOnlyList<float> MicPeaks
    {
        get
        {
            var strips = Mics.Strips;
            var peaks = new float[strips.Count];
            for (int i = 0; i < strips.Count; i++) peaks[i] = strips[i].Peak;
            return peaks;
        }
    }

    /// <summary>
    /// Peak of one recording device (0 when the index is out of range). Named
    /// separately from the legacy aggregate <see cref="MicPeak"/> property because
    /// C# does not allow a property and a method to share a name.
    /// </summary>
    public float MicPeakAt(int index) => Mics.PeakAt(index);

    /// <summary>Legacy aggregate meter: the loudest recording device.</summary>
    public float MicPeak
    {
        get
        {
            float peak = 0f;
            foreach (var strip in Mics.Strips) if (strip.Peak > peak) peak = strip.Peak;
            return peak;
        }
    }

    /// <summary>The strip for <paramref name="deviceId"/>, or null when it is not open.</summary>
    private MicStrip? MicStripFor(string? deviceId) =>
        string.IsNullOrWhiteSpace(deviceId)
            ? null
            : Mics.Strips.FirstOrDefault(s =>
                string.Equals(s.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));

    /// <summary>App gain of one device (1.0 when it is not open).</summary>
    public float MicVolumeFor(string? deviceId) => MicStripFor(deviceId)?.Volume ?? 1f;

    /// <summary>Mute of one device (false when it is not open).</summary>
    public bool MicMutedFor(string? deviceId) => MicStripFor(deviceId)?.Muted ?? false;

    /// <summary>Monitor send of one device (false when it is not open).</summary>
    public bool MicMonitorFor(string? deviceId) => MicStripFor(deviceId)?.Monitor ?? false;

    /// <summary>Meter of one device, by its stored index (0 when out of range).</summary>
    public float MicPeakAtDevice(string? deviceId) => MicStripFor(deviceId)?.Peak ?? 0f;

    /// <summary>App gain of one device only; the Windows recording level is never touched.</summary>
    public void SetMicVolume(string? deviceId, float volume)
    {
        if (MicStripFor(deviceId) is { } strip) strip.Volume = Math.Clamp(volume, 0f, 2f);
    }

    /// <summary>Mute one device only.</summary>
    public void SetMicMuted(string? deviceId, bool muted)
    {
        if (MicStripFor(deviceId) is { } strip) strip.Muted = muted;
    }

    /// <summary>Monitor send for one device only.</summary>
    public void SetMicMonitor(string? deviceId, bool monitor)
    {
        if (MicStripFor(deviceId) is { } strip) strip.Monitor = monitor;
    }

    /// <summary>Run <paramref name="action"/> on the render thread at exactly <paramref name="frame"/>.</summary>
    public void ScheduleAt(long frame, Action action) => _scheduled.Add(frame, action);

    /// <summary>Run <paramref name="action"/> once the deck has consumed all its media.</summary>
    public void ScheduleAfterMedia(DeckSource deck, Action action) =>
        _scheduled.AddMediaEnd(deck, action);

    /// <summary>One-line bus description: every bus and its device (diagnostics / the route log).</summary>
    public string DescribeBuses()
    {
        string Fmt(BusKind kind)
        {
            var sink = _buses[(int)kind].Sink;
            return sink == null ? "None" : $"{sink.DeviceName}@{sink.DepthMs:0}ms";
        }

        return $"deckA={Fmt(BusKind.DeckA)} deckB={Fmt(BusKind.DeckB)} " +
               $"recording={Fmt(BusKind.Recording)} soundboard={Fmt(BusKind.Soundboard)} " +
               $"monitor={Fmt(BusKind.Monitor)}";
    }

    /// <summary>Alias kept for callers of the 2.0 API.</summary>
    public string DescribeOutputs() => DescribeBuses();

    // ------------------------------------------------------------------ offline rendering

    /// <summary>
    /// Render without a device. <paramref name="capture"/> receives the Main bus
    /// (delayed, i.e. exactly what the audience gets) and
    /// <paramref name="monitorCapture"/> the pre-delay Main content — the cue tap
    /// the 2.0 monitor sink used to expose, kept because it is what proves the
    /// delay is present without a sound card.
    ///
    /// <para><paramref name="busCapture"/>, when given, receives every bus's
    /// rendered block with its kind: the only way to assert the six-bus routing
    /// without opening six devices. It also runs in live mode, but is intended for
    /// offline tests.</para>
    /// </summary>
    public void StartOffline(Action<float[], int> capture, double seconds = 0,
        Action<float[], int>? monitorCapture = null,
        Action<BusKind, float[], int>? busCapture = null)
    {
        _capture = capture;
        _captureMonitor = monitorCapture;
        _busCapture = busCapture;
        _offlineSeconds = seconds;
        _offlineFrames = 0;
        _running = true;
        _thread = new Thread(OfflineLoop)
        {
            IsBackground = true,
            Name = "JockeyBox.Audio.Offline",
            Priority = ThreadPriority.AboveNormal,
        };
        _thread.Start();
    }

    private Action<float[], int>? _capture;
    private Action<float[], int>? _captureMonitor;

    /// <summary>
    /// Optional listener for the post-fan-out program mix (deck A bus + deck B bus),
    /// one block per call. Used by <c>--audiotrace --wav</c> to write what the decks
    /// actually produce to a file the operator can play.
    /// </summary>
    public Action<float[], int>? ProgramCapture { get; set; }
    private Action<BusKind, float[], int>? _busCapture;
    private double _offlineSeconds;
    private long _offlineFrames;

    private void OfflineLoop()
    {
        long total = _offlineSeconds <= 0 ? long.MaxValue : FramesFor(_offlineSeconds);
        while (_running && _offlineFrames < total)
        {
            try
            {
                RenderBlock();
                _offlineFrames += BlockFrames;
            }
            catch (Exception ex)
            {
                Log.Error("offline render failed", ex);
                break;
            }
        }
        _running = false;
    }

    // ------------------------------------------------------------------ lifecycle

    /// <summary>
    /// Record a route without opening a device: offline renders only, so a test can
    /// assert the "two buses on one endpoint" rules (the cue/program dedupe) without
    /// WASAPI. Live routing goes through <see cref="SetRouteAsync"/>.
    /// </summary>
    public void SetRouteForOffline(AudioRoute route) => _route = route;

    /// <summary>
    /// Open the configured route: <b>one session per distinct device</b>. Devices
    /// are opened off the render thread and swapped in, so a slow USB interface
    /// cannot stall playback. Two buses naming the same endpoint share one
    /// <see cref="DeviceOutput"/> and are summed into it.
    /// </summary>
    public async Task SetRouteAsync(AudioRoute route)
    {
        // Route audit first: substitute a device that is gone, and say out loud when
        // an output is not the Windows default - a virtual DSP endpoint that is not
        // the default is the combination that plays healthy-looking silence. One
        // line per route change, never per bus and never per block.
        var snapshot = AudioProbe.Snapshot();
        var check = RouteAudit.Check(route, snapshot.Endpoints, snapshot.DefaultId);
        foreach (var notice in check.Notices)
        {
            if (notice.IsWarning) Log.Warn(notice.Message);
            else Log.Info(notice.Message);
        }
        route = check.Route;

        // Snapshot once, before the devices are opened on the pool thread: a delay
        // edited while the route is being rebuilt must not walk the dictionary.
        Dictionary<string, int> delays;
        lock (_deviceDelayLock)
            delays = new Dictionary<string, int>(_deviceDelays, StringComparer.OrdinalIgnoreCase);

        var built = await Task.Run(() =>
        {
            var outputs = new List<DeviceOutput>();
            var byDevice = new Dictionary<string, DeviceOutput>(StringComparer.OrdinalIgnoreCase);

            foreach (var kind in BusOrder)
            {
                var id = route.DeviceFor(kind);
                if (string.IsNullOrWhiteSpace(id)) continue;

                if (!byDevice.TryGetValue(id!, out var output))
                {
                    EndpointSink? sink;
                    try { sink = EndpointSink.TryOpen(id, Rate, Channels); }
                    catch (Exception ex)
                    {
                        Log.Warn($"audio device '{id}' failed to open: {ex.Message}");
                        sink = null;
                    }
                    if (sink == null) continue;

                    output = new DeviceOutput(id!, sink, BlockFrames, Channels, Rate,
                        delays.TryGetValue(id!, out var initialDelay) ? initialDelay : 0);
                    byDevice.Add(id!, output);
                    outputs.Add(output);
                }

                output.Attach(_buses[(int)kind]);
            }

            return (Outputs: outputs, ByDevice: byDevice);
        }).ConfigureAwait(false);

        List<DeviceOutput> old;
        VirtualBusSink? oldVirtual;
        lock (_sinkLock)
        {
            old = new List<DeviceOutput>(_outputs);
            _outputs.Clear();

            // The ring is not a device: one producer per route, publishing the tap
            // table built from the line list (or the legacy pair). Created here, never
            // per block. A refused open keeps the producer already publishing.
            oldVirtual = ReplaceVirtualBusLocked(route);

            foreach (var output in built.Outputs)
            {
                _outputs.Add(output);
                foreach (var bus in output.Buses) bus.Sink = output.Sink;
            }

            // A bus with no device in the new route is off, not left pointing at a
            // sink that is about to be disposed.
            foreach (var bus in _buses)
            {
                var id = route.DeviceFor(bus.Kind);
                if (string.IsNullOrWhiteSpace(id) ||
                    !built.ByDevice.TryGetValue(id!, out var target) ||
                    !target.Buses.Contains(bus))
                    bus.Sink = null;
            }

            _route = route;
            _firstSink = FirstOpenLocked();
        }

        foreach (var output in old) DisposeQuietly(output);
        DisposeQuietly(oldVirtual);

        // A reopened device starts with an empty history; keeping the old tail
        // would replay up to OutputDelayMs of audio into the new device.
        foreach (var bus in _buses) bus.ResetDelay();
        _deckADelay.Reset();
        _deckBDelay.Reset();

        if (built.Outputs.Count > 0)
            Log.Info($"audio route: {built.Outputs.Count} device session(s) for " +
                     $"{BusOrder.Count(k => !string.IsNullOrWhiteSpace(route.DeviceFor(k)))} routed bus(es)");

        // The route line lives in DualDeckTransport.BuildRouteFromAppSettings/LogRoute:
        // it is the only place that knows the friendly names.
    }

    /// <summary>Start the render thread. No-op when no bus has a device.</summary>
    public void Start()
    {
        if (_running) return;

        lock (_sinkLock)
        {
            _firstSink = FirstOpenLocked();
            if (_firstSink == null)
            {
                // Distinguish the three reasons a start can have no sink. "Every bus
                // is set to None" was being printed for a failed ring open too, which
                // misdiagnosed exactly the path this milestone added.
                if (VirtualRingFailed)
                    Log.Warn($"audio engine not started: the virtual ASIO ring for bus " +
                             $"{_virtualBus} ('{_route.VirtualBusName}') did not open, and no " +
                             "bus has a device output");
                else if (_route.VirtualBuses is { Count: > 0 })
                    Log.Warn("audio engine not started: no bus has a device output and the " +
                             $"virtual ASIO ring for bus {_virtualBus} has no producer");
                else
                    Log.Warn("audio engine not started: every bus is set to None");
                return;
            }
        }

        _running = true;
        _clockStart = Stopwatch.GetTimestamp();
        _thread = new Thread(RenderLoop)
        {
            IsBackground = true,
            Name = "JockeyBox.Audio",
            Priority = ThreadPriority.AboveNormal,
        };
        _thread.Start();
        Log.Info("audio engine started");
    }

    /// <summary>Stop the render thread and close every device session.</summary>
    public void Stop()
    {
        _running = false;
        try { _thread?.Join(TimeSpan.FromSeconds(2)); } catch { }
        _thread = null;

        List<DeviceOutput> old;
        lock (_sinkLock)
        {
            old = new List<DeviceOutput>(_outputs);
            _outputs.Clear();
            foreach (var bus in _buses) bus.Sink = null;
            DisposeQuietly(_virtualSink);
            _virtualSink = null;
            Volatile.Write(ref _virtualPublish, null);
            _firstSink = null;
        }

        foreach (var output in old) DisposeQuietly(output);
    }

    private IAudioSink? FirstOpenLocked()
    {
        // Deck A first: when it is present it should set the pace, so a paused deck
        // still gets pulled in time with the device the audience hears.
        foreach (var output in _outputs) return output.Sink;

        // No device is only "no output" when nothing else can take a block. A bus
        // routed only to the virtual ASIO ring is a real output: demanding a WASAPI
        // session here is the silence bug (engine never starts, no error anywhere).
        return _virtualSink;
    }

    /// <summary>
    /// Point the ring producer at <paramref name="route"/>, on the sink lock, and
    /// return the sink the caller must dispose once it is off the lock (or null).
    ///
    /// <para><b>Geometry.</b> A non-empty line list is the source of truth: the ring
    /// opens as wide as the lines sum to, and each line's source binding is resolved
    /// into the tap table. The legacy flags only matter when the list is empty, in
    /// which case the first flagged bus publishes the stereo pair exactly as before
    /// (with several flagged, the first in routing order publishes and the rest are
    /// named in the log).</para>
    ///
    /// <para><b>Ordering.</b> A failed open must not cost a ring that works, so the new
    /// writer is opened while the old one is still in place and the old sink is only
    /// retired once a new one exists. Disposing first would be simpler, but the open can
    /// fail for the single-writer claim (another process, a driver restart), and then
    /// the old producer is gone too - the failure this method exists to prevent. The one
    /// case that cannot open first is a re-apply naming the section and width already in
    /// use: our own claim is the refusal, so no open is needed - that writer is already
    /// publishing there and only the tap plan moves.</para>
    /// </summary>
    private VirtualBusSink? ReplaceVirtualBusLocked(AudioRoute route)
    {
        var previous = _virtualSink;
        bool haveWorkingRing = previous is { HasFailed: false };

        var lines = route.VirtualLines;
        var hasLines = lines is { Count: > 0 };

        // Nothing feeds the ring. That is "off", not a failure, and it is the only path
        // allowed to publish a null plan.
        if (!hasLines && route.VirtualBuses is not { Count: > 0 })
        {
            _virtualSink = null;
            Volatile.Write(ref _virtualPublish, null);
            Volatile.Write(ref _virtualRingFailed, 0);
            return previous;
        }

        // Build the plan before opening anything: it fixes the ring's width, and the
        // width decides whether the live ring can take this change without a rebuild.
        VirtualTapTable taps;
        var legacyBus = _virtualBus;
        if (hasLines)
        {
            taps = VirtualTapTable.FromLines(lines!, WarnUnknownVirtualSource);
        }
        else
        {
            legacyBus = route.VirtualBuses![0];
            if (route.VirtualBuses.Count > 1)
                Log.Warn($"virtual ASIO ring: {route.VirtualBuses.Count} buses are flagged for " +
                         $"'{route.VirtualBusName}'; publishing {legacyBus} only " +
                         $"({string.Join(", ", route.VirtualBuses.Skip(1))} ignored)");
            taps = VirtualTapTable.Legacy(legacyBus);
        }

        var subject = hasLines ? $"virtual device ({lines!.Count} lines)" : $"bus {legacyBus}";

        // Same section, same width, live: keep the writer and swap only the tap table.
        // Reopening would be refused by our own claim, and tearing it down would glitch
        // a host reading the ring. A width change cannot ride along - the driver sized
        // its reader from the file at init() - so it falls through to a real reopen.
        if (haveWorkingRing
            && string.Equals(previous!.SectionName, route.VirtualBusName,
                             StringComparison.OrdinalIgnoreCase)
            && previous.Channels == taps.Channels
            && Volatile.Read(ref _virtualPublish) is { } current)
        {
            _virtualBus = legacyBus;
            Volatile.Write(ref _virtualPublish, current with { Taps = taps });
            Volatile.Write(ref _virtualRingFailed, 0);
            return null;
        }

        var opened = OpenVirtualBus(route.VirtualBusName, taps.Channels, subject, out var failure);
        if (opened != null)
        {
            _virtualBus = legacyBus;
            _virtualSink = opened;
            Volatile.Write(ref _virtualPublish,
                new VirtualPublish(opened, taps, new float[BlockFrames * taps.Channels]));
            Volatile.Write(ref _virtualRingFailed, 0);
            if (hasLines)
                Log.Info($"virtual ASIO ring: {lines!.Count} line(s) = {taps.Channels} channels " +
                         $"({taps.TapArray.Length} tap(s))");
            return previous;
        }

        if (failure != null && haveWorkingRing)
        {
            // The route could not be re-pointed. That is recoverable on the next attempt;
            // losing a live ring is silence nobody gets told about. Keep the producer and
            // its plan, leave the ring-failed flag clear, and say why exactly once.
            Volatile.Write(ref _virtualRingFailed, 0);
            Log.Warn($"{failure}; keeping the ring on bus {_virtualBus} " +
                     $"('{previous!.SectionName}')");
            return null;
        }

        _virtualSink = null;
        Volatile.Write(ref _virtualPublish, null);
        Volatile.Write(ref _virtualRingFailed, failure == null ? 0 : 1);
        if (failure != null) Log.Warn(failure);
        return previous;
    }

    /// <summary>
    /// Open one ring producer <paramref name="channels"/> wide, or null and why not.
    /// State-free on purpose: the caller owns the ring-failed flag, the publish plan and
    /// the single failure line, because only it knows whether an old producer survived
    /// this attempt.
    /// </summary>
    private VirtualBusSink? OpenVirtualBus(string sectionName, int channels, string subject,
        out string? failure)
    {
        failure = null;

        // Refuse a name the driver can never attach to before the writer is opened:
        // the generic "not opened" line would hide which bus and which rule failed.
        var nameError = AppSettings.ValidateVirtualAsioBusName(sectionName);
        if (nameError != null)
        {
            failure = $"virtual ASIO ring: {subject} cannot publish to '{sectionName}': {nameError}";
            return null;
        }

        // logFailure: false - the one line in ReplaceVirtualBusLocked is the log, not two.
        var sink = VirtualBusSink.TryOpen(sectionName, Rate, channels, BlockFrames,
            out var error, logFailure: false);
        if (sink == null)
            failure = $"virtual ASIO ring: {subject} could not publish to '{sectionName}': {error}";
        return sink;
    }

    /// <summary>Once per unresolvable source, on the control thread that built the table.</summary>
    private static void WarnUnknownVirtualSource(string source) =>
        Log.Warn($"virtual device line source '{source}' names no bus in this graph; " +
                 "that line's channels stay silent (deck:a, deck:b, mic:N, soundboard, monitor)");

    // ------------------------------------------------------------------ fader / tempo helpers

    /// <summary>Seconds → engine frames.</summary>
    public static long FramesFor(double seconds) => (long)Math.Round(seconds * Rate);

    /// <summary>Engine frames → seconds.</summary>
    public static double SecondsFor(long frames) => frames / (double)Rate;

    /// <summary>Jump the fader to a position at the next block (a snap, not a ramp).</summary>
    public void SetFader(double position) =>
        Fader.Snap(Crossfade.Clamp01(position), FrameIndex + BlockFrames);

    /// <summary>Ramp the fader over a duration, starting at the next block.</summary>
    public void RampFader(double to, double seconds, double? from = null)
    {
        long start = FrameIndex + BlockFrames;
        Fader.Ramp(from ?? Fader.FaderAt(start), Crossfade.Clamp01(to), start, FramesFor(Math.Max(0, seconds)));
    }

    /// <summary>Frame at which a ramp starting now would finish.</summary>
    public long FrameForRamp(double seconds) => FrameIndex + FramesFor(seconds);

    /// <summary>
    /// What the audience hears: the deck position minus the global output delay.
    /// Every user-facing readout uses this, never the deck's own position, or the
    /// lyrics and waveform would lead the OBS video by exactly the delay.
    /// </summary>
    public double AudibleSeconds(DeckSource deck)
    {
        // The same identity test picks the bus and the deck line: deck B must
        // subtract deck B's bus delay, never deck A's. The two bus values happen to
        // be equal while one OutputDelayMs fans to every delayed bus, but that is a
        // property of the current wiring, not a licence for this function to assume
        // it - if the buses ever diverge, a deck reading the other's bus would drift
        // with nothing on screen to show it.
        bool isDeckA = ReferenceEquals(deck, DeckA);
        double bus = _buses[(int)(isDeckA ? BusKind.DeckA : BusKind.DeckB)].DelayMs / 1000.0;
        // Each deck adds its own shift on top of the global one, so a deck that is
        // delayed more reports a position further behind: the two decks read their
        // own delay line (frames, not the truncated ms) instead of one shared value.
        var line = isDeckA ? _deckADelay : _deckBDelay;
        // The device stage is last in the chain, so the audience hears the deck
        // late by that device's delay as well. Read the deck's own endpoint, never
        // the other deck's - one deck on wired and one on Bluetooth must report
        // different audible positions.
        var deviceKind = isDeckA ? BusKind.DeckA : BusKind.DeckB;
        double device = DeviceDelayMs(_route.DeviceFor(deviceKind)) / 1000.0;
        return Math.Max(0, deck.PositionSeconds - bus - line.DelayFrames / (double)Rate - device);
    }

    // ------------------------------------------------------------------ render loop

    private void RenderLoop()
    {
        Log.Info($"audio render thread up: {Rate} Hz, {Channels} ch, block {BlockFrames} frames");
        while (_running)
        {
            try
            {
                var firstSink = _firstSink;
                if (firstSink == null)
                {
                    Thread.Sleep(50);
                    continue;
                }

                if (firstSink.HasFailed)
                {
                    Log.Warn($"output '{firstSink.DeviceName}': {firstSink.FailureReason ?? "failed"}; " +
                             "dropping this device session - buses routed to it are silent until the audio route is reapplied");
                    OutputFault?.Invoke(firstSink.DeviceName);
                    lock (_sinkLock)
                    {
                        var dead = _outputs.FirstOrDefault(o => ReferenceEquals(o.Sink, firstSink));
                        if (dead != null)
                        {
                            _outputs.Remove(dead);
                            foreach (var bus in dead.Buses) bus.Sink = null;
                            DisposeQuietly(dead);
                        }
                        else
                        {
                            DisposeQuietly(firstSink);
                            // The ring was the only sink: drop its snapshot so the
                            // render thread stops pacing against a dead producer, and
                            // report the ring as failed rather than as "no output".
                            if (ReferenceEquals(firstSink, _virtualSink))
                            {
                                _virtualSink = null;
                                Volatile.Write(ref _virtualPublish, null);
                                Volatile.Write(ref _virtualRingFailed, 1);
                            }
                        }
                        _firstSink = FirstOpenLocked();
                    }
                    continue;
                }

                // Only render when the first device's clock wants data. Every other
                // bus is corrected for drift against this one clock, never the other way.
                if (firstSink is EndpointSink deviceSink)
                {
                    if (deviceSink.Ring.DepthFrames >= deviceSink.Ring.TargetFrames)
                    {
                        Thread.Sleep(2);
                        continue;
                    }
                }
                // A virtual-only route has no device clock: the wall clock is the
                // cadence, and the ring's cushion (64 blocks by default) rides out a
                // late wake-up. One atomic read: the sink and its taps come together.
                else if (Volatile.Read(ref _virtualPublish) is { } pace &&
                         pace.Sink.IsAheadOfClock(_clockStart, BlockFrames, Rate))
                {
                    Thread.Sleep(1);
                    continue;
                }

                RenderBlock();
                MaintainSinks();
            }
            catch (Exception ex)
            {
                Log.Error("audio render failed", ex);
                Thread.Sleep(50);
            }
        }
        Log.Info("audio render thread down");
    }

    private void RenderBlock()
    {
        long frame = Interlocked.Read(ref _frameIndex);

        // 0. Anything scheduled for this frame runs before the decks are pulled, so
        //    a transition that starts "on the beat" starts on that block.
        _scheduled.Drain(frame, DeckA, DeckB);

        bool karaoke = false; // the global karaoke mode is gone; decks render one file
        DeckA.FrameCursor = frame;
        DeckB.FrameCursor = frame;
        DeckA.KaraokeSplit = karaoke;
        DeckB.KaraokeSplit = karaoke;

        // 1. Decks. In karaoke mode a deck is read twice (karaoke stem to Main,
        //    original to KaraokeAid) but its clock advances once, inside ReadKaraoke.
        RenderDeck(DeckA, _deckABuffer, _karaokeABuffer, karaoke, _deckADelay);
        RenderDeck(DeckB, _deckBBuffer, _karaokeBBuffer, karaoke, _deckBDelay);

        // 1b. Three-band mix EQ, in place on both deck blocks. This is the earliest
        //     point every consumer shares: the crossfade fan-out (step 4), the
        //     monitor tap, the program sum and the recording tap all read these two
        //     buffers, so one coefficient set here equalises the whole mix - Deck A
        //     output, Deck B output and monitor alike - with no special case in the
        //     bus model. Gains are smoothed and coefficients rebuilt once per block
        //     inside BeginBlock; filter state is per path, so the decks stay independent.
        _eq.BeginBlock();
        _eq.Process(_deckABuffer, 0, BlockFrames, EqPath.DeckA);
        _eq.Process(_deckBBuffer, 0, BlockFrames, EqPath.DeckB);

        // 2. Soundboard, always rendered so its own gain and meter stay live.
        Array.Clear(_soundboardBlock, 0, _soundboardBlock.Length);
        Soundboard.Render(_soundboardBlock, 0, BlockFrames, _soundboardVolume);
        Samples.SoftLimit(_soundboardBlock, 0, _soundboardBlock.Length);

        // 3. Microphones: one read per device, three sums (recording / monitor /
        //    none). Main is deliberately not among them.
        Mics.Render(BlockFrames, _micRecording, _micMonitor, Channels);

        float master = _masterVolume;

        // 4. Program fan-out. Each deck was rendered ONCE, pre-crossfader (deck
        //    volume and duck are in the block, the crossfader is not). The crossfade
        //    is applied here, per frame, so the same block feeds the program bus and
        //    a monitor tap that ignores the fader - and no deck is clocked twice.
        var deckABus = _buses[(int)BusKind.DeckA];
        var deckBBus = _buses[(int)BusKind.DeckB];
        var deckAOut = deckABus.Input;
        var deckBOut = deckBBus.Input;

        // The cue gates and the one-device rule are decided once per block: the cue
        // device is often one of the program devices, and a deck must then reach that
        // device once, at the louder of program and cue - never summed (+6 dB), never
        // silent. Gains move slowly, so deciding per frame inside ApplyCrossfade from
        // these per-block flags does not click.
        bool cueA = _monitorEnabled && DeckACueEnabled;
        bool cueB = _monitorEnabled && DeckBCueEnabled;
        bool shareA = cueA && master > 0f && SameDevice(BusKind.DeckA, BusKind.Monitor);
        bool shareB = cueB && master > 0f && SameDevice(BusKind.DeckB, BusKind.Monitor);

        ApplyCrossfade(_deckABuffer, deckAOut, frame, isDeckA: true,
            baseGain: _deckAVolume * _duck, sharedCueGain: shareA ? _monitorAGain : null, master);
        ApplyCrossfade(_deckBBuffer, deckBOut, frame, isDeckA: false,
            baseGain: _deckBVolume * _duck, sharedCueGain: shareB ? _monitorBGain : null, master);

        // The trace's deck mix is the program sum: both decks post-crossfade.
        for (int i = 0; i < _deckMix.Length; i++) _deckMix[i] = deckAOut[i] + deckBOut[i];
        // Two 0.707 centre decks would reach 1.414, so limit before the master fader.
        _traceDeckPre = Samples.Peak(_deckMix, 0, _deckMix.Length);
        _traceDeckA = Samples.Peak(_deckABuffer, 0, _deckABuffer.Length);
        _traceDeckB = Samples.Peak(_deckBBuffer, 0, _deckBBuffer.Length);
        Samples.SoftLimit(_deckMix, 0, _deckMix.Length);
        _traceDeckPost = Samples.Peak(_deckMix, 0, _deckMix.Length);
        if (master != 1f)
            for (int i = 0; i < _deckMix.Length; i++) _deckMix[i] *= master;

        for (int i = 0; i < _soundboardScaled.Length; i++)
            _soundboardScaled[i] = _soundboardBlock[i] * master;

        // 5. Deck A output: deck A, plus the soundboard when it has no device of its
        //    own. No microphones, ever. Deck B is its own bus; when both name one
        //    physical device the DeviceOutput sums them into one session.
        var soundboardBus = _buses[(int)BusKind.Soundboard];
        bool soundboardOnDeckA = _soundboardFollowsMain && !soundboardBus.IsOpen;
        if (soundboardOnDeckA)
        {
            for (int i = 0; i < deckAOut.Length; i++) deckAOut[i] += _soundboardScaled[i];
            // One limiter over the combined bus: the soundboard can push the sum
            // over the knee, exactly like a second deck would.
            Samples.SoftLimit(deckAOut, 0, deckAOut.Length);
        }

        // 6. Deck B output: deck B's render. This bus used to be the KaraokeAid cue
        //    and was cleared every block, because the global karaoke mode that fed
        //    it is gone. It is now deck B's real output and carries deck B.
        Samples.SoftLimit(deckBOut, 0, deckBOut.Length);

        if (master != 1f)
        {
            for (int i = 0; i < deckAOut.Length; i++) deckAOut[i] *= master;
            for (int i = 0; i < deckBOut.Length; i++) deckBOut[i] *= master;
        }

        // 7. Soundboard bus: the soundboard alone, when it has a device.
        var soundboardInput = soundboardBus.Input;
        if (soundboardBus.IsOpen) Array.Copy(_soundboardScaled, soundboardInput, soundboardInput.Length);
        else Array.Clear(soundboardInput, 0, soundboardInput.Length);

        // 8. Recording bus: unmuted microphones.
        var recording = _buses[(int)BusKind.Recording].Input;
        Array.Copy(_micRecording, recording, recording.Length);
        Samples.SoftLimit(recording, 0, recording.Length);

        // 9. Monitor bus: the operator's cue. Deck A × mon A + deck B × mon B while
        //    MON is on, plus monitored recording devices (muted or not - the mute
        //    silences the audience, not the operator's own cue). The deck blocks are
        //    dry of deck volume and duck, so a deck whose fader is down still cues;
        //    each deck's cue gate silences just that deck. A deck whose program device
        //    is this same device was already carried there by the fan-out at
        //    max(program, cue) and is left out here, or the device would hear it twice.
        var monitor = _buses[(int)BusKind.Monitor].Input;
        if (_monitorEnabled)
        {
            float monA = cueA && !shareA ? _monitorAGain : 0f;
            float monB = cueB && !shareB ? _monitorBGain : 0f;
            for (int i = 0; i < monitor.Length; i++)
                monitor[i] = _deckABuffer[i] * monA
                           + _deckBBuffer[i] * monB
                           + _micMonitor[i];
            Samples.SoftLimit(monitor, 0, monitor.Length);
        }
        else
        {
            Array.Copy(_micMonitor, monitor, monitor.Length);
            Samples.SoftLimit(monitor, 0, monitor.Length);
        }

        // 10. Stage each bus through its own delay (cue buses bypass it), then feed
        //     the device rings from the same block.
        foreach (var bus in _buses)
        {
            bus.Render(BlockFrames);
            _traceBusPeak[(int)bus.Kind] = Samples.Peak(bus.Input, 0, BlockFrames * Channels);
        }

        // 10b. Echo-cancellation reference: exactly what the program buses are
        //      feeding the devices, post output-delay, with microphones left out.
        //      Summing the post-delay Output is what makes it "what the speakers
        //      play": the deck bus already carries a folded soundboard, and an
        //      unrouted bus is silence here, so this one sum is right for every
        //      routing. Published once per block, on the render thread, after Mic
        //      render (step 3) and therefore one block behind it - see
        //      AecReference for why that floor is the correct alignment.
        var aec = _aecProgram;
        var soundboardOutput = _buses[(int)BusKind.Soundboard].Output;
        for (int i = 0; i < aec.Length; i++)
            aec[i] = deckABus.Output[i] + deckBBus.Output[i] + soundboardOutput[i];
        Aec.Publish(aec);

        if (_capture != null || ProgramCapture != null)
        {
            var program = ProgramTap(deckABus, deckBBus);
            _capture?.Invoke(program, BlockFrames);
            ProgramCapture?.Invoke(program, BlockFrames);
        }
        _captureMonitor?.Invoke(monitor, BlockFrames);
        if (_busCapture != null)
            foreach (var bus in _buses) _busCapture(bus.Kind, bus.Output, BlockFrames);

        // 11. One write per physical device: every bus routed there is summed first,
        //     so a device never receives two sessions carrying overlapping signal.
        foreach (var output in _outputs) output.Write(BlockFrames);

        // 11b. The virtual ASIO ring gets the taps of the plan: each destination
        //      channel is mixed from its source bus's post-delay block, so the driver
        //      serves what the operator routed to it. Snapshot read: sink, taps and the
        //      interleaved buffer always belong to the same plan.
        if (Volatile.Read(ref _virtualPublish) is { } publish)
        {
            _virtualMixer.Render(publish.Taps, _buses, BlockFrames, publish.Mix);
            publish.Sink.Write(publish.Mix, 0, BlockFrames);
        }

        TraceIfDue(frame);

        Interlocked.Exchange(ref _frameIndex, frame + BlockFrames);
    }

    /// <summary>
    /// Once a second, write one line that answers "is there signal, and did it get
    /// to a device?". Opt-in (see <see cref="TraceEnabled"/>): the numbers are the
    /// only thing that distinguishes a device-side fault from a graph fault, and the
    /// render thread is the only place that knows both - but at one line a second
    /// they are noise in a normal run.
    /// </summary>
    private void TraceIfDue(long frame)
    {
        if (!TraceEnabled) return;
        if (frame - _traceLastFrame < Rate) return;
        _traceLastFrame = frame;

        var sb = new System.Text.StringBuilder(320);
        sb.Append("audio trace: ")
          .Append($"A={DeckA.State}@{DeckA.PositionSeconds:0.00} ")
          .Append($"B={DeckB.State}@{DeckB.PositionSeconds:0.00} ")
          .Append($"deckApre={_traceDeckA:0.0000} deckBpre={_traceDeckB:0.0000} ")
          .Append($"deckMix pre={_traceDeckPre:0.0000} post={_traceDeckPost:0.0000} ")
          .Append($"master={_masterVolume:0.00} fader={Fader.FaderAt(frame):0.00} ");

        foreach (var kind in BusOrder)
        {
            var bus = _buses[(int)kind];
            sb.Append($"{kind}[bus={_traceBusPeak[(int)kind]:0.0000} dev={(bus.IsOpen ? "open" : "none")}] ");
        }

        foreach (var output in _outputs)
        {
            var sink = output.Sink;
            if (sink == null) continue; // sinkless output exists only in tests
            var stats = output.TakeStats();
            sb.Append($"device '{sink.DeviceName}' [sink={output.LastPeak:0.0000} " +
                      $"L={stats.PeakL:0.0000} R={stats.PeakR:0.0000} " +
                      $"rmsL={stats.RmsL:0.0000} rmsR={stats.RmsR:0.0000} " +
                      $"corr={stats.Correlation:+0.000;-0.000;0.000} " +
                      $"buses={string.Join('+', output.Buses.Select(b => b.Kind.ToString()))} " +
                      $"depth={sink.Ring.DepthFrames}f under={sink.Ring.UnderrunFrames} " +
                      $"dropped={sink.Ring.DroppedBlocks} playing={sink.IsPlaying}] ");
        }

        Log.Info(sb.ToString());
    }

    /// <summary>
    /// Copy one deck block to its program bus with the whole program gain applied per
    /// frame: deck volume × duck × crossfade. The source block is dry (the deck was
    /// rendered once, pre-fader), which is what lets the cue tap read it without the
    /// fader.
    ///
    /// <para>When <paramref name="sharedCueGain"/> is given, this deck's program device
    /// is also the cue device. The device must hear the deck once, so the louder of
    /// program and cue is carried here and the cue side leaves this deck out: never
    /// the sum (+6 dB at unity), never silence with the fader down.</para>
    /// </summary>
    private void ApplyCrossfade(float[] source, float[] target, long firstFrame, bool isDeckA,
                                float baseGain, float? sharedCueGain, float master)
    {
        for (int f = 0; f < BlockFrames; f++)
        {
            double fader = Fader.FaderAt(firstFrame + f);
            double cross = isDeckA ? Crossfade.GainA(fader) : Crossfade.GainB(fader);
            float gain = (float)(cross * baseGain);
            if (sharedCueGain is float cue)
            {
                // master is applied to this bus after the limiter; compare the gain the
                // device would actually hear from the program side.
                if (cue > gain * master) gain = cue / master;
            }

            int baseIdx = f * Channels;
            for (int c = 0; c < Channels; c++) target[baseIdx + c] = source[baseIdx + c] * gain;
        }
    }

    /// <summary>
    /// True when two buses are routed to the same output device, so a rule about what
    /// that one device hears (the cue/program dedupe) applies to them.
    /// </summary>
    private bool SameDevice(BusKind a, BusKind b)
    {
        var idA = _route.DeviceFor(a);
        var idB = _route.DeviceFor(b);
        return !string.IsNullOrWhiteSpace(idA)
            && !string.IsNullOrWhiteSpace(idB)
            && string.Equals(idA, idB, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The offline verification tap's "program": both deck buses summed, which is
    /// what the audience hears as a whole now that each deck has its own bus and
    /// its own device session. Only built when a capture is attached.
    /// </summary>
    private float[] ProgramTap(AudioBus deckA, AudioBus deckB)
    {
        Array.Copy(deckA.Output, _programTap, _programTap.Length);
        for (int i = 0; i < _programTap.Length; i++) _programTap[i] += deckB.Output[i];
        return _programTap;
    }

    /// <summary>
    /// Read one deck into its Main content and (in karaoke mode, when it has a
    /// karaoke stem) its KaraokeAid content, then apply that deck's own output
    /// delay to Main.
    /// </summary>
    private static void RenderDeck(DeckSource deck, float[] mainBuffer, float[] aidBuffer,
                                   bool karaoke, DelayBuffer delay)
    {
        if (karaoke && deck.HasKaraoke)
        {
            // Karaoke read first: it is the one that advances the clock.
            deck.ReadKaraoke(mainBuffer, 0, mainBuffer.Length);
            deck.ReadOriginal(aidBuffer, 0, aidBuffer.Length);
        }
        else
        {
            deck.Read(mainBuffer, 0, mainBuffer.Length);
            Array.Clear(aidBuffer, 0, aidBuffer.Length);
        }

        // The deck's own output delay, on Main only and as soon as the read has
        // filled it: every consumer of this block (EQ, crossfade fan-out, monitor
        // tap, program sum, capture taps) then sees the same shift, and the other
        // deck reads its own delay line so the two never move together. Writing
        // from mainBuffer and reading back into it is safe because Write copies
        // the block into the ring before ReadDelayed runs.
        delay.Write(mainBuffer, 0, BlockFrames);
        delay.ReadDelayed(mainBuffer, 0, BlockFrames);
    }

    private void MaintainSinks()
    {
        double now = SecondsFor(FrameIndex);
        if (now - _lastMaintainSeconds < 0.5) return;
        _lastMaintainSeconds = now;

        // One maintain per device session: two buses on one device must not each
        // count as a consumer of its ring, or the drift correction fights itself.
        foreach (var output in _outputs) output.Maintain(BlockFrames);

        // Capture devices run on their own clocks too; the same drift rule keeps
        // each ring inside its band (and pads with silence rather than stuttering).
        Mics.Maintain(BlockFrames);
    }

    private static void DisposeQuietly(IDisposable? sink)
    {
        try { sink?.Dispose(); } catch { }
    }

    private static void DisposeQuietly(DeviceOutput? output)
    {
        try { output?.Dispose(); } catch { }
    }

    public void Dispose()
    {
        Stop();
        // The render thread is joined, so nothing drains the deck command queues
        // any more. Run what is already queued, then let each deck's own Unload
        // post and drain too: that is where the readers and their file handles
        // are actually released. Without this the MediaFoundationReader and its
        // handle survive until GC (once per Studio track change and three times
        // per render).
        DeckA.DrainCommands();
        DeckB.DrainCommands();
        foreach (var bus in _buses) bus.Dispose();
        Soundboard.Dispose();
        DeckA.Dispose();
        DeckB.Dispose();
        DeckA.DrainCommands();
        DeckB.DrainCommands();
    }

    // ------------------------------------------------------------ test seam

    /// <summary>
    /// Point the render loop at fixed sinks. A real route is the only other way to set
    /// the pacing sink and the virtual-ring snapshot, and a route needs WASAPI; the
    /// offline loop bypasses RenderLoop and its gate entirely, so the gate itself has
    /// to be reachable from a test.
    /// </summary>
    internal void AttachSinksForTest(IAudioSink? pacer, VirtualBusSink? virtualSink)
    {
        lock (_sinkLock)
        {
            _firstSink = pacer;
            _virtualSink = virtualSink;
            // The seam has no line list, so it publishes the legacy pair exactly as a
            // route with no lines would: same plan, same mixer, one immutable snapshot.
            var taps = VirtualTapTable.Legacy(BusKind.Monitor);
            Volatile.Write(ref _virtualPublish,
                virtualSink is null
                    ? null
                    : new VirtualPublish(virtualSink, taps,
                        new float[BlockFrames * taps.Channels]));
        }
    }

    /// <summary>The sink the render loop is pacing against (test seam).</summary>
    internal IAudioSink? FirstSinkForTest => Volatile.Read(ref _firstSink);

    /// <summary>Per-frame gain for one deck: crossfader envelope × deck volume × duck.</summary>
}
