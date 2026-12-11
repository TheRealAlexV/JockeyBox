using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using JockeyBox.Tools;

namespace JockeyBox.Api;

/// <summary>
/// Loopback control API for the Stream Deck plugin and for OBS browser sources
/// (requirement 13).
///
/// <para><b>Why loopback HTTP instead of the Stream Deck property inspector talking
/// to the app directly.</b> The inspector runs on a <c>file://</c> origin, so a
/// direct fetch is cross-origin with an opaque origin and only works if the app
/// answers CORS preflights. A Stream Deck plugin's Node backend is a normal
/// process: plain loopback HTTP with no CORS involved. So the plugin backend talks
/// to this server and the inspector talks to the plugin over Stream Deck's own
/// socket.</para>
///
/// <para><b>Binding.</b> Strictly <c>127.0.0.1</c> — never <c>0.0.0.0</c> — and
/// every request needs the bearer token from settings, so another machine on the
/// LAN (or a browser tab on this one) cannot fire pads. A short-lived WebSocket
/// feed carries playback state so a key can show "playing" without polling.</para>
/// </summary>
public sealed class LocalApiServer : IDisposable
{
    /// <summary>Default port. Loopback only; the Stream Deck plugin reads it from its global settings.</summary>
    public const int DefaultPort = 17890;

    /// <summary>
    /// Ports that belong to the operator's live app and the plugin's fallback range.
    /// A verification run must never bind one: a test host that took 17890 answered
    /// the operator's Stream Deck plugin in place of their app, so every request
    /// went to the wrong process.
    /// </summary>
    public static bool IsOperatorPort(int port) => port is >= 17890 and <= 17900;

    /// <summary>
    /// When true (the test assembly sets it once, from a module initializer), asking
    /// for <see cref="IsOperatorPort"/> fails loudly instead of binding, and the
    /// walk-up skips the reserved range. Off in every shipped path, because the app
    /// legitimately binds 17890.
    /// </summary>
    public static bool RefuseOperatorPorts { get; set; }

    /// <summary>
    /// A port the OS just handed out on 127.0.0.1, read back and released so the
    /// listener can take it. <c>Start(0)</c> means "let the OS choose": http.sys will
    /// not accept a port-0 prefix, so the pick has to be made with a real socket.
    /// </summary>
    private static int ReserveEphemeralPort()
    {
        var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        probe.Start();
        int port;
        try
        {
            port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
        }
        finally
        {
            probe.Stop();
        }
        return port;
    }

