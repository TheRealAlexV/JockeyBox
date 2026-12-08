using System.IO;
using JockeyBox.Library;

namespace JockeyBox.Data;

/// <summary>
/// The one-time v7->v8 fill of <c>karaoke_assets</c> from what is already on
/// disk.
///
/// <para><b>Why it exists</b>: before v8 the table was never written, so every
/// existing library has stems with no rows. The Studio must show real data on
/// day one without re-rendering anything, so the first start after the migration
/// walks the tracks the database already knows and records each sibling stem
/// that <see cref="KaraokeNaming.DiscoverVariants"/> finds, marked
/// <c>model='legacy'</c> and <c>status='ready'</c>.</para>
///
/// <para><b>Re-runnable</b>: the <c>(track_id, kind)</c> primary key turns the
/// insert into an upsert, and a <c>schema_info</c> guard skips the walk once it
/// has run on a non-empty library, so two consecutive boots leave the row count
/// identical. A boot that ran before any track was imported sets no guard and
/// tries again next start.</para>
///
/// <para><b>duration_ms stays 0</b>: reading each stem's length means a tag
/// read per file across the whole library during startup. The backfill records
/// what a <c>stat</c> already gives it - the file's mtime - and leaves the
/// column at its default; a render fills it when the file is actually made.</para>
/// </summary>
public static class KaraokeAssetBackfill
{
    /// <summary><c>schema_info</c> key marking a completed backfill.</summary>
    public const string GuardKey = "karaoke_assets_backfill_v1";

    /// <summary>
    /// Walk the library once and insert a row per sibling stem. Returns how many
    /// rows were upserted (0 when the guard was already set).
    /// </summary>
    public static int Run(JockeyBoxDatabase db, KaraokeAssetRepository? assets = null)
    {
        if (db.GetInfo(GuardKey) is { Length: > 0 }) return 0;

        var tracks = new TrackRepository(db).All();
        if (tracks.Count == 0) return 0;

        var repo = assets ?? new KaraokeAssetRepository(db);
        var written = 0;

        foreach (var track in tracks)
        {
            if (string.IsNullOrWhiteSpace(track.Path)) continue;

            foreach (var variant in KaraokeNaming.DiscoverVariants(track.Path))
            {
                if (variant == AudioVariant.Original) continue;

                var path = KaraokeNaming.VariantPathFor(track.Path, variant);
                if (path is null) continue;

                repo.Set(new KaraokeAsset
                {
                    TrackId = track.Id,
                    Variant = variant,
                    Path = path,
                    AddedUtc = File.GetLastWriteTimeUtc(path),
                    Model = "legacy",
                    Status = "ready",
                    DurationMs = 0,
                });
                written++;
            }
        }

        db.SetInfo(GuardKey, DateTimeOffset.UtcNow.ToString("O"));
        return written;
    }
}
