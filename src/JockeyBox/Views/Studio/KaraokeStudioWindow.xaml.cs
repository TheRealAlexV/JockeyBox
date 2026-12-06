using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Windows;
using JockeyBox.Library;
using JockeyBox.Lyrics;
using JockeyBox.Metadata;
using JockeyBox.Settings;
using JockeyBox.Views.Shell;

namespace JockeyBox.Views.Studio;

/// <summary>
/// Modeless window for the Karaoke Track Studio. Modeless on purpose: the operator
/// can audition the gate, mark ranges and render without locking the rest of the
/// app.
///
/// <para>Only one window per track is allowed: opening a track that already has an
/// open Studio focuses its window rather than creating a second one.</para>
/// </summary>
public partial class KaraokeStudioWindow : Window
{
    private static readonly Dictionary<string, KaraokeStudioWindow> OpenWindows =
        new(StringComparer.OrdinalIgnoreCase);

    // Geometry remembered across sessions for this run.
    private static double? _savedLeft;
    private static double? _savedTop;
    private static double? _savedWidth;
    private static double? _savedHeight;

    private readonly KaraokeStudioViewModel _vm;
    private readonly string _trackKey;

    public KaraokeStudioWindow(TrackEntry track, AppSettings settings,
                               TrackMetadataStore metadata, LyricsService lyrics)
    {
        InitializeComponent();

        _trackKey = track.RelativeKey;
        _vm = new KaraokeStudioViewModel(track, settings, metadata, lyrics);
        DataContext = _vm;

        WindowGeometry.Restore(this, _savedLeft, _savedTop, _savedWidth, _savedHeight, 1280, 820);

        WaveformStrip.SelectionCompleted += (a, b) => _vm.MarkRange(a, b);
        WaveformStrip.SeekRequested += sec => _vm.SeekTo(sec);

        Loaded += async (_, _) =>
        {
            if (SuppressLoad)
            {
                _vm.MarkLoadCompleted();
                return;
            }

            try
            {
                await _vm.LoadAsync(signalCompletion: CaptureRanges is null && !CaptureRender)
                    .ConfigureAwait(true);

                if (CaptureRanges is { Length: > 0 })
                {
                    foreach (var span in CaptureRanges.Split(';', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var pair = span.Split('-');
                        if (pair.Length == 2
                            && double.TryParse(pair[0], System.Globalization.NumberStyles.Float,
                                System.Globalization.CultureInfo.InvariantCulture, out double from)
                            && double.TryParse(pair[1], System.Globalization.NumberStyles.Float,
                                System.Globalization.CultureInfo.InvariantCulture, out double to))
                        {
                            _vm.MarkRange(from, to);
                        }
                    }
                }

                if (CaptureRender)
                    await _vm.RenderCommand.ExecuteAsync(null).ConfigureAwait(true);
            }
            finally
            {
                _vm.MarkLoadCompleted();
            }
        };
        Closed += OnClosed;
    }

    /// <summary>
    /// A capture hook, not a feature: "a-b;c-d" applies real marks through
    /// <see cref="KaraokeStudioViewModel.MarkRange"/> after the real load, so a
    /// headless picture is the window's own code path rather than hand-set state.
    /// </summary>
    internal string? CaptureRanges { get; set; }

    /// <summary>A capture hook that runs the real render after the real load.</summary>
    internal bool CaptureRender { get; set; }

    /// <summary>
    /// A headless capture stubs the window's state itself; setting this before
    /// Show() keeps the real load (device open, lyrics lookup) out of the picture.
    /// </summary>
    internal bool SuppressLoad { get; set; }

    /// <summary>
    /// Open the Karaoke Track Studio for <paramref name="track"/>. If already open,
    /// refocuses the existing window instead of creating a duplicate.
    /// </summary>
    public static KaraokeStudioWindow OpenFor(TrackEntry track, AppSettings settings,
                                             TrackMetadataStore metadata, LyricsService lyrics,
                                             Window? owner = null)
    {
        if (track is null) throw new ArgumentNullException(nameof(track));

        string key = track.RelativeKey;
        if (OpenWindows.TryGetValue(key, out var existing))
        {
            if (existing.WindowState == WindowState.Minimized)
                existing.WindowState = WindowState.Normal;
            existing.Activate();
            existing.Focus();
            return existing;
        }

        var window = new KaraokeStudioWindow(track, settings, metadata, lyrics);
        if (owner is not null && owner.IsVisible) window.Owner = owner;

        OpenWindows[key] = window;
        window.Show();
        return window;
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _savedLeft = Left;
        _savedTop = Top;
        _savedWidth = Width;
        _savedHeight = Height;

        OpenWindows.Remove(_trackKey);
        _vm.Dispose();
    }
}
