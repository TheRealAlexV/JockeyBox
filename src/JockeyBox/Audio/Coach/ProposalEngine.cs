using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using JockeyBox.Audio.Graph;
using JockeyBox.Dsp;
using JockeyBox.Dsp.Analysis;
using JockeyBox.Dsp.Coach;

namespace JockeyBox.Audio.Coach;

/// <summary>Outcome of accepting a proposal.</summary>
public enum AcceptStatus
{
    /// <summary>Every field the proposal named landed on the strip.</summary>
    Applied,

    /// <summary>At least one field landed and at least one was skipped.</summary>
    Partial,

    /// <summary>No field the proposal named still held its proposed <see cref="FieldChange.Current"/>, so nothing landed.</summary>
    Skipped,

    /// <summary>No live proposal with that id (already accepted, dismissed or expired).</summary>
    NotLive,
}

/// <summary>
/// The result of <see cref="ProposalEngine.Accept"/>. <see cref="Skipped"/> names exactly the
/// fields the operator moved between proposal and click; <see cref="Applied"/> names the rest.
/// Both are empty for <see cref="AcceptStatus.NotLive"/>.
/// </summary>
public readonly record struct AcceptResult(
    string ProposalId,
    AcceptStatus Status,
    StripParameters Parameters,
    IReadOnlyList<FieldChange> Applied,
    IReadOnlyList<FieldChange> Skipped,
    string Message = "")
{
    public static AcceptResult NotLive(string proposalId, string message = "") => new(
        proposalId, AcceptStatus.NotLive, default,
        Array.Empty<FieldChange>(), Array.Empty<FieldChange>(), message);
}

/// <summary>
/// Turns an <see cref="AnalysisSnapshot"/> into at most one reversible proposal per proposal
/// kind, and applies a proposal only when the operator explicitly accepts it.
/// <para>
/// <b>Never auto-applies.</b> <see cref="Tick"/> is the only path that creates proposals and it
/// never calls a writer. The only write in this class is inside <see cref="Accept"/>, which is
/// reached solely from an operator action. There is no background path, flag or timer that
/// applies anything.
/// </para>
/// <para>
/// <b>Guarded batch write.</b> <see cref="Accept"/> sends every <see cref="FieldChange"/> as a
/// <see cref="FieldWrite"/> with <c>Expected = Current</c> through one
/// <see cref="MicMixer.ApplyGuarded"/> call. The mixer re-reads the live record at apply time
/// and skips a field only if the operator moved that field in between, so the click can never
/// clobber a manual change and the untouched fields still land. The result names the skipped
/// fields individually and reports <see cref="AcceptStatus.Partial"/> when only some landed.
/// </para>
/// <para>
/// <b>Threading contract.</b> <see cref="Tick"/> runs on the analysis thread (the same
/// background context that drains <see cref="StripAnalysis"/>); <see cref="Accept"/>,
/// <see cref="Dismiss"/> and <see cref="ReArm"/> run on the UI thread; readers may call
/// <see cref="LiveProposals"/> from either. All engine state is behind one lock, and the render
/// thread never calls any of these methods, so the lock can never block audio. The engine does
/// not allocate on the audio path because it has no audio path: <see cref="Tick"/> allocates a
/// proposal record and two short strings only when it actually publishes, and nothing when the
/// strip is well set up.
/// </para>
/// <para>
/// <b>Quiet by construction.</b> A proposal lives for <see cref="ProposalTtlMs"/> (30 s); a kind
/// re-proposes at most once per <see cref="ReProposeCooldownMs"/> (15 s); and a dismissal
/// silences that kind for the rest of the engine's life (the session), until
/// <see cref="ReArm"/>. The resting state is no proposals.
/// </para>
/// </summary>
public sealed class ProposalEngine
{
    /// <summary>Minimum gap between two proposals of the same kind on the same device.</summary>
    public const long ReProposeCooldownMs = 15_000;

    /// <summary>Age after which an unaccepted proposal is stale and is dropped.</summary>
    public const long ProposalTtlMs = 30_000;

    private readonly MicMixer _mixer;
    private readonly CoachSettings _settings;
    private readonly Func<long> _clock;
    private readonly Func<bool>? _isEngineRunning;
    private readonly object _lock = new();

    // Keyed by "deviceId|kind", so a new proposal of a kind replaces the live one.
    private readonly Dictionary<string, MixProposal> _live = new(StringComparer.Ordinal);

    // Keyed by "deviceId|kind"; the rate limit and the session-long dismissal.
    private readonly Dictionary<string, long> _lastProposedAt = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _dismissedAt = new(StringComparer.Ordinal);

