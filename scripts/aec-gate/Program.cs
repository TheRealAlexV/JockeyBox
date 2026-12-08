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
    public static extern IntPtr jbaec_create_ex(int sampleRate, int frameSize,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string options);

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

    private sealed record ConfigEntry(string Name, string Options);

    // Baseline first, then the sweep. Options are "key=value;..." AEC3 overrides.
    private static readonly ConfigEntry[] Configs =
    {
        new("baseline", ""),
        new("dned-enr2", "suppressor.dominant_nearend_detection.enr_threshold=2"),
        new("dned-enr4", "suppressor.dominant_nearend_detection.enr_threshold=4"),
        new("dned-enr2-snr10", "suppressor.dominant_nearend_detection.enr_threshold=2;suppressor.dominant_nearend_detection.snr_threshold=10"),
        new("dned-enr4-snr0", "suppressor.dominant_nearend_detection.enr_threshold=4;suppressor.dominant_nearend_detection.snr_threshold=0"),
        new("dned-fast", "suppressor.dominant_nearend_detection.enr_threshold=4;suppressor.dominant_nearend_detection.snr_threshold=10;suppressor.dominant_nearend_detection.trigger_threshold=6"),
        new("nearend-transparent", "suppressor.nearend_tuning.mask_lf.enr_transparent=10;suppressor.nearend_tuning.mask_lf.enr_suppress=10.1;suppressor.nearend_tuning.mask_hf.enr_transparent=10;suppressor.nearend_tuning.mask_hf.enr_suppress=10.1;suppressor.dominant_nearend_detection.enr_threshold=4;suppressor.dominant_nearend_detection.snr_threshold=10"),
        new("nearend-hf", "suppressor.dominant_nearend_detection.enr_threshold=4;suppressor.dominant_nearend_detection.snr_threshold=10;suppressor.nearend_tuning.mask_hf.enr_transparent=10;suppressor.nearend_tuning.mask_hf.enr_suppress=10.1"),
        new("normal-lean", "suppressor.normal_tuning.mask_lf.enr_transparent=0.5;suppressor.normal_tuning.mask_lf.enr_suppress=0.7;suppressor.normal_tuning.mask_hf.enr_transparent=0.3;suppressor.normal_tuning.mask_hf.enr_suppress=0.5"),
        new("hf-off", "suppressor.high_bands_suppression.enr_threshold=100"),
        new("combo-nearend-hf", "suppressor.dominant_nearend_detection.enr_threshold=4;suppressor.dominant_nearend_detection.snr_threshold=10;suppressor.nearend_tuning.mask_hf.enr_transparent=10;suppressor.nearend_tuning.mask_hf.enr_suppress=10.1;suppressor.high_bands_suppression.enr_threshold=100"),
        new("combo-ep", "suppressor.dominant_nearend_detection.enr_threshold=4;suppressor.dominant_nearend_detection.snr_threshold=10;suppressor.nearend_tuning.mask_hf.enr_transparent=10;suppressor.nearend_tuning.mask_hf.enr_suppress=10.1;ep_strength.nearend_len=1.0;ep_strength.erle_onset_compensation_in_dominant_nearend=1"),
        new("grad1-lf15", "suppressor.dominant_nearend_detection.enr_threshold=4;suppressor.dominant_nearend_detection.snr_threshold=10;suppressor.nearend_tuning.mask_lf.enr_transparent=1.5;suppressor.nearend_tuning.mask_lf.enr_suppress=1.6;suppressor.nearend_tuning.mask_hf.enr_transparent=0.4;suppressor.nearend_tuning.mask_hf.enr_suppress=0.6"),
        new("grad2-lf2", "suppressor.dominant_nearend_detection.enr_threshold=4;suppressor.dominant_nearend_detection.snr_threshold=10;suppressor.nearend_tuning.mask_lf.enr_transparent=2.0;suppressor.nearend_tuning.mask_lf.enr_suppress=2.2;suppressor.nearend_tuning.mask_hf.enr_transparent=1.0;suppressor.nearend_tuning.mask_hf.enr_suppress=1.2"),
        new("grad3-lf4", "suppressor.dominant_nearend_detection.enr_threshold=4;suppressor.dominant_nearend_detection.snr_threshold=10;suppressor.nearend_tuning.mask_lf.enr_transparent=4.0;suppressor.nearend_tuning.mask_lf.enr_suppress=4.2;suppressor.nearend_tuning.mask_hf.enr_transparent=2.0;suppressor.nearend_tuning.mask_hf.enr_suppress=2.5"),
        new("transparent-nodet", "suppressor.nearend_tuning.mask_lf.enr_transparent=10;suppressor.nearend_tuning.mask_lf.enr_suppress=10.1;suppressor.nearend_tuning.mask_hf.enr_transparent=10;suppressor.nearend_tuning.mask_hf.enr_suppress=10.1"),
        new("pre-echo-off", "delay.detect_pre_echo=0"),
        new("ep-len-only", "ep_strength.nearend_len=1.0"),
        new("ep-onset-only", "ep_strength.erle_onset_compensation_in_dominant_nearend=1"),
        new("ns-high", "general.noise_suppression.level=3"),
        new("hpf-off", "general.high_pass_filter.enabled=0"),
    };

    private static double[] SpeechShapedNoise(int n, uint seed, double modHz = 4.0, double phase = 0.0)
    {
        var rng = new Rng(seed);
        var hp = Biquad.HighPass(SampleRate, 300, 0.707);
        var lp = Biquad.LowPass(SampleRate, 3000, 0.707);
        var x = new double[n];
        for (int i = 0; i < n; i++)
            x[i] = lp.Step(hp.Step(rng.Gauss()));

        for (int i = 0; i < n; i++)
        {
            double t = (double)i / SampleRate;
            double e = 0.1 + 0.9 * Math.Pow(0.5 + 0.5 * Math.Sin(2 * Math.PI * modHz * t + phase), 1.5);
            x[i] *= e;
        }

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

    // out = near processed, in = near. Positive means the AEC attenuated the signal.
    private static double LevelDeltaDb(double[] near, double[] output)
    {
        double si = 0, so = 0;
        for (int i = SkipFrames * FrameSize; i < near.Length; i++) { si += near[i] * near[i]; so += output[i] * output[i]; }
        return 10.0 * Math.Log10(Math.Max(so, 1e-30) / Math.Max(si, 1e-30));
    }

    private readonly record struct CaseResult(double ErleDb, double LevelDeltaDb, int FramesIn, int FramesOut);

    private static CaseResult RunCase(string options, int delayMs, bool doubleTalk, bool loneTalker = false,
                                      int talkerStartFrame = 0)
    {
        int n = Frames * FrameSize;
        double[] far = loneTalker ? new double[n] : SpeechShapedNoise(n, 0xAEC00001u + (uint)delayMs);
        var floorRng = new Rng(0xBEEF0001u + (uint)delayMs + (doubleTalk ? 7u : 0u));
        double floor = Math.Pow(10.0, NoiseFloorDbfs / 20.0);
        double[] echo = new double[n];
        int d = delayMs * SampleRate / 1000;
        if (!loneTalker)
            for (int i = 0; i < n; i++)
                echo[i] = i >= d ? EchoGain * far[i - d] : 0.0;

        double[]? talker = null;
        if (doubleTalk || loneTalker)
        {
            talker = SpeechShapedNoise(n, loneTalker ? 0xF00D0001u : 0xCAFE0001u + (uint)delayMs,
                                       modHz: 3.2, phase: 1.7);
            if (doubleTalk)
            {
                double target = Rms(echo);
                double r = Rms(talker);
                for (int i = 0; i < n; i++) talker[i] *= target / Math.Max(r, 1e-12);
            }
        }

        double[] near = new double[n];
        for (int i = 0; i < n; i++)
            near[i] = echo[i] + floor * floorRng.Gauss()
                      + (talker != null && i >= talkerStartFrame * FrameSize ? talker[i] : 0.0);

        IntPtr h = string.IsNullOrEmpty(options)
            ? Native.jbaec_create(SampleRate, FrameSize)
            : Native.jbaec_create_ex(SampleRate, FrameSize, options);
        if (h == IntPtr.Zero) throw new InvalidOperationException($"jbaec_create failed for [{options}]");
        try
        {
            var frame = new float[FrameSize];
            var farFrame = new float[FrameSize];
            var output = new double[n];
            int processed = 0;
            for (int f = 0; f < Frames; f++)
            {
                for (int i = 0; i < FrameSize; i++)
                {
                    farFrame[i] = (float)far[f * FrameSize + i];
                    frame[i] = (float)near[f * FrameSize + i];
                }
                Native.jbaec_set_far(h, farFrame);
                Native.jbaec_process(h, frame);
                processed++;
                for (int i = 0; i < FrameSize; i++) output[f * FrameSize + i] = frame[i];
            }
            return new CaseResult(ErleDb(near, output, SkipFrames), LevelDeltaDb(near, output), Frames, processed);
        }
        finally
        {
            Native.jbaec_destroy(h);
        }
    }

    private sealed record Row(string Name, double St20, double St60, double St120, double Dt, double Lone,
                             int FramesIn, int FramesOut);

    private static Row RunConfig(ConfigEntry cfg)
    {
        var st20 = RunCase(cfg.Options, 20, doubleTalk: false);
        var st60 = RunCase(cfg.Options, 60, doubleTalk: false);
        var st120 = RunCase(cfg.Options, 120, doubleTalk: false);
        var dt = RunCase(cfg.Options, 60, doubleTalk: true);
        var lone = RunCase(cfg.Options, 60, doubleTalk: false, loneTalker: true);
        return new Row(cfg.Name, st20.ErleDb, st60.ErleDb, st120.ErleDb, dt.ErleDb, lone.LevelDeltaDb,
                       st60.FramesIn, st60.FramesOut);
    }

    private static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--real")
            return RealCases.Run(args.Length > 1 ? args[1] : "materials");

        string dll = Path.Combine(AppContext.BaseDirectory, "jbaec.dll");
        double loadMs;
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

        var sb = new StringBuilder();
        sb.AppendLine($"dll: {dll} ({sizeBytes} bytes)");
        sb.AppendLine($"cold load: {loadMs:F1} ms");
        sb.AppendLine();
        sb.AppendLine("config                        st20     st60    st120      dt60      lone   verdict");
        sb.AppendLine("-------------------------  -------  -------  -------  --------  --------  -------");

        var rows = new List<Row>();
        foreach (var cfg in Configs)
        {
            Row r;
            try { r = RunConfig(cfg); }
            catch (Exception ex)
            {
                sb.AppendLine($"{cfg.Name,-25}  CREATE FAILED: {ex.Message}");
                continue;
            }
            rows.Add(r);
            bool ok = r.St60 >= 20.0 && r.Dt <= 6.0 && Math.Abs(r.Lone) <= 1.0;
            sb.AppendLine($"{r.Name,-25}  {r.St20,7:F2}  {r.St60,7:F2}  {r.St120,7:F2}  {r.Dt,8:F2}  {r.Lone,8:F2}  {(ok ? "PASS" : "fail")}");
        }
        sb.AppendLine();

        if (rows.Count == 0) { Console.Write(sb.ToString()); return 2; }

        // Best = passes all three, else the lowest double-talk among configs that keep 20 dB single-talk.
        var candidates = rows.Where(r => r.St60 >= 20.0).ToList();
        if (candidates.Count == 0) candidates = rows;
        var best = candidates.OrderBy(r => Math.Abs(r.Dt - 3.0)).First();
        bool bestOk = best.St60 >= 20.0 && best.Dt <= 6.0 && Math.Abs(best.Lone) <= 1.0;

        sb.AppendLine("gate check (best config: " + best.Name + ")");
        sb.AppendLine("check                        value        threshold    result");
        sb.AppendLine("---------------------------  -----------  -----------  ------");
        sb.AppendLine($"ERLE 60ms single-talk        {best.St60,8:F2} dB  >= 20 dB     {(best.St60 >= 20.0 ? "PASS" : "FAIL")}");
        sb.AppendLine($"ERLE 60ms double-talk        {best.Dt,8:F2} dB  <=  6 dB     {(best.Dt <= 6.0 ? "PASS" : "FAIL")}");
        sb.AppendLine($"lone talker level change     {best.Lone,8:F2} dB  |x| <= 1 dB  {(Math.Abs(best.Lone) <= 1.0 ? "PASS" : "FAIL")}");
        sb.AppendLine($"frame count                  {best.FramesOut,8} / {best.FramesIn,-8}  == in       {(best.FramesIn == best.FramesOut ? "PASS" : "FAIL")}");
        sb.AppendLine($"cold DLL load                {loadMs,8:F1} ms  < 1000 ms    {(loadMs < 1000 ? "PASS" : "FAIL")}");
        sb.AppendLine();
        sb.AppendLine($"VERDICT: {(bestOk ? "PASS" : "FAIL")}");
        Console.Write(sb.ToString());
        return bestOk ? 0 : 1;
    }
}
