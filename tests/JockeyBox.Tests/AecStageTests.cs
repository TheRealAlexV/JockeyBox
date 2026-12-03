using System;
using System.Collections.Generic;
using JockeyBox.Audio.Coach;
using JockeyBox.Audio.Endpoints;
using JockeyBox.Audio.Graph;
using JockeyBox.Settings;
using JockeyBox.Tools;
using NAudio.Wave;
using Xunit;
using Xunit.Abstractions;

namespace JockeyBox.Tests;

/// <summary>
/// The echo canceller in the real mic path: latency, bypass, allocation and the
/// measured echo/talker numbers.
///
/// <para><b>Why through <see cref="MicMixer"/>.</b> The gate proved the DLL in
/// isolation. These tests drive the same order the engine does: the mixer reads
/// and processes the mic block, then the program block is published to the
/// reference. If the stage were wired after the strip, given the wrong lookback,
/// or fed a block it cannot align, these numbers collapse.</para>
///
/// <para><b>Signals.</b> A bass-heavy noise bed is the far end; the mic carries
/// 0.5 x that music delayed 40 ms (the room) plus, in the double-talk case, an
/// independent speech-shaped source at equal level. This is the same construction
/// as <c>scripts/aec-gate/RealCases.cs</c>, so the expected range is grad2-enr4's:
/// single-talk about 21-23 dB, talker about -1.4 to -3.5 dB.</para>
/// </summary>
public sealed class AecStageTests
{
    private readonly ITestOutputHelper _output;

    public AecStageTests(ITestOutputHelper output) => _output = output;

    private const int Rate = AudioEngine.Rate;
    private const int Channels = AudioEngine.Channels;
    private const int Block = AudioEngine.BlockFrames;
    private const int EchoDelayFrames = 40 * Rate / 1000;

    // ---------------------------------------------------------------- latency

    /// <summary>
    /// The DLL's output delay is real, not a harness alignment artefact. Feed the
    /// canceller silence on the far end and a single click in the mic after the
    /// stream has warmed up: the click leaves at +430 samples. This is the number
    /// the ledger charges.
    /// </summary>
    [Fact]
    public void Output_lags_the_input_by_430_samples()
    {
        RequireNative();

        var reference = new AecReference(Rate, Channels, Block);
        using var stage = new AecStage("latency", reference, deviceLatencyFrames: 0);
        stage.SetEnabled(true);
        Assert.True(stage.Enabled);

        const int clickBlock = 10;
        const int clickSample = 100;
        var output = new List<float>();
        var mic = new float[Block * Channels];
        var far = new float[Block * Channels];

        for (int b = 0; b < clickBlock + 8; b++)
        {
            Array.Clear(mic);
            Array.Clear(far);
            if (b == clickBlock)
            {
                mic[clickSample * Channels] = 0.8f;
                mic[clickSample * Channels + 1] = 0.8f;
            }

            stage.Process(mic, 0, Channels, Block);
            reference.Publish(far);
            for (int i = 0; i < Block; i++) output.Add(mic[i * Channels]);
        }

        int expected = clickBlock * Block + clickSample;
        int peak = 0;
        float peakValue = 0f;
        for (int i = 0; i < output.Count; i++)
        {
            if (Math.Abs(output[i]) > peakValue) { peakValue = Math.Abs(output[i]); peak = i; }
        }

        Assert.True(peakValue > 0.1f, $"click was not found (peak {peakValue:0.0000})");
        Assert.Equal(AecStage.LatencyFrames, peak - expected);
        Assert.Equal(430, AecStage.LatencyFrames);
    }

    [Theory]
    [InlineData(0, 480)]
    [InlineData(240, 480)]
    [InlineData(300, 540)]
    [InlineData(960, 1200)]
    public void Far_read_is_max_one_block_device_plus_acoustic(
        int deviceLatencyFrames, int expectedLookback)
    {
        var reference = new AecReference(Rate, Channels, Block);
        using var stage = new AecStage("lookback", reference, deviceLatencyFrames);
        Assert.Equal(expectedLookback, stage.LookbackFrames);
    }

