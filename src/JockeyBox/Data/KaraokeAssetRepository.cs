using JockeyBox.Library;
using Microsoft.Data.Sqlite;

namespace JockeyBox.Data;

/// <summary>
/// One row of <c>karaoke_assets</c>: a render that exists for a track, which
/// model made it, the source it was rendered from, and whether it is still
/// usable. <see cref="Variant"/> is the typed form of the stored <c>kind</c>
/// text; <see cref="OffsetMs"/> is the alignment against the source file.
/// </summary>
public sealed record KaraokeAsset
{
    public long TrackId { get; init; }
    public AudioVariant Variant { get; init; } = AudioVariant.Karaoke;
    public string Path { get; init; } = "";
    public long OffsetMs { get; init; }
    public DateTime AddedUtc { get; init; }

    /// <summary>What produced the file: a separation model id, or <c>legacy</c> for the backfill.</summary>
    public string? Model { get; init; }

    /// <summary>Hash of the source file at render time; a mismatch means the stem is stale.</summary>
    public string? SourceHash { get; init; }

    /// <summary>Render settings (mode, marked range mask) as the renderer recorded them.</summary>
    public string? SettingsJson { get; init; }

    /// <summary><c>ready</c>, <c>stale</c>, <c>failed</c> - whatever the writer recorded.</summary>
    public string? Status { get; init; }

    /// <summary>Length of the stem, when it was cheap to record; 0 otherwise.</summary>
    public long DurationMs { get; init; }

    /// <summary>The stored <c>kind</c> string for <see cref="Variant"/>.</summary>
    public string Kind => KaraokeNaming.KindOf(Variant);
}

/// <summary>
/// Read/write API for <c>karaoke_assets</c>: which stems a track has. Until v8
/// the table existed but nothing read or wrote it, and discovery was a
/// <c>stat</c> of sibling filenames (<see cref="KaraokeNaming.DiscoverVariants"/>).
/// The manifest is now the authority and filenames are the fallback.
///
/// <para><b>Identity</b>: <c>(track_id, kind)</c> is the primary key, so a track
/// points at its stems the same way it points at its hot cues - a moved file
/// keeps its row only when the scanner matches it again. One row per kind also
/// means a re-render of the same stem replaces the row instead of adding one;
/// <see cref="Set"/> is the upsert that guarantees it.</para>
///
/// <para><b>Cascade</b>: the foreign key is <c>ON DELETE CASCADE</c> (same as
/// <c>hot_cues</c>), so deleting a track removes its stem rows with it.</para>
///
/// <para><b>Writes</b> go through <see cref="JockeyBoxDatabase.WithWriter"/>, the
/// single-writer gate every other repository uses. No new locking.</para>
/// </summary>
public sealed class KaraokeAssetRepository
{
    private const string Columns =
        "track_id, kind, path, offset_ms, added_utc, model, source_hash, settings_json, status, duration_ms";

    private readonly JockeyBoxDatabase _db;

    // Track.Variants binds KindsForPath several times per visible library row,
    // on the UI thread. A cache miss is a pooled connection, seven PRAGMAs and
    // a JOIN; this keeps a row's repeated evaluation to an in-memory lookup.
    // Keyed by the same path_key the query uses. Concurrent because the v8
    // backfill registers ManifestLookup from a worker thread while the UI reads.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, IReadOnlyList<AudioVariant>> _kinds =
        new(StringComparer.Ordinal);

    /// <summary>Test seam: how many times KindsForPath reached the database.</summary>
    internal int KindsReads { get; private set; }

    public KaraokeAssetRepository(JockeyBoxDatabase db) => _db = db;

    /// <summary>
    /// Raised (with the track id) after any stem write. Static on purpose: the
    /// backfill writes through its own repository instance, and an open Studio
    /// window has to hear about it wherever it came from.
    /// </summary>
    public static event Action<long>? Written;

