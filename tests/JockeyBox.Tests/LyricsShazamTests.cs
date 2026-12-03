using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using JockeyBox.Library;
using JockeyBox.Lyrics;
using Xunit;

namespace JockeyBox.Tests;

/// <summary>
/// Shazam provider, exercised offline against captured response shapes. Nothing
/// here touches the network: the live path is currently behind an F5 gate, so
/// these tests are the only proof the parser and the request wiring are right.
/// </summary>
public class LyricsShazamTests
{
    private const string RequestedId = "1499378613";
    private const string OtherId = "1440935467";

    private const string SearchWithLyrics =
        """
        {"results":{"songs":{"data":[
          {"id":"1499378613",
           "attributes":{"name":"Save Your Tears","artistName":"The Weeknd",
                         "albumName":"After Hours","durationInMillis":215627,"hasLyrics":true}}
        ]}}}
        """;

    private const string SearchWithoutLyrics =
        """
        {"results":{"songs":{"data":[
          {"id":"1499378613",
           "attributes":{"name":"Save Your Tears","artistName":"The Weeknd",
                         "albumName":"After Hours","durationInMillis":215627,"hasLyrics":false}}
        ]}}}
        """;

    [Fact]
    public async Task FlightPayloadWithTimestamps_IsSynced_AndMixedEmptyStartStillParses()
    {
        var payload =
            """
            {"lyrics":{"startTimeInSeconds":"12.340","sectionTitle":"Verse","lyricLines":[
              {"content":"I walk a lonely road","startTimeInSeconds":"12.340","endTimeInSeconds":"15.622"},
              {"content":"the only one that I have ever known","startTimeInSeconds":"15.700","endTimeInSeconds":"19.000"},
              {"content":"don't know where it goes","startTimeInSeconds":"","endTimeInSeconds":""}
            ]}}
            """;

        var doc = await FetchAsync(SongPage(FlightChunk(payload)));

        Assert.NotNull(doc);
        Assert.True(doc!.Synced);
        Assert.Equal("shazam", doc.SourceId);
        Assert.Equal(3, doc.Lines.Count);
        Assert.Equal(12_340, (int)doc.Lines[0].Time.TotalMilliseconds);
        Assert.Equal(15_700, (int)doc.Lines[1].Time.TotalMilliseconds);
        Assert.Equal(TimeSpan.Zero, doc.Lines[2].Time);
    }

    [Fact]
    public async Task AllEmptyTimestamps_FallBackToJsonLd_Unsynced()
    {
        var payload =
            """
            {"lyrics":{"startTimeInSeconds":"","lyricLines":[
              {"content":"I walk a lonely road","startTimeInSeconds":"","endTimeInSeconds":""},
              {"content":"the only one that I have ever known","startTimeInSeconds":"","endTimeInSeconds":""}
            ]}}
            """;

        var html = SongPage(
            FlightChunk(payload)
            + JsonLd("I walk a lonely road\nthe only one that I have ever known"));

        var doc = await FetchAsync(html);

        Assert.NotNull(doc);
        Assert.False(doc!.Synced);
        Assert.Equal(2, doc.Lines.Count);
        Assert.Equal("I walk a lonely road", doc.Lines[0].Text);
        Assert.Equal("the only one that I have ever known", doc.Lines[1].Text);
        Assert.All(doc.Lines, line => Assert.Equal(TimeSpan.Zero, line.Time));
    }

    [Fact]
    public async Task JsonLdOnly_IsUnsyncedPlainText()
    {
        var doc = await FetchAsync(SongPage(
            JsonLd("First line\n\n   \nSecond line")));

        Assert.NotNull(doc);
        Assert.False(doc!.Synced);
        Assert.Equal(2, doc.Lines.Count);
        Assert.Equal("First line", doc.Lines[0].Text);
        Assert.Equal("Second line", doc.Lines[1].Text);
        Assert.All(doc.Lines, line => Assert.Equal(TimeSpan.Zero, line.Time));
    }

