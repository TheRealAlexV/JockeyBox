using JockeyBox.Dsp.Analysis;

namespace JockeyBox.Dsp.Tests;

public class TruePeakTests
{
    private const double SampleRate = 48000;

    [Fact]
    public void No_reading_before_any_input()
    {
        var meter = new TruePeakMeter((int)SampleRate, 2);

        Assert.Null(meter.Dbtp);
        Assert.Null(meter.SamplePeakDbfs);
    }

    [Fact]
    public void Sine_at_997_hz_and_minus_3_dbfs_reads_minus_3_dbtp()
    {
        double amplitude = Math.Pow(10.0, -3.0 / 20.0);
        var signal = TestSignals.Sine((int)SampleRate, 997, SampleRate, amplitude);

        var meter = new TruePeakMeter((int)SampleRate, 1);
        meter.Add(signal);

        double dbtp = meter.Dbtp!.Value;
        Assert.True(Math.Abs(dbtp - -3.0) <= 0.3, $"True peak read {dbtp:F3} dBTP");
    }

    [Fact]
    public void Inter_sample_overshoot_reads_above_the_sample_peak()
    {
        // fs/4 sine at 45 degrees: every sample lands on +/-0.707 of the true peak,
        // so a sample-peak meter under-reads by ~3 dB. The 4x interpolator sees the peak.
        const int length = (int)SampleRate;
        double amplitude = 0.5;
        var signal = new float[length];
        for (int i = 0; i < length; i++)
        {
            signal[i] = (float)(amplitude * Math.Sin(Math.PI / 2 * i + Math.PI / 4));
        }

        var meter = new TruePeakMeter((int)SampleRate, 1);
        meter.Add(signal);

        double samplePeakDb = meter.SamplePeakDbfs!.Value;
        double truePeakDb = meter.Dbtp!.Value;

        Assert.True(truePeakDb > samplePeakDb + 2.0,
            $"True peak {truePeakDb:F3} dBTP was not above sample peak {samplePeakDb:F3} dBFS by 2 dB");
        Assert.True(truePeakDb <= 0.0, $"True peak {truePeakDb:F3} dBTP exceeded full scale");
    }

    [Fact]
    public void True_peak_uses_all_channels()
    {
        var left = TestSignals.Sine((int)SampleRate, 997, SampleRate, 0.1);
        var right = TestSignals.Sine((int)SampleRate, 997, SampleRate, 0.5);

        var interleaved = new float[left.Length * 2];
        for (int i = 0; i < left.Length; i++)
        {
            interleaved[2 * i] = left[i];
            interleaved[2 * i + 1] = right[i];
        }

        var meter = new TruePeakMeter((int)SampleRate, 2);
        meter.Add(interleaved);

        double expected = 20 * Math.Log10(0.5);
        Assert.True(Math.Abs(meter.Dbtp!.Value - expected) <= 0.3,
            $"True peak read {meter.Dbtp:F3} dBTP, expected {expected:F3}");
    }
}
