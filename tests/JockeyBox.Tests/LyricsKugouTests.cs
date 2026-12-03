using System;
using System.Collections.Generic;
using System.Linq;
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
/// Kugou provider, offline only. The signature pins the exact signed string: the
/// expected hash was produced from that string with md5sum, not by this code, so
/// the test proves the algorithm. The URL test proves page/pagesize are part of
/// what gets signed, because a mismatch there is a silent HTTP 200 with no songs.
/// </summary>
public class LyricsKugouTests
{
    private const long EpochMs = 1735689600000;
    private const string Keyword = "周杰伦 - 晴天";

    /// <summary>md5(KEY + "bitrate=0clienttime=1735689600000...uuid=1735689600000" + KEY).</summary>
    private const string ExpectedSignature = "cb0e68eecf657b16fa7bac6faa5ab588";

    private const string LrcText =
        "[ti:晴天]\n[ar:周杰伦]\n[00:02.25]故事的小黄花\n[00:05.10]从出生那年就飘着";

    private const string Base64Lrc =
        "W3RpOuaZtOWkqV0KW2FyOuWRqOadsOS8pl0KWzAwOjAyLjI1XeaVheS6i+eahOWwj+m7hOiKsQpbMDA6MDUuMTBd5LuO5Ye655Sf6YKj5bm05bCx6aOY552A";

    [Fact]
    public void Signature_MatchesIndependentlyComputedHash()
    {
        var parameters = KugouProvider.SearchParameters(EpochMs, Keyword);

        Assert.Equal(ExpectedSignature, KugouProvider.Sign(parameters));
    }

    [Fact]
    public void SearchUrl_PageAndPageSizeAreTheSignedValues()
    {
        var url = new Uri(KugouProvider.BuildSearchUrl(EpochMs, Keyword));

        var query = url.Query.TrimStart('?').Split('&')
            .Select(pair => pair.Split('=', 2))
            .ToDictionary(pair => pair[0], pair => Uri.UnescapeDataString(pair[1]));

        Assert.Equal("1", query["page"]);
        Assert.Equal("30", query["pagesize"]);
        Assert.Equal(Keyword, query["keyword"]);

        var signature = query["signature"];
        query.Remove("signature");
        Assert.Equal(signature, KugouProvider.Sign(query));
    }

    [Fact]
    public void DecodeLyric_Base64PayloadBecomesPlainLrc()
    {
        var lrc = KugouProvider.DecodeLyric($$"""{"info":"OK","content":"{{Base64Lrc}}"}""");

        Assert.Equal(LrcText, lrc);
    }

    [Fact]
    public void DecodeLyric_NonOkInfo_ReturnsNull()
    {
        Assert.Null(KugouProvider.DecodeLyric("""{"info":"not found","content":""}"""));
    }

    [Fact]
    public void DecodeLyric_BinaryPayload_ReturnsNull()
    {
        var body = Convert.ToBase64String(new byte[] { 0x00, 0x01, 0x02, 0xFF, 0xFE, 0x7F });

        Assert.Null(KugouProvider.DecodeLyric($$"""{"info":"OK","content":"{{body}}"}"""));
    }

    [Fact]
    public void DecodeLyric_GbkMojibake_ReturnsNull()
    {
        // GBK "你好" plus a valid-looking timestamp: the bytes are invalid UTF-8,
        // so decoding yields U+FFFD even though the line shape looks like LRC.
        var bytes = new byte[] { 0xC4, 0xE3, 0xBA, 0xC3 }
            .Concat(Encoding.ASCII.GetBytes("\n[00:01.00]x"))
            .ToArray();
        var body = Convert.ToBase64String(bytes);

        Assert.Null(KugouProvider.DecodeLyric($$"""{"info":"OK","content":"{{body}}"}"""));
    }

    [Fact]
    public async Task Search_EmptyTotal_IsNotRetried()
    {
        var handler = new CountingHandler(_ => JsonResponse(
            """{"status":1,"data":{"total":0,"lists":[]}}"""));
        using var http = new HttpClient(handler);

        var doc = await new KugouProvider(http, TimeSpan.Zero).GetLyricsAsync(Track(), CancellationToken.None);

        Assert.Null(doc);
        Assert.Equal(1, handler.SearchCalls);
    }