    [Fact]
    public async Task CanonicalMismatch_ReturnsNull_NamingBothIds()
    {
        var html = SongPage(
            FlightChunk("""
                {"lyrics":{"lyricLines":[
                  {"content":"someone else's song","startTimeInSeconds":"1.000","endTimeInSeconds":"2.000"}
                ]}}
                """),
            canonicalId: OtherId);

        var doc = await FetchAsync(html);

        Assert.True(doc is null,
            $"requested id {RequestedId} but the page canonical names {OtherId}; "
            + "the response must be a miss, not another artist's lyrics");
        Assert.Equal(OtherId, ShazamProvider.CanonicalSongId(html));
    }

    [Fact]
    public async Task ChallengePage_ReturnsNull_NotAnEmptyDocument()
    {
        var padding = new string('x', 3_000);
        var html =
            "<!doctype html><html><head><title>Client Challenge</title></head><body>"
            + "<script src=\"/_fs-ch-1T1wmsGaOgGaSxcX/script.js\"></script>"
            + padding
            + "</body></html>";

        var doc = await FetchAsync(html);

        Assert.Null(doc);
    }

    [Fact]
    public async Task HasLyricsFalse_SkipsTheGatedPageFetch()
    {
        var pageRequested = false;

        var doc = await FetchAsync(
            search: SearchWithoutLyrics,
            pageHtml: null,
            onPage: () => pageRequested = true);

        Assert.Null(doc);
        Assert.False(pageRequested, "a hit with hasLyrics:false must never spend the gated page fetch");
    }

