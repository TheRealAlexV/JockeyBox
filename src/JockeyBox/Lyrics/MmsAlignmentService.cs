using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using JockeyBox.Separation;
using JockeyBox.Tools;
using Process = System.Diagnostics.Process;

namespace JockeyBox.Lyrics;

/// <summary>
/// Outcome of one MMS forced-alignment run. <see cref="Ok"/> false carries a
/// typed <see cref="Reason"/>: the sidecar's own tokens (<c>no_model</c>,
/// <c>no_audio</c>, <c>empty_input</c>, <c>align_failed</c>) or the spawn-side
/// ones (<c>timeout</c>, <c>no_python</c>, <c>no_script</c>, <c>spawn_failed</c>,
/// <c>no_output</c>, <c>bad_output</c>, <c>cancelled</c>).
/// </summary>
public sealed record MmsAlignResult(
    bool Ok,
    string? Reason,
    IReadOnlyList<LyricLine>? Lines,
    double MeanScore,
    string? Detail = null);

/// <summary>
/// Runs the <c>mms_align.py</c> sidecar (torchaudio MMS_FA forced alignment) in
/// the shared UVR venv, the same interpreter <see cref="SeparationEngine"/> uses.
///
/// <para>This service is deliberately write-free: it never touches the lyrics
/// cache and never calls <c>SetLyricsSource</c>. It returns timings; the caller
/// decides what to do with them.</para>
/// </summary>
public sealed class MmsAlignmentService
{
    // Measured on this machine (torch 2.13 CPU-only, 121 s stem): 34 s total once
    // the sidecar aligns 20 s windows instead of 62.5 ms ones. Even a 6-minute
    // song is ~85 s, so 5 min keeps ~3.5x headroom over the slow path; raising it
    // further would only delay noticing a genuinely hung sidecar.
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);

    private readonly string _scriptPath;
    private readonly string? _configuredPython;

    public MmsAlignmentService(string? scriptPath = null, string? configuredPython = null)
    {
        _configuredPython = configuredPython;
        // Same resolution rule as LyricAlignmentService: AnalysisScripts stays
        // loose beside the real exe, not inside the single-file extraction dir.
        var exeDir = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
        _scriptPath = scriptPath ?? Path.Combine(exeDir, "AnalysisScripts", "analysis", "mms_align.py");
    }

    /// <summary>
    /// Aligns <paramref name="lines"/> to <paramref name="audioPath"/>. Progress
    /// lines from the sidecar arrive as (percent, stage). Never throws for a
    /// sidecar failure; inspect <see cref="MmsAlignResult.Ok"/>.
    /// </summary>
    public async Task<MmsAlignResult> AlignAsync(
        string audioPath,
        IReadOnlyList<string> lines,
        string? languageHint = null,
        IProgress<(int Percent, string Stage)>? progress = null,
        CancellationToken ct = default,
        string? trackKey = null)
    {
        if (string.IsNullOrWhiteSpace(audioPath) || !File.Exists(audioPath))
            return Fail("no_audio", "the separated lead file does not exist");

        var python = ResolvePython();
        if (python is null)
            return Fail("no_python");
        if (!File.Exists(_scriptPath))
            return Fail("no_script");

        var tempDir = Path.Combine(Path.GetTempPath(), "JockeyBox_MmsAlign_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var inputJsonPath = Path.Combine(tempDir, "input.json");
        var outputJsonPath = Path.Combine(tempDir, "output.json");

        // Failure artefacts are copied here before the temp directory is deleted,
        // so a failed alignment leaves the sidecar's own output and stderr behind.
        var label = string.IsNullOrWhiteSpace(trackKey)
            ? Path.GetFileNameWithoutExtension(audioPath)
            : trackKey;
        var progressLines = new List<string>(64);
        var tap = new ProgressTap(progress, progressLines);
        var stderr = "";

        try
        {
            var inputPayload = new
            {
                lines = lines.Select(text => new { text }).ToList(),
                language_hint = languageHint,
            };
            await File.WriteAllTextAsync(
                inputJsonPath,
                JsonSerializer.Serialize(inputPayload),
                Encoding.UTF8,
                ct);

            var psi = new ProcessStartInfo
            {
                FileName = python,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add(_scriptPath);
            psi.ArgumentList.Add(audioPath);
            psi.ArgumentList.Add(inputJsonPath);
            psi.ArgumentList.Add(outputJsonPath);

            psi.Environment["PYTHONIOENCODING"] = "utf-8";
            psi.Environment["PYTHONUTF8"] = "1";
            // Same directory the separators own, so the checkpoint is shared and
            // not re-downloaded into the user profile.
            psi.Environment["JOCKEYBOX_MMS_MODELS"] = SeparationEngine.ModelsDir;

            using var proc = new Process { StartInfo = psi };
            try
            {
                proc.Start();
            }
            catch (Exception ex)
            {
                Log.Warn("mms align spawn failed: " + ex.Message);
                return Fail("spawn_failed");
            }

            // Drain both pipes while the child runs; progress arrives on stdout.
            var stdoutTask = PumpAsync(proc.StandardOutput, tap);
            var stderrTask = proc.StandardError.ReadToEndAsync();
            var processTask = proc.WaitForExitAsync();

            try
            {
                var finished = await Task.WhenAny(processTask, Task.Delay(Timeout, ct));
                if (finished != processTask)
                {
                    try { proc.Kill(true); } catch { }
                    try { await Task.WhenAny(stderrTask, Task.Delay(TimeSpan.FromSeconds(2))); } catch { }
                    try { await Task.WhenAny(stdoutTask, Task.Delay(TimeSpan.FromSeconds(2))); } catch { }
                    stderr = stderrTask.IsCompletedSuccessfully ? stderrTask.Result : "";

                    var reason = ct.IsCancellationRequested ? "cancelled" : "timeout";
                    if (reason == "timeout")
                        Log.Warn(
                            $"mms align timed out after {Timeout.TotalMinutes:0} min; killed the sidecar; " +
                            $"last progress {LastProgress(progressLines)}; " +
                            $"recording {progressLines.Count} stdout line(s)");
                    ArchiveFailure(label, outputJsonPath, reason, "", stderr, progressLines);
                    return Fail(reason, reason == "timeout"
                        ? $"the sidecar did not finish within {Timeout.TotalMinutes:0} minutes"
                        : "the alignment run was cancelled");
                }

                await processTask;
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(true); } catch { }
                ArchiveFailure(label, outputJsonPath, "cancelled", "", stderr, progressLines);
                return Fail("cancelled", "the alignment run was cancelled");
            }

            await stdoutTask;
            stderr = await stderrTask;

            // A non-zero exit is always worth a line, even when the child said
            // nothing: an empty stderr is itself the diagnosis.
            if (proc.ExitCode != 0)
                Log.Warn(string.IsNullOrWhiteSpace(stderr)
                    ? $"mms align sidecar exited {proc.ExitCode}: stderr was empty"
                    : $"mms align sidecar exited {proc.ExitCode}: {stderr.Trim()}");

            if (!File.Exists(outputJsonPath))
            {
                ArchiveFailure(label, outputJsonPath, "no_output", "", stderr, progressLines);
                return Fail("no_output", $"the sidecar exited {proc.ExitCode} without writing output.json");
            }

            var outputJson = await File.ReadAllTextAsync(outputJsonPath, Encoding.UTF8, ct);
            var parsed = ParseOutput(outputJson);
            if (!parsed.Ok)
                ArchiveFailure(label, outputJsonPath, parsed.Reason ?? "align_failed",
                    parsed.Detail ?? "", stderr, progressLines);
            return parsed;
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    internal static bool TryParseProgress(string line, out int percent, out string stage)
    {
        percent = 0;
        stage = "";
        if (line is null || !line.StartsWith("progress ", StringComparison.Ordinal))
            return false;
        var parts = line.Split(' ', 3);
        if (parts.Length != 3 || !int.TryParse(parts[1], out percent))
            return false;
        if (percent < 0 || percent > 100)
            return false;
        stage = parts[2].Trim();
        return stage.Length > 0;
    }

    internal static MmsAlignResult ParseOutput(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.TryGetProperty("status", out var statusElem) && statusElem.GetString() == "error")
            {
                // The sidecar's own explanation must survive into the job row and
                // the failure artefacts, not just its typed reason.
                var detail = root.TryGetProperty("detail", out var detailElem)
                             && detailElem.ValueKind == JsonValueKind.String
                    ? detailElem.GetString()
                    : null;
                return Fail(ReasonOf(root), detail);
            }

            if (!root.TryGetProperty("lines", out var linesElem) || linesElem.ValueKind != JsonValueKind.Array)
                return Fail("bad_output");

            var lines = new List<LyricLine>();
            foreach (var lineElem in linesElem.EnumerateArray())
            {
                var text = lineElem.TryGetProperty("text", out var textElem) ? textElem.GetString() ?? "" : "";

                List<LyricWord>? words = null;
                if (lineElem.TryGetProperty("words", out var wordsElem) && wordsElem.ValueKind == JsonValueKind.Array)
                {
                    foreach (var wordElem in wordsElem.EnumerateArray())
                    {
                        if (wordElem.ValueKind != JsonValueKind.Object)
                            continue;
                        int startMs = ReadInt(wordElem, "start_ms");
                        int endMs = ReadInt(wordElem, "end_ms");
                        var wordText = wordElem.TryGetProperty("text", out var wt) ? wt.GetString() ?? "" : "";
                        double score = wordElem.TryGetProperty("score", out var sc) && sc.TryGetDouble(out var s) ? s : 0;
                        words ??= new List<LyricWord>();
                        words.Add(new LyricWord(
                            TimeSpan.FromMilliseconds(startMs),
                            TimeSpan.FromMilliseconds(endMs),
                            wordText,
                            IsSynthetic: score <= 0));
                    }
                    if (words is { Count: 0 })
                        words = null;
                }

                var time = words is { Count: > 0 } ? words[0].Start : TimeSpan.Zero;
                lines.Add(new LyricLine(time, text) { Words = words });
            }

            double mean = root.TryGetProperty("mean_score", out var meanElem) && meanElem.TryGetDouble(out var m) ? m : 0;
            return new MmsAlignResult(true, null, lines, mean);
        }
        catch (Exception)
        {
            return Fail("bad_output");
        }
    }

    private static async Task PumpAsync(
        StreamReader reader,
        IProgress<(int Percent, string Stage)>? progress)
    {
        while (await reader.ReadLineAsync() is { } line)
        {
            if (progress is not null && TryParseProgress(line, out var percent, out var stage))
                progress.Report((percent, stage));
        }
    }

    private string? ResolvePython()
    {
        if (!string.IsNullOrWhiteSpace(_configuredPython) && File.Exists(_configuredPython))
            return _configuredPython;

        // Same venv the separation engine installs and probes.
        var venvPython = Path.Combine(SeparationEngine.VenvDir, "Scripts", "python.exe");
        return File.Exists(venvPython) ? venvPython : null;
    }

    private static string ReasonOf(JsonElement root)
    {
        var reason = root.TryGetProperty("reason", out var reasonElem) ? reasonElem.GetString() : null;
        return reason is "no_model" or "no_audio" or "empty_input" or "align_failed"
            ? reason
            : "align_failed";
    }

    private static string LastProgress(IReadOnlyList<string> progressLines)
    {
        for (int i = progressLines.Count - 1; i >= 0; i--)
            if (TryParseProgress(progressLines[i], out int percent, out string stage))
                return $"{percent}% {stage}";
        return "(none)";
    }

    private static int ReadInt(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
            return 0;
        if (value.TryGetInt32(out int i))
            return i;
        return value.TryGetDouble(out double d) ? (int)Math.Round(d) : 0;
    }

    private static MmsAlignResult Fail(string reason, string? detail = null) =>
        new(false, reason, null, 0, detail);

    /// <summary>
    /// Keep what a failed alignment needs to be diagnosed: the sidecar's
    /// <c>output.json</c> (when it wrote one), its captured stderr, and the last
    /// stdout lines, under <c>&lt;home&gt;/logs/align-failures/</c>. The temp
    /// directory is deleted afterwards, so this is the only surviving copy.
    /// </summary>
    internal static void ArchiveFailure(
        string label, string outputJsonPath, string reason, string detail, string stderr,
        IReadOnlyList<string> progressLines)
    {
        try
        {
            var dir = Path.Combine(Log.DirectoryPath, "align-failures");
            Directory.CreateDirectory(dir);

            var stamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
            var baseName = stamp + "-" + SafeName(label);
            for (int n = 2; File.Exists(Path.Combine(dir, baseName + ".txt")); n++)
                baseName = stamp + "-" + SafeName(label) + "-" + n;

            if (File.Exists(outputJsonPath))
                File.Copy(outputJsonPath, Path.Combine(dir, baseName + ".json"), overwrite: true);

            var text = new StringBuilder();
            text.AppendLine("reason: " + reason);
            if (!string.IsNullOrWhiteSpace(detail))
                text.AppendLine("detail: " + detail);
            text.AppendLine("utc: " + DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            text.AppendLine("---- stderr ----");
            text.AppendLine(string.IsNullOrWhiteSpace(stderr) ? "(empty)" : stderr.TrimEnd());
            text.AppendLine("---- stdout / progress ----");
            if (progressLines.Count == 0) text.AppendLine("(none)");
            else foreach (var line in progressLines) text.AppendLine(line);
            File.WriteAllText(Path.Combine(dir, baseName + ".txt"), text.ToString(), new UTF8Encoding(false));

            Log.Warn($"mms align failure artefacts: {Path.Combine(dir, baseName)}.json/.txt");
        }
        catch (Exception ex)
        {
            Log.Warn("mms align: could not write failure artefacts: " + ex.Message);
        }
    }

    private static string SafeName(string? label)
    {
        var raw = (label ?? "").Trim();
        if (raw.Length == 0) return "align";

        var invalid = Path.GetInvalidFileNameChars();
        var chars = raw.Select(c => invalid.Contains(c) || c == '/' || c == '\\' ? '_' : c).ToArray();
        var name = new string(chars).Trim();
        return name.Length == 0 ? "align" : name;
    }

    /// <summary>
    /// Forwards progress to the caller and keeps the last 40 lines, which is what
    /// a timed-out run records: the child is killed before it can say why.
    /// </summary>
    private sealed class ProgressTap : IProgress<(int Percent, string Stage)>
    {
        private readonly IProgress<(int Percent, string Stage)>? _inner;
        private readonly List<string> _log;

        public ProgressTap(IProgress<(int Percent, string Stage)>? inner, List<string> log)
        {
            _inner = inner;
            _log = log;
        }

        public void Report((int Percent, string Stage) value)
        {
            lock (_log)
            {
                _log.Add($"{value.Percent}% {value.Stage}");
                if (_log.Count > 40) _log.RemoveAt(0);
            }

            _inner?.Report(value);
        }
    }
}
