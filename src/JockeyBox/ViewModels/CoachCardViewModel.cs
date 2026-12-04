using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JockeyBox.Audio.Coach;
using JockeyBox.Dsp;
using JockeyBox.Dsp.Coach;

namespace JockeyBox.ViewModels;

/// <summary>One row of the card: a catalogue field, its live value and the proposed one.</summary>
public sealed record CoachChangeRow(
    string Param,
    string Label,
    string CurrentText,
    string ProposedText,
    bool IsStageEnable);

/// <summary>
/// The Mic Coach card: the one live proposal for the selected strip, what accepting it will
/// change, and the outcome after the operator clicks. It owns no rules and no writes of its
/// own: <see cref="ProposalEngine.Tick"/> decides, <see cref="ProposalEngine.Accept"/> writes
/// through the guarded render queue, and this class only presents and relays.
///
/// <para><b>One card, three modes.</b> A proposal, an accept result, or a session dismissal
/// note. A result never disappears on the next tick, because "Accepted" vanishing before it is
/// read is how a partial write goes unnoticed. Each mode has an explicit way back to the queue.</para>
/// </summary>
public sealed partial class CoachCardViewModel : ObservableObject
{
    private readonly ProposalEngine _engine;

    private IReadOnlyList<MixProposal> _live = Array.Empty<MixProposal>();
    private MixProposal? _shown;
    private string _deviceId = "";
    private string _deviceName = "";
    private bool _busy;

    private string? _outcomeText;
    private string _dismissedDeviceId = "";
    private ProposalKind _dismissedKind;

