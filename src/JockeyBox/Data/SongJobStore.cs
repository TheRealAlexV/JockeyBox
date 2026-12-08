using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace JockeyBox.Data;

/// <summary>
/// What a prepared song produced, as the <c>artifacts</c> JSON column stores it:
/// paths to the two stems, the key of the lyric cache entry the timings came
/// from, and how many timed lines were written. Absent fields are null (the
/// render has not reached that stage); <see cref="Timings"/> is 0 until written.
/// </summary>
public sealed record SongJobArtifacts
{
    [JsonPropertyName("lead")] public string? Lead { get; init; }
    [JsonPropertyName("backing")] public string? Backing { get; init; }
    [JsonPropertyName("lyrics")] public string? Lyrics { get; init; }
    [JsonPropertyName("timings")] public int Timings { get; init; }
}

/// <summary>One row of <c>song_jobs</c>: a durable, resumable preparation job.</summary>
public sealed record SongJob
{
    public string Id { get; init; } = "";
    public string TrackKey { get; init; } = "";

    /// <summary><c>queued</c>, <c>running</c>, <c>prepared</c>, <c>failed</c>, <c>cancelled</c> or <c>interrupted</c>.</summary>
    public string State { get; init; } = "";

    /// <summary>The stage the job last checkpointed: a pipeline stage name, <c>queued</c> or <c>done</c>.</summary>
    public string Stage { get; init; } = "";

    public int Progress { get; init; }

    /// <summary>Human-readable "what is happening", shown in the activity row.</summary>
    public string? Detail { get; init; }

    /// <summary>The typed failure reason for a <c>failed</c> job; null otherwise.</summary>
    public string? Error { get; init; }

    public SongJobArtifacts? Artifacts { get; init; }
    public DateTime CreatedUtc { get; init; }
    public DateTime UpdatedUtc { get; init; }
}

