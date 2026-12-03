using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace AecGate;

/// <summary>
/// Real-content cases: music as far end, speaker bleed plus a real spoken-word
/// recording as near end. Writes input/output WAVs for auditioning.
/// </summary>
internal static class RealCases
{
    private const int Sr = 48000;
    private const int Frame = 480;
    private const int EchoDelayMs = 40;
    private const double BleedGain = 0.5;

    // The APM output lags the input by a fixed amount (measured, see report).
    private const int MaxLagSamples = 4800; // 100 ms search range

    public const string TunedEnr4 =
        "suppressor.dominant_nearend_detection.enr_threshold=4;" +
        "suppressor.dominant_nearend_detection.snr_threshold=10;" +
        "suppressor.nearend_tuning.mask_lf.enr_transparent=10;" +
        "suppressor.nearend_tuning.mask_lf.enr_suppress=10.1;" +
        "suppressor.nearend_tuning.mask_hf.enr_transparent=10;" +
        "suppressor.nearend_tuning.mask_hf.enr_suppress=10.1";

    private static string Tuned(int enr) =>
        $"suppressor.dominant_nearend_detection.enr_threshold={enr};" +
        "suppressor.dominant_nearend_detection.snr_threshold=10;" +
        "suppressor.nearend_tuning.mask_lf.enr_transparent=10;" +
        "suppressor.nearend_tuning.mask_lf.enr_suppress=10.1;" +
        "suppressor.nearend_tuning.mask_hf.enr_transparent=10;" +
        "suppressor.nearend_tuning.mask_hf.enr_suppress=10.1";

    private static string Grad2(int enr) =>
        $"suppressor.dominant_nearend_detection.enr_threshold={enr};" +
        "suppressor.dominant_nearend_detection.snr_threshold=10;" +
        "suppressor.nearend_tuning.mask_lf.enr_transparent=2.0;" +
        "suppressor.nearend_tuning.mask_lf.enr_suppress=2.2;" +
        "suppressor.nearend_tuning.mask_hf.enr_transparent=1.0;" +
        "suppressor.nearend_tuning.mask_hf.enr_suppress=1.2";

    private static string Grad3(int enr) =>
        $"suppressor.dominant_nearend_detection.enr_threshold={enr};" +
        "suppressor.dominant_nearend_detection.snr_threshold=10;" +
        "suppressor.nearend_tuning.mask_lf.enr_transparent=4.0;" +
        "suppressor.nearend_tuning.mask_lf.enr_suppress=4.2;" +
        "suppressor.nearend_tuning.mask_hf.enr_transparent=2.0;" +
        "suppressor.nearend_tuning.mask_hf.enr_suppress=2.5";

    private sealed record ConfigEntry(string Name, string Options);

    private sealed record Case(string Id, string Label, double[] Far, double[] Near, double[] Speech, bool TalkerCase);

    private sealed record Metrics(double Erle, double SpGain, double SpRms, double LoudDelta, int Lag);

    private static float[] ReadWav(string path)
    {
        byte[] b = File.ReadAllBytes(path);
        if (b[0] != 'R' || b[1] != 'I' || b[2] != 'F' || b[3] != 'F')
            throw new InvalidDataException($"{path}: not RIFF");
        int pos = 12;
        int channels = 1, bits = 16, fmt = 1;
        int dataOff = -1, dataLen = 0;
        while (pos + 8 <= b.Length)
        {
            string id = Encoding.ASCII.GetString(b, pos, 4);
            int len = BitConverter.ToInt32(b, pos + 4);
            if (id == "fmt ")
            {
                fmt = BitConverter.ToUInt16(b, pos + 8);
                channels = BitConverter.ToUInt16(b, pos + 10);
                bits = BitConverter.ToUInt16(b, pos + 22);
            }
            else if (id == "data")
            {
                dataOff = pos + 8;
                dataLen = len;
                break;
            }
            pos += 8 + len + (len & 1);
        }
        if (dataOff < 0) throw new InvalidDataException($"{path}: no data chunk");
        int bytesPerSample = bits / 8;
        int frames = dataLen / (bytesPerSample * channels);
        var outp = new float[frames];
        for (int i = 0; i < frames; i++)
        {
            int o = dataOff + i * bytesPerSample * channels;
            outp[i] = fmt == 3
                ? BitConverter.ToSingle(b, o)
                : BitConverter.ToInt16(b, o + (channels - 1) * 2) / 32768f;
        }
        return outp;
    }

