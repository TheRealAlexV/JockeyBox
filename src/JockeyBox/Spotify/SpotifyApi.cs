using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using JockeyBox.Lyrics;
using JockeyBox.Settings;
using JockeyBox.Sources;
using JockeyBox.Tools;

namespace JockeyBox.Spotify;

/// <summary>
/// A Spotify Web API call failed. <see cref="StatusCode"/> is the HTTP status
/// (401 = not signed in / token rejected, 403 = missing scope, 429 = rate limit,
/// 502 = unreadable body).
/// </summary>
public sealed class SpotifyApiException : Exception
{
    public int StatusCode { get; }

    /// <summary>Raw response body, when there was one - the only place Spotify explains itself.</summary>
    public string? Body { get; }

    public SpotifyApiException(string message, int statusCode, string? body) : base(message)
    {
        StatusCode = statusCode;
        Body = body;
    }

    /// <summary>
    /// True when the failure means the grant is no longer good enough - a rejected
    /// token (401) or a missing scope (403). The view model catches this to offer
    /// re-authorisation rather than a generic "try again".
    /// </summary>
    public bool NeedsReauthorization => StatusCode is 401 or 403;
}

/// <summary>
/// Thin Spotify Web API client for the import screens: who am I, which
/// playlists do I have, and what is in them.
///
/// Tokens come from <see cref="SpotifyOAuthService"/>; this class never runs the
/// OAuth flow itself. It handles the three failure modes that matter in
/// practice - a rejected token (refresh once and retry), rate limiting (429 with
/// Retry-After) and a missing scope (403, needs a re-authorisation).
/// </summary>
public sealed class SpotifyApi
{
    private const string BaseUrl = "https://api.spotify.com/v1";

    /// <summary>Hard ceiling on a single listing so a runaway `next` chain cannot spin forever.</summary>
    private const int MaxItems = 10_000;

    /// <summary>Belt-and-braces page cap (100 items/page → well under <see cref="MaxItems"/>).</summary>
    private const int MaxPages = 500;

    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long a playlist's <c>snapshot_id</c> comparison is trusted. Inside it an
    /// open costs zero requests; after it, one metadata read per playlist decides
    /// whether a walk is needed. This is what makes an edit made on the Spotify side
    /// visible without waiting out the hours-long content TTL.
    /// </summary>
    private static readonly TimeSpan PlaylistSnapshotTtl = TimeSpan.FromMinutes(2);

    /// <summary>Cache key for the synthetic Liked Songs listing.</summary>
    private const string LikedKey = "liked";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly AppSettings _settings;
    private readonly SpotifyOAuthService _oauth;
    private readonly HttpClient _http;

    /// <summary>Listings whose background refresh is already running, one task per key.</summary>
    private readonly ConcurrentDictionary<string, byte> _refreshing = new(StringComparer.Ordinal);

    public SpotifyApi(AppSettings settings, SpotifyOAuthService oauth, HttpClient? http = null)
    {
        _settings = settings;
        _oauth = oauth;
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
    }

    // ---- account --------------------------------------------------------------

    /// <summary>The signed-in account, or null when Spotify returns a payload without an id.</summary>
    public async Task<SpotifyUser?> GetCurrentUserAsync(CancellationToken ct)
    {
        using var doc = await GetJsonAsync($"{BaseUrl}/me", ct);
        var root = doc.RootElement;

        var id = GetString(root, "id");
        if (string.IsNullOrWhiteSpace(id)) return null;

        var displayName = GetString(root, "display_name");
        return new SpotifyUser(
            id,
            string.IsNullOrWhiteSpace(displayName) ? id : displayName,
            FirstImageUrl(root));
    }

    /// <summary>
    /// Cheap probe for whether the current grant includes the playlist scopes.
    /// Reads a single playlist and treats a 403 as "no" (every other failure is
    /// a real error and is rethrown).
    /// </summary>
    public async Task<bool> HasPlaylistAccessAsync(CancellationToken ct)
    {
        var url = $"{BaseUrl}/me/playlists?limit=1";
        using var response = await SendAsync(url, ct);

        if (response.StatusCode == HttpStatusCode.Forbidden)
        {
            Log.Debug("Spotify playlist access probe: 403 (playlist scopes not granted).");
            return false;
        }

        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            throw CreateException(url, response.StatusCode, body);
        }

