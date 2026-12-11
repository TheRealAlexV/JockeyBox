using System.Collections;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JockeyBox.Downloads;
using JockeyBox.Data;
using JockeyBox.Library;
using JockeyBox.Lyrics;
using JockeyBox.Playback;
using JockeyBox.Settings;
using JockeyBox.Sources;
using JockeyBox.Spotify;
using JockeyBox.Tools;
using JockeyBox.Views;
using JockeyBox.YouTube;

namespace JockeyBox.ViewModels;

/// <summary>
/// The Spotify tab: browse the account's playlists, show which tracks are
/// already in the library, and push the rest through the download queue.
///
/// Audio itself never comes from Spotify (its Web Playback SDK is browser-only
/// and the Web API exposes 30-second previews), so auditioning streams the
/// chosen YouTube upload straight into ffplay (<see cref="PreviewStreamPlayer"/>)
/// and deck playback resolves it through the download pipeline - see
/// StreamResolver.
/// </summary>
public partial class SpotifyViewModel : ObservableObject
{
    private readonly AppSettings _settings;
    private readonly PlaylistStore _store;
    private readonly DownloadQueue _queue;
    private readonly LibraryLedger _ledger;
    private readonly SpotifyOAuthService _oauth;
    private readonly SpotifyApi _api;
    private readonly Func<SourceTrack, Task> _play;
    private readonly Action<SourceTrack>? _addToQueue;

    /// <summary>
    /// Library-side verbs for a remote row (own playlists, karaoke facts, reveal,
    /// separate). Owned by MainViewModel; null only in design-time/unit contexts.
    /// </summary>
    private readonly RemoteTrackHost? _remote;

    /// <summary>Streams auditions through yt-dlp | ffplay; owns no deck state.</summary>
    private readonly StreamPreviewTransport _stream;

    /// <summary>
    /// Session cache of fetched playlists, so switching tabs is instant. Each entry
    /// carries when it was fetched: the cache is a rendering shortcut, not a source of
    /// truth, so it expires (<see cref="TrackCacheTtl"/>) and the API layer decides
    /// from Spotify's <c>snapshot_id</c> whether a walk is actually needed.
    /// </summary>
    private readonly Dictionary<string, (List<SourceTrack> Tracks, DateTimeOffset FetchedUtc)> _trackCache =
        new(StringComparer.Ordinal);

    /// <summary>
    /// How long the session's fetched rows are trusted. Within it, switching tabs costs
    /// no request. After it, one metadata read per playlist decides whether the rows
    /// changed - so an edit made on Spotify's own client appears without a manual
    /// refresh and without ever waiting out the hours-long content TTL.
    /// </summary>
    private static readonly TimeSpan TrackCacheTtl = TimeSpan.FromMinutes(2);

    /// <summary>Set by the explicit refresh command; the next track load ignores cache freshness.</summary>
    private bool _forceLibraryRefresh;

    /// <summary>Cancels the previous playlist's track fetch when the selection changes.</summary>
    private CancellationTokenSource? _loadCts;

    /// <summary>Selection -> painted rows, for the switch timing line.</summary>
    private System.Diagnostics.Stopwatch? _switchWatch;

    /// <summary>The playlist whose tracks are currently in <see cref="Tracks"/>; null while loading.</summary>
    private string? _tracksOwnerId;

    private bool _suppressSelection;

    // Per-batch karaoke: MainViewModel decides on vocal removal per finished
    // download by reading AppSettings.DownloadAutoKaraoke, so a batch sets that
    // flag for its duration and the last finished item puts the old value back.
    private bool _karaokeRestorePending;
    private bool _karaokeValueBeforeBatch;

    public SpotifyViewModel(AppSettings settings, PlaylistStore store, DownloadQueue queue,
                            LibraryLedger ledger, SpotifyOAuthService oauth,
                            Func<SourceTrack, Task> play,
                            IPreviewTransport? previewTransport = null,
                            Action<SourceTrack>? addToQueue = null,
                            StreamPreviewTransport? streamPreview = null,
                            RemoteTrackHost? remoteHost = null)
    {
        _settings = settings;
        _store = store;
        _queue = queue;
        _ledger = ledger;
        _oauth = oauth;
        _api = new SpotifyApi(settings, oauth);
        _play = play;
        _addToQueue = addToQueue;
        _remote = remoteHost;

        // "Add to playlist ▸" on the track menu: the user's own playlists, plus
        // create-and-add. A row only needs to exist, not to be downloaded.
        if (_remote is not null)
            LibraryPlaylists = new RemotePlaylistTargets(store, _remote.AddToPlaylist);

        // Preview = a real stream (yt-dlp piped into ffplay, nothing written to
        // disk). The deck transport can no longer be the preview transport:
        // that path resolved the whole file into the stream cache first.
        var incoming = previewTransport as StreamPreviewTransport;
        _stream = streamPreview ?? incoming ?? StreamPreviewTransport.CreateDefault();
        Preview = new PreviewBarViewModel(_stream);
        _stream.StatusChanged += (_, message) => Dispatcher(() =>
        {
            if (!string.IsNullOrWhiteSpace(message)) StatusText = message;
        });

        TracksView = CollectionViewSource.GetDefaultView(Tracks);
        TracksView.Filter = FilterTrack;
        ApplySortOrder();

        _queue.ItemFinished += item => Dispatcher(() =>
        {
            if (item.Kind == DownloadKind.Library) ReconcileTrack(item.Track);
            UpdateCounts();
            RestoreKaraokeChoiceWhenIdle();
        });
        // Idle pass: un-wedges rows left mid-transfer by a cancelled/failed item.
        _queue.Drained += () => Dispatcher(() =>
        {
            Reconcile(Tracks);
            UpdateCounts();
            RestoreKaraokeChoiceWhenIdle();
        });

        GenerateKaraokeAfterBatch = _settings.DownloadAutoKaraoke;
        RefreshConnectionState();
        StatusText = ConnectionStateText;

        if (IsLoggedIn)
            _ = InitializeAsync();
    }

    // ---- bindable state ---------------------------------------------------

    /// <summary>Preview transport strip under the track table (position/seek/play-pause).</summary>
    public PreviewBarViewModel Preview { get; }

    /// <summary>
    /// The settings object the shell seams persist their positions into. The app builds
    /// this view model with the same instance <c>MainViewModel.SettingsRef</c> exposes,
    /// so the Spotify rail remembers its width exactly like the dock seams do.
    /// </summary>
    public AppSettings SettingsRef => _settings;