    private static void WriteWav(string path, double[] x)
    {
        double peak = 0;
        foreach (double v in x) peak = Math.Max(peak, Math.Abs(v));
        double scale = peak > 0.99 ? 0.99 / peak : 1.0;
        var pcm = new byte[x.Length * 2];
        for (int i = 0; i < x.Length; i++)
        {
            short s = (short)Math.Clamp(Math.Round(x[i] * scale * 32767.0), -32768, 32767);
            pcm[2 * i] = (byte)(s & 0xff);
            pcm[2 * i + 1] = (byte)((s >> 8) & 0xff);
        }
        using var fs = File.Create(path);
        using var w = new BinaryWriter(fs);
        w.Write(new[] { (byte)'R', (byte)'I', (byte)'F', (byte)'F' });
        w.Write(36 + pcm.Length);
        w.Write(new[] { (byte)'W', (byte)'A', (byte)'V', (byte)'E' });
        w.Write(new[] { (byte)'f', (byte)'m', (byte)'t', (byte)' ' });
        w.Write(16);
        w.Write((short)1);
        w.Write((short)1);
        w.Write(Sr);
        w.Write(Sr * 2);
        w.Write((short)2);
        w.Write((short)16);
        w.Write(new[] { (byte)'d', (byte)'a', (byte)'t', (byte)'a' });
        w.Write(pcm.Length);
        w.Write(pcm);
    }

    private static (double[] output, int framesIn, int framesOut) Process(string options, double[] far, double[] near)
    {
        int frames = Math.Min(far.Length, near.Length) / Frame;
        IntPtr h = string.IsNullOrEmpty(options)
            ? Native.jbaec_create(Sr, Frame)
            : Native.jbaec_create_ex(Sr, Frame, options);
        if (h == IntPtr.Zero) throw new InvalidOperationException($"jbaec_create failed for [{options}]");
        try
        {
            var buf = new float[Frame];
            var farBuf = new float[Frame];
            var output = new double[frames * Frame];
            int done = 0;
            for (int f = 0; f < frames; f++)
            {
                for (int i = 0; i < Frame; i++)
                {
                    farBuf[i] = (float)far[f * Frame + i];
                    buf[i] = (float)near[f * Frame + i];
                }
                Native.jbaec_set_far(h, farBuf);
                Native.jbaec_process(h, buf);
                done++;
                for (int i = 0; i < Frame; i++) output[f * Frame + i] = buf[i];
            }
            return (output, frames, done);
        }
        finally
        {
            Native.jbaec_destroy(h);
        }
    }

    private static double ErleDb(double[] near, double[] output, int skipFrames = 200)
    {
        double sn = 0, so = 0;
        for (int i = skipFrames * Frame; i < output.Length; i++) { sn += near[i] * near[i]; so += output[i] * output[i]; }
        return 10 * Math.Log10(sn / Math.Max(so, 1e-30));
    }

    private static double LevelDeltaDb(double[] input, double[] output, int skipFrames = 200)
    {
        double si = 0, so = 0;
        for (int i = skipFrames * Frame; i < output.Length; i++) { si += input[i] * input[i]; so += output[i] * output[i]; }
        return 10 * Math.Log10(Math.Max(so, 1e-30) / Math.Max(si, 1e-30));
    }

    /// <summary>Lag in samples such that output[k + lag] corresponds to speech[k].</summary>
    private static int FindLag(double[] speech, double[] output)
    {
        int n = Math.Min(speech.Length, output.Length);
        const int dec = 32;
        int m = n / dec;
        var s = new double[m];
        var o = new double[m];
        for (int i = 0; i < m; i++)
        {
            double a = 0, b = 0;
            for (int j = 0; j < dec; j++) { a += speech[i * dec + j]; b += output[i * dec + j]; }
            s[i] = a; o[i] = b;
        }
        int coarseMax = MaxLagSamples / dec;
        int bestLag = 0;
        double bestScore = -1;
        for (int lag = 0; lag <= coarseMax; lag++)
        {
            double r = 0, es = 0, eo = 0;
            for (int i = 0; i + lag < m; i++)
            {
                r += s[i] * o[i + lag];
                es += s[i] * s[i];
                eo += o[i + lag] * o[i + lag];
            }
            double score = Math.Abs(r) / Math.Sqrt(es * eo + 1e-30);
            if (score > bestScore) { bestScore = score; bestLag = lag * dec; }
        }
        // Refine at full rate around the coarse estimate.
        int lo = Math.Max(0, bestLag - dec), hi = Math.Min(MaxLagSamples, bestLag + dec);
        int fineLag = bestLag;
        bestScore = -1;
        for (int lag = lo; lag <= hi; lag++)
        {
            double r = 0, es = 0, eo = 0;
            for (int i = 0; i + lag < n; i += 4)
            {
                r += speech[i] * output[i + lag];
                es += speech[i] * speech[i];
                eo += output[i + lag] * output[i + lag];
            }
            double score = Math.Abs(r) / Math.Sqrt(es * eo + 1e-30);
            if (score > bestScore) { bestScore = score; fineLag = lag; }
        }
        return fineLag;
    }

