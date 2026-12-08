using JockeyBox.Data;

namespace JockeyBox.Tests;

/// <summary>
/// The durable <c>song_jobs</c> table: a create/update/get round trip, the
/// active-window filter, the boot sweep that turns a stale <c>running</c> row
/// into <c>interrupted</c>, and the artifacts JSON surviving the trip.
/// </summary>
[Collection(UiThreadCollection.Name)]
public sealed class SongJobStoreTests
{
    [Fact]
    public void Create_Update_Get_RoundTrips()
    {
        using var fixture = new TestDatabase();
        var store = new SongJobStore(fixture.Database);

        var created = store.Create("Artist/Album/Song");
        Assert.Equal("queued", created.State);
        Assert.Equal(0, created.Progress);

        store.Update(created.Id, new SongJobPatch
        {
            State = "running",
            Stage = "align",
            Progress = 72,
            Detail = "aligning words to the lead",
        });

        var loaded = store.Get(created.Id);
        Assert.NotNull(loaded);
        Assert.Equal("Artist/Album/Song", loaded!.TrackKey);
        Assert.Equal("running", loaded.State);
        Assert.Equal("align", loaded.Stage);
        Assert.Equal(72, loaded.Progress);
        Assert.Equal("aligning words to the lead", loaded.Detail);
        Assert.Null(loaded.Error);
    }

    [Fact]
    public void ListActive_IgnoresFinishedAndCancelled()
    {
        using var fixture = new TestDatabase();
        var store = new SongJobStore(fixture.Database);

        var active = store.Create("song/a");
        var prepared = store.Create("song/b");
        var cancelled = store.Create("song/c");

        store.Update(prepared.Id, new SongJobPatch { State = "prepared", Stage = "done", Progress = 100 });
        store.Update(cancelled.Id, new SongJobPatch { State = "cancelled" });

        var list = store.ListActive();
        Assert.Single(list);
        Assert.Equal(active.Id, list[0].Id);
    }

    [Fact]
    public void MarkInterrupted_TurnsRunningIntoInterruptedAndLeavesOthers()
    {
        using var fixture = new TestDatabase();
        var store = new SongJobStore(fixture.Database);

        var running = store.Create("song/running");
        var queued = store.Create("song/queued");
        store.Update(running.Id, new SongJobPatch { State = "running", Stage = "separate-lead" });

        var moved = store.MarkInterrupted();

        Assert.Equal(1, moved);
        var loaded = store.Get(running.Id);
        Assert.NotNull(loaded);
        Assert.Equal("interrupted", loaded!.State);
        Assert.Equal("interrupted at boot", loaded.Error);
        Assert.Equal("queued", store.Get(queued.Id)!.State);
    }

    [Fact]
    public void Artifacts_RoundTripThroughJson()
    {
        using var fixture = new TestDatabase();
        var store = new SongJobStore(fixture.Database);

        var created = store.Create("song/artifacts");
        var artifacts = new SongJobArtifacts
        {
            Lead = "/music/Song.vocals.mp3",
            Backing = "/music/Song.backing.mp3",
            Lyrics = "v2|artist|title|201",
            Timings = 42,
        };

        store.Update(created.Id, new SongJobPatch { Artifacts = artifacts });

        var loaded = store.Get(created.Id)!.Artifacts;
        Assert.NotNull(loaded);
        Assert.Equal("/music/Song.vocals.mp3", loaded!.Lead);
        Assert.Equal("/music/Song.backing.mp3", loaded.Backing);
        Assert.Equal("v2|artist|title|201", loaded.Lyrics);
        Assert.Equal(42, loaded.Timings);
    }
}
