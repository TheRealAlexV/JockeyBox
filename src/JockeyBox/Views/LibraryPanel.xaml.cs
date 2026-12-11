using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using JockeyBox.Library;
using JockeyBox.ViewModels;

namespace JockeyBox.Views;

/// <summary>
/// The catalogue pane: LIBRARY and QUEUE. Its XAML is the block that used to sit
/// inside MainWindow as <c>LibraryPane</c>; this file carries the three behaviours
/// that block needs, which used to live in the window's code-behind.
///
/// <para>The panel is built by <see cref="Shell.PanelCatalog"/> and inherits its
/// DataContext from whatever hosts it (the dock, or its own window), so nothing here
/// holds a view-model reference - the window keeps owning the view model.</para>
/// </summary>
public partial class LibraryPanel : UserControl
{
    private bool _seamBound;
    private bool _layoutFocusBound;

    public LibraryPanel()
    {
        InitializeComponent();

        // TreeView.SelectedItem is read-only, so the view model is fed from here.
        // The list's selection needs no handler: it is a two-way binding to the
        // view model's flat-row slot.
        TrackTree.SelectedItemChanged += (_, e) =>
        {
            if (e.NewValue is BrowserNode node && DataContext is MainViewModel vm)
                vm.SelectedTreeNode = node;
        };

        // A row the view model selects (a rebuild carrying the selection across,
        // or a layout switch) has to be brought on screen: ListView only scrolls
        // for selection it drove itself.
        LibraryList.SelectionChanged += (_, e) =>
        {
            if (e.AddedItems.Count == 1 && e.AddedItems[0] is not null)
                LibraryList.ScrollIntoView(e.AddedItems[0]);
        };

        // The playlist rail's seam. Bound on Loaded rather than here because the dock
        // and a popped-out window both set the DataContext after construction, and the
        // settings object comes from the view model. Try at Loaded and again on every
        // DataContext change, so a host that sets the context late still binds; bound
        // once, so reopening the panel cannot reset a position the operator dragged.
        Loaded += (_, _) => TryBindSeam();
        DataContextChanged += (_, _) => TryBindSeam();

        // Switching to the list should land the keyboard in it, not leave focus on
        // the button that was clicked. Bound the same way as the seam: the host sets
        // the DataContext after construction, and only once.
        Loaded += (_, _) => TryBindLayoutFocus();
        DataContextChanged += (_, _) => TryBindLayoutFocus();
    }

    private void TryBindLayoutFocus()
    {
        if (_layoutFocusBound || DataContext is not MainViewModel vm) return;
        _layoutFocusBound = true;

        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(MainViewModel.Layout) || !vm.IsListLayout) return;

            // Deferred to Loaded: the rebuild that carried the selection across ran
            // while the list was still collapsed, so ScrollIntoView had nothing to
            // measure. By Loaded the list is laid out and can take focus.
            Dispatcher.BeginInvoke(new Action(() =>
            {
                LibraryList.Focus();
                if (LibraryList.SelectedItem is { } row) LibraryList.ScrollIntoView(row);
            }), System.Windows.Threading.DispatcherPriority.Loaded);
        };
    }

    private void TryBindSeam()
    {
        if (_seamBound || DataContext is not MainViewModel vm) return;
        _seamBound = true;
        // 260 px is as far as the rail goes, not the 320 it used to ask for: the pane
        // ceiling is 660 at the default window (DockPanelHost.CentreFloor), the table
        // keeps its 350 px minimum and the seam costs 12, so the rail tops out near
        // 280 - a 320 request was unreachable and the drag stopped at the table floor.
        // 260 is readable and reachable once the dock is widened.
        PlaylistSeam.BindColumn(PlaylistColumn, 120, 260, "lib.playlists",
                                "Resize the playlist rail", vm.SettingsRef, otherMin: 350);
    }

    private void OnTrackDoubleClick(object sender, MouseButtonEventArgs e)
    {
        var item = FindAncestor<TreeViewItem>(e.OriginalSource as DependencyObject);
        if (item?.DataContext is BrowserNode node && !node.IsFolder && DataContext is MainViewModel vm)
            vm.LoadSelectedTreeTrackCommand.Execute(null);
    }

    /// <summary>WPF does not select rows on right-click; do it so the context menu targets the row under the cursor.</summary>
    private void OnTrackRightClick(object sender, MouseButtonEventArgs e)
    {
        var item = FindAncestor<TreeViewItem>(e.OriginalSource as DependencyObject);
        if (item != null) item.IsSelected = true;
    }

    // ---- the flat detailed list ------------------------------------------
    //
    // The list needs the same three gestures the tree has, and nothing more:
    // open on double-click, select before the context menu opens, and Enter on
    // the keyboard. Its selection is a plain two-way binding to the view model,
    // so there is no SelectedItemChanged handler beside the tree's.

    private void OnListDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (FindAncestor<ListViewItem>(e.OriginalSource as DependencyObject) != null
            && DataContext is MainViewModel vm)
        {
            vm.LoadSelectedTreeTrackCommand.Execute(null);
        }
    }

    private void OnListRightClick(object sender, MouseButtonEventArgs e)
    {
        var item = FindAncestor<ListViewItem>(e.OriginalSource as DependencyObject);
        if (item != null) item.IsSelected = true;
    }

    /// <summary>
    /// Enter loads the row, like a double-click. The list navigates with the arrow
    /// keys and Home/End on its own; this is the missing "and play it" key.
    /// </summary>
    private void OnListKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || DataContext is not MainViewModel vm) return;
        vm.LoadSelectedTreeTrackCommand.Execute(null);
        e.Handled = true;
    }

    /// <summary>
    /// Harness hook: move the playlist seam as the end of a drag would. Reached from
    /// <c>MainWindow.MoveSeam</c> so <c>--uishot-seam lib.playlists=200</c> exercises
    /// the same clamp and persistence as the pointer.
    /// </summary>
    internal bool MoveSeam(string seam, double size)
    {
        if (seam != "lib.playlists" || !_seamBound) return false;
        PlaylistSeam.MoveTo(size);
        return true;
    }

    private static T? FindAncestor<T>(DependencyObject? node) where T : DependencyObject
    {
        while (node != null)
        {
            if (node is T match) return match;
            node = VisualTreeHelper.GetParent(node);
        }
        return null;
    }
}