    /// <summary>Frame mask of speech-active 10 ms frames, from the clean speech.</summary>
    private static bool[] SpeechMask(double[] speech)
    {
        int frames = speech.Length / Frame;
        var rms = new double[frames];
        for (int f = 0; f < frames; f++)
        {
            double s = 0;
            for (int i = 0; i < Frame; i++) s += speech[f * Frame + i] * speech[f * Frame + i];
            rms[f] = Math.Sqrt(s / Frame);
        }
        var sorted = rms.OrderBy(v => v).ToArray();
        double p95 = sorted[(int)(0.95 * (sorted.Length - 1))];
        double thresh = p95 * Math.Pow(10, -20.0 / 20.0);
        var mask = new bool[frames];
        for (int f = 0; f < frames; f++) mask[f] = rms[f] >= thresh;
        return mask;
    }

    /// <summary>Least-squares gain from clean speech to lag-aligned output over speech-active frames.</summary>
    private static (double gainDb, double rmsRatioDb, double activeSeconds) SpeechPreservation(
        double[] speech, double[] output, bool[] mask, int lag)
    {
        double ss = 0, so_s = 0, so2 = 0;
        int active = 0;
        int limit = Math.Min(mask.Length, (output.Length - lag) / Frame);
        for (int f = 0; f < limit; f++)
        {
            if (!mask[f]) continue;
            active++;
            for (int i = 0; i < Frame; i++)
            {
                double s = speech[f * Frame + i];
                double o = output[f * Frame + i + lag];
                ss += s * s;
                so_s += o * s;
                so2 += o * o;
            }
        }
        double g = so_s / Math.Max(ss, 1e-30);
        double gainDb = 20 * Math.Log10(Math.Max(Math.Abs(g), 1e-9));
        double rmsDb = 10 * Math.Log10(Math.Max(so2, 1e-30) / Math.Max(ss, 1e-30));
        return (gainDb, rmsDb, active * Frame / (double)Sr);
    }

    private static Metrics Measure(Case c, double[] output, bool[] mask, int lag)
    {
        double erle = ErleDb(c.Near, output);
        if (c.TalkerCase)
        {
            var sp = SpeechPreservation(c.Speech, output, mask, lag);
            return new Metrics(erle, sp.gainDb, sp.rmsRatioDb, 0, lag);
        }
        if (c.Far.All(v => v == 0))
            return new Metrics(erle, 0, 0, LevelDeltaDb(c.Near, output), lag);
        return new Metrics(erle, 0, 0, 0, lag);
    }

