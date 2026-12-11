using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using JockeyBox.Lyrics;
using JockeyBox.Settings;
using JockeyBox.Spotify;
using JockeyBox.Tools;
using Xunit;

namespace JockeyBox.Tests;

/// <summary>
/// Pins the fix for "tracks added to a Spotify playlist from Spotify never appear in
/// the app". Membership used to be decided by a local TTL / library generation, which a
/// Spotify-side edit never changes. The rule now is: one cheap metadata read of
/// <c>snapshot_id</c> per playlist per TTL, and a walk of that playlist only when the id
/// moved.
/// </summary>
[Collection(nameof(JockeyBoxHomeCollection))]
public sealed class SpotifyPlaylistSnapshotTests : IDisposable
{
    private const string PlaylistId = "pl-testing-123";

    private readonly string _home;
    private readonly string? _previousPath;

    public SpotifyPlaylistSnapshotTests()
    {
        _previousPath = SpotifyLibraryCache.FilePathOverride;
        _home = Path.Combine(Path.GetTempPath(), "jb-tests", "spotify-snapshot", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(_home);
        SpotifyLibraryCache.FilePathOverride = Path.Combine(_home, "spotify-cache.json");
        SpotifyQuota.Reset();
        SpotifyLibraryCache.Reset();
    }

    public void Dispose()
    {
        SpotifyLibraryCache.FilePathOverride = _previousPath;
        SpotifyQuota.Reset();
        SpotifyLibraryCache.Reset();
        try { Directory.Delete(_home, recursive: true); } catch { /* best effort */ }
    }

    /// <summary>
    /// The bug itself: the operator added a track in Spotify's own client. The cached
    /// rows are from before that edit, so the snapshot moved - the app must refetch the
    /// items and show the new row even though no local file exists for it.
    /// </summary>
    [Fact]
    public async Task ChangedSnapshot_RefetchesItems_AndKeepsTrackWithoutLocalFile()
    {
        SeedCache("v1", "t1");
        var handler = new RecordingHandler(request =>
            IsSnapshotProbe(request)
                ? Json("""{"snapshot_id":"v2"}""")
                : Json(ItemPage(("t1", "Old Song"), ("t2", "Added On The Phone"))));

        var rows = await Api(handler).GetPlaylistTracksAsync(PlaylistId, CancellationToken.None);

        Assert.Equal(new[] { "t1", "t2" }, rows.Select(r => r.Id));
        Assert.Equal(1, Count(handler, "fields=snapshot_id"));
        Assert.Equal(1, Count(handler, "/items"));

        // No local file for the new row: it must still be in the list, and its
        // availability is reported as "not local" rather than being filtered out.
        var added = rows.Single(r => r.Id == "t2");
        Assert.Null(added.LocalEntry);
        Assert.Equal("Added On The Phone", added.Title);
    }

    /// <summary>An unchanged snapshot costs the metadata read and no item request.</summary>
    [Fact]
    public async Task UnchangedSnapshot_IssuesZeroItemRequests()
    {
        SeedCache("v2", "t1");
        var handler = new RecordingHandler(request =>
            IsSnapshotProbe(request)
                ? Json("""{"snapshot_id":"v2"}""")
                : Json(ItemPage(("t1", "Old Song"))));

        var rows = await Api(handler).GetPlaylistTracksAsync(PlaylistId, CancellationToken.None);

        Assert.Equal(new[] { "t1" }, rows.Select(r => r.Id));
        Assert.Equal(1, handler.RequestCount);
        Assert.Equal(0, Count(handler, "/items"));
    }

    /// <summary>
    /// Switching to the playlist tab inside the TTL reuses the comparison: no request at
    /// all, so tab flipping never spends quota.
    /// </summary>
    [Fact]
    public async Task SnapshotCheckedInsideTtl_IssuesNoRequestAtAll()
    {
        SeedCache("v2", DateTimeOffset.UtcNow, "t1");
        var handler = new RecordingHandler(_ => throw new InvalidOperationException("no HTTP expected"));

        var rows = await Api(handler).GetPlaylistTracksAsync(PlaylistId, CancellationToken.None);

        Assert.Equal(new[] { "t1" }, rows.Select(r => r.Id));
        Assert.Equal(0, handler.RequestCount);
    }

    /// <summary>
    /// The long quota block from 2026-12-08: both the probe and the walk are answered
    /// locally from the snapshot, with zero HTTP.
    /// </summary>
    [Fact]
    public async Task QuotaGate_ShortCircuitsBothCalls()
    {
        // Snapshot written by the last walk, never yet compared with Spotify.
        SeedCache("v1", "t1");
        SpotifyQuota.Trip(SpotifyQuota.WebApi, TimeSpan.FromHours(14));
        var handler = new RecordingHandler(_ => throw new InvalidOperationException("no HTTP expected"));

        var api = Api(handler);
        var rows = await api.GetPlaylistTracksAsync(PlaylistId, CancellationToken.None);
        var probe = await api.TryGetPlaylistSnapshotIdAsync(PlaylistId, CancellationToken.None);

        Assert.Equal(new[] { "t1" }, rows.Select(r => r.Id));
        Assert.Null(probe);
        Assert.Equal(0, handler.RequestCount);
    }

    /// <summary>
    /// The poisoned-cache case: the probe reported a new id and the walk then failed
    /// (or was cancelled by a tab switch). The stored id must not advance without new
    /// rows, or every later open compares against the new id, calls the old rows
    /// current, and the playlist edit never appears.
    /// </summary>
    [Fact]
    public async Task FailedWalk_DoesNotAdvanceTheStoredId_SoTheNextOpenRefetches()
    {
        SeedCache("v1", "t1");
        var failing = new RecordingHandler(request =>
            IsSnapshotProbe(request)
                ? Json("""{"snapshot_id":"v2"}""")
                : new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = new StringContent("boom"),
                });

        await Assert.ThrowsAsync<SpotifyApiException>(() =>
            Api(failing).GetPlaylistTracksAsync(PlaylistId, CancellationToken.None));

        var stored = SpotifyLibraryCache.TryLoad(PlaylistId);
        Assert.NotNull(stored);
        Assert.Equal("v1", stored!.SnapshotId);   // not advanced by a walk that stored nothing
        Assert.False(stored.Complete);

        var second = new RecordingHandler(request =>
            IsSnapshotProbe(request)
                ? Json("""{"snapshot_id":"v2"}""")
                : Json(ItemPage(("t1", "Old Song"), ("t2", "Added On The Phone"))));

        var rows = await Api(second).GetPlaylistTracksAsync(PlaylistId, CancellationToken.None);

        Assert.Equal(new[] { "t1", "t2" }, rows.Select(r => r.Id));
        Assert.Equal(1, Count(second, "/items"));
    }

