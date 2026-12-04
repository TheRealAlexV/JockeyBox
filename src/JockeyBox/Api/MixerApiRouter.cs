using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text.Json;
using JockeyBox.Audio.Graph;
using JockeyBox.Dsp;
using JockeyBox.Dsp.Reverb;
using JockeyBox.Tools;

namespace JockeyBox.Api;

/// <summary>
/// Routes the mixer half of the loopback API as plain data: method + path in, status + JSON out,
/// with the same shape as <see cref="CueApiRouter"/> so the listener treats both alike.
///
/// <para><b>The one rule.</b> A request never writes DSP state. The HTTP thread parses, checks the
/// parameter against its descriptor, clamps the value and posts exactly one
/// <see cref="RenderCommands"/> action; <see cref="MicMixer.Render"/> drains it at the top of the
/// next block, so a filter, envelope or gain stage is only ever written by the render thread. A
/// preset is one action covering every device, so it either lands whole or not at all.</para>
///
/// <para><b>Routes</b> (all loopback-only; the listener is the boundary):</para>
/// <list type="bullet">
/// <item><c>GET /mixer/devices</c> — every attached capture device</item>
/// <item><c>GET /mixer/controls</c> — every control id with its descriptor and value</item>
/// <item><c>GET /mixer/strips/{slug}</c> — one device's parameter set</item>
/// <item><c>PUT /mixer/strips/{slug}</c> — write parameters on one device</item>
/// <item><c>POST /mixer/preset</c> — the same write fanned out to every connected device</item>
/// <item><c>PUT /mixer/enabled</c> — the master gate</item>
/// </list>
/// </summary>
public sealed class MixerApiRouter
{
    /// <summary>Persist at most this often; a slider drag is many requests, not many writes.</summary>
    private const int PersistIntervalMs = 500;

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// The strip parameter catalogue, shared with the mixer's guarded write path and the
    /// channel-strip view models so an advertised id is always a writable one.
    /// </summary>
    private static readonly IReadOnlyList<ParamDef> Params = StripCatalogue.All;

    private readonly MicMixer _mixer;
    private readonly string _directory;
    private readonly Action<bool>? _persistEnabled;
    private readonly Action<string>? _warn;

    private readonly object _persistGate = new();
    private IReadOnlyDictionary<string, StripParameters>? _pending;

    /// <summary>
    /// Records the render thread actually applied, keyed by device id. Written on the render
    /// thread with one store (no copy, lock or task), read and cleared by the writer under
    /// <see cref="_persistGate"/> and overlaid onto its snapshot.
    /// </summary>
    private readonly ConcurrentDictionary<string, StripParameters> _applied = new(StringComparer.Ordinal);

    private int _persistScheduled;
    private volatile bool _persistDirty;
    private long _lastPersistTicks;

    public MixerApiRouter(
        MicMixer mixer,
        string directory,
        Action<bool>? persistEnabled = null,
        Action<string>? warn = null)
    {
        _mixer = mixer ?? throw new ArgumentNullException(nameof(mixer));
        _directory = directory ?? "";
        _persistEnabled = persistEnabled;
        _warn = warn;
    }

    /// <summary>True when this path belongs to the mixer surface (the listener uses it as a filter).</summary>
    public static bool Handles(string path) =>
        path.StartsWith("/mixer/", StringComparison.OrdinalIgnoreCase);

    /// <summary>Route one request. Never throws; every failure is a 4xx outcome.</summary>
    public RouteOutcome Handle(string method, string path, string? body)
    {
        var segments = (path ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries);
        string verb = (method ?? "").ToUpperInvariant();

        try
        {
            if (verb == "GET" && segments.Length == 2 && Is(segments[1], "devices"))
                return Ok(Devices());

            if (verb == "GET" && segments.Length == 2 && Is(segments[1], "controls"))
                return Ok(Controls());

            if (segments.Length == 3 && Is(segments[1], "strips"))
            {
                if (verb == "GET") return GetStrip(segments[2]);
                if (verb == "PUT") return PutStrip(segments[2], body);
            }

            if (verb == "POST" && segments.Length == 2 && Is(segments[1], "preset"))
                return Preset(body);

            if (verb == "PUT" && segments.Length == 2 && Is(segments[1], "enabled"))
                return SetEnabled(body);

            return RouteOutcome.Reject(404, $"unknown action for {verb} {path}");
        }
        catch (Exception ex)
        {
            Warn($"mixer api: {verb} {path} failed: {ex.Message}");
            return RouteOutcome.Reject(500, "the mixer refused the request");
        }
    }