    public static int Run(string materialsRoot)
    {
        string wavDir = Path.Combine(materialsRoot, "wav");
        string outDir = Path.Combine(materialsRoot, "out");
        Directory.CreateDirectory(outDir);

        double[] bass = ReadWav(Path.Combine(wavDir, "music-bass.wav")).Select(v => (double)v).ToArray();
        double[] vocal = ReadWav(Path.Combine(wavDir, "music-vocal.wav")).Select(v => (double)v).ToArray();
        double[] speech = ReadWav(Path.Combine(wavDir, "speech.wav")).Select(v => (double)v).ToArray();

        int n = new[] { bass.Length, vocal.Length, speech.Length }.Min();
        speech = speech.Take(n).ToArray();
        bass = bass.Take(n).ToArray();
        vocal = vocal.Take(n).ToArray();

        int d = EchoDelayMs * Sr / 1000;
        double[] Bleed(double[] music)
        {
            var e = new double[n];
            for (int i = d; i < n; i++) e[i] = BleedGain * music[i - d];
            return e;
        }
        double[] Mix(params double[][] parts)
        {
            var m = new double[n];
            foreach (var p in parts) for (int i = 0; i < n; i++) m[i] += p[i];
            return m;
        }
        double[] Silence() => new double[n];

        var cases = new List<Case>
        {
            new("case-1", "bass single-talk", bass, Bleed(bass), speech, false),
            new("case-2", "bass double-talk", bass, Mix(Bleed(bass), speech), speech, true),
            new("case-3", "vocal single-talk", vocal, Bleed(vocal), speech, false),
            new("case-4", "vocal double-talk", vocal, Mix(Bleed(vocal), speech), speech, true),
            new("case-5", "lone speech, music silent", Silence(), speech, speech, false),
        };

        var mask = SpeechMask(speech);
        var sweep = new List<ConfigEntry>
        {
            new("stock", ""),
            new("transparent-enr4", Tuned(4)),
            new("transparent-enr3", Tuned(3)),
            new("transparent-enr2", Tuned(2)),
            new("transparent-nodet", "suppressor.nearend_tuning.mask_lf.enr_transparent=10;" +
                                     "suppressor.nearend_tuning.mask_lf.enr_suppress=10.1;" +
                                     "suppressor.nearend_tuning.mask_hf.enr_transparent=10;" +
                                     "suppressor.nearend_tuning.mask_hf.enr_suppress=10.1"),
            new("all-transparent", "suppressor.normal_tuning.mask_lf.enr_transparent=10;" +
                                   "suppressor.normal_tuning.mask_lf.enr_suppress=10.1;" +
                                   "suppressor.normal_tuning.mask_hf.enr_transparent=10;" +
                                   "suppressor.normal_tuning.mask_hf.enr_suppress=10.1;" +
                                   "suppressor.nearend_tuning.mask_lf.enr_transparent=10;" +
                                   "suppressor.nearend_tuning.mask_lf.enr_suppress=10.1;" +
                                   "suppressor.nearend_tuning.mask_hf.enr_transparent=10;" +
                                   "suppressor.nearend_tuning.mask_hf.enr_suppress=10.1"),
            new("normal-grad2", "suppressor.normal_tuning.mask_lf.enr_transparent=2.0;" +
                                "suppressor.normal_tuning.mask_lf.enr_suppress=2.2;" +
                                "suppressor.normal_tuning.mask_hf.enr_transparent=1.0;" +
                                "suppressor.normal_tuning.mask_hf.enr_suppress=1.2;" +
                                "suppressor.nearend_tuning.mask_lf.enr_transparent=10;" +
                                "suppressor.nearend_tuning.mask_lf.enr_suppress=10.1;" +
                                "suppressor.nearend_tuning.mask_hf.enr_transparent=10;" +
                                "suppressor.nearend_tuning.mask_hf.enr_suppress=10.1"),
            new("grad2-enr4", Grad2(4)),
            new("grad3-enr4", Grad3(4)),
            new("grad3-enr2", Grad3(2)),
        };
        const int reps = 3;

        var sb = new StringBuilder();
        sb.AppendLine($"materials: {materialsRoot}");
        sb.AppendLine($"excerpt: {n / (double)Sr:F1} s, {Sr} Hz mono, bleed = {BleedGain} x far at {EchoDelayMs} ms");
        sb.AppendLine($"speech-active: {mask.Count(x => x) * Frame / (double)Sr:F1} s of {n / (double)Sr:F1} s (frames > p95 - 20 dB)");
        sb.AppendLine();
        sb.AppendLine("config              st_bass  st_vocal | dt_bass: erle   gain    rms  | dt_vocal: erle   gain    rms  | lone");
        sb.AppendLine("------------------  -------  --------  ------------------------------  -------------------------------  ------");

        var all = new Dictionary<string, Dictionary<string, Metrics>>();
        var spread = new Dictionary<string, Dictionary<string, (double erleMin, double erleMax, double spMin, double spMax)>>();
        foreach (var cfg in sweep)
        {
            var per = new Dictionary<string, Metrics>();
            var spr = new Dictionary<string, (double, double, double, double)>();
            foreach (var c in cases)
            {
                var ms = new List<Metrics>();
                for (int rep = 0; rep < reps; rep++)
                {
                    var (output, _, _) = Process(cfg.Options, c.Far, c.Near);
                    int lag = c.Speech.Length > 0 && (c.TalkerCase || c.Far.All(v => v == 0))
                        ? FindLag(c.Speech, output)
                        : 0;
                    ms.Add(Measure(c, output, mask, lag));
                }
                per[c.Id] = new Metrics(
                    ms.Average(m => m.Erle), ms.Average(m => m.SpGain), ms.Average(m => m.SpRms),
                    ms.Average(m => m.LoudDelta), ms[0].Lag);
                spr[c.Id] = (ms.Min(m => m.Erle), ms.Max(m => m.Erle), ms.Min(m => m.SpGain), ms.Max(m => m.SpGain));
            }
            all[cfg.Name] = per;
            spread[cfg.Name] = spr;
            sb.AppendLine($"{cfg.Name,-18}  {per["case-1"].Erle,7:F2}  {per["case-3"].Erle,8:F2} |" +
                          $"  {per["case-2"].Erle,6:F2}  {per["case-2"].SpGain,6:F2}  {per["case-2"].SpRms,5:F2} |" +
                          $"  {per["case-4"].Erle,6:F2}  {per["case-4"].SpGain,6:F2}  {per["case-4"].SpRms,5:F2} |" +
                          $"  {per["case-5"].LoudDelta,5:F2}");
        }
        sb.AppendLine();
        sb.AppendLine($"pipeline lag (samples): {string.Join(", ", all["stock"].Select(kv => kv.Key + "=" + kv.Value.Lag))}");

        // Best: keeps >= 21 dB single-talk on both pieces (1 dB margin over the gate), then preserves speech.
        string bestName = all
            .Where(kv => kv.Value["case-1"].Erle >= 21.0 && kv.Value["case-3"].Erle >= 21.0)
            .OrderByDescending(kv => Math.Min(kv.Value["case-2"].SpGain, kv.Value["case-4"].SpGain))
            .Select(kv => kv.Key)
            .DefaultIfEmpty("stock")
            .First();
        var bestPer = all[bestName];
        // Diagnostic: far-end music present but near-end is speech only. Isolates linear-filter
        // damage to the talker from suppressor action.
        {
            var diagOut = Process(sweep.First(x => x.Name == bestName).Options, vocal, speech).output;
            int lag = FindLag(speech, diagOut);
            var sp = SpeechPreservation(speech, diagOut, mask, lag);
            sb.AppendLine($"diagnostic speech-only near, vocal music far ({bestName}): sp_gain={sp.gainDb:F2} dB, sp_rms={sp.rmsRatioDb:F2} dB");
        }

        sb.AppendLine($"best by criteria: {bestName}  " +
                      $"(st {bestPer["case-1"].Erle:F2}/{bestPer["case-3"].Erle:F2} dB, " +
                      $"speech {bestPer["case-2"].SpGain:F2}/{bestPer["case-4"].SpGain:F2} dB, " +
                      $"lone {bestPer["case-5"].LoudDelta:F2} dB)");

        // 20 s excerpts starting 2 s in, so the operator has converged audio to judge.
        const int excerptOffset = 2 * Sr;
        const int excerptLen = 20 * Sr;
        double[] Excerpt(double[] x)
        {
            int len = Math.Min(excerptLen, x.Length - excerptOffset);
            return x.Skip(excerptOffset).Take(len).ToArray();
        }

        void WriteCase(string name, Case c, double[] output)
        {
            WriteWav(Path.Combine(outDir, $"{name}-input.wav"), Excerpt(c.Near));
            WriteWav(Path.Combine(outDir, $"{name}-output.wav"), Excerpt(output));
        }

        var bestCfg = sweep.First(x => x.Name == bestName);
        foreach (var c in cases)
        {
            var (output, _, _) = Process(bestCfg.Options, c.Far, c.Near);
            WriteCase(c.Id, c, output);
        }
        // Comparison: stock behaviour on the two double-talk cases.
        foreach (var c in cases.Where(x => x.TalkerCase))
        {
            var (output, _, _) = Process("", c.Far, c.Near);
            WriteWav(Path.Combine(outDir, $"{c.Id}-stock-output.wav"), Excerpt(output));
        }
        if (bestName != "transparent-enr4")
        {
            foreach (var c in cases.Where(x => x.TalkerCase))
            {
                var (output, _, _) = Process(TunedEnr4, c.Far, c.Near);
                WriteWav(Path.Combine(outDir, $"{c.Id}-transparent-enr4-output.wav"), Excerpt(output));
            }
        }

        sb.AppendLine();
        sb.AppendLine($"reps per number: {reps}");
        sb.AppendLine("spread on " + bestName + ": " +
            string.Join("; ", spread[bestName].Select(kv =>
                $"{kv.Key} erle {kv.Value.erleMin:F1}-{kv.Value.erleMax:F1}, sp {kv.Value.spMin:F1}-{kv.Value.spMax:F1}")));
        sb.AppendLine();
        sb.AppendLine("wavs (20 s excerpts, 48 kHz 16-bit mono): " + outDir);
        sb.AppendLine($"  case-N-* = {bestName}; case-N-stock-output = stock AEC3");
        Console.Write(sb.ToString());
        return 0;
    }
}
