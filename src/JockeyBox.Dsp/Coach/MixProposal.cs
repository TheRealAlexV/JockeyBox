namespace JockeyBox.Dsp.Coach;

/// <summary>What a proposal wants to change. One kind per rule set.</summary>
public enum ProposalKind
{
    /// <summary>Input gain toward the loudness target, from short-term loudness.</summary>
    Level,

    /// <summary>Gate threshold toward the measured noise floor.</summary>
    GateThreshold,

    /// <summary>Input gain toward the loudness target, from integrated loudness.</summary>
    Loudness,

    /// <summary>One or more EQ bands from the spectral balance, never a target curve.</summary>
    EqTilt,

    /// <summary>De-esser settings from peaky sibilance.</summary>
    DeEsser,

    /// <summary>Compressor settings from crest factor and the momentary loudness p95.</summary>
    Compressor,
}

/// <summary>
/// One field write inside a proposal: a <see cref="StripCatalogue"/> id, the value read from
/// the live strip at proposal time, and the value the proposal wants.
/// </summary>
public readonly record struct FieldChange(string Param, double Current, double Proposed);

/// <summary>
/// One immutable, reversible suggestion covering an ordered set of catalogue fields.
/// <para>
/// <b>Never auto-applied.</b> A proposal is data. The only code that writes a strip is
/// <c>ProposalEngine.Accept</c>, called from an explicit operator action; nothing in this type,
/// the policy that builds it, or the engine's tick path calls a writer. There is no flag that
/// turns applying on.
/// </para>
/// <para>
/// <see cref="Changes"/> is ordered as the card reads it. Each <see cref="FieldChange.Current"/>
/// is read from the live strip at proposal time and is handed to the guarded write as the
/// expected value, so an operator who moved that field between proposal and click is not
/// clobbered.
/// </para>
/// </summary>
public sealed record MixProposal(
    string Id,
    ProposalKind Kind,
    string DeviceId,
    IReadOnlyList<FieldChange> Changes,
    string Reason,
    string Evidence,
    double Confidence,
    long ObservedAtMs)
{
    /// <summary>The stable id for a proposal: one live proposal per (device, kind).</summary>
    public static string IdFor(string deviceId, ProposalKind kind) =>
        $"{deviceId}|{kind}";

    /// <summary>Human-facing direction of the first change.</summary>
    public bool IsIncrease => Changes.Count > 0 && Changes[0].Proposed > Changes[0].Current;
}