    /// <summary>
    /// The ledger sees the canceller only while it is actually running. Off, a
    /// neutral strip is still 0 frames; on, it is 430.
    /// </summary>
    [Fact]
    public void Ledger_charges_430_only_while_the_canceller_runs()
    {
        RequireNative();

        var reference = new AecReference(Rate, Channels, Block);
        var strip = new MicStrip("ledger", new SliceSource(new float[Block * Channels]));
        strip.AecReference = reference;

        Assert.Equal(0, strip.ChainLatencyFrames);
        Assert.Equal(0, strip.TotalLatencyFrames);

        strip.AecEnabled = true;
        Assert.True(strip.AecReference != null);
        Assert.Equal(AecStage.LatencyFrames, strip.ChainLatencyFrames);
        Assert.Equal(AecStage.LatencyFrames, strip.TotalLatencyFrames);

        strip.AecEnabled = false;
        Assert.Equal(0, strip.ChainLatencyFrames);
        strip.Dispose();
    }

    // ---------------------------------------------------------------- echo

    [Fact]
    public void Single_talk_echo_drops_through_the_mixer()
    {
        RequireNative();

        int blocks = 700;
        double[] music = Music(blocks * Block, seed: 0xAEC001);
        double[] near = Bleed(music);

        double erle = RunSingleTalk(music, near, enabled: true);
        double bypass = RunSingleTalk(music, near, enabled: false);
        _output.WriteLine($"single-talk: erle {erle:0.00} dB, bypass {bypass:0.00} dB");

        // A disabled stage is the pre-AEC path: no reduction at all.
        Assert.InRange(bypass, -1.0, 1.0);

        // grad2-enr4 measured 21.4 dB (bass) / 23.5 dB (vocal) on real content.
        // Synthetic content is a little easier; the integration must be in that
        // class, not the "AEC did nothing" class.
        Assert.True(erle >= 15.0,
            $"single-talk ERLE {erle:0.0} dB is below the grad2-enr4 class (expected ~21 dB)");
        Assert.True(erle - bypass >= 10.0,
            $"AEC improved ERLE by only {erle - bypass:0.0} dB over bypass");
    }

    [Fact]
    public void Double_talk_talker_survives_through_the_mixer()
    {
        RequireNative();

        int blocks = 700;
        double[] music = Music(blocks * Block, seed: 0xAEC002);
        double[] voice = Voice(blocks * Block, seed: 0xCAFE);
        double[] bleed = Bleed(music);
        ScaleToRms(voice, Rms(bleed));
        double[] near = Add(bleed, voice, 1.0);

        (double gainDb, double erle) = RunDoubleTalk(music, near, voice, enabled: true);
        (double bypassGain, double bypassErle) = RunDoubleTalk(music, near, voice, enabled: false);
        _output.WriteLine($"double-talk: talker {gainDb:0.00} dB, erle {erle:0.00} dB; " +
                          $"bypass talker {bypassGain:0.00} dB, erle {bypassErle:0.00} dB");

        // Disabled the talker comes through at 0 dB and the echo is untouched.
        Assert.InRange(bypassGain, -0.5, 0.5);
        Assert.InRange(bypassErle, -1.0, 1.0);

        // grad2-enr4 measured -1.4 dB (bass) / -3.5 dB (vocal); stock AEC3 was
        // -1.9/-6.1. The tuning must not act like stock.
        Assert.True(gainDb > -6.0,
            $"double-talk talker gain {gainDb:0.0} dB is stock-AEC3 territory (grad2-enr4 is -1.4/-3.5)");
        Assert.True(gainDb < 1.0, $"talker was boosted ({gainDb:0.0} dB), integration bug");
        Assert.True(erle >= 1.0, $"double-talk ERLE {erle:0.0} dB, expected some echo reduction");
        Assert.True(erle - bypassErle >= 1.0, "AEC made no difference in double talk");
    }

    // ---------------------------------------------------------------- bypass

    [Fact]
    public void Missing_dll_bypasses_and_logs_once()
    {
        Func<bool>? previous = AecNative.AvailabilityOverride;
        int lines = 0;
        Action<string> listener = line =>
        {
            if (line.Contains("aec:", StringComparison.Ordinal) &&
                line.Contains("jbaec.dll", StringComparison.Ordinal)) lines++;
        };

        AecNative.AvailabilityOverride = () => false;
        Log.LineWritten += listener;
        try
        {
            var reference = new AecReference(Rate, Channels, Block);
            using var stage = new AecStage("missing-dll", reference, 0);
            stage.SetEnabled(true);

            Assert.False(stage.Enabled);
            Assert.True(stage.Faulted);
            Assert.Contains("jbaec.dll", stage.Fault, StringComparison.OrdinalIgnoreCase);

            // The block must arrive untouched.
            var mic = new float[Block * Channels];
            for (int i = 0; i < mic.Length; i++) mic[i] = (i % 97) * 0.001f;
            var copy = (float[])mic.Clone();
            stage.Process(mic, 0, Channels, Block);
            Assert.Equal(copy, mic);

            // A second enable failure must not spam the log.
            stage.SetEnabled(true);
            Assert.Equal(1, lines);
        }
        finally
        {
            Log.LineWritten -= listener;
            AecNative.AvailabilityOverride = previous;
        }
    }

