using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;

namespace Hermaeus.Services;

public sealed partial class LocalAiSetupService
{
    private static async Task<GpuBackendDetection> DetectGpuBackendAsync()
    {
        // Prefer hardware-specific accelerators before falling back to CPU.
        if (ProcessManagement.ExecutableResolver.FindOnPath("nvidia-smi") is not null)
            return new GpuBackendDetection("cuda", null);
        if (ProcessManagement.ExecutableResolver.FindOnPath("rocminfo") is not null)
            return new GpuBackendDetection("rocm", null);
        if (OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture is Architecture.Arm64)
            return new GpuBackendDetection("mps", null);

        if (OperatingSystem.IsLinux())
        {
            var intelDetected = Directory.EnumerateFiles("/sys/class/drm", "vendor", SearchOption.AllDirectories)
                .Any(path =>
                {
                    try
                    {
                        return File.ReadAllText(path).Trim().Equals("0x8086", StringComparison.OrdinalIgnoreCase);
                    }
                    catch
                    {
                        return false;
                    }
                });

            if (intelDetected)
            {
                return new GpuBackendDetection(
                    "cpu",
                    "Intel GPU detected, but Hermaeus cannot auto-install a matching XTTS wheel. Falling back to CPU for XTTS setup. You can still override the device manually if your backend supports it.");
            }

            var amdDetected = Directory.EnumerateFiles("/sys/class/drm", "vendor", SearchOption.AllDirectories)
                .Any(path =>
                {
                    try
                    {
                        return File.ReadAllText(path).Trim().Equals("0x1002", StringComparison.OrdinalIgnoreCase);
                    }
                    catch
                    {
                        return false;
                    }
                });

            if (amdDetected)
            {
                return new GpuBackendDetection(
                    "cpu",
                    "AMD GPU detected, but ROCm was not found. Falling back to CPU for XTTS setup. Install ROCm and rerun setup to use GPU acceleration.");
            }
        }

        return new GpuBackendDetection("cpu", null);
    }

    private static Task<LocalAiSetupResult> InstallXttsAsync(string pythonPath, AppSettings settings, IReadOnlyList<string> packages, IProgress<string>? progress, CancellationToken ct)
    {
        if (!File.Exists(pythonPath))
            return Task.FromResult(new LocalAiSetupResult(false, $"Python was not found at {pythonPath}. Create or choose a venv first."));

        return InstallXttsWithRepairAsync(pythonPath, settings, packages, progress, ct);
    }

    private static async Task<LocalAiSetupResult> InstallXttsWithRepairAsync(string pythonPath, AppSettings settings, IReadOnlyList<string> packages, IProgress<string>? progress, CancellationToken ct)
    {
        var workingDirectory = Path.GetDirectoryName(pythonPath) ?? Environment.CurrentDirectory;
        var preflight = await RunProcessAsync(
            pythonPath,
            ["-c", "import encodings, sys; print(sys.executable)"],
            workingDirectory,
            progress,
            ct);

        if (!preflight.Success)
        {
            progress?.Report("Detected a broken Python runtime. Hermaeus will rebuild this venv and retry installation.");
            var repair = await RebuildVenvAsync(pythonPath, progress, ct);
            if (!repair.Success)
            {
                var combinedLog = $"{preflight.Log.TrimEnd()}{Environment.NewLine}{repair.Log}";
                return new LocalAiSetupResult(false, combinedLog, repair.UpdatedPath);
            }

            pythonPath = repair.UpdatedPath ?? pythonPath;
            workingDirectory = Path.GetDirectoryName(pythonPath) ?? Environment.CurrentDirectory;
        }

        var installingXtts = packages.Any(package => string.Equals(package, "TTS", StringComparison.OrdinalIgnoreCase));
        if (installingXtts)
        {
            var isValid = await ValidatePythonForXttsAsync(pythonPath, workingDirectory, progress, ct);
            if (!isValid)
            {
                progress?.Report("Python validation failed. Attempting venv rebuild...");
                var repair = await RebuildVenvAsync(pythonPath, progress, ct);
                if (!repair.Success)
                    return repair;

                pythonPath = repair.UpdatedPath ?? pythonPath;
                workingDirectory = Path.GetDirectoryName(pythonPath) ?? Environment.CurrentDirectory;

                isValid = await ValidatePythonForXttsAsync(pythonPath, workingDirectory, progress, ct);
                if (!isValid)
                {
                    return new LocalAiSetupResult(false,
                        "XTTS requires a valid Python 3.9-3.11 installation with encodings, venv module, and proper sys.prefix. Please install Python 3.9-3.11 on your system.");
                }
            }

            try
            {
                var detection = await DetectGpuBackendForSettingsAsync(settings, ct);
                settings.Tts.Device = detection.Device;
                if (!string.IsNullOrWhiteSpace(detection.Warning))
                    progress?.Report(detection.Warning);

                progress?.Report($"Installing PyTorch for backend: {detection.Device}...");
                var torchResult = await InstallTorchForBackendAsync(pythonPath, detection.Device, workingDirectory, progress, ct);
                if (!torchResult.Success)
                    return new LocalAiSetupResult(false, $"Failed to install PyTorch: {torchResult.Log}");
            }
            catch (Exception ex)
            {
                progress?.Report($"PyTorch auto-install skipped: {ex.Message}");
            }
        }

        return await RunProcessAsync(
            pythonPath,
            ["-m", "pip", "install", ..packages],
            workingDirectory,
            progress,
            ct);

    }

