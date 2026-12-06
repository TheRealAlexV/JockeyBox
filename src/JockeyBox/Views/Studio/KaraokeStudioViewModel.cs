using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JockeyBox.Activity;
using JockeyBox.Audio;
using JockeyBox.Data;
using JockeyBox.Downloads;
using JockeyBox.Library;
using JockeyBox.Lyrics;
using JockeyBox.Metadata;
using JockeyBox.Settings;
using JockeyBox.Tools;

namespace JockeyBox.Views.Studio;

/// <summary>One row of the stems panel: a manifest entry, not a filename guess.</summary>
public sealed partial class StudioStemRow : ObservableObject
{
    public required AudioVariant Variant { get; init; }
    public required string Kind { get; init; }
    public required string FullPath { get; init; }

    [ObservableProperty]
    private string _pathText = "";

    [ObservableProperty]
    private string _status = "";

    [ObservableProperty]
    private string _model = "";

    [ObservableProperty]
    private string _durationText = "";

    [ObservableProperty]
    private bool _missing;

    public string DisplayName => KaraokeNaming.DisplayName(Variant);

    public string Glyph => VariantGlyphs.For(Variant);

    /// <summary>The gated take is the one this window renders.</summary>
    public bool IsGated => Variant == AudioVariant.Gated;
}

/// <summary>One lyric line as the Studio shows it: text, span, and what is estimated.</summary>
public sealed class StudioLyricRow
{
    public required int Index { get; init; }
    public required LyricLine Line { get; init; }
    public required TimeSpan Start { get; init; }
    public required TimeSpan End { get; init; }

    public string Clock => $"{Start:mm\\:ss\\.ff}";
    public string Text => Line.IsInstrumental ? "♪ instrumental" : Line.Text;
    public string SpanText => $"{Start:mm\\:ss\\.ff} – {End:mm\\:ss\\.ff}";

    /// <summary>Words the source never timed: shown, but marked as estimated.</summary>
    public bool HasSyntheticWords => Line.Words?.Any(w => w.IsSynthetic) == true;
    public bool IsInstrumental => Line.IsInstrumental;
    public bool IsSyntheticLine => Line.IsSynthetic;

    public string Mark => IsInstrumental ? "♪" : HasSyntheticWords || IsSyntheticLine ? "≈" : "";
    public string MarkTip => IsInstrumental
        ? "Instrumental gap: display only, never edited"
        : IsSyntheticLine || HasSyntheticWords
            ? "Word timings are estimated (not from the source)"
            : "";
}

/// <summary>
/// The Karaoke Track Studio's state: the track's manifest stems, the audition
/// transport, the marked ranges that become the gate, the lyric lines whose spans
/// become candidate ranges, and the render (including the measured RMS delta).
///
/// <para>One view model per open track. The window owns it and disposes it; the
/// audio rig and the render live in <see cref="StudioAudioHost"/> and
/// <see cref="StudioRenderer"/>, so this type never touches a device directly.</para>
/// </summary>
public sealed partial class KaraokeStudioViewModel : ObservableObject, IDisposable
{
    private readonly TrackEntry _track;
    private readonly AppSettings _settings;
    private readonly TrackMetadataStore _metadata;
    private readonly LyricsService _lyrics;
    private readonly KaraokeAssetRepository? _assets;
    private readonly DispatcherTimer _tick;
    private readonly CancellationTokenSource _lifetime = new();
    private StudioAudioHost? _audio;
    private LyricsDocument? _document;
    private IReadOnlyList<LyricLineTiming> _timings = Array.Empty<LyricLineTiming>();
    private IReadOnlyList<(TimeSpan Start, TimeSpan End)> _spans = Array.Empty<(TimeSpan, TimeSpan)>();
    private long _trackId;
    private int _disposed;

    private const double NudgeStep = 0.25;

