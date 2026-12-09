using System;
using System.IO;
using JockeyBox.Library;
using Xunit;

namespace JockeyBox.Tests;

/// <summary>
/// One song can carry several instrumental renders in the same folder, and the
/// directory hands them out unsorted. Which one becomes the source's
/// <see cref="TrackEntry.KaraokePath"/> is therefore a rule, not an accident:
/// <c>.karaoke</c> first, then <c>.gated</c>, then <c>.backing</c>.
/// </summary>
public sealed class KaraokePriorityTests : IDisposable
{
    private const string Source = "Sean Jacobs - Young.mp3";

    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "jb-karaoke-priority-" + Guid.NewGuid().ToString("n"));

    public KaraokePriorityTests()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllBytes(Path.Combine(_root, Source), new byte[] { 0 });
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { /* temp folder */ }
    }

    private string Render(string marker)
    {
        var path = Path.Combine(_root, "Sean Jacobs - Young" + marker + ".mp3");
        File.WriteAllBytes(path, new byte[] { 0 });
        return path;
    }

    private TrackEntry Single()
    {
        var rows = new LibraryScanner(new TagCache()).Scan(_root, _root);
        return Assert.Single(rows);
    }

    [Fact]
    public void Karaoke_render_outranks_gated_and_backing()
    {
        // Written in reverse precedence, so a first-file-wins scan would pick
        // the backing render instead.
        var backing = Render(KaraokeNaming.BackingMarker);
        var gated = Render(KaraokeNaming.GatedMarker);
        var karaoke = Render(KaraokeNaming.Marker);

        var track = Single();

        Assert.Equal(karaoke, track.KaraokePath);
        Assert.NotEqual(gated, track.KaraokePath);
        Assert.NotEqual(backing, track.KaraokePath);
    }

    [Fact]
    public void Gated_render_outranks_backing()
    {
        var backing = Render(KaraokeNaming.BackingMarker);
        var gated = Render(KaraokeNaming.GatedMarker);

        var track = Single();

        Assert.Equal(gated, track.KaraokePath);
        Assert.NotEqual(backing, track.KaraokePath);
    }

    [Fact]
    public void Backing_render_is_the_partner_when_it_is_the_only_one()
    {
        var backing = Render(KaraokeNaming.BackingMarker);

        var track = Single();

        Assert.Equal(backing, track.KaraokePath);
    }
}
