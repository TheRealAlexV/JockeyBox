using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace AecGate;

internal static class Native
{
    [DllImport("jbaec.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr jbaec_create(int sampleRate, int frameSize);

    [DllImport("jbaec.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern void jbaec_set_far(IntPtr h, float[] far);

    [DllImport("jbaec.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern void jbaec_process(IntPtr h, float[] nearInOut);

    [DllImport("jbaec.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern void jbaec_destroy(IntPtr h);
}

internal sealed class Rng
{
    private uint _s;
    public Rng(uint seed) => _s = seed == 0 ? 0x9E3779B9u : seed;
    public double NextDouble()
    {
        _s ^= _s << 13; _s ^= _s >> 17; _s ^= _s << 5;
        return _s / 4294967296.0;
    }
    public double Gauss()
    {
        double u1 = Math.Max(NextDouble(), 1e-12), u2 = NextDouble();
        return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
    }
}

internal sealed class Biquad
{
    private readonly double _b0, _b1, _b2, _a1, _a2;
    private double _x1, _x2, _y1, _y2;

    private Biquad(double b0, double b1, double b2, double a0, double a1, double a2)
    {
        _b0 = b0 / a0; _b1 = b1 / a0; _b2 = b2 / a0; _a1 = a1 / a0; _a2 = a2 / a0;
    }

    public static Biquad HighPass(double fs, double f0, double q)
    {
        double w = 2 * Math.PI * f0 / fs, c = Math.Cos(w), s = Math.Sin(w), alpha = s / (2 * q);
        return new Biquad((1 + c) / 2, -(1 + c), (1 + c) / 2, 1 + alpha, -2 * c, 1 - alpha);
    }

    public static Biquad LowPass(double fs, double f0, double q)
    {
        double w = 2 * Math.PI * f0 / fs, c = Math.Cos(w), s = Math.Sin(w), alpha = s / (2 * q);
        return new Biquad((1 - c) / 2, 1 - c, (1 - c) / 2, 1 + alpha, -2 * c, 1 - alpha);
    }

    public double Step(double x)
    {
        double y = _b0 * x + _b1 * _x1 + _b2 * _x2 - _a1 * _y1 - _a2 * _y2;
        _x2 = _x1; _x1 = x; _y2 = _y1; _y1 = y;
        return y;
    }
}

internal static class Program
{
    private const int SampleRate = 48000;
    private const int FrameSize = 480;
    private const int Frames = 1000;          // 10 s
    private const int SkipFrames = 200;       // 2 s convergence
    private const double EchoGain = 0.5;
    private const double NoiseFloorDbfs = -60.0;

    private static readonly int[] DelaysMs = { 20, 40, 60, 80, 120 };
    private static readonly int[] GateDelaysMs = { 60 };

    private static double[] SpeechShapedNoise(int n, uint seed, double modHz = 4.0, double phase = 0.0)
    {
        var rng = new Rng(seed);
        var hp = Biquad.HighPass(SampleRate, 300, 0.707);
        var lp = Biquad.LowPass(SampleRate, 3000, 0.707);
        var x = new double[n];
        for (int i = 0; i < n; i++)
            x[i] = lp.Step(hp.Step(rng.Gauss()));

        // Syllabic AM: raised-cosine envelope in the 3-5 Hz band.
        for (int i = 0; i < n; i++)
        {
            double t = (double)i / SampleRate;
            double e = 0.1 + 0.9 * Math.Pow(0.5 + 0.5 * Math.Sin(2 * Math.PI * modHz * t + phase), 1.5);
            x[i] *= e;
        }

        // Normalize to -20 dBFS RMS.
        double sum = 0;
        foreach (double v in x) sum += v * v;
        double rms = Math.Sqrt(sum / n);
        double scale = 0.1 / Math.Max(rms, 1e-12);
        for (int i = 0; i < n; i++) x[i] *= scale;
        return x;
    }

    private static double Rms(IEnumerable<double> v)
    {
        double s = 0; int n = 0;
        foreach (double x in v) { s += x * x; n++; }
        return Math.Sqrt(s / Math.Max(n, 1));
    }

    private static double ErleDb(double[] near, double[] output, int skipFrames)
    {
        double sn = 0, so = 0;
        for (int i = skipFrames * FrameSize; i < near.Length; i++) { sn += near[i] * near[i]; so += output[i] * output[i]; }
        return 10.0 * Math.Log10(sn / Math.Max(so, 1e-30));
    }

    private readonly record struct CaseResult(int DelayMs, bool DoubleTalk, double ErleDb, int FramesIn, int FramesOut);

    private static CaseResult RunCase(int delayMs, bool doubleTalk, int talkerStartFrame = 0)
    {
        int n = Frames * FrameSize;
        double[] far = SpeechShapedNoise(n, 0xAEC00001u + (uint)delayMs);
        var floorRng = new Rng(0xBEEF0001u + (uint)delayMs + (doubleTalk ? 7u : 0u));
        double floor = Math.Pow(10.0, NoiseFloorDbfs / 20.0);
        double[] echo = new double[n];
        int d = delayMs * SampleRate / 1000;
        for (int i = 0; i < n; i++)
            echo[i] = i >= d ? EchoGain * far[i - d] : 0.0;

        double[]? talker = null;
        if (doubleTalk)
        {
            talker = SpeechShapedNoise(n, 0xCAFE0001u + (uint)delayMs, modHz: 3.2, phase: 1.7);
            double target = Rms(echo);
            double r = Rms(talker);
            for (int i = 0; i < n; i++) talker[i] *= target / Math.Max(r, 1e-12);
        }

        double[] near = new double[n];
        for (int i = 0; i < n; i++)
            near[i] = echo[i] + floor * floorRng.Gauss()
                      + (talker != null && i >= talkerStartFrame * FrameSize ? talker[i] : 0.0);

        IntPtr h = Native.jbaec_create(SampleRate, FrameSize);
        if (h == IntPtr.Zero) throw new InvalidOperationException("jbaec_create returned NULL");
        try
        {
            var frame = new float[FrameSize];
            var output = new double[n];
            int processed = 0;
            for (int f = 0; f < Frames; f++)
            {
                var farFrame = new float[FrameSize];
                for (int i = 0; i < FrameSize; i++) farFrame[i] = (float)far[f * FrameSize + i];
                for (int i = 0; i < FrameSize; i++) frame[i] = (float)near[f * FrameSize + i];

                Native.jbaec_set_far(h, farFrame);
                Native.jbaec_process(h, frame);
                processed++;

                for (int i = 0; i < FrameSize; i++) output[f * FrameSize + i] = frame[i];
            }
            return new CaseResult(delayMs, doubleTalk, ErleDb(near, output, SkipFrames), Frames, processed);
        }
        finally
        {
            Native.jbaec_destroy(h);
        }
    }

    private static int Main()
    {
        var sb = new StringBuilder();
        string dll = Path.Combine(AppContext.BaseDirectory, "jbaec.dll");
        double loadMs = double.NaN;
        long sizeBytes = -1;
        try
        {
            if (File.Exists(dll)) sizeBytes = new FileInfo(dll).Length;
            var sw = Stopwatch.StartNew();
            IntPtr mod = NativeLibrary.Load(dll);
            sw.Stop();
            loadMs = sw.Elapsed.TotalMilliseconds;
            NativeLibrary.Free(mod);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"DLL load FAILED: {ex.Message}");
            return 2;
        }

        sb.AppendLine($"dll: {dll} ({sizeBytes} bytes)");
        sb.AppendLine($"cold load: {loadMs:F1} ms");
        sb.AppendLine();
        sb.AppendLine("case                 delay(ms)  frames_in  frames_out     ERLE(dB)");
        sb.AppendLine("-------------------  ---------  ---------  ----------  -----------");

        var results = new List<CaseResult>();
        int framesInTotal = 0, framesOutTotal = 0;
        foreach (int d in DelaysMs)
        {
            var r = RunCase(d, doubleTalk: false);
            results.Add(r);
            framesInTotal += r.FramesIn; framesOutTotal += r.FramesOut;
            sb.AppendLine($"single-talk          {r.DelayMs,9}  {r.FramesIn,9}  {r.FramesOut,10}  {r.ErleDb,11:F2}");
        }
        var dt = RunCase(60, doubleTalk: true);
        results.Add(dt);
        framesInTotal += dt.FramesIn; framesOutTotal += dt.FramesOut;
        sb.AppendLine($"double-talk(60ms)    {dt.DelayMs,9}  {dt.FramesIn,9}  {dt.FramesOut,10}  {dt.ErleDb,11:F2}");
        var dtOnset = RunCase(60, doubleTalk: true, talkerStartFrame: SkipFrames);
        framesInTotal += dtOnset.FramesIn; framesOutTotal += dtOnset.FramesOut;
        sb.AppendLine($"  same, talker at 2s  {dtOnset.DelayMs,9}  {dtOnset.FramesIn,9}  {dtOnset.FramesOut,10}  {dtOnset.ErleDb,11:F2}   (supplementary)");
        sb.AppendLine();

        const double erleGate = 20.0, dtGate = 6.0, loadGateMs = 1000.0;
        double e60 = results.First(r => r.DelayMs == 60 && !r.DoubleTalk).ErleDb;
        bool framesOk = framesInTotal == framesOutTotal && results.All(r => r.FramesIn == r.FramesOut);
        bool loadOk = loadMs < loadGateMs;

        sb.AppendLine("gate check                        value        threshold    result");
        sb.AppendLine("--------------------------------  -----------  -----------  ------");
        sb.AppendLine($"ERLE 60ms single-talk             {e60,8:F2} dB  >= 20 dB     {(e60 >= erleGate ? "PASS" : "FAIL")}");
        sb.AppendLine($"ERLE double-talk                  {dt.ErleDb,8:F2} dB  <=  6 dB     {(dt.ErleDb <= dtGate ? "PASS" : "FAIL")}");
        sb.AppendLine($"frame count                       {framesOutTotal,8} / {framesInTotal,-8}  == in       {(framesOk ? "PASS" : "FAIL")}");
        sb.AppendLine($"cold DLL load                     {loadMs,8:F1} ms  < 1000 ms    {(loadOk ? "PASS" : "FAIL")}");
        sb.AppendLine();
        bool all = e60 >= erleGate && dt.ErleDb <= dtGate && framesOk && loadOk;
        sb.AppendLine($"VERDICT: {(all ? "PASS" : "FAIL")}");

        Console.Write(sb.ToString());
        return all ? 0 : 1;
    }
}
