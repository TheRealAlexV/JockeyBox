using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JockeyBox.Audio;
using JockeyBox.Audio.Graph;
using JockeyBox.Settings;
using JockeyBox.Tools;

namespace JockeyBox.Views.Studio;

/// <summary>
/// The Studio's own audio rig: a private <see cref="AudioEngine"/> and one
/// <see cref="DeckChannel"/> bound to its deck A, exactly the pair the mixer uses.
/// Nothing here is a second playback path — the preview is a deck read, the gate is
/// <see cref="DeckSource.SetVocalGate"/> and the region loop is
/// <see cref="DeckSource.SetLoop"/>, all reached through the same channel wrappers.
///
/// <para>The rig is separate so the Studio can audition a track that is not loaded
/// in either deck, and it is disposed with the window: closing the Studio must
/// never leave a device session open behind the mixer.</para>
/// </summary>
internal sealed class StudioAudioHost : IDisposable
{
    private readonly AppSettings _settings;
    private readonly AudioEngine _engine = new();
    private readonly DeckChannel _channel;
    private int _disposed;
    private bool _offlineTest;

    public StudioAudioHost(AppSettings settings)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));

        _channel = new DeckChannel("Karaoke Studio", new DeviceService());
        _channel.Bind(_engine, _engine.DeckA, isDeckA: true, ready: Task.CompletedTask);
    }

    /// <summary>True once the engine opened at least one output for the preview.</summary>
    public bool OutputAvailable { get; private set; }

    /// <summary>Why the preview is silent, when it is.</summary>
    public string OutputStatus { get; private set; } = "preview not started";

    public bool IsLoaded => _channel.IsLoaded;

    public TimeSpan Position => _channel.Position;

    public TimeSpan Duration => _channel.Duration;

    public double DurationSeconds => _channel.Duration.TotalSeconds;

    public TransportState State => _channel.State;

    /// <summary>
    /// Open the preview: the vocal stem is the only resident take that is audible,
    /// so the operator hears exactly what the gate cuts. The backing/original is
    /// still loaded as the deck's primary file, which keeps the deck's clock and
    /// duration honest and is what the render re-mixes against.
    /// </summary>
    public async Task OpenAsync(string backingPath, string? vocalsPath,
        IReadOnlyList<(TimeSpan Start, TimeSpan End)>? gate = null,
        CancellationToken ct = default)
    {
        // The Studio is an audition: it must never be heard through the house PA.
        // Monitor wins when configured; otherwise the main output is the only
        // audible option and the status line says so.
        string? monitor = _settings.MonitorOutputDeviceId;
        bool useMonitor = !string.IsNullOrWhiteSpace(monitor);
        string? device = useMonitor ? monitor : _settings.MainOutputDeviceId;
        string which = useMonitor ? "monitor" : "main";

        if (_offlineTest)
        {
            OutputAvailable = true;
            OutputStatus = "offline (test)";
        }
        else if (string.IsNullOrWhiteSpace(device))
        {
            OutputStatus = useMonitor
                ? "monitor output not configured and no main output device; preview is silent"
                : "no main output device configured; preview is silent";
            Log.Warn("studio preview: no output device in settings");
        }
        else
        {
            try
            {
                await _engine.SetRouteAsync(new AudioRoute(DeckADeviceId: device)).ConfigureAwait(true);
                _engine.Start();
            }
            catch (Exception ex)
            {
                Log.Error($"studio preview: could not open the {which} output", ex);
            }

            OutputAvailable = _engine.IsRunning;
            OutputStatus = OutputAvailable
                ? $"{which} output · {_engine.DescribeOutputs()}"
                : $"{which} output did not open; preview is silent";
        }

        _channel.SetOutputAvailable(OutputAvailable);
        _engine.DeckAVolume = 1f;

        ct.ThrowIfCancellationRequested();
        // Await the load: the deck posts its reader swap when the decode finishes,
        // and Swap() clears any gate already installed. Returning before that
        // would let the caller's gate land first and be wiped.
        await _channel.LoadAsync(backingPath, karaokePath: null, vocalsPath: vocalsPath).ConfigureAwait(true);
        _channel.SetStemMode(StemKind.Vocals, rampMs: 0);
        _engine.DeckA.SetVocalsGain(1f);

        // Queued after the swap by construction (the load above completed and
        // posted it), never back to back with it and hoping for the best.
        _channel.SetVocalGate(gate ?? Array.Empty<(TimeSpan, TimeSpan)>());
    }

    /// <summary>Test seam: pretend an output exists so the load path runs headless.</summary>
    internal void UseOfflineOutputForTest() => _offlineTest = true;

    /// <summary>Test seam: the gate the deck reports at a media position.</summary>
    internal float PreviewGateGainAt(double seconds) => _engine.DeckA.VocalGateGainAt(seconds);

    /// <summary>Test seam: drain the deck's command queue (a render read does this).</summary>
    internal void PumpPreviewForTest()
    {
        var buffer = new float[AudioEngine.BlockFrames * AudioEngine.Channels];
        _engine.DeckA.Read(buffer, 0, buffer.Length);
    }

    public void Play() => _channel.Play();

    public void Pause() => _channel.Pause();

    public void Seek(TimeSpan position) => _channel.Seek(position);

    /// <summary>Loop a media region; the deck wraps there and does not report end of track.</summary>
    public void SetLoop(TimeSpan start, TimeSpan end) => _channel.SetLoop(start, end);

    public void ClearLoop() => _channel.ClearLoop();

    /// <summary>The gate, in media time: vocals are muted inside exactly these ranges.</summary>
    public void SetGate(IReadOnlyList<(TimeSpan Start, TimeSpan End)> mutedRanges) =>
        _channel.SetVocalGate(mutedRanges);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        try { _channel.Dispose(); } catch (Exception ex) { Log.Warn($"studio: deck close failed: {ex.Message}"); }
        try { _engine.Dispose(); } catch (Exception ex) { Log.Warn($"studio: engine close failed: {ex.Message}"); }
    }
}