    public ObservableCollection<SpotifyPlaylistInfo> Playlists { get; } = new();
    public BulkObservableCollection<SourceTrack> Tracks { get; } = new();
    public ICollectionView TracksView { get; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CreateSpotifyPlaylistCommand))]
    [NotifyCanExecuteChangedFor(nameof(AddSelectedToSpotifyPlaylistCommand))]
    [NotifyCanExecuteChangedFor(nameof(RemoveSelectedFromSpotifyPlaylistCommand))]
    private bool _isLoggedIn;

    [ObservableProperty] private bool _hasPlaylistScopes;

    /// <summary>
    /// Mirror of the OAuth grant for the write commands. A read-only grant (made
    /// before playlist editing existed) leaves this false and the tab offers
    /// <see cref="ShowReauthorize"/> instead.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CreateSpotifyPlaylistCommand))]
    [NotifyCanExecuteChangedFor(nameof(AddSelectedToSpotifyPlaylistCommand))]
    [NotifyCanExecuteChangedFor(nameof(RemoveSelectedFromSpotifyPlaylistCommand))]
    private bool _hasPlaylistWriteScopes;

    [ObservableProperty] private string _accountName = "";
    [ObservableProperty] private string _statusText = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CreateSpotifyPlaylistCommand))]
    [NotifyCanExecuteChangedFor(nameof(AddSelectedToSpotifyPlaylistCommand))]
    [NotifyCanExecuteChangedFor(nameof(RemoveSelectedFromSpotifyPlaylistCommand))]
    private bool _isBusy;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddSelectedToSpotifyPlaylistCommand))]
    [NotifyCanExecuteChangedFor(nameof(RemoveSelectedFromSpotifyPlaylistCommand))]
    private SpotifyPlaylistInfo? _selectedPlaylist;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddSelectedToSpotifyPlaylistCommand))]
    [NotifyCanExecuteChangedFor(nameof(RemoveSelectedFromSpotifyPlaylistCommand))]
    [NotifyCanExecuteChangedFor(nameof(SeparateSelectedKaraokeCommand))]
    [NotifyCanExecuteChangedFor(nameof(SeparateSelectedKaraokeKeepBackingCommand))]
    [NotifyCanExecuteChangedFor(nameof(SeparateSelectedKaraokeVocalsOnlyCommand))]
    [NotifyCanExecuteChangedFor(nameof(RevealSelectedFileCommand))]
    [NotifyPropertyChangedFor(nameof(HasLocalFileForSelected))]
    private SourceTrack? _selectedTrack;

    [ObservableProperty] private string _filterText = "";

    /// <summary>
    /// The shared strip's sort state, applied to <see cref="TracksView"/> by
    /// <see cref="ApplySortOrder"/>. Kept here because the view is what is bound:
    /// the strip only holds the intent while the collection is replaced.
    /// </summary>
    private TrackSortField _sortField = TrackSortField.TrackName;
    private bool _sortDescending;

    /// <summary>Name typed into the "+ New" box on the Spotify tab.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CreateSpotifyPlaylistCommand))]
    private string _newPlaylistName = "";

    /// <summary>
    /// True when no Spotify app Client ID is configured. The built-in client
    /// cannot be granted the playlist scopes, so playlist import is impossible
    /// until the user supplies their own app id.
    /// </summary>
    [ObservableProperty] private bool _needsClientId;

    /// <summary>
    /// Set when Spotify rejected a write with 401/403 even though the stored grant
    /// claims the write scopes - the grant is then no longer trustworthy, so the
    /// tab offers Re-authorize and holds the write commands until the next login
    /// or refresh clears this.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CreateSpotifyPlaylistCommand))]
    [NotifyCanExecuteChangedFor(nameof(AddSelectedToSpotifyPlaylistCommand))]
    [NotifyCanExecuteChangedFor(nameof(RemoveSelectedFromSpotifyPlaylistCommand))]
    private bool _writeScopeRejected;

    /// <summary>Mirror of the OAuth grant that the playlist screens care about.</summary>
    public bool HasPlaylistAccess => HasPlaylistScopes;

    /// <summary>
    /// Show the Re-authorize button when signed in without playlist editing
    /// (the only case where re-consent buys something). Hidden when signed out -
    /// plain Connect is the right button then.
    /// </summary>
    public bool ShowReauthorize =>
        IsLoggedIn && !NeedsClientId && (!HasPlaylistWriteScopes || WriteScopeRejected);

    /// <summary>Tooltip on the write controls, explaining a disabled command.</summary>
    public string WriteTooltip => !IsLoggedIn
        ? "Connect Spotify first."
        : WriteScopeRejected
            ? "Spotify refused the last edit - press Re-authorize to grant playlist editing."
            : !HasPlaylistWriteScopes
                ? "Re-authorize Spotify to grant playlist editing."
                : "Add or remove the selected track on the selected playlist.";

    /// <summary>One-line connection state for the tab and the setup dialog caller.</summary>
    [ObservableProperty] private string _connectionStateText = "";

    /// <summary>
    /// Send every track from the next download batch through vocal removal once
    /// it lands. Defaults to the global Downloads setting.
    /// </summary>
    [ObservableProperty] private bool _generateKaraokeAfterBatch;

    [ObservableProperty] private int _totalCount;
    [ObservableProperty] private int _inLibraryCount;
    [ObservableProperty] private int _queuedCount;
    [ObservableProperty] private int _failedCount;
    [ObservableProperty] private double _playlistProgress;

    public string ConnectLabel => IsLoggedIn
        ? (HasPlaylistScopes ? "Reconnect" : "Grant playlist access")
        : "Connect Spotify";

    public string CountsText => TotalCount == 0
        ? ""
        : $"{InLibraryCount}/{TotalCount} in library \u00b7 {QueuedCount} downloading" +
          (FailedCount > 0 ? $" \u00b7 {FailedCount} failed" : "");

    // ---- commands ---------------------------------------------------------

    [RelayCommand]
    private async Task ConnectAsync()
    {
        // No own app id yet: the built-in client would only return invalid_scope,
        // so walk the user through creating one instead of failing silently.
        if (NeedsClientId)
        {
            ShowSetupDialog();
            return;
        }

        try
        {
            IsBusy = true;
            StatusText = "Opening Spotify in your browser\u2026";
            await _oauth.LoginAsync(includePlaylists: true, CancellationToken.None);
            RefreshConnectionState();
            StatusText = HasPlaylistAccess
                ? "Connected. Loading playlists\u2026"
                : ConnectionStateText;
            await InitializeAsync();
        }
        catch (Exception ex)
        {
            Log.Error("Spotify login failed", ex);
            StatusText = $"Spotify login failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Open the Spotify developer dashboard in the browser.</summary>
    [RelayCommand]
    private void OpenSpotifyAppDashboard() => SpotifySetupDialog.OpenDeveloperDashboard();

    /// <summary>
    /// Show the three-step setup dialog and fold the result back into this
    /// view model. The dialog owns the client id box and runs the login itself.
    /// </summary>
    private void ShowSetupDialog()
    {
        var dialog = new SpotifySetupDialog(_settings, _oauth);
        var owner = Application.Current?.MainWindow;
        if (owner != null && owner.IsVisible && !ReferenceEquals(owner, dialog))
            dialog.Owner = owner;

        dialog.ShowDialog();

        RefreshConnectionState();
        StatusText = ConnectionStateText;

        if (IsLoggedIn && HasPlaylistAccess)
            _ = InitializeAsync();
    }

    [RelayCommand]
    private void Disconnect()
    {
        _oauth.Logout();
        Playlists.Clear();
        CancelTrackLoad();
        Tracks.Clear();
        _tracksOwnerId = null;
        _trackCache.Clear();
        AccountName = "";
        UpdateCounts();
        RefreshConnectionState();
        StatusText = ConnectionStateText;
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        // "Refresh" means the playlist in front of the operator. Marking every listing
        // stale - the old behaviour - made the next open of each playlist re-walk it
        // from page 1, so a one-playlist intent cost one walk per playlist visited.
        if (SelectedPlaylist is { } info)
        {
            _api.InvalidatePlaylist(info.Id);
            _trackCache.Remove(info.Id);
            _forceLibraryRefresh = true;
            await LoadTracksAsync(info).ConfigureAwait(true);
            return;
        }

        _api.InvalidateLibraryCache();
        _trackCache.Clear();
        _forceLibraryRefresh = true;
        await InitializeAsync(forceReload: true).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task DownloadAllAsync()
    {
        if (SelectedPlaylist == null || Tracks.Count == 0) return;

        // Only ever queue the table that belongs to the visible selection.
        if (_tracksOwnerId != SelectedPlaylist.Id)
        {
            StatusText = $"Still loading {SelectedPlaylist.Name} - try again in a moment.";
            return;
        }

        var pending = Tracks.Where(t => t.State is SourceTrackState.New or SourceTrackState.Failed).ToList();
        if (pending.Count == 0)
        {
            StatusText = "Everything in this playlist is already downloaded.";
            return;
        }

        if (pending.Count > 300)
        {
            var answer = MessageBox.Show(
                $"Download {pending.Count} tracks from \"{SelectedPlaylist.Name}\" into the library?",
                "JockeyBox", MessageBoxButton.OKCancel, MessageBoxImage.Question);
            if (answer != MessageBoxResult.OK) return;
        }

        foreach (var track in pending) StopPreviewIfPlaying(track);

        RememberPlaylist(SelectedPlaylist, Tracks);
        ApplyKaraokeChoiceToBatch();
        var queued = _queue.EnqueueMany(pending);
        UpdateCounts();
        StatusText = $"Downloading {queued} track(s) into the library.";
        Log.Info($"Spotify: queued {queued} of {pending.Count} from {SelectedPlaylist.Name}");
        await Task.CompletedTask;
    }

    [RelayCommand]
    private async Task DownloadSelectedAsync()
    {
        if (SelectedTrack == null) return;
        EnqueueForDownload(SelectedTrack);
        StatusText = $"Download of {SelectedTrack.DisplayName} added to the download queue.";
        await Task.CompletedTask;
    }

    /// <summary>Download the selection and start its preview stream in the deck right away.</summary>
    [RelayCommand]
    private async Task DownloadAndPlaySelectedAsync()
    {
        if (SelectedTrack == null) return;
        var track = SelectedTrack;
        StopPreviewIfPlaying(track);
        EnqueueForDownload(track);
        StatusText = $"Downloading {track.DisplayName} \u2014 playing the stream now\u2026";
        await PlayInDeckAsync(track);
        StatusText = $"Downloading {track.DisplayName} \u00b7 playing the preview stream.";
    }

    /// <summary>One place for "this track goes to the library now": persistence, karaoke, counters.</summary>
    private void EnqueueForDownload(SourceTrack track)
    {
        // Preview and download of the same upload must not overlap; the stream
        // is a live pipe, so it would keep playing under the download.
        StopPreviewIfPlaying(track);
        if (SelectedPlaylist != null && _tracksOwnerId == SelectedPlaylist.Id)
            RememberPlaylist(SelectedPlaylist, Tracks);
        ApplyKaraokeChoiceToBatch();
        _queue.Enqueue(track);
        UpdateCounts();
    }

    [RelayCommand]
    private void AddToQueue(SourceTrack? track)
    {
        track ??= SelectedTrack;
        if (track == null || _addToQueue == null) return;

        _addToQueue(track);
        StatusText = $"Added {track.DisplayName} to the playback queue.";
    }

    [RelayCommand]
    private async Task PlaySelectedAsync()
    {
        if (SelectedTrack == null) return;
        StatusText = $"Resolving {SelectedTrack.DisplayName}\u2026";
        await PlayInDeckAsync(SelectedTrack);
        StatusText = $"Playing {SelectedTrack.DisplayName}.";
    }

    // ---- versions (pick a YouTube upload before downloading) --------------

    /// <summary>How many YouTube hits a version search asks for; the panel keeps at most 50.</summary>
    private const int VersionSearchResults = 30;

    /// <summary>Hard cap on candidates shown, so a wide search cannot flood the panel.</summary>
    private const int MaxVersionCandidates = 50;

    /// <summary>YouTube uploads that could stand in for <see cref="VersionsTarget"/>.</summary>
    public ObservableCollection<VersionCandidate> Versions { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsVersionsVisible))]
    private SourceTrack? _versionsTarget;

    [ObservableProperty] private bool _isFindingVersions;
    [ObservableProperty] private string _versionsHeader = "";

    public bool IsVersionsVisible => VersionsTarget != null;

    /// <summary>
    /// Search YouTube for "{Artist} {Title}" and list the uploads, closest
    /// running length first. This is the "which version?" step: Spotify only
    /// tells us the song exists, not which upload to fetch.
    /// </summary>
    [RelayCommand]
    private async Task FindVersionsAsync(SourceTrack? track)
    {
        track ??= SelectedTrack;
        if (track == null) return;

        VersionsTarget = track;
        Versions.Clear();
        AddLocalTakes(track);
        IsFindingVersions = true;

        var query = track.SearchQuery;
        VersionsHeader = $"Looking for \"{query}\" on YouTube\u2026";
        StatusText = VersionsHeader;

        try
        {
            var results = await YouTubeApi.SearchAsync(query, VersionSearchResults, _settings, CancellationToken.None)
                .ConfigureAwait(true);
            if (!ReferenceEquals(VersionsTarget, track)) return;   // superseded by another row

            var targetSeconds = Math.Max(0, track.Duration.TotalSeconds);
            var ranked = results
                .Where(e => e != null && !string.IsNullOrWhiteSpace(e.VideoId))
                .OrderBy(e => targetSeconds > 0 ? Math.Abs(e.DurationSeconds - targetSeconds) : 0)
                .ThenByDescending(e => e.ViewCount)
                .Take(MaxVersionCandidates)
                .Select(e => new VersionCandidate(e))
                .ToList();

            foreach (var candidate in ranked) Versions.Add(candidate);
            VersionsHeader = ranked.Count == 0
                ? $"No YouTube versions found for \"{query}\"."
                : $"{ranked.Count} version(s) of {track.DisplayName} \u2014 closest length first.";
            StatusText = VersionsHeader;
        }
        catch (Exception ex)
        {
            Log.Error($"Finding versions for {track.DisplayName} failed", ex);
            VersionsHeader = $"Could not search YouTube: {ex.Message}";
            StatusText = VersionsHeader;
        }
        finally
        {
            if (ReferenceEquals(VersionsTarget, track)) IsFindingVersions = false;
        }
    }

    [RelayCommand]
    /// <summary>
    /// The row's own takes, prepended to the upload list. Only a library-owned row
    /// has files on disk, and every stem mode writes its own file, so this is one
    /// row per render that will actually play.
    /// </summary>
    private void AddLocalTakes(SourceTrack track)
    {
        if (_remote?.Karaoke.Find(track) is not { } entry) return;

        foreach (var variant in KaraokeNaming.DiscoverVariants(entry.MusicPath))
            Versions.Add(new VersionCandidate(variant));
    }

    /// <summary>
    /// Closes the versions panel. Marked <c>RelayCommand</c> because SpotifyView.xaml
    /// binds its &#x2715; to <c>CloseVersionsCommand</c>: the method was private and
    /// unattributed, so that button did nothing and the XAML named a member that did not
    /// exist. The widened binding guard (XamlBindingGuardTests) is what found it.
    /// </summary>
    [RelayCommand]
    private void CloseVersions()
    {
        Versions.Clear();
        VersionsTarget = null;
        VersionsHeader = "";
    }

    /// <summary>
    /// Download the picked upload as the Spotify track. The row keeps the
    /// Spotify identity (Id/Artist/Title/Album/Duration) and only VideoId - the
    /// upload to fetch - comes from YouTube, so the file lands in the library as
    /// "Artist - Title" and Reconcile still matches it to this row.
    /// </summary>
    [RelayCommand]
    private void DownloadVersion(VersionCandidate? candidate)
    {
        var target = VersionsTarget;
        if (candidate?.Entry is not { } entry || target == null) return;

        target.VideoId = entry.VideoId;
        target.State = SourceTrackState.New;
        target.Error = null;
        Log.Info($"Spotify: {target.DisplayName} -> YouTube {entry.VideoId} \"{entry.Title}\" ({entry.Uploader})");

        EnqueueForDownload(target);
        StatusText = $"Download of {target.DisplayName} added to the download queue \u2014 \"{entry.Title}\" ({entry.Uploader}).";
        // Clearing the list from inside a row's own command would pull that row
        // out from under the click, so let the click finish first.
        var app = Application.Current;
        if (app != null) app.Dispatcher.BeginInvoke(new Action(CloseVersions));
        else CloseVersions();
    }

    /// <summary>Audition one candidate as a live stream; nothing is written to the library or to disk.</summary>
    [RelayCommand]
    private void PreviewVersion(VersionCandidate? candidate)
    {
        var target = VersionsTarget;
        if (candidate?.Entry is not { } entry || target == null) return;

        if (string.IsNullOrWhiteSpace(entry.VideoId))
        {
            StatusText = "That upload has no video id, so it cannot be previewed.";
            return;
        }

        if (!_stream.CanStream)
        {
            // Never fall back to downloading the file just to hear it.
            StatusText = _stream.UnavailableText;
            return;
        }

        _stream.Play(PreviewUrl(entry.VideoId), $"{target.DisplayName} \u2014 {entry.Title}");
        StatusText = $"Previewing \"{entry.Title}\" ({entry.Uploader}) \u2014 streaming, nothing is saved.";
    }

    /// <summary>Audition a playlist row that already has a YouTube upload picked.</summary>
    [RelayCommand]
    private void PreviewTrack(SourceTrack? track)
    {
        track ??= SelectedTrack;
        if (track == null) return;

        if (string.IsNullOrWhiteSpace(track.VideoId))
        {
            // The dead end the search window exists to remove: a row with no
            // upload picked cannot be auditioned, so open the search for it
            // instead of telling the operator to go and find one somewhere else.
            FindYouTubeVersion(track);
            return;
        }

        if (!_stream.CanStream)
        {
            StatusText = _stream.UnavailableText;
            return;
        }

        _stream.Play(PreviewUrl(track.VideoId), track.DisplayName);
        StatusText = $"Previewing {track.DisplayName} \u2014 streaming, nothing is saved.";
    }

    /// <summary>Stops the stream, e.g. when the tab goes away.</summary>
    public void StopPreview() => _stream.Stop();

    /// <summary>Anything that plays on the deck silences the preview first: one audio source, always.</summary>
    private async Task PlayInDeckAsync(SourceTrack track)
    {
        _stream.Stop();
        await _play(track);
    }

    /// <summary>A download of the track being previewed stops the stream, so the two cannot overlap.</summary>
    private void StopPreviewIfPlaying(SourceTrack track)
    {
        if (!string.IsNullOrWhiteSpace(track.VideoId)) _stream.StopIfUrl(PreviewUrl(track.VideoId));
    }

    private static string PreviewUrl(string videoId) => $"https://www.youtube.com/watch?v={videoId}";

    /// <summary>Hand one already-chosen upload to the browser.</summary>
    [RelayCommand]
    private void OpenVersionOnYouTube(VersionCandidate? candidate) => OpenOnYouTube(candidate?.Entry?.VideoId);

    /// <summary>
    /// Play a take the row already has on disk: the versions picker lists local
    /// renders above the uploads, and this is the row action for them.
    /// </summary>
    [RelayCommand]
    private void PlayVersion(VersionCandidate? candidate)
    {
        if (candidate?.LocalVariant is not { } variant) return;
        if (VersionsTarget is not { } target) return;
        _remote?.PlayVariant(target, variant);
    }

    /// <summary>
    /// "Find on YouTube": open the search window for the selected row, filled in
    /// with its artist and title. This is the menu item's primary action now -
    /// opening a video id in a browser left the row unfixed, because the row only
    /// ever had an id once someone had already chosen an upload for it.
    /// </summary>
    [RelayCommand]
    private void OpenSelectedOnYouTube() => FindYouTubeVersion(SelectedTrack ?? VersionsTarget);

    /// <summary>
    /// The window the operator is auditioning uploads in. One at a time: the
    /// second entry point retargets it rather than stacking a twin on top.
    /// </summary>
    private YouTubeSearchWindow? _searchWindow;

    /// <summary>
    /// Open the search window for <paramref name="track"/>, or refocus the open
    /// one. The query is the row's own "Artist Title", which is exactly what the
    /// versions panel and the download queue search with, so a pick here means
    /// the same thing a pick there does.
    /// </summary>
    private void FindYouTubeVersion(SourceTrack? track)
    {
        if (track is null)
        {
            StatusText = "Pick a row first, then search YouTube for it.";
            return;
        }

        // Re-targeting means the old window's preview must not keep streaming
        // under a new list, and the old window's pick action belongs to a row
        // the operator is no longer looking at.
        if (_searchWindow is { IsLoaded: true })
        {
            _searchWindow.Close();
            _searchWindow = null;
        }

        var query = track.SearchQuery;
        var vm = new YouTubeSearchViewModel(_settings, _stream, query, track.DisplayName, entry => ChooseVersion(track, entry));
        var window = new YouTubeSearchWindow(vm);
        var owner = Application.Current?.MainWindow;
        if (owner != null && owner.IsVisible && !ReferenceEquals(owner, window))
            window.Owner = owner;

        _searchWindow = window;
        window.Closed += (_, _) => _searchWindow = null;
        window.Show();
        StatusText = $"Looking for \u201c{query}\u201d on YouTube.";
    }

    /// <summary>
    /// "Use" from the search window: the same state the versions panel's pick
    /// sets - VideoId is the upload to fetch, the row keeps its Spotify identity
    /// - minus the download, because auditioning a song is not ordering it. The
    /// row can then be previewed and queued from the tab.
    /// </summary>
    private void ChooseVersion(SourceTrack target, YtEntry entry)
    {
        target.VideoId = entry.VideoId;
        target.State = SourceTrackState.New;
        target.Error = null;
        Log.Info($"Spotify: {target.DisplayName} -> YouTube {entry.VideoId} \"{entry.Title}\" ({entry.Uploader})");

        StatusText = $"{target.DisplayName} now uses \u201c{entry.Title}\u201d ({entry.Uploader}).";

        // The versions panel listed candidates for this row and the operator has
        // just answered the question it was asking.
        if (ReferenceEquals(VersionsTarget, target)) CloseVersions();
    }

    /// <summary>Browser fallback for a row that already has an upload picked.</summary>
    private void OpenOnYouTube(string? videoId)
    {
        if (string.IsNullOrWhiteSpace(videoId))
        {
            StatusText = "No YouTube version chosen for that track yet \u2014 find versions first.";
            return;
        }

        var url = $"https://www.youtube.com/watch?v={videoId}";
        try
        {
            System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
            StatusText = $"Opened {url} in the browser.";
        }
        catch (Exception ex)
        {
            StatusText = $"Could not open the browser: {ex.Message}";
        }
    }

    /// <summary>
    /// The track handed to the queue when the user picks a specific upload.
    /// Identity: <see cref="SourceTrack.Id"/> and <see cref="SourceTrack.VideoId"/>
    /// are the *video id* of the chosen upload (so the queue fetches exactly that
    /// file and never re-runs its own YouTube search), while every metadata field
    /// the library key is built from - Title, Artist, Album, Duration, CoverUrl,
    /// PlaylistName and Source - comes from the Spotify row. The file therefore
    /// lands and tags under the Spotify artist/title, and a later reconcile finds
    /// it by (artist, title) and ticks the original row.
    /// </summary>
    private static SourceTrack BuildVersionTrack(SourceTrack target, YtEntry entry) => new()
    {
        Id = entry.VideoId,
        Source = target.Source,
        VideoId = entry.VideoId,
        Title = target.Title,
        Artist = target.Artist,
        Album = target.Album,
        DurationMs = target.DurationMs,
        CoverUrl = target.CoverUrl,
        PlaylistName = target.PlaylistName,
        State = SourceTrackState.New,
    };

    /// <summary>Refresh every playlist that was imported and has sync enabled.</summary>
    [RelayCommand]
    private async Task SyncPlaylistsAsync()
    {
        if (!IsLoggedIn || !HasPlaylistScopes) return;

        var targets = _store.Playlists
            .Where(p => p.Source == MediaSource.Spotify && p.SourceId != null && p.SyncEnabled)
            .ToList();
        if (targets.Count == 0)
        {
            StatusText = "No Spotify playlists are set to sync yet \u2014 download one first.";
            return;
        }

        IsBusy = true;
        var added = 0;
        try
        {
            foreach (var playlist in targets)
            {
                StatusText = $"Syncing {playlist.Name}\u2026";
                var fresh = await FetchTracksAsync(playlist.SourceId!, playlist.Name,
                    isLiked: playlist.SourceId == LikedSongsId, CancellationToken.None);
                var known = new HashSet<string>(playlist.Tracks.Select(t => t.Id), StringComparer.Ordinal);
                var newTracks = fresh.Where(t => !known.Contains(t.Id)).ToList();
                if (newTracks.Count == 0) continue;

                _store.AddTracks(playlist, newTracks);
                ApplyKaraokeChoiceToBatch();
                added += _queue.EnqueueMany(newTracks);
                playlist.LastSyncedUtc = DateTime.UtcNow;
            }
            _store.Save();
            StatusText = added == 0 ? "Playlists already up to date." : $"Downloading {added} new track(s).";
        }
        catch (Exception ex)
        {
            Log.Error("Spotify playlist sync failed", ex);
            StatusText = $"Sync failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ---- playlist editing -------------------------------------------------
    //
    // Writes need playlist-modify-private/-public. Everything here is guarded on
    // HasPlaylistWriteScopes and reports a 401/403 through ReportWriteAuthProblem,
    // which re-reads the grant so the Re-authorize button appears.

    private bool CanCreateSpotifyPlaylist() =>
        IsLoggedIn && HasPlaylistWriteScopes && !WriteScopeRejected && !IsBusy
        && !string.IsNullOrWhiteSpace(NewPlaylistName);

    private bool CanEditSelectedPlaylist() =>
        IsLoggedIn && HasPlaylistWriteScopes && !WriteScopeRejected && !IsBusy
        && SelectedTrack != null
        && SelectedPlaylist is { IsLikedSongs: false };

    /// <summary>Create a private playlist on the signed-in account, then show it.</summary>
    [RelayCommand(CanExecute = nameof(CanCreateSpotifyPlaylist))]
    private async Task CreateSpotifyPlaylist()
    {
        var name = NewPlaylistName.Trim();
        if (!CanCreateSpotifyPlaylist()) return;

        IsBusy = true;
        try
        {
            StatusText = $"Creating playlist \"{name}\"\u2026";
            var created = await _api.CreatePlaylistAsync(
                name, description: null, isPublic: false, CancellationToken.None).ConfigureAwait(true);

            NewPlaylistName = "";
            await ReloadPlaylistsAsync(created.Id).ConfigureAwait(true);
            StatusText = $"Created playlist \"{created.Name}\".";
        }
        catch (SpotifyApiException ex) when (ex.NeedsReauthorization)
        {
            ReportWriteAuthProblem(ex);
        }
        catch (Exception ex)
        {
            Log.Error("Creating a Spotify playlist failed", ex);
            StatusText = $"Could not create the playlist: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Add the selected track to the selected playlist (idempotent as Spotify allows duplicates).</summary>
    [RelayCommand(CanExecute = nameof(CanEditSelectedPlaylist))]
    private async Task AddSelectedToSpotifyPlaylist()
    {
        if (SelectedPlaylist is not { } playlist || SelectedTrack is not { } track) return;

        IsBusy = true;
        try
        {
            StatusText = $"Adding {track.DisplayName} to {playlist.Name}\u2026";
            var added = await _api.AddTracksToPlaylistAsync(
                playlist.Id, new[] { track.Id }, CancellationToken.None).ConfigureAwait(true);

            await ReloadPlaylistsAsync(playlist.Id).ConfigureAwait(true);
            StatusText = added == 0
                ? $"Nothing to add to {playlist.Name}."
                : $"Added {track.DisplayName} to {playlist.Name}.";
        }
        catch (SpotifyApiException ex) when (ex.NeedsReauthorization)
        {
            ReportWriteAuthProblem(ex);
        }
        catch (Exception ex)
        {
            Log.Error($"Adding a track to Spotify playlist {playlist.Name} failed", ex);
            StatusText = $"Could not add the track: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Remove the selected track from the selected playlist.</summary>
    [RelayCommand(CanExecute = nameof(CanEditSelectedPlaylist))]
    private async Task RemoveSelectedFromSpotifyPlaylist()
    {
        if (SelectedPlaylist is not { } playlist || SelectedTrack is not { } track) return;

        IsBusy = true;
        try
        {
            StatusText = $"Removing {track.DisplayName} from {playlist.Name}\u2026";
            var removed = await _api.RemoveTracksFromPlaylistAsync(
                playlist.Id, new[] { track.Id }, CancellationToken.None).ConfigureAwait(true);

            await ReloadPlaylistsAsync(playlist.Id).ConfigureAwait(true);
            StatusText = removed == 0
                ? $"Nothing to remove from {playlist.Name}."
                : $"Removed {track.DisplayName} from {playlist.Name}.";
        }
        catch (SpotifyApiException ex) when (ex.NeedsReauthorization)
        {
            ReportWriteAuthProblem(ex);
        }
        catch (Exception ex)
        {
            Log.Error($"Removing a track from Spotify playlist {playlist.Name} failed", ex);
            StatusText = $"Could not remove the track: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// Re-run the consent screen with show_dialog=true so Spotify re-asks for the
    /// permissions - including playlist editing - even for an already-approved app.
    /// </summary>
    [RelayCommand]
    private async Task ReauthorizeSpotifyAsync()
    {
        if (NeedsClientId)
        {
            ShowSetupDialog();
            return;
        }

        IsBusy = true;
        try
        {
            StatusText = "Opening Spotify to grant playlist editing\u2026";
            await _oauth.LoginAsync(includePlaylists: true, CancellationToken.None, forceConsent: true)
                .ConfigureAwait(true);

            RefreshConnectionState();
            await InitializeAsync(forceReload: true).ConfigureAwait(true);

            StatusText = HasPlaylistWriteScopes
                ? "Connected - playlist editing granted."
                : "Spotify did not grant playlist editing. Press Re-authorize and allow the playlist modify permissions.";
        }
        catch (Exception ex)
        {
            Log.Error("Spotify re-authorization failed", ex);
            StatusText = $"Spotify re-authorization failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// After a write: drop that playlist's cached tracks, reload the rail (the new
    /// playlist, or the changed track count), re-select <paramref name="selectId"/>
    /// and re-fetch its rows so the table matches Spotify.
    /// </summary>
    private async Task ReloadPlaylistsAsync(string? selectId = null)
    {
        var targetId = selectId ?? SelectedPlaylist?.Id;
        if (targetId != null) _trackCache.Remove(targetId);

        await InitializeAsync(forceReload: true).ConfigureAwait(true);

        if (selectId != null && Playlists.FirstOrDefault(p => p.Id == selectId) is { } match)
            SelectedPlaylist = match;

        // InitializeAsync re-selects the previous playlist and fires an async load;
        // awaiting one here supersedes it (LoadTracksAsync cancels the older fetch)
        // so the caller's status line is set after the rows are fresh.
        if (SelectedPlaylist is { } current && current.Id == targetId)
            await LoadTracksAsync(current).ConfigureAwait(true);
    }

    /// <summary>
    /// A write was rejected for auth reasons (401/403): re-read the grant so the
    /// Re-authorize button shows, and say what to press rather than echo Spotify.
    /// </summary>
    private void ReportWriteAuthProblem(SpotifyApiException ex)
    {
        RefreshConnectionState();
        WriteScopeRejected = true;
        StatusText = ex.StatusCode == 403
            ? "Spotify refused the edit - press Re-authorize to grant playlist editing (and check that the playlist is yours)."
            : "Spotify rejected the sign-in - press Re-authorize to grant playlist editing.";
        Log.Warn($"Spotify write rejected ({ex.StatusCode}): {ex.Message}");
    }

    // ---- loading ----------------------------------------------------------

    private const string LikedSongsId = "liked";

    private async Task InitializeAsync(bool forceReload = false)
    {
        if (!IsLoggedIn) return;

        // While a long quota block is active, opening the tab must not probe
        // Spotify again: no account call, no playlist walk, just the reason.
        if (SpotifyQuota.TryGetBlocked(SpotifyQuota.WebApi, out var blockedUntil))
        {
            StatusText = SpotifyQuota.ResetText(blockedUntil);
            return;
        }

        IsBusy = true;
        try
        {
            if (!HasPlaylistScopes)
            {
                RefreshConnectionState();
                StatusText = ConnectionStateText;
                return;
            }

            CancelTrackLoad();
            _tracksOwnerId = null;
            StatusText = "Loading account\u2026";

            // Breadcrumb: opening the Spotify tab runs this. If the fetch itself
            // wedges, the watchdog names it.
            using var crumb = UiBreadcrumb.Enter("spotify tab: load account and playlists");

            // The account and playlist fetch is a network round-trip, and Spotify
            // answers 429 with up to 20 s of Retry-After. It runs on the thread
            // pool, never on the UI thread: the UI watchdog kills a process whose
            // dispatcher stalls, and a rate-limited wait is not a hang. Only the
            // bindings below touch the UI thread, after the load lands.
            var (user, infos, liked) = await OffUiThreadAsync(async () =>
            {
                var account = await _api.GetCurrentUserAsync(CancellationToken.None).ConfigureAwait(false);
                var lists = await _api.GetPlaylistsAsync(CancellationToken.None).ConfigureAwait(false);
                var likedSongs = await _api.GetLikedSongsInfoAsync(CancellationToken.None).ConfigureAwait(false);
                return (account, lists, likedSongs);
            }).ConfigureAwait(true);

            if (user != null)
                AccountName = string.IsNullOrWhiteSpace(user.DisplayName) ? user.Id : user.DisplayName;

            StatusText = "Loading playlists\u2026";
            if (liked.Count > 0 && liked[0].TrackCount > 0) infos.InsertRange(0, liked);

            var previousId = SelectedPlaylist?.Id;
            _suppressSelection = true;
            Playlists.Clear();
            foreach (var info in infos) Playlists.Add(info);
            _suppressSelection = false;

            SelectedPlaylist = Playlists.FirstOrDefault(p => p.Id == previousId) ?? Playlists.FirstOrDefault();
            StatusText = Playlists.Count == 0
                ? "No playlists on this account."
                : $"{Playlists.Count} playlist(s).";
        }
        catch (SpotifyApiException ex) when (ex.StatusCode is 401 or 403)
        {
            RefreshConnectionState();
            StatusText = "Spotify rejected the token - press Connect to log in again.";
            Log.Warn($"Spotify auth problem: {ex.Message}");
        }
        catch (Exception ex)
        {
            Log.Error("Loading Spotify playlists failed", ex);
            StatusText = $"Could not load playlists: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    partial void OnSelectedPlaylistChanged(SpotifyPlaylistInfo? value)
    {
        if (_suppressSelection) return;

        // A new selection invalidates the in-flight fetch: without this the slow
        // previous playlist (Liked Songs can be thousands of tracks) lands later
        // and silently replaces the table - and "Download all" then queues it.
        CancelTrackLoad();
        if (value == null) return;
        _switchWatch = System.Diagnostics.Stopwatch.StartNew();
        _ = LoadTracksAsync(value);
    }

    private void CancelTrackLoad()
    {
        try { _loadCts?.Cancel(); } catch { }
        _loadCts?.Dispose();
        _loadCts = null;
    }

    private async Task LoadTracksAsync(SpotifyPlaylistInfo info)
    {
        CancelTrackLoad();
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        _tracksOwnerId = null;
        IsBusy = true;
        try
        {
            StatusText = $"Loading {info.Name}\u2026";
            var fromCache = _trackCache.ContainsKey(info.Id);
            var list = await FetchTracksAsync(info.Id, info.Name, info.IsLikedSongs, cts.Token).ConfigureAwait(true);
            if (cts.IsCancellationRequested || !ReferenceEquals(SelectedPlaylist, info)) return;

            // One Reset instead of n Adds: a several-thousand-track list costs one
            // layout pass in the grid.
            Tracks.ReplaceAll(list);
            _tracksOwnerId = info.Id;
            // The view survives the swap; re-apply the strip's order so a reload
            // (playlist switch or sync) lands sorted instead of in API order.
            ApplySortOrder();
            UpdateCounts();
            StatusText = $"{info.Name} \u00b7 {list.Count} track(s).";

            var watch = _switchWatch;
            _switchWatch = null;
            if (watch is not null)
            {
                Log.Info(
                    $"playlist switch '{info.Name}': {list.Count} rows in " +
                    $"{watch.Elapsed.TotalMilliseconds:F0} ms (source={(fromCache ? "cache" : "api")})");
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer selection - the newer load owns the status text.
        }
        catch (SpotifyApiException ex) when (ex.StatusCode == 429)
        {
            // A quota wall is not retried on tab open; say when it clears instead.
            StatusText = SpotifyQuota.TryGetBlocked(SpotifyQuota.WebApi, out var until)
                ? SpotifyQuota.ResetText(until)
                : $"Could not load {info.Name}: {ex.Message}";
            Log.Debug($"Spotify library load skipped for {info.Name}: {ex.Message}");
        }
        catch (Exception ex)
        {
            Log.Error($"Loading Spotify playlist {info.Name} failed", ex);
            StatusText = $"Could not load {info.Name}: {ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(_loadCts, cts))
            {
                IsBusy = false;
                _loadCts = null;
            }
            cts.Dispose();
        }
    }

    private async Task<List<SourceTrack>> FetchTracksAsync(string playlistId, string playlistName,
                                                           bool isLiked, CancellationToken ct)
    {
        var force = _forceLibraryRefresh;
        _forceLibraryRefresh = false;

        if (!force && _trackCache.TryGetValue(playlistId, out var cached)
            && DateTimeOffset.UtcNow - cached.FetchedUtc < TrackCacheTtl)
            return Reconcile(cached.Tracks);

        var list = isLiked
            ? force
                ? await _api.RefreshLikedSongsAsync(ct).ConfigureAwait(true)
                : await _api.GetLikedSongsAsync(ct).ConfigureAwait(true)
            : force
                ? await _api.RefreshPlaylistTracksAsync(playlistId, ct).ConfigureAwait(true)
                : await _api.GetPlaylistTracksAsync(playlistId, ct).ConfigureAwait(true);

        foreach (var track in list) track.PlaylistName = playlistName;
        _trackCache[playlistId] = (list, DateTimeOffset.UtcNow);
        return Reconcile(list);
    }

    /// <summary>Mark tracks the library already holds so the grid shows ticks immediately.</summary>
    private List<SourceTrack> Reconcile(IEnumerable<SourceTrack> tracks)
    {
        // Disk first: ReconcileTrack may adopt the ledger's path for a row that
        // never stored one, and the karaoke pass then matches on that path.
        foreach (var track in tracks) ReconcileTrack(track);

        // Karaoke availability comes from the scan index, not from the disk: one
        // dictionary hit per row, once per fetched playlist, never per repaint.
        _remote?.Karaoke.Apply(tracks);
        return tracks.ToList();
    }

    // ---- library verbs on a remote row -------------------------------------

    /// <summary>
    /// "Add to playlist ▸" data: the user's own playlists plus create-and-add.
    /// Null only when the host was not supplied (design-time, unit tests).
    /// </summary>
    public RemotePlaylistTargets? LibraryPlaylists { get; }

    /// <summary>True when the selected row's file is on disk, so reveal/separate work.</summary>
    public bool HasLocalFileForSelected => SelectedTrack?.LocalEntry is not null;

    /// <summary>Re-read the internal playlists (another window/tab wrote one).</summary>
    public void RefreshLibraryPlaylists() => LibraryPlaylists?.Refresh();

    /// <summary>Repaint karaoke availability on every row after a library scan.</summary>
    public void ApplyLibraryFacts()
    {
        _remote?.Karaoke.Apply(Tracks);
        OnPropertyChanged(nameof(HasLocalFileForSelected));
    }

    /// <summary>
    /// Add the selected Spotify row to one of the user's own playlists. The row
    /// need not be downloaded: the playlist keeps its Spotify/YouTube identity
    /// and picks up the library file once one exists.
    /// </summary>
    [RelayCommand]
    private void AddToInternalPlaylist(RemotePlaylistChoice? choice)
    {
        if (SelectedTrack is not { } track || LibraryPlaylists is null || choice is null) return;

        LibraryPlaylists.Choose(choice, track);
        if (choice.Playlist is { } playlist)
            StatusText = $"Added \u201c{track.DisplayName}\u201d to {playlist.Name}.";
        else
            StatusText = $"Created a playlist with \u201c{track.DisplayName}\u201d.";
    }

    /// <summary>Separate karaoke for the selected row's local file (disabled until it exists).</summary>
    [RelayCommand(CanExecute = nameof(HasLocalFileForSelected))]
    private void SeparateSelectedKaraoke()
    {
        if (SelectedTrack is not { } track) return;
        _remote?.MakeKaraoke(track);
    }

    /// <summary>
    /// The other two stem modes, mirroring the library's three menu rows. The
    /// remote tabs used to offer the plain instrumental only, because this host
    /// carried one mode-less action.
    /// </summary>
    [RelayCommand(CanExecute = nameof(HasLocalFileForSelected))]
    private void SeparateSelectedKaraokeKeepBacking()
    {
        if (SelectedTrack is not { } track) return;
        _remote?.MakeKaraokeKeepBacking(track);
    }

    [RelayCommand(CanExecute = nameof(HasLocalFileForSelected))]
    private void SeparateSelectedKaraokeVocalsOnly()
    {
        if (SelectedTrack is not { } track) return;
        _remote?.MakeKaraokeVocalsOnly(track);
    }

    /// <summary>Show the selected row's local file in Explorer (disabled until it exists).</summary>
    [RelayCommand(CanExecute = nameof(HasLocalFileForSelected))]
    private void RevealSelectedFile()
    {
        if (SelectedTrack is not { } track) return;
        _remote?.RevealLocalFile(track);
    }

    /// <summary>Copy the selected row's link (its resolved YouTube upload).</summary>
    [RelayCommand]
    private void CopySelectedLink()
    {
        var url = string.IsNullOrWhiteSpace(SelectedTrack?.VideoId)
            ? null
            : $"https://www.youtube.com/watch?v={SelectedTrack!.VideoId}";
        if (url is null)
        {
            StatusText = "No link for that row yet \u2014 find versions first.";
            return;
        }

        try
        {
            Clipboard.SetText(url);
            StatusText = "Link copied.";
        }
        catch (Exception ex)
        {
            StatusText = $"Could not copy the link: {ex.Message}";
        }
    }

    /// <summary>Open the selected row on Spotify's web player (no API call, just the id).</summary>
    [RelayCommand]
    private void OpenSelectedInSpotify()
    {
        var id = SelectedTrack?.Id;
        if (string.IsNullOrWhiteSpace(id))
        {
            StatusText = "That row has no Spotify id.";
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo($"https://open.spotify.com/track/{id}")
            {
                UseShellExecute = true,
            });
            StatusText = "Opened in the browser.";
        }
        catch (Exception ex)
        {
            StatusText = $"Could not open the browser: {ex.Message}";
        }
    }

    /// <summary>
    /// Re-derive every visible row after the library changed underneath it (a
    /// download deleted from the status console's Downloads tab). These are this
    /// tab's own track objects - the playlist store's sanitize pass cannot
    /// reach them - and the delete arrives on a worker thread, hence the
    /// dispatcher hop.
    /// </summary>
    public void ReconcileFromLibrary()
    {
        Dispatcher(() =>
        {
            foreach (var track in Tracks) ReconcileTrack(track);
            UpdateCounts();
        });
    }

    /// <summary>
    /// Self-heal one row against the disk. Only a row the download queue is
    /// genuinely transferring (progress flowing) is left alone; a Queued /
    /// Downloading row that no worker owns is stale and gets re-derived here, so
    /// a cancelled or failed download cannot wedge the row forever.
    /// </summary>
    /// <summary>
    /// artist+title view of the download ledger, rebuilt only when the ledger's
    /// entry count changes. A per-row <c>FindPathByLibraryKey</c> is a full walk of
    /// the ledger (the ledger is keyed by remote id), so re-deriving 5 000 rows
    /// used to cost 5 000 walks; this makes each row one dictionary hit.
    /// </summary>
    private LibraryLedgerIndex LedgerIndex
    {
        get
        {
            var count = _ledger.Entries.Count;
            if (_ledgerIndex is null || _ledgerIndexCount != count)
            {
                _ledgerIndex = LibraryLedgerIndex.Build(_ledger);
                _ledgerIndexCount = count;
            }
            return _ledgerIndex;
        }
    }

    /// <summary>Index over <see cref="LedgerIndex"/>; invalidated by the entry count.</summary>
    private LibraryLedgerIndex? _ledgerIndex;

    /// <summary>Ledger entry count the cached index was built from.</summary>
    private int _ledgerIndexCount = -1;

    private void ReconcileTrack(SourceTrack track)
    {
        if (track.IsTransferring) return;

        // Queued but not started: let the queue pick it up instead of flickering.
        // QueueOwns counts a waiting item, so only a row the queue really lost
        // falls through to the disk re-derivation below.
        if (track.IsBusy && QueueOwns(track)) return;

        var existing = LedgerIndex.FindPath(track.Artist, track.Title);
        if (!string.IsNullOrWhiteSpace(existing) && File.Exists(existing))
        {
            track.State = SourceTrackState.InLibrary;
            track.LibraryPath = existing;
        }
        else if (!string.IsNullOrWhiteSpace(track.LibraryPath) && File.Exists(track.LibraryPath))
        {
            track.State = SourceTrackState.InLibrary;
        }
        else
        {
            track.LibraryPath = null;
            if (track.State is SourceTrackState.Downloading or SourceTrackState.Queued)
                track.State = string.IsNullOrWhiteSpace(track.Error)
                    ? SourceTrackState.New
                    : SourceTrackState.Failed;
            else if (track.State == SourceTrackState.InLibrary)
                track.State = SourceTrackState.New;
        }

        if (!string.IsNullOrWhiteSpace(track.PreviewPath) && !File.Exists(track.PreviewPath))
            track.PreviewPath = null;
    }

    /// <summary>
    /// True when the download queue still holds this row: either a worker is on
    /// it, or the item is waiting its turn. A row the queue no longer has is
    /// stale and must be re-derived from disk.
    /// </summary>
    private bool QueueOwns(SourceTrack track) =>
        _queue.Items.Any(item => item.Kind == DownloadKind.Library
                                 && (item.IsActive || item.State == DownloadState.Queued)
                                 && string.Equals(item.Track.Id, track.Id, StringComparison.Ordinal));

    /// <summary>Create the persistent playlist record the first time it is downloaded.</summary>
    private void RememberPlaylist(SpotifyPlaylistInfo info, IEnumerable<SourceTrack> tracks)
    {
        var existing = _store.FindBySourceId(MediaSource.Spotify, info.Id);
        if (existing != null)
        {
            _store.AddTracks(existing, tracks.Where(t => t.State != SourceTrackState.InLibrary));
            return;
        }

        var playlist = _store.Create(info.Name, MediaSource.Spotify, info.Id);
        playlist.SyncEnabled = true;
        _store.AddTracks(playlist, tracks);
    }

    // ---- helpers ----------------------------------------------------------

    partial void OnFilterTextChanged(string value) => TracksView.Refresh();

    /// <summary>
    /// The shared strip's sort callback. Ordering is a comparer on the view rather
    /// than SortDescriptions because the sort keys a Spotify row reaches are not
    /// all properties of the row: BPM and key live on its library entry
    /// (<see cref="SourceTrack.LocalEntry"/>), and the comparer is what keeps rows
    /// with no value grouped instead of scattered by the view's null handling.
    /// </summary>
    public void ApplySort(TrackSortField field, bool descending)
    {
        _sortField = field;
        _sortDescending = descending;
        ApplySortOrder();
    }

    private void ApplySortOrder()
    {
        // GetDefaultView over an ObservableCollection is a ListCollectionView, and
        // CustomSort is re-set after every reload so new rows are never left in
        // API order. Filtering still runs through FilterTrack, so the survivors of
        // a filter are the only rows this order applies to.
        //
        // WPF sorts CustomSort with ArrayList.Sort (introsort, unstable), so tied
        // rows need the arrival rank to keep playlist order here and match the
        // library tree. The map is rebuilt from the current list every time the
        // sort is applied; the list itself is never reordered by the view, so its
        // index is the arrival order.
        if (TracksView is ListCollectionView view)
        {
            var rank = new Dictionary<object, int>(
                Tracks.Count, ReferenceEqualityComparer.Instance);
            for (var i = 0; i < Tracks.Count; i++) rank[Tracks[i]] = i;
            view.CustomSort = new TrackSortComparer(_sortField, _sortDescending, rank);
        }
    }

    private bool FilterTrack(object obj)
    {
        if (obj is not SourceTrack track) return false;
        if (string.IsNullOrWhiteSpace(FilterText)) return true;
        return track.Title.Contains(FilterText, StringComparison.OrdinalIgnoreCase)
            || track.Artist.Contains(FilterText, StringComparison.OrdinalIgnoreCase)
            || track.Album.Contains(FilterText, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Re-read the OAuth state into the bindable flags and the one-line state
    /// text. Called at construction and after every login, logout and dialog.
    /// </summary>
    private void RefreshConnectionState()
    {
        WriteScopeRejected = false;
        NeedsClientId = string.IsNullOrWhiteSpace(_settings.SpotifyClientIdOverride);
        IsLoggedIn = _oauth.IsLoggedIn;
        HasPlaylistScopes = _oauth.HasPlaylistScopes;
        HasPlaylistWriteScopes = _oauth.HasPlaylistWriteScopes;
        OnPropertyChanged(nameof(HasPlaylistAccess));
        OnPropertyChanged(nameof(ConnectLabel));
        OnPropertyChanged(nameof(ShowReauthorize));
        OnPropertyChanged(nameof(WriteTooltip));

        ConnectionStateText = !IsLoggedIn
            ? "Not connected. Press Connect Spotify."
            : NeedsClientId
                ? "Connected - playlist import needs your own Spotify app."
                : HasPlaylistAccess
                    ? HasPlaylistWriteScopes
                        ? "Connected - playlist access and editing granted."
                        : "Connected - playlist access granted. Press Re-authorize to allow playlist editing."
                    : "Connected - playlist access not granted. Press Grant playlist access and allow the playlist permissions.";
    }

    partial void OnHasPlaylistScopesChanged(bool value) => OnPropertyChanged(nameof(HasPlaylistAccess));

    partial void OnHasPlaylistWriteScopesChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowReauthorize));
        OnPropertyChanged(nameof(WriteTooltip));
    }

    partial void OnIsLoggedInChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowReauthorize));
        OnPropertyChanged(nameof(WriteTooltip));
        OnPropertyChanged(nameof(ConnectLabel));
    }

    partial void OnNeedsClientIdChanged(bool value) => OnPropertyChanged(nameof(ShowReauthorize));

    partial void OnWriteScopeRejectedChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowReauthorize));
        OnPropertyChanged(nameof(WriteTooltip));
    }

    /// <summary>
    /// Carry the per-batch karaoke choice into the one flag MainViewModel reads
    /// for each finished download, without adding a new event. The value that
    /// was in place before the batch is remembered and restored on drain, so a
    /// Spotify batch does not change the global Downloads setting for good.
    /// </summary>
    private void ApplyKaraokeChoiceToBatch()
    {
        if (!_karaokeRestorePending)
        {
            _karaokeValueBeforeBatch = _settings.DownloadAutoKaraoke;
            _karaokeRestorePending = true;
        }
        _settings.DownloadAutoKaraoke = GenerateKaraokeAfterBatch;
    }

    /// <summary>
    /// Put the global karaoke setting back once the queue is idle. MainViewModel's
    /// ItemFinished handler posts to the dispatcher and reads the setting there;
    /// it subscribed first, so its callback runs before this one and the last
    /// item is still decided with the batch value.
    /// </summary>
    private void RestoreKaraokeChoiceWhenIdle()
    {
        if (!_karaokeRestorePending || _queue.IsRunning) return;
        _karaokeRestorePending = false;
        _settings.DownloadAutoKaraoke = _karaokeValueBeforeBatch;
    }

    private void UpdateCounts()
    {
        TotalCount = Tracks.Count;
        InLibraryCount = Tracks.Count(t => t.State == SourceTrackState.InLibrary);
        QueuedCount = Tracks.Count(t => t.State is SourceTrackState.Queued or SourceTrackState.Downloading);
        FailedCount = Tracks.Count(t => t.State == SourceTrackState.Failed);
        PlaylistProgress = TotalCount == 0 ? 0 : InLibraryCount * 100.0 / TotalCount;
        OnPropertyChanged(nameof(CountsText));
    }

    /// <summary>
    /// Run a network load on the thread pool and await it from the caller's
    /// context. Used for the Spotify account/playlist fetch: a slow or
    /// rate-limited response must never hold the dispatcher, or the UI watchdog
    /// takes the process down for what is only a network delay.
    /// </summary>
    internal static Task<T> OffUiThreadAsync<T>(Func<Task<T>> load) => Task.Run(load);

    private static void Dispatcher(Action action)
    {
        var app = Application.Current;
        if (app?.Dispatcher is { } d && !d.CheckAccess()) d.BeginInvoke(action);
        else action();
    }
}

/// <summary>
/// One YouTube upload offered as a stand-in for a Spotify track, with the bits
/// the picker shows (title, channel, length, views) pre-formatted for XAML.
/// </summary>
public sealed class VersionCandidate
{
    public VersionCandidate(YtEntry entry)
    {
        Entry = entry;
        Title = entry.Title;
    }

    /// <summary>
    /// A take the row already owns: the picker lists it above the uploads so the
    /// operator can play what is on disk instead of downloading a second copy.
    /// </summary>
    public VersionCandidate(AudioVariant variant)
    {
        LocalVariant = variant;
        Title = KaraokeNaming.DisplayName(variant);
    }

    public YtEntry? Entry { get; }

    /// <summary>Set for a local file; null for a YouTube upload.</summary>
    public AudioVariant? LocalVariant { get; }

    public bool IsLocal => LocalVariant is not null;

    public string Title { get; }
    public string Uploader => Entry?.Uploader ?? "";
    public string DurationText => Entry is null ? "" : Format(Entry.DurationSeconds);
    public string ViewsText => Entry is null ? "" : FormatViews(Entry.ViewCount);

    /// <summary>"Channel · 3:42 · 1.2M views", or "On disk" for a take the row owns.</summary>
    public string DetailText => IsLocal
        ? "On disk"
        : $"{Uploader} \u00b7 {DurationText} \u00b7 {ViewsText}";

    private static string Format(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0) seconds = 0;
        var span = TimeSpan.FromSeconds(seconds);
        return span.TotalHours >= 1 ? span.ToString(@"h\:mm\:ss") : span.ToString(@"m\:ss");
    }

    private static string FormatViews(long views) => views switch
    {
        >= 1_000_000_000 => (views / 1_000_000_000.0).ToString("0.0", CultureInfo.InvariantCulture) + "B",
        >= 1_000_000 => (views / 1_000_000.0).ToString("0.0", CultureInfo.InvariantCulture) + "M",
        >= 1_000 => (views / 1_000.0).ToString("0.0", CultureInfo.InvariantCulture) + "K",
        _ => views.ToString(CultureInfo.InvariantCulture),
    };
}
