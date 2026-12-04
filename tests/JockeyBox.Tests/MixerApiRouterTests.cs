using System.IO;
using System.Text.Json;
using JockeyBox.Api;
using JockeyBox.Audio.Graph;
using JockeyBox.Dsp;
using JockeyBox.ViewModels;

namespace JockeyBox.Tests;

/// <summary>
/// The mixer router's write path, exercised on the render queue without a listener or a
/// device. The bugs these pin: a whole-record write loses a concurrent write to another
/// field, and a 202 that echoes a record the render thread has not applied yet is a lie.
/// </summary>
public sealed class MixerApiRouterTests
{
    private const int BlockFrames = 480;
    private const string Device = "capture:test-device";
    private static readonly string Slug = DeviceControlId.Slug(Device);

    private static MicMixer NewMixer()
    {
        var mixer = new MicMixer();
        mixer.SetStrips(new[] { new MicStrip(Device, new TestAudio.ConstantMic(0.1f)) });
        return mixer;
    }

    private static MixerApiRouter NewRouter(MicMixer mixer) =>
        new(mixer, Path.Combine(Path.GetTempPath(), "jb-mixer-" + Guid.NewGuid().ToString("N")));

    private static StripParameters Live(MicMixer mixer) => mixer.SnapshotStrips()[Device];

    private static void Drain(MicMixer mixer) => mixer.Commands.Drain();

    [Fact]
    public void Two_writes_to_different_fields_in_one_block_both_land()
    {
        using var mixer = NewMixer();
        var router = NewRouter(mixer);

        // Both requests are built and queued before either is applied. A whole-record write
        // built its record from the same neutral snapshot twice and lost the first field.
        var first = router.Handle("PUT", $"/mixer/strips/{Slug}", """{"eq.band0": 5}""");
        var second = router.Handle("PUT", $"/mixer/strips/{Slug}", """{"hp.freq": 120}""");

        Assert.Equal(202, first.Status);
        Assert.Equal(202, second.Status);

        Drain(mixer);

        StripParameters live = Live(mixer);
        Assert.Equal(5, live.Eq.Gain31Db);
        Assert.Equal(120, live.HighPass.FrequencyHz);
    }

    [Fact]
    public void One_field_write_persists_the_applied_record_not_the_previous_one()
    {
        string directory = Path.Combine(Path.GetTempPath(), "jb-persist-" + Guid.NewGuid().ToString("N"));
        var store = new MixerSettingsStore(directory);
        using var mixer = NewMixer();
        var router = new MixerApiRouter(mixer, directory);

        var response = router.Handle("PUT", $"/mixer/strips/{Slug}", """{"eq.band0": 5}""");
        Assert.Equal(202, response.Status);

        // Let the writer save its first (stale) snapshot before the render thread applies the
        // write. That is the exact order the old code lost: it wrote the pre-apply map, found
        // nothing else pending, and returned while the apply was still queued behind it.
        Assert.True(WaitFor(() => File.Exists(store.FilePath)),
            "the writer never saved a first snapshot");

        Drain(mixer);
        Assert.Equal(5, Live(mixer).Eq.Gain31Db);

        Assert.True(WaitFor(() =>
        {
            MixerSettingsLoad load = store.Load();
            return load.Devices.TryGetValue(Device, out StripParameters parameters) &&
                   parameters.Eq.Gain31Db == 5;
        }), "the record the render thread applied was never persisted");

        Assert.Equal(5, store.Load().Devices[Device].Eq.Gain31Db);
    }

    [Fact]
    public void A_burst_inside_the_debounce_window_persists_the_last_value()
    {
        string directory = Path.Combine(Path.GetTempPath(), "jb-burst-" + Guid.NewGuid().ToString("N"));
        var store = new MixerSettingsStore(directory);
        using var mixer = NewMixer();
        var router = new MixerApiRouter(mixer, directory);

        Assert.Equal(202, router.Handle("PUT", $"/mixer/strips/{Slug}", """{"eq.band0": 1}""").Status);
        Assert.Equal(202, router.Handle("PUT", $"/mixer/strips/{Slug}", """{"eq.band0": 2}""").Status);
        Assert.Equal(202, router.Handle("PUT", $"/mixer/strips/{Slug}", """{"eq.band0": 3}""").Status);

        Assert.True(WaitFor(() => File.Exists(store.FilePath)),
            "the writer never saved a first snapshot");

        // All three land in one drain, inside the 500 ms coalescing window.
        Drain(mixer);
        Assert.Equal(3, Live(mixer).Eq.Gain31Db);

        Assert.True(WaitFor(() =>
        {
            MixerSettingsLoad load = store.Load();
            return load.Devices.TryGetValue(Device, out StripParameters parameters) &&
                   parameters.Eq.Gain31Db == 3;
        }), "the last value of the burst was never persisted");
    }

