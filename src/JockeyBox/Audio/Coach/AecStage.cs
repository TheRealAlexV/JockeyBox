using System;
using System.Threading;
using JockeyBox.Tools;

namespace JockeyBox.Audio.Coach;

/// <summary>
/// Echo cancellation for one microphone, before the channel strip: the echo has
/// to be gone before denoise, gate and compression decide what the room sounds
/// like.
///
/// <para><b>One canceller per channel.</b> <c>jbaec_process</c> is mono; a stereo
/// mic is two independent cancellers fed from the matching reference channel.
/// The alternative - downmix, cancel, duplicate - would destroy a stereo image
/// that the strip chain preserves.</para>
///
/// <para><b>Bypass is honest.</b> A missing DLL, a rejected config, or a block
/// that is not 48 kHz / 480 frames leaves the block exactly as it arrived and
/// logs once. It never resamples, never zeros, never runs a mismatched frame
/// through a stale handle.</para>
///
/// <para><b>The 430-frame output delay is real.</b> WebRTC AEC3 returns its
/// capture delayed by 430 samples at 48 kHz (8.96 ms), measured on this DLL with
/// a click train and an impulse after warm-up: a click at frame N comes back at
/// N + 430. The delay is reported through <see cref="LatencyFrames"/> so the
/// mixer's ledger can pad the microphones that do not pay it. See
/// <c>AecStageTests</c>.</para>
///
/// <para><b>Threading.</b> <see cref="SetEnabled"/> runs on the settings thread
/// and may create/destroy a handle; <see cref="Process"/> runs on the render
/// thread and uses <see cref="Monitor.TryEnter(object)"/> so it never waits for
/// the settings thread. A toggle can cost at most one bypassed block.</para>
/// </summary>
public sealed class AecStage : IDisposable
{
    /// <summary>
    /// Output delay of the DLL at 48 kHz, in frames. Measured (not assumed): a
    /// click at sample N leaves <c>jbaec_process</c> at N + 430 with the shipped
    /// config and with silence on the far end, so it is the near path's own
    /// delay, not an alignment artefact of the harness.
    /// </summary>
    public const int LatencyFrames = 430;

    /// <summary>
    /// A desk monitor is under two metres from the talker; 5 ms is a generous
    /// acoustic estimate. The AEC's own delay estimator absorbs the remainder,
    /// and the reference read is never allowed below one block regardless.
    /// </summary>
    public const int AcousticEstimateFrames = 240;

    private const int RequiredSampleRate = 48_000;
    private const int RequiredFrameSize = 480;

    private readonly object _gate = new();
    private readonly string _label;
    private readonly AecReference _reference;
    private readonly int _blockFrames;
    private readonly int _channels;
    private int _lookbackFrames;
    private readonly float[] _far;
    private readonly float[][] _mono;
    private readonly float[][] _farMono;

    private IntPtr[]? _handles;
    private volatile bool _enabled;
    private int _faultLogged;
    private string? _fault;
    private bool _disposed;

    /// <param name="label">Device name or id, for the one honest log line.</param>
    /// <param name="reference">The program reference published by the engine.</param>
    /// <param name="deviceLatencyFrames">
    /// What the capture device itself adds before the stage sees a sample
    /// (ASIO reports it; WASAPI is 0). The far read is
    /// <c>max(480, this + <see cref="AcousticEstimateFrames"/>)</c>.
    /// </param>
    public AecStage(string label, AecReference reference, int deviceLatencyFrames)
    {
        ArgumentNullException.ThrowIfNull(reference);
        _label = string.IsNullOrWhiteSpace(label) ? "microphone" : label;
        _reference = reference;
        _blockFrames = reference.BlockFrames;
        _channels = reference.Channels;

        int requested = Math.Max(0, deviceLatencyFrames) + AcousticEstimateFrames;
        _lookbackFrames = Math.Max(reference.BlockFrames, requested);

        _far = new float[_blockFrames * _channels];
        _mono = new float[_channels][];
        _farMono = new float[_channels][];
        for (int c = 0; c < _channels; c++)
        {
            _mono[c] = new float[_blockFrames];
            _farMono[c] = new float[_blockFrames];
        }
    }

    /// <summary>True only when a handle exists and the last block was processed.</summary>
    public bool Enabled => _enabled;

    /// <summary>True when the stage is on but cannot run; <see cref="Fault"/> says why.</summary>
    public bool Faulted => _fault != null;

    /// <summary>The one-line reason the stage bypasses, or null.</summary>
    public string? Fault => _fault;

    /// <summary>The far-end read distance this stage uses, in frames.</summary>
    public int LookbackFrames => _lookbackFrames;

