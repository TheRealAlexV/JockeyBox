using System.IO;
using System.Security.Cryptography;
using System.Threading.Channels;
using JockeyBox.Activity;
using JockeyBox.Data;
using JockeyBox.Downloads;
using JockeyBox.Library;
using JockeyBox.Lyrics;
using JockeyBox.Metadata;
using JockeyBox.Separation;
using JockeyBox.Settings;
using JockeyBox.Tools;

namespace JockeyBox.Jobs;

/// <summary>
/// The durable song-preparation pipeline: a library track in, two stems, timed
/// lyric lines and a <c>karaoke_assets</c> manifest out. One song runs at a time
/// because the separator and its Python venv are single-tenant; every stage is
/// checkpointed before it starts and after it completes, so a crash or a
/// cancelled run resumes at the last good stage instead of redoing an hour of
/// GPU work.
///
/// <para><b>Stages</b>: <c>separate-lead</c> → <c>separate-backing</c> →
/// <c>fetch-lyrics</c> → <c>align</c> → <c>reconcile</c> → <c>write-assets</c>.
/// A stage that fails stops the pipeline with state <c>failed</c> and the typed
/// reason in <see cref="SongJob.Error"/>; the row is left intact so a retry
/// starts over from the checkpoint, not from scratch.</para>
/// </summary>
public sealed class SongJobService : IDisposable
{
    public const string StageSeparateLead = "separate-lead";
    public const string StageSeparateBacking = "separate-backing";
    public const string StageFetchLyrics = "fetch-lyrics";
    public const string StageAlign = "align";
    public const string StageReconcile = "reconcile";
    public const string StageWriteAssets = "write-assets";

    /// <summary>The exact order the pipeline runs; a skipped stage still sits in its slot.</summary>
    public static IReadOnlyList<string> StageOrder { get; } = new[]
    {
        StageSeparateLead, StageSeparateBacking, StageFetchLyrics,
        StageAlign, StageReconcile, StageWriteAssets,
    };

    private readonly SongJobStore _store;
    private readonly TrackRepository _tracks;
    private readonly Func<string, TrackRecord?> _resolveTrack;
    private readonly KaraokeAssetRepository _assets;
    private readonly TrackMetadataStore _metadata;
    private readonly SeparationEngine _engine;
    private LyricsService? _lyrics;
    private readonly AppSettings _settings;
    private readonly MmsAlignmentService _aligner;
    private readonly ActivityFeed _activity;