    /// <summary>True when <paramref name="directory"/> is <c>%APPDATA%\JockeyBox</c>.</summary>
    private static bool IsLiveHome(string directory)
    {
        static string Normalize(string path)
        {
            try { return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
            catch { return path; }
        }

        return string.Equals(Normalize(directory), Normalize(Tools.AppPaths.LiveHome),
            StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Largest request body accepted. Every body on this surface is a name or a
    /// path; anything bigger is not a request this app knows how to answer.
    /// </summary>
    public const long MaxBodyBytes = 64_000;

    private HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly List<WebSocket> _sockets = new();
    private readonly object _socketGate = new();

    private Func<IReadOnlyList<ApiPad>>? _padSource;
    private Action<string>? _playPad;
    private Action? _stopAll;
    private Func<ApiState>? _stateSource;
    private Func<string?, string?, Task<ApiAddResult>>? _addSound;
    private CueApiRouter? _cueRouter;
    private MixerApiRouter? _mixerRouter;
    private JobApiRouter? _jobRouter;
    private string _token = string.Empty;
    private Task? _loop;
    private string? _endpointDirectory;
    private readonly ApiRefusalLog _refusals = new();
    private Timer? _refusalSweep;

    /// <summary>How long one caller's refusals collapse into one counted line.</summary>
    private static TimeSpan RefusalWindow => ApiRefusalLog.DefaultWindow;

    /// <summary>True while the listener is running.</summary>
    public bool IsRunning { get; private set; }

    /// <summary>The bound port (0 when not running).</summary>
    public int Port { get; private set; }

    /// <summary>Last error, when the port could not be bound.</summary>
    public string? LastError { get; private set; }

    /// <summary>Wire the server to the soundboard.</summary>
    public void Configure(
        string token,
        Func<IReadOnlyList<ApiPad>> padSource,
        Action<string> playPad,
        Action stopAll,
        Func<ApiState> stateSource,
        Func<string?, string?, Task<ApiAddResult>>? addSound = null,
        CueApiRouter? cueRouter = null,
        MixerApiRouter? mixerRouter = null,
        JobApiRouter? jobRouter = null,
        string? endpointDirectory = null)
    {
        _token = token ?? string.Empty;

        // The endpoint file is the operator's: it names the port and token their
        // plugin must use. A test that published into the live home would point the
        // plugin at a test host (every request then 401s), which is the second half
        // of the 17890 incident. Refuse it by name rather than rely on the home
        // override holding.
        if (RefuseOperatorPorts && endpointDirectory is not null && IsLiveHome(endpointDirectory))
        {
            throw new InvalidOperationException(
                $"refusing to publish the api endpoint into the live home '{endpointDirectory}': " +
                "a test must use its own JOCKEYBOX_HOME");
        }

        _endpointDirectory = endpointDirectory;
        // A token that changes while the listener is up must reach the file the
        // clients read; otherwise the published endpoint goes stale.
        if (IsRunning && _endpointDirectory != null)
            ApiEndpointFile.Publish(Port, _token, _endpointDirectory);
        _padSource = padSource;
        _playPad = playPad;
        _stopAll = stopAll;
        _stateSource = stateSource;
        _addSound = addSound;
        _cueRouter = cueRouter;
        _mixerRouter = mixerRouter;
        _jobRouter = jobRouter;
    }

    /// <summary>
    /// Start listening on 127.0.0.1:<paramref name="port"/> (falls back to the next free port).
    /// <paramref name="port"/> 0 asks the OS for an ephemeral port; the bound one is
    /// <see cref="Port"/>. Tests use 0 so they can never land on the operator's port.
    /// </summary>
    public bool Start(int port = DefaultPort)
    {
        if (IsRunning) return true;
        if (_cts.IsCancellationRequested)
        {
            LastError = "the server was already disposed";
            return false;
        }

        if (port == 0) port = ReserveEphemeralPort();

        if (RefuseOperatorPorts && IsOperatorPort(port))
        {
            throw new InvalidOperationException(
                $"refusing to bind {port}: ports 17890-17900 belong to the operator's live app " +
                "and its Stream Deck plugin. A test must ask for 0 (ephemeral) or a port outside that range.");
        }

        for (int attempt = 0; attempt < 12; attempt++)
        {
            int candidate = port + attempt;

            // Never walk up into the operator's range either: a collision must move
            // the test out of the way, not take the live app's port.
            if (RefuseOperatorPorts && IsOperatorPort(candidate)) continue;

            // A fresh listener per attempt: once http.sys refuses a prefix, that
            // HttpListener instance stays unusable, so reusing it would make the
            // walk-up fail for every remaining candidate and report the first
            // conflict as if the whole range were taken.
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{candidate}/");

            try
            {
                listener.Start();
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                try { listener.Close(); } catch { }
                continue;
            }

            _listener = listener;
            Port = candidate;
            IsRunning = true;
            _loop = Task.Run(() => AcceptLoopAsync(_cts.Token));
            Log.Info($"local api listening on http://127.0.0.1:{candidate}/");

            // The one place a client can learn the truth: the port actually bound
            // and the token currently required. A client that reads it needs no
            // pasted token and no restart when the token rotates.
            if (_endpointDirectory != null)
                ApiEndpointFile.Publish(candidate, _token, _endpointDirectory);

            _refusalSweep = new Timer(
                _ => FlushRefusalWindows(), null,
                RefusalWindow, RefusalWindow);

            // Visible consequence, not an implicit one: with no token, anything
            // running as this user (including a page's local request, once it can
            // get past the JSON content-type rule) can drive the surface.
            if (string.IsNullOrEmpty(_token))
                Log.Warn($"local api: no token configured - any local process can drive "
                    + $"http://127.0.0.1:{candidate}/; set ApiToken in settings to require one");

            return true;
        }

        Log.Warn($"local api could not bind a port near {port}: {LastError}");
        return false;
    }

    /// <summary>Push a state change to every connected socket.</summary>
    public void PublishState(ApiState state)
    {
        string json = JsonSerializer.Serialize(new { type = "state", state });
        foreach (var socket in SnapshotSockets())
            _ = SendAsync(socket, json);
    }

    private async Task AcceptLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested && _listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                Log.Warn($"local api accept failed: {ex.Message}");
                continue;
            }

            _ = Task.Run(() => HandleAsync(context, token), token);
        }
    }

