using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using JockeyBox.Settings;
using JockeyBox.Tools;

namespace JockeyBox.Separation;

/// <summary>
/// Vocal-removal engine backed by the UVR model family, executed through the
/// audio-separator CLI (the headless implementation of Ultimate Vocal Remover)
/// running in a private Python venv under %APPDATA%\JockeyBox.
///
/// The engine owns two directories:
///   uvr-venv\    - dedicated Python virtual environment with audio-separator
///   uvr-models\  - downloaded UVR model files (fetched on first use)
/// </summary>
public partial class SeparationEngine
{
    private readonly AppSettings? _settings;

    /// <param name="settings">
    /// Supply the app settings so the encode step can resolve ffmpeg through the
    /// same resolver the download path uses. Omitted, a default instance is used.
    /// </param>
    public SeparationEngine(AppSettings? settings = null) => _settings = settings;

    private static string AppDataDir => Path.Combine(AppPaths.Home);

    public static string VenvDir => Path.Combine(AppDataDir, "uvr-venv");
    public static string ModelsDir => Path.Combine(AppDataDir, "uvr-models");
    public static string CliPath => Path.Combine(VenvDir, "Scripts", "audio-separator.exe");
    private static string VenvPython => Path.Combine(VenvDir, "Scripts", "python.exe");

    /// <summary>True when the engine venv is ready to separate.</summary>
    public static bool IsInstalled => File.Exists(CliPath) && File.Exists(VenvPython);

    // ---- GPU readiness -------------------------------------------------------

    /// <summary>
    /// The GPU answer that cannot lie: the provider list this venv's
    /// onnxruntime actually registers. Seven CUDA DLLs on disk prove nothing -
    /// the November failure had every one of them present while the inference
    /// ran on CPU, because faster-whisper's CPU <c>onnxruntime</c> wheel had
    /// overwritten the GPU build's capi files. Files present, provider
    /// unregistered must read as NOT ready.
    /// </summary>
    internal const string ProviderProbeScript =
        "import onnxruntime,sys; sys.stdout.write(','.join(onnxruntime.get_available_providers()))";

    /// <summary>
    /// Generous because a cold first import pays Windows Defender on the GPU
    /// DLLs; measured 0.12-0.14 s for the import itself.
    /// </summary>
    internal static readonly TimeSpan ProviderProbeTimeout = TimeSpan.FromSeconds(30);

    private static readonly object ProviderCacheLock = new();
    private static (string Root, IReadOnlyList<string> Providers)? _providerCache;

    /// <summary>
    /// Providers registered by the venv's onnxruntime, queried once per process
    /// with one short-lived <c>python -c</c> (never per render). Any failure -
    /// missing python, timeout, non-zero exit - caches an empty list so a broken
    /// venv is not re-probed on every job; a reinstall calls
    /// <see cref="InvalidateProviderCache"/>.
    /// </summary>
    internal static IReadOnlyList<string> Providers(string venvRoot)
    {
        var root = Path.GetFullPath(venvRoot);
        lock (ProviderCacheLock)
        {
            if (_providerCache is { } cached &&
                string.Equals(cached.Root, root, StringComparison.OrdinalIgnoreCase))
                return cached.Providers;

            var providers = ProbeProviders(root);
            _providerCache = (root, providers);
            return providers;
        }
    }

    internal static void InvalidateProviderCache()
    {
        lock (ProviderCacheLock) _providerCache = null;
    }

    private static IReadOnlyList<string> ProbeProviders(string venvRoot)
    {
        var python = Path.Combine(venvRoot, "Scripts", "python.exe");
        if (!File.Exists(python)) return Array.Empty<string>();

        var psi = new ProcessStartInfo
        {
            FileName = python,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(ProviderProbeScript);
        psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
        psi.EnvironmentVariables["PYTHONUTF8"] = "1";

        try
        {
            using var process = Process.Start(psi);
            if (process is null) return Array.Empty<string>();

            // Drain both pipes before waiting: a full stderr buffer would
            // otherwise deadlock the child against this WaitForExit.
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit((int)ProviderProbeTimeout.TotalMilliseconds))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                Log.Warn("audio-separator: onnxruntime provider probe timed out; assuming cpu");
                return Array.Empty<string>();
            }
            _ = stderr.GetAwaiter().GetResult();
            return stdout.GetAwaiter().GetResult()
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
        catch (Exception ex)
        {
            Log.Warn($"audio-separator: onnxruntime provider probe failed ({ex.Message}); assuming cpu");
            return Array.Empty<string>();
        }
    }