    [Fact]
    public void Disabled_is_bit_identical_to_the_pre_aec_path()
    {
        int blocks = 40;
        double[] music = Music(blocks * Block, seed: 0xAEC003);
        double[] near = Bleed(music);

        float[] baseline = Render(near, music, withReference: false, enabled: false);
        float[] disabled = Render(near, music, withReference: true, enabled: false);

        Assert.Equal(baseline.Length, disabled.Length);
        for (int i = 0; i < baseline.Length; i++)
            Assert.Equal(BitConverter.SingleToInt32Bits(baseline[i]),
                         BitConverter.SingleToInt32Bits(disabled[i]));

        // And enable is not a no-op: with a converged reference it changes samples.
        float[] enabled = Render(near, music, withReference: true, enabled: true);
        int changed = 0;
        for (int i = 0; i < baseline.Length; i++)
            if (BitConverter.SingleToInt32Bits(baseline[i]) !=
                BitConverter.SingleToInt32Bits(enabled[i])) changed++;
        Assert.True(changed > baseline.Length / 10,
            $"enabling AEC changed only {changed} of {baseline.Length} samples");
    }

    // ---------------------------------------------------------------- safety

    [Fact]
    public void Render_path_allocates_nothing_with_aec_on()
    {
        RequireNative();

        int blocks = 120;
        double[] music = Music(blocks * Block, seed: 0xAEC004);
        double[] near = Bleed(music);

        var reference = new AecReference(Rate, Channels, Block);
        var mixer = new MicMixer { AecReference = reference };
        var strip = new MicStrip("alloc", new SliceSource(near));
        strip.AecEnabled = true;
        mixer.SetStrips(new[] { strip });

        var recording = new float[Block * Channels];
        var monitor = new float[Block * Channels];
        var program = new float[Block * Channels];

        // Warm up JIT, the native handle, the reference history and the AEC.
        for (int b = 0; b < 60 && b < blocks; b++)
        {
            mixer.Render(Block, recording, monitor, Channels);
            Publish(reference, program, music, b);
        }

        // The measured region must hold no managed allocations at all.
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int b = 60; b < blocks; b++)
        {
            mixer.Render(Block, recording, monitor, Channels);
            Publish(reference, program, music, b);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        mixer.Dispose();
        Assert.Equal(0L, allocated);
    }

    [Fact]
    public void Ten_open_close_reopen_cycles_do_not_crash()
    {
        RequireNative();

        for (int cycle = 0; cycle < 10; cycle++)
        {
            var reference = new AecReference(Rate, Channels, Block);
            var mixer = new MicMixer { AecReference = reference };
            var strip = new MicStrip($"cycle-{cycle}", new SliceSource(new float[Block * Channels]));
            strip.AecEnabled = true;
            mixer.SetStrips(new[] { strip });

            var recording = new float[Block * Channels];
            var monitor = new float[Block * Channels];
            var program = new float[Block * Channels];
            for (int b = 0; b < 6; b++)
            {
                mixer.Render(Block, recording, monitor, Channels);
                reference.Publish(program);
            }

            Assert.True(strip.AecEnabled);
            mixer.Dispose();
        }
    }

    // ---------------------------------------------------------------- settings

    [Fact]
    public void Aec_setting_defaults_false_and_round_trips()
    {
        // A record written before the member existed.
        const string oldJson = "{\"DeviceId\":\"mic-old\",\"Volume\":0.8}";
        AppSettings.MicDeviceSettings? old = System.Text.Json.JsonSerializer
            .Deserialize<AppSettings.MicDeviceSettings>(oldJson);
        Assert.NotNull(old);
        Assert.False(old!.AecEnabled);

        var enabled = new AppSettings.MicDeviceSettings { DeviceId = "mic-new", AecEnabled = true };
        string json = System.Text.Json.JsonSerializer.Serialize(enabled);

        AppSettings.MicDeviceSettings? back = System.Text.Json.JsonSerializer
            .Deserialize<AppSettings.MicDeviceSettings>(json);
        Assert.NotNull(back);
        Assert.True(back!.AecEnabled);
        Assert.Equal("mic-new", back.DeviceId);
    }