    private readonly Channel<string> _queue = Channel.CreateBounded<string>(
        new BoundedChannelOptions(32) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly Dictionary<string, CancellationTokenSource> _cancels = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ActivityRow> _rows = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task _worker;

    public SongJobService(
        JockeyBoxDatabase db,
        Func<string, TrackRecord?> resolveTrack,
        KaraokeAssetRepository assets,
        TrackMetadataStore metadata,
        AppSettings settings,
        SeparationEngine? engine = null,
        LyricsService? lyrics = null,
        MmsAlignmentService? aligner = null,
        ActivityFeed? activity = null)
    {
        _store = new SongJobStore(db);
        _tracks = new TrackRepository(db);
        _resolveTrack = resolveTrack;
        _assets = assets;
        _metadata = metadata;
        _engine = engine ?? new SeparationEngine(settings);
        _settings = settings;
        _lyrics = lyrics;
        _aligner = aligner ?? new MmsAlignmentService();
        _activity = activity ?? ActivityFeed.Shared;
        _worker = Task.Run(WorkerLoopAsync);
    }

    /// <summary>The durable store, exposed so the API can page over history.</summary>
    public SongJobStore Store => _store;

    /// <summary>Test seam: wire a stage without the real engine or sidecar. Null in production.</summary>
    internal Func<string, string, KaraokeStemMode, CancellationToken, Task<string>>? SeparateOverride { get; set; }

    internal Func<TrackEntry, CancellationToken, Task<IReadOnlyList<LyricsDocument>>>? FetchLyricsOverride { get; set; }

    internal Func<string, IReadOnlyList<string>, CancellationToken, Task<MmsAlignResult>>? AlignOverride { get; set; }

    /// <summary>Fires when a stage actually does work (a skipped stage does not fire).</summary>
    internal Action<string>? StageStarting { get; set; }

    /// <summary>Queue one track for preparation and return the durable job id.</summary>
    public string Enqueue(string trackKey)
    {
        var job = _store.Create(trackKey);

        lock (_gate)
        {
            if (!_cancels.ContainsKey(job.Id))
                _cancels[job.Id] = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        }

        StartActivityRow(job);

        if (!_queue.Writer.TryWrite(job.Id))
            Log.Warn($"song job {job.Id}: queue full; it stays queued and resumes at boot");
        return job.Id;
    }

    /// <summary>Request cancellation. The current stage finishes before the job stops.</summary>
    public bool Cancel(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        lock (_gate)
        {
            if (_cancels.TryGetValue(id, out var cts))
            {
                cts.Cancel();
                return true;
            }
        }

        var job = _store.Get(id);
        if (job is null) return false;

        // A row from a previous process has no live token: mark it cancelled now.
        if (job.State is "queued" or "running" or "interrupted")
        {
            _store.Update(id, new SongJobPatch { State = "cancelled", Detail = "cancelled" });
            return true;
        }
        return false;
    }

    /// <summary>
    /// Turn stale <c>running</c> rows into <c>interrupted</c> and queue every
    /// unfinished job so each resumes from its last checkpoint.
    /// </summary>
    public void ResumeOnBoot()
    {
        var interrupted = _store.MarkInterrupted();
        if (interrupted > 0)
            Log.Info($"song jobs: {interrupted} interrupted at boot");

        foreach (var job in _store.ListActive())
        {
            lock (_gate)
            {
                if (!_cancels.ContainsKey(job.Id))
                    _cancels[job.Id] = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
            }
            _queue.Writer.TryWrite(job.Id);
        }
    }

    public IReadOnlyList<SongJob> ListActive() => _store.ListActive();

    /// <summary>
    /// Counts for the unauthenticated <c>GET /health</c> surface: active jobs,
    /// library rows, and the schema the store was opened with. Counts only - no
    /// track keys, paths or titles.
    /// </summary>
    public (int Jobs, int Tracks, int Schema) Health() =>
        (_store.ListActive().Count, _tracks.Count(), JockeyBoxDatabase.SchemaVersion);

    public SongJob? Get(string id) => _store.Get(id);

    private async Task WorkerLoopAsync()
    {
        try
        {
            await foreach (var id in _queue.Reader.ReadAllAsync(_shutdown.Token))
            {
                await ProcessAsync(id);
            }
        }
        catch (OperationCanceledException) { /* shutting down */ }
    }

    private async Task ProcessAsync(string id)
    {
        var job = _store.Get(id);
        if (job is null) return;

        CancellationTokenSource? cts;
        lock (_gate) _cancels.TryGetValue(id, out cts);
        cts ??= CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        var ct = cts.Token;

        var row = ActivityRowFor(job);

        // The current stage travels with the work, never read back off the mutable
        // row: BeginStage patches the store, not this local copy of the job.
        var stage = job.Stage;

        if (ct.IsCancellationRequested)
        {
            CancelJob(job, row, stage);
            return;
        }

        var record = ResolveTrack(job.TrackKey);
        if (record is null)
        {
            Fail(job, row, stage, "track_not_found", "the track is no longer in the library");
            return;
        }

        var track = BuildEntry(job.TrackKey, record);
        if (string.IsNullOrWhiteSpace(track.MusicPath) || !File.Exists(track.MusicPath))
        {
            Fail(job, row, stage, "source_missing", "the source file does not exist");
            return;
        }

        var artifacts = job.Artifacts ?? new SongJobArtifacts();
        string sourceHash;
        try { sourceHash = HashFile(track.MusicPath); }
        catch (Exception ex)
        {
            Fail(job, row, stage, "source_unreadable", ex.Message);
            return;
        }

        try
        {
            // ---- separate-lead ------------------------------------------------
            var leadPath = StemPath(track, KaraokeStemMode.VocalsOnly);
            var leadSkipped = IsFresh(record.Id, AudioVariant.Vocals, leadPath, sourceHash);
            if (!BeginStage(job, row, StageSeparateLead, 5, "separating lead vocal", !leadSkipped, ct, out stage)) return;

            if (!leadSkipped)
                leadPath = await SeparateAsync(track, leadPath, KaraokeStemMode.VocalsOnly, 5, 35, row, ct);
            artifacts = artifacts with { Lead = leadPath };
            CompleteStage(job.Id, StageSeparateLead, 38, leadSkipped ? "lead vocal already present" : "lead vocal ready", artifacts, row);

            // ---- separate-backing ---------------------------------------------
            var backingPath = StemPath(track, KaraokeStemMode.InstrumentalKeepBacking);
            var backingSkipped = IsFresh(record.Id, AudioVariant.Backing, backingPath, sourceHash);
            if (!BeginStage(job, row, StageSeparateBacking, 40, "separating backing track", !backingSkipped, ct, out stage)) return;

            if (!backingSkipped)
                backingPath = await SeparateAsync(track, backingPath, KaraokeStemMode.InstrumentalKeepBacking, 40, 20, row, ct);
            artifacts = artifacts with { Backing = backingPath };
            CompleteStage(job.Id, StageSeparateBacking, 58, backingSkipped ? "backing track already present" : "backing track ready", artifacts, row);

            // ---- fetch-lyrics -------------------------------------------------
            if (!BeginStage(job, row, StageFetchLyrics, 60, "fetching lyrics", true, ct, out stage)) return;
            var (lyricLines, cacheKey, lrclibStarts) = await FetchLyricsAsync(track, ct);
            artifacts = artifacts with { Lyrics = cacheKey };
            CompleteStage(job.Id, StageFetchLyrics, 68, $"{lyricLines.Count} lyric lines", artifacts, row);

            // ---- align --------------------------------------------------------
            if (!BeginStage(job, row, StageAlign, 68, "aligning words to the lead", true, ct, out stage)) return;
            var aligned = await AlignAsync(job.Id, job.TrackKey, leadPath, lyricLines, 68, 20, ct);

            // ---- reconcile ----------------------------------------------------
            if (!BeginStage(job, row, StageReconcile, 88, "reconciling against line times", true, ct, out stage)) return;
            var timings = LrcReconcile.Reconcile(aligned, lrclibStarts);
            if (timings.Count == 0)
                throw new SongJobFault("no_timings", "reconcile produced no timed lines");

            _metadata.SetLyricLineTimings(track.RelativeKey, timings);
            artifacts = artifacts with { Timings = timings.Count };
            CompleteStage(job.Id, StageReconcile, 94, $"{timings.Count} timed lines", artifacts, row);

            // ---- write-assets -------------------------------------------------
            if (!BeginStage(job, row, StageWriteAssets, 94, "writing the manifest", true, ct, out stage)) return;
            WriteAsset(record.Id, AudioVariant.Vocals, leadPath, sourceHash,
                SeparationModels.For(KaraokeStemMode.VocalsOnly).Filename, record.DurationMs);
            WriteAsset(record.Id, AudioVariant.Backing, backingPath, sourceHash,
                SeparationModels.For(KaraokeStemMode.InstrumentalKeepBacking).Filename, record.DurationMs);

            _store.Update(job.Id, new SongJobPatch
            {
                State = "prepared",
                Stage = "done",
                Progress = 100,
                Detail = $"prepared \u00b7 {timings.Count} timed lines",
                Error = null,
                ClearError = true,
                Artifacts = artifacts,
            });
            _activity.Finish(row, DownloadState.Done, $"prepared \u00b7 {timings.Count} timed lines");

            Log.Info($"song job prepared: {job.TrackKey} ({id})");
        }
        catch (OperationCanceledException)
        {
            CancelJob(job, row, stage);
        }
        catch (SongJobFault fault)
        {
            Fail(job, row, stage, fault.Reason, fault.Detail);
        }
        catch (Exception ex)
        {
            Fail(job, row, stage, "unexpected", ex.Message);
        }
        finally
        {
            lock (_gate)
            {
                if (_cancels.Remove(id, out var owned)) owned.Dispose();
            }
        }
    }

    /// <summary>
    /// Checkpoint a stage before it starts; <paramref name="work"/> false marks a
    /// skipped stage so the test seam (and the operator) sees no work. False
    /// return means cancellation was observed at the boundary.
    /// </summary>
    private bool BeginStage(
        SongJob job, ActivityRow row, string stage, int progress, string detail, bool work,
        CancellationToken ct, out string currentStage)
    {
        // The stage this call is about to run, handed back so a failure reports it
        // instead of whatever `job` was loaded with when the pipeline started.
        currentStage = stage;

        if (ct.IsCancellationRequested)
        {
            CancelJob(job, row, stage);
            return false;
        }

        _store.Update(job.Id, new SongJobPatch
        {
            State = "running",
            Stage = stage,
            Progress = progress,
            Detail = work ? detail : $"{detail} (skipped)",
            ClearError = true,
        });
        _activity.Update(row, DownloadState.Converting, progress,
            work ? $"{stage}: {detail}" : $"{stage}: {detail} (skipped)");
        if (work && StageStarting is { } hook) hook(stage);
        return true;
    }

    private void CompleteStage(string id, string stage, int progress, string detail, SongJobArtifacts artifacts, ActivityRow row)
    {
        _store.Update(id, new SongJobPatch
        {
            Stage = stage,
            Progress = progress,
            Detail = detail,
            Artifacts = artifacts,
            ClearError = true,
        });
        _activity.Update(row, DownloadState.Converting, progress, $"{stage}: {detail}");
    }

    private async Task<string> SeparateAsync(
        TrackEntry track, string outputPath, KaraokeStemMode mode,
        int progress, int span, ActivityRow row, CancellationToken ct)
    {
        if (outputPath.Length == 0)
            throw new SongJobFault("no_output_path", "the separation output path is empty");
        ct.ThrowIfCancellationRequested();

        if (SeparateOverride is { } stub)
            return await stub(track.MusicPath!, outputPath, mode, ct);

        var facts = SourceAudioFacts.Read(track.MusicPath!);
        var request = new SeparationEngine.SeparationRequest(
            track.MusicPath!, outputPath, mode, facts.SampleRate, facts.Channels, facts.BitrateKbps);
        var reporter = new Progress<(int Percent, string Stage)>(p =>
        {
            var scaled = progress + (int)Math.Round(span * Math.Clamp(p.Percent, 0, 100) / 100.0);
            _activity.Update(row, DownloadState.Converting, scaled, p.Stage);
        });
        return await _engine.SeparateAsync(request, reporter, ct);
    }

    private async Task<(IReadOnlyList<LyricLine> Lines, string CacheKey, IReadOnlyList<double?> LrclibStarts)>
        FetchLyricsAsync(TrackEntry track, CancellationToken ct)
    {
        IReadOnlyList<LyricsDocument> docs = FetchLyricsOverride is { } stub
            ? await stub(track, ct)
            : await (_lyrics ??= new LyricsService(_settings)).GetCandidatesAsync(track, ct);

        var chosen = docs.FirstOrDefault(d =>
            d.Lines is { Count: > 0 } && d.Lines.Any(l => !string.IsNullOrWhiteSpace(l.Text)));
        if (chosen is null)
            throw new SongJobFault("no_lyrics", "no provider supplied timed lyric lines");

        var lines = chosen.Lines
            .Where(l => !string.IsNullOrWhiteSpace(l.Text))
            .ToList();
        if (lines.Count == 0)
            throw new SongJobFault("no_lyrics", "the chosen lyrics document had no text lines");

        var cacheKey = LyricsService.CacheKey(track.Artist, track.Title, track.Duration, chosen.SourceId);

        var lrclib = docs.FirstOrDefault(d =>
            string.Equals(d.SourceId, "lrclib", StringComparison.OrdinalIgnoreCase) && d.Synced);
        IReadOnlyList<double?> starts = lrclib is null
            ? Array.Empty<double?>()
            : lrclib.Lines.Select(l => (double?)l.Time.TotalMilliseconds).ToList();

        return (lines, cacheKey, starts);
    }

    private async Task<IReadOnlyList<LyricLine>> AlignAsync(
        string jobId, string trackKey, string leadPath, IReadOnlyList<LyricLine> lines,
        int progress, int span, CancellationToken ct)
    {
        var texts = lines.Select(l => l.Text).ToList();

        MmsAlignResult result;
        if (AlignOverride is { } stub)
        {
            result = await stub(leadPath, texts, ct);
        }
        else
        {
            var reporter = new Progress<(int Percent, string Stage)>(p =>
            {
                var scaled = progress + (int)Math.Round(span * Math.Clamp(p.Percent, 0, 100) / 100.0);
                _store.Update(jobId, new SongJobPatch { Progress = scaled, Detail = p.Stage });
            });
            result = await _aligner.AlignAsync(
                leadPath, texts, languageHint: null, reporter, ct, trackKey);
        }

        if (!result.Ok)
        {
            // The sidecar's message is the human sentence; the reason stays the
            // machine token, so the row's error field is never "timeout: ...".
            var sentence = string.IsNullOrWhiteSpace(result.Detail)
                ? "the sidecar gave no detail; see logs/align-failures"
                : result.Detail;
            throw new SongJobFault(result.Reason ?? "align_failed", sentence);
        }
        if (result.Lines is not { Count: > 0 })
            throw new SongJobFault("align_empty", "the sidecar returned no timed lines");
        return result.Lines;
    }

    private void WriteAsset(
        long trackId, AudioVariant variant, string path, string sourceHash, string model, long durationMs)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;

        _assets.Set(new KaraokeAsset
        {
            TrackId = trackId,
            Variant = variant,
            Path = path,
            OffsetMs = 0,
            AddedUtc = DateTime.UtcNow,
            Model = model,
            SourceHash = sourceHash,
            SettingsJson = null,
            Status = "ready",
            DurationMs = durationMs,
        });
    }

