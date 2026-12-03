using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using JockeyBox.Dsp.Analysis;
using Xunit.Abstractions;

namespace JockeyBox.Dsp.Tests;

public class StripAnalysisTests
{
    private const int SampleRate = 48000;
    private const int Channels = 2;
    private const int BlockFrames = 480;

    private readonly ITestOutputHelper _output;

    public StripAnalysisTests(ITestOutputHelper output) => _output = output;

    private static float[] Stereo(float[] mono)
    {
        var interleaved = new float[mono.Length * Channels];
        for (int i = 0; i < mono.Length; i++)
        {
            interleaved[2 * i] = mono[i];
            interleaved[2 * i + 1] = mono[i];
        }

        return interleaved;
    }

    private static void Feed(StripAnalysis analysis, float[] interleaved, int framesPerBlock)
    {
        int samplesPerBlock = framesPerBlock * Channels;
        for (int offset = 0; offset + samplesPerBlock <= interleaved.Length; offset += samplesPerBlock)
        {
            analysis.Process(interleaved.AsSpan(offset, samplesPerBlock), Channels);
        }
    }

    [Fact]
    public void A_minus_23_dbfs_1khz_sine_reads_minus_23_lufs()
    {
        var analysis = new StripAnalysis(SampleRate, Channels);
        var mono = TestSignals.Sine(SampleRate * 5, 1000, SampleRate, Math.Pow(10.0, -23.0 / 20.0));
        Feed(analysis, Stereo(mono), BlockFrames);

        Assert.True(analysis.TryRead(out AnalysisSnapshot snapshot), "no snapshot after 5 s");
        Assert.True(Math.Abs(snapshot.MomentaryLufs - -23.0) <= 0.15,
            $"momentary read {snapshot.MomentaryLufs:F3} LUFS");
        Assert.True(Math.Abs(snapshot.ShortTermLufs - -23.0) <= 0.15,
            $"short-term read {snapshot.ShortTermLufs:F3} LUFS");
        Assert.True(Math.Abs(snapshot.SamplePeakDbfs - -23.0) <= 0.1,
            $"sample peak read {snapshot.SamplePeakDbfs:F3} dBFS");
        Assert.Equal(0, snapshot.CrestFactorDb - 3.01, 1);
    }

    [Fact]
    public void Version_and_frame_count_advance_once_per_block()
    {
        var analysis = new StripAnalysis(SampleRate, Channels);
        var block = new float[BlockFrames * Channels];

        Assert.False(analysis.TryRead(out _), "a fresh strip must not report a measurement");

        for (int i = 0; i < 10; i++) analysis.Process(block, Channels);

        Assert.True(analysis.TryRead(out AnalysisSnapshot snapshot));
        Assert.Equal(10, snapshot.Version);
        Assert.Equal(10L * BlockFrames, snapshot.FramesProcessed);
    }

    [Fact]
    public void Processing_a_block_allocates_nothing()
    {
        var analysis = new StripAnalysis(SampleRate, Channels);
        var block = new float[BlockFrames * Channels];

        long bytes = AllocationAssert.Measure(() => analysis.Process(block, Channels));

        Assert.Equal(0, bytes);
    }

