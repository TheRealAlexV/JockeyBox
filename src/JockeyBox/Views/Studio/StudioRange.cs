using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;

namespace JockeyBox.Views.Studio;

/// <summary>Which end of a marked range an edit moves.</summary>
public enum StudioRangeEdge
{
    Start,
    End,
}

/// <summary>
/// One marked time range in the Karaoke Track Studio. An enabled range is a
/// stretch of the vocal stem the render mutes ("the gate"); a disabled range is
/// kept on the list so an operator can switch it back on without redrawing it.
///
/// <para><see cref="Note"/> is how a snap is made visible: a boundary that moved
/// to a low-energy point says so on the row, instead of silently landing a
/// fraction of a second away from where the pointer let go.</para>
/// </summary>
public sealed partial class StudioRangeItem : ObservableObject
{
    /// <summary>Shortest range the gate can fade without eating itself (5 ms ramp each side).</summary>
    public const double MinSeconds = 0.05;

    [ObservableProperty]
    private double _startSeconds;

    [ObservableProperty]
    private double _endSeconds;

    [ObservableProperty]
    private bool _enabled = true;

    [ObservableProperty]
    private string _note = "";

    public StudioRangeItem(double startSeconds, double endSeconds, bool enabled = true)
    {
        _startSeconds = Math.Max(0, Math.Min(startSeconds, endSeconds));
        _endSeconds = Math.Max(0, Math.Max(startSeconds, endSeconds));
        _enabled = enabled;
    }

    public double DurationSeconds => Math.Max(0, EndSeconds - StartSeconds);

    public string SpanText =>
        $"{Clock(StartSeconds)} – {Clock(EndSeconds)}  ({DurationSeconds:0.00} s)";

    public string StateText => Enabled ? "ON" : "off";

    public StudioRangeItem Clone() => new(StartSeconds, EndSeconds, Enabled) { Note = Note };

    partial void OnStartSecondsChanged(double value) => RaiseSpanChanged();

    partial void OnEndSecondsChanged(double value) => RaiseSpanChanged();

    partial void OnEnabledChanged(bool value) => OnPropertyChanged(nameof(StateText));

    private void RaiseSpanChanged()
    {
        OnPropertyChanged(nameof(DurationSeconds));
        OnPropertyChanged(nameof(SpanText));
    }

    private static string Clock(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return t.TotalHours >= 1
            ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}.{t.Milliseconds / 10:00}"
            : $"{t.Minutes}:{t.Seconds:00}.{t.Milliseconds / 10:00}";
    }
}

/// <summary>A boundary that snapped to a low-energy point, and where it was before.</summary>
public readonly record struct SnapResult(double Seconds, bool Snapped, double From);

/// <summary>
/// The arithmetic behind the Studio's range list, free of WPF so it can be tested:
/// normalising the ranges into a gate, nudging a boundary, snapping a boundary to
/// a quiet point, and the versioned <c>settings_json</c> the render records.
/// </summary>
public static class StudioRanges
{
    /// <summary>Version tag written into <c>settings_json</c>; bumped only when the shape changes.</summary>
    public const int SettingsVersion = 1;

    /// <summary>
    /// How far a boundary may snap. A quarter second is the shortest sung word a
    /// karaoke cut should land inside; anything further would feel like the mark
    /// moved on its own.
    /// </summary>
    public const double SnapToleranceSeconds = 0.25;

    /// <summary>
    /// The gate: enabled ranges, sorted and merged, as media seconds. Disabled
    /// ranges are not part of it. Empty means "gate open everywhere".
    /// </summary>
    public static IReadOnlyList<(double Start, double End)> Gate(IEnumerable<StudioRangeItem>? ranges)
    {
        if (ranges is null) return Array.Empty<(double, double)>();

        var sorted = ranges
            .Where(r => r.Enabled && r.DurationSeconds > 0.001)
            .Select(r => (Start: Math.Max(0, Math.Min(r.StartSeconds, r.EndSeconds)),
                          End: Math.Max(r.StartSeconds, r.EndSeconds)))
            .Where(r => r.End - r.Start > 0.001)
            .OrderBy(r => r.Start)
            .ToList();

        var merged = new List<(double Start, double End)>(sorted.Count);
        foreach (var range in sorted)
        {
            if (merged.Count == 0)
            {
                merged.Add(range);
                continue;
            }

            var last = merged[^1];
            if (range.Start <= last.End)
            {
                merged[^1] = (last.Start, Math.Max(last.End, range.End));
            }
            else
            {
                merged.Add(range);
            }
        }

        return merged;
    }

    /// <summary>
    /// Move one boundary by <paramref name="deltaSeconds"/>, clamped inside the
    /// track and never closer than <see cref="StudioRangeItem.MinSeconds"/> to the
    /// other end. Returns the actually-applied delta so a caller can tell a clamp
    /// from a real move.
    /// </summary>
    public static double Nudge(StudioRangeItem range, StudioRangeEdge edge, double deltaSeconds, double durationSeconds)
    {
        if (range is null || deltaSeconds == 0) return 0;

        double limit = durationSeconds > 0 ? durationSeconds : double.MaxValue;
        double before = edge == StudioRangeEdge.Start ? range.StartSeconds : range.EndSeconds;

        if (edge == StudioRangeEdge.Start)
        {
            double start = Math.Clamp(before + deltaSeconds, 0, Math.Max(0, range.EndSeconds - StudioRangeItem.MinSeconds));
            range.StartSeconds = start;
            return start - before;
        }

        double end = Math.Clamp(before + deltaSeconds, Math.Min(limit, range.StartSeconds + StudioRangeItem.MinSeconds), limit);
        range.EndSeconds = end;
        return end - before;
    }