    private async Task HandleAsync(HttpListenerContext context, CancellationToken token)
    {
        try
        {
            string? denial = DenialReason(context.Request, out int denialStatus);
            if (denial != null)
            {
                context.Response.StatusCode = denialStatus;
                await WriteTextAsync(context.Response, denial).ConfigureAwait(false);
                return;
            }

            string path = context.Request.Url?.AbsolutePath.TrimEnd('/') ?? string.Empty;
            string method = context.Request.HttpMethod;

            if (path == "/ws" && context.Request.IsWebSocketRequest)
            {
                var ws = await context.AcceptWebSocketAsync(null).ConfigureAwait(false);
                lock (_socketGate) _sockets.Add(ws.WebSocket);
                await PumpSocketAsync(ws.WebSocket, token).ConfigureAwait(false);
                return;
            }

            if (method == "GET" && path == "/sounds")
            {
                await WriteJsonAsync(context.Response, _padSource?.Invoke() ?? Array.Empty<ApiPad>()).ConfigureAwait(false);
                return;
            }

            if (method == "GET" && path == "/state")
            {
                await WriteJsonAsync(context.Response, _stateSource?.Invoke() ?? new ApiState()).ConfigureAwait(false);
                return;
            }

            if (method == "POST" && path == "/sounds/add")
            {
                await AddSoundAsync(context).ConfigureAwait(false);
                return;
            }

            if (method == "POST" && path.StartsWith("/sounds/", StringComparison.Ordinal))
            {
                var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (segments.Length >= 3 && segments[2] == "play")
                {
                    string id = segments[1];
                    _playPad?.Invoke(id);
                    await WriteJsonAsync(context.Response, new { ok = true, id }).ConfigureAwait(false);
                    return;
                }
            }

            if (method == "POST" && path == "/stop-all")
            {
                _stopAll?.Invoke();
                await WriteJsonAsync(context.Response, new { ok = true }).ConfigureAwait(false);
                return;
            }

            // Cue and transport keys: the router owns the parsing and the 4xx
            // refusals, this listener only supplies the transport.
            if (_cueRouter != null && CueApiRouter.Handles(path))
            {
                string? body = null;
                if (method == "POST")
                {
                    var read = await ReadBodyAsync(context.Request).ConfigureAwait(false);
                    if (!read.Ok)
                    {
                        Log.Warn($"local api: refused {method} {path} ({read.Status}): {read.Error}");
                        context.Response.StatusCode = read.Status;
                        await WriteTextAsync(context.Response, read.Error).ConfigureAwait(false);
                        return;
                    }

                    body = read.Body;
                }

                var outcome = _cueRouter.Handle(method, path, body);
                context.Response.StatusCode = outcome.Status;
                await WriteRawJsonAsync(context.Response, outcome.Json).ConfigureAwait(false);
                return;
            }

            // Mixer: same delegation, but a write is a PUT as well as a POST, so the body
            // is read for both. The router only validates and queues; the render thread
            // applies between blocks.
            if (_mixerRouter != null && MixerApiRouter.Handles(path))
            {
                string? body = null;
                if (method is "POST" or "PUT")
                {
                    var read = await ReadBodyAsync(context.Request).ConfigureAwait(false);
                    if (!read.Ok)
                    {
                        Log.Warn($"local api: refused {method} {path} ({read.Status}): {read.Error}");
                        context.Response.StatusCode = read.Status;
                        await WriteTextAsync(context.Response, read.Error).ConfigureAwait(false);
                        return;
                    }

                    body = read.Body;
                }

                var outcome = _mixerRouter.Handle(method, path, body);
                context.Response.StatusCode = outcome.Status;
                await WriteRawJsonAsync(context.Response, outcome.Json).ConfigureAwait(false);
                return;
            }

            // Song preparation: body on POST only; the router re-checks the token so
            // a direct call cannot bypass the listener's door.
            if (_jobRouter != null && JobApiRouter.Handles(path))
            {
                string? body = null;
                if (method == "POST")
                {
                    var read = await ReadBodyAsync(context.Request).ConfigureAwait(false);
                    if (!read.Ok)
                    {
                        Log.Warn($"local api: refused {method} {path} ({read.Status}): {read.Error}");
                        context.Response.StatusCode = read.Status;
                        await WriteTextAsync(context.Response, read.Error).ConfigureAwait(false);
                        return;
                    }

                    body = read.Body;
                }

                var outcome = _jobRouter.Handle(
                    method, path, body, context.Request.Headers["Authorization"],
                    context.Request.Headers["X-JockeyBox-Token"]);
                context.Response.StatusCode = outcome.Status;
                await WriteRawJsonAsync(context.Response, outcome.Json).ConfigureAwait(false);
                return;
            }

            context.Response.StatusCode = 404;
            await WriteTextAsync(context.Response, "not found").ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warn($"local api handler failed: {ex.Message}");
            try { context.Response.StatusCode = 500; context.Response.Close(); } catch { }
        }
    }