    /// <summary>
    /// True only when the venv's onnxruntime registers
    /// <c>CUDAExecutionProvider</c>. <paramref name="probe"/> is injectable so
    /// tests never spawn python.
    /// </summary>
    internal static bool CudaReady(string venvRoot) => CudaReady(venvRoot, Providers);

    internal static bool CudaReady(string venvRoot,
                                   Func<string, IReadOnlyList<string>> probe) =>
        probe(venvRoot).Any(p => p.Equals("CUDAExecutionProvider", StringComparison.Ordinal));

    /// <summary>
    /// The program handed to <c>python.exe -c</c>. It makes the CUDA DLLs
    /// findable (a directory that is absent is skipped, so a CPU-only machine
    /// keeps working), then - only when the launcher asked for it - forces the
    /// execution provider onto the Separator instance, because
    /// <c>setup_torch_device</c> sees a CPU-only torch and never picks CUDA.
    /// Finally it hands over to the package's own CLI entry point.
    ///
    /// Paths come from <c>sys.prefix</c>, never a hardcoded venv path, so the
    /// DLLs can never drift from the interpreter the app launched.
    /// </summary>
    internal const string CudaBootstrap = """
import os, sys
_nd = os.path.join(sys.prefix, 'Lib', 'site-packages', 'nvidia')
for _d in (os.path.join(_nd, 'cu13', 'bin', 'x86_64'), os.path.join(_nd, 'cudnn', 'bin')):
    if os.path.isdir(_d):
        os.add_dll_directory(_d)
if os.environ.get('JOCKEYBOX_UVR_CUDA') == '1':
    import audio_separator.separator.separator as _as
    _orig = _as.Separator.__init__
    def _init(self, *a, **k):
        _orig(self, *a, **k)
        self.onnx_execution_provider = ['CUDAExecutionProvider']
    _as.Separator.__init__ = _init
from audio_separator.utils.cli import main
main()
""";

    /// <summary>
    /// The separator's argv: <c>-c</c>, the bootstrap as ONE argument, then the
    /// separation flags. The package's CLI calls <c>parse_args()</c> with no
    /// list, so it reads <c>sys.argv[1:]</c> - under <c>-c</c> those are exactly
    /// these arguments (<c>sys.argv[0]</c> is <c>-c</c>), spaces in paths
    /// included, and the exit code passes through unchanged.
    /// </summary>
    internal static List<string> BuildLaunchArgs(SeparationRequest request, string outputDir)
    {
        var args = new List<string> { "-c", CudaBootstrap };
        args.AddRange(BuildSeparationArgs(request, outputDir));
        return args;
    }

