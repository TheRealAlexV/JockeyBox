using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using NAudio.Wave;
using JockeyBox.Dsp;
using JockeyBox.Tools;

namespace JockeyBox.Audio.Graph;

/// <summary>Supplies a per-frame gain for a deck (crossfader envelope × volume × duck).</summary>
public interface IDeckGainSource
{
    /// <summary>Gain for the given engine frame. Called once per frame while the deck plays.</summary>
    float GainAt(long engineFrame);

    /// <summary>
    /// The same gain without the crossfader: deck volume × duck. The engine renders
    /// each deck once through <c>BaseGainAt</c> and applies the crossfade itself when
    /// it fans that block out, so the monitor tap can hear a deck that the
    /// crossfader has faded out without reading (and therefore clocking) it twice.
    /// </summary>
    float BaseGainAt(long engineFrame) => GainAt(engineFrame);
}

/// <summary>
/// Which resident take a deck is playing. Every mode is a gain vector over the
/// same three open readers (<see cref="DeckSource.SetStemMode"/>), never a
/// different set of readers, so switching cannot gap.
/// </summary>
public enum StemKind
{
    /// <summary>
    /// Every loaded stem at its own gain — the mix a deck produced before modes
    /// existed, kept as the default so the mixer's karaoke knob behaves as it did.
    /// </summary>
    Mix,

    /// <summary>The primary file only (the original arrangement).</summary>
    Original,

    /// <summary>The karaoke variant only.</summary>
    Karaoke,

    /// <summary>The vocals-only take only.</summary>
    Vocals,
}

/// <summary>
/// One deck in the 2.0 graph: primary stem + optional karaoke stem, summed and
/// then tempo-stretched as a unit.
///
/// <para><b>Order matters and is deliberate:</b> stems are summed <i>before</i>
/// the stretcher (so a karaoke vocal and its backing track can never drift apart
/// — stretching them separately would), the playhead is counted <i>after</i> the
/// stretcher (so it describes audible time), and the karaoke gain/delay stay on
/// the sub-stem (they are a mix control, not a deck volume).</para>
///
/// <para><b>Never returns 0.</b> A paused, empty or ended deck emits full-length
/// silence. Returning 0 makes NAudio believe the input ended and silently removes
/// it — which during a crossfade would cut the outgoing deck dead.</para>
///
/// <para><b>Threading.</b> Every mutation arrives through <see cref="Commands"/>
/// and is applied at the top of the next <see cref="Read"/>, so the render thread
/// is the only thread that touches readers, seeks or the stretcher. The 1.x code
/// got away without this only because each stem had its own <c>WasapiOut</c>
/// whose render thread fenced MediaFoundation; that fence does not exist in a
/// single shared graph.</para>
/// </summary>
public sealed class DeckSource : ISampleProvider, IDisposable
{
    /// <summary>
    /// Length of the de-click ramp at each vocal-gate boundary. 5 ms is long
    /// enough to remove the step's click and short enough that no sung word is
    /// lost; a longer fade would eat audible content on every mute.
    /// </summary>
    internal const double VocalGateRampSeconds = 0.005;

    public enum DeckState
    {
        Empty,
        Loading,
        Loaded,
        Playing,
        Paused,
        Ended,
        Failed,
    }

    private readonly int _rate;
    private readonly int _channels;
    private readonly float[] _karaokeScratch;
    private readonly float[] _vocalsScratch;
    private readonly SumProvider _sum;
    private readonly TempoStage _tempo;

    /// <summary>
    /// Split-render stages: one per stem, created on the first karaoke-mode block
    /// and kept afterwards. Only one of them (or the mix stage) reads per block in
    /// any mode, so the split costs nothing while karaoke mode is off.
    /// </summary>
    private TempoStage? _splitKaraoke;
    private TempoStage? _splitOriginal;
    private bool _splitActive;
    private volatile bool _splitRequested;
    private double _tempoRequested = 1.0;

    private StemReader? _primary;
    private StemReader? _karaoke;
    private StemReader? _vocals;

    private DeckState _state = DeckState.Empty;
    private double _durationSeconds;
    private string? _error;
    private double _pendingStartSeconds;
    private bool _startWhenReady;

    // Gains: written by the UI/transport, read by the render thread.
    private float _volume = 1.0f;
    private float _karaokeGain = 0.5f;
    private float _vocalsGain = 1.0f;
    private float _duck = 1.0f;
    private float _karaokeSmooth = 0.5f;
    private float _vocalsSmooth = 1.0f;
    private double _pendingSyncOffsetMs;
    private IDeckGainSource? _gainSource;

    // Vocal gate: media-time ranges where the vocals stem is muted. The list is
    // normalised (sorted, overlaps merged) on the posting thread and swapped by
    // reference, so the render thread neither sorts nor allocates. _gateFrame is
    // the media frame of the next sample the summer pulls from the vocals file;
    // it is the clock the gate is evaluated against.
    private VocalGate _vocalGate = VocalGate.Empty;
    private long _gateFrame;
    private float _blockGateGain = 1f;

    // Loop: media-time points, and a preallocated action so a wrap cannot
    // allocate on the render thread (a fresh lambda per wrap would).
    private bool _loopEnabled;
    private double _loopStartSeconds;
    private double _loopEndSeconds;
    private readonly Action _loopSeek;

    // Which resident take is audible. Three envelopes (the crossfader's own type)
    // hold the per-reader mode weights, so a switch is a scheduled gain ramp in
    // engine frames and never a re-point of the readers.
    private readonly FaderEnvelope _stemPrimary = new();
    private readonly FaderEnvelope _stemKaraoke = new();
    private readonly FaderEnvelope _stemVocals = new();
    private volatile int _stemMode = (int)StemKind.Mix;