    /// <summary>
    /// <c>POST /sounds/add</c> with <c>{"path":"C:\...\horn.mp3"}</c> or
    /// <c>{"url":"https://youtu.be/..."}</c>. Used by the headless verification
    /// scripts and by anything that wants to drop a sound in without the picker.
    /// </summary>
    private async Task AddSoundAsync(HttpListenerContext context)
    {
        if (_addSound == null)
        {
            context.Response.StatusCode = 501;
            await WriteTextAsync(context.Response, "adding sounds is not wired").ConfigureAwait(false);
            return;
        }

        // The body is read through the same 64 KB ceiling as every other route:
        // /sounds/add used to be the one place a client could stream a body of
        // any size into this process.
        var body = await ReadBodyAsync(context.Request).ConfigureAwait(false);
        if (!body.Ok)
        {
            Log.Warn($"local api: refused POST /sounds/add ({body.Status}): {body.Error}");
            context.Response.StatusCode = body.Status;
            await WriteTextAsync(context.Response, body.Error).ConfigureAwait(false);
            return;
        }

        SoundAddRequest? request;
        try
        {
            request = string.IsNullOrWhiteSpace(body.Body)
                ? null
                : JsonSerializer.Deserialize<SoundAddRequest>(body.Body, new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true,
                });
        }
        catch (Exception ex)
        {
            Log.Warn($"local api: bad /sounds/add body: {ex.Message}");
            context.Response.StatusCode = 400;
            await WriteTextAsync(context.Response, "bad json").ConfigureAwait(false);
            return;
        }

        string? path = request?.Path;
        string? url = request?.Url;
        if (string.IsNullOrWhiteSpace(path) && string.IsNullOrWhiteSpace(url))
        {
            context.Response.StatusCode = 400;
            await WriteTextAsync(context.Response, "expected {path} or {url}").ConfigureAwait(false);
            return;
        }