    private object Devices()
    {
        var snapshot = _mixer.SnapshotStrips();
        var devices = new List<object>();
        foreach (var strip in _mixer.Strips)
        {
            string id = strip.DeviceId ?? "";
            StripParameters parameters = snapshot.TryGetValue(id, out var stored) ? stored : StripParameters.Neutral;
            devices.Add(new
            {
                slug = SlugOrEmpty(id),
                endpointId = id,
                name = strip.DeviceName,
                connected = strip.IsOpen,
                bypassed = parameters.MasterBypass,
            });
        }

        return new { devices };
    }

    private object Controls()
    {
        var snapshot = _mixer.SnapshotStrips();
        var controls = new List<object>();
        foreach (var strip in _mixer.Strips)
        {
            string id = strip.DeviceId ?? "";
            StripParameters parameters = snapshot.TryGetValue(id, out var stored) ? stored : StripParameters.Neutral;
            foreach (ParamDef def in Params)
            {
                controls.Add(new
                {
                    id = DeviceControlId.For(id, def.Name),
                    deviceSlug = SlugOrEmpty(id),
                    label = def.Label,
                    group = def.Group,
                    kind = def.Kind.ToString().ToLowerInvariant(),
                    min = def.Min,
                    max = def.Max,
                    step = def.Step,
                    unit = def.Unit,
                    value = ValueOf(def, parameters),
                });
            }
        }

        return new { controls };
    }

    private RouteOutcome GetStrip(string slug)
    {
        if (!TryFindStrip(slug, out MicStrip? strip, out string? endpointId))
            return RouteOutcome.Reject(404, $"unknown device '{slug}'");

        var snapshot = _mixer.SnapshotStrips();
        StripParameters parameters = snapshot.TryGetValue(endpointId!, out var stored) ? stored : StripParameters.Neutral;

        return Ok(new
        {
            slug = SlugOrEmpty(endpointId!),
            endpointId = endpointId!,
            name = strip!.DeviceName,
            connected = strip.IsOpen,
            parameters = ParameterMap(parameters),
        });
    }

    private RouteOutcome PutStrip(string slug, string? body)
    {
        if (!TryFindStrip(slug, out _, out string? endpointId))
            return RouteOutcome.Reject(404, $"unknown device '{slug}'");

        if (!TryParseWrites(body, out List<(ParamDef Def, double Value)> parsed, out string? error))
            return RouteOutcome.Reject(400, error!);

        // One FieldWrite per field present in the payload, so a field the body omits is
        // never touched. Expected is null: this route is a plain set, not a compare-and-set.
        var writes = new List<FieldWrite>(parsed.Count);
        var queued = new List<object>(parsed.Count);
        var clamped = new List<object>();

        foreach (var (def, requested) in parsed)
        {
            double value = double.IsNaN(requested)
                ? def.Default
                : Math.Clamp(requested, def.Min, def.Max);

            writes.Add(new FieldWrite(def.Name, null, value));
            queued.Add(new
            {
                id = def.Name,
                value = def.Kind == ControlKind.Toggle ? (object)(value > 0.5) : value,
                outcome = "queued",
            });

            if (!value.Equals(requested))
            {
                clamped.Add(new { id = def.Name, requested, applied = value });
            }
        }

        // One action: the render thread applies each field to the strip's live record at the
        // top of the next block. The applied record comes back through onApplied (one dictionary
        // store plus a dirty flag) so the writer persists what actually landed, never a snapshot
        // taken before the write was drained. Persistence is still requested here, on the request
        // thread: the audio thread does no copy, lock or Task.Run.
        _mixer.ApplyGuarded(endpointId!, writes, null, applied => CaptureApplied(endpointId!, applied));
        RequestPersist();

        return Accepted(new { ok = true, queued = queued.Count, writes = queued, clamped });
    }

    private RouteOutcome Preset(string? body)
    {
        if (!TryParseWrites(body, out List<(ParamDef Def, double Value)> writes, out string? error))
            return RouteOutcome.Reject(400, error!);

        var snapshot = _mixer.SnapshotStrips();
        var updates = new List<KeyValuePair<string, StripParameters>>();
        var applied = new Dictionary<string, object?>(StringComparer.Ordinal);
        var clamped = new List<object>();

        foreach (var strip in _mixer.Strips)
        {
            if (!strip.IsOpen) continue; // connected devices only: a dead capture has nothing to hear
            string id = strip.DeviceId ?? "";
            StripParameters before = snapshot.TryGetValue(id, out var stored) ? stored : StripParameters.Neutral;
            updates.Add(new KeyValuePair<string, StripParameters>(id, Apply(before, writes, applied, clamped)));
        }

        if (updates.Count == 0) return RouteOutcome.Reject(409, "no connected device to apply the preset to");

        // One action for every device: all of them change in the same block, latency re-padded
        // before that block renders, never device by device across blocks.
        _mixer.Commands.Post(() => _mixer.ApplyAll(updates));
        PersistSoon(updates);

        return Accepted(new { ok = true, devices = updates.Count, applied, clamped });
    }

