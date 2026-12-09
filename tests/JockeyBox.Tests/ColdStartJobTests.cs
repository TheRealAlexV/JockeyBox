using System.IO;
using System.Text.Json;
using JockeyBox.Activity;
using JockeyBox.Api;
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
/// The ordering bug from a live run: on a home with no <c>library.json</c> the
/// legacy import ran before the first scan had written it, so the first
/// <c>POST /jobs</c> answered <c>track_not_found</c> and only a restart fixed it.
/// The fix is order, not a retry: scan -&gt; mirror the JSON into the database and
/// the published snapshot -&gt; accept jobs. This drives that exact sequence, then
/// the first request through the real router.
/// </summary>
[Collection(UiThreadCollection.Name)]
public sealed class ColdStartJobTests : IDisposable
{
    private readonly string _home;
    private readonly string? _previousHome;
    private readonly TestDatabase _fixture;

    public ColdStartJobTests()
    {
        _previousHome = Environment.GetEnvironmentVariable(AppPaths.HomeVariable);

        // The database lives in the sandbox home, so the importer's default
        // legacy-file directory is the same one the tag cache writes to -
        // exactly the production layout.
        _fixture = new TestDatabase();
        _home = _fixture.Directory;
        Environment.SetEnvironmentVariable(AppPaths.HomeVariable, _home);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(AppPaths.HomeVariable, _previousHome);
        _fixture.Dispose();
    }

    [Fact]
    public async Task ColdStart_FirstPost_ResolvesInsteadOfTrackNotFound()
    {
        var music = _fixture.PathFor("Song.mp3");
        File.WriteAllBytes(music, new byte[] { 1, 2, 3, 4 });

        // ---- cold start: no library.json, empty tracks table, music present ----
        Assert.False(File.Exists(Path.Combine(_home, "library.json")));
        var tracks = new TrackRepository(_fixture.Database);
        Assert.Equal(0, tracks.Count());

        var cache = new TagCache();
        var scanned = new LibraryScanner(cache).Scan(_fixture.Directory, "");
        Assert.Single(scanned);

        // The scan writes library.json but never touches tracks: the field bug.
        LibraryPrune.Apply(scanned.SelectMany(t => new[] { t.MusicPath, t.KaraokePath }),
                           cache, tracks);
        Assert.True(File.Exists(Path.Combine(_home, "library.json")));
        Assert.Equal(0, tracks.Count());
        Assert.Null(LibrarySnapshot.Build(tracks.All()).FindByKey(music));

        // ---- the boot step the API now waits for: mirror, then publish ----
        Assert.True(LibraryBoot.Sync(_fixture.Database, "cold start test"));

        var snapshot = LibrarySnapshot.Build(tracks.All());
        Assert.Equal(1, tracks.Count());
        Assert.NotNull(snapshot.FindByKey(music));

        // ---- the first POST after that cold start must resolve ----
        var metadata = new TrackMetadataStore(_fixture.PathFor("track-metadata.json"));
        using var service = new SongJobService(
            _fixture.Database,
            key => snapshot.FindByKey(key),
            new KaraokeAssetRepository(_fixture.Database),
            metadata,
            new AppSettings(),
            activity: new ActivityFeed());

        // Stop the pipeline after separation so no real engine is needed: a job
        // that reaches the lyric stage has already resolved its track.
        service.SeparateOverride = (_, output, _, _) =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            File.WriteAllBytes(output, new byte[] { 9 });
            return Task.FromResult(output);
        };
        service.FetchLyricsOverride = (_, _) =>
            Task.FromResult<IReadOnlyList<LyricsDocument>>(Array.Empty<LyricsDocument>());

        var router = new JobApiRouter(service, "secret");
        var body = JsonSerializer.Serialize(new { trackKey = music });
        var response = router.Handle("POST", "/jobs", body, "Bearer secret");

        Assert.Equal(201, response.Status);
        using var queued = JsonDocument.Parse(response.Json);
        string id = queued.RootElement.GetProperty("id").GetString()!;

        var job = await WaitForTerminalAsync(service, id);
        Assert.Equal("failed", job.State);
        Assert.NotEqual("track_not_found", job.Error);
        Assert.Equal("no_lyrics", job.Error);
    }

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
}
