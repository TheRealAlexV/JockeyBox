using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Data;
using JockeyBox.Library;
using JockeyBox.Settings;
using JockeyBox.ViewModels;
using Xunit;

namespace JockeyBox.Tests;

/// <summary>
/// The LIBRARY tab's two complaints, pinned as behaviour rather than as wiring:
/// a sort that orders every row, and expand/collapse that reaches every depth.
///
/// <para><b>The sort.</b> The strip was always wired; the order it produced was
/// confined to the leaves of one album, because the tree's groups are alphabetical
/// by construction. So the assertion here is not "the sort field was stored" - it
/// is "the comparer the flat list is given puts these six rows in this order",
/// read from the very <see cref="ListCollectionView.CustomSort"/> the list binds.
/// The strip is driven through <see cref="TrackListView"/>, which is what the
/// operator's combo box writes to, so a break in the middle of that path fails.</para>
///
/// <para><b>Expand all.</b> The old handler wrote <c>TreeViewItem.IsExpanded</c>
/// on realised containers: level 3 and every off-screen root were skipped. These
/// assert the model - <see cref="BrowserNode.IsExpanded"/> at every depth - because
/// that is what the tree's two-way binding reads.</para>
/// </summary>
[Collection(nameof(JockeyBoxHomeCollection))]
public sealed class LibraryBrowserTests : IDisposable
{
    private readonly string _home;
    private readonly HomeLease _lease;