    // Mode weights sampled once per block, at the block's first frame: the summer
    // runs inside the stretcher, which asks for chunks of its own choosing, so a
    // per-block sample is the only place the three weights are unambiguous.
    private float _blockPrimary = 1f;
    private float _blockKaraoke = 1f;
    private float _blockVocals;

    public DeckSource(int sampleRate, int channels)
    {
        _rate = sampleRate;
        _channels = channels;
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
        _karaokeScratch = new float[channels * 8192];
        _vocalsScratch = new float[channels * 8192];
        _sum = new SumProvider(this);
        _tempo = new TempoStage(_sum, TempoLatencyTable.Measured);
        Position = new DeckPosition(sampleRate);
        Commands = new RenderCommands();
        _loopSeek = () => SeekInternal(_loopStartSeconds);
    }

    public WaveFormat WaveFormat { get; }

    /// <summary>Render-thread command queue for this deck.</summary>
    public RenderCommands Commands { get; }

    /// <summary>The deck's clock (source seconds are ratio-invariant).</summary>
    public DeckPosition Position { get; }

    /// <summary>State as last published by the render thread.</summary>
    public DeckState State => _state;

    /// <summary>Path of the loaded primary stem (for the UI and for kill/duplicate checks).</summary>
    public string? TrackPath { get; private set; }

    /// <summary>Path of the loaded karaoke stem, if any.</summary>
    public string? KaraokePath { get; private set; }

    /// <summary>Path of the loaded vocals-only stem, if any.</summary>
    public string? VocalsPath { get; private set; }

    /// <summary>True when a karaoke stem is loaded.</summary>
    public bool HasKaraoke => _karaoke != null;

    /// <summary>True when a vocals-only stem is loaded.</summary>
    public bool HasVocals => _vocals != null;

    /// <summary>The take the deck is playing (<see cref="SetStemMode"/>).</summary>
    public StemKind StemMode => (StemKind)_stemMode;

    /// <summary>
    /// Mode weights the last rendered block was summed with. Published for the UI
    /// and for tests: a switch that stepped instead of ramping would show here.
    /// </summary>
    public (float Primary, float Karaoke, float Vocals) StemWeights =>
        (_blockPrimary, _blockKaraoke, _blockVocals);

    /// <summary>
    /// Gate gain applied to the last vocals sample of the most recent block
    /// (1 = fully open, 0 = muted). Published for tests and diagnostics: a gate
    /// that stepped instead of ramping would show here and in the samples.
    /// </summary>
    public float VocalGateGain => _blockGateGain;

    /// <summary>
    /// Duration of the loaded track in seconds. Published when the file is opened,
    /// so it is valid as soon as <see cref="LoadAsync"/> completes — it does not
    /// wait for the render thread to swap the reader in (which needs a running
    /// engine). Zero only when the deck holds no track.
    /// </summary>
    public double DurationSeconds => _durationSeconds;

    /// <summary>Failure message when <see cref="State"/> is <see cref="DeckState.Failed"/>.</summary>
    public string? Error => _error;

    /// <summary>Audible position: counted after the stretcher, so it matches what is heard.</summary>
    public double PositionSeconds
    {
        get
        {
            double p = Position.SourceSeconds;

            // In split mode the mix stretcher is idle; the karaoke stage is the one
            // that produced the audible block. Both split stages share a ratio, so
            // either one's group delay describes the playhead.
            var stage = _splitActive ? _splitKaraoke : _tempo;
            if (stage is { Engaged: true })
            {
                // Subtract the stretcher's group delay: the audio leaving the deck
                // is that much older than the frames we have counted.
                p -= stage.LatencyFrames / (double)_rate;
            }
            return Math.Clamp(p, 0, Math.Max(0, _durationSeconds));
        }
    }

    /// <summary>
    /// The raw media clock: how much of the file has been consumed, with nothing
    /// subtracted. Use this for cueing, not <see cref="PositionSeconds"/>.
    ///
    /// <para><see cref="PositionSeconds"/> is the <i>audible</i> position and is
    /// deliberately late: it drops the stretcher's group delay (which changes with
    /// the tempo ratio), and <c>AudioEngine.AudibleSeconds</c> drops the main bus's
    /// <c>OutputDelayMs</c> on top of that. Both are properties of the output path,
    /// not of the media. A cue fired from the audible clock would therefore drift
    /// as the tempo moves and land late by the bus delay — a lighting or lyric cue
    /// keyed to bar 32 would fire after bar 32. A cue must be keyed to media
    /// consumption, which is what this readout reports, and which is stable across
    /// tempo, device and delay changes.</para>
    /// </summary>
    public double MediaPositionSeconds =>
        Math.Clamp(Position.SourceSeconds, 0, Math.Max(0, _durationSeconds));

    /// <summary>Current tempo ratio (1.0 = original).</summary>
    public double TempoRatio => _splitActive ? (_splitKaraoke?.Ratio ?? _tempoRequested) : _tempo.Ratio;

    /// <summary>
    /// Karaoke split render mode. When true (and a karaoke stem is loaded) the
    /// engine reads <see cref="ReadKaraoke"/> and <see cref="ReadOriginal"/>
    /// instead of <see cref="Read"/>: each stem gets its own stretcher with the
    /// same ratio and phase so they can be routed to different buses, while the
    /// playhead is advanced exactly once per block.
    ///
    /// <para>With this false the deck behaves exactly as it always has: one
    /// stretcher over the summed stems, one read per block.</para>
    /// </summary>
    public bool KaraokeSplit
    {
        get => _splitRequested;
        set => _splitRequested = value;
    }

    /// <summary>True while the per-stem stretchers are the ones rendering (test/diagnostic hook).</summary>
    public bool IsSplitting => _splitActive;

