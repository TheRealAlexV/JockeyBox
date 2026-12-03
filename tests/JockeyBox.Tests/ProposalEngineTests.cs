using System;
using System.Linq;
using System.Threading.Tasks;
using JockeyBox.Audio.Coach;
using JockeyBox.Audio.Graph;
using JockeyBox.Dsp;
using JockeyBox.Dsp.Analysis;
using JockeyBox.Dsp.Coach;
using Xunit;

namespace JockeyBox.Tests;

/// <summary>
/// The proposal engine's lifecycle: it never writes on its own, accept is a guarded one-field
/// write, a moved field is skipped, and dismissal, expiry and rate limits keep it quiet.
/// </summary>
public sealed class ProposalEngineTests
{
    private const string Device = "capture:coach-test";
    private const int Rate = 48_000;

    [Fact]
    public void Tick_proposes_but_never_writes()
    {
        var (mixer, engine, _) = New();
        StripParameters before = Live(mixer);

        engine.Tick(Device, Snap(shortTerm: -28));

        Assert.Single(engine.LiveProposals(Device));
        Assert.Equal(before, Live(mixer));
        mixer.Dispose();
    }

    [Fact]
    public async Task Accept_applies_exactly_the_proposed_field()
    {
        var (mixer, engine, _) = New();
        StripParameters before = Live(mixer);

        engine.Tick(Device, Snap(shortTerm: -28));
        MixProposal proposal = engine.LiveProposals(Device).Single();

        Task<AcceptResult> task = engine.Accept(proposal.Id);
        mixer.Commands.Drain();
        AcceptResult result = await task;

        Assert.Equal(AcceptStatus.Applied, result.Status);
        StripParameters after = Live(mixer);
        Assert.Equal(proposal.Proposed, after.InputGainDb);
        Assert.Equal(before.Eq, after.Eq);
        Assert.Equal(before.Gate, after.Gate);
        Assert.Equal(before.Compressor, after.Compressor);
        Assert.Empty(engine.LiveProposals(Device));
        mixer.Dispose();
    }

    [Fact]
    public async Task An_accepted_gain_changes_the_rendered_audio()
    {
        var (mixer, engine, _) = New();
        var recording = new float[AudioEngine.BlockFrames * AudioEngine.Channels];
        var monitor = new float[recording.Length];
        mixer.Render(AudioEngine.BlockFrames, recording, monitor, AudioEngine.Channels);
        float before = recording[400 * AudioEngine.Channels];

        engine.Tick(Device, Snap(shortTerm: -28));
        MixProposal proposal = engine.LiveProposals(Device).Single();
        Task<AcceptResult> task = engine.Accept(proposal.Id);
        mixer.Commands.Drain();
        await task;

        Array.Clear(recording);
        Array.Clear(monitor);
        mixer.Render(AudioEngine.BlockFrames, recording, monitor, AudioEngine.Channels);
        float after = recording[400 * AudioEngine.Channels];

        Assert.InRange(before, 0.09f, 0.11f);
        Assert.True(after > before * 2f, $"accepted gain did not reach the audio: {before} -> {after}");
        mixer.Dispose();
    }

    [Fact]
    public async Task Accept_after_the_operator_moved_the_field_skips_and_keeps_the_move()
    {
        var (mixer, engine, _) = New();
        engine.Tick(Device, Snap(shortTerm: -28));
        MixProposal proposal = engine.LiveProposals(Device).Single();
        Assert.Equal(0, proposal.Current);

        // The operator moves the same field after the proposal was shown.
        mixer.ApplyGuarded(Device, new[] { new FieldWrite("in.gain", null, 3) }, null, null);
        mixer.Commands.Drain();
        Assert.Equal(3, Live(mixer).InputGainDb);

        Task<AcceptResult> task = engine.Accept(proposal.Id);
        mixer.Commands.Drain();
        AcceptResult result = await task;

        Assert.Equal(AcceptStatus.Skipped, result.Status);
        Assert.Equal(3, Live(mixer).InputGainDb);
        Assert.NotEqual(proposal.Proposed, Live(mixer).InputGainDb);
        mixer.Dispose();
    }