/// <summary>One request to render the gated mix.</summary>
internal sealed record StudioRenderRequest(
    string SourcePath,
    string BackingPath,
    string VocalsPath,
    IReadOnlyList<StudioRangeItem> Ranges,
    string Title,
    long TrackId,
    Action<JockeyBox.Data.KaraokeAsset> SetAsset);

/// <summary>What a render produced: the file, its provenance, and the measured level move.</summary>
internal sealed record StudioRenderResult(
    bool Ok,
    string Message,
    string? Path,
    RmsDelta Delta,
    string SettingsJson,
    long DurationMs,
    string? Error)
{
    /// <summary>The operator-facing line: file, ranges and the RMS delta.</summary>
    public string Summary => Ok
        ? $"{Path} — {Delta.Describe()}"
        : Error ?? Message;
}

/// <summary>
/// Renders a gated mix off the same graph the preview uses, measures what the gate
/// actually did, and registers the file in the asset manifest.
///
/// <para><b>Why two offline passes.</b> The gate's effect inside a range is a small
/// RMS move (a vocal is one layer of a mix), so the render measures it instead of
/// claiming it: one pass with the gate, one with it open, and the delta between the
/// two inside the marked ranges is the number the operator sees. Both passes run
/// through <c>AudioEngine</c>'s offline loop, so they are the real summer and the
/// real 5 ms gate ramps, not a re-implementation.</para>
/// </summary>
internal static class StudioRenderer
{
    /// <summary>The model id recorded on every Studio render.</summary>
    public const string Model = "studio-gate/v1";

    /// <summary>
    /// Test seam: replaces the ffmpeg encode step so the render path (passes,
    /// math, manifest row) can be asserted without an external encoder.
    /// </summary>
    internal static Func<float[], string, CancellationToken, Task>? EncoderOverride { get; set; }