    private static async Task<LocalAiSetupResult> InstallTorchForBackendAsync(string pythonPath, string backend, string workingDirectory, IProgress<string>? progress, CancellationToken ct)
    {
        // Upgrade pip/setuptools first.
        var upgrade = await RunProcessAsync(pythonPath, ["-m", "pip", "install", "--upgrade", "pip", "setuptools", "wheel"], workingDirectory, progress, ct);
        if (!upgrade.Success)
            return upgrade;

        return await RunProcessAsync(pythonPath, BuildTorchInstallArgs(backend), workingDirectory, progress, ct);
    }

    /// <summary>
    /// r11 1.8: rocm5.8 has never been a published PyTorch index (returns
    /// HTTP 403 from download.pytorch.org) so the ROCm branch always failed
    /// pip resolution; cu118, while still valid, is years old. Verified
    /// against download.pytorch.org on 2026-07-16: cu118 through cu132 and
    /// rocm6.0 through rocm7.2 all resolve; these two are the indices
    /// pytorch.org's own install-selector currently recommends. A failed
    /// install still surfaces the attempted --index-url to the user via
    /// RunProcessAsync's "Command: ..." log line, threaded through by
    /// InstallXttsWithRepairAsync's failure message. Pulled out as a pure
    /// function so a future index change is a one-line, reviewable diff with
    /// a test that pins the expected arguments per backend.
    /// </summary>
    internal const string CudaTorchIndexUrl = "https://download.pytorch.org/whl/cu128";
    internal const string RocmTorchIndexUrl = "https://download.pytorch.org/whl/rocm6.3";
    private const string CpuTorchIndexUrl = "https://download.pytorch.org/whl/cpu";

    internal static IReadOnlyList<string> BuildTorchInstallArgs(string backend)
    {
        var args = new List<string> { "-m", "pip", "install" };
        if (backend == "cuda")
        {
            args.AddRange(["torch", "torchaudio", "torchvision", "--index-url", CudaTorchIndexUrl]);
        }
        else if (backend == "rocm")
        {
            args.AddRange(["torch", "torchaudio", "torchvision", "--index-url", RocmTorchIndexUrl]);
        }
        else if (backend == "mps")
        {
            args.AddRange(["torch", "torchaudio", "torchvision"]);
        }
        else
        {
            args.AddRange(["torch", "torchaudio", "torchvision", "--index-url", CpuTorchIndexUrl]);
        }

        return args;
    }

    private static async Task<GpuBackendDetection> DetectGpuBackendForSettingsAsync(AppSettings settings, CancellationToken ct)
    {
        var device = settings.Tts.Device.Trim().ToLowerInvariant();
        if (device is "cuda" or "rocm" or "mps" or "cpu")
            return new GpuBackendDetection(device, null);

        ct.ThrowIfCancellationRequested();
        return await DetectGpuBackendAsync();
    }

    private static async Task<LocalAiSetupResult> RebuildVenvAsync(string pythonPath, IProgress<string>? progress, CancellationToken ct)
    {
        var venvRoot = GetVenvRootFromPythonPath(pythonPath);
        if (string.IsNullOrWhiteSpace(venvRoot) || !Directory.Exists(venvRoot))
            return new LocalAiSetupResult(false, $"Cannot repair Python runtime at {pythonPath}. Select a venv Python path and retry.");

        var parent = Path.GetDirectoryName(venvRoot);
        if (string.IsNullOrWhiteSpace(parent))
            return new LocalAiSetupResult(false, $"Cannot determine parent folder for venv at {venvRoot}.");

        var backup = venvRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + $".broken-{DateTime.UtcNow:yyyyMMddHHmmss}";

        Directory.Move(venvRoot, backup);
        progress?.Report($"Backed up broken venv: {backup}");

        var pythonCommand = await ResolveCompatiblePythonCommandAsync(progress, ct);
        if (pythonCommand is null)
            return new LocalAiSetupResult(false,
                "No compatible Python interpreter was found for XTTS rebuild. Install Python 3.9, 3.10, or 3.11 and retry.");

        var recreate = await RunProcessAsync(
            pythonCommand.FileName,
            [.. pythonCommand.PrefixArgs, "-m", "venv", venvRoot],
            parent,
            progress,
            ct);

        if (!recreate.Success)
            return recreate;

        var repairedPython = PythonPathForVenv(venvRoot);
        if (!File.Exists(repairedPython))
            return new LocalAiSetupResult(false, $"Venv rebuild finished but Python was not found at {repairedPython}.");

        return new LocalAiSetupResult(true, $"Rebuilt Python venv at {venvRoot}", repairedPython);
    }

