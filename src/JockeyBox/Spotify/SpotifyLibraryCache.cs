using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using JockeyBox.Sources;
using JockeyBox.Tools;

namespace JockeyBox.Spotify;

/// <summary>
/// On-disk snapshot of one Spotify library listing (Liked Songs or one
/// playlist), so a tab open reads the last known rows instead of walking 105
/// pages of the Web API.
///
/// <para><b>What it stores.</b> The track rows as they are shown, plus the page
/// offset reached and the next page URL. The offset is what makes an
/// interrupted refresh resumable: the next run continues at that URL instead of
/// starting at page 1. One file, <c>%APPDATA%\JockeyBox\spotify-cache.json</c>,
/// keyed by listing ("liked" or the playlist id).</para>
/// </summary>
internal static class SpotifyLibraryCache
{
    private const int SchemaVersion = 1;

    private static readonly object Gate = new();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>
    /// The path a production process owns: <c>%APPDATA%\JockeyBox\spotify-cache.json</c>,
    /// or <c>$JOCKEYBOX_HOME/spotify-cache.json</c> when that override is set.
    /// </summary>
    public static string DefaultFilePath => Path.Combine(AppPaths.Home, "spotify-cache.json");

    /// <summary>
    /// Test seam: when null (the default) the cache uses <see cref="DefaultFilePath"/>.
    /// A test points this at a temp file so a run never reads or writes the operator's
    /// live cache, and so the path cannot change when another test flips
    /// <c>JOCKEYBOX_HOME</c> mid-test.
    /// </summary>
    public static string? FilePathOverride { get; set; }

    /// <summary>The file this process actually reads and writes.</summary>
    public static string FilePath => FilePathOverride ?? DefaultFilePath;

    /// <summary>The snapshot for one listing, or null when there is none or it is unreadable.</summary>
    public static SpotifyLibrarySnapshot? TryLoad(string key)
    {
        lock (Gate)
        {
            var file = ReadFile();
            return file.Libraries.TryGetValue(key, out var snapshot) ? snapshot : null;
        }
    }

    /// <summary>Persist one listing's snapshot, keeping the others in the file.</summary>
    public static void Save(SpotifyLibrarySnapshot snapshot)
    {
        lock (Gate)
        {
            var file = ReadFile();
            file.Libraries[snapshot.Key] = snapshot;
            WriteFile(file);
        }
    }

    /// <summary>
    /// Mark every listing stale without deleting the rows, so an explicit refresh
    /// re-walks from page 1 while the old rows stay readable until it lands.
    /// </summary>
    public static void Invalidate()
    {
        lock (Gate)
        {
            var file = ReadFile();
            if (file.Libraries.Count == 0) return;

            foreach (var snapshot in file.Libraries.Values)
            {
                snapshot.Complete = false;
                snapshot.PagesCompleted = 0;
                snapshot.NextUrl = null;
                snapshot.UpdatedUtc = DateTimeOffset.MinValue;
            }

            WriteFile(file);
        }
    }

    /// <summary>
    /// Mark one listing stale (keep its rows). Used by "refresh this playlist": the
    /// next read walks that playlist only, never every cached listing.
    /// </summary>
    public static void Invalidate(string key)
    {
        lock (Gate)
        {
            var file = ReadFile();
            if (!file.Libraries.TryGetValue(key, out var snapshot)) return;

            snapshot.Complete = false;
            snapshot.PagesCompleted = 0;
            snapshot.NextUrl = null;
            snapshot.UpdatedUtc = DateTimeOffset.MinValue;
            snapshot.SnapshotCheckedUtc = null;
            WriteFile(file);
        }
    }

    /// <summary>Delete the cache file. Tests only.</summary>
    public static void Reset()
    {
        lock (Gate)
        {
            try { File.Delete(FilePath); } catch { /* best effort */ }
        }
    }

