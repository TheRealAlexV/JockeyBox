using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using JockeyBox.Library;
using JockeyBox.Lyrics;
using Xunit;

namespace JockeyBox.Tests;

/// <summary>
/// NetEase provider, exercised offline against a stubbed handler. The miss
/// shapes are the ones that would otherwise become an empty document: a pure
/// instrumental (<c>pureMusic: true</c>), an empty <c>lrc.lyric</c>, an HTML body
/// under HTTP 200, and the <c>uncollected</c>/<c>nolyric</c>/non-200 flags.
/// </summary>
public class LyricsNeteaseTests
{
    private const string SearchHit =
        """
        {"result":{"songCount":1,"songs":[
          {"id":186016,"name":"晴天","duration":269000,
           "artists":[{"name":"周杰伦"}],"album":{"name":"叶惠美"},"fee":0}
        ]}}
        """;

    private const string GoodLyric =
        """
        {"code":200,
         "lrc":{"lyric":"[00:28.950]故事的小黄花\n[00:32.100]从出生那年就飘着"},
         "tlyric":{"lyric":""}}
        """;

    [Fact]
    public async Task InstrumentalTrack_PureMusicTrue_ReturnsNull()
    {
        var doc = await FetchAsync(
            """{"code":200,"qfy":false,"pureMusic":true,"lrc":{"lyric":"[00:01.000]纯音乐，请欣赏"}}""");

        Assert.Null(doc);
    }

    [Fact]
    public async Task HtmlBodyWithHttp200_ReturnsNull()
    {
        var doc = await FetchAsync("<html><body><h1>404 Not Found</h1></body></html>");

        Assert.Null(doc);
    }

    [Fact]
    public async Task UncollectedFlag_ReturnsNull()
    {
        var doc = await FetchAsync(
            """{"code":200,"uncollected":true,"lrc":{"lyric":"[00:00.000]暂无歌词"}}""");

        Assert.Null(doc);
    }

    [Fact]
    public async Task NoLyricFlag_ReturnsNull()
    {
        var doc = await FetchAsync(
            """{"code":200,"nolyric":true,"lrc":{"lyric":"[00:00.000]x"}}""");

        Assert.Null(doc);
    }

    [Fact]
    public async Task Non200Code_ReturnsNull()
    {
        var doc = await FetchAsync(
            """{"code":500,"lrc":{"lyric":"[00:01.000]x"}}""");

        Assert.Null(doc);
    }

    [Fact]
    public async Task EmptyLyric_ReturnsNull()
    {
        var doc = await FetchAsync("""{"code":200,"lrc":{"lyric":""}}""");

        Assert.Null(doc);
    }

    [Fact]
    public async Task SyncedLyric_ReturnsLineLevelDocument()
    {
        var doc = await FetchAsync(GoodLyric);

        Assert.NotNull(doc);
        Assert.True(doc!.Synced);
        Assert.Equal("netease", doc.SourceId);
        Assert.Equal(2, doc.Lines.Count);
        Assert.Equal(28_950, (int)doc.Lines[0].Time.TotalMilliseconds);
        Assert.Equal(32_100, (int)doc.Lines[1].Time.TotalMilliseconds);

        // Tiling belongs to the load-time pass.
        Assert.All(doc.Lines, line => Assert.Null(line.Words));
        Assert.False(doc.HasWordTimings);
    }

    [Fact]
    public async Task ClosestDuration_Wins_AndTheFarHitIsIgnored()
    {
        const string search =
            """
            {"result":{"songCount":2,"songs":[
              {"id":2,"name":"晴天","duration":400000,"artists":[{"name":"周杰伦"}],"album":{"name":"Other"}},
              {"id":1,"name":"晴天","duration":268000,"artists":[{"name":"周杰伦"}],"album":{"name":"叶惠美"}}
            ]}}
            """;

        var requested = new List<string>();
        var doc = await FetchAsync(
            search,
            """{"code":200,"lrc":{"lyric":"[00:10.000]right song"}}""",
            requested);

        Assert.NotNull(doc);
        Assert.Single(doc!.Lines);
        Assert.Equal("right song", doc.Lines[0].Text);
        Assert.Contains(requested, url => url.Contains("id=1&", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SingleHitFarBeyondTolerance_ReturnsNull()
    {
        const string search =
            """
            {"result":{"songCount":1,"songs":[
              {"id":9,"name":"晴天","duration":400000,"artists":[{"name":"周杰伦"}],"album":{"name":"Other"}}
            ]}}
            """;

        var doc = await FetchAsync(search, GoodLyric);

        Assert.Null(doc);
    }

    [Fact]
    public async Task WrongArtist_WithSeveralHits_ReturnsNull()
    {
        const string search =
            """
            {"result":{"songCount":2,"songs":[
              {"id":3,"name":"晴天","duration":269000,"artists":[{"name":"Someone Else"}],"album":{"name":"Cover"}},
              {"id":4,"name":"晴天","duration":268000,"artists":[{"name":"Another"}],"album":{"name":"Cover"}}
            ]}}
            """;

        var doc = await FetchAsync(search, GoodLyric);

        Assert.Null(doc);
    }

    /// <summary>
    /// NetEase emits three-decimal LRC timestamps ("[00:28.950]"). The parser has
    /// to read those and the older two-decimal form; otherwise every NetEase line
    /// lands on the wrong millisecond.
    /// </summary>
    [Fact]
    public void LrcParser_AcceptsTwoAndThreeDecimalFractions()
    {
        var doc = LrcParser.Parse("[00:01.25]two decimals\n[00:28.950]three decimals", "test", "test");

        Assert.NotNull(doc);
        Assert.Equal(1_250, (int)doc!.Lines[0].Time.TotalMilliseconds);
        Assert.Equal(28_950, (int)doc.Lines[1].Time.TotalMilliseconds);
    }

    private static async Task<LyricsDocument?> FetchAsync(
        string lyricResponse, List<string>? requested = null)
        => await FetchAsync(SearchHit, lyricResponse, requested);

    private static async Task<LyricsDocument?> FetchAsync(
        string searchResponse, string lyricResponse, List<string>? requested = null)
    {
        using var http = new HttpClient(new RoutedHandler(request =>
        {
            var url = request.RequestUri!.ToString();
            requested?.Add(url);
            return url.Contains("/api/search/get", StringComparison.Ordinal)
                ? searchResponse
                : lyricResponse;
        }));

        var provider = new NetEaseProvider(http);
        return await provider.GetLyricsAsync(Track(), CancellationToken.None);
    }

    private static TrackEntry Track() => new()
    {
        RelativeKey = "qing-tian",
        RelativePath = "qing-tian.mp3",
        Title = "晴天",
        Artist = "周杰伦",
        Duration = TimeSpan.FromSeconds(269),
    };

    private sealed class RoutedHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string> _respond;

        public RoutedHandler(Func<HttpRequestMessage, string> respond) => _respond = respond;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_respond(request), Encoding.UTF8, "application/json"),
            });
    }
}
