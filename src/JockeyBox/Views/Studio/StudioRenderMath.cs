using System;
using System.Collections.Generic;

namespace JockeyBox.Views.Studio;

/// <summary>
/// The measurement a render reports: RMS of the gated mix and of the same mix
/// with the gate open, inside the gated ranges. <see cref="DeltaDb"/> is
/// negative when the gate removed energy; wave 0 measured 0.4–2.1 dB, which is
/// small on purpose — a vocal is a fraction of a full mix, so "vocals gone" is a
/// level move, not a silence.
/// </summary>
public readonly record struct RmsDelta(double GatedDb, double OpenDb, double DeltaDb, long Samples)
{
    public bool Measured => Samples > 0;

    /// <summary>The line the operator sees in the rendered result.</summary>
    public string Describe()
    {
        if (!Measured) return "RMS delta: no samples fell inside the gated ranges";
        return $"RMS delta inside gated ranges: {DeltaDb:0.0} dB " +
               $"(gated {GatedDb:0.0} dBFS vs open {OpenDb:0.0} dBFS)";
    }
}

/// <summary>
/// Arithmetic the Studio needs that never touches WPF or a device: the waveform
/// envelope drawn under the range marks, and the RMS delta of a gated render
/// against the same render with the gate open. Both take interleaved float blocks
/// exactly as <c>AudioEngine</c>'s bus capture hands them over.
/// </summary>
public static class StudioRenderMath
{
    /// <summary>
    /// One peak per bucket over an interleaved float block: the envelope the
    /// waveform strip draws. Empty audio gives an empty list, never a divide by
    /// zero.
    /// </summary>
    public static IReadOnlyList<float> Peaks(ReadOnlySpan<float> interleaved, int channels, int buckets)
    {
        if (channels < 1 || buckets < 1 || interleaved.Length < channels)
            return Array.Empty<float>();

        int frames = interleaved.Length / channels;
        var peaks = new float[buckets];
        for (int b = 0; b < buckets; b++)
        {
            int from = (int)((long)frames * b / buckets);
            int to = (int)((long)frames * (b + 1) / buckets);
            if (to <= from) to = Math.Min(frames, from + 1);

            float peak = 0;
            for (int f = from; f < to; f++)
            {
                for (int c = 0; c < channels; c++)
                {
                    float v = Math.Abs(interleaved[f * channels + c]);
                    if (v > peak) peak = v;
                }
            }

            peaks[b] = peak;
        }

        return peaks;
    }

    /// <summary>
    /// Peak-per-bucket over a whole interleaved buffer split into
    /// <paramref name="buckets"/> equal time slices.
    /// </summary>
    public static IReadOnlyList<float> Peaks(IReadOnlyList<float> interleaved, int channels, int buckets)
    {
        if (interleaved is null) return Array.Empty<float>();
        if (interleaved is float[] array) return Peaks(array.AsSpan(), channels, buckets);

        var copy = new float[interleaved.Count];
        for (int i = 0; i < copy.Length; i++) copy[i] = interleaved[i];
        return Peaks(copy.AsSpan(), channels, buckets);
    }

    /// <summary>
    /// RMS of <paramref name="samples"/> inside <paramref name="ranges"/>, in
    /// dBFS (channel-averaged power). Returns 0 with no samples: callers check
    /// <see cref="RmsDelta.Measured"/>.
    /// </summary>
    public static (double Db, long Count) Rms(float[] samples, int channels, int sampleRate,
                                              IReadOnlyList<(double Start, double End)> ranges)
    {
        if (samples is null || channels < 1 || sampleRate <= 0 || ranges is null || ranges.Count == 0)
            return (0, 0);

        int frames = samples.Length / channels;
        double power = 0;
        long counted = 0;

        foreach (var (start, end) in ranges)
        {
            int from = (int)Math.Clamp(start * sampleRate, 0, frames);
            int to = (int)Math.Clamp(end * sampleRate, 0, frames);
            if (to <= from) continue;

            for (int f = from; f < to; f++)
            {
                for (int c = 0; c < channels; c++)
                {
                    float v = samples[f * channels + c];
                    power += (double)v * v;
                }

                counted++;
            }
        }

        if (counted == 0) return (0, 0);

        double mean = power / (counted * channels);
        double db = mean > 0 ? 20 * Math.Log10(Math.Sqrt(mean)) : -120;
        return (db, counted * channels);
    }

    /// <summary>
    /// The gated-vs-open RMS delta inside the gated ranges. Both buffers must be
    /// the same render (same file, same length); only the gate differs.
    /// </summary>
    public static RmsDelta MeasureDelta(float[] gated, float[] open, int channels, int sampleRate,
                                        IReadOnlyList<(double Start, double End)> ranges)
    {
        var g = Rms(gated, channels, sampleRate, ranges);
        var o = Rms(open, channels, sampleRate, ranges);
        long samples = Math.Min(g.Count, o.Count);
        double delta = samples > 0 && o.Db > -120 && g.Db > -120 ? g.Db - o.Db : 0;
        return new RmsDelta(g.Db, o.Db, delta, samples);
    }

    /// <summary>
    /// Interleave two mono/stereo streams into one buffer of
    /// <paramref name="channels"/>, adding them. Used only by tests and fixtures
    /// that need the same layout the engine's bus capture produces.
    /// </summary>
    public static float[] Sum(float[] a, float[] b)
    {
        if (a is null) return b ?? Array.Empty<float>();
        if (b is null) return a;

        int length = Math.Min(a.Length, b.Length);
        var sum = new float[length];
        for (int i = 0; i < length; i++) sum[i] = a[i] + b[i];
        return sum;
    }
}