    [Fact]
    public async Task Search_ServerError_IsRetriedOnce()
    {
        const string search =
            """
            {"status":1,"data":{"total":1,"lists":[
              {"FileName":"周杰伦 - 晴天","SingerName":"周杰伦","SongName":"晴天",
               "AlbumName":"叶惠美","Duration":269,"FileHash":"HASH123","ID":12345}
            ]}}
            """;
        const string candidates =
            """
            {"status":1,"candidates":[
              {"id":"c1","accesskey":"a1","duration":269000,"score":50,"krctype":1,"product_from":"用户上传"}
            ]}
            """;

        var searchCalls = 0;
        var handler = new CountingHandler(request =>
        {
            var host = request.RequestUri!.Host;
            if (host == "complexsearch.kugou.com")
                return ++searchCalls == 1
                    ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
                    : JsonResponse(search);
            if (host == "krcs.kugou.com") return JsonResponse(candidates);
            return JsonResponse($$"""{"info":"OK","content":"{{Base64Lrc}}"}""");
        });
        using var http = new HttpClient(handler);

        var doc = await new KugouProvider(http, TimeSpan.Zero).GetLyricsAsync(Track(), CancellationToken.None);

        Assert.NotNull(doc);
        Assert.Equal(2, handler.SearchCalls);
    }

    [Fact]
    public async Task ThreeCallFlow_ReturnsLineLevelDocument()
    {
        const string search =
            """
            {"status":1,"data":{"total":1,"lists":[
              {"FileName":"周杰伦 - 晴天","SingerName":"周杰伦","SongName":"晴天",
               "AlbumName":"叶惠美","Duration":269,"FileHash":"HASH123","ID":12345}
            ]}}
            """;

        const string candidates =
            """
            {"status":1,"candidates":[
              {"id":"c1","accesskey":"a1","duration":269000,"score":50,"krctype":1,"product_from":"用户上传"},
              {"id":"c2","accesskey":"a2","duration":269000,"score":100,"krctype":1,"product_from":"官方推荐歌词"}
            ]}
            """;

        using var http = new HttpClient(new RoutedHandler(request =>
        {
            var host = request.RequestUri!.Host;
            if (host == "complexsearch.kugou.com") return search;
            if (host == "krcs.kugou.com") return candidates;
            return $$"""{"info":"OK","content":"{{Base64Lrc}}"}""";
        }));

        var provider = new KugouProvider(http, TimeSpan.Zero);
        var doc = await provider.GetLyricsAsync(Track(), CancellationToken.None);

        Assert.NotNull(doc);
        Assert.True(doc!.Synced);
        Assert.Equal("kugou", doc.SourceId);
        Assert.Equal(2, doc.Lines.Count);
        Assert.Equal("故事的小黄花", doc.Lines[0].Text);
        Assert.Equal(2_250, (int)doc.Lines[0].Time.TotalMilliseconds);
        Assert.All(doc.Lines, line => Assert.Null(line.Words));
    }

    [Fact]
    public void PickCandidate_PrefersHighestScore_ThenOfficial()
    {
        var candidate = KugouProvider.PickCandidate(
            """
            {"candidates":[
              {"id":"c1","accesskey":"a1","score":90,"product_from":"官方推荐歌词"},
              {"id":"c2","accesskey":"a2","score":95,"product_from":"用户上传"}
            ]}
            """);

        Assert.NotNull(candidate);
        Assert.Equal("c2", candidate!.Value.Id);
    }

    [Fact]
    public void PickCandidate_OfficialBreaksAScoreTie()
    {
        var candidate = KugouProvider.PickCandidate(
            """
            {"candidates":[
              {"id":"c1","accesskey":"a1","score":90,"product_from":"用户上传"},
              {"id":"c2","accesskey":"a2","score":90,"product_from":"官方推荐歌词"}
            ]}
            """);

        Assert.NotNull(candidate);
        Assert.Equal("c2", candidate!.Value.Id);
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

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

    private sealed class CountingHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;

        public CountingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;

        public int SearchCalls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Host == "complexsearch.kugou.com") SearchCalls++;
            return Task.FromResult(_respond(request));
        }
    }
}