    /// <summary>
    /// Builds the engine over <paramref name="mixer"/> (the guarded write target) with the
    /// spec defaults. <paramref name="clock"/> is injectable so expiry and rate-limit tests do
    /// not sleep. <paramref name="isEngineRunning"/> tells <see cref="Accept"/> whether the
    /// render queue will ever drain; null means "assume it will" (headless tests).
    /// </summary>
    public ProposalEngine(
        MicMixer mixer,
        CoachSettings? settings = null,
        Func<long>? clock = null,
        Func<bool>? isEngineRunning = null)
    {
        _mixer = mixer ?? throw new ArgumentNullException(nameof(mixer));
        _settings = settings ?? CoachSettings.Default;
        _clock = clock ?? (() => Environment.TickCount64);
        _isEngineRunning = isEngineRunning;
    }

    /// <summary>The policy numbers in force.</summary>
    public CoachSettings Settings => _settings;

    /// <summary>
    /// Evaluate one snapshot for one device. Call from the analysis thread. The current value
    /// is read from the mixer's published strip snapshot at call time; if the device is unknown
    /// nothing happens. Publishes at most one proposal per target parameter.
    /// </summary>
    public void Tick(string deviceId, in AnalysisSnapshot snapshot)
    {
        if (string.IsNullOrEmpty(deviceId)) return;
        if (!_mixer.SnapshotStrips().TryGetValue(deviceId, out StripParameters current)) return;

        long now = _clock();
        MixProposal? gate = ProposalPolicy.EvaluateGate(deviceId, snapshot, current, _settings, now);
        MixProposal? gain = ProposalPolicy.EvaluateGain(deviceId, snapshot, current, _settings, now);
        MixProposal? deEsser = ProposalPolicy.EvaluateDeEsser(deviceId, snapshot, current, _settings, now);
        MixProposal? eq = ProposalPolicy.EvaluateEq(
            deviceId, snapshot, current, _settings, now, deEsserProposalLive: deEsser != null);
        MixProposal? compressor = ProposalPolicy.EvaluateCompressor(deviceId, snapshot, current, _settings, now);

        lock (_lock)
        {
            ExpireLocked(now);
            PublishLocked(gate, now);
            PublishLocked(gain, now);
            PublishLocked(eq, now);
            PublishLocked(deEsser, now);
            PublishLocked(compressor, now);
        }
    }

    /// <summary>Live proposals for a device, expired ones pruned first. Safe from any thread.</summary>
    public IReadOnlyList<MixProposal> LiveProposals(string deviceId)
    {
        long now = _clock();
        lock (_lock)
        {
            ExpireLocked(now);
            var list = new List<MixProposal>();
            foreach (MixProposal proposal in _live.Values)
            {
                if (string.Equals(proposal.DeviceId, deviceId, StringComparison.Ordinal)) list.Add(proposal);
            }

            return list;
        }
    }

    /// <summary>Drop expired proposals now. <see cref="Tick"/> and readers also call this.</summary>
    public void Expire()
    {
        lock (_lock) ExpireLocked(_clock());
    }

    /// <summary>
    /// Accept a live proposal. Queues exactly one guarded write and completes when the render
    /// queue has applied (or skipped) it. Call from the UI thread. The proposal is removed when
    /// the write is queued, so it cannot be accepted twice; a refusal (engine stopped, strip
    /// gone, unknown setting) returns <see cref="AcceptStatus.NotLive"/> with a message and
    /// leaves it live. The task always completes: the mixer resolves it even when the apply
    /// throws.
    /// </summary>
    public Task<AcceptResult> Accept(string proposalId)
    {
        MixProposal? proposal = null;
        lock (_lock)
        {
            string? key = FindKeyLocked(proposalId);
            proposal = key == null ? null : _live[key];
        }

        if (proposal == null)
        {
            return Task.FromResult(AcceptResult.NotLive(proposalId));
        }

        // The render queue is the only thing that completes the task below, and it only
        // drains while the engine is rendering. Refuse up front rather than leave the card
        // busy forever with no output device.
        if (_isEngineRunning != null && !_isEngineRunning())
        {
            return Task.FromResult(AcceptResult.NotLive(
                proposalId,
                "The mixer is not running, so nothing was applied. Start playback and try again."));
        }

        if (!_mixer.SnapshotStrips().ContainsKey(proposal.DeviceId))
        {
            return Task.FromResult(AcceptResult.NotLive(
                proposalId,
                "That microphone is no longer attached, so nothing was applied."));
        }

        for (int i = 0; i < proposal.Changes.Count; i++)
        {
            if (StripCatalogue.Find(proposal.Changes[i].Param) == null)
            {
                return Task.FromResult(AcceptResult.NotLive(
                    proposalId,
                    $"This build has no '{proposal.Changes[i].Param}' setting, so nothing was applied."));
            }
        }

        // Only now is the proposal consumed: a refusal above leaves it on the card.
        lock (_lock)
        {
            string? key = FindKeyLocked(proposalId);
            if (key == null) return Task.FromResult(AcceptResult.NotLive(proposalId));
            _live.Remove(key);
        }

        IReadOnlyList<FieldChange> changes = proposal.Changes;
        var writes = new FieldWrite[changes.Count];
        for (int i = 0; i < changes.Count; i++)
        {
            writes[i] = new FieldWrite(changes[i].Param, changes[i].Current, changes[i].Proposed);
        }

        var tcs = new TaskCompletionSource<AcceptResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _mixer.ApplyGuarded(
            proposal.DeviceId,
            writes,
            null,
            null,
            (applied, skippedWrites) => tcs.TrySetResult(BuildResult(proposalId, changes, applied, skippedWrites)));
        return tcs.Task;
    }