    [Fact]
    public async Task Accept_after_the_operator_moves_an_eq_band_skips_and_keeps_the_move()
    {
        var (mixer, engine, _) = New();
        engine.Tick(Device, Snap(shortTerm: -16, spectralKnown: true, band250: 6, band500: 0, band1k: 0, band2k: 0));
        MixProposal proposal = engine.LiveProposals(Device).Single(p => p.Param == "eq.band3");
        Assert.Equal(0, proposal.Current);
        Assert.Equal(-3, proposal.Proposed);

        // The operator moves the same band after the proposal was shown.
        mixer.ApplyGuarded(Device, new[] { new FieldWrite("eq.band3", null, 1.5) }, null, null);
        mixer.Commands.Drain();
        Assert.Equal(1.5, Live(mixer).Eq.Gain250Db);

        Task<AcceptResult> task = engine.Accept(proposal.Id);
        mixer.Commands.Drain();
        AcceptResult result = await task;

        Assert.Equal(AcceptStatus.Skipped, result.Status);
        Assert.Equal(1.5, Live(mixer).Eq.Gain250Db);
        mixer.Dispose();
    }

    [Fact]
    public async Task A_proposal_cannot_be_accepted_twice_even_from_two_threads()
    {
        var (mixer, engine, _) = New();
        engine.Tick(Device, Snap(shortTerm: -28));
        MixProposal proposal = engine.LiveProposals(Device).Single();

        Task<AcceptResult> first = Task.Run(() => engine.Accept(proposal.Id));
        Task<AcceptResult> second = Task.Run(() => engine.Accept(proposal.Id));
        var both = Task.WhenAll(first, second);
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while (!both.IsCompleted && DateTime.UtcNow < deadline)
        {
            mixer.Commands.Drain();
            await Task.Delay(1);
        }

        Assert.True(both.IsCompleted, "accept tasks never completed");
        AcceptResult[] results = await both;
        Assert.Contains(results, r => r.Status == AcceptStatus.NotLive);
        Assert.Single(results, r => r.Status != AcceptStatus.NotLive);
        Assert.Equal(proposal.Proposed, Live(mixer).InputGainDb);
        mixer.Dispose();
    }

    [Fact]
    public async Task Accept_of_an_unknown_id_is_not_live()
    {
        var (mixer, engine, _) = New();
        AcceptResult result = await engine.Accept("no-such-proposal");
        Assert.Equal(AcceptStatus.NotLive, result.Status);
        mixer.Dispose();
    }

    [Fact]
    public void Dismiss_silences_the_kind_for_the_session_until_rearmed()
    {
        var (mixer, engine, clock) = New();
        engine.Tick(Device, Snap(shortTerm: -28));
        MixProposal proposal = engine.LiveProposals(Device).Single();
        Assert.True(engine.Dismiss(proposal.Id));

        clock.Now += 10 * 60_000;
        engine.Tick(Device, Snap(shortTerm: -28));
        Assert.Empty(engine.LiveProposals(Device));

        engine.ReArm(Device, ProposalKind.Level);
        engine.Tick(Device, Snap(shortTerm: -28));
        Assert.Single(engine.LiveProposals(Device));
        mixer.Dispose();
    }

    [Fact]
    public void An_unaccepted_proposal_expires()
    {
        var (mixer, engine, clock) = New();
        engine.Tick(Device, Snap(shortTerm: -28));
        Assert.Single(engine.LiveProposals(Device));

        clock.Now += ProposalEngine.ProposalTtlMs + 1;
        Assert.Empty(engine.LiveProposals(Device));
        mixer.Dispose();
    }

    [Fact]
    public void The_cooldown_blocks_a_second_proposal_of_the_same_kind()
    {
        var (mixer, engine, clock) = New();
        engine.Tick(Device, Snap(shortTerm: -28));
        Assert.Equal(12, engine.LiveProposals(Device).Single().Proposed);

        clock.Now += ProposalEngine.ReProposeCooldownMs - 1;
        engine.Tick(Device, Snap(shortTerm: -20));

        MixProposal still = engine.LiveProposals(Device).Single();
        Assert.Equal(12, still.Proposed);
        mixer.Dispose();
    }