    // ---------------------------------------------------------------- helpers

    private static void RequireNative()
    {
        // Without the deployed DLL these are integration tests with nothing to
        // integrate; the missing-DLL test covers that path honestly.
        if (!AecNative.IsAvailable())
            return;
    }

    private static float[] Render(double[] near, double[] far, bool withReference, bool enabled)
    {
        var reference = new AecReference(Rate, Channels, Block);
        var mixer = new MicMixer();
        if (withReference) mixer.AecReference = reference;

        var strip = new MicStrip("render", new SliceSource(near));
        strip.AecEnabled = enabled;
        mixer.SetStrips(new[] { strip });

        int blocks = near.Length / Block;
        var recording = new float[Block * Channels];
        var monitor = new float[Block * Channels];
        var program = new float[Block * Channels];
        var output = new float[blocks * Block];
        for (int b = 0; b < blocks; b++)
        {
            mixer.Render(Block, recording, monitor, Channels);
            if (withReference)
            {
                for (int i = 0; i < Block; i++)
                {
                    float s = (float)far[b * Block + i];
                    program[i * Channels] = s;
                    program[i * Channels + 1] = s;
                }
                reference.Publish(program);
            }
            for (int i = 0; i < Block; i++) output[b * Block + i] = recording[i * Channels];
        }

        mixer.Dispose();
        return output;
    }

    private static double RunSingleTalk(double[] far, double[] near, bool enabled)
    {
        float[] output = RenderForAec(far, near, enabled);
        int skip = 200 * Block;
        double sumNear = 0, sumOut = 0;
        for (int i = skip; i < output.Length; i++)
        {
            double n = near[i];
            double o = output[i];
            sumNear += n * n;
            sumOut += o * o;
        }
        return 10 * Math.Log10(Math.Max(sumNear, 1e-30) / Math.Max(sumOut, 1e-30));
    }

    private static (double gainDb, double erle) RunDoubleTalk(
        double[] far, double[] near, double[] voice, bool enabled)
    {
        float[] output = RenderForAec(far, near, enabled);
        int skip = 200 * Block;
        int n = output.Length;

        // The canceller's output is delayed (430); find the talker where it landed
        // instead of assuming zero lag, exactly as the gate's FindLag does.
        int lag = BestLag(voice, output, skip, maxLag: 2000);
        double sumNoise = 0, sumOut = 0, sumVoice = 0, sumCross = 0;
        for (int i = skip; i < n - lag; i++)
        {
            double v = voice[i];
            if (v * v < 1e-5) continue; // speech-active only
            double o = output[i + lag];
            double nsum = near[i];
            sumNoise += nsum * nsum;
            sumOut += o * o;
            sumVoice += v * v;
            sumCross += v * o;
        }

        double gain = 20 * Math.Log10(Math.Abs(sumCross) / Math.Max(sumVoice, 1e-30));
        double erle = 10 * Math.Log10(Math.Max(sumNoise, 1e-30) / Math.Max(sumOut, 1e-30));
        return (gain, erle);
    }

    private static float[] RenderForAec(double[] far, double[] near, bool enabled)
    {
        var reference = new AecReference(Rate, Channels, Block);
        var mixer = new MicMixer { AecReference = reference };
        var strip = new MicStrip("e2e", new SliceSource(near));
        strip.AecEnabled = enabled;
        mixer.SetStrips(new[] { strip });

        int blocks = near.Length / Block;
        var recording = new float[Block * Channels];
        var monitor = new float[Block * Channels];
        var program = new float[Block * Channels];
        var output = new float[blocks * Block];
        for (int b = 0; b < blocks; b++)
        {
            mixer.Render(Block, recording, monitor, Channels);
            Publish(reference, program, far, b);
            for (int i = 0; i < Block; i++) output[b * Block + i] = recording[i * Channels];
        }

        mixer.Dispose();
        return output;
    }

    private static void Publish(AecReference reference, float[] program, double[] far, int block)
    {
        for (int i = 0; i < Block; i++)
        {
            float s = block * Block + i < far.Length ? (float)far[block * Block + i] : 0f;
            program[i * Channels] = s;
            program[i * Channels + 1] = s;
        }
        reference.Publish(program);
    }