    public static async Task<StudioRenderResult> RenderAsync(
        StudioRenderRequest request,
        IProgress<(double Percent, string Stage)>? progress,
        CancellationToken ct)
    {
        var ranges = request.Ranges ?? Array.Empty<StudioRangeItem>();
        string settingsJson = StudioRanges.ToSettingsJson(ranges);
        var gate = StudioRanges.Gate(ranges);

        if (gate.Count == 0)
            return Fail("Mark at least one range and switch it on before rendering.", settingsJson);

        if (!File.Exists(request.VocalsPath))
            return Fail($"The vocal stem is missing: {request.VocalsPath}", settingsJson);

        if (!File.Exists(request.BackingPath))
            return Fail($"The backing file is missing: {request.BackingPath}", settingsJson);

        // A vocals-only track resolves its backing to the original song (no
        // instrumental stem exists). Rendering that would mix the gated vocal
        // against a bed that already contains it: the file keeps the vocals,
        // doubled, and registers as ready. Refuse instead of shipping silence.
        if (SameFile(request.BackingPath, request.SourcePath))
            return Fail("This track has no instrumental stem — its backing is the original song, " +
                        "so a gated render would keep the vocals. Render an instrumental stem first.", settingsJson);

        double seconds;
        try
        {
            seconds = MediaDuration(request.VocalsPath);
        }
        catch (Exception ex)
        {
            return Fail($"Could not read the vocal stem: {ex.Message}", settingsJson);
        }

        if (seconds <= 0.5)
            return Fail("The vocal stem is too short to render.", settingsJson);

        var rangesSeconds = gate.Select(r => (r.Start, r.End)).ToList();

        // Provenance is taken before the passes, and for both stems: the vocals
        // hash alone could not detect a backing that changed underneath a render.
        string backingHash = TryHash(request.BackingPath);
        string vocalsHash = TryHash(request.VocalsPath);
        settingsJson = StudioRanges.ToSettingsJson(ranges, (backingHash, vocalsHash));

        float[] gated;
        float[] open;
        try
        {
            // Three offline passes, all through the deck's own readers:
            //   bed    - the backing/instrumental take alone (StemKind.Original)
            //   vocals - the vocal stem alone (StemKind.Vocals; the only mode the
            //            summer gives the vocals lane a weight in)
            //   gated  - the same vocals pass with DeckSource.SetVocalGate on
            // The two mixes are bed+vocals, so the reported delta is the mix-level
            // move the operator will hear, not a stem-level one.
            progress?.Report((4, "rendering backing bed"));
            float[] bed = await Task.Run(() => RenderOffline(bed: request.BackingPath, vocals: null,
                    StemKind.Original, Array.Empty<(double, double)>(), seconds, ct, p =>
                    progress?.Report((4 + p * 20, "rendering backing bed"))), ct).ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();
            progress?.Report((24, "rendering vocals for the measurement"));
            float[] vocalsOpen = await Task.Run(() => RenderOffline(bed: request.BackingPath,
                    vocals: request.VocalsPath, StemKind.Vocals, Array.Empty<(double, double)>(), seconds, ct,
                    p => progress?.Report((24 + p * 20, "rendering vocals for the measurement"))), ct)
                .ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();
            progress?.Report((44, "rendering gated vocals"));
            float[] vocalsGated = await Task.Run(() => RenderOffline(bed: request.BackingPath,
                    vocals: request.VocalsPath, StemKind.Vocals, rangesSeconds, seconds, ct,
                    p => progress?.Report((44 + p * 20, "rendering gated vocals"))), ct)
                .ConfigureAwait(false);

            gated = StudioRenderMath.Sum(bed, vocalsGated);
            open = StudioRenderMath.Sum(bed, vocalsOpen);
            // Two near-full-scale stems summed as float can exceed ±1 and libmp3lame
            // hard-clips on encode. Shape before measuring so the reported delta
            // describes the file that is actually written.
            Samples.SoftLimit(gated, 0, gated.Length);
            Samples.SoftLimit(open, 0, open.Length);
            var bedRms = StudioRenderMath.Rms(bed, AudioEngine.Channels, AudioEngine.Rate, rangesSeconds);
            var vocRms = StudioRenderMath.Rms(vocalsOpen, AudioEngine.Channels, AudioEngine.Rate, rangesSeconds);
            var gatedVocRms = StudioRenderMath.Rms(vocalsGated, AudioEngine.Channels, AudioEngine.Rate, rangesSeconds);
            Log.Info($"studio render levels: bed={bedRms.Db:0.0} dBFS vocals={vocRms.Db:0.0} dBFS " +
                     $"vocalsGated={gatedVocRms.Db:0.0} dBFS (gate cut {(vocRms.Db - gatedVocRms.Db):0.0} dB)");
            Log.Info($"studio render lengths: bed={bed.Length} vocalsOpen={vocalsOpen.Length} " +
                     $"vocalsGated={vocalsGated.Length} gated={gated.Length} open={open.Length} " +
                     $"rate={AudioEngine.Rate} ch={AudioEngine.Channels}");
        }
        catch (OperationCanceledException)
        {
            return Fail("Render cancelled.", settingsJson);
        }
        catch (Exception ex)
        {
            Log.Error("studio render failed", ex);
            return Fail($"Render failed: {ex.Message}", settingsJson);
        }

        var delta = StudioRenderMath.MeasureDelta(gated, open, AudioEngine.Channels, AudioEngine.Rate, rangesSeconds);
        progress?.Report((88, "encoding mp3"));

        string output = JockeyBox.Library.KaraokeNaming.GatedPathFor(request.SourcePath);
        if (string.IsNullOrWhiteSpace(output))
            return Fail("Could not derive the output path beside the source.", settingsJson);

        try
        {
            await (EncoderOverride ?? EncodeAsync)(gated, output, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return Fail($"Could not write the gated file: {ex.Message}", settingsJson);
        }

        long durationMs = (long)Math.Round(
            (double)gated.Length / AudioEngine.Channels / AudioEngine.Rate * 1000);

        try
        {
            request.SetAsset(new JockeyBox.Data.KaraokeAsset
            {
                TrackId = request.TrackId,
                Variant = JockeyBox.Library.AudioVariant.Gated,
                Path = output,
                OffsetMs = 0,
                AddedUtc = DateTime.UtcNow,
                Model = Model,
                // The column keeps its original meaning: the vocal stem's hash.
                // The backing stem's hash lives in settings_json next to it.
                SourceHash = vocalsHash,
                SettingsJson = settingsJson,
                Status = "ready",
                DurationMs = durationMs,
            });
        }
        catch (Exception ex)
        {
            Log.Error("studio: could not register the gated manifest row", ex);
            return Fail($"The file was written but the manifest row failed: {ex.Message}", settingsJson);
        }

        progress?.Report((100, "done"));
        Log.Info($"studio render: {output} · {StudioRanges.Describe(ranges)} · " +
                 $"gate={settingsJson} · {delta.Describe()}");
        return new StudioRenderResult(
            Ok: true,
            Message: $"Rendered {Path.GetFileName(output)} — {StudioRanges.Describe(ranges)}",
            Path: output,
            Delta: delta,
            SettingsJson: settingsJson,
            DurationMs: durationMs,
            Error: null);
    }

    private static StudioRenderResult Fail(string error, string settingsJson) =>
        new(false, error, null, default, settingsJson, 0, error);

    private static double MediaDuration(string path)
    {
        using var reader = new NAudio.Wave.AudioFileReader(path);
        return reader.TotalTime.TotalSeconds;
    }

    /// <summary>
    /// One offline pass through the deck: <paramref name="bed"/> as the primary
    /// reader, and the vocal stem in its own lane when given. Rendering at 1.0x
    /// bypasses the stretcher, so captured frame 0 is media second 0 and a marked
    /// range lands on the samples it names.
    ///
    /// <para><b>Why the vocals pass uses <see cref="StemKind.Vocals"/>.</b> The
    /// summer gives the vocals lane a weight only in that mode (Mix is
    /// primary+karaoke, 1:0.5), so a gate can only be heard — and therefore only
    /// be measured — on that lane. The full mix is composed from the two passes
    /// afterwards, which is what makes the reported delta a mix-level number.</para>
    /// </summary>
    private static float[] RenderOffline(string bed,
                                         string? vocals,
                                         StemKind mode,
                                         IReadOnlyList<(double Start, double End)> gate,
                                         double seconds,
                                         CancellationToken ct,
                                         Action<double>? progress)
    {
        using var engine = new AudioEngine();
        var deck = engine.DeckA;
        deck.SetTempo(1.0);

        deck.LoadAsync(bed, karaokePath: null, karaokeSyncOffsetMs: 0,
                startSeconds: 0, playWhenReady: false, vocalsPath: vocals)
            .GetAwaiter().GetResult();
        deck.SetStemMode(mode, rampMs: 0);
        deck.SetVocalsGain(1f);
        if (gate.Count > 0) deck.SetVocalGate(gate);
        deck.Play();

        // The reader knows the file's real length; the caller's estimate came from
        // one stem and can disagree by seconds on an MP3 with encoder padding. Take
        // the longer of the two so no audio is cut off the tail.
        double seconds2 = Math.Max(seconds, deck.DurationSeconds);
        var blocks = new List<float[]>((int)(seconds2 * AudioEngine.Rate / AudioEngine.BlockFrames) + 8);
        long totalFrames = Math.Max(1, (long)((seconds2 + 0.25) * AudioEngine.Rate));

        engine.StartOffline((buffer, count) =>
        {
            ct.ThrowIfCancellationRequested();
            int samples = count * AudioEngine.Channels;
            var copy = new float[samples];
            Array.Copy(buffer, copy, samples);
            blocks.Add(copy);

            long frames = (long)blocks.Count * AudioEngine.BlockFrames;
            if (progress is not null && frames % (AudioEngine.Rate * 10) < AudioEngine.BlockFrames)
                progress(Math.Clamp((double)frames / totalFrames, 0, 1));
        }, seconds2 + 0.25);

        var spin = new SpinWait();
        while (engine.IsRunning)
        {
            ct.ThrowIfCancellationRequested();
            spin.SpinOnce();
        }

        // The offline loop swallows its own exceptions (StopOnError) and leaves
        // _running false, so "it stopped" is not "it finished". A pass that died
        // mid-way is shorter than the requested length; encoding it would register
        // a truncated file as ready.
        ct.ThrowIfCancellationRequested();
        long capturedFrames = (long)blocks.Count * AudioEngine.BlockFrames;
        if (capturedFrames < totalFrames - AudioEngine.BlockFrames)
            throw new InvalidOperationException(
                $"offline render stopped early: captured {capturedFrames} of {totalFrames} frames");

        int length = blocks.Sum(b => b.Length);
        var output = new float[length];
        int at = 0;
        foreach (var block in blocks)
        {
            Array.Copy(block, 0, output, at, block.Length);
            at += block.Length;
        }

        return output;
    }

    /// <summary>Write the captured float mix as a temporary WAV, then let ffmpeg encode it.</summary>
    private static async Task EncodeAsync(float[] samples, string outputPath, CancellationToken ct)
    {
        string temp = Path.Combine(Path.GetTempPath(),
            $"jb-studio-{Guid.NewGuid():N}.wav");
        try
        {
            var format = NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(AudioEngine.Rate, AudioEngine.Channels);
            using (var writer = new NAudio.Wave.WaveFileWriter(temp, format))
            {
                var bytes = new byte[samples.Length * sizeof(float)];
                Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
                writer.Write(bytes, 0, bytes.Length);
            }

            var settings = AppSettings.Load();
            string? ffmpeg = ToolBootstrap.ResolveFfmpeg(settings);
            if (string.IsNullOrWhiteSpace(ffmpeg))
                throw new InvalidOperationException("ffmpeg was not found; it is needed to encode the gated MP3.");

            string? folder = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);

            var result = await Processes.RunAsync(ffmpeg,
                new[]
                {
                    "-y", "-hide_banner", "-loglevel", "error",
                    "-i", temp,
                    "-codec:a", "libmp3lame", "-q:a", "2",
                    outputPath,
                },
                timeoutSeconds: 600,
                cancellationToken: ct).ConfigureAwait(false);

            if (!result.Ok)
                throw new InvalidOperationException($"ffmpeg failed: {result.Tail()}");
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { /* temp file */ }
        }
    }

    private static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        var hash = System.Security.Cryptography.SHA256.HashData(stream);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string TryHash(string path)
    {
        try
        {
            return HashFile(path);
        }
        catch (Exception ex)
        {
            Log.Warn($"studio: could not hash {Path.GetFileName(path)}: {ex.Message}");
            return "";
        }
    }

    private static bool SameFile(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        try
        {
            return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }
    }
}
