using System.IO;
using JockeyBox.Data;
using JockeyBox.Library;
using Microsoft.Data.Sqlite;

namespace JockeyBox.Tests;

/// <summary>
/// The v8 <c>karaoke_assets</c> manifest: the v7 → v8 migration, the one-shot
/// backfill, the (track_id, kind) upsert and cascade, and the read path falling
/// back to filenames when a track has no rows.
/// </summary>
public sealed class KaraokeAssetTests
{
    [Fact]
    public void Version7_database_migrates_and_backfills_without_loss()
    {
        var directory = NewTempDirectory();
        try
        {
            var path = Path.Combine(directory, "library.db");
            var music = Path.Combine(directory, "song.mp3");
            var karaoke = Path.Combine(directory, "song.karaoke.mp3");
            var vocals = Path.Combine(directory, "song.vocals.mp3");
            File.WriteAllBytes(music, Array.Empty<byte>());
            File.WriteAllBytes(karaoke, Array.Empty<byte>());
            File.WriteAllBytes(vocals, Array.Empty<byte>());

            long trackId;
            using (var db = new JockeyBoxDatabase(path))
            {
                db.Initialize();
                trackId = AddTrack(db, music);

                // A stem row as v7 could hold one (the table existed, empty in practice).
                db.WithWriter(conn => JockeyBoxDatabase.Execute(conn,
                    $"INSERT INTO karaoke_assets (track_id, kind, path, offset_ms, added_utc) " +
                    $"VALUES ({trackId}, 'karaoke', '{karaoke.Replace("'", "''")}', 0, 0);"));
            }

            // Recreate the v7 shape on the same file: drop the five v8 columns,
            // put user_version back to 7. The table and its primary key are
            // exactly what a v7 build shipped.
            using (var conn = new SqliteConnection($"Data Source={path}"))
            {
                conn.Open();
                foreach (var column in new[] { "model", "source_hash", "settings_json", "status", "duration_ms" })
                    JockeyBoxDatabase.Execute(conn, $"ALTER TABLE karaoke_assets DROP COLUMN {column};");
                JockeyBoxDatabase.Execute(conn, "PRAGMA user_version = 7;");
            }

            using var migrated = new JockeyBoxDatabase(path);
            migrated.Initialize();

            Assert.Equal(JockeyBoxDatabase.SchemaVersion, migrated.Read(conn =>
                Convert.ToInt32(JockeyBoxDatabase.Scalar(conn, "PRAGMA user_version;"))));

            // Every v8 column is back, and the row that was there before is intact.
            var columns = migrated.Read(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "PRAGMA table_info(karaoke_assets);";
                var names = new List<string>();
                using var reader = cmd.ExecuteReader();
                while (reader.Read()) names.Add(reader.GetString(1));
                return names;
            });
            foreach (var column in new[] { "model", "source_hash", "settings_json", "status", "duration_ms" })
                Assert.Contains(column, columns);

            var repo = new KaraokeAssetRepository(migrated);
            var before = repo.Get(trackId, AudioVariant.Karaoke);
            Assert.NotNull(before);
            Assert.Equal(karaoke, before!.Path);

            var written = KaraokeAssetBackfill.Run(migrated, repo);
            Assert.Equal(2, written); // both stems touched; the karaoke row is the upsert

            var all = repo.GetAll(trackId);
            Assert.Equal(2, all.Count);
            Assert.Contains(all, a => a.Variant == AudioVariant.Karaoke && a.Path == karaoke);
            Assert.Contains(all, a => a.Variant == AudioVariant.Vocals && a.Path == vocals && a.Model == "legacy");
        }
        finally
        {
            Cleanup(directory);
        }
    }

    [Fact]
    public void Backfill_is_rerunnable_with_an_identical_row_count()
    {
        using var fixture = new TestDatabase();
        var directory = Path.GetDirectoryName(fixture.PathFor("song.mp3"))!;
        Directory.CreateDirectory(directory);
        var music = fixture.PathFor("song.mp3");
        var karaoke = fixture.PathFor("song.karaoke.mp3");
        var vocals = fixture.PathFor("song.vocals.mp3");
        File.WriteAllBytes(music, Array.Empty<byte>());
        File.WriteAllBytes(karaoke, Array.Empty<byte>());
        File.WriteAllBytes(vocals, Array.Empty<byte>());

        AddTrack(fixture.Database, music, "song");
        var repo = new KaraokeAssetRepository(fixture.Database);

        Assert.Equal(2, KaraokeAssetBackfill.Run(fixture.Database, repo));
        var once = CountRows(fixture.Database);

        // Second boot: the schema_info guard skips the walk.
        Assert.Equal(0, KaraokeAssetBackfill.Run(fixture.Database, repo));
        Assert.Equal(once, CountRows(fixture.Database));

        // Even with the guard removed the upsert key keeps the count identical.
        fixture.Database.SetInfo(KaraokeAssetBackfill.GuardKey, "");
        KaraokeAssetBackfill.Run(fixture.Database, repo);
        Assert.Equal(once, CountRows(fixture.Database));
        Assert.Equal(2, once);
    }

    [Fact]
    public void Deleting_a_track_cascades_its_assets()
    {
        using var fixture = new TestDatabase();
        var music = fixture.PathFor("song.mp3");
        var trackId = AddTrack(fixture.Database, music, "song");

        var repo = new KaraokeAssetRepository(fixture.Database);
        repo.Set(new KaraokeAsset { TrackId = trackId, Variant = AudioVariant.Karaoke, Path = "a.mp3" });
        repo.Set(new KaraokeAsset { TrackId = trackId, Variant = AudioVariant.Vocals, Path = "b.mp3" });
        Assert.Equal(2, repo.GetAll(trackId).Count);

        Assert.True(fixture.Tracks.Delete(music));
        Assert.Empty(repo.GetAll(trackId));
        Assert.Equal(0, CountRows(fixture.Database));
    }