    private static string GetVenvRootFromPythonPath(string pythonPath)
    {
        if (string.IsNullOrWhiteSpace(pythonPath))
            return string.Empty;

        var binDir = Path.GetDirectoryName(pythonPath);
        if (string.IsNullOrWhiteSpace(binDir))
            return string.Empty;

        return Path.GetDirectoryName(binDir) ?? string.Empty;
    }

    private static bool IsXttsCompatibleVersion(Version version) =>
        version >= MinSupportedXttsPython && version < MaxSupportedXttsPythonExclusive;

    private static Task<bool> ValidatePythonForXttsAsync(string pythonPath, string workingDirectory, IProgress<string>? progress, CancellationToken ct) =>
        ValidatePythonForXttsAsync(pythonPath, [], workingDirectory, progress, ct);

    /// <summary>
    /// r11 1.7: runs the full candidate command (FileName + PrefixArgs, e.g.
    /// "py -3.11") instead of just FileName - testing "py -3.11" used to
    /// actually validate plain "py" (the machine default). Also the only
    /// place that compares the reported version against
    /// MinSupportedXttsPython/MaxSupportedXttsPythonExclusive; the script
    /// previously reported a version but nothing ever checked it, so a 3.13
    /// interpreter passed every check.
    /// </summary>
    private static async Task<bool> ValidatePythonForXttsAsync(string pythonPath, IReadOnlyList<string> prefixArgs, string workingDirectory, IProgress<string>? progress, CancellationToken ct)
    {
        var validationScript = """
import sys
import tempfile
import os

checks = []

# 1. Execute successfully (implicit - we're running)
checks.append(("Execute", True))

# 2. Report version 3.11.x (or compatible range)
version = f"{sys.version_info[0]}.{sys.version_info[1]}"
checks.append(("Version detection", True))
print(f"HERMAEUS_VERSION={version}")

# 3. Import encodings
try:
    import encodings
    checks.append(("Import encodings", True))
except Exception as e:
    checks.append(("Import encodings", False))
    print(f"HERMAEUS_ERROR=Failed to import encodings: {e}")

# 4. Import venv
try:
    import venv
    checks.append(("Import venv", True))
except Exception as e:
    checks.append(("Import venv", False))
    print(f"HERMAEUS_ERROR=Failed to import venv: {e}")

# 5. Check sys.prefix/sys.base_prefix are valid
bad_prefixes = ["/install", ""]
base_prefix = getattr(sys, "base_prefix", sys.prefix)
if sys.prefix in bad_prefixes or base_prefix in bad_prefixes:
    checks.append(("Valid sys.prefix", False))
    print(f"HERMAEUS_ERROR=Invalid sys.prefix ({sys.prefix}) or base_prefix ({base_prefix})")
else:
    checks.append(("Valid sys.prefix", True))

# 6. Create test venv
try:
    with tempfile.TemporaryDirectory() as tmpdir:
        test_venv = os.path.join(tmpdir, "test_venv")
        builder = venv.EnvBuilder()
        builder.create(test_venv)
        test_python = os.path.join(test_venv, "bin" if not sys.platform.startswith("win") else "Scripts", "python.exe" if sys.platform.startswith("win") else "python")
        if os.path.exists(test_python):
            checks.append(("Create test venv", True))
        else:
            checks.append(("Create test venv", False))
            print(f"HERMAEUS_ERROR=Test venv created but python not found at {test_python}")
except Exception as e:
    checks.append(("Create test venv", False))
    print(f"HERMAEUS_ERROR=Failed to create test venv: {e}")

# Report all checks
for check_name, passed in checks:
    status = "PASS" if passed else "FAIL"
    print(f"HERMAEUS_CHECK={check_name}={status}")
""";

        var result = await RunProcessAsync(
            pythonPath,
            [.. prefixArgs, "-c", validationScript],
            workingDirectory,
            progress: null,
            ct);

        if (!result.Success)
        {
            progress?.Report($"Python validation failed to execute: {result.Log}");
            return false;
        }

        var checks = new Dictionary<string, bool>();
        var errors = new List<string>();
        string? reportedVersion = null;

        // TrimEntries: the log is built with StringBuilder.AppendLine, which
        // uses Environment.NewLine ("\r\n" on Windows); splitting on '\n'
        // alone left a trailing '\r' on every line, so "PASS" never equaled
        // the parsed "PASS\r" and every check silently failed regardless of
        // the interpreter (found while adding the r11 1.7 version-range test).
        foreach (var line in result.Log.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (line.StartsWith("HERMAEUS_CHECK="))
            {
                var parts = line.Substring("HERMAEUS_CHECK=".Length).Split('=');
                if (parts.Length == 2)
                {
                    checks[parts[0]] = parts[1] == "PASS";
                }
            }
            else if (line.StartsWith("HERMAEUS_ERROR="))
            {
                errors.Add(line.Substring("HERMAEUS_ERROR=".Length));
            }
            else if (line.StartsWith("HERMAEUS_VERSION="))
            {
                reportedVersion = line.Substring("HERMAEUS_VERSION=".Length);
                progress?.Report($"Validating Python {reportedVersion}...");
            }
        }

        checks["Version in supported range"] = reportedVersion is not null
            && Version.TryParse(reportedVersion, out var parsedVersion)
            && IsXttsCompatibleVersion(parsedVersion);
        if (checks["Version in supported range"] == false)
            errors.Add($"Python {reportedVersion ?? "unknown"} is outside the supported range {MinSupportedXttsPython} - {MaxSupportedXttsPythonExclusive} (exclusive).");

        var allPassed = checks.Values.All(v => v);

        if (!allPassed)
        {
            progress?.Report("Python validation failed:");
            foreach (var (check, passed) in checks)
            {
                if (!passed)
                    progress?.Report($"  - {check}: FAILED");
            }
            foreach (var error in errors)
                progress?.Report($"  - {error}");
        }
        else
        {
            progress?.Report("Python validation passed all checks.");
        }

        return allPassed;
    }