/// <summary>
/// The durable side of song preparation: rows survive a crash or a restart so
/// the pipeline can pick up at its last checkpoint instead of redoing an hour of
/// GPU work. All writes go through <see cref="JockeyBoxDatabase.WithWriter"/>;
/// reads use the pooled reader like every other repository.
/// </summary>
public sealed class SongJobStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    private readonly JockeyBoxDatabase _db;

    public SongJobStore(JockeyBoxDatabase db) => _db = db;

    /// <summary>Insert a fresh <c>queued</c> job and return it.</summary>
    public SongJob Create(string trackKey)
    {
        if (string.IsNullOrWhiteSpace(trackKey))
            throw new ArgumentException("A track key is required.", nameof(trackKey));

        var now = DateTime.UtcNow;
        var job = new SongJob
        {
            Id = Guid.NewGuid().ToString("N"),
            TrackKey = trackKey.Trim(),
            State = "queued",
            Stage = "queued",
            Progress = 0,
            CreatedUtc = now,
            UpdatedUtc = now,
        };

        _db.WithWriter(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO song_jobs (
                    id, track_key, state, stage, progress, detail, error, artifacts,
                    created_utc, updated_utc)
                VALUES (
                    @id, @key, @state, @stage, @progress, NULL, NULL, NULL,
                    @created, @updated)
                """;
            cmd.Parameters.AddWithValue("@id", job.Id);
            cmd.Parameters.AddWithValue("@key", job.TrackKey);
            cmd.Parameters.AddWithValue("@state", job.State);
            cmd.Parameters.AddWithValue("@stage", job.Stage);
            cmd.Parameters.AddWithValue("@progress", job.Progress);
            cmd.Parameters.AddWithValue("@created", Iso(job.CreatedUtc));
            cmd.Parameters.AddWithValue("@updated", Iso(job.UpdatedUtc));
            cmd.ExecuteNonQuery();
        });

        return job;
    }

    /// <summary>
    /// Merge a patch into one row. Only supplied fields change; the row is read
    /// and written under the same writer so a concurrent update cannot interleave.
    /// </summary>
    public void Update(string id, SongJobPatch patch)
    {
        if (string.IsNullOrWhiteSpace(id)) return;

        _db.WithWriter(conn =>
        {
            var current = Read(conn, id);
            if (current is null) return;

            var state = patch.State ?? current.State;
            var stage = patch.Stage ?? current.Stage;
            var progress = patch.Progress ?? current.Progress;
            var detail = patch.Detail ?? current.Detail;
            var error = patch.ClearError ? null : patch.Error ?? current.Error;
            var artifacts = patch.Artifacts ?? current.Artifacts;

            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE song_jobs SET
                    state = @state, stage = @stage, progress = @progress,
                    detail = @detail, error = @error, artifacts = @artifacts,
                    updated_utc = @updated
                WHERE id = @id
                """;
            cmd.Parameters.AddWithValue("@state", state);
            cmd.Parameters.AddWithValue("@stage", stage);
            cmd.Parameters.AddWithValue("@progress", progress);
            cmd.Parameters.AddWithValue("@detail", (object?)detail ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@error", (object?)error ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@artifacts",
                artifacts is null ? DBNull.Value : JsonSerializer.Serialize(artifacts, JsonOptions));
            cmd.Parameters.AddWithValue("@updated", Iso(DateTime.UtcNow));
            cmd.Parameters.AddWithValue("@id", id);
            cmd.ExecuteNonQuery();
        });
    }

    /// <summary>One job, or null when the id is unknown.</summary>
    public SongJob? Get(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        return _db.Read(conn => Read(conn, id));
    }

    /// <summary>
    /// Rows that are not terminal (<c>queued</c>, <c>running</c>, <c>interrupted</c>),
    /// newest first. A finished job is history, not work.
    /// </summary>
    public IReadOnlyList<SongJob> ListActive()
    {
        return _db.Read(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, track_key, state, stage, progress, detail, error, artifacts,
                       created_utc, updated_utc
                FROM song_jobs
                WHERE state IN ('queued', 'running', 'interrupted')
                ORDER BY updated_utc DESC
                """;
            using var reader = cmd.ExecuteReader();
            var list = new List<SongJob>();
            while (reader.Read()) list.Add(Map(reader));
            return list;
        });
    }

    /// <summary>
    /// A <c>running</c> row found at boot cannot still be running: the process
    /// that owned it is gone. Turn it into <c>interrupted</c> so the runner may
    /// resume it from its checkpoint. Returns the number of rows moved.
    /// </summary>
    public int MarkInterrupted()
    {
        return _db.WithWriter(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE song_jobs SET
                    state = 'interrupted',
                    error = CASE WHEN error IS NULL OR error = '' THEN 'interrupted at boot' ELSE error END,
                    updated_utc = @updated
                WHERE state = 'running'
                """;
            cmd.Parameters.AddWithValue("@updated", Iso(DateTime.UtcNow));
            return cmd.ExecuteNonQuery();
        });
    }

    /// <summary>Remove one row. True when it existed.</summary>
    public bool Delete(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        return _db.WithWriter(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM song_jobs WHERE id = @id";
            cmd.Parameters.AddWithValue("@id", id);
            return cmd.ExecuteNonQuery() > 0;
        });
    }

    private static SongJob? Read(SqliteConnection conn, string id)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, track_key, state, stage, progress, detail, error, artifacts,
                   created_utc, updated_utc
            FROM song_jobs WHERE id = @id
            """;
        cmd.Parameters.AddWithValue("@id", id);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? Map(reader) : null;
    }

    private static SongJob Map(SqliteDataReader reader) => new()
    {
        Id = reader.GetString(0),
        TrackKey = reader.GetString(1),
        State = reader.GetString(2),
        Stage = reader.GetString(3),
        Progress = reader.GetInt32(4),
        Detail = reader.IsDBNull(5) ? null : reader.GetString(5),
        Error = reader.IsDBNull(6) ? null : reader.GetString(6),
        Artifacts = reader.IsDBNull(7) ? null : ParseArtifacts(reader.GetString(7)),
        CreatedUtc = ParseIso(reader.GetString(8)),
        UpdatedUtc = ParseIso(reader.GetString(9)),
    };

    private static SongJobArtifacts? ParseArtifacts(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<SongJobArtifacts>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Iso(DateTime value) =>
        value.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture);

    private static DateTime ParseIso(string value) =>
        DateTime.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed.ToUniversalTime()
            : DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc);
}

/// <summary>
/// A partial update for one song job; null fields are left untouched. Failure
/// sets <see cref="Error"/>; a retry passes <see cref="ClearError"/> so the old
/// reason does not linger on a job that is running again.
/// </summary>
public sealed record SongJobPatch
{
    public string? State { get; init; }
    public string? Stage { get; init; }
    public int? Progress { get; init; }
    public string? Detail { get; init; }
    public string? Error { get; init; }
    public bool ClearError { get; init; }
    public SongJobArtifacts? Artifacts { get; init; }
}
