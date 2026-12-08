using System;
using JockeyBox.Audio.Coach;
using JockeyBox.Audio.Graph;

namespace JockeyBox.ViewModels;

/// <summary>
/// The Mic Coach host: one <see cref="ProposalEngine"/> per running mixer, evaluated from the
/// existing 20 Hz strip tick at 1 Hz, and the card that shows its live proposals.
///
/// <para><b>Why 1 Hz.</b> A proposal is derived from multi-second averages, the engine will not
/// re-propose a kind inside 15 s, and an unaccepted proposal is dead after 30 s. Twenty policy
/// evaluations a second would buy nothing a reader can see: the youngest a proposal can be is
/// unchanged, and expiry would still be noticed on the next tick. One evaluation a second keeps
/// a proposal at most a second stale and rides the tick that already reads the strips, so this
/// adds no timer and no work on the audio thread.</para>
/// </summary>
public partial class MainViewModel
{
    /// <summary>20 Hz strip tick / 20 = the 1 Hz proposal evaluation.</summary>
    private const int CoachTickEvery = 20;

    private int _coachTicks;
    private ProposalEngine? _coachEngine;
    private CoachCardViewModel? _coach;

    /// <summary>The Mic Coach card; null until a mixer exists, which is why the XAML hides it.</summary>
    public CoachCardViewModel? Coach => _coach;

    /// <summary>The running mixer the coach writes through; null in headless test hosts.</summary>
    internal MicMixer? MicBus => _transport?.Engine?.Mics;

    /// <summary>The engine, built once the mixer exists. Internal so the capture harness can seed one.</summary>
    internal ProposalEngine? EnsureCoachEngine()
    {
        MicMixer? mics = MicBus;
        if (mics == null) return null;
        if (_coachEngine == null)
        {
            _coachEngine = new ProposalEngine(
                mics,
                isEngineRunning: () => _transport?.Engine?.IsRunning ?? false);

            _coach = new CoachCardViewModel(_coachEngine);

            // The card's DataContext is bound to this property, and the panel is built
            // before the first tick: without this the binding latches null and the card
            // never appears, however many proposals the engine holds.
            OnPropertyChanged(nameof(Coach));
        }

        return _coachEngine;
    }

    /// <summary>Runs every <see cref="CoachTickEvery"/>th strip tick: evaluate, then show.</summary>
    private void CoachTick(MicMixer mics)
    {
        ProposalEngine engine = EnsureCoachEngine()!;
        var strips = mics.Strips;
        for (int i = 0; i < strips.Count; i++)
        {
            string id = strips[i].DeviceId ?? "";
            if (id.Length == 0) continue;
            if (mics.Coach.SnapshotFor(id) is { } snapshot) engine.Tick(id, snapshot);
        }

        RefreshCoachCard();
    }

    /// <summary>Re-reads the selected strip's live proposals, without evaluating.</summary>
    internal void RefreshCoachCard()
    {
        if (_coach == null || _coachEngine == null) return;

        string id = SelectedMicStrip?.DeviceId ?? "";
        _coach.Refresh(id, SelectedMicStrip?.Name, _coachEngine.LiveProposals(id), Environment.TickCount64);
    }
}
