using System;
using System.IO;
using JockeyBox.Library;
using Xunit;

namespace JockeyBox.Tests;

/// <summary>
/// A render this app writes beside its source is a take, not a song. The scanner
/// used to import ".vocals" (and would take ".backing"/".gated" too) as a track
/// of its own, next to the source that already owns the song.
/// </summary>
public sealed class KaraokeVariantScanTests : IDisposable
{
    private const string Source = "Sean Jacobs - Young.mp3";

    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "jb-variant-scan-" + Guid.NewGuid().ToString("n"));

    public KaraokeVariantScanTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { /* temp folder */ }
    }

    [Fact]
    public void SourcePlusEveryRender_YieldsExactlyOneTrack()
    {
        File.WriteAllBytes(Path.Combine(_root, Source), new byte[] { 0 });
        File.WriteAllBytes(Path.Combine(_root, "Sean Jacobs - Young.karaoke.mp3"), new byte[] { 0 });
        File.WriteAllBytes(Path.Combine(_root, "Sean Jacobs - Young.backing.mp3"), new byte[] { 0 });
        File.WriteAllBytes(Path.Combine(_root, "Sean Jacobs - Young.vocals.mp3"), new byte[] { 0 });
        File.WriteAllBytes(Path.Combine(_root, "Sean Jacobs - Young.gated.mp3"), new byte[] { 0 });

        var rows = new LibraryScanner(new TagCache()).Scan(_root, _root);

        var track = Assert.Single(rows);
        Assert.Equal("Sean Jacobs - Young", track.RelativeKey);
        Assert.Equal(Path.Combine(_root, Source), track.MusicPath);
    }
}