    private static AcceptResult BuildResult(
        string proposalId,
        IReadOnlyList<FieldChange> changes,
        StripParameters applied,
        IReadOnlyList<FieldWrite> skippedWrites)
    {
        var skipped = new List<FieldChange>(skippedWrites.Count);
        var appliedChanges = new List<FieldChange>(changes.Count);
        for (int i = 0; i < changes.Count; i++)
        {
            if (WasSkipped(changes[i].Param, skippedWrites)) skipped.Add(changes[i]);
            else appliedChanges.Add(changes[i]);
        }

        AcceptStatus status = skipped.Count == 0
            ? AcceptStatus.Applied
            : appliedChanges.Count == 0 ? AcceptStatus.Skipped : AcceptStatus.Partial;
        return new AcceptResult(proposalId, status, applied, appliedChanges, skipped);
    }

    private static bool WasSkipped(string param, IReadOnlyList<FieldWrite> skippedWrites)
    {
        for (int i = 0; i < skippedWrites.Count; i++)
        {
            if (string.Equals(skippedWrites[i].Param, param, StringComparison.Ordinal)) return true;
        }

        return false;
    }

    /// <summary>
    /// Dismiss a proposal: drop it and silence its kind for the rest of the session. Returns
    /// false when the id is not live. Call from the UI thread.
    /// </summary>
    public bool Dismiss(string proposalId)
    {
        lock (_lock)
        {
            string? key = FindKeyLocked(proposalId);
            if (key == null) return false;

            MixProposal proposal = _live[key];
            _live.Remove(key);
            _dismissedAt[DismissKey(proposal.DeviceId, proposal.Kind)] = _clock();
            return true;
        }
    }

    /// <summary>
    /// Let a dismissed kind speak again ("Check again"). Clears the session dismissal and its
    /// rate limit. Call from the UI thread.
    /// </summary>
    public void ReArm(string deviceId, ProposalKind kind)
    {
        lock (_lock)
        {
            string key = DismissKey(deviceId, kind);
            _dismissedAt.Remove(key);
            _lastProposedAt.Remove(key);
        }
    }

    private void PublishLocked(MixProposal? proposal, long now)
    {
        if (proposal == null) return;

        string kindKey = DismissKey(proposal.DeviceId, proposal.Kind);
        if (_dismissedAt.ContainsKey(kindKey)) return;
        if (_lastProposedAt.TryGetValue(kindKey, out long last) &&
            now - last < ReProposeCooldownMs)
        {
            return;
        }

        _lastProposedAt[kindKey] = now;
        _live[LiveKey(proposal.DeviceId, proposal.Kind)] = proposal;
    }

    private void ExpireLocked(long now)
    {
        List<string>? dead = null;
        foreach (KeyValuePair<string, MixProposal> pair in _live)
        {
            if (now - pair.Value.ObservedAtMs > ProposalTtlMs)
            {
                (dead ??= new List<string>()).Add(pair.Key);
            }
        }

        if (dead == null) return;
        foreach (string key in dead) _live.Remove(key);
    }

    private string? FindKeyLocked(string proposalId)
    {
        foreach (KeyValuePair<string, MixProposal> pair in _live)
        {
            if (string.Equals(pair.Value.Id, proposalId, StringComparison.Ordinal)) return pair.Key;
        }

        return null;
    }

    private static string LiveKey(string deviceId, ProposalKind kind) => deviceId + "|" + kind;

    private static string DismissKey(string deviceId, ProposalKind kind) =>
        deviceId + "|" + kind;
}
