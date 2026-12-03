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

    /// <summary>One EQ band from the spectral balance, never a target curve.</summary>
    EqTilt,

    /// <summary>De-esser amount from peaky sibilance.</summary>
    DeEsser,

    /// <summary>Compressor threshold from crest factor and current gain reduction.</summary>
    Compressor,
}

/// <summary>
/// One immutable, reversible suggestion for a single catalogue parameter.
/// <para>
/// <b>Never auto-applied.</b> A proposal is data. The only code that writes a strip is
/// <c>ProposalEngine.Accept</c>, called from an explicit operator action; nothing in this type,
/// the policy that builds it, or the engine's tick path calls a writer. There is no flag that
/// turns applying on.
/// </para>
/// <para>
/// <see cref="Param"/> is a <see cref="StripCatalogue"/> id. <see cref="Current"/> is read from
/// the live strip at proposal time and is handed to the guarded write as its expected value, so
/// an operator who moved the field between proposal and click is not clobbered.
/// </para>
/// </summary>
public sealed record MixProposal(
    string Id,
    ProposalKind Kind,
    string DeviceId,
    string Param,
    double Current,
    double Proposed,
    string Reason,
    string Evidence,
    double Confidence,
    long ObservedAtMs)
{
    /// <summary>The stable id for a proposal: one live proposal per (device, kind, parameter).</summary>
    public static string IdFor(string deviceId, ProposalKind kind, string param) =>
        $"{deviceId}|{kind}|{param}";

    /// <summary>Human-facing direction of the change.</summary>
    public bool IsIncrease => Proposed > Current;
}