    private static SpotifyCacheFile ReadFile()
    {
        try
        {
            if (!File.Exists(FilePath)) return new SpotifyCacheFile();
            var json = File.ReadAllText(FilePath);
            var file = JsonSerializer.Deserialize<SpotifyCacheFile>(json, JsonOptions);
            if (file is not { SchemaVersion: SchemaVersion } || file.Libraries == null)
                return new SpotifyCacheFile();
            return file;
        }
        catch
        {
            // A half-written or hand-edited cache is not worth failing a load over.
            return new SpotifyCacheFile();
        }
    }

    private static void WriteFile(SpotifyCacheFile file)
    {
        try
        {
            var directory = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            var temp = FilePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(file, JsonOptions));
            File.Move(temp, FilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            // The cache is an optimisation; a failed write must not fail the fetch.
            Log.Warn($"Could not write Spotify library cache: {ex.Message}");
        }
    }

    private sealed class SpotifyCacheFile
    {
        public int SchemaVersion { get; set; } = SpotifyLibraryCache.SchemaVersion;

        public Dictionary<string, SpotifyLibrarySnapshot> Libraries { get; set; } = new(StringComparer.Ordinal);
    }
}

/// <summary>One listing snapshot: rows, pages completed and where to resume.</summary>
internal sealed class SpotifyLibrarySnapshot
{
    public string Key { get; set; } = "";

    /// <summary>Last time a page (or the whole listing) landed; drives the freshness TTL.</summary>
    public DateTimeOffset UpdatedUtc { get; set; }

    /// <summary>Pages completed so far - the resume offset when <see cref="Complete"/> is false.</summary>
    public int PagesCompleted { get; set; }

    /// <summary>Next page to request, or null when the walk finished.</summary>
    public string? NextUrl { get; set; }

    /// <summary>True once the listing was walked to its last page.</summary>
    public bool Complete { get; set; }

    /// <summary>
    /// Spotify's <c>snapshot_id</c> for this playlist as of the last walk. It changes
    /// on every add/remove/reorder, so one metadata read answers "are these rows still
    /// the playlist?" without walking a single page. Empty for Liked Songs (no
    /// snapshot id exists) and for snapshots written before the field existed, which
    /// makes the first read after an upgrade refetch once and then stamp it.
    /// </summary>
    public string SnapshotId { get; set; } = "";

    /// <summary>
    /// When <see cref="SnapshotId"/> was last compared with Spotify. Bounds the
    /// metadata probe to one request per playlist per TTL, so switching tabs does
    /// not spend a request each time.
    /// </summary>
    public DateTimeOffset? SnapshotCheckedUtc { get; set; }

    public List<SpotifyCachedTrack> Tracks { get; set; } = new();

    public List<SourceTrack> ToTracks(string? playlistName)
    {
        var tracks = new List<SourceTrack>(Tracks.Count);
        foreach (var cached in Tracks)
            tracks.Add(cached.ToSourceTrack(playlistName));
        return tracks;
    }
}

/// <summary>The SourceTrack fields the grid and the download ledger actually need.</summary>
internal sealed class SpotifyCachedTrack
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Artist { get; set; } = "";
    public string Album { get; set; } = "";
    public string Isrc { get; set; } = "";
    public string CoverUrl { get; set; } = "";
    public double DurationMs { get; set; }
    public DateTimeOffset? AddedAt { get; set; }
    public string PlaylistName { get; set; } = "";

    public static SpotifyCachedTrack From(SourceTrack track) => new()
    {
        Id = track.Id,
        Title = track.Title,
        Artist = track.Artist,
        Album = track.Album,
        Isrc = track.Isrc,
        CoverUrl = track.CoverUrl,
        DurationMs = track.DurationMs,
        AddedAt = track.AddedAt,
        PlaylistName = track.PlaylistName ?? "",
    };

    public SourceTrack ToSourceTrack(string? playlistName) => new()
    {
        Id = Id,
        Source = MediaSource.Spotify,
        Title = Title,
        Artist = Artist,
        Album = Album,
        Isrc = Isrc,
        CoverUrl = CoverUrl,
        DurationMs = DurationMs,
        AddedAt = AddedAt,
        PlaylistName = string.IsNullOrWhiteSpace(playlistName) ? PlaylistName : playlistName,
    };
}