        var result = await _addSound(path, url).ConfigureAwait(false);
        context.Response.StatusCode = result.Ok ? 200 : 422;
        await WriteJsonAsync(context.Response, result).ConfigureAwait(false);
    }

    /// <summary>
    /// Why this request is refused, or null when it may proceed. A reason plus a
    /// status instead of a bool, so 401 (no token), 403 (a browser) and 415
    /// (wrong content type) stay distinguishable instead of one opaque
    /// "unauthorized".
    /// </summary>
    private string? DenialReason(HttpListenerRequest request, out int status)
    {
        status = 401;

        // A page the operator merely opened must not reach this surface. Browsers
        // attach Origin to cross-origin writes and to no-cors reads; nothing that
        // is meant to call us sends either header.
        if (!string.IsNullOrEmpty(request.Headers["Origin"]) || !string.IsNullOrEmpty(request.Headers["Referer"]))
        {
            status = 403;
            return Refuse(request, status, "requests carrying Origin/Referer are not accepted");
        }

        // A browser can only send a cross-origin write as a "simple request"
        // (text/plain, form-encoded, multipart). Demanding JSON forces a
        // preflight this server never answers, so the request never leaves the
        // browser. This matters most in the tokenless state, where it is the only
        // thing between a random page and a persisted cue overwrite.
        if (request.HttpMethod is "POST" or "PUT" or "PATCH" && !IsJson(request))
        {
            status = 415;
            return Refuse(request, status, $"a request body must be sent as Content-Type: {JsonContentType}");
        }

        // GET /health is open on purpose: it reports counts only, and a monitor
        // needs to distinguish a dead listener from a busy one without a token.
        if (string.Equals(request.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase)
            && string.Equals((request.Url?.AbsolutePath ?? "").TrimEnd('/'), "/health",
                             StringComparison.OrdinalIgnoreCase))
            return null;

        if (string.IsNullOrEmpty(_token)) return null; // token optional for local-only use

        if (string.Equals(request.Headers["X-JockeyBox-Token"], _token, StringComparison.Ordinal)) return null;

        // SDK-style clients send the bearer header instead of the plugin's own;
        // the router accepts either, so the door must too or the header would be
        // a 401 before the router is even reached.
        string? authorization = request.Headers["Authorization"];
        const string bearer = "Bearer ";
        if (!string.IsNullOrEmpty(authorization)
            && authorization.StartsWith(bearer, StringComparison.OrdinalIgnoreCase)
            && string.Equals(authorization[bearer.Length..].Trim(), _token, StringComparison.Ordinal))
            return null;

        string? query = request.Url?.Query;
        if (!string.IsNullOrEmpty(query) && query.Contains($"token={_token}", StringComparison.Ordinal)) return null;

        status = 401;
        return Refuse(request, status, "unauthorized");
    }

    private const string JsonContentType = "application/json";

    private static bool IsJson(HttpListenerRequest request) =>
        request.ContentType?.StartsWith(JsonContentType, StringComparison.OrdinalIgnoreCase) == true;

    private string Refuse(HttpListenerRequest request, int status, string reason)
    {
        string path = request.Url?.AbsolutePath ?? "/";
        string address = request.RemoteEndPoint?.Address.ToString() ?? "local";
        string remote = request.RemoteEndPoint?.ToString() ?? address;

        var refusal = new ApiRefusal(
            request.HttpMethod ?? "?", path, status, reason, address, remote, request.UserAgent);

        foreach (string line in _refusals.Record(refusal, DateTime.UtcNow))
            Log.Warn(line);

        return reason;
    }

    /// <summary>
    /// Close every refusal window that has run out and log its count, so a client
    /// that stops polling still reports how often it was refused.
    /// </summary>
    private void FlushRefusalWindows()
    {
        try
        {
            foreach (string line in _refusals.Flush(DateTime.UtcNow))
                Log.Warn(line);
        }
        catch (Exception ex)
        {
            // A log sweep must never take the listener down.
            Log.Warn($"local api: refusal summary failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Read a request body with a hard ceiling. The declared length is checked
    /// before a byte is read, and the read is capped too, so a lying or absent
    /// Content-Length cannot stream gigabytes into this process.
    /// </summary>
    private static async Task<(bool Ok, string Body, int Status, string Error)> ReadBodyAsync(
        HttpListenerRequest request)
    {
        long declared = request.ContentLength64;
        if (declared > MaxBodyBytes)
            return (false, string.Empty, 413, $"body is {declared} bytes; the limit is {MaxBodyBytes}");

        var builder = new StringBuilder();
        var buffer = new char[8192];

        using var reader = new StreamReader(request.InputStream, request.ContentEncoding ?? Encoding.UTF8);
        int read;
        while ((read = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
        {
            builder.Append(buffer, 0, read);
            if (builder.Length > MaxBodyBytes)
                return (false, string.Empty, 413, $"body is larger than the {MaxBodyBytes} byte limit");
        }

        return (true, builder.ToString(), 200, string.Empty);
    }

    private async Task PumpSocketAsync(WebSocket socket, CancellationToken token)
    {
        var buffer = new byte[1024];
        try
        {
            // Send the current state immediately so a freshly connected key is correct.
            if (_stateSource != null) await SendAsync(socket, JsonSerializer.Serialize(new { type = "state", state = _stateSource() })).ConfigureAwait(false);

            while (socket.State == WebSocketState.Open && !token.IsCancellationRequested)
            {
                var result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), token).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close) break;
            }
        }
        catch (Exception) { /* client went away */ }
        finally
        {
            lock (_socketGate) _sockets.Remove(socket);
            try { await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None).ConfigureAwait(false); } catch { }
        }
    }

    private async Task SendAsync(WebSocket socket, string json)
    {
        try
        {
            var bytes = Encoding.UTF8.GetBytes(json);
            await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch
        {
            lock (_socketGate) _sockets.Remove(socket);
        }
    }

    private WebSocket[] SnapshotSockets()
    {
        lock (_socketGate) return _sockets.Where(s => s.State == WebSocketState.Open).ToArray();
    }

    private static async Task WriteJsonAsync(HttpListenerResponse response, object payload)
    {
        string json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        response.ContentType = "application/json";
        response.Headers["Cache-Control"] = "no-store";
        await WriteTextAsync(response, json).ConfigureAwait(false);
    }

    private static async Task WriteTextAsync(HttpListenerResponse response, string text)
    {
        try
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            response.ContentLength64 = bytes.Length;
            await response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        }
        finally
        {
            try { response.Close(); } catch { }
        }
    }

    /// <summary>Write an already-serialized body (the cue router returns JSON, not objects).</summary>
    private static async Task WriteRawJsonAsync(HttpListenerResponse response, string json)
    {
        response.ContentType = "application/json";
        response.Headers["Cache-Control"] = "no-store";
        await WriteTextAsync(response, json).ConfigureAwait(false);
    }

    public void Dispose()
    {
        try { _refusalSweep?.Dispose(); } catch { }
        _refusalSweep = null;
        try { _cts.Cancel(); } catch { }
        try { _listener.Stop(); } catch { }
        try { _listener.Close(); } catch { }
        IsRunning = false;
        if (_endpointDirectory != null) ApiEndpointFile.Remove(_endpointDirectory, Port);

        lock (_socketGate)
        {
            foreach (var socket in _sockets)
            {
                try { socket.Dispose(); } catch { }
            }
            _sockets.Clear();
        }
    }
}