    /// <summary>
    /// The child's environment: UTF-8 on both streams (progress and model names
    /// are read as text), plus the CUDA opt-in the bootstrap looks for. The flag
    /// is set only when onnxruntime registers the CUDA provider, so a CPU-only
    /// venv never pays for a provider load that cannot succeed.
    /// </summary>
    internal static Dictionary<string, string> BuildSeparationEnv(bool cudaReady)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["PYTHONIOENCODING"] = "utf-8",
            ["PYTHONUTF8"] = "1",
        };
        if (cudaReady) env["JOCKEYBOX_UVR_CUDA"] = "1";
        return env;
    }

    // ---- environment setup -------------------------------------------------

    /// <summary>
    /// Create the venv and install audio-separator into it, streaming progress
    /// lines to <paramref name="log"/>. Safe to re-run (rebuilds the venv).
    /// </summary>
    public static async Task InstallAsync(string? customPython, bool useGpu,
                                          IProgress<string> log, CancellationToken ct)
    {
        // The venv is rebuilt with --clear below, so everything the app needs from it
        // has to ride in one pip invocation. A separate alignment install step would be
        // wiped by the next re-run and its download repeated, so the union goes in
        // together and is skipped entirely when already satisfied.
        if (await SharedVenvReadyAsync(useGpu, ct))
        {
            log.Report("Python engine already installed (audio-separator, stable-ts, faster-whisper).");
            return;
        }

        var python = await DetectPythonAsync(customPython, log, ct)
            ?? throw new InvalidOperationException(
                "No suitable Python found. Install Python 3.10-3.13 from python.org " +
                "(or the Microsoft Store) and try again, or set an explicit python.exe " +
                "path in Settings.");

        Directory.CreateDirectory(AppDataDir);
        Directory.CreateDirectory(ModelsDir);

        log.Report($"Creating virtual environment with {python}\u2026");
        await RunLoggedAsync(python, new[] { "-m", "venv", "--clear", VenvDir }, log, ct,
            "venv creation failed");

        log.Report("Upgrading pip\u2026");
        await RunLoggedAsync(VenvPython, new[] { "-m", "pip", "install", "--upgrade", "pip", "wheel" },
            log, ct, "pip upgrade failed");

        var package = useGpu ? "audio-separator[gpu]" : "audio-separator[cpu]";

        // Order matters, and it is a bug fix, not a style choice. faster-whisper
        // pulls a CPU onnxruntime wheel; installing it after audio-separator[gpu]
        // overwrites onnxruntime's capi files with the CPU build, which is the
        // November failure: seven CUDA DLLs present, no CUDAExecutionProvider
        // registered, every separation silently on CPU (and, before the retry was
        // removed, twice). Alignment first, so the GPU package is the last writer.
        log.Report("Installing lyric alignment (stable-ts, faster-whisper) - this downloads " +
                   "PyTorch, several hundred MB, please wait\u2026");
        await RunLoggedAsync(VenvPython,
            new[] { "-m", "pip", "install", "--upgrade", "stable-ts", "faster-whisper" },
            log, ct, "lyric alignment install failed");

        log.Report($"Installing {package}\u2026");
        await RunLoggedAsync(VenvPython,
            new[] { "-m", "pip", "install", "--upgrade", package },
            log, ct, "audio-separator install failed");

        // The probe is cached per process; a fresh install must not inherit the
        // answer from the venv this call just replaced.
        InvalidateProviderCache();
        if (useGpu && !Providers(VenvDir).Contains("CUDAExecutionProvider"))
            log.Report("Warning: this venv's onnxruntime registers no CUDAExecutionProvider; " +
                       "separations will run on CPU.");

        log.Report("Verifying installation\u2026");
        await RunLoggedAsync(CliPath, new[] { "--version" }, log, ct, "engine verification failed");

        log.Report("Verifying lyric alignment\u2026");
        await RunLoggedAsync(VenvPython, new[] { "-c", "import stable_whisper, faster_whisper" },
            log, ct, "lyric alignment packages failed to import");

        log.Report("Engine installed successfully.");
    }

    /// <summary>
    /// Modules the shared venv has to provide: separation and lyric alignment both run
    /// from it. Checked with find_spec, which is cheap enough to run before every
    /// install and never imports torch just to answer a yes/no question.
    /// </summary>
    internal const string SharedVenvProbe =
        "import importlib.util as u, sys; sys.exit(0 if all(u.find_spec(m) for m in " +
        "(\"audio_separator\", \"stable_whisper\", \"faster_whisper\")) else 1)";

    /// <summary>True when the existing venv already satisfies the whole union.</summary>
    internal static async Task<bool> SharedVenvReadyAsync(bool useGpu, CancellationToken ct)
    {
        if (!File.Exists(VenvPython)) return false;
        if (useGpu && !CudaReady(VenvDir)) return false;
        var (code, _) = await RunCaptureAsync(VenvPython, new[] { "-c", SharedVenvProbe }, ct);
        return code == 0;
    }

    // ---- python auto-install ----------------------------------------------

    /// <summary>Pinned python.org fallback release used when winget is unavailable.</summary>
    private const string PythonFallbackUrl =
        "https://www.python.org/ftp/python/3.12.10/python-3.12.10-amd64.exe";

    /// <summary>
    /// Install Python 3.12 for the current user, preferring winget and falling
    /// back to a silent python.org installer download. Returns the resolved
    /// python.exe path on success.
    /// </summary>
    public static async Task<string> InstallPythonAsync(IProgress<string> log, CancellationToken ct)
    {
        // --- Attempt 1: winget (ships with Windows 10 21H2+ / Windows 11) ---
        try
        {
            var (code, _) = await RunCaptureAsync("winget", new[] { "--version" }, ct);
            if (code == 0)
            {
                log.Report("Installing Python 3.12 via winget\u2026");
                var psi = BuildPsi("winget", new[]
                {
                    "install", "-e", "--id", "Python.Python.3.12",
                    "--scope", "user", "--silent",
                    "--accept-package-agreements", "--accept-source-agreements",
                    "--disable-interactivity",
                });
                using var winget = new Process { StartInfo = psi };
                winget.OutputDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) log.Report(e.Data); };
                winget.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) log.Report(e.Data); };
                winget.Start();
                winget.BeginOutputReadLine();
                winget.BeginErrorReadLine();
                using var reg = ct.Register(() => { try { winget.Kill(entireProcessTree: true); } catch { } });
                await winget.WaitForExitAsync(CancellationToken.None);
                ct.ThrowIfCancellationRequested();

                // 0 = installed; 0x8A15002B = already installed (treat as success).
                if (winget.ExitCode is 0 or unchecked((int)0x8A15002B))
                {
                    var found = await DetectPythonAsync(null, log, ct);
                    if (found != null) return found;
                    log.Report("winget reported success but Python was not found; trying the python.org installer\u2026");
                }
                else
                {
                    log.Report($"winget install failed (exit code {winget.ExitCode}); trying the python.org installer\u2026");
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            log.Report("winget not available; using the python.org installer\u2026");
        }

        // --- Attempt 2: python.org official installer, silent per-user ---
        var installerPath = Path.Combine(Path.GetTempPath(), "JockeyBox",
            "python-installer-" + Guid.NewGuid().ToString("N")[..8] + ".exe");
        Directory.CreateDirectory(Path.GetDirectoryName(installerPath)!);
        try
        {
            log.Report($"Downloading {PythonFallbackUrl}\u2026");
            using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) })
            await using (var download = await http.GetStreamAsync(PythonFallbackUrl, ct))
            await using (var file = File.Create(installerPath))
            {
                await download.CopyToAsync(file, ct);
            }

            log.Report("Running the Python installer silently (per-user, adds PATH)\u2026");
            var psi = BuildPsi(installerPath, new[]
            {
                "/quiet", "InstallAllUsers=0", "PrependPath=1",
                "Include_test=0", "Include_doc=0", "SimpleInstall=1",
            });
            using var installer = new Process { StartInfo = psi };
            installer.Start();
            using var reg = ct.Register(() => { try { installer.Kill(entireProcessTree: true); } catch { } });
            await installer.WaitForExitAsync(CancellationToken.None);
            ct.ThrowIfCancellationRequested();

            if (installer.ExitCode != 0)
                throw new InvalidOperationException(
                    $"Python installer exited with code {installer.ExitCode}. " +
                    "Install Python manually from python.org and retry.");
        }
        finally
        {
            try { File.Delete(installerPath); } catch { }
        }

        return await DetectPythonAsync(null, log, ct)
            ?? throw new InvalidOperationException(
                "Python was installed but could not be located. " +
                "Restart JockeyBox and try again (the PATH change needs a fresh process).");
    }

    /// <summary>Locate a Python 3.10-3.13 interpreter on this machine.</summary>
    public static async Task<string?> DetectPythonAsync(string? customPython,
                                                        IProgress<string> log, CancellationToken ct)
    {
        var candidates = new List<string[]>();
        if (!string.IsNullOrWhiteSpace(customPython)) candidates.Add(new[] { customPython });
        foreach (var v in new[] { "-3.12", "-3.11", "-3.13", "-3.10", "-3" })
            candidates.Add(new[] { "py", v });

        // Well-known install locations. Checking these directly matters right
        // after an automated Python install: this process still has the old
        // PATH, so bare "python"/"py" may not resolve yet.
        string localAppData = AppPaths.LocalHome;
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        foreach (var ver in new[] { "312", "311", "313", "310" })
        {
            candidates.Add(new[] { Path.Combine(localAppData, "Programs", "Python", $"Python{ver}", "python.exe") });
            candidates.Add(new[] { Path.Combine(programFiles, $"Python{ver}", "python.exe") });
        }
        candidates.Add(new[] { Path.Combine(windowsDir, "py.exe"), "-3" });
        candidates.Add(new[] { Path.Combine(localAppData, "Programs", "Python", "Launcher", "py.exe"), "-3" });
        candidates.Add(new[] { "python" });
        candidates.Add(new[] { "python3" });

        foreach (var candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();
            var exe = candidate[0];
            if (Path.IsPathRooted(exe) && !File.Exists(exe)) continue;
            var versionArgs = candidate.Skip(1).Append("--version").ToArray();
            try
            {
                var (code, output) = await RunCaptureAsync(exe, versionArgs, ct);
                var m = PythonVersionRegex().Match(output);
                if (code != 0 || !m.Success) continue;

                int major = int.Parse(m.Groups[1].Value);
                int minor = int.Parse(m.Groups[2].Value);
                if (major != 3 || minor < 10 || minor > 13) continue;

                log.Report($"Found Python {major}.{minor} via '{string.Join(' ', candidate)}'.");

                // The venv must be created by the concrete interpreter. Resolve
                // launcher invocations to the real executable path.
                if (Path.GetFileNameWithoutExtension(exe).Equals("py", StringComparison.OrdinalIgnoreCase))
                {
                    var launcherArgs = candidate.Skip(1)
                        .Append("-c").Append("import sys; print(sys.executable)").ToArray();
                    var (c2, path) = await RunCaptureAsync(exe, launcherArgs, ct);
                    if (c2 == 0 && File.Exists(path.Trim())) return path.Trim();
                    continue;
                }
                return exe;
            }
            catch
            {
                // candidate not present - try the next one
            }
        }
        return null;
    }

    // ---- separation ----------------------------------------------------------

    public record SeparationRequest(
        string InputPath,
        string OutputPath,        // final MP3 target (the separator never writes it)
        KaraokeStemMode Mode,
        int SourceSampleRate,     // Hz - passed to --sample_rate so nothing is resampled
        int SourceChannels,       // 1/2 - passed to -ac so nothing is downmixed
        int SourceBitrateKbps);   // measured average, rounded - passed to -b:a

    /// <summary>
    /// The separator's argv. WAV always, at the source rate, with normalisation
    /// off (the 0.9 default attenuates every render to 90% peak) and the stem
    /// the mode names. The final MP3 comes from <see cref="BuildEncodeArgs"/>.
    /// </summary>
    internal static List<string> BuildSeparationArgs(SeparationRequest request, string outputDir)
    {
        var (model, stem) = SeparationModels.For(request.Mode);
        return new List<string>
        {
            "--model_filename", model,
            "--output_dir", outputDir,
            "--model_file_dir", ModelsDir,
            "--output_format", "WAV",
            "--sample_rate", request.SourceSampleRate.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--normalization", "1.0",
            "--single_stem", stem,
            "--log_level", "info",
            request.InputPath,
        };
    }

    /// <summary>
    /// The encode argv: one libmp3lame pass from the separator's WAV to the
    /// requested MP3, at the source's bitrate, sample rate and channel count.
    /// <c>-write_xing 1</c> writes the LAME gapless delay/padding tags, so a
    /// decoder's duration matches the source exactly.
    ///
    /// Nothing here may change length or timing: no -shortest, -ss, -t, -to,
    /// -af, atrim, atempo, asetrate, aresample, -filter_complex or loudnorm.
    /// </summary>
    internal static List<string> BuildEncodeArgs(SeparationRequest request, string stemPath)
    {
        return new List<string>
        {
            "-y",
            "-nostdin",
            "-i", stemPath,
            "-map_metadata", "-1",
            "-codec:a", "libmp3lame",
            "-b:a", $"{request.SourceBitrateKbps}k",
            "-ar", request.SourceSampleRate.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-ac", request.SourceChannels.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-write_xing", "1",
            request.OutputPath,
        };
    }

    /// <summary>
    /// Run one separation. Reports progress 0-100 (model download + inference)
    /// and returns the path of the created instrumental file.
    /// </summary>
    public async Task<string> SeparateAsync(SeparationRequest request,
                                            IProgress<(int percent, string phase)> progress,
                                            CancellationToken ct,
                                            Action<string>? onDevice = null)
    {
        if (!IsInstalled)
            throw new InvalidOperationException("Vocal removal engine is not installed.");
        if (!File.Exists(request.InputPath))
            throw new FileNotFoundException("Source file not found.", request.InputPath);

        var tempDir = Path.Combine(Path.GetTempPath(), "JockeyBox",
            "sep-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);

        var keepTemp = false;

        try
        {
            var cudaReady = CudaReady(VenvDir);
            var clock = Stopwatch.StartNew();
            var (run, device, degradedReason) = await RunPassAsync(
                cudaReady,
                (useCuda, token) => RunSeparationAsync(request, tempDir, useCuda, progress, token),
                ct);
            clock.Stop();

            // One warn per run, naming what onnxruntime said. The old code logged
            // the retry as "cuda" - the lie that hid this defect.
            if (degradedReason is null) Log.Info(DeviceLine(device, null));
            else Log.Warn(DeviceLine(device, degradedReason));
            onDevice?.Invoke(device);

            if (run.ExitCode != 0)
                throw new InvalidOperationException(
                    $"audio-separator exited with code {run.ExitCode}:\n{run.Tail}");

            // How long this pass actually cost. Logged after the exit code so a
            // failed run cannot read as a completed separation; the device line
            // above stays exactly as it was.
            var model = SeparationModels.For(request.Mode).Filename;
            var audioSeconds = run.AudioSeconds > 0 ? run.AudioSeconds : TryAudioSeconds(request.InputPath);
            var chunkCount = run.Chunks > 0 ? run.Chunks : 1;
            var durationLine = DurationLine(model, device, clock.Elapsed.TotalSeconds,
                                            audioSeconds, chunkCount);
            if (degradedReason is null) Log.Info(durationLine);
            else Log.Warn(durationLine);

            var stem = PickStem(tempDir, request.Mode)
                ?? throw new InvalidOperationException(
                    $"Separation produced no {request.Mode} stem.");

            var ffmpeg = ToolBootstrap.ResolveFfmpeg(_settings ?? new AppSettings())
                ?? throw new InvalidOperationException(
                    "ffmpeg is required to encode the karaoke MP3 but was not found.");

            Directory.CreateDirectory(Path.GetDirectoryName(request.OutputPath)!);

            var (encodeExit, encodeOutput) = await RunCaptureAsync(
                ffmpeg, BuildEncodeArgs(request, stem).ToArray(), ct);

            if (encodeExit != 0)
            {
                // Leave the stem in place: the temp folder survives so the
                // operator can encode it by hand, and the path is in the error.
                keepTemp = true;
                throw new InvalidOperationException(
                    $"ffmpeg failed to encode '{Path.GetFileName(request.OutputPath)}' " +
                    $"(exit code {encodeExit}); the separated WAV was kept at {stem}.\n" +
                    Compact(encodeOutput));
            }

            TryDelete(stem);
            progress.Report((100, "done"));
            return request.OutputPath;
        }
        finally
        {
            if (!keepTemp) TryDeleteDir(tempDir);
        }
    }

    /// <summary>
    /// Identify the stem the mode asked for. Instrumental modes want the stem
    /// that is not vocals ("(Instrumental)", "(No Vocals)", or simply the only
    /// non-vocal file); VocalsOnly wants the vocal stem.
    /// </summary>
    private static string? PickStem(string dir, KaraokeStemMode mode)
    {
        var files = Directory.GetFiles(dir);

        if (mode == KaraokeStemMode.VocalsOnly)
            return files.FirstOrDefault(f =>
                       Path.GetFileName(f).Contains("vocal", StringComparison.OrdinalIgnoreCase)
                       && !Path.GetFileName(f).Contains("no vocal", StringComparison.OrdinalIgnoreCase)
                       && !Path.GetFileName(f).Contains("no_vocal", StringComparison.OrdinalIgnoreCase)
                       && !Path.GetFileName(f).Contains("instrumental", StringComparison.OrdinalIgnoreCase))
                ?? files.FirstOrDefault();

        return files.FirstOrDefault(f =>
                   Path.GetFileName(f).Contains("instrumental", StringComparison.OrdinalIgnoreCase))
            ?? files.FirstOrDefault(f =>
                   Path.GetFileName(f).Contains("no vocals", StringComparison.OrdinalIgnoreCase)
                   || Path.GetFileName(f).Contains("no_vocals", StringComparison.OrdinalIgnoreCase))
            ?? files.FirstOrDefault(f =>
                   !Path.GetFileName(f).Contains("vocal", StringComparison.OrdinalIgnoreCase));
    }

    // ---- one separation subprocess -------------------------------------------

    /// <summary>
    /// What mdx_separator prints, at info level, when the provider it was asked
    /// for silently degrades to CPU. Detected from the child's own output (no
    /// --log_level debug, whose noise would drown the percentage lines the
    /// progress bar reads) and used to log the real device, not to re-run.
    /// </summary>
    internal const string ProviderDegradedWarning = "could not activate requested provider";

    /// <summary>
    /// The device line, built from the provider query and the run's own result -
    /// never from the intent flag. A run that degraded names its real device
    /// (cpu) and carries the line onnxruntime printed, so the log stops lying.
    /// </summary>
    internal static string DeviceLine(string device, string? degradedReason) =>
        degradedReason is null
            ? $"audio-separator: {device}"
            : $"audio-separator: cpu (requested cuda; onnxruntime refused: {degradedReason})";

    /// <summary>
    /// One line per separation with the wall time it actually took, so a run does
    /// not have to be bracketed by hand to answer "how long did that cost?". The
    /// audio length is the separator's own measurement (it logs it at info);
    /// <paramref name="chunks"/> is the tqdm denominator of the inference pass.
    /// </summary>
    internal static string DurationLine(string model, string device, double seconds,
                                        double audioSeconds, int chunks) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"audio-separator: {model} on {device} \u2014 {seconds:F1}s for {audioSeconds:F1}s of audio ({chunks} chunks)");

    internal sealed record SeparationRun(int ExitCode, string Tail, bool ProviderDegraded,
                                         double AudioSeconds = 0, int Chunks = 0);

    /// <summary>
    /// Exactly one inference pass. A provider that degrades is not retried: the
    /// stems it wrote are valid, only the wall time was CPU, so the second full
    /// pass the old code paid for (delete the outputs, separate again) bought
    /// nothing. The caller marks the job <c>cpu</c> and keeps the output.
    /// </summary>
    internal static async Task<(SeparationRun Run, string Device, string? DegradedReason)>
        RunPassAsync(bool cudaReady,
                     Func<bool, CancellationToken, Task<SeparationRun>> launch,
                     CancellationToken ct)
    {
        var run = await launch(cudaReady, ct);
        return run.ProviderDegraded
            ? (run, "cpu", ProviderReason(run.Tail))
            : (run, cudaReady ? "cuda" : "cpu", null);
    }

    /// <summary>The reason onnxruntime printed, or the marker itself when the tail is silent.</summary>
    internal static string ProviderReason(string tail)
    {
        foreach (var line in tail.Split('\n',
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (line.Contains(ProviderDegradedWarning, StringComparison.OrdinalIgnoreCase))
                return line;
        return ProviderDegradedWarning;
    }

    private static ProcessStartInfo BuildStartInfo(SeparationRequest request, string outputDir,
                                                   bool cudaReady)
    {
        var psi = new ProcessStartInfo
        {
            FileName = VenvPython,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in BuildLaunchArgs(request, outputDir))
            psi.ArgumentList.Add(arg);
        foreach (var (name, value) in BuildSeparationEnv(cudaReady))
            psi.EnvironmentVariables[name] = value;
        return psi;
    }

    /// <summary>
    /// Run the separator once and pump its output through the progress parser.
    /// Both streams are scanned for the provider-degradation warning, which is
    /// the only signal that a GPU request was not honoured.
    /// </summary>
    private static async Task<SeparationRun> RunSeparationAsync(
        SeparationRequest request, string outputDir, bool cudaReady,
        IProgress<(int percent, string phase)> progress, CancellationToken ct)
    {
        var stderrTail = new Queue<string>(8);
        var degraded = false;
        double audioSeconds = 0;
        int chunks = 0;
        using var process = new Process { StartInfo = BuildStartInfo(request, outputDir, cudaReady) };

        void HandleLine(string? line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            lock (stderrTail)
            {
                if (stderrTail.Count >= 8) stderrTail.Dequeue();
                stderrTail.Enqueue(line);
                if (line.Contains(ProviderDegradedWarning, StringComparison.OrdinalIgnoreCase))
                    degraded = true;

                // "Audio duration is 0.06 hours (216.53 seconds)." - the
                // separator's own measurement of the input, at info level.
                var dm = AudioDurationRegex().Match(line);
                if (dm.Success && double.TryParse(dm.Groups[1].Value,
                        System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out double measured))
                    audioSeconds = measured;

                // The inference tqdm line carries the pass's chunk total as its
                // denominator ("  50%|#####  | 23/46 [.."). Keep the largest one
                // so a model-download bar cannot overwrite the real total.
                var cm = ChunkTotalRegex().Match(line);
                if (cm.Success && int.TryParse(cm.Groups[2].Value, out int total) && total > chunks)
                    chunks = total;
            }

            var phase = line.Contains("ownload", StringComparison.Ordinal)
                ? "downloading model" : "separating";
            var pm = ProgressRegex().Match(line);
            if (pm.Success && int.TryParse(pm.Groups[1].Value, out int pct) && pct <= 100)
                progress.Report((pct, phase));
            else if (phase == "downloading model")
                progress.Report((0, phase));
        }

        process.Start();

        // tqdm rewrites its progress line with bare \r (no newline), so
        // event-based line reading would sit silent until the very end.
        // Pump both streams raw and split on \r or \n to get live percts.
        var pumps = Task.WhenAll(
            PumpLinesAsync(process.StandardOutput, HandleLine),
            PumpLinesAsync(process.StandardError, HandleLine));

        using var reg = ct.Register(() =>
        {
            try { process.Kill(entireProcessTree: true); } catch { }
        });
        await process.WaitForExitAsync(CancellationToken.None);
        await pumps;
        ct.ThrowIfCancellationRequested();

        string tail;
        double measuredSeconds;
        int measuredChunks;
        lock (stderrTail)
        {
            tail = string.Join('\n', stderrTail);
            measuredSeconds = audioSeconds;
            measuredChunks = chunks;
        }
        return new SeparationRun(process.ExitCode, tail, degraded, measuredSeconds, measuredChunks);
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { }
    }

    /// <summary>Input length for the duration line, when the separator's info line was not seen.</summary>
    private static double TryAudioSeconds(string path)
    {
        try
        {
            using var file = TagLib.File.Create(path);
            return file.Properties.Duration.TotalSeconds;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>Collapse a multi-line tool dump to one readable error line.</summary>
    private static string Compact(string s)
    {
        var flat = string.Join(" \u00b7 ",
            s.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return flat.Length > 240 ? flat[..240] : flat;
    }

    private static void TryDeleteDir(string path)
    {
        try { Directory.Delete(path, recursive: true); } catch { }
    }

    /// <summary>
    /// Identify the instrumental stem among the CLI's output files. UVR models
    /// usually name stems "(Instrumental)"/"(Vocals)"; some emit "(No Vocals)",
    /// so check that before falling back to "the stem that isn't vocals".
    /// </summary>
    private static string? PickInstrumental(string dir)
    {
        var files = Directory.GetFiles(dir);
        return files.FirstOrDefault(f =>
                   Path.GetFileName(f).Contains("instrumental", StringComparison.OrdinalIgnoreCase))
            ?? files.FirstOrDefault(f =>
                   Path.GetFileName(f).Contains("no vocals", StringComparison.OrdinalIgnoreCase)
                   || Path.GetFileName(f).Contains("no_vocals", StringComparison.OrdinalIgnoreCase))
            ?? files.FirstOrDefault(f =>
                   !Path.GetFileName(f).Contains("vocal", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Read a process stream and emit segments terminated by \n OR \r, so
    /// tqdm-style carriage-return progress updates surface immediately.
    /// </summary>
    private static async Task PumpLinesAsync(StreamReader reader, Action<string> onLine)
    {
        var buffer = new char[4096];
        var current = new StringBuilder(256);
        int read;
        while ((read = await reader.ReadAsync(buffer, 0, buffer.Length)) > 0)
        {
            for (int i = 0; i < read; i++)
            {
                char c = buffer[i];
                if (c is '\n' or '\r')
                {
                    if (current.Length > 0)
                    {
                        onLine(current.ToString());
                        current.Clear();
                    }
                }
                else
                {
                    current.Append(c);
                    if (current.Length > 8192) { onLine(current.ToString()); current.Clear(); }
                }
            }
        }
        if (current.Length > 0) onLine(current.ToString());
    }

    // ---- process helpers -------------------------------------------------------

    private static async Task RunLoggedAsync(string exe, string[] args,
                                             IProgress<string> log, CancellationToken ct,
                                             string errorContext)
    {
        var psi = BuildPsi(exe, args);
        using var process = new Process { StartInfo = psi };
        process.OutputDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) log.Report(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) log.Report(e.Data); };
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var reg = ct.Register(() => { try { process.Kill(entireProcessTree: true); } catch { } });
        await process.WaitForExitAsync(CancellationToken.None);
        ct.ThrowIfCancellationRequested();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{errorContext} (exit code {process.ExitCode}).");
    }

    private static async Task<(int exitCode, string output)> RunCaptureAsync(
        string exe, string[] args, CancellationToken ct)
    {
        var psi = BuildPsi(exe, args);
        using var process = new Process { StartInfo = psi };
        process.Start();
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);

        using var reg = ct.Register(() => { try { process.Kill(entireProcessTree: true); } catch { } });
        await process.WaitForExitAsync(CancellationToken.None);
        ct.ThrowIfCancellationRequested();
        return (process.ExitCode, await stdout + await stderr);
    }

    private static ProcessStartInfo BuildPsi(string exe, string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
        psi.EnvironmentVariables["PYTHONUTF8"] = "1";
        return psi;
    }

    [GeneratedRegex(@"Python\s+(\d+)\.(\d+)")]
    private static partial Regex PythonVersionRegex();

    [GeneratedRegex(@"(\d{1,3})%")]
    private static partial Regex ProgressRegex();

    [GeneratedRegex(@"Audio duration is [\d.]+ hours \(([\d.]+) seconds\)")]
    private static partial Regex AudioDurationRegex();

    [GeneratedRegex(@"^\s*\d{1,3}%\|.*\|\s*(\d+)/(\d+)\s*\[")]
    private static partial Regex ChunkTotalRegex();
}