        return true;
    }

    // ---- playlists ------------------------------------------------------------

    /// <summary>All playlists of the signed-in user (paged at 50, hard cap 10k).</summary>
    public async Task<List<SpotifyPlaylistInfo>> GetPlaylistsAsync(CancellationToken ct)
    {
        var result = new List<SpotifyPlaylistInfo>();
        string? url = $"{BaseUrl}/me/playlists?limit=50";
        var pages = 0;

        while (!string.IsNullOrEmpty(url) && pages < MaxPages && result.Count < MaxItems)
        {
            using var doc = await GetJsonAsync(url, ct);
            pages++;

            var root = doc.RootElement;
            if (root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in items.EnumerateArray())
                {
                    if (result.Count >= MaxItems) break;
                    var playlist = ParsePlaylist(item);
                    if (playlist != null) result.Add(playlist);
                }
            }

            Log.Debug($"Spotify playlists: page {pages}, {result.Count} playlists so far.");
            url = GetNextUrl(root);
        }

        if (pages >= MaxPages) Log.Warn($"Spotify playlists: stopped at the {MaxPages}-page cap ({result.Count} playlists).");
        return result;
    }

    /// <summary>
    /// The synthetic "Liked Songs" entry. The count comes from `GET /me/tracks`
    /// with limit=1 (Spotify still returns the full total), so describing a
    /// 10k-track library costs one small request.
    /// </summary>
    public async Task<List<SpotifyPlaylistInfo>> GetLikedSongsInfoAsync(CancellationToken ct)
    {
        var total = 0;
        using (var doc = await GetJsonAsync($"{BaseUrl}/me/tracks?limit=1", ct))
        {
            total = GetInt(doc.RootElement, "total") ?? 0;
        }

        var user = await GetCurrentUserAsync(ct);

        return new List<SpotifyPlaylistInfo>
        {
            new(
                Id: "liked",
                Name: "Liked Songs",
                TrackCount: total,
                ImageUrl: "",
                OwnerName: user?.DisplayName ?? "",
                IsLikedSongs: true),
        };
    }

    // ---- tracks ---------------------------------------------------------------

    /// <summary>
    /// Every playable track in a playlist, from the on-disk snapshot when it is
    /// fresh. A stale snapshot is returned immediately and refreshed on a pool
    /// thread, so opening the tab never blocks on a full walk.
    /// </summary>
    public Task<List<SourceTrack>> GetPlaylistTracksAsync(string playlistId, CancellationToken ct) =>
        GetLibraryAsync(playlistId, playlistName: null, isLiked: false, forceRefresh: false, ct);

    /// <summary>
    /// The user's Liked Songs, from the on-disk snapshot when it is fresh. A
    /// fresh snapshot costs zero Spotify requests; a stale one is shown at once
    /// and refreshed in the background.
    /// </summary>
    public Task<List<SourceTrack>> GetLikedSongsAsync(CancellationToken ct) =>
        GetLibraryAsync(LikedKey, "Liked Songs", isLiked: true, forceRefresh: false, ct);

    /// <summary>
    /// Walk (or resume) the Liked Songs listing now, ignoring snapshot freshness.
    /// Used by the explicit refresh path and by tests.
    /// </summary>
    public Task<List<SourceTrack>> RefreshLikedSongsAsync(CancellationToken ct) =>
        GetLibraryAsync(LikedKey, "Liked Songs", isLiked: true, forceRefresh: true, ct);

    /// <summary>Walk (or resume) one playlist now, ignoring snapshot freshness.</summary>
    public Task<List<SourceTrack>> RefreshPlaylistTracksAsync(string playlistId, CancellationToken ct) =>
        GetLibraryAsync(playlistId, playlistName: null, isLiked: false, forceRefresh: true, ct);

    /// <summary>
    /// Mark every cached listing stale so the next read refreshes it. Called when
    /// the operator explicitly asks for a refresh; the walk still runs in the
    /// background, and a quota block still suppresses it.
    /// </summary>
    public void InvalidateLibraryCache() => SpotifyLibraryCache.Invalidate();

    /// <summary>
    /// Mark one playlist stale so its next read refetches its items (rows stay
    /// readable until then). The per-playlist half of a refresh: unlike
    /// <see cref="InvalidateLibraryCache"/> it never makes every other cached
    /// listing re-walk.
    /// </summary>
    public void InvalidatePlaylist(string playlistId) => SpotifyLibraryCache.Invalidate(playlistId);

    /// <summary>
    /// One cheap metadata read: the playlist's current <c>snapshot_id</c>, or null
    /// when the quota gate is closed or the read failed. Never throws for an API
    /// failure - the caller keeps serving the cached rows instead of spending a
    /// walk on a probe that already failed.
    /// </summary>
    public async Task<string?> TryGetPlaylistSnapshotIdAsync(string playlistId, CancellationToken ct)
    {
        // A blocked quota short-circuits the probe exactly like it short-circuits the
        // walk: no HTTP at all while the group is unavailable.
        if (SpotifyQuota.TryGetBlocked(SpotifyQuota.WebApi, out _)) return null;

        var url = $"{BaseUrl}/playlists/{Uri.EscapeDataString(playlistId)}?fields=snapshot_id";
        try
        {
            using var doc = await TryGetJsonAsync(url, ct).ConfigureAwait(false);
            return doc is not null
                && doc.RootElement.TryGetProperty("snapshot_id", out var id)
                && id.ValueKind == JsonValueKind.String
                    ? id.GetString()
                    : null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (SpotifyApiException ex)
        {
            Log.Debug($"Spotify playlist {playlistId}: snapshot probe failed ({ex.StatusCode}): {ex.Message}");
            return null;
        }
        catch (HttpRequestException ex)
        {
            Log.Debug($"Spotify playlist {playlistId}: snapshot probe failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Decide whether the cached rows for <paramref name="key"/> may be shown without
    /// a walk. At most one metadata request per <see cref="PlaylistSnapshotTtl"/>; an
    /// <em>unchanged</em> snapshot has its check stamped. A changed one is only
    /// reported - the remote id is returned for the walk to persist when (and only
    /// when) it completes, never written here.
    /// </summary>
    private async Task<(bool Unchanged, string? RemoteId)> PlaylistSnapshotStateAsync(
        string key, SpotifyLibrarySnapshot snapshot, CancellationToken ct)
    {
        if (snapshot.SnapshotCheckedUtc is { } checkedAt
            && DateTimeOffset.UtcNow - checkedAt < PlaylistSnapshotTtl)
        {
            // The comparison already ran inside the window: no request this open.
            return (true, snapshot.SnapshotId);
        }

        var remote = await TryGetPlaylistSnapshotIdAsync(key, ct).ConfigureAwait(false);
        if (remote is null)
        {
            // Probe unavailable (quota gate, 403, network). Show the cached rows and do
            // not start a walk: a failed probe must never cost a full item fetch.
            snapshot.SnapshotCheckedUtc = DateTimeOffset.UtcNow;
            SpotifyLibraryCache.Save(snapshot);
            return (true, null);
        }

        var unchanged = string.Equals(remote, snapshot.SnapshotId, StringComparison.Ordinal);
        if (unchanged)
        {
            // The comparison is current, and the id did not move, so stamping the check
            // cannot mislabel anything: the rest of the TTL is answered locally.
            snapshot.SnapshotCheckedUtc = DateTimeOffset.UtcNow;
            SpotifyLibraryCache.Save(snapshot);
        }

        // A changed id is returned, never written here. The file may only learn it from
        // a walk that actually completed: stamping it up front left Complete=true, the
        // old rows and the new id on disk whenever the walk threw or was cancelled
        // (a tab switch cancels the token), so every later open saw "unchanged" and
        // served stale rows forever.
        Log.Debug(unchanged
            ? $"Spotify playlist {key}: snapshot unchanged ({remote}); {snapshot.Tracks.Count} cached rows."
            : $"Spotify playlist {key}: snapshot changed ({snapshot.Tracks.Count} cached rows to replace).");
        return (unchanged, remote);
    }

    /// <summary>
    /// Cache-first read shared by Liked Songs and playlists. Order matters:
    /// a quota block is answered from the snapshot without any HTTP, then a
    /// fresh snapshot is returned as-is, then a stale snapshot is returned while
    /// a background refresh starts.
    /// </summary>
    private async Task<List<SourceTrack>> GetLibraryAsync(
        string key, string? playlistName, bool isLiked, bool forceRefresh, CancellationToken ct)
    {
        var ttl = TimeSpan.FromHours(Math.Clamp(_settings.SpotifyLibraryRefreshHours, 1, 24 * 30));

        if (SpotifyQuota.TryGetBlocked(SpotifyQuota.WebApi, out var blockedUntil))
        {
            var blocked = SpotifyLibraryCache.TryLoad(key);
            if (blocked is { Tracks.Count: > 0 })
                return blocked.ToTracks(playlistName);

            throw new SpotifyApiException(SpotifyQuota.ResetText(blockedUntil) + ".", 429, null);
        }

        var snapshot = SpotifyLibraryCache.TryLoad(key);

        // Playlists first: one metadata read answers "did Spotify change this?" even
        // when the rows themselves landed minutes ago, so an edit made on the Spotify
        // side shows up on the next open instead of after the content TTL.
        if (!forceRefresh && !isLiked && snapshot is { Complete: true })
        {
            var (unchanged, remoteId) = await PlaylistSnapshotStateAsync(key, snapshot, ct).ConfigureAwait(false);
            if (unchanged)
            {
                Log.Debug($"Spotify library {key}: {snapshot.Tracks.Count} cached tracks, snapshot current; no walk.");
                return snapshot.ToTracks(playlistName);
            }

            // Known-changed: fetch the rows now, so this call returns the playlist as
            // Spotify holds it. The probe already ran, so the walk does not repeat it.
            return await RefreshLibraryAsync(key, playlistName, isLiked, ttl, ct, remoteId).ConfigureAwait(false);
        }

        if (!forceRefresh && snapshot is { Complete: true }
            && DateTimeOffset.UtcNow - snapshot.UpdatedUtc < ttl)
        {
            Log.Debug($"Spotify library {key}: {snapshot.Tracks.Count} cached tracks, fresh; no request.");
            return snapshot.ToTracks(playlistName);
        }

        if (!forceRefresh && snapshot is { Tracks.Count: > 0 })
        {
            // Stale or interrupted: show the last known rows now and refresh on a
            // pool thread. Never make a tab open wait for a 105-page walk.
            QueueRefresh(key, playlistName, isLiked, ttl);
            return snapshot.ToTracks(playlistName);
        }

        return await RefreshLibraryAsync(key, playlistName, isLiked, ttl, ct).ConfigureAwait(false);
    }

    /// <summary>Start one background refresh per listing; repeated reads join the running one.</summary>
    private void QueueRefresh(string key, string? playlistName, bool isLiked, TimeSpan ttl)
    {
        if (!_refreshing.TryAdd(key, 0)) return;

        _ = Task.Run(async () =>
        {
            try
            {
                await RefreshLibraryAsync(key, playlistName, isLiked, ttl, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Warn($"Spotify background refresh for {key} failed: {ex.Message}");
            }
            finally
            {
                _refreshing.TryRemove(key, out _);
            }
        });
    }

    /// <summary>
    /// Walk one listing page by page, persisting after every page. A snapshot
    /// that is complete is rebuilt from page 1; an interrupted one resumes at
    /// its saved next URL while it is still within the TTL, so a crash or a
    /// quota stop does not re-spend 105 requests.
    /// </summary>
    private async Task<List<SourceTrack>> RefreshLibraryAsync(
        string key, string? playlistName, bool isLiked, TimeSpan ttl, CancellationToken ct,
        string? snapshotId = null)
    {
        var loaded = SpotifyLibraryCache.TryLoad(key);

        var resuming = loaded is { Complete: false, Tracks.Count: > 0 }
            && !string.IsNullOrEmpty(loaded.NextUrl)
            && DateTimeOffset.UtcNow - loaded.UpdatedUtc <= ttl;

        var snapshot = resuming
            ? loaded!
            : new SpotifyLibrarySnapshot { Key = key, SnapshotId = loaded?.SnapshotId ?? "" };

        // The identity the walk in progress will end up owning. The changed-snapshot
        // path already read it; a forced walk reads it here (one metadata request, not
        // one per page). It is stamped only on the snapshot that completes below.
        string? pendingSnapshotId = null;
        if (!isLiked && !resuming)
        {
            pendingSnapshotId = snapshotId
                ?? await TryGetPlaylistSnapshotIdAsync(key, ct).ConfigureAwait(false);
        }

        if (!resuming)
        {
            // Claim the file for this walk before the first page request. A cancel or a
            // crash from here on leaves an incomplete snapshot (Complete=false), which
            // the next open walks again, instead of the previous complete rows claiming
            // to be current under an id they do not belong to.
            snapshot.Complete = false;
            snapshot.SnapshotCheckedUtc = DateTimeOffset.UtcNow;
            SpotifyLibraryCache.Save(snapshot);
        }

        var seen = new HashSet<string>(snapshot.Tracks.Select(t => t.Id), StringComparer.Ordinal);
        var pages = snapshot.PagesCompleted;
        string? url = snapshot.NextUrl;
        var fromStoredCursor = !string.IsNullOrEmpty(url);

        if (string.IsNullOrEmpty(url))
        {
            url = isLiked
                ? $"{BaseUrl}/me/tracks?limit=50"
                : $"{BaseUrl}/playlists/{Uri.EscapeDataString(key)}/items?limit=100";
        }

        Log.Debug(resuming
            ? $"Spotify library {key}: resuming at page {pages + 1} ({snapshot.Tracks.Count} cached tracks)."
            : $"Spotify library {key}: starting a fresh walk.");

        var withAddedAt = 0;
        JsonDocument? page = null;
        try
        {
            if (!isLiked && pages == 0 && !fromStoredCursor)
            {
                page = await TryGetJsonAsync(url, ct);
                if (page == null)
                {
                    Log.Debug($"Spotify playlists/{key}/items returned 404; falling back to /tracks.");
                    url = $"{BaseUrl}/playlists/{Uri.EscapeDataString(key)}/tracks?limit=100";
                    page = await GetJsonAsync(url, ct);
                }
            }
            else
            {
                page = await GetJsonAsync(url!, ct);
            }

            while (page != null && pages < MaxPages && snapshot.Tracks.Count < MaxItems)
            {
                using (page)
                {
                    pages++;
                    var rows = new List<SourceTrack>();
                    withAddedAt += AppendTracks(page.RootElement, playlistName, rows);
                    foreach (var row in rows)
                        if (seen.Add(row.Id)) snapshot.Tracks.Add(SpotifyCachedTrack.From(row));

                    snapshot.PagesCompleted = pages;
                    snapshot.NextUrl = GetNextUrl(page.RootElement);
                    snapshot.Complete = string.IsNullOrEmpty(snapshot.NextUrl);
                    if (snapshot.Complete && !isLiked)
                    {
                        // Only a walk that reached the end may move the id: these rows
                        // are the playlist as it is now, so the next probe can trust them.
                        snapshot.SnapshotId = pendingSnapshotId ?? snapshot.SnapshotId;
                        snapshot.SnapshotCheckedUtc = DateTimeOffset.UtcNow;
                    }
                    snapshot.UpdatedUtc = DateTimeOffset.UtcNow;
                    SpotifyLibraryCache.Save(snapshot);

                    Log.Debug($"Spotify library {key}: page {pages}, {snapshot.Tracks.Count} tracks so far.");
                    url = snapshot.NextUrl;
                }

                page = string.IsNullOrEmpty(url) ? null : await GetJsonAsync(url, ct);
            }
        }
        finally
        {
            page?.Dispose();
        }

        Log.Debug($"Spotify library {key}: {snapshot.Tracks.Count} items, {withAddedAt} with added_at, complete={snapshot.Complete}.");
        if (pages >= MaxPages)
            Log.Warn($"Spotify library {key}: stopped at the {MaxPages}-page cap ({snapshot.Tracks.Count} tracks).");

        return snapshot.ToTracks(playlistName);
    }

    /// <summary>One track by id, or null when it no longer exists.</summary>
    public async Task<SourceTrack?> GetTrackAsync(string trackId, CancellationToken ct)
    {
        var url = $"{BaseUrl}/tracks/{Uri.EscapeDataString(trackId)}";
        using var doc = await TryGetJsonAsync(url, ct);
        if (doc == null) return null;

        var dto = DeserializeTrack(doc.RootElement);
        return dto is { IsPlayable: true } ? dto.ToSourceTrack(null) : null;
    }

    // ---- writes ---------------------------------------------------------------
    //
    // All of these need a token granted playlist-modify-private (or -public).
    // A 401/403 from them surfaces as a SpotifyApiException whose
    // NeedsReauthorization is true, which the Spotify tab turns into a
    // "Re-authorize" prompt instead of a dead end.

    /// <summary>
    /// Create an empty playlist on the signed-in account and return it as the
    /// playlist rail expects (0 tracks, its own id). Playlists are private unless
    /// <paramref name="isPublic"/> is set.
    /// </summary>
    public async Task<SpotifyPlaylistInfo> CreatePlaylistAsync(
        string name, string? description, bool isPublic, CancellationToken ct)
    {
        var user = await GetCurrentUserAsync(ct)
            ?? throw new SpotifyApiException("Spotify did not report the signed-in account.", 502, null);

        var url = $"{BaseUrl}/users/{Uri.EscapeDataString(user.Id)}/playlists";
        var json = JsonSerializer.Serialize(new
        {
            name,
            description = description ?? "",
            @public = isPublic,
        });

        using var response = await SendAsync(HttpMethod.Post, url, json, ct);
        var payload = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode) throw CreateException(url, response.StatusCode, payload, isWrite: true);

        using var doc = ParseJson(url, payload);
        return ParsePlaylist(doc.RootElement)
            ?? throw new SpotifyApiException("Spotify created the playlist but did not return its id.", 502, payload);
    }

    /// <summary>
    /// Append tracks to a playlist, 100 per request (Spotify's cap) and chunked
    /// beyond that. Accepts bare track ids or full <c>spotify:track:</c> URIs and
    /// returns how many were sent.
    /// </summary>
    public async Task<int> AddTracksToPlaylistAsync(
        string playlistId, IEnumerable<string> trackIds, CancellationToken ct)
    {
        var uris = ToTrackUris(trackIds);
        var added = 0;

        foreach (var chunk in Chunk(uris, 100))
        {
            var json = JsonSerializer.Serialize(new { uris = chunk });
            await SendPlaylistItemsAsync(HttpMethod.Post, playlistId, json, ct);
            added += chunk.Count;
        }

        Log.Debug($"Spotify playlist {playlistId}: added {added} track(s).");
        return added;
    }

    /// <summary>
    /// Remove tracks from a playlist, 100 per request. Removal is by URI, so a
    /// title that appears twice keeps one copy; returns how many were sent.
    /// </summary>
    public async Task<int> RemoveTracksFromPlaylistAsync(
        string playlistId, IEnumerable<string> trackIds, CancellationToken ct)
    {
        var uris = ToTrackUris(trackIds);
        var removed = 0;

        foreach (var chunk in Chunk(uris, 100))
        {
            var json = JsonSerializer.Serialize(new
            {
                tracks = chunk.Select(uri => new { uri }).ToList(),
            });
            await SendPlaylistItemsAsync(HttpMethod.Delete, playlistId, json, ct);
            removed += chunk.Count;
        }

        Log.Debug($"Spotify playlist {playlistId}: removed {removed} track(s).");
        return removed;
    }

    /// <summary>
    /// Move one item (single-track range). <paramref name="insertBefore"/> is the
    /// destination index in the pre-move list, as Spotify defines it.
    /// </summary>
    public async Task ReorderPlaylistItemAsync(
        string playlistId, int fromIndex, int insertBefore, CancellationToken ct)
    {
        if (fromIndex < 0) throw new ArgumentOutOfRangeException(nameof(fromIndex));

        var json = JsonSerializer.Serialize(new
        {
            range_start = fromIndex,
            insert_before = insertBefore,
            range_length = 1,
        });

        await SendPlaylistItemsAsync(HttpMethod.Put, playlistId, json, ct);
    }

    /// <summary>
    /// Write to a playlist's item collection. `/items` is the current endpoint
    /// name; accounts still on the older rollout only have `/tracks`, so a 404
    /// retries there once - the same fallback the read path uses.
    /// </summary>
    private async Task SendPlaylistItemsAsync(
        HttpMethod method, string playlistId, string json, CancellationToken ct)
    {
        var id = Uri.EscapeDataString(playlistId);
        var url = $"{BaseUrl}/playlists/{id}/items";

        var response = await SendAsync(method, url, json, ct);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            response.Dispose();
            var fallbackUrl = $"{BaseUrl}/playlists/{id}/tracks";
            Log.Debug($"Spotify {method} playlists/{playlistId}/items returned 404; falling back to /tracks.");

            using var fallback = await SendAsync(method, fallbackUrl, json, ct);
            var fallbackBody = await fallback.Content.ReadAsStringAsync(ct);
            if (!fallback.IsSuccessStatusCode)
                throw CreateException(fallbackUrl, fallback.StatusCode, fallbackBody, isWrite: true);
            return;
        }

        using (response)
        {
            if (response.IsSuccessStatusCode) return;
            var body = await response.Content.ReadAsStringAsync(ct);
            throw CreateException(url, response.StatusCode, body, isWrite: true);
        }
    }

    /// <summary>Normalise ids to <c>spotify:track:</c> URIs, dropping empties and duplicates.</summary>
    private static List<string> ToTrackUris(IEnumerable<string> trackIds) =>
        trackIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim())
            .Select(id => id.StartsWith("spotify:", StringComparison.OrdinalIgnoreCase)
                ? id
                : $"spotify:track:{id}")
            .Distinct(StringComparer.Ordinal)
            .ToList();

    private static IEnumerable<List<T>> Chunk<T>(List<T> source, int size)
    {
        for (var i = 0; i < source.Count; i += size)
            yield return source.GetRange(i, Math.Min(size, source.Count - i));
    }

    // ---- parsing helpers ------------------------------------------------------

    private static SpotifyPlaylistInfo? ParsePlaylist(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return null;

        var id = GetString(item, "id");
        if (string.IsNullOrWhiteSpace(id)) return null;

        var name = GetString(item, "name");
        var owner = item.TryGetProperty("owner", out var ownerEl)
            ? GetString(ownerEl, "display_name") ?? ""
            : "";

        return new SpotifyPlaylistInfo(
            id,
            string.IsNullOrWhiteSpace(name) ? "Untitled playlist" : name,
            GetTrackCount(item),
            FirstImageUrl(item),
            owner,
            IsLikedSongs: false);
    }

    /// <summary>`tracks.total` (legacy) → `items.total` (current) → array length.</summary>
    private static int GetTrackCount(JsonElement playlist)
    {
        foreach (var name in new[] { "tracks", "items" })
        {
            if (!playlist.TryGetProperty(name, out var container) || container.ValueKind != JsonValueKind.Object)
                continue;

            if (GetInt(container, "total") is { } total) return total;

            if (container.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
                return items.GetArrayLength();
        }

        return 0;
    }

    /// <summary>
    /// Append the playable tracks of one page. Accepts both envelope shapes
    /// (`items[].track` for saved tracks, `items[].item` on the newer playlist
    /// endpoint) and drops local files, episodes and id-less entries.
    /// Returns how many appended rows carried a usable <c>added_at</c>, so the
    /// caller can log coverage once per load.
    /// </summary>
    private static int AppendTracks(JsonElement root, string? playlistName, List<SourceTrack> target)
    {
        if (!root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return 0;

        var withAddedAt = 0;

        foreach (var entry in items.EnumerateArray())
        {
            if (target.Count >= MaxItems) return withAddedAt;
            if (entry.ValueKind != JsonValueKind.Object) continue;

            if (!TryGetTrackObject(entry, out var track)) continue;

            var dto = DeserializeTrack(track);
            if (dto is not { IsPlayable: true }) continue;

            // added_at belongs to the entry, not the track object, so it is read
            // here rather than inside TryGetTrackObject.
            var addedAt = ReadAddedAt(entry);
            if (addedAt != null) withAddedAt++;

            target.Add(dto.ToSourceTrack(playlistName, addedAt));
        }

        return withAddedAt;
    }

    /// <summary>
    /// `added_at` off one playlist/saved-track entry, or null when absent, JSON
    /// null, empty or unparseable. Spotify documents it as nullable and this runs
    /// inside a paging loop, so every failure is silent: one bad value must never
    /// abort a load. Internal rather than private so the parser is unit-testable.
    /// </summary>
    internal static DateTimeOffset? ReadAddedAt(JsonElement entry)
    {
        if (entry.ValueKind != JsonValueKind.Object) return null;
        if (!entry.TryGetProperty("added_at", out var value) || value.ValueKind != JsonValueKind.String) return null;

        var raw = value.GetString();
        if (string.IsNullOrWhiteSpace(raw)) return null;

        // RoundtripKind keeps the instant exactly as Spotify stated it (the value
        // is documented as UTC with a Z offset, and DateTimeOffset comparisons are
        // UTC-normalised anyway) instead of rewriting the offset.
        return DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : null;
    }

    private static bool TryGetTrackObject(JsonElement entry, out JsonElement track)
    {
        track = default;

        if (entry.TryGetProperty("track", out var legacy) && legacy.ValueKind == JsonValueKind.Object)
        {
            track = legacy;
            return true;
        }

        if (entry.TryGetProperty("item", out var current) && current.ValueKind == JsonValueKind.Object)
        {
            track = current;
            return true;
        }

        return false;
    }

    private static SpotifyTrackDto? DeserializeTrack(JsonElement element)
    {
        try
        {
            return element.Deserialize<SpotifyTrackDto>(JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string GetNextUrl(JsonElement root) =>
        root.TryGetProperty("next", out var next) && next.ValueKind == JsonValueKind.String
            ? next.GetString() ?? ""
            : "";

    private static string GetString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    private static int? GetInt(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt32(out var number)
            ? number
            : null;

    private static string FirstImageUrl(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) return "";
        if (!element.TryGetProperty("images", out var images) || images.ValueKind != JsonValueKind.Array) return "";

        foreach (var image in images.EnumerateArray())
        {
            var url = GetString(image, "url");
            if (!string.IsNullOrWhiteSpace(url)) return url;
        }

        return "";
    }

    // ---- HTTP -----------------------------------------------------------------

    /// <summary>
    /// Send a GET and return the response for the caller to inspect and dispose.
    /// Handles the two retryable failures: a rejected token (refresh once) and
    /// 429 with Retry-After (small waits are retried; a long one trips the
    /// quota gate and fails immediately with the real reset time).
    /// </summary>
    private Task<HttpResponseMessage> SendAsync(string url, CancellationToken ct) =>
        SendAsync(HttpMethod.Get, url, null, ct);

    /// <summary>
    /// Send a request with an optional JSON body (recreated on every retry, so a
    /// refresh or a rate-limit wait can replay it) and return the response for the
    /// caller to inspect and dispose. <c>DELETE</c> carries a body too - Spotify's
    /// playlist item endpoint requires it.
    /// </summary>
    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method, string url, string? jsonBody, CancellationToken ct)
    {
        // Cheap local check first: while a long Retry-After block is active, do
        // not even obtain a token, let alone send a request.
        if (SpotifyQuota.TryGetBlocked(SpotifyQuota.WebApi, out var blockedUntil))
            throw new SpotifyApiException(SpotifyQuota.ResetText(blockedUntil) + ".", 429, null);

        var isWrite = !string.Equals(method.Method, "GET", StringComparison.OrdinalIgnoreCase);
        var token = await GetTokenAsync(ct);
        var authRetried = false;
        var rateLimitRetries = 0;

        while (true)
        {
            using var request = new HttpRequestMessage(method, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (jsonBody != null)
                request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");

            var response = await _http.SendAsync(request, ct);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                var body = await response.Content.ReadAsStringAsync(ct);
                response.Dispose();

                if (authRetried)
                {
                    Log.Warn($"Spotify rejected a freshly refreshed token (401) on {url}.");
                    throw new SpotifyApiException(UnauthorizedMessage(isWrite), 401, body);
                }

                var refreshed = await ForceRefreshAsync(token, ct);
                if (refreshed == null) throw new SpotifyApiException(UnauthorizedMessage(isWrite), 401, body);

                token = refreshed;
                authRetried = true;
                Log.Debug($"Spotify 401 on {url}; retrying once with a refreshed token.");
                continue;
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var body = await response.Content.ReadAsStringAsync(ct);
                var trueDelay = SpotifyQuota.ReadRetryAfter(response);
                response.Dispose();

                // A Retry-After longer than MaxRetryDelay is not a rate limit to
                // ride out: it is a quota wall. Record it once, log the real
                // value, and fail immediately instead of retrying into it.
                if (trueDelay > SpotifyQuota.MaxRetryDelay)
                {
                    var until = SpotifyQuota.Trip(SpotifyQuota.WebApi, trueDelay);
                    throw new SpotifyApiException(SpotifyQuota.ResetText(until) + ".", 429, body);
                }

                var delay = GetRetryDelay(trueDelay);

                if (rateLimitRetries >= 2)
                {
                    Log.Warn($"Spotify rate limit: giving up on {url} after {rateLimitRetries} retries.");
                    throw new SpotifyApiException("Spotify is rate limiting this request. Try again shortly.", 429, body);
                }

                rateLimitRetries++;
                Log.Warn($"Spotify rate limit on {url}; retry {rateLimitRetries}/2 in {delay.TotalSeconds:0.#}s.");
                await Task.Delay(delay, ct);
                continue;
            }

            return response;
        }
    }

    private async Task<string> GetTokenAsync(CancellationToken ct)
    {
        var token = await _oauth.GetAccessTokenAsync(ct);
        if (string.IsNullOrWhiteSpace(token))
            throw new SpotifyApiException("Not signed in to Spotify", 401, null);

        return token;
    }

    /// <summary>
    /// Make the OAuth service actually refresh: expire the cached token first,
    /// otherwise it would hand back the very value Spotify just rejected.
    /// Returns null when no different token could be obtained.
    /// </summary>
    private async Task<string?> ForceRefreshAsync(string staleToken, CancellationToken ct)
    {
        _settings.SpotifyTokenExpiry = DateTime.MinValue;
        _settings.Save();

        var token = await _oauth.GetAccessTokenAsync(ct);
        if (string.IsNullOrWhiteSpace(token) || string.Equals(token, staleToken, StringComparison.Ordinal))
        {
            Log.Warn("Spotify access token could not be refreshed; the user needs to sign in again.");
            return null;
        }

        return token;
    }

    /// <summary>GET that maps 404 to null (endpoint or entity missing).</summary>
    private async Task<JsonDocument?> TryGetJsonAsync(string url, CancellationToken ct)
    {
        using var response = await SendAsync(url, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            Log.Debug($"Spotify 404 on {url}.");
            return null;
        }

        var body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode) throw CreateException(url, response.StatusCode, body);

        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException ex)
        {
            Log.Warn($"Spotify returned unreadable JSON for {url}: {ex.Message}");
            throw new SpotifyApiException("Spotify returned an unreadable response.", 502, body);
        }
    }

    private async Task<JsonDocument> GetJsonAsync(string url, CancellationToken ct) =>
        await TryGetJsonAsync(url, ct)
        ?? throw CreateException(url, HttpStatusCode.NotFound, null);

    private static SpotifyApiException CreateException(
        string url, HttpStatusCode status, string? body, bool isWrite = false)
    {
        var code = (int)status;
        var message = status switch
        {
            HttpStatusCode.Forbidden when isWrite =>
                "Spotify refused this edit - re-authorize Spotify to grant playlist editing " +
                "(and check that the playlist is yours to edit).",
            HttpStatusCode.Forbidden =>
                "Spotify denied this request - re-authorise with playlist scopes (log out, then log in again).",
            HttpStatusCode.NotFound => "Spotify item not found.",
            HttpStatusCode.Unauthorized => UnauthorizedMessage(isWrite),
            _ => $"Spotify request failed (HTTP {code}).",
        };

        Log.Warn($"Spotify {code} on {url}: {Truncate(body, 300)}");
        return new SpotifyApiException(message, code, body);
    }

    /// <summary>401 wording; a failed write always points at re-authorisation.</summary>
    private static string UnauthorizedMessage(bool isWrite) => isWrite
        ? "Spotify rejected the access token - re-authorize Spotify to grant playlist editing."
        : "Spotify rejected the access token. Sign in again.";

    /// <summary>Parse a success/write payload, turning garbage into a 502 like the GET path does.</summary>
    private static JsonDocument ParseJson(string url, string body)
    {
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException ex)
        {
            Log.Warn($"Spotify returned unreadable JSON for {url}: {ex.Message}");
            throw new SpotifyApiException("Spotify returned an unreadable response.", 502, body);
        }
    }

    private static TimeSpan GetRetryDelay(TimeSpan delay)
    {
        if (delay < TimeSpan.Zero) delay = TimeSpan.Zero;
        return delay > MaxRetryDelay ? MaxRetryDelay : delay;
    }

    private static string Truncate(string? text, int max) =>
        string.IsNullOrEmpty(text) ? "" : text.Length <= max ? text : text[..max];
}
