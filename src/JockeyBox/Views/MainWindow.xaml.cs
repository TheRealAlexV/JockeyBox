using System.ComponentModel;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using JockeyBox.Activity;
using JockeyBox.Library;
using JockeyBox.Playback;
using JockeyBox.Separation;
using JockeyBox.Settings;
using JockeyBox.Tools;
using JockeyBox.ViewModels;
using JockeyBox.Views.Shell;

namespace JockeyBox.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    /// <summary>True while the modal Settings dialog owns the UI; blocks a second open.</summary>
    private bool _settingsOpen;

    /// <summary>
    /// The one About window, or null when none is open. Modeless and single-instance:
    /// a second request focuses this instead of building a duplicate.
    /// </summary>
    private AboutWindow? _about;

    // The console's own actions ("Clear finished", per-job Cancel, the clipboard
    // buttons) live with the console in Views/ActivityPanel.xaml.cs: they act on
    // ActivityFeed.Shared, and a popped-out panel is a different window, so a
    // command that only existed here left them dead outside the dock.

    public MainWindow()
    {
        InitializeComponent();
        _vm = new MainViewModel();
        DataContext = _vm;

        // The dock's panels remember their width and their window rectangle in the
        // same settings object the view model owns: a second AppSettings.Load() here
        // would be a second copy whose saves overwrite the first.
        PanelHost.Bind(_vm.SettingsRef);
        PanelHost.PoppedOut += OnPanelPoppedOut;

        // The centre column's seams. C1 (playlists against tracks) lives inside
        // LibraryPanel and wires itself there, because that panel is also hosted in
        // a popped-out window where this window is not in the tree. The deck block's
        // three seams, the waveform's, and the activity console's are bound here. No
        // seam invents a position: with nothing stored the layout's own size stands,
        // so a fresh install looks exactly as before.
        // Bind first, then read: binding drops a stored value that sits on a bound,
        // and the band's own copy has to agree with the file, not with the value that
        // was just rejected.
        WaveformSeam.BindRow(WaveformRow, WaveformRow.MinHeight, WaveformBandMax,
                             "waveform", "Resize the waveform strip", _vm.SettingsRef);
        _waveformSeam = _vm.SettingsRef.Seam("waveform");
        TransportSeam.BindRow(TransportRow, TransportRow.MinHeight, 220,
                              "cards.transport", "Resize the transport", _vm.SettingsRef);
        CrossfaderSeam.BindRow(CrossfaderRow, CrossfaderRow.MinHeight, 180,
                               "transport.crossfader", "Resize the crossfader",
                               _vm.SettingsRef);
        // A dragged waveform band is a preference: it wins over the automatic fill,
        // including when it is taller than the window (the shell then scrolls). A
        // drag that lands exactly on the floor is stored as the floor value, not 0:
        // 0 means "fill the room", which would spring the strip back open.
        WaveformSeam.Changed += (_, value) =>
        {
            _waveformSeam = value;
            ApplyWaveformBand();
        };

        // The console at the foot of the column. Its seam works like the others: a
        // drag pins a pixel height, and with nothing stored the band takes every
        // pixel the deck block does not need (ApplyActivityBand).
        ActivitySeam.BindRow(ActivityRow, ActivityRow.MinHeight, ActivityBandMax,
                             "activity", "Resize the activity console", _vm.SettingsRef);
        _activitySeam = _vm.SettingsRef.Seam("activity");
        ActivitySeam.Changed += (_, value) =>
        {
            _activitySeam = value;
            ApplyActivityBand();
        };

        // The cards change size on a window resize, a dock drag or the cue row
        // folding its readouts under the bank: that is when the measured floors have
        // to be taken again.
        DeckCardsHost.SizeChanged += (_, _) => _floorsDirty = true;

        // Adopt the saved talk-over mic (device, gain, monitor) and start the
        // peak meter. The transport may not have an engine yet; this is a no-op
        // then and the settings dialog path re-applies it.
        _vm.InitializeMic();

        // MON: the header's switch and the two deck sends. Same shape as the mic -
        // adopt the saved state, then push it to the engine.
        _vm.InitializeMonitor();

        // LOW / MID / HIGH: the mix EQ between the deck cards. Same shape again, and
        // before the first block is rendered, so a persisted mix is already in
        // circuit rather than waiting for the first drag.
        _vm.InitializeEq();

        // Play/Pause glyph follows VM changes; each deck card owns its waveform.
        UpdatePlayGlyph();
        // The transport row's link and sync switches, and the cue banks, are wired
        // from a partial beside MainViewModel; its constructor belongs to another
        // lane, so the window is what calls the init hook.
        Loaded += (_, _) => _vm.InitializeDeckUi();
        // Endpoint enumeration is off the UI thread and out of the view model's
        // constructor: resolving each device's FriendlyName crosses COM and can
        // take seconds, which used to block start-up long enough for the UI
        // watchdog to kill the process.
        Loaded += async (_, _) => await _vm.RefreshDevicesAsync();
        // Listen for endpoints arriving/leaving from now on: registration is
        // explicit so every start has a matching unregister in Dispose.
        Loaded += (_, _) => _vm.StartDeviceWatch();
        // Start the watchdog clock only now that a frame has rendered: the
        // 8000 ms budget is for a wedged UI thread, not for start-up work.
        ContentRendered += (_, _) => UiWatchdog.Arm();

        // Give the browser row a definite height (see OnShellLayoutChanged). The shell
        // scrolls, so its content is measured at infinite height; that is what turned
        // the track table into a list that realized every row. Writes only when the
        // number it computes changes, so it settles after one extra layout pass.
        LayoutUpdated += OnShellLayoutChanged;
        _vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.IsPlaying)) UpdatePlayGlyph();
            // A pair load swaps the pads the A strip reads its markers from.
            else if (e.PropertyName == nameof(MainViewModel.PairCues))
            {
                HookCueSlots(_vm.PairCues?.Slots);
                DrawDeckWaveforms();
            }
        };
        _vm.DeckA.PropertyChanged += OnDeckPropertyChanged;
        _vm.DeckB.PropertyChanged += OnDeckPropertyChanged;

        // Seek bar: suspend timer updates while the user is interacting, then
        // commit the seek on release. Preview events cover both thumb drags
        // and click-to-position (IsMoveToPointEnabled).
        SeekBar.PreviewMouseLeftButtonDown += (_, _) => _vm.BeginSeek();
        SeekBar.PreviewMouseLeftButtonUp += (_, _) => _vm.EndSeek(SeekBar.Value);
        SeekBar.AddHandler(Thumb.DragCompletedEvent,
            new DragCompletedEventHandler((_, _) => _vm.EndSeek(SeekBar.Value)));

        // Karaoke generation flows that need dialogs.
        _vm.SettingsRequested += () => OpenSettings();
        _vm.EngineInstallRequested += OnEngineInstallRequested;
        _vm.DownloadsRequested += RevealConsoleDownloads;

        // The queue's status line and cache figures used to tick only while the
        // (now deleted) DownloadsWindow was open; the docked console is always
        // there, so the main window owns the polling lifetime instead.
        _vm.Downloads.StartPolling();
        Closed += (_, _) => _vm.Downloads.StopPolling();

        // "Clear finished" now watches the feed from the console itself: the panel
        // that offers the button owns the hook (see Views/ActivityPanel.xaml.cs).

        // The catalogue pane's TreeView selection is wired inside LibraryPanel now: the
        // block that held the tree moved out of this window, and a panel owns its own
        // controls (see Views/LibraryPanel.xaml.cs).

        // The context menu is the shared one from Views/Shared/TrackMenu.xaml:
        // its "Make Karaoke Version" entry is a command bound to the tree's
        // TrackMenu capabilities, so it needs no menu-open handler here.

        // The hotkey layer needs a window handle, and the view model is built
        // before one exists; SourceInitialized is the first moment it is there.
        SourceInitialized += (_, _) => _vm.AttachHotkeyWindow(this);

        // Soundboard pad binding: while a pad is capturing, the next chord is
        // consumed here before any window/command binding can act on it.
        PreviewKeyDown += OnSoundboardHotkeyCapture;

        Closed += (_, _) => CloseViewModel();
    }

    /// <summary>
    /// The waveform strip's ceiling, in pixels. A guard for very tall screens and
    /// for a deliberate drag, not a working position: the strip normally sits at
    /// <see cref="WaveformBandDefault"/> and the activity console takes the slack.
    /// </summary>
    private const double WaveformBandMax = 900;

    /// <summary>
    /// The strip's height while the operator has not dragged it: the 84 px their own
    /// settings pin today. Slack goes to the activity console, not here.
    /// </summary>
    private const double WaveformBandDefault = 84;

    /// <summary>
    /// Ceiling on the drawn waveform itself, in pixels. It has to keep up with the
    /// band cap or a taller band would sit half-empty: the 900 cap leaves each lane
    /// ~446 px, so 460 lets the shape fill the box at every working size. The shape,
    /// not the box, is what the operator reads.
    /// </summary>
    private const double WaveformDrawMax = 460;

    /// <summary>What one seam row costs the column it splits (12 px bar + 4 margin).</summary>
    private const double SeamRow = 16;

    /// <summary>
    /// The activity console's ceiling. Above this the list is mostly empty ground, and
    /// the console is a band at the foot of the column, not the point of the window.
    /// </summary>
    private const double ActivityBandMax = 560;

    /// <summary>Clearance kept under a measured band so rounding cannot clip it.</summary>
    private const double BandRoundingSlack = 2;

    /// <summary>The marker the cue row's readout block carries, so the size handler
    /// can find its sibling inside the shared template.</summary>
    private const string CueReadoutTag = "cue-readout";

    /// <summary>Under this card width the cue readouts drop below the bank.</summary>
    private const double CueReadoutBreakpoint = 560;

    /// <summary>The operator's C4 position, 0 while the strip follows the layout.</summary>
    private double _waveformSeam;

    /// <summary>The console's pinned height, 0 while it takes the leftover.</summary>
    private double _activitySeam;

    /// <summary>Set when a measured floor has to be taken again (first pass, resize).</summary>
    private bool _floorsDirty = true;

    private void OnShellLayoutChanged(object? sender, EventArgs e)
    {
        var shellRows = ShellGrid.RowDefinitions;
        if (shellRows.Count < 2) return;
        PanelHost.FitToWindow();
        UpdateMeasuredFloors();
        UpdateDeckBlockFloor();
        ApplyWaveformBand();
        ApplyActivityBand();

        PanelHost.SetBodyHeight(BodyHeight());
    }

    /// <summary>
    /// Size the waveform strip: the operator's pinned height if there is one,
    /// otherwise <see cref="WaveformBandDefault"/>. Always between its own
    /// <see cref="WaveformRow"/> floor and <see cref="WaveformBandMax"/>.
    ///
    /// <para><b>Why a default and not "fill the room".</b> Two bands cannot both
    /// absorb the same slack. The operator's rule is that the activity console is the
    /// panel that expands to fill space (see <see cref="ApplyActivityBand"/>), so the
    /// strip holds a fixed height of its own and a taller window grows the console.
    /// 84 px is the value the operator's own settings already pin, so a fresh install
    /// and their install draw the same strip.</para>
    ///
    /// <para><b>Why a row height at all.</b> <c>ShellScroll</c> measures its content
    /// at infinite height, and a content-sized row would take whatever the canvases
    /// ask for; the pixel height is what gives the peaks a definite box. A drag stays
    /// free both ways and may exceed the window's room: the shell scrolls instead of
    /// clamping it, and the console gives up height down to its floor first.</para>
    ///
    /// <para>It is written only when it changes, so it settles after the first pass
    /// that has a viewport.</para>
    /// </summary>
    private void ApplyWaveformBand()
    {
        if (BodyHeight() <= 0) return;

        double wanted = _waveformSeam > 0 ? _waveformSeam : WaveformBandDefault;
        double band = Math.Max(WaveformRow.MinHeight, Math.Min(wanted, WaveformBandMax));
        var waveformRow = new GridLength(band);
        if (WaveformRow.Height == waveformRow) return;
        WaveformRow.Height = waveformRow;
    }

    /// <summary>
    /// The body of the shell: the viewport less the header row. One definition,
    /// because the centre column and the dock column have to agree about how much
    /// height there is.
    ///
    /// <para><b>Not the scroll padding.</b> <c>ScrollViewer.ViewportHeight</c> is
    /// the ScrollContentPresenter's own height, which already sits inside the 12 px
    /// padding: subtracting <c>ShellScroll.Padding</c> again took 24 px off the body
    /// and is why the console came out short. The reporter proves it - at 760 px of
    /// window the viewport prints 736.</para>
    /// </summary>
    private double BodyHeight()
    {
        var rows = ShellGrid.RowDefinitions;
        if (rows.Count == 0 || ShellScroll.ViewportHeight <= 0) return 0;
        return Math.Max(0, ShellScroll.ViewportHeight - rows[0].ActualHeight);
    }

    /// <summary>
    /// Keep the deck block's floor equal to what its rows now need: the cards at
    /// their measured height, the waveform strip at its floor, the transport and
    /// crossfader at theirs, plus the three 16 px gaps between them. Recomputed on
    /// layout, but writing only on a real change, so it cannot loop.
    /// </summary>
    private void UpdateDeckBlockFloor()
    {
        double floor = DeckCardsRow.MinHeight
                       + WaveformRow.MinHeight
                       + TransportRow.MinHeight
                       + CrossfaderRow.MinHeight
                       + 3 * SeamRow;
        if (Math.Abs(DeckBlockRow.MinHeight - floor) < 0.5) return;
        DeckBlockRow.MinHeight = floor;
    }

    /// <summary>
    /// Give the activity console every pixel the deck block does not need.
    ///
    /// <para><b>Why it is written in code.</b> <c>ShellScroll</c> measures its content
    /// at infinite height, and under that constraint a star row is content-sized, so
    /// the spare height has to be turned into a pixel height explicitly - the same
    /// reason <see cref="ApplyWaveformBand"/> exists.</para>
    ///
    /// <para><b>Why the console.</b> The cards, the transport and the crossfader hold
    /// fixed content: giving any of them the leftover stretches background and
    /// nothing else. The console is a list and a log, so more of it is more jobs on
    /// screen. It is the band that grows with the window: the waveform strip holds
    /// its own height (<see cref="WaveformBandDefault"/> unless dragged), so dragging
    /// the strip taller or shorter moves height between the two bands and the sum
    /// stays the viewport.</para>
    /// </summary>
    private void ApplyActivityBand()
    {
        double body = BodyHeight();
        if (body <= 0) return;

        // What the deck block leaves. Read out of the block's own seven rows rather
        // than off DeckBlockRow.ActualHeight: this pass runs inside the same layout
        // round as ApplyWaveformBand, so the block's arranged height is still the
        // previous round's, and deriving from it makes the two bands chase each
        // other. The rows say exactly what the block will be.
        double block = DeckBlockHeight();
        double leftover = body - block - SeamRow;

        // A pinned seam is a floor for this band, not a cage: the console is the
        // lowest band in the column, so it still takes anything the block leaves
        // over even when the operator has dragged it to a size of their own.
        double pinned = _activitySeam > 0 ? Math.Min(_activitySeam, ActivityBandMax) : 0;
        double wanted = Math.Max(leftover, pinned);

        var activityRow = new GridLength(Math.Max(ActivityRow.MinHeight, wanted));
        if (ActivityRow.Height == activityRow) return;
        ActivityRow.Height = activityRow;
    }

    /// <summary>
    /// What the deck block will be, summed from its own rows: cards, the waveform
    /// strip, the transport and the crossfader, with their three seams. A row that
    /// carries a pixel height contributes that; a content-sized one contributes its
    /// measured-or-floor height, which is what it will be arranged at.
    /// </summary>
    private double DeckBlockHeight()
    {
        static double Row(RowDefinition row) =>
            row.Height.IsAbsolute ? row.Height.Value
                                  : Math.Max(row.MinHeight, row.ActualHeight);

        return Row(DeckCardsRow) + SeamRow + Row(WaveformRow) + SeamRow
               + Row(TransportRow) + SeamRow + Row(CrossfaderRow);
    }

    /// <summary>
    /// Re-measure the three content-sized bands against their own content and raise
    /// their floors to match. This is what keeps a band from being clipped: the
    /// transport row sat at exactly the card's desired height (40 px of buttons +
    /// 12 px of padding + 2 px of border in a 54 px card, +6 px of margin = 60),
    /// which leaves no slack at all, so on a fractional display scale one rounding
    /// step cut a sliver off the top and the bottom button. Two DIPs of slack plus a
    /// floor taken from the card itself means no stored seam, no reload and no DPI
    /// can put a band under its content.
    ///
    /// <para><b>Why the dirty flag.</b> It measures with an explicit infinite-height
    /// pass, which invalidates layout, so measuring on every LayoutUpdated would
    /// schedule the pass that calls it again - a spin, not a layout. It runs once per
    /// size change of the cards instead, which is the only thing that can change what
    /// the cards need.</para>
    /// </summary>
    private void UpdateMeasuredFloors()
    {
        if (!_floorsDirty || DeckCardsHost.ActualWidth <= 0) return;
        _floorsDirty = false;

        // The cards row is Auto, so the card's own measure is already natural.
        double cards = MeasuredHeight(DeckCardsHost);
        if (Math.Abs(cards - DeckCardsRow.MinHeight) >= 0.5)
            DeckCardsRow.MinHeight = cards;

        // A seam may not drag a band below what its content needs, and a position
        // stored by an older layout clamps up to it instead of clipping.
        TransportSeam.SetFloor(MeasuredHeight(TransportCard));
        CrossfaderSeam.SetFloor(MeasuredHeight(CrossfaderCard));
    }

    /// <summary>The height a band needs: its own desired height, its margin, and a
    /// rounding allowance, measured at the width it actually has.</summary>
    private static double MeasuredHeight(FrameworkElement element)
    {
        double width = element.ActualWidth > 0 ? element.ActualWidth : double.PositiveInfinity;
        element.Measure(new Size(width, double.PositiveInfinity));
        double wanted = element.DesiredSize.Height
                        + element.Margin.Top + element.Margin.Bottom;
        return Math.Ceiling(wanted) + BandRoundingSlack;
    }

    /// <summary>
    /// The cue row's readout block drops under the bank when the card is too narrow
    /// to hold both on one line, and returns beside it when there is room. The bank
    /// plus the label need ~328 px and the readouts ~228, so 560 is the width at which
    /// they no longer fit side by side.
    /// </summary>
    private void OnCueRowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is not Grid row || e.NewSize.Width <= 0) return;
        foreach (var child in row.Children)
        {
            if (child is not Grid readout || !Equals(readout.Tag, CueReadoutTag)) continue;
            bool narrow = e.NewSize.Width < CueReadoutBreakpoint;
            bool wasNarrow = Grid.GetRow(readout) == 1;
            if (narrow == wasNarrow) return;
            Grid.SetRow(readout, narrow ? 1 : 0);
            Grid.SetColumn(readout, narrow ? 2 : 3);
            Grid.SetColumnSpan(readout, narrow ? 2 : 1);
            readout.Margin = narrow ? new Thickness(0, 6, 0, 0) : new Thickness(16, 0, 0, 0);
            // The card just gained or lost a line: re-measure its floor.
            _floorsDirty = true;
            return;
        }
    }

    /// <summary>
    /// Harness hook: move a seam exactly as the end of a drag would (clamp included)
    /// and persist it. <c>--uishot-seam</c> uses it so a capture can prove the clamp,
    /// and a second run can prove the position survived a restart.
    /// </summary>
    internal bool MoveSeam(string seam, double size)
    {
        switch (seam)
        {
            case "waveform": WaveformSeam.MoveTo(size); return true;
            case "cards.transport": TransportSeam.MoveTo(size); return true;
            case "transport.crossfader": CrossfaderSeam.MoveTo(size); return true;
            case "activity": ActivitySeam.MoveTo(size); return true;
            case "lib.playlists":
                return FindLibrary(this)?.MoveSeam(seam, size) ?? false;
            case "spotify.playlists.height":
                return FindSpotify(this)?.MoveSeam(seam, size) ?? false;
            default:
                return false;
        }
    }

    /// <summary>The live seam positions as settings holds them, for the capture probe.</summary>
    internal string SeamSnapshot()
    {
        var settings = _vm.SettingsRef;
        return string.Join(" ", new[] { "lib.playlists", "spotify.playlists.height", "waveform" }
            .Select(key => $"{key}={settings.Seam(key):0.#}"));
    }

    /// <summary>The SPOTIFY tab's view wherever it is realized, for its folded rail seam.</summary>
    private static SpotifyView? FindSpotify(DependencyObject root)
    {
        if (root is SpotifyView view) return view;
        int children = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < children; i++)
            if (FindSpotify(VisualTreeHelper.GetChild(root, i)) is { } found) return found;
        return null;
    }

    /// <summary>The LIBRARY panel wherever it currently lives: docked, or in its own window.</summary>
    private static LibraryPanel? FindLibrary(DependencyObject root)
    {
        if (root is LibraryPanel panel) return panel;
        int children = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < children; i++)
            if (FindLibrary(VisualTreeHelper.GetChild(root, i)) is { } found) return found;
        return null;
    }

    /// <summary>
    /// Tear the session down from the main window's close without letting a
    /// failure there defeat the close itself.
    ///
    /// <para>WPF decides whether to shut the application down after its Closed
    /// handlers have returned, so an exception out of this teardown does not fail
    /// a save: the window is gone, the Application never reaches its shutdown
    /// decision, and the process is left with no window of any kind while still
    /// holding the home's single-instance lock and port 17890. That is the state
    /// the operator had to stop by pid on 2026-11-11, with no exit-path line in
    /// the log beyond the step that threw. Log it and let the close finish.</para>
    /// </summary>
    /// <summary>
    /// Stop the audio graph from the application's exit path, which may run after this window's
    /// close already disposed the view model. Both calls are idempotent and bounded.
    /// </summary>
    internal void ShutdownAudioGraph()
    {
        try { _vm.Transport.Engine.Stop(); }
        catch (Exception ex) { Tools.Log.Warn($"shutdown: engine stop failed ({ex.Message})"); }

        try { _vm.Transport.Engine.Mics.DrainRetired(); }
        catch (Exception ex) { Tools.Log.Warn($"shutdown: retired mic strips failed to drain ({ex.Message})"); }
    }

    private void CloseViewModel()
    {
        try
        {
            _vm.Dispose();
        }
        catch (Exception ex)
        {
            // Type, message and stack: the stack names the call that threw, and
            // TeardownReached names how much of the exit path was skipped, so a
            // reader needs no debugger to know which step broke. Then the close
            // finishes, which is the part that keeps WPF's shutdown decision
            // reachable.
            Tools.Log.Error(
                $"shutdown: view-model teardown failed in '{_vm.TeardownReached}'. " +
                $"Every later step was skipped, including the library.json re-mirror that marks a clean exit. " +
                $"The window still closes, so the process can shut down.{Environment.NewLine}{ex}");
        }
    }

    /// <summary>
    /// Feed the pressed chord to the soundboard while a pad is waiting for its
    /// binding. Entering capture mode is explicit (⌨ on the tile), so this never
    /// steals ordinary typing.
    /// </summary>
    private void OnSoundboardHotkeyCapture(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (_vm.Soundboard.TryCaptureHotkey(Keyboard.Modifiers, key))
            e.Handled = true;
    }

    private void UpdatePlayGlyph() =>
        PlayButton.Content = _vm.IsPlaying ? "\u23F8" : "\u25B6";


    // Double-click-to-neutral moved to SourcesPanel.xaml.cs with the strip the rows
    // name: Preview, not bubble, because a slider's thumb marks the press handled
    // before it would reach a handler further up.

    // Expand-all moved to LibraryPanel.xaml.cs with the tree it walks.

    private void OnSettingsButtonClick(object sender, RoutedEventArgs e) => OpenSettings();

    private void OnSettingsClick(object sender, RoutedEventArgs e) => OpenSettings();

    /// <summary>
    /// Opens the diagnostics panel against the engine this window is already running.
    /// Modeless on purpose: the operator compares the readout with what they hear, and a
    /// modal window would mute nothing but would stop them touching the transport.
    /// </summary>
    private void OnDiagnosticsClick(object sender, RoutedEventArgs e)
        => new DiagnosticsWindow(_vm.Transport.Engine, _vm.SettingsRef) { Owner = this }.Show();

    /// <summary>
    /// The About window, opened from the rail and from Help. Modeless: it is a
    /// leaf window with nothing to wait for, and a modal one would stop the operator
    /// working the transport while they read a paragraph about the author.
    ///
    /// <para>Single instance. Both entry points share it, so a second click while it
    /// is already up brings that window forward instead of stacking an identical one
    /// behind it. The window clears the field itself when it closes, which is what
    /// keeps "is it open" answerable without subscribing to anything.</para>
    /// </summary>
    private void OnAboutClick(object sender, RoutedEventArgs e) => ShowAbout();

    private void ShowAbout()
    {
        if (_about is { } existing)
        {
            if (existing.WindowState == WindowState.Minimized)
                existing.WindowState = WindowState.Normal;
            existing.Activate();
            existing.Focus();
            return;
        }

        var about = new AboutWindow { Owner = this };
        about.Closed += (_, _) => _about = null;
        _about = about;
        about.Show();
    }


    /// <summary>
    /// The toolbar's Downloads button (raised by MainViewModel.ShowDownloads)
    /// opens the console on its Downloads tab. Nothing here builds a window any
    /// more: the queue is a page of the mixer panel.
    /// </summary>
    private void RevealConsoleDownloads() => SelectDockPage("jobs");

    private void OpenSettings()
    {
        // Settings is reachable from the toolbar button, the menu item and the
        // view-model's SettingsRequested event. Without this guard two of those can
        // land in the same dispatcher pass, and the second ShowDialog on a window
        // that is already up throws InvalidOperationException - the intermittent
        // "Settings crashes" report.
        if (_settingsOpen) return;
        _settingsOpen = true;
        try
        {
            // Library tools work on the rows the main window already scans; hand the
            // settings dialog a getter rather than a second scan.
            var dialog = new SettingsWindow(_vm.SettingsRef, () => _vm.Tracks, _vm.PlaylistsRef,
                                            _vm.DeviceWatcher, deferAudioScan: true) { Owner = this };
            if (dialog.ShowDialog() == true)
            {
                _vm.OnSettingsSaved();
                _vm.OnSettingsSavedMic();
                // Six-bus routing, soundboard-follows-Main and Karaoke mode: the
                // transport re-reads the saved document, so a Save is audible without
                // restarting (outputs are only reopened when their ids changed).
                _vm.ApplyAudioSettings();
            }
        }
        catch (Exception ex)
        {
            // The dialog is a leaf window: a construction failure must not take the
            // console down mid-set. Log the stack and say so once.
            Log.Error("settings: opening the dialog failed", ex);
            MessageBox.Show(this, "Settings could not be opened. The details are in the log.",
                "JockeyBox - Settings", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _settingsOpen = false;
        }
    }

    /// <summary>
    /// "Make Karaoke Track" was requested but the vocal-removal engine is not
    /// installed yet: confirm, run the installer, then retry the request.
    /// </summary>
    private void OnEngineInstallRequested(Library.TrackEntry track)
    {
        var answer = MessageBox.Show(this,
            "The vocal removal engine (UVR / audio-separator) is not installed yet.\n\n" +
            "Install it now? This creates a private Python environment and downloads " +
            "the AI models (several hundred MB). If Python itself is missing, the " +
            "setup will offer to install it automatically.",
            "Install vocal removal engine?", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;

        var setup = new SetupWindow(_vm.SettingsRef) { Owner = this };
        if (setup.ShowDialog() == true)
            _vm.MakeKaraoke(track, KaraokeStemMode.Instrumental);
    }


    // ---- per-deck waveform rendering ---------------------------------------

    private readonly List<Canvas> _deckWaveforms = new();
    private readonly Dictionary<Canvas, Line> _deckPlayheads = new();

    // Drag-to-seek on a primary strip. One pointer, one drag: the captured canvas
    // owns the preview playhead until the release commits a single seek.
    private WaveformDrag? _waveformDrag;
    private Canvas? _dragCanvas;

    // Pads that already report to OnCueSlotChanged. The deck banks live as long
    // as the deck does; the pair bank is rebuilt on every pair load, but its pads
    // are new objects each time, so they hook themselves.
    private readonly HashSet<CueSlotViewModel> _hookedCueSlots = new();

    private void OnDeckWaveformLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Canvas canvas) return;
        if (!_deckWaveforms.Contains(canvas)) _deckWaveforms.Add(canvas);
        HookCueSlots((canvas.DataContext as DeckViewModel)?.Cues.Slots);
        DrawDeckWaveform(canvas);
    }

    /// <summary>A pad changed: its marker moved, appeared or went away.</summary>
    private void OnCueSlotChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(CueSlotViewModel.PositionMs)
                             or nameof(CueSlotViewModel.HasPosition))
            DrawDeckWaveforms();
    }

    private void HookCueSlots(IEnumerable<CueSlotViewModel>? slots)
    {
        if (slots == null) return;
        foreach (var slot in slots)
            if (_hookedCueSlots.Add(slot)) slot.PropertyChanged += OnCueSlotChanged;
    }

    private void OnDeckWaveformSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is Canvas canvas) DrawDeckWaveform(canvas);
    }

    /// <summary>A deck's wave data changed (load / karaoke partner found).</summary>
    private void OnDeckPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DeckViewModel.Waveform)
                             or nameof(DeckViewModel.KaraokeWaveform)
                             // Beat ticks ride the same invalidation: a new track
                             // (or its beat grid arriving after analysis) redraws
                             // peaks and ticks together.
                             or nameof(DeckViewModel.BeatMarkers))
        {
            DrawDeckWaveforms();
            return;
        }

        // The 30 Hz clock only moves the playhead: no need to rebuild the peaks.
        if (e.PropertyName == nameof(DeckViewModel.WaveformProgress))
            MoveDeckPlayheads();
    }

    private void DrawDeckWaveforms()
    {
        foreach (var canvas in _deckWaveforms) DrawDeckWaveform(canvas);
    }

    private void MoveDeckPlayheads()
    {
        foreach (var (canvas, line) in _deckPlayheads)
        {
            // The 30 Hz tick must not fight the pointer: while a strip is being
            // dragged, its playhead belongs to the drag preview.
            if (canvas == _dragCanvas) continue;

            var x = canvas.ActualWidth * GetProgress(canvas);
            line.X1 = x;
            line.X2 = x;
        }
    }

    private static double GetProgress(Canvas canvas) =>
        canvas.DataContext is DeckViewModel deck ? deck.WaveformProgress : 0;

    private void DrawDeckWaveform(Canvas canvas)
    {
        var w = canvas.ActualWidth;
        // Defensive ceiling on the drawn shape as well as on the row: the strip is
        // capped by WaveformBandMax, but a canvas handed more than this (a future
        // layout, a host that stretches it) would draw peaks taller than any deck
        // display needs, and the shape - not the box - is what the operator reads.
        var h = Math.Min(canvas.ActualHeight, WaveformDrawMax);
        if (w <= 0 || h <= 0) return;

        canvas.Children.Clear();

        var isKaraoke = canvas.Tag as string == "karaoke";
        var deck = canvas.DataContext as DeckViewModel;
        var data = isKaraoke ? deck?.KaraokeWaveform : deck?.Waveform;

        var accent = deck?.DeckTarget == PlaybackDeck.B
            ? Color.FromRgb(0xFF, 0x3D, 0xAD)
            : Color.FromRgb(0x00, 0xC8, 0xFF);
        // The karaoke stem is the same colour, a shade softer, so the two strips
        // read as one track without the sub-stem competing for attention.
        var color = isKaraoke
            ? Color.FromArgb(0xB0, accent.R, accent.G, accent.B)
            : accent;

        // Ticks first, so the peaks and the playhead always sit on top of them.
        if (deck != null) RenderBeatMarkers(canvas, deck, w, h, isKaraoke);

        if (data != null && data.Count > 1)
            RenderWaveform(canvas, data, w, h, color);

        // Cue pads last of the data layers, so they sit above the peaks but below
        // the playhead; only the primary strip carries them.
        if (!isKaraoke) RenderCueMarkers(canvas, deck, w, h, color);

        var x = w * GetProgress(canvas);
        var playhead = new Line
        {
            X1 = x, Y1 = 0, X2 = x, Y2 = h,
            Stroke = new SolidColorBrush(Color.FromRgb(0xE8, 0xEA, 0xED)),
            StrokeThickness = 1.5,
        };
        canvas.Children.Add(playhead);
        _deckPlayheads[canvas] = playhead;
    }

    /// <summary>
    /// Cue pads on the strip: a short tick growing up from the bottom edge, so it
    /// cannot cover the peaks or the beat ticks, with the pad number beside it.
    /// </summary>
    private void RenderCueMarkers(Canvas canvas, DeckViewModel? deck, double w, double h, Color color)
    {
        if (deck == null) return;

        var slots = deck.DeckTarget == PlaybackDeck.A && _vm.PairCues is { } pair
            ? pair.Slots
            : deck.Cues.Slots;

        var markers = WaveformGeometry.CueMarkers(slots, w, deck.DurationSeconds);
        if (markers.Count == 0) return;

        var brush = new SolidColorBrush(color);
        brush.Freeze();

        // A pad mark hangs from the bottom: the count-against ticks own the top.
        var tickH = Math.Max(5.0, h * 0.35);

        // One geometry for every tick, as with the beat ruler: a bank is at most
        // eight pads, but the redraw rides every load.
        var ticks = new StreamGeometry();
        using (var ctx = ticks.Open())
        {
            foreach (var marker in markers)
            {
                ctx.BeginFigure(new Point(marker.X, h), false, false);
                ctx.LineTo(new Point(marker.X, h - tickH), true, false);
            }
        }
        ticks.Freeze();
        canvas.Children.Add(new Path { Data = ticks, Stroke = brush, StrokeThickness = 1.5 });

        foreach (var marker in markers)
        {
            var label = new TextBlock
            {
                Text = marker.Label,
                FontSize = 9,
                FontFamily = new FontFamily("Consolas"),
                Foreground = brush,
                IsHitTestVisible = false,
            };
            Canvas.SetLeft(label, marker.X + 2);
            Canvas.SetTop(label, h - 12);
            canvas.Children.Add(label);
        }
    }

    /// <summary>
    /// Beat ticks for the loaded track, drawn behind the peaks and the playhead.
    /// One geometry per class (plain beats, bar starts) keeps a thousand-tick grid
    /// cheap: two path elements instead of a thousand Line objects.
    /// </summary>
    private static void RenderBeatMarkers(Canvas canvas, DeckViewModel deck,
                                          double w, double h, bool isKaraoke)
    {
        // The karaoke sub-strip is 12 px of secondary detail; a beat ruler there
        // would only add noise, so the ticks belong to the primary waveform.
        if (isKaraoke) return;

        var beats = deck.BeatMarkers;
        if (beats == null || beats.Count == 0 || w <= 0 || h <= 0) return;

        // Marks hang from the top edge: long enough to count against, short enough
        // to leave the peak shape readable underneath.
        var tickH = Math.Max(4.0, h * 0.32);
        var barH = Math.Max(7.0, h * 0.60);

        var beatGeo = new StreamGeometry();
        var barGeo = new StreamGeometry();
        using (var bc = beatGeo.Open())
        using (var gc = barGeo.Open())
        {
            for (int i = 0; i < beats.Count; i++)
            {
                var p = beats[i];
                if (double.IsNaN(p) || p < 0 || p > 1) continue;

                var x = p * w;
                var isBar = i % 4 == 0;
                var ctx = isBar ? gc : bc;
                ctx.BeginFigure(new Point(x, 0), false, false);
                ctx.LineTo(new Point(x, isBar ? barH : tickH), true, false);
            }
        }
        beatGeo.Freeze();
        barGeo.Freeze();

        // Light marks at roughly 35%, with every 4th beat longer and brighter so
        // the bar structure reads at a glance without fighting the deck colour.
        const byte beatAlpha = 90;
        const byte barAlpha = 190;

        canvas.Children.Add(new Path
        {
            Data = beatGeo,
            Stroke = new SolidColorBrush(Color.FromArgb(beatAlpha, 0xE8, 0xEA, 0xED)),
            StrokeThickness = 1,
            IsHitTestVisible = false,
        });
        canvas.Children.Add(new Path
        {
            Data = barGeo,
            Stroke = new SolidColorBrush(Color.FromArgb(barAlpha, 0xE8, 0xEA, 0xED)),
            StrokeThickness = 1.4,
            IsHitTestVisible = false,
        });
    }

    private static void RenderWaveform(Canvas canvas, IReadOnlyList<float> data,
                                      double canvasW, double canvasH, Color color)
    {
        var polyline = new Polyline
        {
            Stroke = new SolidColorBrush(color),
            StrokeThickness = 1,
            Fill = new SolidColorBrush(Color.FromArgb(40, color.R, color.G, color.B)),
        };

        var points = new PointCollection();
        for (int i = 0; i < data.Count; i++)
        {
            double x = i / (double)(data.Count - 1) * canvasW;
            double amp = data[i];
            double y = (1 - amp) * (canvasH * 0.9) + canvasH * 0.05;
            points.Add(new Point(x, y));
        }
        polyline.Points = points;

        // Fill polygon (mirrors the peak shape)
        var fillPoints = new PointCollection(points)
        {
            new Point(canvasW, canvasH),
            new Point(0, canvasH),
        };
        var polygon = new Polygon
        {
            Points = fillPoints,
            Fill = new SolidColorBrush(Color.FromArgb(30, color.R, color.G, color.B)),
        };

        canvas.Children.Add(polygon);
        canvas.Children.Add(polyline);
    }

    // ---- drag to seek on a waveform strip ----------------------------------

    private void OnDeckWaveformMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Canvas canvas || _waveformDrag != null) return;
        if (canvas.DataContext is not DeckViewModel deck) return;

        var drag = new WaveformDrag();
        if (!drag.Begin(e.GetPosition(canvas).X, canvas.ActualWidth, deck.DurationSeconds)) return;

        // The same pair the seek bar uses, so the readout freezes and the commit
        // goes through the transport's own mirroring rules.
        deck.BeginSeek();
        _waveformDrag = drag;
        _dragCanvas = canvas;
        canvas.CaptureMouse();
        PreviewWaveformPlayhead(canvas, drag.X);
        e.Handled = true;
    }

    private void OnDeckWaveformMouseMove(object sender, MouseEventArgs e)
    {
        if (sender is not Canvas canvas || canvas != _dragCanvas) return;
        if (_waveformDrag is not { } drag) return;

        // Preview only: seeking during a move would fight the audio engine.
        if (drag.Move(e.GetPosition(canvas).X)) PreviewWaveformPlayhead(canvas, drag.X);
    }

    private void OnDeckWaveformMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Canvas canvas || canvas != _dragCanvas) return;
        CommitWaveformDrag(canvas, e.GetPosition(canvas).X);
    }

    private void OnDeckWaveformLostCapture(object sender, MouseEventArgs e)
    {
        if (sender is not Canvas canvas || canvas != _dragCanvas) return;
        CommitWaveformDrag(canvas, null);
    }

    private void CommitWaveformDrag(Canvas canvas, double? x)
    {
        var drag = _waveformDrag;
        var deck = canvas.DataContext as DeckViewModel;

        // Clear first: releasing the capture below re-enters through
        // LostMouseCapture, which must find nothing left to commit.
        _waveformDrag = null;
        _dragCanvas = null;
        if (canvas.IsMouseCaptured) canvas.ReleaseMouseCapture();

        if (drag?.Release(x) is { } seconds && deck != null) deck.EndSeek(seconds);
    }

    private void PreviewWaveformPlayhead(Canvas canvas, double x)
    {
        if (!_deckPlayheads.TryGetValue(canvas, out var line)) return;
        line.X1 = x;
        line.X2 = x;
    }

    // ---- deck seek bars (inside the deck card template) --------------------

    private void OnDeckSeekStart(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: DeckViewModel deck }) deck.BeginSeek();
    }

    private void OnDeckSeekEnd(object sender, MouseButtonEventArgs e) => CommitDeckSeek(sender);

    private void OnDeckSeekLostCapture(object sender, MouseEventArgs e) => CommitDeckSeek(sender);

    private static void CommitDeckSeek(object sender)
    {
        if (sender is Slider { DataContext: DeckViewModel deck } slider)
            deck.EndSeek(slider.Value);
    }

    // ---- transport ---------------------------------------------------------

    private DateTime _previousPressedAt = DateTime.MinValue;

    /// <summary>
    /// One press restarts the active track; a second press inside 450 ms steps
    /// back a track. Same button, as on a CD deck.
    /// </summary>
    private void OnPreviousPress(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;

        var now = DateTime.UtcNow;
        var secondPress = now - _previousPressedAt < TimeSpan.FromMilliseconds(450);
        _previousPressedAt = now;

        var command = secondPress ? (ICommand)vm.PlayPreviousCommand : vm.RestartTrackCommand;
        if (command.CanExecute(null)) command.Execute(null);
    }

    // ---- deck card activation ---------------------------------------------

    /// <summary>
    /// Any click inside a deck card makes that deck the active one, so a deck's
    /// own transport buttons never move the other deck.
    /// </summary>
    private void OnDeckInteract(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: DeckViewModel deck } &&
            deck.ActivateCommand.CanExecute(null))
        {
            deck.ActivateCommand.Execute(null);
        }
    }

    // ---- shell panes: rail, library, dock, flyout ---------------------------

    // The pane's default width, its floor, the splitter clamp and the persisted value
    // all live in Views/Shell/DockPanelHost.cs now: a width is a property of the dock,
    // not of this window, and every panel that joins the dock gets the same rule
    // (window width minus the centre's floor, floor 300, ceiling from the layout).

    /// <summary>One pop-out window per panel, so a second press raises the open one
    /// instead of stacking an identical duplicate.</summary>
    private readonly Dictionary<ShellPanelId, PanelWindow> _panelWindows = new();

    private void OnLibraryToggleClick(object sender, RoutedEventArgs e) => SetPanelOpen(ShellPanelId.Library, LibraryToggle.IsChecked == true);

    private void OnLyricsToggleClick(object sender, RoutedEventArgs e) => SetPanelOpen(ShellPanelId.Lyrics, LyricsToggle.IsChecked == true);

    /// <summary>Open or close the library pane. Public so the capture harness can show
    /// a state a pointer would have to click through.</summary>
    public void SetLibraryOpen(bool open) => SetPanelOpen(ShellPanelId.Library, open);

    /// <summary>
    /// Open or close one rail panel. The dock holds one panel at a time, so the rail's
    /// toggles are re-read from the host instead of trusted: opening LYRIC while LIB is
    /// up has to leave exactly one pill lit.
    ///
    /// <para>Public for the same reason <see cref="SetLibraryOpen"/> is: the capture
    /// harness has to show a state a pointer would have to click through.</para>
    /// </summary>
    public void SetPanelOpen(ShellPanelId id, bool open)
    {
        if (open) PanelHost.Show(id);
        else if (PanelHost.Current == id) PanelHost.Close();
        SyncRailToggles();
    }

    private void SyncRailToggles()
    {
        LibraryToggle.IsChecked = PanelHost.Current == ShellPanelId.Library;
        LyricsToggle.IsChecked = PanelHost.Current == ShellPanelId.Lyrics;
        DockToggle.IsChecked = PanelHost.Current == ShellPanelId.Mix;
        RailRoutingToggle.IsChecked = PanelHost.Current == ShellPanelId.Routing;
        RailSourcesToggle.IsChecked = PanelHost.Current == ShellPanelId.Sources;
        RailVirtualToggle.IsChecked = PanelHost.Current == ShellPanelId.Virtual;
        RailDevicesToggle.IsChecked = PanelHost.Current == ShellPanelId.Devices;
    }

    /// <summary>The mixer panel, or null before the dock has built it. The capture
    /// harness reaches the dock pages through <see cref="SelectDockPage"/>.</summary>
    public MixerPanel? Mixer => PanelHost.ContentOf<MixerPanel>(ShellPanelId.Mix);

    /// <summary>The library pane's control, or null before it has ever been shown.
    /// The capture harness selects the LIB tabs (SPOTIFY, YOUTUBE) through it.</summary>
    public LibraryPanel? LibraryPane => PanelHost.ContentOf<LibraryPanel>(ShellPanelId.Library);

    /// <summary>
    /// The dock asked for its current panel in a window. The host does not own windows,
    /// so this is where one is made: it takes the live element (not a copy, so the pane
    /// keeps its scroll position and selection) and gives it back on close.
    /// </summary>
    private void OnPanelPoppedOut(object? sender, ShellPanelId id)
    {
        if (_panelWindows.TryGetValue(id, out var existing))
        {
            existing.Activate();
            return;
        }

        if (PanelHost.DetachContent(id) is not { } content) return;
        if (PanelHost.Definition(id) is not { } definition) return;

        var window = new PanelWindow(definition, content, PanelHost, _vm.SettingsRef)
        {
            Owner = this,
            // The panel binds to the console's view model, and a window is a new root:
            // without this the moved tree inherits a null context, renders empty and
            // shows every "loading" state as if nothing had loaded.
            DataContext = DataContext,
        };
        window.Closed += (_, _) => _panelWindows.Remove(id);
        _panelWindows[id] = window;
        window.Show();
    }

    /// <summary>
    /// Undock a panel into its own window - the same path the dock's button takes.
    /// Public so the capture harness can show the state a pointer would have to click
    /// through, exactly as <see cref="SetLibraryOpen"/> is.
    /// </summary>
    public PanelWindow? PopOutPanel(ShellPanelId id)
    {
        if (PanelHost.Current != id) PanelHost.Show(id);
        PanelHost.PopOutCurrent();
        return _panelWindows.TryGetValue(id, out var window) ? window : null;
    }

    /// <summary>Close every pop-out before the console goes: an owned window outliving
    /// its owner is the one way this app could leave a surface on screen with nothing
    /// behind it.</summary>
    private void ClosePanelWindows()
    {
        foreach (var window in _panelWindows.Values.ToList()) window.Close();
        _panelWindows.Clear();
    }

    /// <summary>
    /// Open the mixer panel on a named page: strips, soundboard, cues or jobs.
    /// The rail's MIX button is what opens the surface; this only chooses the page
    /// inside it, which is why it forwards instead of owning the radios.
    /// </summary>
    public void SelectDockPage(string page)
    {
        // The console is a pane of its own now: "jobs" asks for it rather than for a
        // fourth MIX page, so the Downloads button and the capture harness still land
        // on the job list they name.
        if (string.Equals(page, "jobs", StringComparison.OrdinalIgnoreCase))
        {
            SetPanelOpen(ShellPanelId.Activity, true);
            return;
        }

        SetPanelOpen(ShellPanelId.Mix, true);
        Mixer?.SelectPage(page);
    }

    /// <summary>Open a rail panel by name: routing, sources, virtual or devices. The
    /// capture harness asks by name (its flag is still <c>--uishot-flyout</c>), and an
    /// unknown name lands on devices rather than nowhere.</summary>
    public void OpenRailPanel(string section)
    {
        switch (section)
        {
            case "routing": SetPanelOpen(ShellPanelId.Routing, true); break;
            case "sources": SetPanelOpen(ShellPanelId.Sources, true); break;
            case "virtual": SetPanelOpen(ShellPanelId.Virtual, true); break;
            case "activity": SetPanelOpen(ShellPanelId.Activity, true); break;
            default: SetPanelOpen(ShellPanelId.Devices, true); break;
        }
    }

    // The rail's MIX button is the surface switch: press once to open the panel,
    // press again to close it. The panel used to carry its own collapse chevron as
    // well, which meant two controls for one state - it is gone, and this is the
    // only way MIX opens and closes.
    private void OnDockToggleClick(object sender, RoutedEventArgs e) => SetPanelOpen(ShellPanelId.Mix, DockToggle.IsChecked == true);

    private void OnRouteToggleClick(object sender, RoutedEventArgs e) => SetPanelOpen(ShellPanelId.Routing, RailRoutingToggle.IsChecked == true);

    private void OnSourcesToggleClick(object sender, RoutedEventArgs e) => SetPanelOpen(ShellPanelId.Sources, RailSourcesToggle.IsChecked == true);

    private void OnVirtualToggleClick(object sender, RoutedEventArgs e) => SetPanelOpen(ShellPanelId.Virtual, RailVirtualToggle.IsChecked == true);

    private void OnDevicesToggleClick(object sender, RoutedEventArgs e) => SetPanelOpen(ShellPanelId.Devices, RailDevicesToggle.IsChecked == true);

}