    /// <summary>Engine frame index of the block being rendered; set by the mixer before reading.</summary>
    public long FrameCursor { get; set; }

    /// <summary>Per-frame gain from the transport (crossfader envelope).</summary>
    public IDeckGainSource? GainSource
    {
        get => _gainSource;
        set => _gainSource = value;
    }

    /// <summary>Fires on the render thread when the media reaches its end.</summary>
    public event Action<DeckSource>? Ended;

    /// <summary>Fires on the render thread when the deck fails (stretcher, device, unreadable file).</summary>
    public event Action<DeckSource, string>? Failed;

    // ------------------------------------------------------------------ public API

    /// <summary>
    /// Load a track. The file is opened and converted on a worker thread; the
    /// swap happens on the render thread so playback is never stalled by disk.
    /// <see cref="DurationSeconds"/> is published from the opened file, so it is
    /// valid when this task completes even if no block has rendered yet.
    /// </summary>
    public async Task LoadAsync(string primaryPath, string? karaokePath = null, double karaokeSyncOffsetMs = 0,
        double startSeconds = 0, bool playWhenReady = true, string? vocalsPath = null)
    {
        Commands.Post(() => _state = DeckState.Loading);
        TrackPath = primaryPath;
        KaraokePath = karaokePath;
        VocalsPath = vocalsPath;

        Prepared prepared;
        try
        {
            prepared = await Task.Run(() => Prepared.Open(primaryPath, karaokePath, vocalsPath, _rate, _channels, karaokeSyncOffsetMs))
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Error($"deck load failed: {System.IO.Path.GetFileName(primaryPath)}", ex);
            Commands.Post(() =>
            {
                _state = DeckState.Failed;
                _error = ex.Message;
            });
            throw;
        }

        _pendingStartSeconds = Math.Max(0, startSeconds);
        _startWhenReady = playWhenReady;

        // The file is open and its length known *here*, so publish the duration now
        // rather than only inside the posted Swap: a caller that has awaited this
        // task must never see 0 s for a file that loaded. Before this the duration
        // was render-thread state only, so a load that completed with no block
        // rendered in between (engine stopped, all outputs None, or a caller that
        // loads two decks and immediately schedules a transition) reported
        // DurationSeconds = 0 and every consumer treated the deck as empty — the
        // scheduler refused a perfectly valid hand-off for that reason. The reader
        // swap itself stays on the render thread; DurationSeconds is a reporting
        // field, not render state.
        _durationSeconds = prepared.DurationSeconds;

        Commands.Post(() => Swap(prepared));
    }

    /// <summary>Unload the deck (silence, then release the files on the render thread).</summary>
    public void Unload()
    {
        TrackPath = null;
        KaraokePath = null;
        VocalsPath = null;
        Commands.Post(() =>
        {
            _primary?.Dispose();
            _karaoke?.Dispose();
            _vocals?.Dispose();
            _primary = null;
            _karaoke = null;
            _vocals = null;
            FlushStages();
            Position.SetTrack(0);
            _durationSeconds = 0;
            // Gate ranges and loop points are media positions in the file that
            // is going away; the next track must not inherit either.
            _vocalGate = VocalGate.Empty;
            _gateFrame = 0;
            _blockGateGain = 1f;
            _loopEnabled = false;
            _loopStartSeconds = 0;
            _loopEndSeconds = 0;
            _state = DeckState.Empty;
            _error = null;
        });
    }

    public void Play() => Commands.Post(() =>
    {
        if (_primary == null) return;
        if (_state == DeckState.Ended) SeekInternal(0);
        _state = DeckState.Playing;
    });

    public void Pause() => Commands.Post(() =>
    {
        if (_state == DeckState.Playing) _state = DeckState.Paused;
    });

    public void Stop() => Commands.Post(() =>
    {
        if (_primary == null) return;
        SeekInternal(0);
        _state = DeckState.Loaded;
    });

    /// <summary>Seek to an absolute media position (seconds).</summary>
    public void Seek(double seconds) => Commands.Post(() => SeekInternal(seconds));

    /// <summary>Deck fader (0..1.2) — the mixer's own volume, separate from the crossfader.</summary>
    public void SetVolume(float volume) => _volume = Math.Clamp(volume, 0f, 1.2f);

    /// <summary>
    /// When true this deck's render excludes the crossfader (deck volume and duck
    /// still apply). The engine sets it on both decks and applies the crossfade at
    /// fan-out, so one read of the deck feeds both its program bus and a monitor
    /// tap that ignores the crossfader position. Off by default: the gain source
    /// does everything, which is the 2.1 behaviour.
    /// </summary>
    public bool PreFader { get; set; }

    /// <summary>Karaoke sub-stem gain (0 = backing only, 1 = original vocal).</summary>
    public void SetKaraokeGain(float gain) => _karaokeGain = Math.Clamp(gain, 0f, 1f);

    /// <summary>Vocals-only sub-stem gain (0 = that take is silent, 1 = full).</summary>
    public void SetVocalsGain(float gain) => _vocalsGain = Math.Clamp(gain, 0f, 1f);

    /// <summary>Temporary attenuation for ducking (soundboard, monitor dim).</summary>
    public void SetDuck(float duck) => _duck = Math.Clamp(duck, 0f, 1f);

    /// <summary>Change the tempo ratio (key-locked). 1.0 bypasses the stretcher.</summary>
    public void SetTempo(double ratio)
    {
        _tempoRequested = Math.Clamp(ratio, 0.5, 2.0);
        _tempo.SetRatio(_tempoRequested);
        // Both split stages take the same ratio in the same block, so they stay
        // sample-aligned through a tempo change instead of drifting apart.
        _splitKaraoke?.SetRatio(_tempoRequested);
        _splitOriginal?.SetRatio(_tempoRequested);
    }

