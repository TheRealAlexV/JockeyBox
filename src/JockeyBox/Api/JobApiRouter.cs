using System;
using System.Text.Json;
using System.Text.Json.Serialization;
using JockeyBox.Jobs;

namespace JockeyBox.Api;

/// <summary>
/// The song-preparation surface of the loopback API: queue a track, watch the
/// active jobs, inspect one, cancel one. Same shape as <see cref="CueApiRouter"/>
/// so the listener treats every router alike: method + path + body in, status +
/// JSON out, never throwing.
///
/// <para><b>Token.</b> The listener already refuses a missing bearer token, but
/// the router repeats the check so it is safe to exercise (and test) without a
/// listener. An empty configured token means the loopback-only default, same as
/// the rest of the API.</para>
/// </summary>
public sealed class JobApiRouter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly SongJobService _jobs;
    private readonly string _token;

    public JobApiRouter(SongJobService jobs, string token)
    {
        _jobs = jobs;
        _token = token ?? string.Empty;
    }

    /// <summary>True for every path this router answers.</summary>
    public static bool Handles(string path) =>
        path.Equals("/jobs", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/jobs/", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Route one request. <paramref name="authorization"/> is the raw
    /// <c>Authorization</c> header; the listener has already validated it, and the
    /// router re-checks so a direct call cannot bypass it.
    /// </summary>
    public RouteOutcome Handle(string method, string path, string? body, string? authorization)
    {
        if (!Authorized(authorization))
            return new RouteOutcome(401, Error("unauthorized"));

        var segments = (path ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries);
        string verb = (method ?? "").ToUpperInvariant();

        try
        {
            // GET /jobs — the active work, newest first.
            if (segments.Length == 1 && Is(segments[0], "jobs") && verb == "GET")
                return new RouteOutcome(200, JsonSerializer.Serialize(_jobs.ListActive(), JsonOptions));

            // POST /jobs — queue one track.
            if (segments.Length == 1 && Is(segments[0], "jobs") && verb == "POST")
            {
                if (!TryTrackKey(body, out var trackKey, out var error))
                    return new RouteOutcome(400, Error(error));

                var id = _jobs.Enqueue(trackKey);
                var job = _jobs.Get(id);
                return new RouteOutcome(201, JsonSerializer.Serialize(job, JsonOptions));
            }

            // GET /jobs/{id} — one job.
            if (segments.Length == 2 && Is(segments[0], "jobs") && verb == "GET")
            {
                var job = _jobs.Get(segments[1]);
                return job is null
                    ? new RouteOutcome(404, Error($"unknown job '{segments[1]}'"))
                    : new RouteOutcome(200, JsonSerializer.Serialize(job, JsonOptions));
            }

            // POST /jobs/{id}/cancel — asked to stop.
            if (segments.Length == 3 && Is(segments[0], "jobs") && Is(segments[2], "cancel") && verb == "POST")
            {
                var job = _jobs.Get(segments[1]);
                if (job is null)
                    return new RouteOutcome(404, Error($"unknown job '{segments[1]}'"));

                var accepted = _jobs.Cancel(segments[1]);
                return new RouteOutcome(200, JsonSerializer.Serialize(
                    new { ok = accepted, id = segments[1], state = _jobs.Get(segments[1])?.State }, JsonOptions));
            }

            return new RouteOutcome(404, Error($"no route for {verb} {path}"));
        }
        catch (JsonException)
        {
            return new RouteOutcome(400, Error("request body is not valid JSON"));
        }
        catch (ArgumentException ex)
        {
            return new RouteOutcome(400, Error(ex.Message));
        }
    }

    private bool Authorized(string? authorization)
    {
        if (_token.Length == 0) return true;
        if (string.IsNullOrWhiteSpace(authorization)) return false;

        const string prefix = "Bearer ";
        return authorization.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && string.Equals(authorization[prefix.Length..].Trim(), _token, StringComparison.Ordinal);
    }

    private static bool TryTrackKey(string? body, out string trackKey, out string error)
    {
        trackKey = "";
        error = "";
        if (string.IsNullOrWhiteSpace(body))
        {
            error = "a JSON object with a trackKey is required";
            return false;
        }

        using var document = JsonDocument.Parse(body);
        if (document.RootElement.ValueKind != JsonValueKind.Object
            || !document.RootElement.TryGetProperty("trackKey", out var value)
            || value.ValueKind != JsonValueKind.String)
        {
            error = "trackKey must be a string";
            return false;
        }

        trackKey = value.GetString()?.Trim() ?? "";
        if (trackKey.Length == 0)
        {
            error = "trackKey must not be empty";
            return false;
        }
        return true;
    }

    private static bool Is(string segment, string expected) =>
        segment.Equals(expected, StringComparison.OrdinalIgnoreCase);

    private static string Error(string message) =>
        JsonSerializer.Serialize(new { error = message }, JsonOptions);
}
