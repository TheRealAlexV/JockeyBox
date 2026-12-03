using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using JockeyBox.Audio.Coach;
using JockeyBox.Audio.Graph;
using JockeyBox.Dsp;
using JockeyBox.Dsp.Analysis;
using JockeyBox.Dsp.Coach;
using JockeyBox.ViewModels;
using JockeyBox.Views;
using Xunit;

namespace JockeyBox.Tests;

/// <summary>
/// The Mic Coach card as behaviour and as geometry: it lists every field a proposal moves,
/// names the fields a partial accept skipped, keeps a dismissal reversible, stops showing a
/// proposal the engine has expired, and stays inside the height the strip rack can give it.
/// <para>
/// The accept tests drive the real engine and the real guarded write. The audio comparison is
/// the proof that an accepted gain reaches the render path: the same constant source is
/// rendered before and after, and the samples change by the proposed ratio.
/// </para>
/// </summary>
[Collection(UiThreadCollection.Name)]
public sealed class CoachCardTests
{
    private const string Device = "capture:coach-card";
    private const int Block = 480;

    [Fact]
    public void Card_lists_every_field_and_says_when_a_stage_will_turn_on()
    {
        var (mixer, engine, clock) = New();
        CompressorBaseline(mixer);
        engine.Tick(Device, LoudAndPeaky());

        var card = new CoachCardViewModel(engine);
        card.Refresh(Device, "Test mic", engine.LiveProposals(Device), clock.Now);

        MixProposal proposal = Assert.Single(engine.LiveProposals(Device));
        Assert.True(card.IsProposalMode);
        Assert.Equal("Compressor", card.KindTitle);
        Assert.Equal(proposal.Changes.Count, card.Changes.Count);
        Assert.Equal(proposal.Changes.Count, card.Changes.Select(c => c.Param).Distinct().Count());
        Assert.All(card.Changes, row => Assert.False(string.IsNullOrWhiteSpace(row.ProposedText)));

        CoachChangeRow enable = Assert.Single(card.Changes, c => c.Param == "comp.on");
        Assert.Equal("Off", enable.CurrentText);
        Assert.Equal("On", enable.ProposedText);
        Assert.True(enable.IsStageEnable);
        Assert.True(card.HasStageNote);
        Assert.Contains("compressor", card.StageNote);
        mixer.Dispose();
    }

    [Fact]
    public async Task Accept_reports_applied_and_the_rendered_audio_changes()
    {
        var (mixer, engine, clock) = New();
        engine.Tick(Device, Quiet());

        var card = new CoachCardViewModel(engine);
        card.Refresh(Device, "Test mic", engine.LiveProposals(Device), clock.Now);
        Assert.Equal("Input level", card.KindTitle);

        var rec = new float[Block * 2];
        var monitor = new float[Block * 2];
        double before = Rms(mixer, rec, monitor);
        Assert.True(before > 0.01, $"the constant source should make signal, got {before}");

        Task accept = card.AcceptCommand.ExecuteAsync(null);
        mixer.Render(Block, rec, monitor, 2); // drains the queued guarded write
        await accept;
        for (int i = 0; i < 8; i++) mixer.Render(Block, rec, monitor, 2);

        Assert.True(card.IsOutcomeMode);
        Assert.True(card.OutcomeApplied);
        Assert.Contains("Applied", card.OutcomeText);
        Assert.DoesNotContain("Skipped", card.OutcomeText);

        double after = Rms(mixer, rec, monitor);
        Assert.True(after > before * 1.6,
            $"accepted gain should raise the rendered level: before {before:0.0000}, after {after:0.0000}");
        mixer.Dispose();
    }

    [Fact]
    public async Task Partial_accept_names_the_field_the_operator_moved()
    {
        var (mixer, engine, clock) = New();
        CompressorBaseline(mixer);
        engine.Tick(Device, LoudAndPeaky());

        var card = new CoachCardViewModel(engine);
        card.Refresh(Device, "Test mic", engine.LiveProposals(Device), clock.Now);
        int total = card.Changes.Count;
        Assert.True(total >= 5, $"the compressor proposal should be multi-field, got {total}");

        // The operator moves Attack after the proposal is made.
        mixer.ApplyGuarded(Device, new[] { new FieldWrite("comp.attack", null, 25) }, null, null, null);
        mixer.Commands.Drain();

        Task accept = card.AcceptCommand.ExecuteAsync(null);
        mixer.Render(Block, new float[Block * 2], new float[Block * 2], 2);
        await accept;

        Assert.True(card.IsOutcomeMode);
        Assert.False(card.OutcomeApplied);
        Assert.Contains($"Applied {total - 1} of {total}", card.OutcomeText);
        Assert.Contains("Skipped", card.OutcomeText);
        Assert.Contains("Attack", card.OutcomeText);
        Assert.Equal(25.0, Live(mixer).Compressor.AttackMs);
        mixer.Dispose();
    }