    /// <summary>Every stem of one track, ordered by kind.</summary>
    public IReadOnlyList<KaraokeAsset> GetAll(long trackId)
    {
        return _db.Read(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT {Columns} FROM karaoke_assets WHERE track_id = @track ORDER BY kind;";
            cmd.Parameters.AddWithValue("@track", trackId);

            var rows = new List<KaraokeAsset>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) rows.Add(Map(reader));
            return rows;
        });
    }

    /// <summary>One stem of one track, or null when it is not recorded.</summary>
    public KaraokeAsset? Get(long trackId, AudioVariant variant)
    {
        return _db.Read(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                $"SELECT {Columns} FROM karaoke_assets WHERE track_id = @track AND kind = @kind;";
            cmd.Parameters.AddWithValue("@track", trackId);
            cmd.Parameters.AddWithValue("@kind", KaraokeNaming.KindOf(variant));

            using var reader = cmd.ExecuteReader();
            return reader.Read() ? Map(reader) : null;
        });
    }

    /// <summary>
    /// The kinds recorded for one source file path. This is the lookup
    /// <see cref="KaraokeNaming.ManifestLookup"/> is wired to at boot; an
    /// unknown path or a track with no rows yields an empty list, which is what
    /// makes filename discovery the fallback.
    /// </summary>
    public IReadOnlyList<AudioVariant> KindsForPath(string? musicPath)
    {
        if (string.IsNullOrWhiteSpace(musicPath)) return Array.Empty<AudioVariant>();

        string key = LibraryKeys.PathKey(musicPath);
        if (_kinds.TryGetValue(key, out var cached)) return cached;

        var kinds = _db.Read(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                "SELECT a.kind FROM karaoke_assets a " +
                "JOIN tracks t ON t.id = a.track_id " +
                "WHERE t.path_key = @key ORDER BY a.kind;";
            cmd.Parameters.AddWithValue("@key", key);

            var found = new List<AudioVariant>(4);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (KaraokeNaming.VariantOfKind(reader.GetString(0)) is { } variant)
                    found.Add(variant);
            }
            return found;
        });

        KindsReads++;

        // Freeze the empty case too: a missing manifest row is the common path
        // in a library with no renders, and it must not hit SQL every time.
        IReadOnlyList<AudioVariant> result = kinds.Count == 0
            ? Array.Empty<AudioVariant>()
            : kinds.AsReadOnly();
        _kinds[key] = result;
        return result;
    }

    /// <summary>
    /// Insert or replace one stem. The row key is <c>(track_id, kind)</c>, so a
    /// re-render updates the path and provenance in place instead of leaving two
    /// rows for one take.
    /// </summary>
    public void Set(KaraokeAsset asset)
    {
        if (asset.TrackId <= 0)
            throw new ArgumentOutOfRangeException(nameof(asset), asset.TrackId, "A stem needs a track id.");
        if (asset.Variant == AudioVariant.Original)
            throw new ArgumentOutOfRangeException(nameof(asset), asset.Variant, "The original is a track, not a stem.");

        _db.WithWriter(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO karaoke_assets (
                    track_id, kind, path, offset_ms, added_utc,
                    model, source_hash, settings_json, status, duration_ms)
                VALUES (
                    @track, @kind, @path, @offset, @added,
                    @model, @hash, @settings, @status, @duration)
                ON CONFLICT(track_id, kind) DO UPDATE SET
                    path          = excluded.path,
                    offset_ms     = excluded.offset_ms,
                    added_utc     = excluded.added_utc,
                    model         = excluded.model,
                    source_hash   = excluded.source_hash,
                    settings_json = excluded.settings_json,
                    status        = excluded.status,
                    duration_ms   = excluded.duration_ms;
                """;
            cmd.Parameters.AddWithValue("@track", asset.TrackId);
            cmd.Parameters.AddWithValue("@kind", asset.Kind);
            cmd.Parameters.AddWithValue("@path", asset.Path);
            cmd.Parameters.AddWithValue("@offset", asset.OffsetMs);
            cmd.Parameters.AddWithValue("@added", asset.AddedUtc == default
                ? 0
                : new DateTimeOffset(DateTime.SpecifyKind(asset.AddedUtc, DateTimeKind.Utc)).ToUnixTimeSeconds());
            cmd.Parameters.AddWithValue("@model", (object?)asset.Model ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@hash", (object?)asset.SourceHash ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@settings", (object?)asset.SettingsJson ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@status", (object?)asset.Status ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@duration", asset.DurationMs);
            cmd.ExecuteNonQuery();
        });

        // The cache is keyed by the track's music path, not the stem path this
        // row carries, so the cheapest correct invalidation is to drop it all.
        // Writes are rare (a render or a backfill), reads are per UI row.
        _kinds.Clear();
        Written?.Invoke(asset.TrackId);
    }

    /// <summary>Remove one stem row. False when it was not there.</summary>
    public bool Delete(long trackId, AudioVariant variant)
    {
        var kind = KaraokeNaming.KindOf(variant);
        if (kind.Length == 0) return false;

        bool removed = _db.WithWriter(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM karaoke_assets WHERE track_id = @track AND kind = @kind;";
            cmd.Parameters.AddWithValue("@track", trackId);
            cmd.Parameters.AddWithValue("@kind", kind);
            return cmd.ExecuteNonQuery() > 0;
        });
        if (removed)
        {
            _kinds.Clear();
            Written?.Invoke(trackId);
        }
        return removed;
    }

    private static KaraokeAsset Map(SqliteDataReader reader)
    {
        var seconds = reader.GetInt64(4);
        return new KaraokeAsset
        {
            TrackId = reader.GetInt64(0),
            Variant = KaraokeNaming.VariantOfKind(reader.GetString(1)) ?? AudioVariant.Karaoke,
            Path = reader.GetString(2),
            OffsetMs = reader.GetInt64(3),
            AddedUtc = seconds > 0
                ? DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime
                : default,
            Model = reader.IsDBNull(5) ? null : reader.GetString(5),
            SourceHash = reader.IsDBNull(6) ? null : reader.GetString(6),
            SettingsJson = reader.IsDBNull(7) ? null : reader.GetString(7),
            Status = reader.IsDBNull(8) ? null : reader.GetString(8),
            DurationMs = reader.GetInt64(9),
        };
    }
}
