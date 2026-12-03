using System;
using System.Threading;

namespace JockeyBox.Audio.Coach;

/// <summary>
/// The far-end reference an echo canceller subtracts from a microphone: the
/// history of what the program output is actually sending to the speakers.
///
/// <para><b>What it carries.</b> The sum of the program buses <i>after</i> their
/// output delay — deck A + deck B + the soundboard bus. Microphones are never in
/// it, so a mic can never be subtracted from itself. A bus that is not routed
/// contributes silence, so one sum is correct for every routing.</para>
///
/// <para><b>The ordering floor, and why it is correct.</b> The engine renders the
/// microphones (<c>Mics.Render</c>) <i>before</i> it computes the program mix for
/// the same block, so at the instant a device reads its reference the newest
/// publish is the <i>previous</i> block. <see cref="TryRead"/> therefore measures
/// its look-back from the current block boundary and refuses any look-back shorter
/// than one block: the block being rendered does not exist in the ring yet. That
/// costs a fixed floor of <c>BlockFrames</c> — 480 frames / 10.00 ms at 48 kHz —
/// and it is the correct delay, not a workaround: by the time the mic captures
/// room sound, the speaker has already played completed blocks, and the
/// device-plus-acoustic path is longer than one block (the AEC's own output
/// latency alone is 430 samples / 8.96 ms). A caller whose measured path is under
/// one block asks for one block, the freshest alignment the canceller can use; a
/// shorter request is refused rather than answered with silence or stale samples,
/// and AEC3's delay estimator absorbs the remainder.</para>
///
/// <para><b>Threading.</b> One writer (the render thread, <see cref="Publish"/>
/// once per block) and one logical reader (the echo canceller, which runs on the
/// same render thread and therefore never overlaps the write). No locks, no
/// allocation after construction; the render thread never waits. A reader on
/// another thread is safe as long as it looks back at least one block, because
/// that region is not the one the writer is about to overwrite until the whole
/// ring wraps.</para>
/// </summary>
public sealed class AecReference
{
    private readonly float[] _ring;
    private readonly int _channels;
    private readonly int _blockFrames;
    private readonly int _capacityFrames;

    /// <summary>Frames published, monotonic. Only the render thread advances it.</summary>
    private long _written;

    /// <param name="sampleRate">Engine rate; only reported, the ring itself is frame based.</param>
    /// <param name="channels">Interleaved channel count of the program.</param>
    /// <param name="blockFrames">Frames per published block (the engine's block).</param>
    public AecReference(int sampleRate, int channels, int blockFrames)
        : this(sampleRate, channels, blockFrames,
            capacityFrames: Math.Max(blockFrames, sampleRate * 2))
    {
    }

    /// <param name="capacityFrames">
    /// History depth. Must hold at least one block; the default constructor keeps two
    /// seconds so any plausible room and device latency fits.
    /// </param>
    public AecReference(int sampleRate, int channels, int blockFrames, int capacityFrames)
    {
        if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        if (channels <= 0) throw new ArgumentOutOfRangeException(nameof(channels));
        if (blockFrames <= 0) throw new ArgumentOutOfRangeException(nameof(blockFrames));
        if (capacityFrames < blockFrames) throw new ArgumentOutOfRangeException(nameof(capacityFrames));

        long samples = (long)capacityFrames * channels;
        if (samples > Array.MaxLength)
            throw new ArgumentOutOfRangeException(nameof(capacityFrames));

        SampleRate = sampleRate;
        _channels = channels;
        _blockFrames = blockFrames;
        _capacityFrames = capacityFrames;
        _ring = new float[samples];
    }

    public int SampleRate { get; }

    public int Channels => _channels;

    public int BlockFrames => _blockFrames;

    public int CapacityFrames => _capacityFrames;

    /// <summary>Frames published since construction. Safe from any thread.</summary>
    public long PublishedFrames => Volatile.Read(ref _written);

    /// <summary>
    /// Append one interleaved program block. Render thread only, once per block,
    /// allocation-free.
    /// </summary>
    public void Publish(ReadOnlySpan<float> interleaved)
    {
        int samples = _blockFrames * _channels;
        if (interleaved.Length < samples)
            throw new ArgumentException($"expected at least {samples} samples", nameof(interleaved));

        long written = _written;
        int start = (int)(written % _capacityFrames);
        int first = Math.Min(samples, (_capacityFrames - start) * _channels);
        interleaved[..first].CopyTo(_ring.AsSpan(start * _channels));
        if (first < samples)
            interleaved.Slice(first, samples - first).CopyTo(_ring);

        // Publish the samples before the count: a reader that sees the new count
        // knows the block behind it is complete.
        Volatile.Write(ref _written, written + _blockFrames);
    }

    /// <summary>
    /// Copy the program block a device heard <paramref name="lookbackFrames"/> before
    /// the current block boundary into <paramref name="destination"/>.
    ///
    /// <para>For a mic block that starts at engine frame <c>W</c>, sample
    /// <c>j</c> of the result is <c>program[W + j - lookbackFrames]</c>. Pass the
    /// device's round-trip delay (its latency ledger plus the acoustic path) to get
    /// a reference aligned with the mic signal the canceller is holding.</para>
    ///
    /// <para><b>Not ready</b> is reported, never faked: returns <c>false</c> and
    /// clears <paramref name="destination"/> when the history does not cover the
    /// request yet (never published, fewer than one block, or looking back past the
    /// ring). With no strips and no publication a read is silent and <c>false</c>,
    /// never an exception or uninitialised samples.</para>
    /// </summary>
    public bool TryRead(int lookbackFrames, Span<float> destination)
    {
        int samples = _blockFrames * _channels;
        if (destination.Length < samples)
            throw new ArgumentException($"expected at least {samples} samples", nameof(destination));

        long written = Volatile.Read(ref _written);

        // Two bounds, both load-bearing:
        //  - lookback >= one block: the current block is not in the ring yet, and a
        //    shorter look-back would reach past the newest published sample.
        //  - lookback <= min(written, capacity): the oldest requested frame must
        //    still be retained.
        if (lookbackFrames < _blockFrames ||
            lookbackFrames > written ||
            lookbackFrames > _capacityFrames)
        {
            destination[..samples].Clear();
            return false;
        }

        int start = (int)((written - lookbackFrames) % _capacityFrames);
        int first = Math.Min(samples, (_capacityFrames - start) * _channels);
        _ring.AsSpan(start * _channels, first).CopyTo(destination);
        if (first < samples)
            _ring.AsSpan(0, samples - first).CopyTo(destination[first..]);

        return true;
    }
}
