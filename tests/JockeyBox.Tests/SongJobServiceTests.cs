using System.IO;
using System.Security.Cryptography;
using JockeyBox.Activity;
using JockeyBox.Data;
using JockeyBox.Jobs;
using JockeyBox.Library;
using JockeyBox.Lyrics;
using JockeyBox.Metadata;
using JockeyBox.Separation;
using JockeyBox.Settings;
using JockeyBox.Tools;

namespace JockeyBox.Tests;

/// <summary>
/// The pipeline contract, driven by stub stages: exact stage order, a stage
/// skipped when its output is fresh, a failure halting the pipeline (and
/// keeping the row), cancellation landing at a stage boundary, and zero lyric
/// lines failing before any manifest row exists.
/// </summary>
[Collection(UiThreadCollection.Name)]
public sealed class SongJobServiceTests
{
    private sealed class Harness : IDisposable
    {
        public Harness(TestDatabase fixture, SongJobService service, long trackId,
            string musicPath, string leadPath, string backingPath)
        {
            Fixture = fixture;
            Service = service;
            TrackId = trackId;
            MusicPath = musicPath;
            LeadPath = leadPath;
            BackingPath = backingPath;
        }

        public TestDatabase Fixture { get; }
        public SongJobService Service { get; }
        public long TrackId { get; }
        public string MusicPath { get; }
        public string LeadPath { get; }
        public string BackingPath { get; }

        public void Dispose()
        {
            Service.Dispose();
            Fixture.Dispose();
        }
    }

    private static Harness NewHarness(LyricsDocument lyrics)
    {
        var fixture = new TestDatabase();
        var music = fixture.PathFor("Song.mp3");
        File.WriteAllBytes(music, new byte[] { 1, 2, 3, 4 });

        var trackId = fixture.Tracks.Upsert(new TrackRecord
        {
            Path = music,
            Title = "Song",
            Artist = "Artist",
            Album = "Album",
            DurationMs = 201_000,
        });
        var stored = fixture.Tracks.GetById(trackId)!;

        var metadata = new TrackMetadataStore(fixture.PathFor("track-metadata.json"));
        var assets = new KaraokeAssetRepository(fixture.Database);
        var service = new SongJobService(
            fixture.Database,
            _ => stored,
            assets,
            metadata,
            new AppSettings(),
            activity: new ActivityFeed());

        var lead = KaraokeNaming.RenderPathFor(KaraokeStemMode.VocalsOnly, music);
        var backing = KaraokeNaming.RenderPathFor(KaraokeStemMode.InstrumentalKeepBacking, music);

        service.SeparateOverride = (input, output, _, _) =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            File.WriteAllBytes(output, new byte[] { 9 });
            return Task.FromResult(output);
        };
        service.FetchLyricsOverride = (_, _) =>
            Task.FromResult<IReadOnlyList<LyricsDocument>>(new[] { lyrics });
        service.AlignOverride = (_, _, _) => Task.FromResult(new MmsAlignResult(
            true,
            null,
            new[]
            {
                new LyricLine(TimeSpan.FromMilliseconds(1_000), "line one"),
                new LyricLine(TimeSpan.FromMilliseconds(5_000), "line two"),
            },
            0.9));