    private static async Task<PythonCommand?> ResolveCompatiblePythonCommandAsync(IProgress<string>? progress, CancellationToken ct)
    {
        var candidates = GetPythonCommandCandidates();
        var preferredCandidates = candidates.Take(candidates.Count - 1).ToList();
        var fallbackCandidate = candidates.Last();

        foreach (var candidate in preferredCandidates)
        {
            progress?.Report($"Testing {candidate.DisplayName}...");
            if (!await ValidatePythonForXttsAsync(candidate.FileName, candidate.PrefixArgs, Environment.CurrentDirectory, progress, ct))
                continue;

            progress?.Report($"Using Python for XTTS setup: {candidate.DisplayName}");
            return candidate;
        }

        progress?.Report($"Testing {fallbackCandidate.DisplayName}...");
        if (await ValidatePythonForXttsAsync(fallbackCandidate.FileName, fallbackCandidate.PrefixArgs, Environment.CurrentDirectory, progress, ct))
        {
            progress?.Report($"Preferred Python 3.9-3.11 not found. Using {fallbackCandidate.DisplayName}. This may have compatibility issues.");
            return fallbackCandidate;
        }

        progress?.Report("No compatible Python interpreter found. XTTS requires Python 3.9-3.11. Please install one of these versions.");
        return null;
    }

    private static IReadOnlyList<PythonCommand> GetPythonCommandCandidates()
    {
        if (OperatingSystem.IsWindows())
        {
            return
            [
                new PythonCommand("py", ["-3.11"], "py -3.11"),
                new PythonCommand("py", ["-3.10"], "py -3.10"),
                new PythonCommand("py", ["-3.9"], "py -3.9"),
                new PythonCommand("python", [], "python")
            ];
        }

        return
        [
            new PythonCommand("python3.11", [], "python3.11"),
            new PythonCommand("python3.10", [], "python3.10"),
            new PythonCommand("python3.9", [], "python3.9"),
            new PythonCommand("python3", [], "python3")
        ];
    }

    private LocalAiSetupResult CreateXttsApiScript(string target, AppSettings settings, bool allowOverwrite, IProgress<string>? progress)
    {
        if (File.Exists(target) && !allowOverwrite)
            return new LocalAiSetupResult(false, $"Refused to overwrite existing script at {target}.");

        Directory.CreateDirectory(Path.GetDirectoryName(target) ?? Environment.CurrentDirectory);
        WriteTextAtomic(target, LocalAiSetupScriptGenerator.BuildXttsApiScript(settings.Tts.ModelDirectory, settings.Tts.OutputDirectory));
        progress?.Report($"Wrote {target}");
        return new LocalAiSetupResult(true, $"Created XTTS API script at {target}", target);
    }

    private static void WriteTextAtomic(string path, string content)
    {
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temp, content, Encoding.UTF8);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }
            catch
            {
            }
        }
    }

    private static LocalAiSetupResult CreateSupportDirectory(string target, IProgress<string>? progress)
    {
        Directory.CreateDirectory(target);
        progress?.Report($"Ready: {target}");
        return new LocalAiSetupResult(true, $"Folder ready at {target}", target);
    }
}