    /// <summary>
    /// Snap a boundary to the quietest point within
    /// <see cref="SnapToleranceSeconds"/> of it. Nothing moves when no bucket in
    /// range is quieter than the boundary itself; the result always says whether
    /// it moved.
    /// </summary>
    public static SnapResult SnapToLowEnergy(
        IReadOnlyList<float> peaks,
        double seconds,
        double durationSeconds,
        double toleranceSeconds = SnapToleranceSeconds)
    {
        if (peaks is null || peaks.Count == 0 || durationSeconds <= 0 || toleranceSeconds <= 0)
            return new SnapResult(seconds, false, seconds);

        double bucket = durationSeconds / peaks.Count;
        if (bucket <= 0 || double.IsNaN(bucket) || double.IsInfinity(bucket))
            return new SnapResult(seconds, false, seconds);

        int centre = (int)Math.Clamp(seconds / bucket, 0, peaks.Count - 1);
        int reach = (int)Math.Ceiling(toleranceSeconds / bucket);

        float floor = peaks[centre];
        int best = -1;
        for (int i = Math.Max(0, centre - reach); i <= Math.Min(peaks.Count - 1, centre + reach); i++)
        {
            if (Math.Abs(i - centre) * bucket > toleranceSeconds) continue;
            if (peaks[i] < floor || best < 0)
            {
                floor = peaks[i];
                best = i;
            }
        }

        if (best < 0 || best == centre) return new SnapResult(seconds, false, seconds);

        double snapped = Math.Clamp((best + 0.5) * bucket, 0, durationSeconds);
        return new SnapResult(snapped, true, seconds);
    }

    /// <summary>
    /// <c>settings_json</c> for a render: the exact ranges and their on/off state,
    /// plus the version, so a later reader can still tell what produced the file.
    /// </summary>
    public static string ToSettingsJson(IEnumerable<StudioRangeItem>? ranges,
        (string Backing, string Vocals)? sourceHashes = null)
    {
        var payload = new SettingsPayload(
            SettingsVersion,
            (ranges ?? Enumerable.Empty<StudioRangeItem>())
                .Where(r => r.DurationSeconds > 0.001)
                .OrderBy(r => r.StartSeconds)
                .Select(r => new RangePayload(Round(r.StartSeconds), Round(r.EndSeconds), r.Enabled))
                .ToList(),
            sourceHashes is { } hashes
                ? new SourceHashesPayload(hashes.Backing, hashes.Vocals)
                : null);

        return JsonSerializer.Serialize(payload);
    }

    /// <summary>Read a <c>settings_json</c> written by <see cref="ToSettingsJson"/>; unknown shapes give an empty list.</summary>
    public static IReadOnlyList<StudioRangeItem> FromSettingsJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Array.Empty<StudioRangeItem>();

        try
        {
            var payload = JsonSerializer.Deserialize<SettingsPayload>(json);
            if (payload is null) return Array.Empty<StudioRangeItem>();

            // A shape written by a newer build may mean something different; do
            // not silently reinterpret it as this version's ranges.
            if (payload.Version > SettingsVersion)
                throw new NotSupportedException(
                    $"settings_json version {payload.Version} is newer than {SettingsVersion}; this build cannot read it.");

            if (payload.Ranges is null) return Array.Empty<StudioRangeItem>();

            return payload.Ranges
                .Where(r => r.End > r.Start)
                .Select(r => new StudioRangeItem(r.Start, r.End, r.Enabled))
                .ToList();
        }
        catch (JsonException)
        {
            return Array.Empty<StudioRangeItem>();
        }
    }

    /// <summary>The operator-facing summary written into the rendered result.</summary>
    public static string Describe(IEnumerable<StudioRangeItem>? ranges)
    {
        var on = (ranges ?? Enumerable.Empty<StudioRangeItem>()).Count(r => r.Enabled);
        var all = (ranges ?? Enumerable.Empty<StudioRangeItem>()).Count();
        return all == 0 ? "no ranges marked" : $"{on} of {all} range(s) gated";
    }

    private static double Round(double seconds) =>
        Math.Round(Math.Max(0, seconds), 3, MidpointRounding.AwayFromZero);

    private sealed record SettingsPayload(int Version, List<RangePayload> Ranges,
        SourceHashesPayload? SourceHashes = null);

    private sealed record RangePayload(double Start, double End, bool Enabled);

    /// <summary>sha256 of each source stem, taken before the render runs.</summary>
    private sealed record SourceHashesPayload(string Backing, string Vocals);

    internal static string FormatSeconds(double seconds) =>
        Math.Max(0, seconds).ToString("0.###", CultureInfo.InvariantCulture);
}