    private static int BestLag(double[] clean, float[] output, int skip, int maxLag)
    {
        int n = Math.Min(clean.Length, output.Length);
        int best = 0;
        double bestScore = double.NegativeInfinity;
        for (int lag = 0; lag <= maxLag; lag++)
        {
            double r = 0, es = 0, eo = 0;
            for (int i = skip; i < n - lag; i += 4)
            {
                double v = clean[i];
                double o = output[i + lag];
                r += v * o;
                es += v * v;
                eo += o * o;
            }
            double score = r / Math.Sqrt(Math.Max(es * eo, 1e-30));
            if (score > bestScore) { bestScore = score; best = lag; }
        }
        return best;
    }

    private static double[] Add(double[] a, double[] b, double gain)
    {
        var result = new double[a.Length];
        for (int i = 0; i < a.Length; i++) result[i] = a[i] + b[i] * gain;
        return result;
    }

    private static double Rms(double[] a)
    {
        double sum = 0;
        for (int i = 0; i < a.Length; i++) sum += a[i] * a[i];
        return Math.Sqrt(sum / Math.Max(1, a.Length));
    }

    private static void ScaleToRms(double[] a, double target)
    {
        double current = Rms(a);
        if (current < 1e-12) return;
        double scale = target / current;
        for (int i = 0; i < a.Length; i++) a[i] *= scale;
    }

    private static double[] Bleed(double[] music)
    {
        var result = new double[music.Length];
        for (int i = EchoDelayFrames; i < music.Length; i++)
            result[i] = 0.5 * music[i - EchoDelayFrames];
        return result;
    }

    private static double[] Music(int frames, uint seed)
    {
        var rng = new Rng(seed);
        var result = new double[frames];
        double low = 0;
        for (int i = 0; i < frames; i++)
        {
            double white = rng.NextDouble() * 2 - 1;
            low = 0.985 * low + 0.015 * white;
            double bass = Math.Sin(2 * Math.PI * 90.0 * i / Rate)
                        + 0.5 * Math.Sin(2 * Math.PI * 180.0 * i / Rate);
            double envelope = 0.6 + 0.4 * Math.Sin(2 * Math.PI * 0.4 * i / Rate);
            result[i] = (0.55 * low * 6.0 + 0.25 * bass) * envelope;
        }
        return result;
    }

    private static double[] Voice(int frames, uint seed)
    {
        var rng = new Rng(seed);
        var result = new double[frames];
        double low = 0, high = 0, previous = 0;
        for (int i = 0; i < frames; i++)
        {
            double white = rng.NextDouble() * 2 - 1;
            high = 0.92 * (high + white - previous);
            previous = white;
            low += 0.25 * (high - low);
            double syllable = 0.5 + 0.5 * Math.Sin(2 * Math.PI * 3.2 * i / Rate);
            result[i] = low * syllable * 0.9;
        }
        return result;
    }

    private sealed class Rng
    {
        private uint _state;
        public Rng(uint seed) => _state = seed == 0 ? 0x9E3779B9u : seed;
        public double NextDouble()
        {
            _state ^= _state << 13;
            _state ^= _state >> 17;
            _state ^= _state << 5;
            return _state / 4294967296.0;
        }
    }

    /// <summary>A synthetic mic: one interleaved sample array consumed block by block.</summary>
    private sealed class SliceSource : IMicSource
    {
        private readonly float[] _samples;
        private int _read;

        public SliceSource(double[] samples)
        {
            // The engine reads interleaved stereo: duplicate the mono test signal
            // into both channels rather than letting one channel eat the other's
            // samples.
            _samples = new float[samples.Length * Channels];
            for (int i = 0; i < samples.Length; i++)
            {
                float s = (float)samples[i];
                _samples[i * Channels] = s;
                _samples[i * Channels + 1] = s;
            }
        }

        public SliceSource(float[] samples) => _samples = samples;

        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(Rate, Channels);

        public int Read(float[] buffer, int offset, int count)
        {
            int available = Math.Max(0, _samples.Length - _read);
            int take = Math.Min(count, available);
            Array.Copy(_samples, _read, buffer, offset, take);
            if (take < count) Array.Clear(buffer, offset + take, count - take);
            _read += take;
            return count;
        }

        public void Maintain(int blockFrames) { }
    }
}
