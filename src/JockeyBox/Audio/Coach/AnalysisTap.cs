using System;
using JockeyBox.Dsp.Analysis;

namespace JockeyBox.Audio.Coach;

/// <summary>
/// The render-thread side of the Mic Coach: it hands the post-chain block to a
/// <see cref="StripAnalysis"/> without copying, blocking, or allocating, and leaves the block
/// the sends receive untouched.
/// <para>
/// <b>Threading.</b> <see cref="Capture"/> runs on the render thread and only copies the block
/// into <see cref="StripAnalysis"/>'s hand-off ring, which the audio thread owns. It takes no
/// lock and never runs the meters. A dedicated analysis thread drains the ring and publishes the
/// snapshot; readers use <see cref="TryRead"/> from another thread and never block the audio
/// thread.
/// </para>
/// </summary>
public sealed class AnalysisTap
{
    private readonly StripAnalysis _analysis;

    internal AnalysisTap(StripAnalysis analysis) => _analysis = analysis;

    /// <summary>The per-strip state this tap feeds.</summary>
    public StripAnalysis Analysis => _analysis;

    /// <summary>Copies one interleaved block into the analysis ring. Render thread only; allocation-free.</summary>
    public void Capture(ReadOnlySpan<float> interleaved, int channels) =>
        _analysis.Write(interleaved, channels);

    /// <summary>Copies the latest published snapshot; safe from any thread.</summary>
    public bool TryRead(out AnalysisSnapshot snapshot) => _analysis.TryRead(out snapshot);
}
