using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using JockeyBox.Lyrics;
using JockeyBox.Settings;
using JockeyBox.Spotify;
using JockeyBox.Tools;
using Xunit;

namespace JockeyBox.Tests;

/// <summary>
/// Pins the fixes for the 2026-12-07 quota burn: a 14-hour <c>Retry-After</c>
/// must be logged truthfully once and then gated locally, and a boot/tab load
/// must read the persisted snapshot instead of walking the whole library.
/// </summary>
[Collection(nameof(JockeyBoxHomeCollection))]
public sealed class SpotifyQuotaCacheTests : IDisposable
{
    private static readonly DateTimeOffset Fresh = DateTimeOffset.UtcNow;

    private readonly string _home;
    private readonly string? _previousPath;

    public SpotifyQuotaCacheTests()
    {
        _previousPath = SpotifyLibraryCache.FilePathOverride;
        _home = Path.Combine(Path.GetTempPath(), "jb-tests", "spotify-quota", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(_home);
        // Never derive the cache path from AppPaths.Home here: JOCKEYBOX_HOME can be
        // flipped by another test between Save and TryLoad, and the live app owns the
        // real file. A fixed temp path makes both impossible.
        SpotifyLibraryCache.FilePathOverride = Path.Combine(_home, "spotify-cache.json");
        SpotifyQuota.Reset();
        SpotifyLibraryCache.Reset();
    }

    public void Dispose()
    {
        SpotifyLibraryCache.FilePathOverride = _previousPath;
        try { Directory.Delete(_home, recursive: true); } catch { /* best effort */ }
    }

    /// <summary>
    /// The isolation fix itself: every read and write lands in the fixture's temp
    /// directory, and the path a production process would use is untouched.
    /// </summary>
    [Fact]
    public void CacheFile_LivesInTheTestDirectory_NotTheAppsRealHome()
    {
        string injected = Path.Combine(_home, "spotify-cache.json");
        Assert.Equal(injected, SpotifyLibraryCache.FilePath);
        Assert.NotEqual(SpotifyLibraryCache.DefaultFilePath, SpotifyLibraryCache.FilePath);

        bool realFileExistedBefore = File.Exists(SpotifyLibraryCache.DefaultFilePath);

        SpotifyLibraryCache.Save(new SpotifyLibrarySnapshot
        {
            Key = "liked",
            Complete = true,
            UpdatedUtc = Fresh,
            Tracks = { new SpotifyCachedTrack { Id = "t1", Title = "Temp Song" } },
        });

        Assert.True(File.Exists(injected));
        Assert.Contains("Temp Song", File.ReadAllText(injected));
        Assert.Equal(realFileExistedBefore, File.Exists(SpotifyLibraryCache.DefaultFilePath));

        SpotifyLibraryCache.Reset();
        Assert.False(File.Exists(injected));
        Assert.Equal(realFileExistedBefore, File.Exists(SpotifyLibraryCache.DefaultFilePath));
    }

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

    [Fact]
    public async Task LongRetryAfter_LogsTrueValueOnce_NoRetry_AndSuppressesLaterCalls()
    {
        var handler = new RecordingHandler(_ => TooManyRequests(51741));
        var api = Api(handler);

        var warnings = new List<string>();
        void Capture(string line) { if (line.Contains("Spotify quota exhausted", StringComparison.Ordinal)) warnings.Add(line); }
        Log.LineWritten += Capture;

        try
        {
            var first = await Assert.ThrowsAsync<SpotifyApiException>(
                () => api.GetCurrentUserAsync(CancellationToken.None));

            Assert.Equal(429, first.StatusCode);
            Assert.Equal(1, handler.RequestCount);          // the 429 was not retried
            Assert.Single(warnings);
            Assert.Contains("Spotify quota exhausted; retry after 51741 s (resets ", warnings[0]);
            Assert.Contains(" local)", warnings[0]);

            // Every later call is answered by the local gate: no HTTP, no retry.
            var second = await Assert.ThrowsAsync<SpotifyApiException>(
                () => api.GetLikedSongsAsync(CancellationToken.None));
            Assert.Equal(429, second.StatusCode);
            Assert.Equal(1, handler.RequestCount);
            Assert.Single(warnings);
        }
        finally
        {
            Log.LineWritten -= Capture;
        }
    }

    [Fact]
    public async Task FreshSnapshot_BootLoadIssuesZeroSpotifyRequests()
    {
        var handler = new RecordingHandler(_ => throw new InvalidOperationException("no request expected"));
        var api = Api(handler);

        SpotifyLibraryCache.Save(new SpotifyLibrarySnapshot
        {
            Key = "liked",
            Complete = true,
            UpdatedUtc = Fresh,
            Tracks = { new SpotifyCachedTrack { Id = "t1", Title = "Cached Song", Artist = "A" } },
        });

        var tracks = await api.GetLikedSongsAsync(CancellationToken.None);

        Assert.Equal(0, handler.RequestCount);
        var only = Assert.Single(tracks);
        Assert.Equal("Cached Song", only.Title);
    }

    [Fact]
    public async Task InterruptedRefresh_ResumesAtLastCompletedOffset()
    {
        const string resumeUrl = "https://api.spotify.com/v1/me/tracks?offset=100&limit=50";
        var handler = new RecordingHandler(_ => SavedTrackPage("t3", next: null));
        var api = Api(handler);

        SpotifyLibraryCache.Save(new SpotifyLibrarySnapshot
        {
            Key = "liked",
            Complete = false,
            PagesCompleted = 2,
            NextUrl = resumeUrl,
            UpdatedUtc = Fresh,
            Tracks = { new SpotifyCachedTrack { Id = "t1", Title = "Page One" } },
        });

        var tracks = await api.RefreshLikedSongsAsync(CancellationToken.None);

        var requested = Assert.Single(handler.RequestedUrls);
        Assert.Equal(resumeUrl, requested);                  // resumed, not page 1
        Assert.Equal(2, tracks.Count);
        Assert.Contains(tracks, t => t.Id == "t1");
        Assert.Contains(tracks, t => t.Id == "t3");
    }

    [Fact]
    public async Task QuotaBlocked_TabOpenWithStaleSnapshot_IssuesNoLibraryWalk()
    {
        var handler = new RecordingHandler(_ => throw new InvalidOperationException("no request expected"));
        var api = Api(handler);

        SpotifyLibraryCache.Save(new SpotifyLibrarySnapshot
        {
            Key = "liked",
            Complete = true,
            UpdatedUtc = DateTimeOffset.UtcNow.AddHours(-7),   // stale: past the 6 h TTL
            Tracks = { new SpotifyCachedTrack { Id = "t1", Title = "Stale Song" } },
        });

        SpotifyQuota.Trip(SpotifyQuota.WebApi, TimeSpan.FromHours(14));

        var tracks = await api.GetLikedSongsAsync(CancellationToken.None);

        Assert.Equal(0, handler.RequestCount);
        Assert.Single(tracks);

        Assert.True(SpotifyQuota.TryGetBlocked(SpotifyQuota.WebApi, out var until));
        Assert.Contains("Spotify quota reached \u2014 resets at", SpotifyQuota.ResetText(until));
    }

    private static HttpResponseMessage TooManyRequests(int retryAfterSeconds)
    {
        var response = new HttpResponseMessage((HttpStatusCode)429)
        {
            Content = new StringContent("""{"error":{"status":429,"message":"quota"}}"""),
        };
        response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(retryAfterSeconds));
        return response;
    }

    private static HttpResponseMessage SavedTrackPage(string id, string? next)
    {
        var nextJson = next == null ? "null" : "\"" + next + "\"";
        var json =
            "{\"items\":[{\"added_at\":\"2024-03-01T12:34:56Z\"," +
            "\"track\":{\"id\":\"" + id + "\",\"name\":\"Song " + id + "\",\"type\":\"track\",\"is_local\":false," +
            "\"duration_ms\":1000,\"artists\":[{\"name\":\"A\"}],\"album\":{\"name\":\"Album\",\"images\":[]}}}]," +
            "\"next\":" + nextJson + "}";

        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) =>
            _responder = responder;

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