    public LibraryBrowserTests()
    {
        _home = Path.Combine(Path.GetTempPath(), "jb-browser-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_home);
        _lease = HomeLease.Enter(_home, nameof(LibraryBrowserTests));
    }

    public void Dispose()
    {
        _lease.Dispose();
        try { Directory.Delete(_home, recursive: true); }
        catch (IOException) { /* settings.json may still be held for a moment */ }
    }

    // ------------------------------------------------------------- the flat list

    [Theory]
    // Track name: the one field a tree cannot express as a whole-list order.
    [InlineData(TrackSortField.TrackName, false, "Alpha,Bravo,Charlie,Delta")]
    [InlineData(TrackSortField.TrackName, true, "Delta,Charlie,Bravo,Alpha")]
    // Artist: the field the tree's groups are named by, both ways.
    [InlineData(TrackSortField.Artist, false, "Alpha,Charlie,Delta,Bravo")]
    [InlineData(TrackSortField.Artist, true, "Bravo,Delta,Charlie,Alpha")]
    [InlineData(TrackSortField.Bpm, false, "Delta,Bravo,Alpha,Charlie")]
    [InlineData(TrackSortField.Bpm, true, "Charlie,Alpha,Bravo,Delta")]
    // Camelot numbers, so 1A < 3B < 8A < 11A is the order a key column implies.
    [InlineData(TrackSortField.Key, false, "Charlie,Delta,Bravo,Alpha")]
    [InlineData(TrackSortField.Key, true, "Alpha,Bravo,Delta,Charlie")]
    [InlineData(TrackSortField.Length, false, "Charlie,Alpha,Bravo,Delta")]
    [InlineData(TrackSortField.Length, true, "Delta,Bravo,Alpha,Charlie")]
    public void StripChoice_OrdersEveryRowInTheFlatList(
        TrackSortField field, bool descending, string expected)
    {
        var vm = UiThread.Run(() => new MainViewModel());

        // The list layout is what makes the strip's field a whole-list order.
        UiThread.Run(() => vm.Layout = LibraryLayout.List);

        // Exactly what the combo box and the direction button write.
        UiThread.Run(() =>
        {
            vm.LibraryView.SortField = field;
            vm.LibraryView.SortDescending = descending;
        });

        var comparer = UiThread.Run(() =>
            ((ListCollectionView)vm.LibraryRowsView).CustomSort);

        // Apply the list's own comparer to the fixture, through the same view type
        // the panel binds, and read back what the operator would see.
        var rows = SampleRows();
        var order = UiThread.Run(() =>
        {
            var view = new ListCollectionView(rows) { CustomSort = comparer };
            return view.Cast<TrackEntry>().Select(t => t.Title).ToArray();
        });

        Assert.Equal(expected.Split(','), order);
    }

    [Fact]
    public void ListLayout_IsItsOwnPersistedState_AndKeepsTheTreeOnes()
    {
        var vm = UiThread.Run(() => new MainViewModel());

        UiThread.Run(() => vm.Layout = LibraryLayout.List);
        Assert.Equal(LibraryLayout.List, vm.SettingsRef.LibraryLayout);
        Assert.True(vm.IsListLayout);
        Assert.False(vm.IsTreeLayout);

        // The two tree states still round-trip through the same setting.
        UiThread.Run(() => vm.Layout = LibraryLayout.Path);
        Assert.Equal(LibraryLayout.Path, vm.SettingsRef.LibraryLayout);
        Assert.True(vm.IsTreeLayout);

        UiThread.Run(() => vm.Layout = LibraryLayout.ArtistAlbum);
        Assert.Equal(LibraryLayout.ArtistAlbum, vm.SettingsRef.LibraryLayout);
    }

    [Fact]
    public void SwitchingLayout_KeepsTheSearchText()
    {
        var vm = UiThread.Run(() => new MainViewModel());

        // The filter box is the strip: it writes its text into SearchText.
        UiThread.Run(() => vm.LibraryView.FilterText = "abba");
        Assert.Equal("abba", vm.SearchText);

        UiThread.Run(() => vm.Layout = LibraryLayout.List);
        Assert.Equal("abba", vm.SearchText);
        Assert.Equal("abba", vm.LibraryView.FilterText);

        // And back: the tree filters by the same query it was left with.
        UiThread.Run(() => vm.Layout = LibraryLayout.Path);
        Assert.Equal("abba", vm.SearchText);
    }

    [Fact]
    public void TreeMode_SaysWhatTheSortCannotDoInTheList()
    {
        var vm = UiThread.Run(() => new MainViewModel());
        UiThread.Run(() => vm.Layout = LibraryLayout.ArtistAlbum);

        // BPM has no group meaning, so the tree says where it applies instead of
        // appearing to do nothing when the rows barely move.
        UiThread.Run(() => vm.LibraryView.SortField = TrackSortField.Bpm);
        Assert.Contains("LIST", vm.SortScopeHint);

        // Artist IS the tree's group order, so there is nothing to explain.
        UiThread.Run(() => vm.LibraryView.SortField = TrackSortField.Artist);
        Assert.Equal("", vm.SortScopeHint);

        // And in the flat list every field is a whole-list order.
        UiThread.Run(() => vm.Layout = LibraryLayout.List);
        UiThread.Run(() => vm.LibraryView.SortField = TrackSortField.Key);
        Assert.Equal("", vm.SortScopeHint);
    }

    // ----------------------------------------------------------- expand / collapse

    [Fact]
    public void ExpandAll_OpensEveryFolderAtEveryDepth()
    {
        var vm = UiThread.Run(() => new MainViewModel());
        var forest = InstallForest(vm);

        UiThread.Run(() => vm.ExpandAllCommand.Execute(null));

        Assert.Empty(Mismatches(forest, expanded: true));
        Assert.True(vm.IsAllExpanded);
        Assert.Equal("\u2B06 Collapse all", vm.ExpandAllLabel);
    }

    [Fact]
    public void CollapseAll_ClosesEveryFolderAtEveryDepth()
    {
        var vm = UiThread.Run(() => new MainViewModel());
        var forest = InstallForest(vm);

        // Start from an open tree so closing is a real change, not a no-op.
        UiThread.Run(() => vm.ExpandAllCommand.Execute(null));
        Assert.Empty(Mismatches(forest, expanded: true));

        UiThread.Run(() => vm.CollapseAllCommand.Execute(null));

        Assert.Empty(Mismatches(forest, expanded: false));
        Assert.False(vm.IsAllExpanded);
        Assert.Equal("\u2B07 Expand all", vm.ExpandAllLabel);
    }

    [Fact]
    public void ToggleExpandAll_FollowsItsOwnLabel()
    {
        var vm = UiThread.Run(() => new MainViewModel());
        var forest = InstallForest(vm);

        UiThread.Run(() => vm.ToggleExpandAllCommand.Execute(null));
        Assert.Empty(Mismatches(forest, expanded: true));

        UiThread.Run(() => vm.ToggleExpandAllCommand.Execute(null));
        Assert.Empty(Mismatches(forest, expanded: false));
    }

    [Fact]
    public void ExpandAll_DoesNotTouchLeaves()
    {
        var vm = UiThread.Run(() => new MainViewModel());
        InstallForest(vm);

        UiThread.Run(() => vm.ExpandAllCommand.Execute(null));

        // A leaf has no children to reveal; opening the strip of a song row would
        // make the tree draw an expander that opens nothing.
        Assert.All(Leaves(vm.BrowserRoots), leaf => Assert.False(leaf.IsExpanded));
    }

    // ------------------------------------------------------------------ fixtures

    /// <summary>
    /// Four rows with distinct values in every field the library strip offers, so
    /// a comparer that silently falls back to the title cannot pass.
    /// </summary>
    private static List<TrackEntry> SampleRows() => new()
    {
        Row("Alpha", artist: "Ann", bpm: 128, key: "11A", minutes: 3),
        Row("Bravo", artist: "Zed", bpm: 100, key: "8A", minutes: 4),
        Row("Charlie", artist: "Bob", bpm: 140, key: "1A", minutes: 2),
        Row("Delta", artist: "Mia", bpm: 90, key: "3B", minutes: 5),
    };

    private static TrackEntry Row(
        string title, string artist, double bpm, string key, double minutes) => new()
    {
        RelativeKey = title.ToLowerInvariant(),
        RelativePath = artist.ToLowerInvariant() + "/" + title + ".mp3",
        Title = title,
        Artist = artist,
        Bpm = bpm,
        Key = key,
        Duration = TimeSpan.FromMinutes(minutes),
    };

    /// <summary>
    /// A four-level forest attached to the view model's own root collection, so the
    /// commands walk exactly the tree the panel binds. Levels: artist → album →
    /// disc folder → leaf, which is one deeper than the old container walk reached.
    /// </summary>
    private static List<BrowserNode> InstallForest(MainViewModel vm)
    {
        var forest = new List<BrowserNode>();

        for (var a = 0; a < 2; a++)
        {
            var artist = new BrowserNode("Artist " + a) { Key = "artist:" + a };
            for (var b = 0; b < 3; b++)
            {
                var album = new BrowserNode("Album " + b) { Key = artist.Key + "/" + b };
                for (var c = 0; c < 2; c++)
                {
                    var disc = new BrowserNode("Disc " + c) { Key = album.Key + "/" + c };
                    disc.Children.Add(BrowserNode.FromTrack(
                        Row("Song " + a + b + c, "Artist " + a, 120, "8A", 3),
                        disc.Key + "/track"));
                    album.Children.Add(disc);
                }
                artist.Children.Add(album);
            }

            // A sibling leaf directly under the artist, so "folders only" is not
            // accidentally satisfied by "everything below an album".
            artist.Children.Add(BrowserNode.FromTrack(
                Row("Loose " + a, "Artist " + a, 120, "8A", 3), artist.Key + "/loose"));
            forest.Add(artist);
        }

        UiThread.Run(() =>
        {
            foreach (var root in forest) vm.BrowserRoots.Add(root);
        });

        return forest;
    }

    /// <summary>Every folder whose state disagrees with the expectation, named for the failure message.</summary>
    private static List<string> Mismatches(IEnumerable<BrowserNode> forest, bool expanded)
    {
        var wrong = new List<string>();

        void Walk(BrowserNode node, string path)
        {
            if (!node.IsFolder) return;
            if (node.IsExpanded != expanded) wrong.Add(path);
            var i = 0;
            foreach (var child in node.Children) Walk(child, path + "/" + i++);
        }

        foreach (var root in forest) Walk(root, root.Name);
        return wrong;
    }

    private static IEnumerable<BrowserNode> Leaves(IEnumerable<BrowserNode> nodes)
    {
        foreach (var node in nodes)
        {
            if (!node.IsFolder) yield return node;
            foreach (var leaf in Leaves(node.Children)) yield return leaf;
        }
    }
}