    private static bool WaitFor(Func<bool> condition, int milliseconds = 4000)
    {
        long deadline = Environment.TickCount64 + milliseconds;
        while (Environment.TickCount64 < deadline)
        {
            if (condition()) return true;
            Thread.Sleep(10);
        }

        return condition();
    }

    [Fact]
    public void ApplyGuarded_with_no_writes_still_completes()
    {
        using var mixer = NewMixer();
        int calls = 0;

        mixer.ApplyGuarded(
            Device, Array.Empty<FieldWrite>(), null, null, (_, _) => calls++);
        Drain(mixer);

        Assert.Equal(1, calls);
    }

    [Fact]
    public void ApplyGuarded_skips_a_field_moved_away_from_expected_and_applies_the_rest()
    {
        using var mixer = NewMixer();
        Dance(mixer, "eq.band0", 4); // live value moves away from the undo's expectation

        var skipped = new List<FieldWrite>();
        mixer.ApplyGuarded(
            Device,
            new[]
            {
                new FieldWrite("eq.band0", 0, -3),   // expects 0, live is 4: must skip
                new FieldWrite("hp.freq", null, 90), // unconditional: must apply
            },
            skipped.AddRange);

        Drain(mixer);

        StripParameters live = Live(mixer);
        Assert.Equal(4, live.Eq.Gain31Db);
        Assert.Equal(90, live.HighPass.FrequencyHz);
        FieldWrite skip = Assert.Single(skipped);
        Assert.Equal("eq.band0", skip.Param);
    }

    [Fact]
    public void ApplyGuarded_to_an_absent_strip_reports_the_neutral_record()
    {
        using var mixer = NewMixer();
        StripParameters? completed = null;
        IReadOnlyList<FieldWrite>? skipped = null;
        int calls = 0;
        var write = new FieldWrite("eq.band0", null, -3);

        mixer.ApplyGuarded(
            "no-such-device",
            new[] { write },
            null,
            null,
            (parameters, notApplied) =>
            {
                calls++;
                completed = parameters;
                skipped = notApplied;
            });

        Drain(mixer);

        Assert.Equal(1, calls);
        Assert.NotNull(skipped);
        FieldWrite only = Assert.Single(skipped!);
        Assert.Equal("eq.band0", only.Param);
        Assert.True(completed.HasValue);
        Assert.Equal(StripParameters.Neutral, completed.Value);
    }

    [Fact]
    public void Expected_null_always_writes_even_when_the_live_value_differs()
    {
        using var mixer = NewMixer();
        Dance(mixer, "eq.band1", 7);

        mixer.ApplyGuarded(Device, new[] { new FieldWrite("eq.band1", null, -2) });
        Drain(mixer);

        Assert.Equal(-2, Live(mixer).Eq.Gain63Db);
    }

    [Fact]
    public void A_guarded_undo_does_not_resurrect_the_field_the_ui_just_moved()
    {
        using var mixer = NewMixer();
        var strip = new MicChannelStripViewModel(Device, "Test", (id, write) =>
            mixer.ApplyGuarded(id, new[] { write }));
        strip.Apply(Live(mixer));

        // The operator's slider and an undo are queued in the same block: the slider moves
        // eq.band0 0 -> 5, and the undo wants to put back -3 only if the field is still 0.
        strip.Eq31Db = 5;
        mixer.ApplyGuarded(Device, new[] { new FieldWrite("eq.band0", 0, -3) });

        Drain(mixer);

        Assert.Equal(5, Live(mixer).Eq.Gain31Db);
    }