    /// <summary>Karaoke sync offset in ms (±5 s); re-applied on the render thread.</summary>
    public void SetKaraokeSyncOffset(double milliseconds) => Commands.Post(() =>
    {
        _pendingSyncOffsetMs = milliseconds;
        _karaoke?.SetSyncOffset(milliseconds);
    });

    /// <summary>
    /// Switch which resident take is audible, as a gain ramp in engine frames.
    ///
    /// <para>Nothing is opened, seeked, flushed or disposed: all three readers stay
    /// resident and frame-locked, which is exactly what makes the switch gapless —
    /// a re-point of the readers would cut the stretcher's tail and click. The
    /// ramp uses <see cref="FaderEnvelope"/>, the crossfader's own machinery, so it
    /// is scheduled against the render thread's frame counter and cannot be starved
    /// by the UI. The playhead is untouched: the same frames are consumed whether
    /// one take or three are audible.</para>
    ///
    /// <para><paramref name="rampMs"/> ≤ 0 snaps, which is the right choice only
    /// when the deck is silent (load, seek, stop).</para>
    /// </summary>
    public void SetStemMode(StemKind kind, double rampMs) => Commands.Post(() =>
    {
        long frames = (long)Math.Round(Math.Max(0, rampMs) * _rate / 1000.0);
        RampStemWeights(kind, frames);
    });

    /// <summary>
    /// Mute the vocals stem inside the given media-time ranges (a karaoke track
    /// with no lead vocal between the lines). The ranges are sorted and merged
    /// here, on the caller's thread; the render thread only ever swaps the
    /// finished buffer in and evaluates it, so nothing on the audio path sorts
    /// or allocates. Each boundary gets a <see cref="VocalGateRampSeconds"/>
    /// linear ramp so the mute cannot click.
    /// </summary>
    public void SetVocalGate(IReadOnlyList<(double StartSec, double EndSec)> mutedRanges)
    {
        VocalGate gate = VocalGate.Normalise(mutedRanges);
        Commands.Post(() =>
        {
            // No clock seed here: _gateFrame tracks the vocals reader's media
            // position unconditionally (see SumProvider.Read), so it is already
            // on the right frame when a gate arrives. Seeding from
            // Position.SourceSeconds was wrong whenever the stretcher had
            // consumed the reader ahead of the output clock — every boundary
            // then landed late for the rest of the track.
            _vocalGate = gate;
        });
    }

    /// <summary>
    /// The gate's gain at a media position, as the deck currently holds it. Read
    /// only (diagnostics/tests): the installed gate lives on the render thread.
    /// </summary>
    internal float VocalGateGainAt(double seconds) =>
        System.Threading.Volatile.Read(ref _vocalGate).GainAt(seconds);

    /// <summary>
    /// Loop the media region [<paramref name="startSec"/>, <paramref name="endSec"/>).
    /// When enabled and the playhead passes the end, the next block starts at the
    /// start again and the deck does not report end of track at the wrap.
    /// </summary>
    public void SetLoop(double startSec, double endSec, bool enabled = true) => Commands.Post(() =>
    {
        double a = Math.Min(startSec, endSec);
        double b = Math.Max(startSec, endSec);

        // SeekInternal clamps to duration - 1 ms, so a loop start inside the
        // last 1 ms can never be reached: the deck wraps once per block forever
        // and Ended never fires. Refuse such a loop instead of enabling it.
        if (enabled && _durationSeconds > 0 && a >= _durationSeconds - 0.005)
        {
            _loopEnabled = false;
            return;
        }

        _loopStartSeconds = Math.Max(0, a);
        _loopEndSeconds = Math.Max(0, b);
        _loopEnabled = enabled && b - a > 0.001;
    });

    /// <summary>The gain vector a mode means: (primary, karaoke, vocals).</summary>
    private static (double Primary, double Karaoke, double Vocals) WeightsFor(StemKind kind) => kind switch
    {
        StemKind.Original => (1, 0, 0),
        StemKind.Karaoke => (0, 1, 0),
        StemKind.Vocals => (0, 0, 1),
        // Mix: both takes, the 1:0.5 balance the operator has always heard. The
        // sum is normalised in SumProvider (not here) because only the summer
        // knows whether the karaoke take is actually present: scaling the primary
        // weight would quieten every plain single-file track in the library.
        _ => (1, 1, 0),
    };

    private void RampStemWeights(StemKind kind, long frames)
    {
        long start = Position.OutputFrames;
        var (p, k, v) = WeightsFor(kind);
        _stemPrimary.Ramp(_stemPrimary.FaderAt(start), p, start, frames);
        _stemKaraoke.Ramp(_stemKaraoke.FaderAt(start), k, start, frames);
        _stemVocals.Ramp(_stemVocals.FaderAt(start), v, start, frames);
        _stemMode = (int)kind;
    }

    private void SnapStemWeights(StemKind kind)
    {
        var (p, k, v) = WeightsFor(kind);
        _stemPrimary.Snap(p, 0);
        _stemKaraoke.Snap(k, 0);
        _stemVocals.Snap(v, 0);
        _blockPrimary = (float)p;
        _blockKaraoke = (float)k;
        _blockVocals = (float)v;
        _stemMode = (int)kind;
    }

    /// <summary>
    /// One weight sample per block, taken at the block's first frame. The summer
    /// runs inside the stretcher, which asks for chunks of its own size, so this is
    /// the only point where "the gains for this block" is unambiguous. It is also
    /// how the karaoke gain has always reached the summer.
    /// </summary>
    private void SampleStemWeights()
    {
        long frame = Position.OutputFrames;
        _blockPrimary = (float)_stemPrimary.FaderAt(frame);
        _blockKaraoke = (float)_stemKaraoke.FaderAt(frame);
        _blockVocals = (float)_stemVocals.FaderAt(frame);
    }