    public CoachCardViewModel(ProposalEngine engine)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        AcceptCommand = new AsyncRelayCommand(AcceptAsync, () => IsProposalMode && !_busy);
        DismissCommand = new RelayCommand(Dismiss, () => IsProposalMode);
        CheckAgainCommand = new RelayCommand(CheckAgain, () => IsDismissedMode);
        CloseCommand = new RelayCommand(CloseOverlay, () => !IsProposalMode);
        NextCommand = new RelayCommand(() => Step(1), () => IsProposalMode && _live.Count > 1);
        PreviousCommand = new RelayCommand(() => Step(-1), () => IsProposalMode && _live.Count > 1);
    }

    public ObservableCollection<CoachChangeRow> Changes { get; } = new();

    /// <summary>The accept result, empty unless a result is on screen.</summary>
    public string OutcomeText => _outcomeText ?? "";

    public IAsyncRelayCommand AcceptCommand { get; }

    public IRelayCommand DismissCommand { get; }

    public IRelayCommand CheckAgainCommand { get; }

    public IRelayCommand CloseCommand { get; }

    public IRelayCommand NextCommand { get; }

    public IRelayCommand PreviousCommand { get; }

    // ---------------------------------------------------------------- modes

    [ObservableProperty] private bool _hasCard;
    [ObservableProperty] private bool _isProposalMode;
    [ObservableProperty] private bool _isOutcomeMode;
    [ObservableProperty] private bool _isDismissedMode;

    /// <summary>A result or a dismissal note: the modes that close back to the queue.</summary>
    public bool IsOverlayMode => IsOutcomeMode || IsDismissedMode;

    /// <summary>True when the accept result wrote every field the proposal named.</summary>
    [ObservableProperty] private bool _outcomeApplied;

    [ObservableProperty] private string _kindTitle = "";

    [ObservableProperty] private string _deviceNameText = "";

    [ObservableProperty] private string _reason = "";

    [ObservableProperty] private string _evidence = "";

    [ObservableProperty] private string _pagerText = "";

    [ObservableProperty] private bool _hasPager;

    /// <summary>Set only when accepting turns a stage on that is off right now.</summary>
    [ObservableProperty] private string _stageNote = "";

    [ObservableProperty] private bool _hasStageNote;


    [ObservableProperty] private string _dismissedText = "";

    /// <summary>Other suggestions waiting behind the one on screen, for the result header.</summary>
    [ObservableProperty] private string _waitingText = "";

    [ObservableProperty] private bool _hasWaiting;

    partial void OnIsProposalModeChanged(bool value) => NotifyCommands();
    partial void OnIsOutcomeModeChanged(bool value) => ModeChanged();
    partial void OnIsDismissedModeChanged(bool value) => ModeChanged();

    private void ModeChanged()
    {
        OnPropertyChanged(nameof(IsOverlayMode));
        NotifyCommands();
    }

    private void NotifyCommands()
    {
        AcceptCommand.NotifyCanExecuteChanged();
        DismissCommand.NotifyCanExecuteChanged();
        CheckAgainCommand.NotifyCanExecuteChanged();
        CloseCommand.NotifyCanExecuteChanged();
        NextCommand.NotifyCanExecuteChanged();
        PreviousCommand.NotifyCanExecuteChanged();
    }

    // ---------------------------------------------------------------- refresh

    /// <summary>
    /// Called once a second from the analysis tick, and immediately after a selection change.
    /// <paramref name="nowMs"/> is the engine's clock domain (<see cref="Environment.TickCount64"/>).
    /// </summary>
    public void Refresh(string? deviceId, string? deviceName, IReadOnlyList<MixProposal> proposals, long nowMs)
    {
        deviceId ??= "";
        bool sameDevice = string.Equals(deviceId, _deviceId, StringComparison.Ordinal);
        if (!sameDevice)
        {
            _deviceId = deviceId;
            _shown = null;
            _outcomeText = null;
            OnPropertyChanged(nameof(OutcomeText));
            DismissedText = "";
            _dismissedDeviceId = "";
        }

        _deviceName = string.IsNullOrWhiteSpace(deviceName) ? "the strip" : deviceName;
        DeviceNameText = _deviceName;

        _live = (proposals ?? Array.Empty<MixProposal>())
            .Where(p => string.Equals(p.DeviceId, _deviceId, StringComparison.Ordinal))
            .Where(p => nowMs - p.ObservedAtMs <= ProposalEngine.ProposalTtlMs)
            .OrderBy(p => p.Kind)
            .ToArray();

        UpdateWaiting();

        // A result or a dismissal note holds the card until the operator closes it. A new
        // proposal does not silently replace the news that the last click half worked.
        if (_outcomeText != null)
        {
            ShowOutcome();
            return;
        }

        if (DismissedText.Length > 0)
        {
            ShowDismissed();
            return;
        }

        MixProposal? show = _shown == null ? _live.FirstOrDefault() : FindById(_shown.Id) ?? _live.FirstOrDefault();
        ShowProposal(show);
    }

    private MixProposal? FindById(string id)
    {
        for (int i = 0; i < _live.Count; i++)
        {
            if (string.Equals(_live[i].Id, id, StringComparison.Ordinal)) return _live[i];
        }

        return null;
    }

    private void UpdateWaiting()
    {
        if (_outcomeText != null || DismissedText.Length > 0)
        {
            HasWaiting = _live.Count > 0;
            WaitingText = _live.Count == 1 ? "1 more waiting" : $"{_live.Count} more waiting";
            return;
        }

        HasWaiting = false;
        WaitingText = "";
    }

    private void ShowProposal(MixProposal? proposal)
    {
        _shown = proposal;
        _outcomeText = null;
        OnPropertyChanged(nameof(OutcomeText));

        if (proposal == null)
        {
            Changes.Clear();
            IsProposalMode = false;
            IsOutcomeMode = false;
            IsDismissedMode = false;
            HasCard = false;
            return;
        }

        KindTitle = KindTitleOf(proposal.Kind);
        Reason = proposal.Reason;
        Evidence = proposal.Evidence;

        Changes.Clear();
        bool stageEnable = false;
        string stageWords = "";
        for (int i = 0; i < proposal.Changes.Count; i++)
        {
            FieldChange change = proposal.Changes[i];
            ParamDef? def = StripCatalogue.Find(change.Param);
            bool isEnable = IsStageEnable(change);
            if (isEnable)
            {
                stageEnable = true;
                stageWords = StageWordsOf(change.Param, def);
            }

            Changes.Add(new CoachChangeRow(
                change.Param,
                def?.Label ?? change.Param,
                FormatValue(def, change.Current),
                FormatValue(def, change.Proposed),
                isEnable));
        }

        HasStageNote = stageEnable;
        StageNote = stageEnable ? $"Turns {stageWords} on: it is off now." : "";

        int index = IndexOf(proposal.Id);
        HasPager = _live.Count > 1;
        PagerText = HasPager ? $"{index + 1} of {_live.Count}" : "";

        IsProposalMode = true;
        IsOutcomeMode = false;
        IsDismissedMode = false;
        HasCard = true;
        NotifyCommands();
    }

    private int IndexOf(string id)
    {
        for (int i = 0; i < _live.Count; i++)
        {
            if (string.Equals(_live[i].Id, id, StringComparison.Ordinal)) return i;
        }

        return 0;
    }

    private void ShowOutcome()
    {
        _shown = null;
        Changes.Clear();
        KindTitle = "Accept result";
        Reason = "";
        Evidence = "";
        HasStageNote = false;
        StageNote = "";
        HasPager = false;
        PagerText = "";
        OnPropertyChanged(nameof(OutcomeText));
        IsProposalMode = false;
        IsOutcomeMode = true;
        IsDismissedMode = false;
        HasCard = true;
        NotifyCommands();
    }

    private void ShowDismissed()
    {
        _shown = null;
        Changes.Clear();
        KindTitle = "Coach paused";
        Reason = "";
        Evidence = "";
        HasStageNote = false;
        StageNote = "";
        HasPager = false;
        PagerText = "";
        IsProposalMode = false;
        IsOutcomeMode = false;
        IsDismissedMode = true;
        HasCard = true;
        NotifyCommands();
    }

    // ---------------------------------------------------------------- actions

    private async Task AcceptAsync()
    {
        MixProposal? proposal = _shown;
        if (proposal == null) return;

        _busy = true;
        NotifyCommands();
        try
        {
            AcceptResult result = await _engine.Accept(proposal.Id).ConfigureAwait(true);
            _outcomeText = DescribeOutcome(result, proposal);
            OnPropertyChanged(nameof(OutcomeText));
            OutcomeApplied = result.Status == AcceptStatus.Applied;
        }
        catch (Exception ex)
        {
            _outcomeText = $"The write did not run: {ex.Message}";
            OnPropertyChanged(nameof(OutcomeText));
            OutcomeApplied = false;
        }
        finally
        {
            _busy = false;
        }

        _shown = null;
        _live = _live.Where(p => !string.Equals(p.Id, proposal.Id, StringComparison.Ordinal)).ToArray();
        UpdateWaiting();
        ShowOutcome();
    }

    private void Dismiss()
    {
        MixProposal? proposal = _shown;
        if (proposal == null) return;

        if (_engine.Dismiss(proposal.Id))
        {
            _dismissedDeviceId = proposal.DeviceId;
            _dismissedKind = proposal.Kind;
            DismissedText = $"Mic Coach will not suggest {KindTitleOf(proposal.Kind).ToLowerInvariant()} " +
                            "again this session.";
        }

        _shown = null;
        _live = _live.Where(p => !string.Equals(p.Id, proposal.Id, StringComparison.Ordinal)).ToArray();
        UpdateWaiting();
        ShowDismissed();
    }

    private void CheckAgain()
    {
        if (_dismissedDeviceId.Length > 0) _engine.ReArm(_dismissedDeviceId, _dismissedKind);
        CloseOverlay();
    }

    private void CloseOverlay()
    {
        _outcomeText = null;
        _dismissedDeviceId = "";
        OnPropertyChanged(nameof(OutcomeText));
        DismissedText = "";
        _shown = null;
        UpdateWaiting();
        ShowProposal(_live.FirstOrDefault());
    }

    private void Step(int delta)
    {
        if (_live.Count <= 1 || _shown == null) return;
        int index = IndexOf(_shown.Id) + delta;
        if (index < 0) index = _live.Count - 1;
        if (index >= _live.Count) index = 0;
        ShowProposal(_live[index]);
    }

    // ---------------------------------------------------------------- text

    private string DescribeOutcome(AcceptResult result, MixProposal proposal)
    {
        int total = proposal.Changes.Count;
        switch (result.Status)
        {
            case AcceptStatus.Applied:
                return total == 1
                    ? $"Applied the change to {_deviceName}."
                    : $"Applied all {total} changes to {_deviceName}.";

            case AcceptStatus.Partial:
            {
                string skipped = Labels(result.Skipped);
                return $"Applied {result.Applied.Count} of {total} changes to {_deviceName}. " +
                       $"Skipped {result.Skipped.Count} you had already moved: {skipped}.";
            }

            case AcceptStatus.Skipped:
                return $"Nothing applied: you had already moved " +
                       $"{(result.Skipped.Count == total ? "all of them" : "them")} " +
                       $"({Labels(result.Skipped)}).";

            default:
                return result.Message.Length > 0
                    ? result.Message
                    : "That suggestion expired before the click. Nothing was changed.";
        }
    }

    private static string Labels(IReadOnlyList<FieldChange> changes)
    {
        if (changes.Count == 0) return "none";
        var parts = new List<string>(changes.Count);
        for (int i = 0; i < changes.Count; i++)
        {
            ParamDef? def = StripCatalogue.Find(changes[i].Param);
            parts.Add(def?.Label ?? changes[i].Param);
        }

        return string.Join(", ", parts);
    }

    public static string KindTitleOf(ProposalKind kind) => kind switch
    {
        ProposalKind.Level => "Input level",
        ProposalKind.GateThreshold => "Gate",
        ProposalKind.Loudness => "Loudness",
        ProposalKind.EqTilt => "Equalizer",
        ProposalKind.DeEsser => "De-esser",
        ProposalKind.Compressor => "Compressor",
        _ => "Suggestion",
    };

    private static bool IsStageEnable(FieldChange change) =>
        change.Param.EndsWith(".on", StringComparison.Ordinal) &&
        change.Current < 0.5 && change.Proposed >= 0.5;

    private static string StageWordsOf(string param, ParamDef? def) => param switch
    {
        "comp.on" => "the compressor",
        "deess.on" => "the de-esser",
        "gate.on" => "the gate",
        "hp.on" => "the high-pass filter",
        "lp.on" => "the low-pass filter",
        "denoise.on" => "the denoiser",
        _ => def?.Label.ToLowerInvariant() ?? "the stage",
    };

    /// <summary>
    /// One value in the operator's units. Toggles read On/Off, ratios read 3:1, Hz above a
    /// thousand reads kHz, and dB carries the sign the operator expects to see.
    /// </summary>
    public static string FormatValue(ParamDef? def, double value)
    {
        if (def is { Kind: ControlKind.Toggle }) return value >= 0.5 ? "On" : "Off";
        if (double.IsNaN(value) || double.IsInfinity(value)) return "n/a";

        string unit = def?.Unit ?? "";
        if (unit == ":1")
            return Number(value) + ":1";
        if (unit == "Hz" && Math.Abs(value) >= 1000)
            return Number(value / 1000.0) + " kHz";

        string number = Number(value);
        if (unit == "dB" && value > 0) number = "+" + number;
        return unit.Length == 0 ? number : number + " " + unit;
    }

    private static string Number(double value)
    {
        double rounded = Math.Round(value);
        return Math.Abs(value - rounded) < 0.0005
            ? rounded.ToString("0", CultureInfo.InvariantCulture)
            : value.ToString("0.#", CultureInfo.InvariantCulture);
    }
}