    [Fact]
    public void Dismiss_pauses_the_kind_and_check_again_re_arms_it()
    {
        var (mixer, engine, clock) = New();
        engine.Tick(Device, Quiet());

        var card = new CoachCardViewModel(engine);
        card.Refresh(Device, "Test mic", engine.LiveProposals(Device), clock.Now);
        string id = engine.LiveProposals(Device).Single().Id;

        card.DismissCommand.Execute(null);
        Assert.True(card.IsDismissedMode);
        Assert.Contains("will not suggest", card.DismissedText);
        Assert.Empty(engine.LiveProposals(Device));

        clock.Now += ProposalEngine.ReProposeCooldownMs + 1;
        engine.Tick(Device, Quiet());
        Assert.Empty(engine.LiveProposals(Device));

        card.CheckAgainCommand.Execute(null);
        Assert.False(card.IsDismissedMode);

        engine.Tick(Device, Quiet());
        Assert.Single(engine.LiveProposals(Device));
        Assert.NotEmpty(id);
        mixer.Dispose();
    }

    [Fact]
    public void A_proposal_past_its_ttl_is_not_shown()
    {
        var (mixer, engine, clock) = New();
        engine.Tick(Device, Quiet());
        MixProposal proposal = engine.LiveProposals(Device).Single();

        var card = new CoachCardViewModel(engine);
        card.Refresh(Device, "Test mic", engine.LiveProposals(Device),
            proposal.ObservedAtMs + ProposalEngine.ProposalTtlMs + 1);

        Assert.False(card.HasCard);
        Assert.False(card.IsProposalMode);
        Assert.Empty(card.Changes);
        mixer.Dispose();
    }

    [Fact]
    public async Task Not_live_accept_says_expired_rather_than_applied()
    {
        var (mixer, engine, clock) = New();
        engine.Tick(Device, Quiet());
        var card = new CoachCardViewModel(engine);
        card.Refresh(Device, "Test mic", engine.LiveProposals(Device), clock.Now);

        clock.Now += ProposalEngine.ProposalTtlMs + 1;
        engine.Expire();

        Task accept = card.AcceptCommand.ExecuteAsync(null);
        mixer.Commands.Drain();
        await accept;

        Assert.True(card.IsOutcomeMode);
        Assert.Contains("expired", card.OutcomeText);
        Assert.Contains("Nothing was changed", card.OutcomeText);
        mixer.Dispose();
    }

