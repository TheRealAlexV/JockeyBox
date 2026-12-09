using System.IO;
using System.Security.Cryptography;
using System.Threading.Channels;
using System.Windows.Threading;
using JockeyBox.Activity;
using JockeyBox.Data;
using JockeyBox.Downloads;
using JockeyBox.Library;
using JockeyBox.Settings;
using JockeyBox.Tools;

namespace JockeyBox.Separation;

/// <summary>
/// Serial background queue for "Make Karaoke Track" jobs. One separation runs
/// at a time (they are CPU/GPU-saturating); progress is pushed onto the
/// owning TrackEntry so the browser row updates live, and survives library
/// rescans via RebindEntries.
/// </summary>
public class SeparationService : IDisposable
{
    private record Job(string Key, string MusicPath, string OutputPath, KaraokeStemMode Mode)
    {
        public TrackEntry Entry { get; set; } = null!;
        public SeparationState State { get; set; } = SeparationState.Queued;
        public int Progress { get; set; }

        /// <summary>Per-job cancel, linked to the service-wide shutdown token.</summary>
        public CancellationTokenSource Cts { get; init; } = new();
        /// <summary>Row in the shared activity feed.</summary>
        public ActivityRow Activity { get; set; } = null!;
        /// <summary>Last stage text pushed to the feed and the footer.</summary>
        public string Detail { get; set; } = "";
    }

    private readonly SeparationEngine _engine;
    private readonly AppSettings _settings;
    private readonly Dispatcher _dispatcher;
    private readonly KaraokeAssetRepository? _assets;
    private readonly Func<TrackEntry, TrackRecord?>? _resolveTrack;
    private readonly Channel<Job> _queue = Channel.CreateUnbounded<Job>();
    private readonly Dictionary<string, Job> _jobs = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task _worker;

    /// <summary>Footer status line, e.g. "Karaoke: Song - 42%". Raised on the UI thread.</summary>
    public event Action<string>? StatusChanged;

    /// <summary>Raised on the UI thread when a job finishes successfully.</summary>
    public event Action<TrackEntry, string>? Completed;

    public SeparationService(AppSettings settings, Dispatcher dispatcher,
        KaraokeAssetRepository? assets = null,
        Func<TrackEntry, TrackRecord?>? resolveTrack = null)
    {
        _settings = settings;
        _engine = new SeparationEngine(settings);
        _dispatcher = dispatcher;
        _assets = assets;
        _resolveTrack = resolveTrack;
        _worker = Task.Run(WorkerLoopAsync);
    }

    public int PendingCount
    {
        get
        {
            lock (_lock) return _jobs.Values.Count(j =>
                j.State is SeparationState.Queued or SeparationState.Running);
        }
    }

    /// <summary>
    /// Test seam: replaces the source probe and the separator so a test can drive
    /// a job all the way to its "created" line without a real render. Null in
    /// production, where the engine runs for real.
    /// </summary>
    internal Func<(string MusicPath, string OutputPath, KaraokeStemMode Mode), CancellationToken, Task<string>>? RenderOverride { get; set; }

    /// <summary>Queue a karaoke render for a track. No-op if already queued/running.
    /// <paramref name="mode"/> decides both the model and the output file.</summary>

    /// <paramref name="mode"/> decides both the model and the output file.</summary>
    public bool Enqueue(TrackEntry track, KaraokeStemMode mode)
    {
        if (track.MusicPath == null)
        {
            Log.Warn($"Karaoke skipped: no music path: {track.RelativeKey}");
            return false;
        }

        var title = string.IsNullOrWhiteSpace(track.Title)
            ? Path.GetFileNameWithoutExtension(track.MusicPath)
            : track.Title;

        // The render is written beside its original ("Song.karaoke.mp3", or
        // "Song.vocals.mp3" for a vocals take), so no second root is involved;
        // KaraokeOutputPath keeps the legacy mirror mapping as the fallback when
        // the music folder is unknown.
        var outputPath = DownloadPaths.KaraokeOutputPath(
            _settings, track.MusicPath, mode, track.RelativeKey);
        if (outputPath.Length == 0)
        {
            Log.Warn($"Karaoke skipped: no output path: {title} ({track.RelativeKey})");
            return false;
        }

        var jobKey = JobKey(track.RelativeKey, mode);
        Job job;
        lock (_lock)
        {
            if (_jobs.TryGetValue(jobKey, out var existing)
                && existing.State is SeparationState.Queued or SeparationState.Running)
            {
                Log.Info($"Karaoke already queued: {title} [{mode}]");
                return false;
            }

            job = new Job(jobKey, track.MusicPath, outputPath, mode)
            {
                Entry = track,
                Cts = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token),
            };
            _jobs[jobKey] = job;
        }