/// <summary>Body of <c>POST /sounds/add</c>.</summary>
public sealed class SoundAddRequest
{
    /// <summary>Absolute path of a local audio file.</summary>
    public string? Path { get; set; }

    /// <summary>A YouTube (or direct audio) URL to download.</summary>
    public string? Url { get; set; }
}

/// <summary>Result of <c>POST /sounds/add</c>.</summary>
public sealed record ApiAddResult(bool Ok, string? Id, string? Name, string? Hotkey, string? Error)
{
    public static ApiAddResult Fail(string error) => new(false, null, null, null, error);
}

/// <summary>A soundboard pad as the API exposes it.</summary>
public sealed record ApiPad(string Id, string Name, string? Hotkey, double Volume, bool Loop, bool IsPlaying, double DurationSeconds);

/// <summary>Current playback state for the Stream Deck keys and browser overlays.</summary>
public sealed record ApiState
{
    /// <summary>Ids of pads currently producing audio.</summary>
    public string[] Playing { get; init; } = Array.Empty<string>();

    /// <summary>Master volume as shown in the UI (0..1.2).</summary>
    public double Master { get; init; } = 1;

    /// <summary>True while a deck is playing.</summary>
    public bool AnyDeckPlaying { get; init; }

    /// <summary>Live transition description, empty when idle.</summary>
    public string Transition { get; init; } = string.Empty;
}