    public KaraokeStudioViewModel(TrackEntry track, AppSettings settings,
        TrackMetadataStore metadata, LyricsService lyrics)
    {
        _track = track ?? throw new ArgumentNullException(nameof(track));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _metadata = metadata ?? throw new ArgumentNullException(nameof(metadata));
        _lyrics = lyrics ?? throw new ArgumentNullException(nameof(lyrics));

        if (LibraryDatabase.Current is { } db)
            _assets = new KaraokeAssetRepository(db);

        _tick = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(100),
        };
        _tick.Tick += (_, _) => OnTick();
        KaraokeAssetRepository.Written += OnManifestWritten;
    }

    /// <summary>
    /// Test seam: inject the manifest repository and track id without a library
    /// boot (the production constructor reads both from <see cref="LibraryDatabase"/>).
    /// </summary>
    internal KaraokeStudioViewModel(TrackEntry track, AppSettings settings,
        TrackMetadataStore metadata, LyricsService lyrics, KaraokeAssetRepository? assets, long trackId)
        : this(track, settings, metadata, lyrics)
    {
        _assets = assets;
        _trackId = trackId;
    }

    internal void RefreshStemsForTest() => RefreshStems();

    /// <summary>
    /// A stem row was written (backfill, render or another window). Refresh so the
    /// list does not stay empty waiting for a reopen. Marshalled to the UI thread
    /// because the backfill writes from a worker.
    /// </summary>
    private void OnManifestWritten(long trackId)
    {
        if (trackId != _trackId || Volatile.Read(ref _disposed) != 0) return;

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            RefreshStems();
            return;
        }

        dispatcher.BeginInvoke(new Action(() =>
        {
            if (Volatile.Read(ref _disposed) == 0) RefreshStems();
        }));
    }

    // ---------------------------------------------------------------- identity

    public TrackEntry Track => _track;

    public string Title => string.IsNullOrWhiteSpace(_track.Title) ? _track.RelativePath : _track.Title;

    public string WindowTitle => $"Karaoke Track Studio — {Title}";

    public string Subtitle => string.IsNullOrWhiteSpace(_track.Artist) ? _track.RelativePath : _track.Artist;

    public string ManifestHealth => _assets is null
        ? "library database unavailable — the manifest cannot be read or written"
        : _trackId > 0
            ? "manifest: karaoke_assets (authoritative)"
            : "track is not in the library database — manifest rows need a library row";

    // ---------------------------------------------------------------- collections

    public ObservableCollection<StudioStemRow> Stems { get; } = new();

    public ObservableCollection<StudioRangeItem> Ranges { get; } = new();

    public ObservableCollection<StudioLyricRow> LyricRows { get; } = new();

    /// <summary>Waveform envelope of the vocal stem, one value per pixel bucket.</summary>
    [ObservableProperty]
    private IReadOnlyList<float> _peaks = Array.Empty<float>();

    [ObservableProperty]
    private double _durationSeconds;

    // ---------------------------------------------------------------- transport

    [ObservableProperty]
    private bool _isPlaying;

    [ObservableProperty]
    private double _positionSeconds;

    [ObservableProperty]
    private string _previewStatus = "loading";

    [ObservableProperty]
    private bool _loopEnabled;

    [ObservableProperty]
    private bool _gateEnabled = true;

    public string PlayGlyph => IsPlaying ? "⏸" : "▶";

    public string PositionText => $"{TimeSpan.FromSeconds(PositionSeconds):m\\:ss\\.ff} / {TimeSpan.FromSeconds(DurationSeconds):m\\:ss\\.ff}";

    public string? VocalsPath { get; private set; }

    public string? BackingPath { get; private set; }

    public string? SourcePath => _track.MusicPath;

    // ---------------------------------------------------------------- ranges

    [ObservableProperty]
    private StudioRangeItem? _selectedRange;

    [ObservableProperty]
    private StudioLyricRow? _selectedLyric;

    [ObservableProperty]
    private string _rangeStatus = "drag on the waveform to mark a range";

    /// <summary>Draft span a lyric selection proposes, shown under the lyrics list.</summary>
    [ObservableProperty]
    private string _lyricCandidate = "";

    private (double Start, double End)? _candidate;

    // ---------------------------------------------------------------- render

    [ObservableProperty]
    private bool _isRendering;

    [ObservableProperty]
    private double _renderPercent;

    [ObservableProperty]
    private string _renderStatus = "no render yet";

    [ObservableProperty]
    private string _renderResultText = "";

    [ObservableProperty]
    private string _renderDeltaText = "";

    public bool HasRender => _lastRender is { Ok: true };

    private StudioRenderResult? _lastRender;

    [ObservableProperty]
    private string _statusText = "";

    /// <summary>
    /// True once the window's own load has finished — the ready signal a capture
    /// waits on. A stubbed capture marks it directly, so "settled" always means the
    /// window is done loading, never that a timer ran out.
    /// </summary>
    [ObservableProperty]
    private bool _loadCompleted;

    /// <summary>Called by the window when a capture stubs the state instead of loading.</summary>
    public void MarkLoadCompleted() => LoadCompleted = true;

    // ---------------------------------------------------------------- load

    public async Task LoadAsync(bool signalCompletion = true)
    {
        try
        {
            _trackId = ResolveTrackId();
            RefreshStems();
            ResolvePaths();
            StatusText = ManifestHealth;

            _timings = _metadata.GetLyricLineTimings(_track.RelativeKey);
            await LoadWaveformAsync(_lifetime.Token).ConfigureAwait(true);
            await LoadLyricsAsync(_lifetime.Token).ConfigureAwait(true);
            await StartPreviewAsync().ConfigureAwait(true);

            _tick.Start();
            if (signalCompletion) LoadCompleted = true;
        }
        catch (OperationCanceledException)
        {
            // window closed while loading
        }
        catch (Exception ex)
        {
            Log.Error("studio: load failed", ex);
            StatusText = $"load failed: {ex.Message}";
            if (signalCompletion) LoadCompleted = true;
        }
    }

    private long ResolveTrackId()
    {
        if (LibraryDatabase.Tracks is not { } tracks || _track.MusicPath is null) return 0;
        try
        {
            return tracks.GetByPath(_track.MusicPath)?.Id ?? 0;
        }
        catch (Exception ex)
        {
            Log.Warn($"studio: track lookup failed: {ex.Message}");
            return 0;
        }
    }

    /// <summary>
    /// The stems panel is the manifest when it has rows; an empty manifest (first
    /// launch, before the backfill has written anything) falls back to filename
    /// discovery so the operator sees what is on disk without waiting. The list
    /// refreshes by itself when a row is written (see the manifest event).
    /// </summary>
    private void RefreshStems()
    {
        Stems.Clear();
        bool manifestHasRows = false;
        if (_assets is not null && _trackId > 0)
        {
            foreach (var asset in _assets.GetAll(_trackId))
            {
                manifestHasRows = true;
                Stems.Add(new StudioStemRow
                {
                    Variant = asset.Variant,
                    Kind = asset.Kind,
                    FullPath = asset.Path,
                    PathText = asset.Path,
                    Status = asset.Status ?? "",
                    Model = asset.Model ?? "",
                    DurationText = asset.DurationMs > 0
                        ? TimeSpan.FromMilliseconds(asset.DurationMs).ToString(@"m\:ss\.ff")
                        : "—",
                    Missing = string.IsNullOrWhiteSpace(asset.Path) || !File.Exists(asset.Path),
                });
            }

            if (manifestHasRows) return;
        }

        if (_track.MusicPath is null) return;
        foreach (var variant in KaraokeNaming.DiscoverVariants(_track.MusicPath))
        {
            if (variant == AudioVariant.Original) continue;
            var path = KaraokeNaming.VariantPathFor(_track.MusicPath, variant) ?? "";
            Stems.Add(new StudioStemRow
            {
                Variant = variant,
                Kind = KaraokeNaming.KindOf(variant),
                FullPath = path,
                PathText = path,
                Status = "unregistered",
                Model = "—",
                DurationText = "—",
                Missing = !string.IsNullOrWhiteSpace(path) && !File.Exists(path),
            });
        }
    }

    private string? ManifestPath(AudioVariant variant)
    {
        if (_assets is null || _trackId <= 0) return null;
        var asset = _assets.Get(_trackId, variant);
        return asset is { Path.Length: > 0 } && File.Exists(asset.Path) ? asset.Path : null;
    }

    private void ResolvePaths()
    {
        string? music = _track.MusicPath;

        BackingPath =
            ManifestPath(AudioVariant.Karaoke) ??
            ManifestPath(AudioVariant.Backing) ??
            (music is null ? null : KaraokeNaming.VariantPathFor(music, AudioVariant.Karaoke)) ??
            music;

        VocalsPath =
            ManifestPath(AudioVariant.Vocals) ??
            (music is null ? null : KaraokeNaming.VariantPathFor(music, AudioVariant.Vocals));
    }

    // ---------------------------------------------------------------- waveform

    private async Task LoadWaveformAsync(CancellationToken ct)
    {
        if (VocalsPath is null)
        {
            Peaks = Array.Empty<float>();
            DurationSeconds = _track.Duration.TotalSeconds;
            return;
        }

        var path = VocalsPath;
        var built = await Task.Run(() => BuildPeaks(path, ct), ct).ConfigureAwait(true);
        Peaks = built.Peaks;
        DurationSeconds = built.Seconds > 0 ? built.Seconds : _track.Duration.TotalSeconds;
        OnPropertyChanged(nameof(PositionText));
    }

    private static (IReadOnlyList<float> Peaks, double Seconds) BuildPeaks(string path, CancellationToken ct)
    {
        using var reader = new NAudio.Wave.AudioFileReader(path);
        int capacity = (int)Math.Min(int.MaxValue, reader.Length);
        var all = new List<float>((int)Math.Min(capacity, 48_000 * 2 * 60 * 8));
        var buffer = new float[48_000 * 2];
        int read;
        while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            for (int i = 0; i < read; i++) all.Add(buffer[i]);
        }

        const int buckets = 2400;
        return (StudioRenderMath.Peaks(all, reader.WaveFormat.Channels, buckets),
                reader.TotalTime.TotalSeconds);
    }

    // ---------------------------------------------------------------- preview

    private async Task StartPreviewAsync()
    {
        if (_track.MusicPath is null || BackingPath is null || VocalsPath is null)
        {
            PreviewStatus = VocalsPath is null
                ? "no vocal stem — render or add Song.vocals.mp3 to audition the gate"
                : "no backing file to preview against";
            return;
        }

        _audio?.Dispose();
        _audio = new StudioAudioHost(_settings);
        var gate = GateEnabled
            ? StudioRanges.Gate(Ranges)
                .Select(r => (TimeSpan.FromSeconds(r.Start), TimeSpan.FromSeconds(r.End)))
                .ToList()
            : new List<(TimeSpan, TimeSpan)>();
        try
        {
            await _audio.OpenAsync(BackingPath, VocalsPath, gate, _lifetime.Token).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            Log.Error("studio: preview open failed", ex);
            PreviewStatus = $"preview failed: {ex.Message}";
            return;
        }

        PreviewStatus = _audio.OutputAvailable
            ? $"preview ready — vocals only · {_audio.OutputStatus}"
            : $"preview silent — {_audio.OutputStatus}";

        ApplyLoop();
    }

    private void OnTick()
    {
        if (_audio is null) return;

        PositionSeconds = _audio.Position.TotalSeconds;
        IsPlaying = _audio.State == TransportState.Playing;
        OnPropertyChanged(nameof(PositionText));
        OnPropertyChanged(nameof(PlayGlyph));
    }

    [RelayCommand]
    private void PlayPause()
    {
        if (_audio is null) return;

        if (_audio.State == TransportState.Playing) _audio.Pause();
        else
        {
            if (LoopEnabled && SelectedRange is { } range)
                _audio.SetLoop(TimeSpan.FromSeconds(range.StartSeconds), TimeSpan.FromSeconds(range.EndSeconds));
            _audio.Play();
        }
    }

    [RelayCommand]
    private void Stop()
    {
        _audio?.Pause();
        _audio?.Seek(TimeSpan.Zero);
        PositionSeconds = 0;
    }

    public void SeekTo(double seconds) => _audio?.Seek(TimeSpan.FromSeconds(seconds));

    [RelayCommand]
    private void ToggleLoop()
    {
        LoopEnabled = !LoopEnabled;
        ApplyLoop();
    }

    private void ApplyLoop()
    {
        if (_audio is null) return;

        if (LoopEnabled && SelectedRange is { } range && range.DurationSeconds > StudioRangeItem.MinSeconds)
        {
            _audio.SetLoop(TimeSpan.FromSeconds(range.StartSeconds), TimeSpan.FromSeconds(range.EndSeconds));
            RangeStatus = $"looping {range.SpanText}";
        }
        else
        {
            _audio.ClearLoop();
        }
    }

    // ---------------------------------------------------------------- gate

    /// <summary>
    /// The gate is exactly the enabled ranges, pushed on every change. Turning a
    /// range on is what makes it part of the gate, which is why there is no
    /// separate "apply gate" step.
    /// </summary>
    public void ApplyGate()
    {
        if (_audio is null) return;

        var gate = GateEnabled
            ? StudioRanges.Gate(Ranges).Select(r => (TimeSpan.FromSeconds(r.Start), TimeSpan.FromSeconds(r.End))).ToList()
            : new List<(TimeSpan, TimeSpan)>();

        _audio.SetGate(gate);
    }

    [RelayCommand]
    private void ToggleGate()
    {
        GateEnabled = !GateEnabled;
        ApplyGate();
    }

    // ---------------------------------------------------------------- ranges

    /// <summary>Called by the waveform when the operator finishes a drag.</summary>
    public void MarkRange(double startSeconds, double endSeconds)
    {
        double a = Math.Min(startSeconds, endSeconds);
        double b = Math.Max(startSeconds, endSeconds);
        if (b - a < StudioRangeItem.MinSeconds)
        {
            RangeStatus = "range too short — drag wider than 50 ms";
            return;
        }

        var snapA = StudioRanges.SnapToLowEnergy(Peaks, a, DurationSeconds);
        var snapB = StudioRanges.SnapToLowEnergy(Peaks, b, DurationSeconds);
        var item = new StudioRangeItem(snapA.Seconds, snapB.Seconds) { Enabled = true };
        item.Note = DescribeSnap(snapA, snapB);

        AddRange(item);
        RangeStatus = $"marked {item.SpanText}";
    }

    private static string DescribeSnap(SnapResult a, SnapResult b)
    {
        if (!a.Snapped && !b.Snapped) return "";
        var parts = new List<string>(2);
        if (a.Snapped) parts.Add($"start snapped {a.From - a.Seconds:+0.00;-0.00}s");
        if (b.Snapped) parts.Add($"end snapped {b.Seconds - b.From:+0.00;-0.00}s");
        return string.Join(" · ", parts);
    }

    private void AddRange(StudioRangeItem item)
    {
        item.PropertyChanged += OnRangeChanged;
        Ranges.Add(item);
        SelectedRange = item;
        ApplyGate();
    }

    private void OnRangeChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(StudioRangeItem.Enabled)
            or nameof(StudioRangeItem.StartSeconds)
            or nameof(StudioRangeItem.EndSeconds))
        {
            ApplyGate();
            ApplyLoop();
        }
    }

    [RelayCommand]
    private void DeleteRange()
    {
        if (SelectedRange is not { } range) return;
        range.PropertyChanged -= OnRangeChanged;
        Ranges.Remove(range);
        SelectedRange = Ranges.LastOrDefault();
        ApplyGate();
        RangeStatus = "range removed";
    }

    [RelayCommand]
    private void ToggleRange()
    {
        if (SelectedRange is not { } range) return;
        range.Enabled = !range.Enabled;
        RangeStatus = $"{range.SpanText} {(range.Enabled ? "is part of the gate" : "is out of the gate")}";
    }

    [RelayCommand]
    private void NudgeStart(string? seconds) => Nudge(StudioRangeEdge.Start, ParseStep(seconds));

    [RelayCommand]
    private void NudgeEnd(string? seconds) => Nudge(StudioRangeEdge.End, ParseStep(seconds));

    /// <summary>
    /// The XAML passes the nudge as text so the same bounded step works from a
    /// button and from a future shortcut; anything unparseable is no move at all.
    /// </summary>
    private static double ParseStep(string? seconds) =>
        double.TryParse(seconds, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out double value)
            ? Math.Clamp(value, -NudgeStep * 4, NudgeStep * 4)
            : 0;

    private void Nudge(StudioRangeEdge edge, double seconds)
    {
        if (SelectedRange is not { } range) return;

        double boundary = edge == StudioRangeEdge.Start ? range.StartSeconds : range.EndSeconds;
        var snap = StudioRanges.SnapToLowEnergy(Peaks, boundary + seconds, DurationSeconds);
        double applied = StudioRanges.Nudge(range, edge, snap.Seconds - boundary, DurationSeconds);
        if (Math.Abs(applied) > 0.0001)
        {
            range.Note = snap.Snapped
                ? $"{(edge == StudioRangeEdge.Start ? "start" : "end")} snapped to a quiet point"
                : "";
        }

        RangeStatus = range.SpanText;
    }

    [RelayCommand]
    private void MarkSelectedSpan()
    {
        if (_candidate is not { } candidate) return;
        MarkRange(candidate.Start, candidate.End);
    }

    // ---------------------------------------------------------------- lyrics

    private async Task LoadLyricsAsync(CancellationToken ct)
    {
        LyricsDocument? doc;
        try
        {
            var lookup = await _lyrics.GetLyricsAsync(_track, ct).ConfigureAwait(true);
            doc = lookup.Document;
            if (doc is null)
            {
                StatusText = string.IsNullOrWhiteSpace(lookup.MissStatus)
                    ? "no lyrics for this track"
                    : lookup.MissStatus;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warn($"studio: lyrics lookup failed: {ex.Message}");
            doc = null;
        }

        _document = LyricEdits.Apply(doc, _metadata.GetLyricEdits(_track.RelativeKey), _track.Duration);
        RebuildLyricRows();
    }

    private void RebuildLyricRows()
    {
        LyricRows.Clear();
        _spans = LyricLineSpans.Spans(_document, _timings, DurationSeconds);

        if (_document is null) return;

        for (int i = 0; i < _document.Lines.Count; i++)
        {
            var span = i < _spans.Count
                ? _spans[i]
                : (Start: _document.Lines[i].Time, End: _document.Lines[i].Time);
            LyricRows.Add(new StudioLyricRow
            {
                Index = i,
                Line = _document.Lines[i],
                Start = span.Start,
                End = span.End,
            });
        }
    }

    partial void OnSelectedLyricChanged(StudioLyricRow? value)
    {
        if (value is null)
        {
            _candidate = null;
            LyricCandidate = "";
            return;
        }

        _candidate = (value.Start.TotalSeconds, value.End.TotalSeconds);
        LyricCandidate = $"line {value.Index + 1}: {value.SpanText} — Mark range adds it to the gate";
        SeekTo(value.Start.TotalSeconds);
    }

    /// <summary>
    /// Drag a lyric line's edge marker: the line keeps its start, the operator picks
    /// where it ends. Persisted through the metadata store, never the lyrics cache.
    /// </summary>
    public void ResizeLyricEnd(StudioLyricRow row, double deltaSeconds)
    {
        if (row is null || _document is null) return;

        int startMs = (int)Math.Round(row.Start.TotalMilliseconds);
        int endMs = (int)Math.Round(row.End.TotalMilliseconds + deltaSeconds * 1000);

        var resize = LyricLineSpans.Resize(startMs, endMs);
        _timings = LyricLineSpans.With(_timings, resize);
        _metadata.SetLyricLineTimings(_track.RelativeKey, _timings);

        RebuildLyricRows();
        SelectedLyric = LyricRows.FirstOrDefault(r => r.Index == row.Index);
        StatusText = $"line {row.Index + 1} end moved to {TimeSpan.FromMilliseconds(resize.EndMs):m\\:ss\\.fff}";
    }

    // ---------------------------------------------------------------- stems CRUD

    [RelayCommand]
    private void AddStem()
    {
        if (_assets is null || _trackId <= 0)
        {
            StatusText = "cannot add a stem: " + ManifestHealth;
            return;
        }

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Add an existing stem for this track",
            Filter = "Audio|*.mp3;*.flac;*.wav;*.m4a;*.ogg|All files|*.*",
            CheckFileExists = true,
        };

        if (dialog.ShowDialog() != true) return;

        var variant = KaraokeNaming.VariantOf(dialog.FileName);
        if (variant == AudioVariant.Original)
        {
            StatusText = "that file name carries no stem marker (.karaoke / .backing / .vocals / .gated), so its kind is unknown";
            return;
        }

        RegisterFile(variant, dialog.FileName);
    }

    /// <summary>Point one kind at an existing file, through the manifest.</summary>
    [RelayCommand]
    private void UseFile(StudioStemRow? row)
    {
        if (row is null || _assets is null || _trackId <= 0)
        {
            StatusText = "cannot replace a stem: " + ManifestHealth;
            return;
        }

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = $"Use an existing file as the {row.DisplayName} stem",
            Filter = "Audio|*.mp3;*.flac;*.wav;*.m4a;*.ogg|All files|*.*",
            CheckFileExists = true,
        };

        if (dialog.ShowDialog() != true) return;

        RegisterFile(row.Variant, dialog.FileName);
    }

    private void RegisterFile(AudioVariant variant, string path)
    {
        if (_assets is null || _trackId <= 0) return;

        try
        {
            _assets.Set(new KaraokeAsset
            {
                TrackId = _trackId,
                Variant = variant,
                Path = path,
                OffsetMs = 0,
                AddedUtc = DateTime.UtcNow,
                Model = "operator",
                SourceHash = null,
                SettingsJson = null,
                Status = "ready",
                DurationMs = (long)Math.Round(Math.Max(0, MediaSeconds(path)) * 1000),
            });
        }
        catch (Exception ex)
        {
            StatusText = $"could not record the stem: {ex.Message}";
            return;
        }

        RefreshStems();
        ResolvePaths();
        StatusText = $"recorded {KaraokeNaming.KindOf(variant)} → {Path.GetFileName(path)}";
    }

    private static double MediaSeconds(string path)
    {
        try
        {
            using var reader = new NAudio.Wave.AudioFileReader(path);
            return reader.TotalTime.TotalSeconds;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// Re-render one stem. The Studio's own render is the gated mix; the other
    /// kinds are produced by "Make Karaoke Version", so this points the operator
    /// there instead of pretending the Studio can separate.
    /// </summary>
    [RelayCommand]
    private async Task Rerender(StudioStemRow? row)
    {
        if (row is null) return;

        if (row.IsGated)
        {
            await RenderAsync();
            return;
        }

        StatusText = $"{row.DisplayName} is produced by Make Karaoke Version; this window renders the gated mix";
    }

    [RelayCommand]
    private void RemoveStem(StudioStemRow? row)
    {
        if (row is null) return;

        if (_assets is null || _trackId <= 0)
        {
            StatusText = "cannot remove a stem: " + ManifestHealth;
            return;
        }

        var confirm = System.Windows.MessageBox.Show(
            $"Remove the {row.DisplayName} manifest row for “{Title}”?\n\n" +
            "The file on disk is NOT deleted — only the manifest row that points at it.",
            "Karaoke Track Studio",
            System.Windows.MessageBoxButton.OKCancel,
            System.Windows.MessageBoxImage.Warning,
            System.Windows.MessageBoxResult.Cancel);

        if (confirm != System.Windows.MessageBoxResult.OK) return;

        try
        {
            _assets.Delete(_trackId, row.Variant);
        }
        catch (Exception ex)
        {
            StatusText = $"could not remove the row: {ex.Message}";
            return;
        }

        RefreshStems();
        ResolvePaths();
        StatusText = $"removed the {row.DisplayName} row; {Path.GetFileName(row.FullPath)} is untouched";
    }

    // ---------------------------------------------------------------- render

    [RelayCommand]
    private async Task RenderAsync()
    {
        if (IsRendering) return;

        if (_assets is null || _trackId <= 0)
        {
            RenderStatus = "cannot render: " + ManifestHealth;
            return;
        }

        if (VocalsPath is null) { RenderStatus = "no vocal stem to gate"; return; }
        if (BackingPath is null) { RenderStatus = "no backing file to mix against"; return; }
        if (SourcePath is null) { RenderStatus = "track has no music file path"; return; }

        var ranges = Ranges.ToList();
        if (!ranges.Any(r => r.Enabled)) { RenderStatus = "mark and switch on at least one range"; return; }

        var repo = _assets;
        long trackId = _trackId;
        string title = Title;

        IsRendering = true;
        RenderPercent = 0;
        RenderStatus = "queued";
        var row = ActivityFeed.Shared.Start(
            ActivityKind.Karaoke, $"studio:{_track.RelativeKey}", title,
            canCancel: false, source: "studio",
            outputPath: KaraokeNaming.GatedPathFor(SourcePath));

        var progress = new Progress<(double Percent, string Stage)>(p =>
        {
            RenderPercent = p.Percent;
            RenderStatus = p.Stage;
            ActivityFeed.Shared.Update(row, DownloadState.Converting, p.Percent, p.Stage);
        });

        try
        {
            var request = new StudioRenderRequest(
                SourcePath, BackingPath, VocalsPath, ranges, title, trackId, repo.Set);

            var result = await StudioRenderer.RenderAsync(request, progress, _lifetime.Token)
                .ConfigureAwait(true);

            _lastRender = result;
            OnPropertyChanged(nameof(HasRender));
            RenderPercent = result.Ok ? 100 : 0;
            RenderStatus = result.Ok ? "done" : "failed";
            RenderResultText = result.Ok
                ? $"{Path.GetFileName(result.Path)} — {StudioRanges.Describe(ranges)}"
                : result.Error ?? result.Message;
            RenderDeltaText = result.Ok ? result.Delta.Describe() : "";

            ActivityFeed.Shared.Update(row,
                result.Ok ? DownloadState.Done : DownloadState.Failed,
                result.Ok ? 100 : null,
                result.Ok ? result.Summary : null,
                result.Ok ? null : result.Error);

            RefreshStems();
            ResolvePaths();
            StatusText = result.Ok ? result.Summary : result.Message;
        }
        catch (OperationCanceledException)
        {
            RenderStatus = "cancelled";
            ActivityFeed.Shared.Update(row, DownloadState.Cancelled, null, "cancelled");
        }
        catch (Exception ex)
        {
            Log.Error("studio: render failed", ex);
            RenderStatus = $"failed: {ex.Message}";
            ActivityFeed.Shared.Update(row, DownloadState.Failed, null, null, ex.Message);
        }
        finally
        {
            IsRendering = false;
        }
    }

    // ---------------------------------------------------------------- lifecycle

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        _tick.Stop();
        KaraokeAssetRepository.Written -= OnManifestWritten;
        try { _lifetime.Cancel(); } catch { /* already gone */ }
        _audio?.Dispose();
        _audio = null;
        _lifetime.Dispose();
    }
}
