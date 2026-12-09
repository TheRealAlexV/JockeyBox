using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using JockeyBox.Library;
using NAudio.Wave;
using Xunit;

namespace JockeyBox.Tests;

/// <summary>
/// Every render this app writes beside a source - ".karaoke", ".backing",
/// ".vocals", ".gated" - is a take of that song, never a song of its own. The
/// scanner used to import ".vocals" (and only skip ".karaoke"), so a pipeline
/// output showed up in the library as a second track next to its source.
///
/// <para>A vocals file must also never become the <see cref="TrackEntry.KaraokePath"/>
/// of its source: a karaoke pair loaded with a vocals file on deck A would play
/// the vocals as if they were the instrumental.</para>
/// </summary>
public sealed class VocalsLibraryTests : IDisposable
{
    private const string SourceName = "Song.wav";
    private const string KaraokeName = "Song.karaoke.wav";
    private const string BackingName = "Song.backing.wav";
    private const string VocalsName = "Song.vocals.wav";
    private const string GatedName = "Song.gated.wav";

    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "jb-vocals-" + Guid.NewGuid().ToString("n"));

    private readonly TagCache _tags = new();

    public VocalsLibraryTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { /* temp folder */ }
    }

    [Fact]
    public void BothFilesPresent_KaraokeIsTheSidecar_AndVocalsIsNoRow()
    {
        string music = WriteTrack(SourceName, "Fernando", "ABBA", "Arrival");
        string karaoke = WriteTrack(KaraokeName, "Fernando", "ABBA", "Arrival");
        WriteTrack(VocalsName, "Fernando", "ABBA", "Arrival");

        var rows = Scan();

        var pair = Assert.Single(rows, r => r.RelativeKey == "Song");
        Assert.Equal(music, pair.MusicPath);
        Assert.Equal(karaoke, pair.KaraokePath);

        // The vocals render is neither a row of its own nor the instrumental.
        Assert.DoesNotContain(rows, r => IsVocals(r.KaraokePath));
        Assert.Single(rows);
    }

    [Fact]
    public void SourcePlusEveryRender_YieldsExactlyOneTrack()
    {
        WriteTrack(SourceName, "Fernando", "ABBA", "Arrival");
        WriteTrack(KaraokeName, "Fernando", "ABBA", "Arrival");
        WriteTrack(BackingName, "Fernando", "ABBA", "Arrival");
        WriteTrack(VocalsName, "Fernando", "ABBA", "Arrival");
        WriteTrack(GatedName, "Fernando", "ABBA", "Arrival");

        var rows = Scan();

        var row = Assert.Single(rows);
        Assert.Equal("Song", row.RelativeKey);
        Assert.EndsWith(SourceName, row.MusicPath);
    }

    [Fact]
    public void Rescan_DoesNotGrowAColumnPerRender()
    {
        WriteTrack(SourceName, "Fernando", "ABBA", "Arrival");
        WriteTrack(KaraokeName, "Fernando", "ABBA", "Arrival");
        WriteTrack(VocalsName, "Fernando", "ABBA", "Arrival");

        Assert.Single(Scan());
        Assert.Single(Scan());
    }

    // ---- a legacy split library: a render in the karaoke root is no row ----

    [Fact]
    public void SplitLayout_VocalsUnderTheKaraokeRoot_IsNoRow()
    {
        string musicRoot = Path.Combine(_root, "music");
        string karaokeRoot = Path.Combine(_root, "karaoke");
        Directory.CreateDirectory(musicRoot);
        Directory.CreateDirectory(karaokeRoot);

        WriteTrack(Path.Combine("music", SourceName), "Fernando", "ABBA", "Arrival");
        WriteTrack(Path.Combine("karaoke", KaraokeName), "Fernando", "ABBA", "Arrival");
        WriteTrack(Path.Combine("karaoke", VocalsName), "Fernando", "ABBA", "Arrival");

        var rows = Scan(musicRoot, karaokeRoot);

        var row = Assert.Single(rows);
        Assert.EndsWith(SourceName, row.MusicPath);
        Assert.DoesNotContain(rows, r => IsVocals(r.KaraokePath));
    }

    // ---- fixtures ---------------------------------------------------------

    private List<TrackEntry> Scan(string? musicRoot = null, string? karaokeRoot = null)
    {
        musicRoot ??= _root;
        karaokeRoot ??= _root;
        return new LibraryScanner(_tags).Scan(musicRoot, karaokeRoot);
    }

    /// <summary>Write a silent WAV at the given relative path, tagged like a real track.</summary>
    private string WriteTrack(string relativePath, string title, string artist, string album)
    {
        string path = Path.Combine(_root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        var format = WaveFormat.CreateIeeeFloatWaveFormat(48_000, 2);
        using (var writer = new WaveFileWriter(path, format))
            writer.WriteSamples(new float[4_800 * 2], 0, 4_800 * 2);

        using (var file = TagLib.File.Create(path))
        {
            var tag = file.GetTag(TagLib.TagTypes.Id3v2, true)!;
            tag.Title = title;
            tag.Performers = new[] { artist };
            tag.Album = album;
            file.Save();
        }

        return path;
    }

    private static bool IsVocals(string? path) =>
        path != null && path.EndsWith(".vocals.wav", StringComparison.OrdinalIgnoreCase);
}