    [Fact]
    public async Task CachedUnexpiredToken_SkipsValidate()
    {
        var token = Jwt(DateTimeOffset.UtcNow.AddDays(10));
        var cacheDir = TempCacheDir();
        var tokenFile = Path.Combine(cacheDir, TokenFileName);
        try
        {
            Directory.CreateDirectory(cacheDir);
            File.WriteAllText(tokenFile, JsonSerializer.Serialize(new
            {
                token,
                exp = DateTimeOffset.UtcNow.AddDays(10).ToUnixTimeSeconds(),
            }));

            var requested = new List<string>();
            var doc = await FetchAsync(SongPage(FlightChunk(SimpleFlight())),
                cacheDir: cacheDir, requested: requested);

            Assert.NotNull(doc);
            Assert.DoesNotContain(requested, url =>
                url.Contains("/services/musickit/validate", StringComparison.Ordinal));
            Assert.Contains(requested, url =>
                url.Contains("api.music.apple.com", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(cacheDir, recursive: true);
        }
    }

    [Fact]
    public async Task ExpiredToken_TriggersExactlyOneValidate()
    {
        var cacheDir = TempCacheDir();
        var tokenFile = Path.Combine(cacheDir, TokenFileName);
        try
        {
            Directory.CreateDirectory(cacheDir);
            File.WriteAllText(tokenFile, JsonSerializer.Serialize(new
            {
                token = Jwt(DateTimeOffset.UtcNow.AddDays(-1)),
                exp = DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeSeconds(),
            }));

            var requested = new List<string>();
            var doc = await FetchAsync(SongPage(FlightChunk(SimpleFlight())),
                cacheDir: cacheDir, requested: requested);

            Assert.NotNull(doc);
            Assert.Single(requested, url =>
                url.Contains("/services/musickit/validate", StringComparison.Ordinal));

            // The refreshed token is persisted with its exp claim.
            using var cache = JsonDocument.Parse(File.ReadAllText(tokenFile));
            Assert.True(cache.RootElement.GetProperty("exp").GetInt64()
                > DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        }
        finally
        {
            Directory.Delete(cacheDir, recursive: true);
        }
    }

    [Fact]
    public async Task AppleSearchRequest_CarriesTheShazamOrigin()
    {
        string? origin = null;
        var requested = new List<string>();
        var cacheDir = TempCacheDir();
        try
        {
            await FetchAsync(
                SongPage(FlightChunk(SimpleFlight())),
                cacheDir: cacheDir,
                requested: requested,
                onApple: request => origin = request.Headers.TryGetValues("Origin", out var values)
                    ? string.Join(",", values)
                    : null);
        }
        finally
        {
            Directory.Delete(cacheDir, recursive: true);
        }

        // Without this header Apple answers 401 with an empty body, which would
        // look like "no results" rather than a bug.
        Assert.Equal("https://www.shazam.com", origin);
    }

    [Fact]
    public async Task EveryReturnedLine_HasNullWords()
    {
        var doc = await FetchAsync(SongPage(FlightChunk(SimpleFlight())));

        Assert.NotNull(doc);
        Assert.NotEmpty(doc!.Lines);
        Assert.All(doc.Lines, line => Assert.Null(line.Words));
        Assert.False(doc.HasWordTimings);
    }

    [Fact]
    public async Task WrongArtistCoverWithLyrics_IsRejected_WhenTheUnfilteredSearchHadSeveralHits()
    {
        // The correct artist's row has no lyrics, so filtering leaves only a
        // wrong-artist cover of near-identical length. The artist gate must be
        // decided from the two-hit search, not from the one surviving row.
        const string search =
            """
            {"results":{"songs":{"data":[
              {"id":"1499378613","attributes":{"name":"Save Your Tears","artistName":"The Weeknd",
               "durationInMillis":215627,"hasLyrics":false}},
              {"id":"1440935467","attributes":{"name":"Save Your Tears","artistName":"Some Cover Band",
               "durationInMillis":215700,"hasLyrics":true}}
            ]}}}
            """;

        var pageRequested = false;
        var doc = await FetchAsync(
            search: search, pageHtml: null, onPage: () => pageRequested = true);

        Assert.Null(doc);
        Assert.False(pageRequested, "a wrong-artist cover must never reach the page fetch");
    }

    [Fact]
    public async Task NumericStartTimes_AreSynced()
    {
        var payload =
            """
            {"lyrics":{"lyricLines":[
              {"content":"line one","startTimeInSeconds":12.34,"endTimeInSeconds":15.6},
              {"content":"line two","startTimeInSeconds":16,"endTimeInSeconds":18}
            ]}}
            """;

        var doc = await FetchAsync(SongPage(FlightChunk(payload)));

        Assert.NotNull(doc);
        Assert.True(doc!.Synced);
        Assert.Equal(12_340, (int)doc.Lines[0].Time.TotalMilliseconds);
        Assert.Equal(16_000, (int)doc.Lines[1].Time.TotalMilliseconds);
    }

    [Fact]
    public async Task RevokedCachedToken_IsClearedOn401_SoTheNextLookupRevalidates()
    {
        var cacheDir = TempCacheDir();
        var tokenFile = Path.Combine(cacheDir, TokenFileName);
        try
        {
            Directory.CreateDirectory(cacheDir);
            File.WriteAllText(tokenFile, JsonSerializer.Serialize(new
            {
                token = Jwt(DateTimeOffset.UtcNow.AddDays(10)),
                exp = DateTimeOffset.UtcNow.AddDays(10).ToUnixTimeSeconds(),
            }));

            var requested = new List<string>();
            var first = await FetchAsync(
                SongPage(FlightChunk(SimpleFlight())),
                cacheDir: cacheDir,
                requested: requested,
                appleStatus: HttpStatusCode.Unauthorized);

            Assert.Null(first);
            Assert.False(File.Exists(tokenFile), "HTTP 401 must drop the revoked token");

            // With the token gone, the next lookup validates exactly once.
            await FetchAsync(
                SongPage(FlightChunk(SimpleFlight())), cacheDir: cacheDir, requested: requested);
            Assert.Single(requested, url =>
                url.Contains("/services/musickit/validate", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(cacheDir, recursive: true);
        }
    }

    [Fact]
    public async Task TruncatedTokenCache_CostsExactlyOneValidate()
    {
        var cacheDir = TempCacheDir();
        var tokenFile = Path.Combine(cacheDir, TokenFileName);
        try
        {
            Directory.CreateDirectory(cacheDir);
            File.WriteAllText(tokenFile, "{\"token\":\"abc\",\"exp\":"); // truncated mid-write

            var requested = new List<string>();
            await FetchAsync(
                SongPage(FlightChunk(SimpleFlight())), cacheDir: cacheDir, requested: requested);
            await FetchAsync(
                SongPage(FlightChunk(SimpleFlight())), cacheDir: cacheDir, requested: requested);

            Assert.Equal(1, requested.Count(url =>
                url.Contains("/services/musickit/validate", StringComparison.Ordinal)));
            using var cache = JsonDocument.Parse(File.ReadAllText(tokenFile));
            Assert.True(cache.RootElement.GetProperty("exp").GetInt64()
                > DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        }
        finally
        {
            Directory.Delete(cacheDir, recursive: true);
        }
    }

    // ------------------------------------------------------------- fixtures

    private static TrackEntry Track() => new()
    {
        RelativeKey = "save-your-tears",
        RelativePath = "save-your-tears.mp3",
        Title = "Save Your Tears",
        Artist = "The Weeknd",
        Duration = TimeSpan.FromSeconds(215.627),
    };

    /// <summary>One escaped RSC chunk exactly as the page embeds it.</summary>
    private static string FlightChunk(string payload)
        => "self.__next_f.push([1," + JsonSerializer.Serialize(payload) + "])";

    private static string JsonLd(string text)
        => "<script type=\"application/ld+json\">"
           + JsonSerializer.Serialize(new
           {
               @type = "MusicRecording",
               name = "Save Your Tears",
               lyrics = new { @type = "CreativeWork", text },
           })
           + "</script>";

    private static string SimpleFlight()
        => """
           {"lyrics":{"lyricLines":[
             {"content":"I walk a lonely road","startTimeInSeconds":"12.340","endTimeInSeconds":"15.622"}
           ]}}
           """;

    private static string SongPage(string body, string canonicalId = RequestedId)
        => "<!doctype html><html><head>"
           + $"<link rel=\"canonical\" href=\"https://www.shazam.com/en-us/song/{canonicalId}/save-your-tears\">"
           + "</head><body>" + body + "</body></html>";

    private static string Jwt(DateTimeOffset expiresAt)
        => Base64Url("""{"alg":"ES256","typ":"JWT"}""")
           + "."
           + Base64Url(
               $$"""{"exp":{{expiresAt.ToUnixTimeSeconds()}},"root_https_origin":["shazam.com","apple.com"]}""")
           + ".signature";

    private static string Base64Url(string value)
        => Convert.ToBase64String(Encoding.UTF8.GetBytes(value))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

    private static string TempCacheDir()
        => Path.Combine(Path.GetTempPath(), "jb-shazam-" + Guid.NewGuid().ToString("N"));

    private const string TokenFileName = "shazam-token.json";

    private static Task<LyricsDocument?> FetchAsync(
        string? pageHtml,
        string search = SearchWithLyrics,
        string? cacheDir = null,
        List<string>? requested = null,
        Action? onPage = null,
        Action<HttpRequestMessage>? onApple = null,
        HttpStatusCode appleStatus = HttpStatusCode.OK)
    {
        var token = Jwt(DateTimeOffset.UtcNow.AddDays(10));

        using var http = new HttpClient(new RoutingHandler(request =>
        {
            var url = request.RequestUri!.ToString();
            requested?.Add(url);

            if (url.Contains("/services/musickit/validate", StringComparison.Ordinal))
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"valid":true}""", Encoding.UTF8, "application/json"),
                };
                response.Headers.TryAddWithoutValidation("x-shz-validation", token);
                return response;
            }

            if (url.Contains("api.music.apple.com", StringComparison.Ordinal))
            {
                onApple?.Invoke(request);
                if (appleStatus != HttpStatusCode.OK) return new HttpResponseMessage(appleStatus);
                return Json(search);
            }

            if (url.Contains("www.shazam.com/song/", StringComparison.Ordinal))
            {
                onPage?.Invoke();
                return Html(pageHtml!);
            }

            throw new InvalidOperationException($"unexpected request: {url}");
        }));

        var provider = new ShazamProvider(http, cacheDir ?? TempCacheDir());
        return provider.GetLyricsAsync(Track(), CancellationToken.None);
    }

    private static HttpResponseMessage Json(string body)
        => new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };

    private static HttpResponseMessage Html(string body)
        => new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "text/html"),
        };

    private sealed class RoutingHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;

        public RoutingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_respond(request));
    }
}