    // ------------------------------------------------------------------ render thread

    public int Read(float[] buffer, int offset, int count)
    {
        Commands.Drain();

        if (_splitActive) ExitSplit();

        return ReadMix(buffer, offset, count);
    }

    /// <summary>
    /// Karaoke mode read: the karaoke stem only, through its own stretcher. The
    /// deck clock is advanced here and only here (once per block), which is what
    /// keeps <see cref="ReadOriginal"/> from doubling the playhead.
    /// </summary>
    public int ReadKaraoke(float[] buffer, int offset, int count)
    {
        Commands.Drain();

        if (!TryEnterSplit()) return ReadMix(buffer, offset, count);

        return ReadSplit(buffer, offset, count, karaoke: true, advance: true);
    }

    /// <summary>
    /// Karaoke mode read: the original stem only, through its own stretcher, with
    /// the same ratio and phase as <see cref="ReadKaraoke"/>. Does not advance the
    /// clock. Silence unless karaoke split mode is active.
    /// </summary>
    public int ReadOriginal(float[] buffer, int offset, int count)
    {
        if (!_splitActive)
        {
            Array.Clear(buffer, offset, count);
            return count;
        }

        return ReadSplit(buffer, offset, count, karaoke: false, advance: false);
    }

    /// <summary>
    /// Wrap at the loop end. The block that crossed the boundary plays out; the
    /// posted seek runs at the top of the next block, so no media is skipped and
    /// nothing extra is rendered. Returns true only at the actual loop boundary,
    /// so a loop end beyond the file still ends the deck normally.
    /// </summary>
    private bool HandleLoopBoundary()
    {
        if (!_loopEnabled || _loopEndSeconds <= _loopStartSeconds) return false;

        // A loop that ends at the file end must wrap before ReachedEnd's 5 ms
        // tolerance could report the track as finished; mid-track loops stay exact.
        double tolerance = _loopEndSeconds >= Position.DurationSeconds - 0.005 ? 0.005 : 0;
        if (Position.SourceSeconds < _loopEndSeconds - tolerance) return false;

        Commands.Post(_loopSeek);
        return true;
    }

    private int ReadMix(float[] buffer, int offset, int count)
    {
        if (_state != DeckState.Playing || _primary == null)
        {
            Array.Clear(buffer, offset, count);
            return count;
        }

        if (_tempo.Failure != null)
        {
            _state = DeckState.Failed;
            _error = _tempo.Failure.Message;
            Failed?.Invoke(this, _error);
            Array.Clear(buffer, offset, count);
            return count;
        }

        try
        {
            // One weight sample per block, before the stretcher pulls the sum.
            SampleStemWeights();

            int frames = count / _channels;

            // Detect the loop crossing *before* the block renders. The old path
            // let the crossing block play to its end, so up to a whole block
            // (10 ms) past _loopEnd was heard and the seek then started at the
            // top of the *next* block — a hard, late seam on every iteration.
            // Trim to the boundary, then wrap and render the rest of the block
            // from the loop start; the engine ignores a short read and would
            // otherwise leave stale audio in the tail.
            int headFrames = frames;
            bool wrapped = false;
            double ratio = _tempo.Ratio > 0 ? _tempo.Ratio : 1.0;
            if (_loopEnabled && _loopEndSeconds > _loopStartSeconds)
            {
                double sourceDelta = frames / (_rate * ratio);
                if (Position.SourceSeconds + sourceDelta >= _loopEndSeconds)
                {
                    double untilBoundary = _loopEndSeconds - Position.SourceSeconds;
                    headFrames = untilBoundary <= 0
                        ? 0
                        : (int)Math.Clamp(Math.Ceiling(untilBoundary * _rate * ratio), 1, frames);
                    wrapped = true;
                }
            }

            // DeckPosition.Advance takes the *inverse* rate (output frames per
            // media second). The stretcher's Tempo is the opposite: media consumed
            // per output second (0.92 = slower, 1 s of output eats 0.92 s of file).
            // Handing it the ratio directly over-advanced the clock by 1/ratio:
            // 3.0 s of output at 0.92x reported 3.0/0.92 = 3.261 s where the audio
            // had consumed exactly 2.760 s. That clock is the UI playhead, the
            // waveform cursor and end-of-track detection, so the deck ran ahead of
            // its own sound and ended early.
            double advanceRatio = _tempo.Ratio > 0 ? 1.0 / _tempo.Ratio : 1.0;

            if (headFrames > 0)
            {
                int headSamples = headFrames * _channels;
                _tempo.Read(buffer, offset, headSamples);
                Position.Advance(headFrames, advanceRatio);
            }

            if (wrapped)
            {
                SeekInternal(_loopStartSeconds);

                int tailFrames = frames - headFrames;
                if (tailFrames > 0)
                {
                    int tailSamples = tailFrames * _channels;
                    _tempo.Read(buffer, offset + headFrames * _channels, tailSamples);
                    Position.Advance(tailFrames, advanceRatio);
                }
            }
            else if (Position.ReachedEnd())
            {
                _state = DeckState.Ended;
                Ended?.Invoke(this);
                // Keep emitting the tail of this block; the next block is silence.
            }

            ApplyGain(buffer, offset, frames);
        }
        catch (Exception ex)
        {
            Log.Error("deck render failed", ex);
            _state = DeckState.Failed;
            _error = ex.Message;
            Failed?.Invoke(this, _error);
            Array.Clear(buffer, offset, count);
        }

        return count;
    }