        // Report into the shared activity feed; the cancel hook lets the status
        // console stop this job without knowing about separation internals.
        job.Activity = ActivityFeed.Shared.Start(
            ActivityKind.Karaoke,
            ActivityKey(job.Key),
            title,
            canCancel: true,
            cancel: () => Cancel(job.Key),
            source: "karaoke",
            outputPath: outputPath);

        Log.Info($"Karaoke queued: {title} -> {outputPath} [{mode}]");

        track.Separation = SeparationState.Queued;
        track.SeparationProgress = 0;
        return _queue.Writer.TryWrite(job);
    }

    /// <summary>Jobs are per (track, mode): one track may hold an instrumental
    /// job and a vocals job at the same time.</summary>
    private static string JobKey(string relativeKey, KaraokeStemMode mode)
        => relativeKey + "\u0001" + mode;

    /// <summary>
    /// After a library rescan replaced the TrackEntry instances, re-attach
    /// known job states to the new objects so queue status stays visible.
    /// </summary>
    public void RebindEntries(IEnumerable<TrackEntry> tracks)
    {
        lock (_lock)
        {
            foreach (var track in tracks)
            {
                // Jobs are keyed per (track, mode); a track may hold an
                // instrumental job and a vocals job at the same time.
                var jobs = _jobs.Values.Where(j => j.Entry.MusicPath == track.MusicPath).ToList();
                foreach (var job in jobs)
                {
                    job.Entry = track;
                    track.Separation = job.State;
                    track.SeparationProgress = job.Progress;
                }
            }
        }
    }

    private async Task WorkerLoopAsync()
    {
        var ct = _shutdown.Token;
        try
        {
            await foreach (var job in _queue.Reader.ReadAllAsync(ct))
            {
                await ProcessJobAsync(job);
            }
        }
        catch (OperationCanceledException) { /* shutting down */ }
    }

    private async Task ProcessJobAsync(Job job)
    {
        // Per-job token, linked to the shutdown token: Dispose() stops everything,
        // Cancel(key) stops just this job.
        var ct = job.Cts.Token;
        if (ct.IsCancellationRequested) { FinishCancelled(job); return; }

        UpdateJob(job, SeparationState.Running, 0);
        ReportStatus(job, "starting\u2026");

        var progress = new Progress<(int percent, string phase)>(p =>
        {
            // The engine reports from process-output threads; hop to the UI
            // dispatcher before touching the observable TrackEntry.
            _dispatcher.InvokeAsync(() =>
            {
                lock (_lock)
                {
                    if (job.State != SeparationState.Running) return;
                    job.Progress = p.percent;
                }
                job.Entry.SeparationProgress = p.percent;
                ReportStatus(job, p.phase == "downloading model"
                    ? $"downloading model\u2026 {p.percent}%"
                    : $"{p.percent}%");
            });
        });

        try
        {
            string output;
            // The device the run actually used, reported by the engine from its
            // provider query. A degraded run still produces valid stems, so the
            // job completes and its detail says cpu instead of pretending cuda.
            var device = "cpu";
            if (RenderOverride is { } render)
            {
                output = await render((job.MusicPath, job.OutputPath, job.Mode), ct);
            }
            else
            {
                var facts = SourceAudioFacts.Read(job.MusicPath);
                var request = new SeparationEngine.SeparationRequest(
                    job.MusicPath, job.OutputPath, job.Mode,
                    facts.SampleRate, facts.Channels, facts.BitrateKbps);
                output = await _engine.SeparateAsync(request, progress, ct, d => device = d);
            }

            // The manifest is the authority for "this stem exists"; without this
            // row the finished file was invisible to every consumer that asks
            // karaoke_assets instead of stat-ing a sibling name.
            RecordManifest(job, output);

            await _dispatcher.InvokeAsync(() =>
            {
                lock (_lock) _jobs.Remove(job.Key);
                // Only the instrumental modes fill the deck-A slot. A vocals
                // take is a separate file, not this track's karaoke partner.
                //
                // The pointer is a fallback partner, not a registry: a second
                // render must not steal it, because the row and the deck would
                // then lose sight of the file the first one wrote. An empty slot
                // is still filled, so a first instrumental behaves as before, and
                // every mode rings the variant bell so the row and the menus
                // re-read what is on disk.
                if (job.Mode != KaraokeStemMode.VocalsOnly
                    && string.IsNullOrWhiteSpace(job.Entry.KaraokePath))
                    job.Entry.KaraokePath = output;
                job.Entry.NotifyVariantsChanged();
                job.Entry.Separation = SeparationState.None;
                job.Entry.SeparationProgress = 0;
                Completed?.Invoke(job.Entry, output);
                StatusChanged?.Invoke(
                    $"{(job.Mode == KaraokeStemMode.VocalsOnly ? "Vocals" : "Karaoke")} created: "
                    + Path.GetFileName(output)
                    + (PendingCount > 0 ? $" \u00b7 {PendingCount} in queue" : ""));
                ActivityFeed.Shared.Finish(job.Activity, DownloadState.Done,
                    device == "cuda" ? "done \u00b7 cuda" : "done \u00b7 cpu");
                job.Detail = device == "cuda" ? "done \u00b7 cuda" : "done \u00b7 cpu";
            });

            Log.Info($"Karaoke created: {Path.GetFileName(job.MusicPath)} -> {output} " +
                     $"[{job.Mode}] on {device}");
        }
        catch (OperationCanceledException) when (!_shutdown.IsCancellationRequested)
        {
            // Cancel(key): drop the job; the track simply has no karaoke.
            FinishCancelled(job);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            var message = Compact(ex.Message);
            UpdateJob(job, SeparationState.Failed, 0);
            ActivityFeed.Shared.Finish(job.Activity, DownloadState.Failed, message, message);
            Log.Warn($"Karaoke failed: {Path.GetFileName(job.MusicPath)}: {message}");
            await _dispatcher.InvokeAsync(() =>
                StatusChanged?.Invoke($"Karaoke failed for {Path.GetFileName(job.MusicPath)}: {message}"));
        }
        finally
        {
            job.Cts.Dispose();
        }
    }

    /// <summary>Cancel a queued or running separation. False when there is nothing to cancel.</summary>
    public bool Cancel(string key)
    {
        Job? job;
        lock (_lock)
        {
            if (!_jobs.TryGetValue(key, out job)) return false;
        }

        try { job.Cts.Cancel(); }
        catch (ObjectDisposedException) { return false; }
        return true;
    }

    private void FinishCancelled(Job job)
    {
        lock (_lock) _jobs.Remove(job.Key);
        _dispatcher.InvokeAsync(() =>
        {
            job.Entry.Separation = SeparationState.None;
            job.Entry.SeparationProgress = 0;
            StatusChanged?.Invoke($"Karaoke cancelled: {Path.GetFileName(job.MusicPath)}");
        });
        ActivityFeed.Shared.Finish(job.Activity, DownloadState.Cancelled, "cancelled");
        Log.Info($"Karaoke cancelled: {Path.GetFileName(job.MusicPath)} [{job.Mode}]");
    }

    private static string ActivityKey(string key) => "karaoke:" + key;

    private static DownloadState ActivityState(SeparationState state) => state switch
    {
        SeparationState.Queued => DownloadState.Queued,
        SeparationState.Running => DownloadState.Converting,
        SeparationState.Failed => DownloadState.Failed,
        _ => DownloadState.Done,
    };

    private void UpdateJob(Job job, SeparationState state, int progressPct)
    {
        lock (_lock) { job.State = state; job.Progress = progressPct; }
        _dispatcher.InvokeAsync(() =>
        {
            job.Entry.Separation = state;
            job.Entry.SeparationProgress = progressPct;
        });
        ActivityFeed.Shared.Update(job.Activity, ActivityState(state), progressPct, job.Detail);
    }

    private void ReportStatus(Job job, string detail)
    {
        job.Detail = detail;
        ActivityFeed.Shared.Update(job.Activity, DownloadState.Converting, job.Progress, detail);
        var title = string.IsNullOrWhiteSpace(job.Entry.Title)
            ? Path.GetFileNameWithoutExtension(job.MusicPath) : job.Entry.Title;
        var queued = PendingCount - 1;
        _dispatcher.InvokeAsync(() => StatusChanged?.Invoke(
            $"Making karaoke track: {title} \u2014 {detail}"
            + (queued > 0 ? $" \u00b7 {queued} more in queue" : "")));
    }

    /// <summary>Flatten a multi-line process error into one status-bar-sized line.</summary>
    private static string Compact(string s)
    {
        var flat = string.Join(" \u00b7 ",
            s.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return flat.Length > 240 ? flat[..240] : flat;
    }

    private void RecordManifest(Job job, string output)
    {
        if (_assets is null || _resolveTrack is null) return;

        var record = _resolveTrack(job.Entry);
        if (record is null) return;

        try
        {
            string hash;
            using (var stream = File.OpenRead(job.MusicPath))
                hash = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();

            _assets.Set(new KaraokeAsset
            {
                TrackId = record.Id,
                Variant = KaraokeNaming.VariantOf(job.Mode),
                Path = output,
                OffsetMs = 0,
                AddedUtc = DateTime.UtcNow,
                Model = SeparationModels.For(job.Mode).Filename,
                SourceHash = hash,
                Status = "ready",
                DurationMs = (long)Math.Round(job.Entry.Duration.TotalMilliseconds),
            });
        }
        catch (Exception ex)
        {
            // The file is fine; a manifest write must never turn a render into a failure.
            Log.Warn($"karaoke manifest: could not record {Path.GetFileName(output)}: {ex.Message}");
        }
    }

    public void Dispose()
    {
        _shutdown.Cancel();
        _queue.Writer.TryComplete();
        try { _worker.Wait(TimeSpan.FromSeconds(3)); } catch { }
    }
}
