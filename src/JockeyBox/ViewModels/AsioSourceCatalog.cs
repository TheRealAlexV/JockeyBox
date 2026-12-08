using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using JockeyBox.Audio.Endpoints;
using JockeyBox.Tools;
using NAudio.Wave;

namespace JockeyBox.ViewModels;

/// <summary>What a driver answered when the picker asked about it.</summary>
public enum AsioDriverState
{
    /// <summary>Opened or joined: the channel count and names below are the driver's own.</summary>
    Ready,

    /// <summary>
    /// Could not be opened because ASIO is single-client and another client holds it. Reached
    /// only for a genuine <c>DRVERR_DEVICE_ALREADY_OPEN</c> / "already open" from the driver
    /// (<c>AsioDriverRegistry.IsDeviceAlreadyOpen</c>); every other failure is <see cref="Failed"/>.
    /// </summary>
    InUse,

    /// <summary>
    /// The probe could not open the driver for any other reason: a missing DLL,
    /// <c>ASE_NotPresent</c>, <c>ASE_HWMalfunction</c>, a 32-bit-only registration under a
    /// 64-bit host, a COM apartment mismatch, and so on. <see cref="AsioDriverInfo.Detail"/>
    /// carries the driver's own message and the exception is logged at WARN.
    /// </summary>
    Failed,

    /// <summary>Present in the registry but it reports nothing usable (0 inputs).</summary>
    Unavailable,
}

/// <summary>
/// One ASIO driver as the source picker needs it: how many inputs it reports, what it calls
/// them, and whether it could be read at all.
///
/// <para>Channel names come from the driver (<see cref="AsioOut.AsioInputChannelName"/>), so a
/// 4i4 that reports six inputs reads as "Input 1"…"Input 4", "Loopback 1", "Loopback 2". A
/// driver that reports no names falls back to a numbered label; index-only is never the default
/// when the driver did answer.</para>
/// </summary>
public sealed record AsioDriverInfo(
    string Name,
    int Channels,
    IReadOnlyList<string> ChannelNames,
    AsioDriverState State,
    string? Detail)
{
    public bool Ready => State == AsioDriverState.Ready;

    /// <summary>The driver's own name for an input, or "Input N" when it gave none.</summary>
    public string ChannelLabel(int offset)
    {
        if (offset >= 0 && offset < ChannelNames.Count)
        {
            string named = ChannelNames[offset];
            if (!string.IsNullOrWhiteSpace(named)) return named;
        }

        return $"Input {offset + 1}";
    }
}

