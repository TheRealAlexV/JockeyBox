using System;
using System.Runtime.InteropServices;

namespace JockeyBox.Audio.Coach;

/// <summary>
/// The C ABI of <c>jbaec.dll</c>: WebRTC's AEC3 behind four calls. Kept in one
/// place so the render path never sees a marshalling detail and a missing DLL is
/// a plain <c>false</c>, not an exception on the audio thread.
///
/// <para><b>Shipping.</b> The DLL and its MinGW runtime dependencies are content
/// of the app (see <c>JockeyBox.csproj</c>) and stay loose next to the exe, the
/// same way libVLC does: P/Invoke resolves them from the application directory,
/// and the single-file publish is told not to fold them into the bundle.</para>
/// </summary>
internal static class AecNative
{
    private const string Dll = "jbaec.dll";

    /// <summary>
    /// The shipped <c>grad2-enr4</c> tuning, copied verbatim from
    /// <c>third_party/webrtc-aec/README.md</c>. Keys and values are the measured
    /// recommendation, not a retyped approximation: 21.4/23.5 dB single-talk and
    /// -1.4/-3.5 dB on the double-talk talker on real content.
    /// </summary>
    internal const string ChosenOptions =
        "suppressor.dominant_nearend_detection.enr_threshold=4;" +
        "suppressor.dominant_nearend_detection.snr_threshold=10;" +
        "suppressor.nearend_tuning.mask_lf.enr_transparent=2.0;" +
        "suppressor.nearend_tuning.mask_lf.enr_suppress=2.2;" +
        "suppressor.nearend_tuning.mask_hf.enr_transparent=1.0;" +
        "suppressor.nearend_tuning.mask_hf.enr_suppress=1.2";

    private static int _unavailable;
    private static Func<bool>? _availabilityOverride;

    /// <summary>Test seam: pretend the DLL is missing without touching the build.</summary>
    internal static Func<bool>? AvailabilityOverride
    {
        get => _availabilityOverride;
        set => _availabilityOverride = value;
    }

    /// <summary>
    /// True when the DLL and its imports can be loaded. Cached once unavailable:
    /// a missing deployment is not retried on every device open.
    /// </summary>
    internal static bool IsAvailable()
    {
        if (_availabilityOverride is { } probe) return probe();
        if (System.Threading.Volatile.Read(ref _unavailable) != 0) return false;
        try
        {
            if (!NativeLibrary.TryLoad(Dll, out IntPtr handle)) return MarkUnavailable();
            NativeLibrary.Free(handle);
            return true;
        }
        catch
        {
            return MarkUnavailable();
        }
    }

    private static bool MarkUnavailable()
    {
        System.Threading.Interlocked.Exchange(ref _unavailable, 1);
        return false;
    }

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr jbaec_create_ex(
        int sampleRate, int frameSize, [MarshalAs(UnmanagedType.LPUTF8Str)] string options);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void jbaec_set_far(IntPtr handle, float[] far);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void jbaec_process(IntPtr handle, float[] nearInOut);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void jbaec_destroy(IntPtr handle);

    /// <summary>Create one mono canceller, or zero on failure (never throws).</summary>
    internal static IntPtr Create(int sampleRate, int frameSize)
    {
        try
        {
            return jbaec_create_ex(sampleRate, frameSize, ChosenOptions);
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    internal static void SetFar(IntPtr handle, float[] far)
    {
        try { jbaec_set_far(handle, far); } catch { /* a dead handle must not take the block down */ }
    }

    internal static bool Process(IntPtr handle, float[] nearInOut)
    {
        try
        {
            jbaec_process(handle, nearInOut);
            return true;
        }
        catch
        {
            // A dead handle must not take the block down. Report the failure once so the
            // caller can bypass the stage and stop charging its 430-frame delay.
            return false;
        }
    }

    internal static void Destroy(IntPtr handle)
    {
        try { jbaec_destroy(handle); } catch { /* best effort */ }
    }
}
