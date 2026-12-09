using JockeyBox.Activity;
using JockeyBox.Api;
using JockeyBox.Data;
using JockeyBox.Jobs;
using JockeyBox.Metadata;
using JockeyBox.Settings;

namespace JockeyBox.Tests;

/// <summary>
/// The <c>/jobs</c> router without a listener: the four routes, the token door,
/// and a named 404 for an id nobody knows.
/// </summary>
[Collection(UiThreadCollection.Name)]
public sealed class JobApiRouterTests
{
    private static (JobApiRouter Router, SongJobService Service, TestDatabase Fixture) NewRouter(string token = "secret")
    {
        var fixture = new TestDatabase();
        var service = new SongJobService(
            fixture.Database,
            _ => null,
            new KaraokeAssetRepository(fixture.Database),
            new TrackMetadataStore(fixture.PathFor("meta.json")),
            new AppSettings(),
            activity: new ActivityFeed());
        return (new JobApiRouter(service, token), service, fixture);
    }

    private static void Dispose((JobApiRouter Router, SongJobService Service, TestDatabase Fixture) built)
    {
        built.Service.Dispose();
        built.Fixture.Dispose();
    }

    [Fact]
    public void MissingToken_IsRefused()
    {
        var built = NewRouter();
        try
        {
            var outcome = built.Router.Handle("GET", "/jobs", null, null);
            Assert.Equal(401, outcome.Status);
            Assert.Contains("unauthorized", outcome.Json);
        }
        finally { Dispose(built); }
    }

    [Fact]
    public void Health_IsOpen_AndReportsCountsOnly()
    {
        var built = NewRouter();
        try
        {
            var health = built.Router.Handle("GET", "/health", null, null);
            Assert.Equal(200, health.Status);

            using var doc = System.Text.Json.JsonDocument.Parse(health.Json);
            Assert.Equal("ok", doc.RootElement.GetProperty("status").GetString());
            Assert.Equal(9, doc.RootElement.GetProperty("schema").GetInt32());
            Assert.Equal(0, doc.RootElement.GetProperty("jobs").GetInt32());
            Assert.Equal(0, doc.RootElement.GetProperty("tracks").GetInt32());

            // No content: no track keys, paths or titles ride along.
            Assert.DoesNotContain("trackKey", health.Json);
        }
        finally { Dispose(built); }
    }

    [Fact]
    public void EitherTokenHeader_IsAccepted_OnEveryRoute()
    {
        var built = NewRouter();
        try
        {
            // The Stream Deck plugin's own header, and the bearer header every
            // other client uses, must open the same door.
            var pluginHeader = built.Router.Handle("POST", "/jobs", "{\"trackKey\":\"Song\"}", null, "secret");
            Assert.Equal(201, pluginHeader.Status);

            var bearer = built.Router.Handle("POST", "/jobs", "{\"trackKey\":\"Song\"}", "Bearer secret", null);
            Assert.Equal(201, bearer.Status);
            var id = ExtractId(bearer.Json);

            Assert.Equal(200, built.Router.Handle("GET", "/jobs", null, null, "secret").Status);
            Assert.Equal(200, built.Router.Handle("GET", $"/jobs/{id}", null, null, "secret").Status);
            Assert.Equal(200, built.Router.Handle("POST", $"/jobs/{id}/cancel", null, "Bearer secret").Status);

            // A wrong value on either header is still refused.
            Assert.Equal(401, built.Router.Handle("GET", "/jobs", null, null, "nope").Status);
            Assert.Equal(401, built.Router.Handle("GET", "/jobs", null, "Bearer nope", null).Status);
        }
        finally { Dispose(built); }
    }

    [Fact]
    public void PostQueuesAndGetReadsIt()
    {
        var built = NewRouter();
        try
        {
            var auth = "Bearer secret";

            var queued = built.Router.Handle("POST", "/jobs", "{\"trackKey\":\"Song\"}", auth);
            Assert.Equal(201, queued.Status);
            Assert.Contains("\"trackKey\":\"Song\"", queued.Json);

            // One snapshot: the worker can drain the queue between two ListActive()
            // calls, so a Count check followed by an indexer races into
            // ArgumentOutOfRangeException on a fast machine. An empty snapshot
            // falls back to the id the POST already returned.
            var active = built.Service.Store.ListActive();
            var id = active.Count > 0 ? active[0].Id : ExtractId(queued.Json);

            var one = built.Router.Handle("GET", $"/jobs/{id}", null, auth);
            Assert.Equal(200, one.Status);
            Assert.Contains(id, one.Json);

            var list = built.Router.Handle("GET", "/jobs", null, auth);
            Assert.Equal(200, list.Status);

            var cancel = built.Router.Handle("POST", $"/jobs/{id}/cancel", null, auth);
            Assert.Equal(200, cancel.Status);
        }
        finally { Dispose(built); }
    }

    [Fact]
    public void UnknownId_Is404()
    {
        var built = NewRouter();
        try
        {
            var auth = "Bearer secret";
            var get = built.Router.Handle("GET", "/jobs/nope", null, auth);
            Assert.Equal(404, get.Status);
            Assert.Contains("unknown job 'nope'", get.Json);

            var cancel = built.Router.Handle("POST", "/jobs/nope/cancel", null, auth);
            Assert.Equal(404, cancel.Status);

            var badBody = built.Router.Handle("POST", "/jobs", "{}", auth);
            Assert.Equal(400, badBody.Status);
        }
        finally { Dispose(built); }
    }

    private static string ExtractId(string json)
    {
        using var document = System.Text.Json.JsonDocument.Parse(json);
        return document.RootElement.GetProperty("id").GetString()!;
    }
}