    [Fact]
    public async Task A_concurrent_reader_never_sees_a_torn_snapshot()
    {
        // 32-frame blocks keep the run fast enough to put many publications behind one reader.
        const int Frames = 32;
        var analysis = new StripAnalysis(SampleRate, Channels);
        var block = new float[Frames * Channels];
        for (int i = 0; i < block.Length; i++) block[i] = 0.1f;

        using var stop = new CancellationTokenSource();
        Exception? failure = null;
        int reads = 0;

        var reader = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                if (!analysis.TryRead(out AnalysisSnapshot snapshot)) continue;
                reads++;

                // Version and FramesProcessed are written in the same publication. If a reader
                // ever copies Version from one block and FramesProcessed from another, the
                // snapshot was torn.
                if (snapshot.FramesProcessed != snapshot.Version * Frames)
                {
                    failure = new InvalidOperationException(
                        $"torn snapshot: version {snapshot.Version}, frames {snapshot.FramesProcessed}");
                    return;
                }

                // The new fields must be torn or whole as a set too: a known speech fraction
                // can never be NaN or outside 0..1, and an unknown one must be NaN.
                if (snapshot.SpeechKnown != !double.IsNaN(snapshot.SpeechFraction) ||
                    snapshot.SpeechKnown && (snapshot.SpeechFraction < 0.0 || snapshot.SpeechFraction > 1.0))
                {
                    failure = new InvalidOperationException(
                        $"torn speech fields: known {snapshot.SpeechKnown}, fraction {snapshot.SpeechFraction}");
                    return;
                }

                // The new percentiles obey the same contract: a known value is a number, an
                // unknown one is NaN. A mix of the two would mean the publication tore.
                if (snapshot.MomentaryP95Known == double.IsNaN(snapshot.MomentaryP95Lufs) ||
                    snapshot.SibilanceP95Known == double.IsNaN(snapshot.SibilanceP95Dbfs))
                {
                    failure = new InvalidOperationException(
                        $"torn percentile fields: momentary known {snapshot.MomentaryP95Known} " +
                        $"value {snapshot.MomentaryP95Lufs}, sibilance known {snapshot.SibilanceP95Known} " +
                        $"value {snapshot.SibilanceP95Dbfs}");
                    return;
                }
            }
        });

        for (int i = 0; i < 200_000 && failure == null; i++) analysis.Process(block, Channels);

        stop.Cancel();
        Task finished = await Task.WhenAny(reader, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.Same(reader, finished);
        await reader;

        Assert.Null(failure);
        Assert.True(reads > 0, "the reader never observed a snapshot");
    }

    [Fact]
    public void Voice_activity_rejects_noise_shapes_and_accepts_speech_shapes()
    {
        // Stationary white noise: high zero-crossing rate and flat octave spectrum.
        Assert.False(VoiceActivity.IsSpeech(-20, 0.50, 0.95, 9000, double.NaN, false));
        // Pink-like noise: flat octave spectrum despite an in-band centroid.
        Assert.False(VoiceActivity.IsSpeech(-20, 0.04, 0.95, 1000, double.NaN, false));
        // Voiced speech: low crossing rate, peaky spectrum, in-band centroid.
        Assert.True(VoiceActivity.IsSpeech(-20, 0.04, 0.30, 800, double.NaN, false));
        // Below the absolute floor while the noise floor is unknown.
        Assert.False(VoiceActivity.IsSpeech(-60, 0.04, 0.30, 800, double.NaN, false));
        // Only 10 dB above a known floor: inside the 15 dB margin.
        Assert.False(VoiceActivity.IsSpeech(-36, 0.04, 0.30, 800, -46, true));
    }

    [Fact]
    public void Spectral_bands_place_a_tone_in_its_own_band()
    {
        var analysis = new StripAnalysis(SampleRate, Channels);
        var mono = TestSignals.Sine(SampleRate * 4, 1000, SampleRate, 0.1);
        Feed(analysis, Stereo(mono), BlockFrames);

        Assert.True(analysis.TryRead(out AnalysisSnapshot snapshot));
        Assert.True(snapshot.SpectralBandsKnown, "no spectral bands after 4 s");
        Assert.True(snapshot.HasSpectralBands);
        Assert.True(snapshot.Band1kHzDb > -30.0 && snapshot.Band1kHzDb < -18.0,
            $"1 kHz band read {snapshot.Band1kHzDb:F1} dBFS");

        Assert.True(AtLeastDbBelow(snapshot.Band250HzDb, snapshot.Band1kHzDb, 25.0),
            $"250 Hz band {snapshot.Band250HzDb:F1} dB");
        Assert.True(AtLeastDbBelow(snapshot.Band2kHzDb, snapshot.Band1kHzDb, 25.0),
            $"2 kHz band {snapshot.Band2kHzDb:F1} dB");
        Assert.True(AtLeastDbBelow(snapshot.Band4kHzDb, snapshot.Band1kHzDb, 25.0),
            $"4 kHz band {snapshot.Band4kHzDb:F1} dB");
    }

    [Fact]
    public void Silent_input_reports_zero_speech_and_honest_unknowns()
    {
        var analysis = new StripAnalysis(SampleRate, Channels);
        Feed(analysis, Stereo(new float[SampleRate * 2]), BlockFrames);

        Assert.True(analysis.TryRead(out AnalysisSnapshot snapshot));
        Assert.True(snapshot.SpeechKnown);
        Assert.Equal(0.0, snapshot.SpeechFraction);
        Assert.False(snapshot.SpectralBandsKnown);
        Assert.True(double.IsNaN(snapshot.Band1kHzDb));
        Assert.False(snapshot.HasSpectralBands);
        Assert.False(snapshot.SibilanceKnown);
        Assert.True(double.IsNaN(snapshot.SibilanceExcessDb));
        Assert.True(double.IsNaN(snapshot.SibilanceRatioDb));
        Assert.False(snapshot.StageStateKnown);
        Assert.True(double.IsNaN(snapshot.CompressorGainReductionMeanDb));
        Assert.False(snapshot.MomentaryP95Known);
        Assert.True(double.IsNaN(snapshot.MomentaryP95Lufs));
        Assert.False(snapshot.SibilanceP95Known);
        Assert.True(double.IsNaN(snapshot.SibilanceP95Dbfs));
    }

    [Fact]
    public void Momentary_p95_matches_a_steady_known_level()
    {
        var analysis = new StripAnalysis(SampleRate, Channels);
        var tone = TestSignals.Sine(SampleRate * 7, 1000, SampleRate, Math.Pow(10.0, -23.0 / 20.0));
        Feed(analysis, Stereo(WithSilencePreRoll(tone)), BlockFrames);

        Assert.True(analysis.TryRead(out AnalysisSnapshot snapshot));
        Assert.True(snapshot.MomentaryP95Known, "p95 not known after 7 s of speech");
        Assert.True(Math.Abs(snapshot.MomentaryP95Lufs - -23.0) <= 0.3,
            $"momentary p95 read {snapshot.MomentaryP95Lufs:F2} LUFS");
    }

    [Fact]
    public void Momentary_p95_stays_unknown_before_six_seconds_of_speech()
    {
        var analysis = new StripAnalysis(SampleRate, Channels);
        var shortTone = TestSignals.Sine((int)(SampleRate * 5.9), 1000, SampleRate, 0.1);
        Feed(analysis, Stereo(WithSilencePreRoll(shortTone)), BlockFrames);

        Assert.True(analysis.TryRead(out AnalysisSnapshot snapshot));
        Assert.False(snapshot.MomentaryP95Known, "5.9 s of speech must not report a 6 s p95");
        Assert.True(double.IsNaN(snapshot.MomentaryP95Lufs));

        var full = new StripAnalysis(SampleRate, Channels);
        var longer = TestSignals.Sine((int)(SampleRate * 6.1), 1000, SampleRate, 0.1);
        Feed(full, Stereo(WithSilencePreRoll(longer)), BlockFrames);
        Assert.True(full.TryRead(out AnalysisSnapshot complete));
        Assert.True(complete.MomentaryP95Known, "6.1 s of speech must report a p95");
    }

    [Fact]
    public void Stationary_white_noise_is_not_speech()
    {
        var analysis = new StripAnalysis(SampleRate, Channels);
        var noise = TestSignals.WhiteNoise(SampleRate * 5, 1234);
        Feed(analysis, Stereo(noise), BlockFrames);

        Assert.True(analysis.TryRead(out AnalysisSnapshot snapshot));
        Assert.True(snapshot.SpeechKnown, "no speech fraction after 5 s");
        Assert.True(snapshot.SpeechFraction <= 0.05,
            $"white noise read {snapshot.SpeechFraction:P0} speech");
        Assert.False(snapshot.SibilanceKnown);
    }

    [Fact]
    public void Sibilance_excess_is_positive_for_a_hiss_band_tone()
    {
        var analysis = new StripAnalysis(SampleRate, Channels);
        var low = TestSignals.Sine(SampleRate * 3, 300, SampleRate, 0.05);
        var high = TestSignals.Sine(SampleRate * 3, 6000, SampleRate, 0.1);
        var mixed = new float[low.Length];
        for (int i = 0; i < mixed.Length; i++) mixed[i] = low[i] + high[i];

        Feed(analysis, Stereo(mixed), BlockFrames);

        Assert.True(analysis.TryRead(out AnalysisSnapshot snapshot));
        Assert.True(snapshot.SibilanceKnown, "no sibilance figure after 3 s");
        Assert.True(snapshot.HasSibilance);
        Assert.True(snapshot.SibilanceRatioDb > 20.0,
            $"sibilance ratio read {snapshot.SibilanceRatioDb:F1} dB");
        Assert.True(Math.Abs(snapshot.SibilanceExcessDb) <= 1.0,
            $"a steady hiss should have no excess, read {snapshot.SibilanceExcessDb:F1} dB");
    }

    [Fact]
    public void Sibilance_p95_level_matches_a_known_hiss_band_tone()
    {
        var analysis = new StripAnalysis(SampleRate, Channels);
        var low = TestSignals.Sine(SampleRate * 7, 300, SampleRate, 0.05);
        var high = TestSignals.Sine(SampleRate * 7, 6000, SampleRate, 0.1);
        var mixed = new float[low.Length];
        for (int i = 0; i < mixed.Length; i++) mixed[i] = low[i] + high[i];

        Feed(analysis, Stereo(WithSilencePreRoll(mixed)), BlockFrames);

        Assert.True(analysis.TryRead(out AnalysisSnapshot snapshot));
        Assert.True(snapshot.SibilanceP95Known, "p95 sibilance level not known after 7 s");
        Assert.True(Math.Abs(snapshot.SibilanceP95Dbfs - -23.0) <= 1.0,
            $"p95 sibilance level read {snapshot.SibilanceP95Dbfs:F1} dBFS");
    }

    [Fact]
    public void Sibilance_p95_level_stays_unknown_before_six_seconds_of_speech()
    {
        var analysis = new StripAnalysis(SampleRate, Channels);
        var low = TestSignals.Sine((int)(SampleRate * 5.9), 300, SampleRate, 0.05);
        var high = TestSignals.Sine((int)(SampleRate * 5.9), 6000, SampleRate, 0.1);
        var mixed = new float[low.Length];
        for (int i = 0; i < mixed.Length; i++) mixed[i] = low[i] + high[i];

        Feed(analysis, Stereo(WithSilencePreRoll(mixed)), BlockFrames);

        Assert.True(analysis.TryRead(out AnalysisSnapshot snapshot));
        Assert.False(snapshot.SibilanceP95Known);
        Assert.True(double.IsNaN(snapshot.SibilanceP95Dbfs));
    }

    /// <summary>
    /// Six seconds of silence first gives the noise floor a true quiet reference, so the
    /// following tone is labelled speech for its whole length instead of being absorbed into
    /// the floor estimate.
    /// </summary>
    private static float[] WithSilencePreRoll(float[] signal)
    {
        var combined = new float[SampleRate * 6 + signal.Length];
        signal.CopyTo(combined, SampleRate * 6);
        return combined;
    }

    [Fact]
    public void Reported_gain_reduction_matches_the_strip()
    {
        var strip = new MixerStrip(SampleRate, "gain-reduction");
        strip.Apply(StripParameters.Neutral with
        {
            Gate = new GateParameters(Enabled: true, ThresholdDb: -60, FloorDb: -60),
            Compressor = new CompressorParameters(
                Enabled: true, ThresholdDb: -20, Ratio: 2, AttackMs: 5, ReleaseMs: 50, KneeDb: 0),
            DeEsser = new DeEsserParameters(Enabled: true)
        });

        var analysis = new StripAnalysis(SampleRate, 1, strip);
        var tone = TestSignals.Sine(SampleRate * 4, 6000, SampleRate, 0.3);
        for (int offset = 0; offset + BlockFrames <= tone.Length; offset += BlockFrames)
        {
            Span<float> block = tone.AsSpan(offset, BlockFrames);
            strip.Process(block);
            analysis.Process(block, 1);
        }

        Assert.True(analysis.TryRead(out AnalysisSnapshot snapshot));
        Assert.True(snapshot.StageStateKnown);
        Assert.True(snapshot.GateOpenRatio >= 0.99, $"gate open ratio {snapshot.GateOpenRatio:P0}");
        Assert.True(Math.Abs(snapshot.GateGainReductionMeanDb) <= 0.1,
            $"gate reduction {snapshot.GateGainReductionMeanDb:F2} dB");

        Assert.True(snapshot.CompressorGainReductionMeanDb < -1.0,
            $"compressor mean {snapshot.CompressorGainReductionMeanDb:F2} dB");
        Assert.True(Math.Abs(snapshot.CompressorGainReductionMeanDb - strip.Compressor.GainReductionDb) <= 1.0,
            $"snapshot {snapshot.CompressorGainReductionMeanDb:F2} dB vs stage {strip.Compressor.GainReductionDb:F2} dB");

        Assert.True(snapshot.DeEsserGainReductionMeanDb < -1.0,
            $"de-esser mean {snapshot.DeEsserGainReductionMeanDb:F2} dB");
        Assert.True(Math.Abs(snapshot.DeEsserGainReductionMeanDb - strip.DeEsser.GainDb) <= 1.0,
            $"snapshot {snapshot.DeEsserGainReductionMeanDb:F2} dB vs stage {strip.DeEsser.GainDb:F2} dB");
    }

    [Fact]
    public void Closed_gate_reports_reduction_and_a_low_open_ratio()
    {
        var strip = new MixerStrip(SampleRate, "gate-closed");
        strip.Apply(StripParameters.Neutral with
        {
            Gate = new GateParameters(Enabled: true, ThresholdDb: -20, FloorDb: -60)
        });

        var analysis = new StripAnalysis(SampleRate, 1, strip);
        var silence = new float[SampleRate * 4];
        for (int offset = 0; offset + BlockFrames <= silence.Length; offset += BlockFrames)
        {
            Span<float> block = silence.AsSpan(offset, BlockFrames);
            strip.Process(block);
            analysis.Process(block, 1);
        }

        Assert.True(analysis.TryRead(out AnalysisSnapshot snapshot));
        Assert.True(snapshot.StageStateKnown);
        Assert.True(snapshot.GateOpenRatio <= 0.05, $"gate open ratio {snapshot.GateOpenRatio:P0}");
        Assert.True(snapshot.GateGainReductionMeanDb < -40.0,
            $"gate mean {snapshot.GateGainReductionMeanDb:F1} dB");
        Assert.True(snapshot.GateGainReductionPeakDb <= snapshot.GateGainReductionMeanDb);
    }

    [Fact]
    public void Write_and_drain_are_allocation_free()
    {
        var strip = new MixerStrip(SampleRate, "allocation");
        var analysis = new StripAnalysis(SampleRate, Channels, strip);
        var block = new float[BlockFrames * Channels];
        for (int i = 0; i < block.Length; i++) block[i] = (float)Math.Sin(i * 0.1);

        long writeBytes = AllocationAssert.Measure(() =>
        {
            for (int i = 0; i < 200; i++) analysis.Write(block, Channels);
        });
        Assert.Equal(0, writeBytes);

        long drainBytes = AllocationAssert.Measure(() =>
        {
            for (int i = 0; i < 200; i++) analysis.Write(block, Channels);
            analysis.Drain();
        });
        Assert.Equal(0, drainBytes);
    }

    [Fact]
    public void Drain_cost_is_measured()
    {
        var strip = new MixerStrip(SampleRate, "cost");
        var analysis = new StripAnalysis(SampleRate, Channels, strip);
        var block = new float[BlockFrames * Channels];
        double step = 2.0 * Math.PI * 1000.0 / SampleRate;
        for (int i = 0; i < BlockFrames; i++)
        {
            float value = (float)(0.2 * Math.Sin(step * i));
            block[2 * i] = value;
            block[2 * i + 1] = value;
        }

        for (int i = 0; i < 2000; i++)
        {
            analysis.Write(block, Channels);
            analysis.Drain(1);
        }

        var samples = new double[200];
        for (int i = 0; i < samples.Length; i++)
        {
            analysis.Write(block, Channels);
            long start = Stopwatch.GetTimestamp();
            analysis.Drain(1);
            samples[i] = (Stopwatch.GetTimestamp() - start) * 1_000_000.0 / Stopwatch.Frequency;
        }

        Array.Sort(samples);
        double p50 = samples[samples.Length / 2];
        double p95 = samples[(int)(samples.Length * 0.95)];
        _output.WriteLine(
            $"drain p50 {p50:F1} us, p95 {p95:F1} us per {BlockFrames}-frame block, {Channels} ch");
        Assert.True(p50 < 3000.0, $"drain p50 {p50:F1} us");
    }

    private static bool AtLeastDbBelow(double value, double reference, double margin) =>
        double.IsNaN(value) || value < reference - margin;
}