/// <summary>
/// Reads the installed ASIO drivers and, for each, its input count and per-input names.
///
/// <para>Reading the count and names needs the driver's vtable, and ASIO allows one client, so
/// the probe either opens the driver for the instant it takes to ask and disposes it, or joins
/// this process's own ref-counted client when a strip already holds it. A driver another
/// application holds is <see cref="AsioDriverState.InUse"/>; any other failure to open is
/// <see cref="AsioDriverState.Failed"/> carrying the driver's own message. Both are reported
/// as a state to the operator rather than thrown, and both are logged.</para>
/// </summary>
public static class AsioSourceCatalog
{
    /// <summary>
    /// The drivers installed on this machine. An empty list means "no ASIO driver on this
    /// machine", which the picker must say in words; it never throws for that reason.
    /// </summary>
    public static IReadOnlyList<AsioDriverInfo> Probe()
    {
        // ASIO drivers are in-process COM objects and several only initialise from a
        // single-threaded apartment. The device scan calls this from the thread pool (MTA) via
        // Task.Run, and an apartment mismatch is one suspected cause of a Focusrite that OBS
        // opens without trouble being reported as unavailable here. The probe therefore owns a
        // dedicated STA thread and the answer is handed back through locals.
        IReadOnlyList<AsioDriverInfo>? result = null;
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { result = ProbeDrivers(); }
            catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
        })
        {
            IsBackground = true,
            Name = "jockeybox-asio-probe",
        };
        try
        {
            thread.SetApartmentState(ApartmentState.STA);
        }
        catch (PlatformNotSupportedException)
        {
            // Non-Windows test host: no ASIO driver is reachable from here anyway.
        }

        thread.Start();
        thread.Join();
        failure?.Throw();
        return result ?? Array.Empty<AsioDriverInfo>();
    }

    private static IReadOnlyList<AsioDriverInfo> ProbeDrivers()
    {
        string[] names;
        try
        {
            names = AsioOut.GetDriverNames();
        }
        catch
        {
            // ASIO itself unavailable (no driver component, non-Windows, registry unreadable).
            return Array.Empty<AsioDriverInfo>();
        }

        var drivers = new List<AsioDriverInfo>(names.Length);
        foreach (string name in names)
        {
            if (!string.IsNullOrWhiteSpace(name)) drivers.Add(ProbeDriver(name));
        }

        return drivers;
    }

    private static AsioDriverInfo ProbeDriver(string name)
    {
        // Already open by this process (an enabled strip): join the shared client so the probe
        // opens no second client and does not interrupt the running capture.
        try
        {
            if (AsioDriverRegistry.Shared.FramesPerBuffer(name) > 0)
            {
                AsioOut device = AsioDriverRegistry.Shared.Acquire(name, out int channels, out _);
                try
                {
                    return channels <= 0
                        ? new AsioDriverInfo(name, 0, Array.Empty<string>(), AsioDriverState.Unavailable,
                            "the open driver reports no inputs")
                        : new AsioDriverInfo(name, channels, ReadNames(device, channels), AsioDriverState.Ready,
                            "in use by JockeyBox");
                }
                finally
                {
                    AsioDriverRegistry.Shared.Release(name);
                }
            }
        }
        catch
        {
            // Fall through to a fresh probe; the join is an optimisation, not a requirement.
        }

        AsioOut? probe = null;
        try
        {
            // The constructor loads the driver and builds its capabilities without starting
            // playback, so this is a read of what the driver reports, not a capture.
            probe = new AsioOut(name);
            int channels = probe.DriverInputChannelCount;
            if (channels <= 0)
            {
                return new AsioDriverInfo(name, 0, Array.Empty<string>(), AsioDriverState.Unavailable,
                    "the driver reports no inputs");
            }

            return new AsioDriverInfo(name, channels, ReadNames(probe, channels), AsioDriverState.Ready, null);
        }
        catch (Exception ex) when (AsioDriverRegistry.IsDeviceAlreadyOpen(ex))
        {
            // A genuine single-client collision: another client holds the driver. Nothing else
            // may be called InUse; every other failure lands in the Failed arm below.
            LogProbeFailure(name, "InUse (another client holds the driver)", ex);
            return new AsioDriverInfo(name, 0, Array.Empty<string>(), AsioDriverState.InUse, Shorten(ex));
        }
        catch (Exception ex)
        {
            // Missing DLL, ASE_NotPresent, ASE_HWMalfunction, a 32-bit registration under a
            // 64-bit host, an apartment mismatch: carry the driver's own words, never "in use".
            LogProbeFailure(name, "Failed", ex);
            return new AsioDriverInfo(name, 0, Array.Empty<string>(), AsioDriverState.Failed, Shorten(ex));
        }
        finally
        {
            try { probe?.Dispose(); } catch { /* the probe's disposal must not mask the answer */ }
        }
    }

    private static IReadOnlyList<string> ReadNames(AsioOut device, int channels)
    {
        var names = new string[channels];
        for (int i = 0; i < channels; i++)
        {
            string? name = null;
            try { name = device.AsioInputChannelName(i); } catch { /* index-only fallback below */ }
            names[i] = name ?? "";
        }

        return names;
    }

    private static string Shorten(Exception ex)
    {
        string message = ex.Message?.Trim() ?? "";
        if (message.Length == 0) return "could not be opened";
        return message.Length <= 120 ? message : message[..120];
    }

    /// <summary>
    /// One WARN line per driver the probe could not open: driver name, classification, and the
    /// exception chain's type + message with the HRESULT of any COM failure. This is the only
    /// evidence available for a driver that OBS opens but this probe cannot, so it is never
    /// skipped and never reduced to a fixed sentence.
    /// </summary>
    private static void LogProbeFailure(string driver, string classification, Exception ex)
    {
        Log.Warn($"asio probe: '{driver}' {classification}: {DescribeFailure(ex)}");
    }

    private static string DescribeFailure(Exception ex)
    {
        var parts = new List<string>(4);
        for (Exception? e = ex; e != null && parts.Count < 4; e = e.InnerException)
        {
            string part = $"{e.GetType().Name}: {e.Message?.Trim()}";
            if (e is COMException com) part += $" (HRESULT 0x{com.HResult:X8})";
            parts.Add(part);
        }

        return parts.Count == 0 ? "unknown failure" : string.Join(" <- ", parts);
    }
}