    [Fact]
    public void A_new_proposal_replaces_the_live_one_for_the_same_parameter()
    {
        var (mixer, engine, clock) = New();
        engine.Tick(Device, Snap(shortTerm: -28));
        Assert.Equal(12, engine.LiveProposals(Device).Single().Proposed);

        clock.Now += ProposalEngine.ReProposeCooldownMs + 1;
        engine.Tick(Device, Snap(shortTerm: -20));

        MixProposal only = engine.LiveProposals(Device).Single();
        Assert.Equal(4, only.Proposed);
        mixer.Dispose();
    }

    [Fact]
    public void Gate_and_gain_proposals_coexist_because_they_target_different_parameters()
    {
        var (mixer, engine, _) = New(gateOn: true, gateDb: -40);
        engine.Tick(Device, Snap(shortTerm: -28, noiseFloor: -62, noiseKnown: true));

        MixProposal[] live = engine.LiveProposals(Device).ToArray();
        Assert.Equal(2, live.Length);
        Assert.Contains(live, p => p.Param == "gate.threshold");
        Assert.Contains(live, p => p.Param == "in.gain");
        mixer.Dispose();
    }

    [Fact]
    public void A_well_set_up_strip_produces_no_proposals()
    {
        var (mixer, engine, _) = New(gateOn: true, gateDb: -54);
        engine.Tick(Device, Snap(
            shortTerm: -16.1, integrated: -16.2, integratedMeaningful: true,
            noiseFloor: -62, noiseKnown: true));
        Assert.Empty(engine.LiveProposals(Device));
        mixer.Dispose();
    }

    private static (MicMixer Mixer, ProposalEngine Engine, ManualClock Clock) New(
        bool gateOn = false, double gateDb = -40)
    {
        var mixer = new MicMixer();
        mixer.SetStrips(new[] { new MicStrip(Device, new TestAudio.ConstantMic(0.1f)) });
        mixer.MixerEnabled = true;
        mixer.Commands.Drain();
        mixer.ApplyGuarded(
            Device,
            new[]
            {
                new FieldWrite("gate.on", null, gateOn ? 1 : 0),
                new FieldWrite("gate.threshold", null, gateDb),
            },
            null,
            null);
        mixer.Commands.Drain();

        var clock = new ManualClock();
        var engine = new ProposalEngine(mixer, CoachSettings.Default, () => clock.Now);
        return (mixer, engine, clock);
    }

    private static StripParameters Live(MicMixer mixer) => mixer.SnapshotStrips()[Device];

    private static AnalysisSnapshot Snap(
        double shortTerm = -16.0,
        double integrated = -16.0,
        bool integratedMeaningful = false,
        double noiseFloor = -70,
        bool noiseKnown = false,
        bool spectralKnown = false,
        double band250 = 0,
        double band500 = 0,
        double band1k = 0,
        double band2k = 0,
        double band4k = 0,
        double band8k = 0) =>
        new(
            version: 1,
            timestampMs: 10_000,
            framesProcessed: Rate * 10,
            momentaryLufs: shortTerm,
            shortTermLufs: shortTerm,
            integratedLufs: integrated,
            integratedMeaningful: integratedMeaningful,
            truePeakDbtp: -6,
            samplePeakDbfs: -6,
            noiseFloorDbfs: noiseFloor,
            noiseFloorKnown: noiseKnown,
            crestFactorDb: 10,
            band250HzDb: band250,
            band500HzDb: band500,
            band1kHzDb: band1k,
            band2kHzDb: band2k,
            band4kHzDb: band4k,
            band8kHzDb: band8k,
            spectralBandsKnown: spectralKnown,
            speechFraction: 0.8,
            speechKnown: true,
            compressorGainReductionMeanDb: 0,
            gateOpenRatio: 1.0,
            stageStateKnown: true);

    private sealed class ManualClock
    {
        public long Now { get; set; }
    }
}