    // ---- fixtures -------------------------------------------------------------

    private static void SeedCache(string snapshotId, params string[] ids) =>
        SeedCache(snapshotId, checkedUtc: null, ids);

    private static void SeedCache(string snapshotId, DateTimeOffset? checkedUtc, params string[] ids) =>
        SpotifyLibraryCache.Save(new SpotifyLibrarySnapshot
        {
            Key = PlaylistId,
            Complete = true,
            UpdatedUtc = DateTimeOffset.UtcNow,
            SnapshotId = snapshotId,
            SnapshotCheckedUtc = checkedUtc,
            Tracks = ids.Select(id => new SpotifyCachedTrack { Id = id, Title = id }).ToList(),
        });

    private static bool IsSnapshotProbe(HttpRequestMessage request) =>
        request.RequestUri!.Query.Contains("fields=snapshot_id", StringComparison.Ordinal);

    private static int Count(RecordingHandler handler, string fragment) =>
        handler.RequestedUrls.Count(url => url.Contains(fragment, StringComparison.Ordinal));

    private static string ItemPage(params (string Id, string Title)[] tracks)
    {
        var items = string.Join(",", tracks.Select(t =>
            "{\"added_at\":\"2026-12-01T10:00:00Z\",\"track\":{" +
            $"\"id\":\"{t.Id}\",\"name\":\"{t.Title}\",\"duration_ms\":180000," +
            "\"type\":\"track\",\"artists\":[{\"name\":\"Artist\"}]," +
            "\"album\":{\"name\":\"Album\",\"images\":[]}}}"));
        return "{\"items\":[" + items + "],\"next\":null,\"total\":" + tracks.Length + "}";
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
    };

    private static AppSettings SignedInSettings() => new()
    {
        SpotifyAccessToken = "test-token",
        SpotifyTokenExpiry = DateTime.UtcNow.AddHours(1),
    };

    private static SpotifyApi Api(RecordingHandler handler)
    {
        var settings = SignedInSettings();
        return new SpotifyApi(settings, new SpotifyOAuthService(settings), new HttpClient(handler));
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        public List<string> RequestedUrls { get; } = new();

        public int RequestCount => RequestedUrls.Count;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestedUrls.Add(request.RequestUri!.ToString());
            return Task.FromResult(_responder(request));
        }
    }
}