    /// <summary>
    /// Enter split mode on the render thread. Both stages are flushed and given
    /// the same ratio so their first reads start at the same media frame; the
    /// mix stretcher is flushed too so leaving split mode cannot resume with stale
    /// history. Called only from <see cref="ReadKaraoke"/>.
    /// </summary>
    private bool TryEnterSplit()
    {
        if (!_splitRequested || _karaoke == null || _primary == null) return false;
        if (_splitActive) return true;

        _splitKaraoke ??= new TempoStage(new StemOnlyProvider(this, karaoke: true), TempoLatencyTable.Measured);
        _splitOriginal ??= new TempoStage(new StemOnlyProvider(this, karaoke: false), TempoLatencyTable.Measured);

        _splitKaraoke.SetRatio(_tempoRequested);
        _splitOriginal.SetRatio(_tempoRequested);
        _splitKaraoke.RequestFlush();
        _splitOriginal.RequestFlush();
        _tempo.RequestFlush();

        _splitActive = true;
        return true;
    }

    /// <summary>Leave split mode (back to the summed, single-stretcher path).</summary>
    private void ExitSplit()
    {
        _splitActive = false;
        FlushStages();

        // Split mode only reads the primary and karaoke readers, so the vocals
        // reader has been standing still while the playhead moved. Re-seat it on the
        // current media frame before the summer includes it again, or the first
        // switch to Vocals after a split would jump backwards by the split's length.
        if (_vocals != null) _vocals.Seek(TimeSpan.FromSeconds(Position.SourceSeconds));
        _gateFrame = (long)Math.Round(Position.SourceSeconds * _rate);
    }

    /// <summary>
    /// One stem through its own stretcher. Only <paramref name="advance"/> (the
    /// karaoke read) moves <see cref="Position"/>: two advances per block would
    /// run the deck clock at 2x and end every track early.
    /// </summary>
    private int ReadSplit(float[] buffer, int offset, int count, bool karaoke, bool advance)
    {
        var stage = karaoke ? _splitKaraoke! : _splitOriginal!;

        if (_state != DeckState.Playing || _primary == null)
        {
            Array.Clear(buffer, offset, count);
            return count;
        }

        if (stage.Failure != null)
        {
            _state = DeckState.Failed;
            _error = stage.Failure.Message;
            Failed?.Invoke(this, _error);
            Array.Clear(buffer, offset, count);
            return count;
        }

        try
        {
            stage.Read(buffer, offset, count);

            int frames = count / _channels;
            ApplyGain(buffer, offset, frames);

            if (advance)
            {
                Position.Advance(frames, stage.Ratio > 0 ? 1.0 / stage.Ratio : 1.0);

                if (!HandleLoopBoundary() && Position.ReachedEnd())
                {
                    _state = DeckState.Ended;
                    Ended?.Invoke(this);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error("deck render failed", ex);
            _state = DeckState.Failed;
            _error = ex.Message;
            Failed?.Invoke(this, _error);
            Array.Clear(buffer, offset, count);
        }

        return count;
    }

    /// <summary>Flush every stretcher so the next read starts from a clean line.</summary>
    private void FlushStages()
    {
        _tempo.RequestFlush();
        _splitKaraoke?.RequestFlush();
        _splitOriginal?.RequestFlush();
    }

    private void ApplyGain(float[] buffer, int offset, int frames)
    {
        // Karaoke and vocals gains are smoothed over ~5 ms so dragging either slider
        // cannot click. The sum consumes the smoothed value on the next block, which
        // is the same lag the karaoke knob has always had.
        float target = _karaokeGain;
        float step = Math.Abs(target - _karaokeSmooth) < 1e-4f
            ? 0f
            : 1f / Math.Max(1f, 0.005f * _rate);

        float vocalsTarget = _vocalsGain;
        float vocalsStep = Math.Abs(vocalsTarget - _vocalsSmooth) < 1e-4f
            ? 0f
            : 1f / Math.Max(1f, 0.005f * _rate);

        for (int f = 0; f < frames; f++)
        {
            if (_karaokeSmooth < target) _karaokeSmooth = Math.Min(target, _karaokeSmooth + step);
            else if (_karaokeSmooth > target) _karaokeSmooth = Math.Max(target, _karaokeSmooth - step);

            if (_vocalsSmooth < vocalsTarget) _vocalsSmooth = Math.Min(vocalsTarget, _vocalsSmooth + vocalsStep);
            else if (_vocalsSmooth > vocalsTarget) _vocalsSmooth = Math.Max(vocalsTarget, _vocalsSmooth - vocalsStep);

            float gain = _gainSource == null
                ? _volume
                : (PreFader ? _gainSource.BaseGainAt(FrameCursor + f) : _gainSource.GainAt(FrameCursor + f));
            int baseIdx = offset + f * _channels;
            for (int c = 0; c < _channels; c++) buffer[baseIdx + c] *= gain;
        }
    }

    private void SeekInternal(double seconds)
    {
        if (_primary == null) return;
        double clamped = Math.Clamp(seconds, 0, Math.Max(0, _durationSeconds - 0.001));
        _primary.Seek(TimeSpan.FromSeconds(clamped));
        if (_karaoke != null)
        {
            // Karaoke offset is relative to the primary; a negative offset trims
            // its head, so its seek target shifts by the same amount.
            double karaokeSeconds = clamped - _pendingSyncOffsetMs / 1000.0;
            _karaoke.Seek(TimeSpan.FromSeconds(Math.Max(0, karaokeSeconds)));
            _karaoke.SetSyncOffset(Math.Max(0, _pendingSyncOffsetMs));
        }

        // The vocals take has no offset of its own: it must land on the same media
        // frame as the primary, or switching to it mid-track would jump.
        _vocals?.Seek(TimeSpan.FromSeconds(clamped));

        FlushStages();
        Position.Seek(clamped);
        _gateFrame = (long)Math.Round(clamped * _rate);
    }

    private void Swap(Prepared prepared)
    {
        _primary?.Dispose();
        _karaoke?.Dispose();
        _vocals?.Dispose();

        _primary = prepared.Primary;
        _karaoke = prepared.Karaoke;
        _vocals = prepared.Vocals;
        _pendingSyncOffsetMs = prepared.SyncOffsetMs;
        _karaoke?.SetSyncOffset(Math.Max(0, prepared.SyncOffsetMs));

        _durationSeconds = prepared.DurationSeconds;
        Position.SetTrack(_durationSeconds);
        _gateFrame = 0;
        // Swap reuses this DeckSource for the next track. A gate or loop left
        // installed would mute the new song at the old song's timestamps and,
        // worse, wrap it at the old loop points forever (HandleLoopBoundary
        // returns true, so Ended never fires). Both are per-track state: clear.
        _vocalGate = VocalGate.Empty;
        _blockGateGain = 1f;
        _loopEnabled = false;
        _loopStartSeconds = 0;
        _loopEndSeconds = 0;
        // A new pair starts in the mode the operator already chose, at rest.
        SnapStemWeights(StemMode);
        FlushStages();
        _error = null;

        if (_pendingStartSeconds > 0) SeekInternal(_pendingStartSeconds);
        _state = _startWhenReady ? DeckState.Playing : DeckState.Loaded;
    }

    /// <summary>A file trio opened and normalised off the render thread.</summary>
    private sealed record Prepared(
        StemReader Primary,
        StemReader? Karaoke,
        StemReader? Vocals,
        double DurationSeconds,
        double SyncOffsetMs)
    {
        public static Prepared Open(string primaryPath, string? karaokePath, string? vocalsPath,
            int rate, int channels, double syncOffsetMs)
        {
            var primary = StemReader.Open(primaryPath, rate, channels);

            return new Prepared(
                primary,
                OpenOptional(karaokePath, rate, channels, "karaoke"),
                OpenOptional(vocalsPath, rate, channels, "vocals"),
                primary.DurationSeconds,
                syncOffsetMs);
        }

        /// <summary>A broken sub-stem must never stop the primary from playing.</summary>
        private static StemReader? OpenOptional(string? path, int rate, int channels, string what)
        {
            if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path)) return null;
            try
            {
                return StemReader.Open(path, rate, channels);
            }
            catch (Exception ex)
            {
                Log.Warn($"{what} stem failed to open ({path}): {ex.Message}");
                return null;
            }
        }
    }