    private bool IsFresh(long trackId, AudioVariant variant, string outputPath, string sourceHash)
    {
        if (!File.Exists(outputPath)) return false;

        var row = _assets.Get(trackId, variant);
        return row is not null
            && !string.IsNullOrWhiteSpace(row.SourceHash)
            && string.Equals(row.SourceHash, sourceHash, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Stop the pipeline with <paramref name="stage"/> (the stage that actually
    /// failed, not the row's last checkpoint), <paramref name="reason"/> (the
    /// machine token, which is the whole of the row's <c>error</c>) and
    /// <paramref name="detail"/> (the human sentence, which follows the stage name
    /// in the row's <c>detail</c>). The two fields carry different kinds of text
    /// and are never the same token twice. Extra diagnostic text a stage holds
    /// (the aligner's sidecar message) is part of the sentence, never the token.
    /// </summary>
    private void Fail(
        SongJob job, ActivityRow row, string stage, string reason, string detail)
    {
        var reasonText = string.IsNullOrWhiteSpace(reason) ? "unexpected" : reason.Trim();
        var sentence = string.IsNullOrWhiteSpace(detail) ? "the stage failed" : detail.Trim();
        if (string.Equals(sentence, reasonText, StringComparison.Ordinal))
        {
            // A caller that repeated the token as its sentence: keep the fields
            // distinct rather than printing the same word twice.
            sentence = "the stage failed";
        }

        var staged = $"{Describe(stage)}: {sentence}";
        _store.Update(job.Id, new SongJobPatch
        {
            State = "failed",
            Error = reasonText,
            Detail = staged,
        });
        _activity.Finish(row, DownloadState.Failed, staged, reasonText);
        Log.Warn($"song job failed: {job.TrackKey} ({job.Id}) at {stage} — {reasonText} — {staged}");
    }

    /// <summary>
    /// Resolve a job's track key, newest truth first: the host's resolver, then
    /// the live in-memory snapshot, then the durable <c>tracks</c> table. A
    /// brand-new home fills those on different paths - the legacy import writes
    /// the table, the runtime scan publishes the snapshot - so consulting only
    /// one of them loses a track the other already holds on the first POST.
    /// <para>A job key can still carry the original path case while the library
    /// keys every row on the case-folded path, so a miss is retried once through
    /// <see cref="LibraryKeys.PathKey"/> - the same rule
    /// <see cref="TrackRepository.GetByPathKey"/> uses, not a second comparison.</para>
    /// </summary>
    private TrackRecord? ResolveTrack(string trackKey)
    {
        var record = _resolveTrack(trackKey) ?? LibraryDatabase.Snapshot.Current.FindByKey(trackKey);
        if (record is not null) return record;

        var folded = LibraryKeys.PathKey(trackKey);
        if (!string.Equals(folded, trackKey, StringComparison.Ordinal))
        {
            record = _resolveTrack(folded) ?? LibraryDatabase.Snapshot.Current.FindByKey(folded);
            if (record is not null) return record;
        }

        return _tracks.GetByPathKey(trackKey);
    }

    private void CancelJob(SongJob job, ActivityRow row, string stage)
    {
        _store.Update(job.Id, new SongJobPatch
        {
            State = "cancelled",
            Detail = $"cancelled at {stage}",
        });
        _activity.Finish(row, DownloadState.Cancelled, "cancelled");
        Log.Info($"song job cancelled: {job.TrackKey} ({job.Id}) at {stage}");
    }

    private ActivityRow ActivityRowFor(SongJob job)
    {
        lock (_gate)
        {
            if (_rows.TryGetValue(job.Id, out var existing)) return existing;
        }
        return StartActivityRow(job);
    }

    private ActivityRow StartActivityRow(SongJob job)
    {
        var title = string.IsNullOrWhiteSpace(job.TrackKey) ? "song preparation" : job.TrackKey;
        var row = _activity.Start(
            ActivityKind.Karaoke,
            "songjob:" + job.Id,
            title,
            canCancel: true,
            cancel: () => Cancel(job.Id),
            source: "song preparation");
        lock (_gate) _rows[job.Id] = row;
        return row;
    }

    private static string StemPath(TrackEntry track, KaraokeStemMode mode) =>
        KaraokeNaming.RenderPathFor(mode, track.MusicPath);

    private static TrackEntry BuildEntry(string trackKey, TrackRecord record) => new()
    {
        RelativeKey = trackKey,
        RelativePath = record.Path,
        MusicPath = record.Path,
        Title = record.Title,
        Artist = record.Artist,
        Album = record.Album,
        Duration = TimeSpan.FromMilliseconds(record.DurationMs),
    };

    private static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static string Describe(string stage) => stage switch
    {
        StageSeparateLead => "separating lead vocal",
        StageSeparateBacking => "separating backing track",
        StageFetchLyrics => "fetching lyrics",
        StageAlign => "aligning words to the lead",
        StageReconcile => "reconciling against line times",
        StageWriteAssets => "writing the manifest",
        "queued" => "queued",
        "done" => "done",
        _ => stage,
    };

    public void Dispose()
    {
        _shutdown.Cancel();
        _queue.Writer.TryComplete();
        try { _worker.Wait(TimeSpan.FromSeconds(3)); } catch { }
        lock (_gate)
        {
            foreach (var cts in _cancels.Values) cts.Dispose();
            _cancels.Clear();
        }
        _shutdown.Dispose();
    }

    private sealed class SongJobFault : Exception
    {
        public SongJobFault(string reason, string detail) : base(reason)
        {
            Reason = reason;
            Detail = detail;
        }

        /// <summary>The machine token: the row's <c>error</c>, never a sentence.</summary>
        public string Reason { get; }

        /// <summary>The human sentence: what happened, stage name added by <see cref="Fail"/>.</summary>
        public string Detail { get; }
    }
}
