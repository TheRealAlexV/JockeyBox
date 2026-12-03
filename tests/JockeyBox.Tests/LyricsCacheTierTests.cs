using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using JockeyBox.Library;
using JockeyBox.Lyrics;
using JockeyBox.Settings;
using Xunit;

namespace JockeyBox.Tests;

/// <summary>
/// Cache-tier policy: a cached scraped (unofficial) document must not outrank a
/// live licensed provider, but it must still keep repeat plays offline. Also
/// pins the unsynced-unofficial exclusion and the bounded negative cache.
/// </summary>
public class LyricsCacheTierTests : IDisposable
{
    private readonly string _root;
    private readonly string _cacheDir;

    public LyricsCacheTierTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "jb-lyrics-tier", Guid.NewGuid().ToString("n"));
        _cacheDir = Path.Combine(_root, "lyrics");
        Directory.CreateDirectory(_cacheDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* test cleanup */ }
    }

    private static TrackEntry Track() => new()
    {
        RelativeKey = "qing-tian",
        RelativePath = "qing-tian.mp3",
        Title = "晴天",
        Artist = "周杰伦",
        Duration = TimeSpan.FromSeconds(269),
    };

    private static LyricsDocument Doc(string sourceId, bool synced, string text) => new()
    {
        Synced = synced,
        Lines = new List<LyricLine>
        {
            new(TimeSpan.FromSeconds(10), text),
            new(TimeSpan.FromSeconds(20), text),
        },
        Source = sourceId,
        SourceId = sourceId,
    };

    private LyricsService Service(params ILyricsProvider[] providers)
        => new(new AppSettings(), _cacheDir, providers);

    [Fact]
    public async Task LiveLicensedHit_BeatsCachedUnofficialEntry()
    {
        var licensed = new FakeProvider("lrclib", Doc("lrclib", synced: true, "licensed"));
        var unofficial = new FakeProvider("netease", Doc("netease", synced: true, "scraped"));

        var service = Service(licensed, unofficial);
        service.CacheDocument(Track(), Doc("netease", synced: true, "stale scrape"));

        var lookup = await service.GetLyricsAsync(Track(), CancellationToken.None);

        Assert.NotNull(lookup.Document);
        Assert.Equal("lrclib", lookup.Document!.SourceId);
        Assert.Equal(0, unofficial.Calls);
    }

    [Fact]
    public async Task CachedUnofficialEntry_StillServesARepeatPlay_WithoutTheNetwork()
    {
        var unofficial = new FakeProvider("kugou", Doc("kugou", synced: true, "scraped"));

        var service = Service(unofficial);
        service.CacheDocument(Track(), Doc("kugou", synced: true, "cached"));

        var lookup = await service.GetLyricsAsync(Track(), CancellationToken.None);

        Assert.NotNull(lookup.Document);
        Assert.Equal("kugou", lookup.Document!.SourceId);
        Assert.Equal(0, unofficial.Calls);
    }

    [Fact]
    public async Task UnsyncedUnofficialResult_IsNotCached()
    {
        var first = Service(new FakeProvider("netease", Doc("netease", synced: false, "plain")));
        var firstLookup = await first.GetLyricsAsync(Track(), CancellationToken.None);
        Assert.NotNull(firstLookup.Document);

        // A fresh service sees no cache entry and its provider has nothing, so the
        // unsynced scrape did not pin the slot.
        var second = Service(new FakeProvider("netease", doc: null));
        var secondLookup = await second.GetLyricsAsync(Track(), CancellationToken.None);

        Assert.Null(secondLookup.Document);
    }

    [Fact]
    public async Task UnsyncedLicensedResult_IsStillCached()
    {
        var first = Service(new FakeProvider("lrclib", Doc("lrclib", synced: false, "plain")));
        Assert.NotNull((await first.GetLyricsAsync(Track(), CancellationToken.None)).Document);

        var second = Service(new FakeProvider("lrclib", doc: null));
        var secondLookup = await second.GetLyricsAsync(Track(), CancellationToken.None);

        Assert.NotNull(secondLookup.Document);
        Assert.Equal("lrclib", secondLookup.Document!.SourceId);
    }

    [Fact]
    public async Task RecentMiss_IsNotReWalked_OnTheNextPlay()
    {
        var provider = new FakeProvider("netease", doc: null);
        var service = Service(provider);

        Assert.Null((await service.GetLyricsAsync(Track(), CancellationToken.None)).Document);
        Assert.Null((await service.GetLyricsAsync(Track(), CancellationToken.None)).Document);

        Assert.Equal(1, provider.Calls);
    }

    [Fact]
    public void DefaultChain_IncludesTheScrapedSources_ByDefault()
    {
        var service = new LyricsService(new AppSettings(), _cacheDir);

        Assert.Contains("netease", service.SourceIds);
        Assert.Contains("kugou", service.SourceIds);
        Assert.Contains("shazam", service.SourceIds);
    }

    [Fact]
    public void DefaultChain_ExcludesTheScrapedSources_WhenTheSettingIsOff()
    {
        var service = new LyricsService(
            new AppSettings { AllowUnofficialLyricSources = false }, _cacheDir);

        Assert.DoesNotContain("netease", service.SourceIds);
        Assert.DoesNotContain("kugou", service.SourceIds);
        Assert.DoesNotContain("shazam", service.SourceIds);
    }

    private sealed class FakeProvider : ILyricsProvider
    {
        private readonly LyricsDocument? _doc;

        public FakeProvider(string id, LyricsDocument? doc)
        {
            Id = id;
            _doc = doc;
        }

        public string Id { get; }

        public string Name => Id;

        public int Calls { get; private set; }

        public Task<LyricsDocument?> GetLyricsAsync(TrackEntry track, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(_doc);
        }
    }
}
