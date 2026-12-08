using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using JockeyBox.Audio;
using JockeyBox.Audio.Graph;
using JockeyBox.Data;
using JockeyBox.Library;
using JockeyBox.Lyrics;
using JockeyBox.Metadata;
using JockeyBox.Settings;
using JockeyBox.Views.Studio;
using Xunit;

namespace JockeyBox.Tests;

public sealed class KaraokeStudioTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _previousHome;

    public KaraokeStudioTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "jb-studio-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _previousHome = Environment.GetEnvironmentVariable("JOCKEYBOX_HOME") ?? "";
        Environment.SetEnvironmentVariable("JOCKEYBOX_HOME", _tempDir);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("JOCKEYBOX_HOME", _previousHome);
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch { /* temp */ }
    }

    [Fact]
    public void StudioRanges_Gate_NormalisesAndMergesEnabledRanges()
    {
        var ranges = new List<StudioRangeItem>
        {
            new(10.0, 15.0, enabled: true),
            new(14.0, 20.0, enabled: true), // overlaps previous -> [10, 20]
            new(25.0, 30.0, enabled: false), // disabled -> ignored
            new(35.0, 32.0, enabled: true), // inverted -> [32, 35]
        };

        var gate = StudioRanges.Gate(ranges);

        Assert.Equal(2, gate.Count);
        Assert.Equal(10.0, gate[0].Start);
        Assert.Equal(20.0, gate[0].End);
        Assert.Equal(32.0, gate[1].Start);
        Assert.Equal(35.0, gate[1].End);
    }

    [Fact]
    public void StudioRanges_Nudge_ClampsAndPreservesMinimumWidth()
    {
        var item = new StudioRangeItem(10.0, 12.0, enabled: true);

        // Nudge start forward almost to end: the start clamps to end - MinSeconds.
        StudioRanges.Nudge(item, StudioRangeEdge.Start, 1.98, durationSeconds: 60.0);
        Assert.Equal(11.95, item.StartSeconds, precision: 3);
        Assert.Equal(12.0, item.EndSeconds, precision: 3);

        // Nudge end backwards past the start: the end clamps to start + MinSeconds.
        StudioRanges.Nudge(item, StudioRangeEdge.End, -5.0, durationSeconds: 60.0);
        Assert.Equal(11.95, item.StartSeconds, precision: 3);
        Assert.Equal(12.0, item.EndSeconds, precision: 3);
    }

    [Fact]
    public void StudioRanges_SettingsJson_RoundTripsAccurately()
    {
        var ranges = new List<StudioRangeItem>
        {
            new(5.1234, 10.5678, enabled: true),
            new(20.0, 25.0, enabled: false),
        };

        string json = StudioRanges.ToSettingsJson(ranges);
        var restored = StudioRanges.FromSettingsJson(json);

        Assert.Equal(2, restored.Count);
        Assert.Equal(5.123, restored[0].StartSeconds, precision: 3);
        Assert.Equal(10.568, restored[0].EndSeconds, precision: 3);
        Assert.True(restored[0].Enabled);
        Assert.False(restored[1].Enabled);
    }

    [Fact]
    public void StudioRenderMath_Peaks_ComputesExpectedBuckets()
    {
        var samples = new float[4800];
        // Spike in the middle
        samples[2400] = 0.85f;
        samples[2401] = -0.92f;

        var peaks = StudioRenderMath.Peaks(samples.AsSpan(), channels: 2, buckets: 10);

        Assert.Equal(10, peaks.Count);
        Assert.True(peaks[5] >= 0.85f);
        Assert.Equal(0f, peaks[0]);
    }

    [Fact]
    public void StudioRenderMath_RmsAndDelta_ReflectsMutedVocalEnergy()
    {
        // 1 second of stereo audio
        int rate = 48000;
        int channels = 2;
        int frames = rate;
        var openMix = new float[frames * channels];
        var gatedMix = new float[frames * channels];

        // Backing bed = 0.2, vocal = 0.2 -> open = 0.4, gated = 0.2
        for (int i = 0; i < openMix.Length; i++)
        {
            openMix[i] = 0.4f;
            gatedMix[i] = 0.2f;
        }

        var ranges = new[] { (0.2, 0.8) };
        var delta = StudioRenderMath.MeasureDelta(gatedMix, openMix, channels, rate, ranges);

        Assert.True(delta.Measured);
        // Half amplitude = -6.02 dB
        Assert.InRange(delta.DeltaDb, -6.5, -5.5);
        Assert.Contains("RMS delta inside gated ranges", delta.Describe());
    }

    [Fact]
    public void LyricLineSpans_ResizeAndPersistence_RoundTripsThroughMetadataStore()
    {
        string path = Path.Combine(_tempDir, "track-metadata.json");
        string key = "Artist/TestTrack";

        var timing = LyricLineSpans.Resize(timeMs: 15000, endMs: 22000);
        var list = LyricLineSpans.With(Array.Empty<LyricLineTiming>(), timing);

        using (var store = new TrackMetadataStore(path))
        {
            store.SetLyricLineTimings(key, list);
            store.Save(); // the store debounces; Save flushes before this instance dies
        }

        // A second store on the same file proves the value was serialised, not
        // just held in the first instance's memory.
        using var reopened = TrackMetadataStore.Open(path);
        var restored = reopened.GetLyricLineTimings(key);

        Assert.Single(restored);
        Assert.Equal(15000, restored[0].TimeMs);
        Assert.Equal(22000, restored[0].EndMs);
    }

    [Fact]
    public void KaraokeNaming_GatedVariant_DiscoveredBesideSource()
    {
        string dir = Path.Combine(_tempDir, "Library");
        Directory.CreateDirectory(dir);
        string source = Path.Combine(dir, "Song.mp3");
        string gated = Path.Combine(dir, "Song.gated.mp3");

        File.WriteAllText(source, "");
        File.WriteAllText(gated, "");

        var variants = KaraokeNaming.DiscoverVariants(source);

        Assert.Contains(AudioVariant.Original, variants);
        Assert.Contains(AudioVariant.Gated, variants);
        Assert.Equal(gated, KaraokeNaming.GatedPathFor(source));
    }

    [Fact]
    public void StudioRanges_RejectsNewerSettingsJsonVersion()
    {
        const string json = "{\"Version\":99,\"Ranges\":[{\"Start\":1.0,\"End\":2.0,\"Enabled\":true}]}";

        Assert.Throws<NotSupportedException>(() => StudioRanges.FromSettingsJson(json));
    }

    [Fact]
    public void Studio_ListsDiscoveredStemsWhenManifestEmpty_AndRefreshesOnWrite()
    {
        string dir = Path.Combine(_tempDir, "Library");
        Directory.CreateDirectory(dir);
        string music = Path.Combine(dir, "Song.mp3");
        string karaoke = Path.Combine(dir, "Song.karaoke.mp3");
        string vocals = Path.Combine(dir, "Song.vocals.mp3");
        File.WriteAllText(music, "");
        File.WriteAllText(karaoke, "");
        File.WriteAllText(vocals, "");

        var db = new JockeyBoxDatabase(Path.Combine(_tempDir, "library.db"));
        db.Initialize();
        var repo = new KaraokeAssetRepository(db);
        long trackId = new TrackRepository(db).Upsert(new TrackRecord
        {
            Path = music,
            PathKey = music,
            Title = "Song",
            AddedUtc = DateTime.UtcNow,
        });

        var track = new TrackEntry
        {
            RelativeKey = "Song",
            RelativePath = "Song.mp3",
            MusicPath = music,
        };
        var settings = new AppSettings();
        using var metadata = new TrackMetadataStore(Path.Combine(_tempDir, "meta.json"));
        var lyrics = new LyricsService(settings);
        using var vm = new KaraokeStudioViewModel(track, settings, metadata, lyrics, repo, trackId);

        // Fresh launch: the manifest is empty, so filename discovery must fill the
        // panel without waiting for the backfill.
        vm.RefreshStemsForTest();
        Assert.Contains(vm.Stems, s => s.Variant == AudioVariant.Karaoke);
        Assert.Contains(vm.Stems, s => s.Variant == AudioVariant.Vocals);

        // The backfill lands ~1 s later, through its own repository instance: the
        // open window must notice without a reopen.
        string gated = Path.Combine(dir, "Song.gated.mp3");
        File.WriteAllText(gated, "");
        repo.Set(new KaraokeAsset
        {
            TrackId = trackId,
            Variant = AudioVariant.Gated,
            Path = gated,
            AddedUtc = DateTime.UtcNow,
            Model = "studio-gate/v1",
            Status = "ready",
            DurationMs = 1000,
        });

        Assert.Contains(vm.Stems, s => s.Variant == AudioVariant.Gated && s.Status == "ready");
    }
}