    [Fact]
    public void The_card_is_one_scroll_region_and_fits_the_rack()
    {
        UiThread.Run(() =>
        {
            // The card's XAML names the app's brushes, which the test host has not merged.
            var app = System.Windows.Application.Current!;
            if (app.Resources.MergedDictionaries.Count == 0)
                app.Resources.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri("/JockeyBox;component/Themes/Dark.xaml", UriKind.Relative),
                });

            var (mixer, engine, clock) = New();
            CompressorBaseline(mixer);
            engine.Tick(Device, LoudAndPeaky());
            var vm = new CoachCardViewModel(engine);
            vm.Refresh(Device, "Test mic", engine.LiveProposals(Device), clock.Now);
            Assert.True(vm.IsProposalMode);

            var card = new CoachCard { DataContext = vm };
            card.Measure(new Size(396, double.PositiveInfinity));
            card.Arrange(new Rect(0, 0, 396, card.DesiredSize.Height));
            card.UpdateLayout();

            // The panel frame never scrolls; the body is the one region allowed to.
            var scrollers = Descendants<ScrollViewer>(card).ToList();
            Assert.Single(scrollers);
            Assert.Equal("CoachBody", scrollers[0].Name);

            // 396 px wide is the dock's rack lane; the card must stay inside the ~200 px the
            // 620 px-tall window's 474 px DockBody leaves after the 256.7 px of rack.
            Assert.InRange(card.ActualHeight, 80, 205);
            Assert.Equal(0.0, scrollers[0].ScrollableHeight, 1);

            mixer.Dispose();
        });
    }

    [Fact]
    public void At_two_hundred_percent_the_card_wraps_inside_itself()
    {
        UiThread.Run(() =>
        {
            var app = System.Windows.Application.Current!;
            if (app.Resources.MergedDictionaries.Count == 0)
                app.Resources.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri("/JockeyBox;component/Themes/Dark.xaml", UriKind.Relative),
                });

            var (mixer, engine, clock) = New();
            CompressorBaseline(mixer);
            engine.Tick(Device, LoudAndPeaky());
            var vm = new CoachCardViewModel(engine);
            vm.Refresh(Device, "Test mic", engine.LiveProposals(Device), clock.Now);

            // 1400 px at 200% is still 1400 DIPs of window, but the operator reads a
            // 700-DIP page: the rack lane is ~190 DIPs. Nothing may overflow sideways.
            var card = new CoachCard { DataContext = vm };
            card.Measure(new Size(190, double.PositiveInfinity));
            card.Arrange(new Rect(0, 0, 190, card.DesiredSize.Height));
            card.UpdateLayout();

            var scroller = Assert.Single(Descendants<ScrollViewer>(card));
            Assert.Equal(0.0, scroller.ScrollableWidth, 1);
            Assert.InRange(card.ActualHeight, 80, 215);

            foreach (Button button in Descendants<Button>(card))
            {
                if (!button.IsVisible) continue;
                Point corner = button.TransformToAncestor(card).Transform(new Point(button.ActualWidth, 0));
                Assert.True(corner.X <= 190.5, $"{button.Name} ends at {corner.X:0.0} of 190");
            }

            mixer.Dispose();
        });
    }

    // ---------------------------------------------------------------- fixtures

    private static (MicMixer Mixer, ProposalEngine Engine, ManualClock Clock) New()
    {
        var mixer = new MicMixer();
        mixer.SetStrips(new[] { new MicStrip(Device, new TestAudio.ConstantMic(0.1f)) });
        mixer.MixerEnabled = true;
        mixer.Commands.Drain();

        var clock = new ManualClock();
        var engine = new ProposalEngine(mixer, CoachSettings.Default, () => clock.Now);
        return (mixer, engine, clock);
    }

    private static void CompressorBaseline(MicMixer mixer)
    {
        mixer.ApplyGuarded(Device, new[]
        {
            new FieldWrite("comp.on", null, 0),
            new FieldWrite("comp.threshold", null, -40),
            new FieldWrite("comp.ratio", null, 8),
            new FieldWrite("comp.attack", null, 30),
            new FieldWrite("comp.release", null, 300),
            new FieldWrite("comp.knee", null, 0),
        }, null, null, null);
        mixer.Commands.Drain();
    }

    private static StripParameters Live(MicMixer mixer) => mixer.SnapshotStrips()[Device];

    private static double Rms(MicMixer mixer, float[] recording, float[] monitor)
    {
        mixer.Render(Block, recording, monitor, 2);
        double sum = 0;
        for (int i = 0; i < recording.Length; i++) sum += recording[i] * recording[i];
        return Math.Sqrt(sum / recording.Length);
    }

    /// <summary>8 dB under target, no stage states: the gain kind and nothing else.</summary>
    private static AnalysisSnapshot Quiet() => Snap(shortTerm: -24, speech: 0.8);

    /// <summary>On target but crest-heavy with a known p95: the compressor kind.</summary>
    private static AnalysisSnapshot LoudAndPeaky() => Snap(
        shortTerm: -16, crest: 19, momentaryP95: -12, momentaryP95Known: true, speech: 0.8);

    private static AnalysisSnapshot Snap(
        double shortTerm,
        double crest = double.NaN,
        double momentaryP95 = double.NaN,
        bool momentaryP95Known = false,
        double speech = double.NaN) => new(
        version: 1, timestampMs: 1_000_000, framesProcessed: 480L * 400,
        momentaryLufs: -12, shortTermLufs: shortTerm, integratedLufs: double.NaN,
        integratedMeaningful: false, truePeakDbtp: -3, samplePeakDbfs: -6,
        noiseFloorDbfs: double.NaN, noiseFloorKnown: false, crestFactorDb: crest,
        speechFraction: speech, speechKnown: true,
        gateOpenRatio: 0.7, stageStateKnown: true,
        momentaryP95Lufs: momentaryP95, momentaryP95Known: momentaryP95Known);

    private static System.Collections.Generic.IEnumerable<T> Descendants<T>(DependencyObject root)
        where T : DependencyObject
    {
        int count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (T nested in Descendants<T>(child)) yield return nested;
        }
    }

    private sealed class ManualClock
    {
        public long Now { get; set; } = 2_000_000;
    }
}