    [Fact]
    public void Set_replaces_rather_than_duplicating()
    {
        using var fixture = new TestDatabase();
        var trackId = AddTrack(fixture.Database, fixture.PathFor("song.mp3"), "song");
        var repo = new KaraokeAssetRepository(fixture.Database);

        repo.Set(new KaraokeAsset
        {
            TrackId = trackId,
            Variant = AudioVariant.Karaoke,
            Path = "old.mp3",
            Model = "legacy",
            Status = "ready",
        });
        repo.Set(new KaraokeAsset
        {
            TrackId = trackId,
            Variant = AudioVariant.Karaoke,
            Path = "new.mp3",
            Model = "demucs",
            Status = "ready",
            DurationMs = 1234,
        });

        var rows = repo.GetAll(trackId);
        Assert.Single(rows);
        Assert.Equal("new.mp3", rows[0].Path);
        Assert.Equal("demucs", rows[0].Model);
        Assert.Equal(1234, rows[0].DurationMs);
    }

    [Fact]
    public void Track_without_manifest_rows_discovers_stems_by_filename()
    {
        using var fixture = new TestDatabase();
        var music = fixture.PathFor("song.mp3");
        var karaoke = fixture.PathFor("song.karaoke.mp3");
        var vocals = fixture.PathFor("song.vocals.mp3");
        Directory.CreateDirectory(Path.GetDirectoryName(music)!);
        File.WriteAllBytes(music, Array.Empty<byte>());
        File.WriteAllBytes(karaoke, Array.Empty<byte>());
        File.WriteAllBytes(vocals, Array.Empty<byte>());

        var trackId = AddTrack(fixture.Database, music, "song");
        var repo = new KaraokeAssetRepository(fixture.Database);
        Assert.Empty(repo.KindsForPath(music));

        var previous = KaraokeNaming.ManifestLookup;
        try
        {
            // No manifest registered (JSON-only build, tests, old track): filenames decide.
            KaraokeNaming.ManifestLookup = null;
            Assert.Equal(
                new[] { AudioVariant.Original, AudioVariant.Karaoke, AudioVariant.Vocals },
                KaraokeNaming.DiscoverVariants(music));

            // With a manifest the recorded kinds win: vocals is on disk but not recorded.
            KaraokeNaming.ManifestLookup = repo.KindsForPath;
            repo.Set(new KaraokeAsset { TrackId = trackId, Variant = AudioVariant.Karaoke, Path = karaoke });

            Assert.Equal(
                new[] { AudioVariant.Original, AudioVariant.Karaoke },
                KaraokeNaming.DiscoverVariants(music));
        }
        finally
        {
            KaraokeNaming.ManifestLookup = previous;
        }
    }

    private static int CountRows(JockeyBoxDatabase db) => db.Read(conn =>
        Convert.ToInt32(JockeyBoxDatabase.Scalar(conn, "SELECT COUNT(*) FROM karaoke_assets;")));

    [Fact]
    public void KindsForPath_is_cached_and_a_write_invalidates_it()
    {
        using var fixture = new TestDatabase();
        var directory = Path.GetDirectoryName(fixture.PathFor("song.mp3"))!;
        Directory.CreateDirectory(directory);
        var music = fixture.PathFor("song.mp3");
        File.WriteAllBytes(music, Array.Empty<byte>());

        long trackId = AddTrack(fixture.Database, music, "song");
        var repo = new KaraokeAssetRepository(fixture.Database);

        // Track.Variants binds this repeatedly per visible row (on the UI
        // thread); the second evaluation must not reach SQL again.
        Assert.Equal(0, repo.KindsReads);
        Assert.Empty(repo.KindsForPath(music));
        Assert.Equal(1, repo.KindsReads);
        Assert.Empty(repo.KindsForPath(music));
        Assert.Equal(1, repo.KindsReads);

        // A write invalidates that path, so the next evaluation sees the row.
        repo.Set(new KaraokeAsset
        {
            TrackId = trackId,
            Variant = AudioVariant.Vocals,
            Path = fixture.PathFor("song.vocals.mp3"),
        });

        var kinds = repo.KindsForPath(music);
        Assert.Equal(2, repo.KindsReads);
        Assert.Contains(AudioVariant.Vocals, kinds);
    }

    private static long AddTrack(JockeyBoxDatabase db, string path, string title = "Song")
    {
        var key = LibraryKeys.PathKey(path);
        return db.WithWriter(conn =>
        {
            using var insert = conn.CreateCommand();
            insert.CommandText =
                "INSERT INTO tracks (path, path_key, title) VALUES (@path, @key, @title);";
            insert.Parameters.AddWithValue("@path", path);
            insert.Parameters.AddWithValue("@key", key);
            insert.Parameters.AddWithValue("@title", title);
            insert.ExecuteNonQuery();

            using var last = conn.CreateCommand();
            last.CommandText = "SELECT last_insert_rowid();";
            return Convert.ToInt64(last.ExecuteScalar());
        });
    }

    private static string NewTempDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "jb-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static void Cleanup(string directory)
    {
        try { Directory.Delete(directory, recursive: true); }
        catch { /* temp cleanup must never fail a test */ }
    }
}