        return new Harness(fixture, service, trackId, music, lead, backing);
    }

    private static LyricsDocument TwoLines() => new()
    {
        Synced = true,
        Source = "test",
        SourceId = "lrclib",
        Lines = new List<LyricLine>
        {
            new(TimeSpan.FromMilliseconds(1_000), "line one"),
            new(TimeSpan.FromMilliseconds(5_000), "line two"),
        },
    };

    private static LyricsDocument NoLines() => new()
    {
        Synced = false,
        Source = "test",
        SourceId = "lrclib",
        Lines = new List<LyricLine>(),
    };

    private static async Task<SongJob> WaitForTerminalAsync(SongJobService service, string id)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            var job = service.Get(id);
            if (job is not null && job.State is "prepared" or "failed" or "cancelled")
                return job;
            await Task.Delay(20);
        }
        throw new TimeoutException("song job did not reach a terminal state");
    }

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    [Fact]
    public async Task Stages_RunInExactOrder()
    {
        using var h = NewHarness(TwoLines());
        var service = h.Service;
        var seen = new List<string>();
        service.StageStarting = seen.Add;

        var id = service.Enqueue("Song");
        var job = await WaitForTerminalAsync(service, id);

        Assert.Equal("prepared", job.State);
        Assert.Equal(
            new[]
            {
                SongJobService.StageSeparateLead,
                SongJobService.StageSeparateBacking,
                SongJobService.StageFetchLyrics,
                SongJobService.StageAlign,
                SongJobService.StageReconcile,
                SongJobService.StageWriteAssets,
            },
            seen);
    }

    [Fact]
    public async Task PreExistingOutput_SkipsItsStage()
    {
        using var h = NewHarness(TwoLines());
        var service = h.Service;

        // A lead stem that already exists, with a manifest row whose hash matches
        // the source: the stage must be skipped, the backing stage must still run.
        File.WriteAllBytes(h.LeadPath, new byte[] { 7 });
        var assets = new KaraokeAssetRepository(h.Fixture.Database);
        assets.Set(new KaraokeAsset
        {
            TrackId = h.TrackId,
            Variant = AudioVariant.Vocals,
            Path = h.LeadPath,
            SourceHash = Hash(h.MusicPath),
            Status = "ready",
        });

        var seen = new List<string>();
        service.StageStarting = seen.Add;

        var id = service.Enqueue("Song");
        var job = await WaitForTerminalAsync(service, id);

        Assert.Equal("prepared", job.State);
        Assert.DoesNotContain(SongJobService.StageSeparateLead, seen);
        Assert.Contains(SongJobService.StageSeparateBacking, seen);
    }

    [Fact]
    public async Task FailedStage_StopsPipeline_AndLeavesJobRetryable()
    {
        using var h = NewHarness(TwoLines());
        var service = h.Service;
        service.AlignOverride = (_, _, _) =>
            Task.FromResult(new MmsAlignResult(false, "align_failed", null, 0));
        var seen = new List<string>();
        service.StageStarting = seen.Add;

        var id = service.Enqueue("Song");
        var job = await WaitForTerminalAsync(service, id);

        Assert.Equal("failed", job.State);
        Assert.Equal("align_failed", job.Error);
        Assert.Equal(SongJobService.StageAlign, job.Stage);
        Assert.DoesNotContain(SongJobService.StageWriteAssets, seen);
        Assert.NotNull(service.Get(id));
        Assert.Empty(new KaraokeAssetRepository(h.Fixture.Database).GetAll(h.TrackId));
    }

    [Fact]
    public async Task Cancellation_LandsBetweenStages_AndWritesNoManifest()
    {
        using var h = NewHarness(TwoLines());
        var service = h.Service;
        var seen = new List<string>();
        service.StageStarting = seen.Add;

        string id = "";
        service.SeparateOverride = (input, output, mode, _) =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            File.WriteAllBytes(output, new byte[] { 9 });
            // Ask to stop after the first stem: the stage completes, then the
            // next stage boundary must refuse to start.
            if (mode == KaraokeStemMode.VocalsOnly) service.Cancel(id);
            return Task.FromResult(output);
        };

        id = service.Enqueue("Song");
        var job = await WaitForTerminalAsync(service, id);

        Assert.Equal("cancelled", job.State);
        Assert.Equal(new[] { SongJobService.StageSeparateLead }, seen);
        Assert.Empty(new KaraokeAssetRepository(h.Fixture.Database).GetAll(h.TrackId));
    }

    /// <summary>
    /// The row's stage was already correct; what was wrong was the failure's own
    /// label, which read the job loaded when the pipeline started
    /// ("separate-lead") instead of the stage that failed. The log and the detail
    /// must name the failing stage, and the reason and the detail must stay two
    /// different fields.
    /// </summary>
    [Fact]
    public async Task FailedAlign_NamesTheAlignStage_WithADistinctDetail()
    {
        using var h = NewHarness(TwoLines());
        var service = h.Service;
        service.AlignOverride = (_, _, _) => Task.FromResult(
            new MmsAlignResult(false, "align_failed", null, 0, "sidecar: no matching frames"));

        var lines = new List<string>();
        void OnLine(string line) { lock (lines) lines.Add(line); }

        Log.LineWritten += OnLine;
        SongJob job;
        try
        {
            var id = service.Enqueue("Song");
            job = await WaitForTerminalAsync(service, id);
        }
        finally
        {
            Log.LineWritten -= OnLine;
        }

        Assert.Equal("failed", job.State);
        Assert.Equal(SongJobService.StageAlign, job.Stage);
        Assert.Equal("align_failed", job.Error);
        Assert.Equal("aligning words to the lead: sidecar: no matching frames", job.Detail);
        Assert.NotEqual(job.Error, job.Detail);

        string log;
        lock (lines) log = Assert.Single(lines, l => l.Contains("song job failed"));
        Assert.Contains(" at align — align_failed — aligning words to the lead: sidecar: no matching frames", log);
        Assert.DoesNotContain(" at separate-lead: ", log);
    }

    /// <summary>
    /// A timed-out sidecar reports its token as the whole error field and its
    /// sentence as the detail: the two are different kinds of text and the row
    /// must never read "timeout: the sidecar did not finish within 5 minutes" in
    /// either one.
    /// </summary>
    [Fact]
    public async Task AlignTimeout_KeepsTokenAndSentenceApart()
    {
        using var h = NewHarness(TwoLines());
        var service = h.Service;
        service.AlignOverride = (_, _, _) => Task.FromResult(
            new MmsAlignResult(false, "timeout", null, 0,
                "the sidecar did not finish within 5 minutes"));

        var lines = new List<string>();
        void OnLine(string line) { lock (lines) lines.Add(line); }

        Log.LineWritten += OnLine;
        SongJob job;
        try
        {
            var id = service.Enqueue("Song");
            job = await WaitForTerminalAsync(service, id);
        }
        finally
        {
            Log.LineWritten -= OnLine;
        }

        Assert.Equal("failed", job.State);
        Assert.Equal(SongJobService.StageAlign, job.Stage);
        Assert.Equal("timeout", job.Error);
        Assert.Equal(
            "aligning words to the lead: the sidecar did not finish within 5 minutes",
            job.Detail);
        Assert.NotEqual(job.Error, job.Detail);
        Assert.DoesNotContain(":", job.Error);

        string log;
        lock (lines) log = Assert.Single(lines, l => l.Contains("song job failed"));
        Assert.Contains(
            " at align — timeout — aligning words to the lead: the sidecar did not finish within 5 minutes",
            log);
    }

    /// <summary>
    /// A brand-new home: the runtime scan published the snapshot, but the legacy
    /// import never filled a <c>tracks</c> row. The first POST must still resolve
    /// the track, so the pipeline has to consult the live snapshot.
    /// </summary>
    [Fact]
    public async Task TrackOnlyInTheSnapshot_ResolvesWithoutADatabaseRow()
    {
        using var fixture = new TestDatabase();
        try
        {
            var music = fixture.PathFor("Snapshot Song.mp3");
            File.WriteAllBytes(music, new byte[] { 1, 2, 3, 4 });

            LibraryDatabase.Snapshot.Build(new[]
            {
                new TrackRecord
                {
                    Id = 7,
                    Path = music,
                    PathKey = LibraryKeys.PathKey(music),
                    Title = "Snapshot Song",
                    Artist = "Artist",
                    Album = "Album",
                    DurationMs = 201_000,
                },
            });

            var service = new SongJobService(
                fixture.Database,
                _ => null, // nothing in the tracks table: snapshot only
                new KaraokeAssetRepository(fixture.Database),
                new TrackMetadataStore(fixture.PathFor("track-metadata.json")),
                new AppSettings(),
                activity: new ActivityFeed());
            try
            {
                service.SeparateOverride = (_, output, _, _) =>
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(output)!);
                    File.WriteAllBytes(output, new byte[] { 9 });
                    return Task.FromResult(output);
                };
                service.FetchLyricsOverride = (_, _) =>
                    Task.FromResult<IReadOnlyList<LyricsDocument>>(new[] { TwoLines() });
                service.AlignOverride = (_, _, _) => Task.FromResult(new MmsAlignResult(
                    true, null, new[] { new LyricLine(TimeSpan.FromMilliseconds(1_000), "line one") }, 0.9));

                var seen = new List<string>();
                service.StageStarting = seen.Add;

                var id = service.Enqueue(music);
                var job = await WaitForTerminalAsync(service, id);

                // Resolved: the pipeline reached its last stage. (The asset write
                // itself needs the tracks row this fixture deliberately omits.)
                Assert.NotEqual("track_not_found", job.Error);
                Assert.Contains(SongJobService.StageWriteAssets, seen);
                Assert.Equal(SongJobService.StageWriteAssets, job.Stage);
            }
            finally
            {
                service.Dispose();
            }
        }
        finally
        {
            LibraryDatabase.Snapshot.Clear();
        }
    }

    [Fact]
    public async Task ZeroLyricLines_Fails_AndWritesNoManifest()
    {
        using var h = NewHarness(NoLines());
        var service = h.Service;

        var id = service.Enqueue("Song");
        var job = await WaitForTerminalAsync(service, id);

        Assert.Equal("failed", job.State);
        Assert.Equal("no_lyrics", job.Error);
        Assert.Equal(SongJobService.StageFetchLyrics, job.Stage);
        Assert.Empty(new KaraokeAssetRepository(h.Fixture.Database).GetAll(h.TrackId));
    }
}