    /// <summary>
    /// Sums the primary and karaoke stems into one provider for the stretcher.
    /// Deliberately hand-written instead of <c>MixingSampleProvider</c>: that type
    /// drops inputs on a zero read and re-adds them at a different position, which
    /// is exactly the phase discontinuity a beat-matched mix cannot tolerate.
    /// </summary>
    private sealed class SumProvider : ISampleProvider
    {
        private readonly DeckSource _deck;

        public SumProvider(DeckSource deck) => _deck = deck;

        public WaveFormat WaveFormat => _deck.WaveFormat;

        public int Read(float[] buffer, int offset, int count)
        {
            var primary = _deck._primary;
            if (primary == null)
            {
                Array.Clear(buffer, offset, count);
                return count;
            }

            Samples.ReadFull(primary, buffer, offset, count);

            // The mode weight gates the primary take (Original = 1, other takes = 0).
            // Scaling in place keeps this a single pass; skipping it when the weight
            // is 1 keeps the pre-modes path byte-identical.
            if (_deck._blockPrimary < 1f) ScaleInPlace(buffer, offset, count, _deck._blockPrimary);

            float karaokeGain = _deck._karaokeSmooth * _deck._blockKaraoke;
            var karaoke = _deck._karaoke;
            if (karaoke != null && karaokeGain > 0f && _deck._karaokeScratch.Length >= count)
            {
                Samples.ReadFull(karaoke, _deck._karaokeScratch, 0, count);
                Samples.AddScaled(buffer, offset, _deck._karaokeScratch, 0, count, karaokeGain);
            }

            float vocalsGain = _deck._vocalsSmooth * _deck._blockVocals;
            var vocals = _deck._vocals;
            VocalGate gate = System.Threading.Volatile.Read(ref _deck._vocalGate);
            bool gateActive = gate.HasRanges && vocals != null && _deck._vocalsScratch.Length >= count;
            if (!gate.HasRanges) _deck._blockGateGain = 1f;
            if (gateActive)
            {
                // Always pull the vocals take while a gate is installed, even at
                // zero gain: skipping the read would let its reader fall behind the
                // playhead and jump when the gate opened again.
                Samples.ReadFull(vocals!, _deck._vocalsScratch, 0, count);

                int frames = count / _deck._channels;
                double seconds = (double)_deck._gateFrame / _deck._rate;
                double perSample = 1.0 / _deck._rate;
                float gain = 1f;
                for (int f = 0; f < frames; f++)
                {
                    gain = gate.GainAt(seconds);
                    int idx = f * _deck._channels;
                    for (int c = 0; c < _deck._channels; c++)
                        _deck._vocalsScratch[idx + c] *= gain;
                    seconds += perSample;
                }

                _deck._gateFrame += frames;
                _deck._blockGateGain = gain;

                if (vocalsGain > 0f)
                    Samples.AddScaled(buffer, offset, _deck._vocalsScratch, 0, count, vocalsGain);
            }
            else if (vocals != null && vocalsGain > 0f && _deck._vocalsScratch.Length >= count)
            {
                Samples.ReadFull(vocals, _deck._vocalsScratch, 0, count);
                Samples.AddScaled(buffer, offset, _deck._vocalsScratch, 0, count, vocalsGain);
                // Advance even without a gate installed: the clock must be the
                // reader's media position at all times, not only while a gate
                // exists, or installing one mid-track starts from a stale frame
                // (and drifts by the stretcher's lead when it is engaged).
                _deck._gateFrame += count / _deck._channels;
            }

            // Unity-gain sum. Mix mode adds the original (weight 1) and the karaoke
            // take (weight 1 × the 0.5 karaoke gain), so two equally loud takes
            // reached 1.5 and hit SoftLimit's 0.707 knee on every loud passage -
            // clipping-loud and never the intent. Normalising by the sum of the
            // gains that are actually present keeps the 1:0.5 balance exactly as
            // the operator hears it, and leaves a single-take file (the whole
            // library) at unity instead of 0.67.
            float mixTotal = _deck._blockPrimary;
            if (karaoke != null) mixTotal += karaokeGain;
            if (vocals != null) mixTotal += vocalsGain;
            if (mixTotal > 1f) ScaleInPlace(buffer, offset, count, 1f / mixTotal);

            return count;
        }