    private RouteOutcome SetEnabled(string? body)
    {
        bool enabled;
        try
        {
            using var document = JsonDocument.Parse(body ?? "");
            var root = document.RootElement;
            enabled = root.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Object when root.TryGetProperty("enabled", out var value) => value.ValueKind switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    _ => throw new FormatException("'enabled' must be a boolean"),
                },
                _ => throw new FormatException("body must be {\"enabled\": true|false}"),
            };
        }
        catch (Exception ex)
        {
            return RouteOutcome.Reject(400, $"invalid body: {ex.Message}");
        }

        _mixer.Commands.Post(() => _mixer.MixerEnabled = enabled);

        try
        {
            _persistEnabled?.Invoke(enabled);
        }
        catch (Exception ex)
        {
            Warn($"mixer api: the enabled flag was applied but not saved: {ex.Message}");
        }

        return Accepted(new { ok = true, enabled });
    }

    /// <summary>
    /// Applies parsed writes to an immutable strip, recording what landed and what had to be
    /// clamped. Clamp-not-reject is deliberate: a client that asks for +30 dB of 4 kHz gets
    /// +15 dB and is told so, rather than losing the whole request.
    /// </summary>
    private static StripParameters Apply(
        StripParameters source,
        List<(ParamDef Def, double Value)> writes,
        Dictionary<string, object?> applied,
        List<object> clamped)
    {
        StripParameters parameters = source;
        foreach (var (def, requested) in writes)
        {
            double value = double.IsNaN(requested)
                ? def.Default
                : Math.Clamp(requested, def.Min, def.Max);

            parameters = def.Set(parameters, value);
            applied[def.Name] = ValueOf(def, parameters);

            if (!value.Equals(requested))
            {
                clamped.Add(new { id = def.Name, requested, applied = value });
            }
        }

        return parameters.Clamp();
    }

    /// <summary>
    /// Validates the whole body before anything is applied, so a request that names one bad
    /// parameter changes nothing at all. Unknown ids are a 400 that names the id.
    /// </summary>
    private static bool TryParseWrites(
        string? body,
        out List<(ParamDef Def, double Value)> writes,
        out string? error)
    {
        writes = new List<(ParamDef, double)>();
        error = null;

        if (string.IsNullOrWhiteSpace(body))
        {
            error = "a body is required";
            return false;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body);
        }
        catch (JsonException ex)
        {
            error = $"body is not JSON: {ex.Message}";
            return false;
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = "body must be a JSON object of parameter id to value";
                return false;
            }

            foreach (var property in document.RootElement.EnumerateObject())
            {
                ParamDef? def = FindParam(property.Name);
                if (def == null)
                {
                    error = $"unknown parameter '{property.Name}'";
                    return false;
                }

                if (!TryReadValue(def, property.Value, out double value, out string? valueError))
                {
                    error = $"parameter '{property.Name}': {valueError}";
                    return false;
                }

                writes.Add((def, value));
            }
        }

        if (writes.Count == 0)
        {
            error = "the body names no parameter";
            return false;
        }

        return true;
    }

    private static bool TryReadValue(ParamDef def, JsonElement element, out double value, out string? error)
    {
        value = def.Default;
        error = null;

        switch (element.ValueKind)
        {
            case JsonValueKind.Number when element.TryGetDouble(out double number):
                value = number;
                return true;

            case JsonValueKind.True when def.Kind == ControlKind.Toggle:
                value = 1;
                return true;

            case JsonValueKind.False when def.Kind == ControlKind.Toggle:
                value = 0;
                return true;

            case JsonValueKind.True:
            case JsonValueKind.False:
                error = "expected a number";
                return false;

            default:
                error = def.Kind == ControlKind.Toggle ? "expected true, false or 0/1" : "expected a number";
                return false;
        }
    }

    private static ParamDef? FindParam(string name) => StripCatalogue.Find(name);

    private static object ValueOf(ParamDef def, StripParameters parameters)
    {
        double value = def.Get(parameters);
        return def.Kind == ControlKind.Toggle ? value > 0.5 : value;
    }

    private static Dictionary<string, object?> ParameterMap(StripParameters parameters)
    {
        var map = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (ParamDef def in Params) map[def.Name] = ValueOf(def, parameters);
        return map;
    }

    private bool TryFindStrip(string slug, out MicStrip? strip, out string? endpointId)
    {
        foreach (var candidate in _mixer.Strips)
        {
            string id = candidate.DeviceId ?? "";
            if (string.Equals(SlugOrEmpty(id), slug, StringComparison.OrdinalIgnoreCase))
            {
                strip = candidate;
                endpointId = id;
                return true;
            }
        }

        strip = null;
        endpointId = null;
        return false;
    }

    private static string SlugOrEmpty(string endpointId) =>
        string.IsNullOrWhiteSpace(endpointId) ? "" : DeviceControlId.Slug(endpointId);

    /// <summary>
    /// Coalesces writes to at most one every <see cref="PersistIntervalMs"/>, with a trailing
    /// flush so the last value of a slider drag is never lost.
    /// </summary>
    private void PersistSoon(IReadOnlyList<KeyValuePair<string, StripParameters>> updates)
    {
        var map = new Dictionary<string, StripParameters>(_mixer.SnapshotStrips(), StringComparer.Ordinal);
        foreach (var (id, parameters) in updates) map[id] = parameters;
        PersistSoon(map);
    }

    /// <summary>
    /// Wake-up for a write that was posted to the render thread. Runs on the request thread,
    /// never on the audio thread: it only marks the map dirty under the gate and starts the
    /// writer if it is idle. The applied record arrives separately through
    /// <see cref="CaptureApplied"/>.
    /// </summary>
    private void RequestPersist()
    {
        lock (_persistGate)
        {
            _persistDirty = true;
            if (_persistScheduled != 0) return;
            _persistScheduled = 1;
        }

        _ = System.Threading.Tasks.Task.Run(PersistLoopAsync);
    }

    /// <summary>
    /// Render-thread hand-off of the record that actually landed. Exactly one store plus a
    /// volatile flag: no snapshot, no lock and no Task.Run on the audio thread.
    /// </summary>
    private void CaptureApplied(string deviceId, StripParameters applied)
    {
        _applied[deviceId] = applied;
        _persistDirty = true;
    }

    private void PersistSoon(IReadOnlyDictionary<string, StripParameters> map)
    {
        lock (_persistGate)
        {
            _pending = map;
            if (_persistScheduled != 0) return;
            _persistScheduled = 1;
        }

        _ = System.Threading.Tasks.Task.Run(PersistLoopAsync);
    }

    private async System.Threading.Tasks.Task PersistLoopAsync()
    {
        try
        {
            while (true)
            {
                long elapsed = Environment.TickCount64 - _lastPersistTicks;
                if (elapsed < PersistIntervalMs)
                {
                    await System.Threading.Tasks.Task.Delay((int)(PersistIntervalMs - elapsed)).ConfigureAwait(false);
                }

                IReadOnlyDictionary<string, StripParameters>? map;
                lock (_persistGate)
                {
                    map = _pending;
                    _pending = null;
                    if (map == null && (_persistDirty || !_applied.IsEmpty))
                    {
                        // Clear before reading the applied map: a render-thread store that lands
                        // after this point sets the flag again, so its record is either overlaid
                        // now or persisted by the next pass, which snapshots the published record.
                        _persistDirty = false;

                        // Built here, on the writer, so the render thread that flagged it does
                        // no dictionary copy and allocates nothing.
                        IReadOnlyDictionary<string, StripParameters> snapshot = _mixer.SnapshotStrips();
                        if (_applied.IsEmpty)
                        {
                            map = snapshot;
                        }
                        else
                        {
                            // Overlay the record the render thread actually applied. The snapshot
                            // can predate a write that is still queued, so it alone is not enough.
                            var merged = new Dictionary<string, StripParameters>(snapshot, StringComparer.Ordinal);
                            foreach (var pair in _applied) merged[pair.Key] = pair.Value;
                            _applied.Clear();
                            map = merged;
                        }
                    }

                    if (map == null)
                    {
                        Interlocked.Exchange(ref _persistScheduled, 0);

                        // Re-check after clearing: a render-thread hand-off stores its record and
                        // sets _persistDirty before this point, so either it sees 0 and starts a
                        // fresh loop, or this keeps going and persists what arrived.
                        if ((_persistDirty || !_applied.IsEmpty) &&
                            Interlocked.CompareExchange(ref _persistScheduled, 1, 0) == 0)
                        {
                            continue;
                        }

                        return;
                    }
                }

                _lastPersistTicks = Environment.TickCount64;
                try
                {
                    new MixerSettingsStore(_directory).Save(new Dictionary<string, StripParameters>(map, StringComparer.Ordinal));
                }
                catch (Exception ex)
                {
                    // A failed save is worth a line, never a failed request: the change is live.
                    Warn($"mixer settings not saved: {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref _persistScheduled, 0);
            Warn($"mixer settings writer stopped: {ex.Message}");
        }
    }

    private void Warn(string message) => _warn?.Invoke(message);

    private static bool Is(string text, string expected) =>
        string.Equals(text, expected, StringComparison.OrdinalIgnoreCase);

    private static RouteOutcome Ok(object payload) => new(200, JsonSerializer.Serialize(payload, Options));

    /// <summary>202: the change is queued for the next block, not yet applied.</summary>
    private static RouteOutcome Accepted(object payload) => new(202, JsonSerializer.Serialize(payload, Options));

}