    [Fact]
    public void Every_advertised_control_id_resolves_to_a_writable_catalogue_entry()
    {
        using var mixer = NewMixer();
        var router = NewRouter(mixer);

        var outcome = router.Handle("GET", "/mixer/controls", null);
        Assert.Equal(200, outcome.Status);

        using var document = JsonDocument.Parse(outcome.Json);
        JsonElement controls = document.RootElement.GetProperty("controls");
        int advertised = 0;

        foreach (JsonElement control in controls.EnumerateArray())
        {
            string id = control.GetProperty("id").GetString()!;
            string[] parts = id.Split('.');
            Assert.Equal("mic", parts[0]);
            Assert.Equal(DeviceControlId.SlugLength, parts[1].Length);

            string parameter = string.Join('.', parts.Skip(2));
            ParamDef? def = StripCatalogue.Find(parameter);
            Assert.NotNull(def);
            Assert.Equal(def!.Name, parameter);
            advertised++;
        }

        Assert.Equal(StripCatalogue.All.Count, advertised);
    }

    [Fact]
    public void The_202_reports_the_queued_writes_not_a_stale_record_echo()
    {
        using var mixer = NewMixer();
        var router = NewRouter(mixer);

        var outcome = router.Handle("PUT", $"/mixer/strips/{Slug}", """{"eq.band0": 5, "hp.on": true}""");

        Assert.Equal(202, outcome.Status);
        using var document = JsonDocument.Parse(outcome.Json);
        JsonElement root = document.RootElement;

        Assert.Equal(2, root.GetProperty("queued").GetInt32());
        JsonElement writes = root.GetProperty("writes");
        Assert.Equal(2, writes.GetArrayLength());

        var byId = writes.EnumerateArray().ToDictionary(
            w => w.GetProperty("id").GetString()!,
            w => w,
            StringComparer.Ordinal);

        Assert.Equal(5, byId["eq.band0"].GetProperty("value").GetDouble());
        Assert.Equal("queued", byId["eq.band0"].GetProperty("outcome").GetString());
        Assert.True(byId["hp.on"].GetProperty("value").GetBoolean());

        // Nothing was applied when the response was written, and the response does not claim
        // otherwise: no whole-record echo, and the live value is still the old one.
        Assert.False(root.TryGetProperty("applied", out _));
        Assert.Equal(0, Live(mixer).Eq.Gain31Db);

        Drain(mixer);
        Assert.Equal(5, Live(mixer).Eq.Gain31Db);
    }

    [Fact]
    public void A_guarded_in_gain_write_changes_the_audible_level()
    {
        using var mixer = NewMixer();
        mixer.MixerEnabled = true;
        var router = NewRouter(mixer);
        var recording = new float[BlockFrames * 2];
        var monitor = new float[BlockFrames * 2];

        mixer.Render(BlockFrames, recording, monitor, channels: 2);
        float before = Peak(recording);

        var outcome = router.Handle("PUT", $"/mixer/strips/{Slug}", """{"in.gain": 6}""");
        Assert.Equal(202, outcome.Status);

        Drain(mixer);
        Assert.Equal(6, Live(mixer).InputGainDb);

        mixer.Render(BlockFrames, recording, monitor, channels: 2);
        float after = Peak(recording);

        Assert.True(Math.Abs(after / before - 2.0) < 0.05,
            $"+6 dB should double the level; peak went {before:F4} -> {after:F4}");
    }

    [Fact]
    public void An_in_gain_write_beyond_max_is_clamped_and_reported()
    {
        using var mixer = NewMixer();
        var router = NewRouter(mixer);

        var outcome = router.Handle("PUT", $"/mixer/strips/{Slug}", """{"in.gain": 40}""");
        Assert.Equal(202, outcome.Status);

        using var document = JsonDocument.Parse(outcome.Json);
        JsonElement entry = document.RootElement.GetProperty("clamped").EnumerateArray().Single();
        Assert.Equal("in.gain", entry.GetProperty("id").GetString());
        Assert.Equal(40, entry.GetProperty("requested").GetDouble());
        Assert.Equal(StripParameters.MaxInputGainDb, entry.GetProperty("applied").GetDouble());

        Drain(mixer);
        Assert.Equal(StripParameters.MaxInputGainDb, Live(mixer).InputGainDb);
    }

    private static float Peak(float[] samples)
    {
        float peak = 0f;
        foreach (float sample in samples)
        {
            float value = Math.Abs(sample);
            if (value > peak) peak = value;
        }

        return peak;
    }

    private static void Dance(MicMixer mixer, string parameter, double value)
    {
        mixer.ApplyGuarded(Device, new[] { new FieldWrite(parameter, null, value) });
        Drain(mixer);
    }
}