    /// <summary>
    /// Retunes the far read when the capture device reports a different latency, such as an
    /// ASIO interface reopened with a new buffer. The constructor fixes the lookback, so
    /// without this a reopen keeps the old distance and the canceller works against the wrong
    /// far frame for the rest of its life. Runs on the route/settings thread; takes the same
    /// gate as <see cref="Process"/>, which reads the field under it.
    /// </summary>
    public void UpdateDeviceLatency(int deviceLatencyFrames)
    {
        lock (_gate)
        {
            if (_disposed) return;
            int requested = Math.Max(0, deviceLatencyFrames) + AcousticEstimateFrames;
            _lookbackFrames = Math.Max(_reference.BlockFrames, requested);
        }
    }

    /// <summary>
    /// Turn the canceller on or off. Creating handles happens here, on the
    /// settings thread, so a successful enable leaves the render path allocation
    /// free. A failed enable leaves the stage bypassed and logs once.
    /// </summary>
    public void SetEnabled(bool enabled)
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (enabled == _enabled && enabled == (_handles != null)) return;

            if (enabled)
            {
                if (_handles == null && !TryCreateHandles()) enabled = false;
            }
            else
            {
                DestroyHandles();
            }

            _enabled = enabled;
        }
    }

    /// <summary>
    /// Cancel echo in one interleaved mic block, in place. Render thread only.
    /// Returns without touching the block when disabled, faulted, or the history
    /// does not cover the requested far read yet.
    /// </summary>
    public void Process(float[] buffer, int offset, int channels, int frames)
    {
        if (!_enabled) return;

        if (frames != _blockFrames || channels != _channels)
        {
            Fail($"block is {frames} frames x {channels} channels, the canceller needs " +
                  $"{_blockFrames} x {_channels}; bypassed");
            return;
        }

        if (!Monitor.TryEnter(_gate)) return;
        try
        {
            IntPtr[]? handles = _handles;
            if (!_enabled || handles == null) return;

            // Not ready is normal for the first look-back of a stream: bypass this
            // block rather than feed the canceller silence or a partial far end.
            if (!_reference.TryRead(_lookbackFrames, _far)) return;

            for (int c = 0; c < _channels; c++)
            {
                float[] mic = _mono[c];
                float[] far = _farMono[c];
                for (int i = 0; i < frames; i++)
                {
                    int src = offset + i * _channels + c;
                    mic[i] = buffer[src];
                    far[i] = _far[i * _channels + c];
                }

                AecNative.SetFar(handles[c], far);
                if (!AecNative.Process(handles[c], mic))
                {
                    // The native call threw: stop charging the 430-frame delay and say why
                    // once, rather than silently bypassing for the rest of the session.
                    Fail("jbaec_process threw; canceller bypassed");
                    return;
                }

                for (int i = 0; i < frames; i++)
                    buffer[offset + i * _channels + c] = mic[i];
            }
        }
        finally
        {
            Monitor.Exit(_gate);
        }
    }

    private bool TryCreateHandles()
    {
        if (_reference.SampleRate != RequiredSampleRate || _blockFrames != RequiredFrameSize)
        {
            Fail($"engine is {_reference.SampleRate} Hz / {_blockFrames} frames, the canceller " +
                  $"needs {RequiredSampleRate} Hz / {RequiredFrameSize} frames; bypassed");
            return false;
        }

        if (!AecNative.IsAvailable())
        {
            Fail("jbaec.dll is missing or one of its runtime DLLs could not be loaded; bypassed");
            return false;
        }

        var handles = new IntPtr[_channels];
        for (int c = 0; c < _channels; c++)
        {
            handles[c] = AecNative.Create(_reference.SampleRate, _blockFrames);
            if (handles[c] == IntPtr.Zero)
            {
                for (int i = 0; i < c; i++) AecNative.Destroy(handles[i]);
                Fail("jbaec_create_ex returned null (the shipped config was rejected); bypassed");
                return false;
            }
        }

        _handles = handles;
        _fault = null;
        return true;
    }

    private void DestroyHandles()
    {
        IntPtr[]? handles = _handles;
        _handles = null;
        if (handles == null) return;
        for (int c = 0; c < handles.Length; c++)
        {
            if (handles[c] != IntPtr.Zero) AecNative.Destroy(handles[c]);
        }
    }

    private void Fail(string reason)
    {
        _fault = reason;
        _enabled = false;
        if (Interlocked.Exchange(ref _faultLogged, 1) == 0)
            Log.Warn($"aec: '{_label}' {reason}");
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _enabled = false;
            DestroyHandles();
        }
    }
}
