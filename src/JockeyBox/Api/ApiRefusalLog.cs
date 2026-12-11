using System;
using System.Collections.Generic;
using System.Text;

namespace JockeyBox.Api;

/// <summary>
/// One refused request, as the listener saw it. <see cref="Client"/> is the
/// address alone (the counting key must survive a new source port on every
/// poll); <see cref="Remote"/> carries the port for the first, immediate line.
/// </summary>
public readonly record struct ApiRefusal(
    string Method,
    string Path,
    int Status,
    string Reason,
    string Client,
    string Remote,
    string? Agent);

/// <summary>
/// Rate-limits the listener's refusal log, per caller, per window.
///
/// <para><b>Why.</b> A client with a wrong (or absent) token polls forever, and
/// one log line per poll buried 2,900 real lines under one misconfiguration. The
/// first refusal is still logged immediately - a genuine "wrong token" must be
/// visible at once - and the rest of the window collapse into a single counted
/// line ("x890 in 5 min") when the window closes, so the size of the problem is
/// still reported without the volume.</para>
///
/// <para>Time is passed in instead of read from the clock so the window boundary
/// is testable without sleeping.</para>
///
/// <para><b>What the key is.</b> Client + agent + method + status, never the path:
/// a client that varies its request path would otherwise mint a fresh bucket and an
/// immediate line per request. The bucket count is capped as well, overflow merged
/// into one <c>other</c> bucket that still counts, so a caller varying the agent
/// cannot grow the dictionary without bound inside a window.</para>
/// </summary>
public sealed class ApiRefusalLog
{
    public static readonly TimeSpan DefaultWindow = TimeSpan.FromMinutes(5);

    private sealed class Bucket
    {
        public DateTime Start;
        public int Count;
    }

    private const int MaxBuckets = 256;
    private const string OverflowKey = "other";

    private readonly object _gate = new();
    private readonly Dictionary<string, Bucket> _buckets = new(StringComparer.Ordinal);

    public ApiRefusalLog(TimeSpan? window = null)
    {
        Window = window is { } w && w > TimeSpan.Zero ? w : DefaultWindow;
    }

    public TimeSpan Window { get; }

    /// <summary>
    /// Lines to write for this refusal: the first one of a window immediately,
    /// nothing for the rest, and one counted summary when a window rolls over.
    /// </summary>
    public IReadOnlyList<string> Record(ApiRefusal refusal, DateTime now)
    {
        string key = Key(refusal);
        lock (_gate)
        {
            // A client that varies the path or the agent must not mint buckets without
            // bound: past the cap every unknown caller shares one counted bucket.
            if (!_buckets.ContainsKey(key)
                && (_buckets.Count >= MaxBuckets
                    || (_buckets.Count >= MaxBuckets - 1 && !_buckets.ContainsKey(OverflowKey))))
                key = OverflowKey;

            var lines = new List<string>(2);
            Bucket? bucket = _buckets.TryGetValue(key, out var existing) ? existing : null;

            if (bucket != null && now - bucket.Start >= Window)
            {
                if (bucket.Count > 1) lines.Add(Summary(key, bucket.Count));
                bucket = null;
            }

            if (bucket == null)
            {
                _buckets[key] = new Bucket { Start = now, Count = 1 };
                lines.Add(First(refusal));
            }
            else
            {
                bucket.Count++;
            }

            return lines;
        }
    }

    /// <summary>
    /// Counted summaries for every window that has run out, so a caller that
    /// stops polling still gets its last count reported.
    /// </summary>
    public IReadOnlyList<string> Flush(DateTime now)
    {
        lock (_gate)
        {
            List<string>? lines = null;
            List<string>? expired = null;
            foreach (var pair in _buckets)
            {
                if (now - pair.Value.Start < Window) continue;
                expired ??= new List<string>();
                expired.Add(pair.Key);
                if (pair.Value.Count > 1)
                {
                    lines ??= new List<string>();
                    lines.Add(Summary(pair.Key, pair.Value.Count));
                }
            }

            if (expired != null)
                foreach (string key in expired) _buckets.Remove(key);

            return lines ?? (IReadOnlyList<string>)Array.Empty<string>();
        }
    }

    /// <summary>Buckets currently held; the cap keeps this bounded.</summary>
    internal int BucketCount
    {
        get { lock (_gate) return _buckets.Count; }
    }

    private static string Key(ApiRefusal r) =>
        $"{Clean(r.Client, 60)}\n{Clean(r.Agent, 40)}\n{Clean(r.Method, 12)} ({r.Status})";

    private static string First(ApiRefusal r) =>
        $"local api: refused {Clean(r.Method, 12)} {Clean(r.Path, 80)} ({r.Status}): "
        + $"{Clean(r.Reason, 80)} from {Clean(r.Remote, 60)} ua=\"{Clean(r.Agent, 40)}\"";

    private string Summary(string key, int count)
    {
        if (key == OverflowKey)
            return $"local api: refused other requests x{count} in {Describe(Window)}";

        // Keys are "<client>\n<agent>\n<method> <status>"; the caller's own
        // strings were cleaned when the key was built, so this is log-safe.
        string[] parts = key.Split('\n');
        string client = parts.Length > 0 ? parts[0] : "?";
        string agent = parts.Length > 1 ? parts[1] : "-";
        string request = parts.Length > 2 ? parts[2] : "?";
        return $"local api: refused {request} x{count} in {Describe(Window)} from {client} ua=\"{agent}\"";
    }

    private static string Describe(TimeSpan window) =>
        window.TotalMinutes >= 1 && window.TotalMinutes % 1 == 0
            ? $"{(int)window.TotalMinutes} min"
            : $"{(int)window.TotalSeconds}s";

    /// <summary>
    /// Client-controlled text (path, user agent) must not break the line or
    /// inflate it: control characters become spaces and the tail is cut.
    /// </summary>
    internal static string Clean(string? value, int max)
    {
        if (string.IsNullOrEmpty(value)) return "-";
        var builder = new StringBuilder(Math.Min(value.Length, max));
        foreach (char c in value)
        {
            if (builder.Length >= max) break;
            builder.Append(char.IsControl(c) ? ' ' : c);
        }
        return builder.Length == 0 ? "-" : builder.ToString();
    }
}
