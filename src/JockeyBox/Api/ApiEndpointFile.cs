using System;
using System.IO;
using System.Text.Json;
using JockeyBox.Tools;

namespace JockeyBox.Api;

/// <summary>
/// Publishes the loopback endpoint this process actually bound, so a client does
/// not have to be told the port and token by hand.
///
/// <para><b>Why.</b> The Stream Deck plugin and TikBox both defaulted to
/// <c>127.0.0.1:17890</c> with an empty token. When the app was token-protected
/// (and, later, on a different port) every poll was refused and the plugin's
/// WebSocket never authenticated - 2,900 refusals a day from clients that had no
/// way to learn the truth. Publishing the endpoint is the mechanism: the app
/// writes what it bound, the clients read it, and a rotation needs no pasting.</para>
///
/// <para><b>What this does not do.</b> It does not weaken the door: the token is
/// still required on every request, and the file is only as readable as the
/// operator's own profile (<c>%APPDATA%\JockeyBox</c>; mode 0600 elsewhere).</para>
/// </summary>
public static class ApiEndpointFile
{
    public const string FileName = "api-endpoint.json";

    public static string FilePath => Path.Combine(AppPaths.Home, FileName);

    /// <summary>Same file under an explicit home; tests must never touch the live one.</summary>
    internal static string PathIn(string home) => Path.Combine(home, FileName);

    /// <summary>Write the endpoint atomically: readers never see half a file.</summary>
    public static void Publish(int port, string? token) => Publish(port, token, AppPaths.Home);

    internal static void Publish(int port, string? token, string home)
    {
        try
        {
            string path = PathIn(home);
            string? directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            string json = JsonSerializer.Serialize(new
            {
                port,
                token = token ?? string.Empty,
                pid = Environment.ProcessId,
                startedUtc = DateTime.UtcNow.ToString("o"),
            });

            string temp = path + "." + Environment.ProcessId + ".tmp";
            using (var stream = OpenTemp(temp))
            using (var writer = new StreamWriter(stream))
            {
                writer.Write(json);
                writer.Flush();
            }

            RepairTempMode(temp);

            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.Warn($"local api: could not publish {FileName}: {ex.Message}");
        }
    }

    /// <summary>
    /// Open the staging file for writing. Off Windows it is born 0600, so the token is
    /// never group/other-readable - not even for the moment between a write and a
    /// following chmod.
    /// </summary>
    internal static FileStream OpenTemp(string temp) =>
        OperatingSystem.IsWindows()
            ? new FileStream(temp, FileMode.Create, FileAccess.Write)
            : new FileStream(temp, new FileStreamOptions
            {
                Mode = FileMode.Create,
                Access = FileAccess.Write,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            });

    /// <summary>Create does not change a stale temp's mode; put it back to 0600.</summary>
    private static void RepairTempMode(string temp)
    {
        if (OperatingSystem.IsWindows()) return;
        try { File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
        catch (Exception) { /* no Unix modes here: the directory's permissions apply */ }
    }

    /// <summary>Remove the file this process published, and nothing else's.</summary>
    public static void Remove(int port) => Remove(AppPaths.Home, port);

    internal static void Remove(string home, int port)
    {
        try
        {
            string path = PathIn(home);
            if (!File.Exists(path)) return;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var document = JsonDocument.Parse(stream))
            {
                // Owner and port both: two servers in one process each publish their own
                // file's worth of truth, and the one that stops must not delete the other's.
                if (!document.RootElement.TryGetProperty("pid", out var pid)
                    || !pid.TryGetInt32(out int owner)
                    || owner != Environment.ProcessId
                    || !document.RootElement.TryGetProperty("port", out var published)
                    || !published.TryGetInt32(out int boundPort)
                    || boundPort != port)
                    return;
            }

            File.Delete(path);
        }
        catch (Exception)
        {
            // A leftover endpoint file only means the next start overwrites it.
        }
    }
}
