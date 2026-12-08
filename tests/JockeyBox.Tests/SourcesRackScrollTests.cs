using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using JockeyBox.ViewModels;
using JockeyBox.Views;
using Xunit;

namespace JockeyBox.Tests;

/// <summary>
/// The SRC panel's shape as numbers, not as a screenshot: the panel's own frame is not
/// a scroll region, the rack inside it is, and that rack scrolls only when the stages
/// are taller than the row the pane gave it.
///
/// <para><b>Why.</b> The panel used to be one <see cref="ScrollViewer"/> around a
/// caption and the rack card, tuned to 0.7 px of slack. Measured at 1518x900 with the
/// strip named, the frame reported extent 794.6 against a 774.0 viewport: a bar on the
/// panel's frame, which scrolls the caption out from over the rack. A screenshot says
/// "there is a bar today"; these tests say the frame cannot scroll at any height, which
/// is the part a later 1 px addition cannot take away.</para>
///
/// <para>Every read happens on the suite's STA thread (<see cref="UiThread"/>) and is
/// snapshotted into plain values, because a visual is owned by the thread that built
/// it and an assertion on the test thread would be a cross-thread read.</para>
/// </summary>
[Collection(UiThreadCollection.Name)]
public sealed class SourcesRackScrollTests
{
    // The box the dock hands SRC at 1518x900, read off the running app's probe:
    // the pane is 377 wide and 784 tall.
    private const double PaneWidth = 377;
    private const double PaneHeight = 784;

    [Fact]
    public void ThePanelsFrame_isNotAScrollRegion()
    {
        using var rig = Rig.Build(PaneHeight);

        // Exactly one scroll region in the panel, and it is the rack's.
        Assert.Equal(1, rig.ScrollRegions);

        // Walking up from the rack reaches the panel through a Grid and a Border, never
        // through another scroller. If the frame could scroll, the caption could leave
        // the screen while the rack stayed put, which is the defect this replaces.
        Assert.Empty(rig.ScrollRegionsAboveRack);
    }

    [Fact]
    public void TheRack_fitsInTheRealPane_andScrollsOnlyWhenThePaneIsShorter()
    {
        using var atFullHeight = Rig.Build(PaneHeight);
        Assert.Equal(0, atFullHeight.RackScrollable, 1);
        Assert.NotEqual(Visibility.Visible, atFullHeight.RackBar);

        using var shortened = Rig.Build(460);
        Assert.True(shortened.RackScrollable > 100,
            $"expected the rack to overflow a 460 px pane, scrollable {shortened.RackScrollable:0.0}");
        Assert.Equal(Visibility.Visible, shortened.RackBar);

        // The caption is outside the scroll region: it does not move when the rack does.
        Assert.Equal(atFullHeight.CaptionTop, shortened.CaptionTop);
    }

    [Fact]
    public void TheRack_isATabStop_withAName_andPagingMovesIt()
    {
        using var rig = Rig.Build(460, pageDown: true);

        // Reachable without a mouse: a scroll region that is not a tab stop is a hole
        // in the tab order, and one with no accessible name reads as an unlabelled box.
        Assert.True(rig.RackFocusable);
        Assert.True(rig.RackIsTabStop);
        Assert.Equal("Selected strip's stages", rig.RackName);

        // The stock ScrollViewer maps Up/Down/PageUp/PageDown onto these paging calls,
        // so a paging call that moves the offset is the keyboard path in one line.
        Assert.True(rig.OffsetAfterPageDown > 0,
            $"PageDown left the rack at offset {rig.OffsetAfterPageDown:0.0}");
    }

    /// <summary>
    /// A real SRC panel, one named strip selected, laid out at the pane's width and a
    /// stated height. The strip is the one the capture harness stages, so the cards
    /// that decide the rack's height are the ones the pictures show. Every property is
    /// a snapshot taken on the UI thread; the panel itself is kept only to dispose it.
    /// </summary>
    private sealed class Rig : IDisposable
    {
        private readonly MainViewModel _vm;

        private Rig(MainViewModel vm, SourcesPanel panel) => (_vm, Panel) = (vm, panel);

        public SourcesPanel Panel { get; }

        public int ScrollRegions { get; private init; }

        public IReadOnlyList<string> ScrollRegionsAboveRack { get; private init; } = [];

        public double RackScrollable { get; private init; }

        public Visibility RackBar { get; private init; }

        public double CaptionTop { get; private init; }

        public bool RackFocusable { get; private init; }

        public bool RackIsTabStop { get; private init; }

        public string RackName { get; private init; } = "";

        public double OffsetAfterPageDown { get; private init; }

        public static Rig Build(double height, bool pageDown = false) => UiThread.Run(() =>
        {
            var app = Application.Current!;
            if (app.Resources.MergedDictionaries.Count == 0)
            {
                app.Resources.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri("/JockeyBox;component/Themes/Dark.xaml", UriKind.Relative),
                });
            }

            var vm = new MainViewModel();
            var strip = new MicChannelStripViewModel(
                "stub-a", "Shure SM7B (stub)", static (_, _) => { }) { Peak = 0.66, IsOpen = true };
            vm.MicStrips.Clear();
            vm.MicStrips.Add(strip);
            vm.HasMicStripsChanged();
            strip.IsSelected = true;
            vm.SelectedMicStrip = strip;
            vm.BandStrip.Clear();
            vm.BandStrip.Add(strip);
            vm.AreStripControlsOpen = true;

            var panel = new SourcesPanel { DataContext = vm };
            panel.Measure(new Size(PaneWidth, height));
            panel.Arrange(new Rect(0, 0, PaneWidth, height));
            panel.UpdateLayout();

            var rack = (ScrollViewer)panel.FindName("RackScroll");
            var caption = Descendants<TextBlock>(panel)
                .First(t => t.Text.StartsWith("STRIP:", StringComparison.Ordinal));

            double offset = 0;
            if (pageDown)
            {
                rack.PageDown();
                // The offset is applied on the next layout pass, so read it after one.
                panel.UpdateLayout();
                offset = rack.VerticalOffset;
            }

            return new Rig(vm, panel)
            {
                ScrollRegions = Descendants<ScrollViewer>(panel).Count(),
                ScrollRegionsAboveRack = AncestorsOf(rack, panel)
                    .Where(a => a is ScrollViewer)
                    .Select(a => a.GetType().Name)
                    .ToList(),
                RackScrollable = rack.ScrollableHeight,
                RackBar = rack.ComputedVerticalScrollBarVisibility,
                CaptionTop = caption.TransformToAncestor(panel).Transform(new Point(0, 0)).Y,
                RackFocusable = rack.Focusable,
                RackIsTabStop = rack.IsTabStop,
                RackName = AutomationProperties.GetName(rack),
                OffsetAfterPageDown = offset,
            };
        });

        public void Dispose() => UiThread.Run(() => _vm.Dispose());

        /// <summary>Visual ancestors of <paramref name="element"/>, stopping at the panel.</summary>
        private static IEnumerable<DependencyObject> AncestorsOf(DependencyObject element, DependencyObject stopAt)
        {
            for (DependencyObject? walk = VisualTreeHelper.GetParent(element);
                 walk != null && !ReferenceEquals(walk, stopAt);
                 walk = VisualTreeHelper.GetParent(walk))
            {
                yield return walk;
            }
        }

        private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
        {
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is T match) yield return match;
                foreach (var nested in Descendants<T>(child)) yield return nested;
            }
        }
    }
}