        private static void ScaleInPlace(float[] buffer, int offset, int count, float gain)
        {
            for (int i = 0; i < count; i++) buffer[offset + i] *= gain;
        }
    }

    /// <summary>
    /// One stem for a split-render stretcher. Reads only the primary or only the
    /// karaoke reader, zeros when it is missing (never a short read: the stretcher
    /// treats that as the end of the input).
    /// </summary>
    private sealed class StemOnlyProvider : ISampleProvider
    {
        private readonly DeckSource _deck;
        private readonly bool _karaoke;

        public StemOnlyProvider(DeckSource deck, bool karaoke)
        {
            _deck = deck;
            _karaoke = karaoke;
        }

        public WaveFormat WaveFormat => _deck.WaveFormat;

        public int Read(float[] buffer, int offset, int count)
        {
            var reader = _karaoke ? _deck._karaoke : _deck._primary;
            if (reader == null)
            {
                Array.Clear(buffer, offset, count);
                return count;
            }

            Samples.ReadFull(reader, buffer, offset, count);
            return count;
        }
    }

    /// <summary>
    /// Run any queued render-thread commands now. Shutdown only: the render thread
    /// is stopped by then, so a posted <see cref="Unload"/> would otherwise never
    /// run and its readers (and file handles) would live until GC.
    /// </summary>
    internal void DrainCommands() => Commands.Drain();

    public void Dispose() => Unload();
}

/// <summary>
/// An immutable, sorted, merged set of media-time ranges where the vocals stem is
/// muted. Built once on the posting thread (<see cref="Normalise"/>) and shared
/// with the render thread by reference, so the audio path only ever evaluates it.
/// </summary>
internal sealed class VocalGate
{
    /// <summary>No ranges: the gate is fully open.</summary>
    public static readonly VocalGate Empty = new(Array.Empty<double>());

    // Packed [start0, end0, start1, end1, ...] in seconds, ascending and disjoint.
    private readonly double[] _edges;

    private VocalGate(double[] edges) => _edges = edges;

    public bool HasRanges => _edges.Length > 0;

    /// <summary>
    /// Sort and merge the caller's ranges. Overlaps become one range, reversed
    /// input is accepted, and ranges no longer than the de-click ramp are dropped
    /// (they cannot be faded without eating the whole range).
    /// </summary>
    public static VocalGate Normalise(IReadOnlyList<(double StartSec, double EndSec)> ranges)
    {
        if (ranges == null || ranges.Count == 0) return Empty;

        var sorted = new List<(double Start, double End)>(ranges.Count);
        for (int i = 0; i < ranges.Count; i++)
        {
            double s = Math.Max(0, Math.Min(ranges[i].StartSec, ranges[i].EndSec));
            double e = Math.Max(ranges[i].StartSec, ranges[i].EndSec);
            if (e - s <= DeckSource.VocalGateRampSeconds) continue;
            sorted.Add((s, e));
        }

        if (sorted.Count == 0) return Empty;
        sorted.Sort((a, b) => a.Start.CompareTo(b.Start));

        var packed = new List<double>(sorted.Count * 2);
        double start = sorted[0].Start;
        double end = sorted[0].End;
        for (int i = 1; i < sorted.Count; i++)
        {
            // Merge when the ranges touch *or* are closer than one de-click
            // ramp. Two ranges a few ms apart would otherwise keep separate
            // ramps whose half-ramp windows overlap: GainAt returns the first
            // range's tail, then `continue`s into the second range's down-ramp,
            // and the weight steps (the click the ramp exists to prevent).
            if (sorted[i].Start - DeckSource.VocalGateRampSeconds <= end)
            {
                if (sorted[i].End > end) end = sorted[i].End;
            }
            else
            {
                packed.Add(start);
                packed.Add(end);
                start = sorted[i].Start;
                end = sorted[i].End;
            }
        }

        packed.Add(start);
        packed.Add(end);
        return new VocalGate(packed.ToArray());
    }

    /// <summary>
    /// Gain for a media position: 1 outside every range, 0 well inside one, and a
    /// linear <see cref="DeckSource.VocalGateRampSeconds"/> ramp centred on each
    /// boundary (half the ramp lies inside the range, half outside).
    /// </summary>
    public float GainAt(double seconds)
    {
        double half = DeckSource.VocalGateRampSeconds * 0.5;
        for (int i = 0; i < _edges.Length; i += 2)
        {
            double s = _edges[i];
            double e = _edges[i + 1];

            if (seconds <= s - half) return 1f;
            if (seconds >= e + half) continue; // before the next range (sorted)

            double down = (s + half - seconds) / (2 * half); // 1 -> 0 across the start
            double up = (seconds - (e - half)) / (2 * half); // 0 -> 1 across the end
            return (float)Math.Clamp(Math.Max(down, up), 0, 1);
        }

        return 1f;
    }
}
