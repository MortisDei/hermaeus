using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;

namespace Hermaeus.Services;

public sealed partial class LocalAiSetupService
{
    private static readonly Version MinSupportedXttsPython = new(3, 9);
    private static readonly Version MaxSupportedXttsPythonExclusive = new(3, 12);

    /// <summary>
    /// r11 1.6: this was an empty map, so the "verify hash for security if
    /// available" branch in DownloadGgufModelAsync was dead code and the
    /// Phi-4 download landed unverified, contradicting the security-posture
    /// skill and the r8 StarterModelCatalog precedent. SHA256 verified via
    /// the Hugging Face LFS pointer (`raw/main/&lt;file&gt;` -&gt; `oid sha256:...`),
    /// the same method StarterModelCatalog documents, checked 2026-07-16.
    /// </summary>
    internal const string Phi4ModelUrl = "https://huggingface.co/bartowski/microsoft_Phi-4-mini-reasoning-GGUF/resolve/main/microsoft_Phi-4-mini-reasoning-Q5_K_M.gguf?download=true";
    private const string Phi4ModelSha256 = "daabb3e23ca39e969ccd1ee8eec731a164f3c1754bbc70ce946a474ce4df0d7b";

    private static readonly Dictionary<string, string> ModelHashes = new(StringComparer.OrdinalIgnoreCase)
    {
        [Phi4ModelUrl] = Phi4ModelSha256
    };

    private readonly PythonHealthValidator _pythonValidator;
    private readonly ModelDownloadService _modelDownloader;
    private readonly LlamaServerSetupService _llamaServerSetup;
    private readonly ModelManifestStore? _modelManifest;
    private readonly ISystemInfoService? _systemInfo;

    public LocalAiSetupService(
        PythonHealthValidator pythonValidator,
        ModelDownloadService? modelDownloader = null,
        LlamaServerSetupService? llamaServerSetup = null,
        ModelManifestStore? modelManifest = null,
        ISystemInfoService? systemInfo = null)
    {
        _pythonValidator = pythonValidator;
        _modelDownloader = modelDownloader ?? new ModelDownloadService();
        _llamaServerSetup = llamaServerSetup ?? new LlamaServerSetupService();
        _modelManifest = modelManifest;
        _systemInfo = systemInfo;
    }

    public async Task<LocalAiReadinessReport> ScanAsync(AppSettings settings, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var root = settings.DataManagement.LocalAiAssetsRoot.Trim();
        var layout = LocalAiAssetLocator.Detect(root);
        var items = new List<LocalAiReadinessItem>();
        var actions = new List<LocalAiSetupAction>();

        if (string.IsNullOrWhiteSpace(layout.Root) || !Directory.Exists(layout.Root))
        {
            items.Add(new("root", "AI folder", LocalAiReadinessStatus.Missing,
                "Choose an existing folder before scanning.", "Hermaeus only scans the folder you select.", true));
            return new LocalAiReadinessReport(layout.Root, items, actions,
                "Choose an existing local AI folder first.", string.Empty);
        }

        var defaultVenv = Path.Combine(layout.Root, "venv");
        var defaultScript = Path.Combine(layout.Root, "TTS", "xtts_api_server.py");
        var defaultVoices = Path.Combine(layout.Root, "TTS", "voices");
        var defaultOutput = Path.Combine(layout.Root, "TTS", "output");
        var venvPython = string.IsNullOrWhiteSpace(layout.TtsPythonPath) ? PythonPathForVenv(defaultVenv) : layout.TtsPythonPath;
        var activeVoiceProvider = NormalizeVoiceProvider(settings.Tts.VoiceProvider);
        var voicePackages = VoicePackagesFor(activeVoiceProvider);
        var voiceProviderLabel = VoiceProviderLabel(activeVoiceProvider);
        var voiceProviderNeedsPython = activeVoiceProvider is not (VoiceProvider.OpenAi or VoiceProvider.KokoroNative);

        var hasGgufModels = !string.IsNullOrWhiteSpace(layout.ModelsDirectory)
            && Directory.Exists(layout.ModelsDirectory)
            && Directory.EnumerateFiles(layout.ModelsDirectory, "*.gguf", SearchOption.AllDirectories).Any();
        items.Add(new LocalAiReadinessItem(
            "models",
            "GGUF models",
            hasGgufModels ? LocalAiReadinessStatus.Found : LocalAiReadinessStatus.NeedsAction,
            hasGgufModels ? "Found GGUF model files." : "No GGUF model files were found.",
            hasGgufModels ? "Found model files." : "Download Phi-4 mini reasoning or add your own GGUF model.",
            true));
        var voicePackagesReady = false;
        if (voiceProviderNeedsPython)
        {
            AddItem(items, "venv", "Python venv", File.Exists(venvPython) ? venvPython : string.Empty,
                "Found Python in a local venv.", "No local venv Python was found.", true);
            if (File.Exists(venvPython))
            {
                var health = await _pythonValidator.ValidateAsync(venvPython, ct);
                var status = health.IsHealthy ? LocalAiReadinessStatus.Found : LocalAiReadinessStatus.NeedsAction;
                items.Add(new LocalAiReadinessItem(
                    "python-health",
                    "Python health",
                    status,
                    health.IsHealthy ? "Python is healthy." : "Python failed health checks.",
                    health.Detail,
                    true));

                voicePackagesReady = await HasPythonModulesAsync(venvPython, voicePackages, ct);
                items.Add(new LocalAiReadinessItem(
                    "voice-packages",
                    $"{voiceProviderLabel} packages",
                    voicePackagesReady ? LocalAiReadinessStatus.Found : LocalAiReadinessStatus.NeedsAction,
                    voicePackagesReady
                        ? $"Required {voiceProviderLabel} packages are importable."
                        : $"Missing one or more {voiceProviderLabel} packages: {string.Join(", ", voicePackages)}.",
                    voicePackagesReady ? venvPython : "Install only if this provider is selected and imports fail.",
                    true));
            }
        }
        else
        {
            items.Add(new LocalAiReadinessItem(
                "voice-native",
                $"{voiceProviderLabel} assets",
                LocalAiReadinessStatus.Optional,
                $"{voiceProviderLabel} needs no Python venv; use the Doctor page to install its model assets.",
                "Handled by Doctor, not the local AI setup scan.",
                false));
        }

        if (activeVoiceProvider == VoiceProvider.XttsV2)
        {
            AddItem(items, "xtts-model", "XTTS v2 model", layout.TtsModelDirectory,
                "Found XTTS v2 model files.", "XTTS v2 model files were not found.", true);
            AddItem(items, "xtts-script", "XTTS API script", layout.TtsScriptPath,
                "Found xtts_api_server.py.", "Hermaeus can create a local API script.", true);
            AddItem(items, "voices", "Voice samples", layout.TtsVoiceDirectory,
                "Found voice sample folder.", "Voice folder can be created.", false);
        }
        AddItem(items, "output", "Audio output", layout.TtsOutputDirectory,
            "Found audio output folder.", "Output folder can be created.", false);
        AddItem(items, "reranker", "RAG reranker", layout.RerankerDirectory,
            "Found reranker model folder.", "Reranker is optional for RAG quality.", false);

        if (voiceProviderNeedsPython)
        {
            if (!File.Exists(venvPython))
                actions.Add(CreateVenvAction(defaultVenv));

            var installPythonReady = File.Exists(venvPython);
            var installPython = installPythonReady
                ? venvPython
                : PythonPathForVenv(defaultVenv);
            if (!voicePackagesReady)
                actions.Add(InstallVoiceBackendAction(installPython, voicePackages, voiceProviderLabel, installPythonReady));
        }

        if (activeVoiceProvider == VoiceProvider.XttsV2 && string.IsNullOrWhiteSpace(layout.TtsScriptPath))
            actions.Add(CreateScriptAction(defaultScript));

        if (activeVoiceProvider == VoiceProvider.XttsV2 && string.IsNullOrWhiteSpace(layout.TtsVoiceDirectory))
            actions.Add(CreateDirectoryAction("voices", "Create voice sample folder", defaultVoices));
        if (string.IsNullOrWhiteSpace(layout.TtsOutputDirectory))
            actions.Add(CreateDirectoryAction("output", "Create XTTS output folder", defaultOutput));

        // Offer to download default models if no GGUF files found
        if (!hasGgufModels)
        {
            var modelsDir = Path.Combine(layout.Root, "models");
            var phi4ModelPath = Path.Combine(modelsDir, "phi-4-mini-reasoning-Q5_K_M.gguf");
            actions.Add(DownloadGgufModelAction(phi4ModelPath, Phi4ModelUrl));

            items.Add(new("default-model", "Default reasoning model", LocalAiReadinessStatus.NeedsAction,
                "Phi-4 mini reasoning model can be downloaded automatically.",
                "Hermaeus can download the Phi-4 mini reasoning GGUF model for local reasoning tasks.",
                true));
        }

        // Offer to download llama-server if not found
        var llamaServerPath = _llamaServerSetup.GetDefaultInstallPath(layout.Root);
        if (!_llamaServerSetup.IsInstalled(llamaServerPath) && !HasConfiguredLlamaServer(settings))
        {
            actions.Add(DownloadLlamaServerAction(llamaServerPath));
            items.Add(new("llama-server", "llama-server binary", LocalAiReadinessStatus.NeedsAction,
                "llama-server binary can be downloaded automatically.",
                "Hermaeus can download the llama-server binary for running local language models.",
                true));
        }

        var missingRequired = items.Count(i => i.Required && i.Status != LocalAiReadinessStatus.Found);
        var summary = missingRequired == 0
            ? $"Local AI setup is ready under {layout.Root}."
            : $"{missingRequired} required item(s) need attention under {layout.Root}.";
        var commands = string.Join(Environment.NewLine, actions.Select(a => a.CommandPreviewText));

        return new LocalAiReadinessReport(layout.Root, items, actions, summary, commands);
    }

    public async Task<LocalAiSetupResult> RunActionAsync(
        LocalAiSetupAction action,
        AppSettings settings,
        bool allowOverwrite = false,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        progress?.Report($"Action: {action.Title}");
        progress?.Report($"Target: {action.TargetPath}");
        progress?.Report($"Risk: {action.RiskLabel}");

        return action.Kind switch
        {
            LocalAiSetupActionKind.CreateVenv => await CreateVenvAsync(action.TargetPath, settings, progress, ct),
            LocalAiSetupActionKind.InstallXttsDependencies => await InstallXttsAsync(action.TargetPath, settings, ExtractPackages(action.CommandPreview), progress, ct),
            LocalAiSetupActionKind.CreateXttsApiScript => CreateXttsApiScript(action.TargetPath, settings, allowOverwrite, progress),
            LocalAiSetupActionKind.CreateDirectory => CreateSupportDirectory(action.TargetPath, progress),
            LocalAiSetupActionKind.DownloadGgufModel => await DownloadGgufModelAsync(action, progress, ct),
            LocalAiSetupActionKind.DownloadTtsModel => await DownloadTtsModelAsync(action, progress, ct),
            LocalAiSetupActionKind.DownloadLlamaServer => await DownloadLlamaServerAsync(action, settings, progress, ct),
            _ => new LocalAiSetupResult(false, $"Unsupported setup action: {action.Kind}")
        };
    }

    public string BuildXttsApiScript(string? modelDirectory = null, string? outputDirectory = null)
        => LocalAiSetupScriptGenerator.BuildXttsApiScript(modelDirectory, outputDirectory);

    private async Task<LocalAiSetupResult> DownloadGgufModelAsync(
        LocalAiSetupAction action,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        progress?.Report("Downloading GGUF model...");
        try
        {
            var url = action.CommandPreview.FirstOrDefault() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(url))
                return new LocalAiSetupResult(false, "No download URL specified in action.");

            Directory.CreateDirectory(Path.GetDirectoryName(action.TargetPath) ?? action.TargetPath);
            var lastPercent = -1;
            var downloadProgress = progress is null
                ? null
                : new Progress<DownloadProgress>(state =>
                {
                    var percent = (int)Math.Floor(state.PercentComplete);
                    if (percent <= lastPercent)
                        return;

                    lastPercent = percent;
                    progress.Report($"Downloading GGUF model... {percent}%");
                });
            var result = await _modelDownloader.DownloadAsync(url, action.TargetPath, progress: downloadProgress, ct: ct);
            if (!result.Success)
                return new LocalAiSetupResult(false, result.Message);

            // Verify hash for security if available
            if (ModelHashes.TryGetValue(url, out var expectedHash))
            {
                progress?.Report("Verifying model integrity...");
                var hashValid = await _modelDownloader.VerifyHashAsync(action.TargetPath, expectedHash, progress, ct);
                if (!hashValid)
                {
                    // r11 1.6: a failed verification must not leave a
                    // corrupted/tampered file in place for something else to
                    // pick up later as if it were trusted.
                    TryDeleteFile(action.TargetPath);
                    return new LocalAiSetupResult(false, "Model hash verification failed. Downloaded file may be corrupted or tampered with.");
                }
                progress?.Report("Model integrity verified.");
            }

            if (_modelManifest is not null)
            {
                var file = new FileInfo(action.TargetPath);
                await _modelManifest.UpsertAsync(new ModelManifestEntry
                {
                    FilePath = Path.GetFullPath(action.TargetPath),
                    RepoId = TryGetHuggingFaceRepoId(url) ?? string.Empty,
                    RepoFile = Path.GetFileName(new Uri(url).AbsolutePath),
                    Sha256 = ModelHashes.GetValueOrDefault(url, string.Empty),
                    SizeBytes = file.Length,
                    Source = "local-ai-setup"
                }, ct);
            }

            return new LocalAiSetupResult(true, result.Message, action.TargetPath);
        }
        catch (OperationCanceledException)
        {
            return new LocalAiSetupResult(false, "Download cancelled.");
        }
        catch (Exception ex)
        {
            return new LocalAiSetupResult(false, $"Failed to download GGUF model: {ex.Message}");
        }
    }

    internal static string? TryGetHuggingFaceRepoId(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Host, "huggingface.co", StringComparison.OrdinalIgnoreCase))
            return null;

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length >= 2 ? $"{segments[0]}/{segments[1]}" : null;
    }

    private async Task<LocalAiSetupResult> DownloadTtsModelAsync(
        LocalAiSetupAction action,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        progress?.Report("Downloading TTS model...");
        try
        {
            var url = action.CommandPreview.FirstOrDefault() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(url))
                return new LocalAiSetupResult(false, "No download URL specified in action.");

            Directory.CreateDirectory(Path.GetDirectoryName(action.TargetPath) ?? action.TargetPath);
            var lastPercent = -1;
            var downloadProgress = progress is null
                ? null
                : new Progress<DownloadProgress>(state =>
                {
                    var percent = (int)Math.Floor(state.PercentComplete);
                    if (percent <= lastPercent)
                        return;

                    lastPercent = percent;
                    progress.Report($"Downloading TTS model... {percent}%");
                });
            var result = await _modelDownloader.DownloadAsync(url, action.TargetPath, progress: downloadProgress, ct: ct);
            return result.Success
                ? new LocalAiSetupResult(true, result.Message, action.TargetPath)
                : new LocalAiSetupResult(false, result.Message);
        }
        catch (OperationCanceledException)
        {
            return new LocalAiSetupResult(false, "Download cancelled.");
        }
        catch (Exception ex)
        {
            return new LocalAiSetupResult(false, $"Failed to download TTS model: {ex.Message}");
        }
    }

    private async Task<LocalAiSetupResult> DownloadLlamaServerAsync(
        LocalAiSetupAction action,
        AppSettings settings,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        progress?.Report("Installing llama-server binary...");
        try
        {
            var configuredVariant = settings.DataManagement.LlamaRuntimeVariant;
            var variant = configuredVariant;
            if (variant == LlamaRuntimeVariant.Auto)
            {
                if (_systemInfo is null)
                {
                    return new LocalAiSetupResult(
                        false,
                        "Cannot choose a managed llama.cpp backend because hardware detection is unavailable. Select CPU, CUDA, or Vulkan explicitly.");
                }

                var profile = await _systemInfo.GetHardwareProfileAsync(ct);
                variant = LlamaServerSetupService.ResolveVariant(LlamaRuntimeVariant.Auto, profile);
            }

            var result = await _llamaServerSetup.InstallLatestAsync(
                action.TargetPath,
                variant,
                progress,
                ct,
                allowAutoAcceleratedFallback: configuredVariant == LlamaRuntimeVariant.Auto);
            if (result.Success)
                settings.DataManagement.InstalledLlamaRuntimeVariant = result.SelectedVariant ?? variant;
            return result;
        }
        catch (OperationCanceledException)
        {
            return new LocalAiSetupResult(false, "Installation cancelled.");
        }
        catch (Exception ex)
        {
            return new LocalAiSetupResult(false, $"Failed to install llama-server: {ex.Message}");
        }
    }

    private static void AddItem(
        List<LocalAiReadinessItem> items,
        string key,
        string label,
        string path,
        string ready,
        string missing,
        bool required)
    {
        items.Add(new LocalAiReadinessItem(
            key,
            label,
            string.IsNullOrWhiteSpace(path) ? (required ? LocalAiReadinessStatus.Missing : LocalAiReadinessStatus.Optional) : LocalAiReadinessStatus.Found,
            string.IsNullOrWhiteSpace(path) ? missing : path,
            ready,
            required));
    }

    private static VoiceProvider NormalizeVoiceProvider(string value) =>
        VoiceProviderIdentity.TryParse(value, out var provider)
            ? provider
            : VoiceProvider.KokoroNative;

    private static string VoiceProviderLabel(VoiceProvider provider) => provider switch
    {
        VoiceProvider.XttsV2 => "XTTS v2",
        VoiceProvider.F5Tts => "F5-TTS",
        VoiceProvider.OpenAi => "OpenAI",
        VoiceProvider.KokoroNative => "Kokoro (native)",
        _ => "Kokoro"
    };

    private static IReadOnlyList<string> VoicePackagesFor(VoiceProvider provider) => provider switch
    {
        VoiceProvider.XttsV2 => LocalAiSetupConstants.XttsPackages,
        VoiceProvider.F5Tts => ["f5-tts", "soundfile"],
        VoiceProvider.OpenAi => ["openai"],
        VoiceProvider.KokoroNative => [],
        _ => LocalAiSetupConstants.KokoroPackages
    };

    private static async Task<bool> HasPythonModulesAsync(string pythonPath, IReadOnlyList<string> modules, CancellationToken ct)
    {
        if (!File.Exists(pythonPath) || modules.Count == 0)
            return false;

        var script = string.Join(";", modules.Select(module => $"import {PythonImportName(module)}"));
        var result = await RunProcessAsync(
            pythonPath,
            ["-c", script],
            Path.GetDirectoryName(pythonPath) ?? Environment.CurrentDirectory,
            progress: null,
            ct);
        return result.Success;
    }

    private static string PythonImportName(string packageName) => packageName switch
    {
        "f5-tts" => "f5_tts",
        _ => packageName.Replace("-", "_")
    };

    private static bool HasConfiguredLlamaServer(AppSettings settings) =>
        settings.ManagedServers.Any(server => LooksLikeExistingLlamaServer(server.ExecutablePath));

    private static bool LooksLikeExistingLlamaServer(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
            return false;

        var trimmed = executablePath.Trim();
        if (File.Exists(trimmed))
            return Path.GetFileName(trimmed).Contains("llama-server", StringComparison.OrdinalIgnoreCase);

        return ProcessManagement.ExecutableResolver.FindOnPath(trimmed) is not null
            && Path.GetFileName(trimmed).Contains("llama-server", StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<string> ExtractPackages(IReadOnlyList<string> commandPreview)
    {
        var installIndex = commandPreview
            .Select((value, index) => new { value, index })
            .FirstOrDefault(item => string.Equals(item.value, "install", StringComparison.OrdinalIgnoreCase))
            ?.index ?? -1;
        if (installIndex < 0 || installIndex + 1 >= commandPreview.Count)
            return LocalAiSetupConstants.XttsPackages;

        return commandPreview
            .Skip(installIndex + 1)
            .Where(value => !string.IsNullOrWhiteSpace(value) && !value.StartsWith("-", StringComparison.Ordinal))
            .ToList();
    }

    private static LocalAiSetupAction CreateVenvAction(string target) =>
        LocalAiSetupActionFactory.CreateVenvAction(target);

    private static LocalAiSetupAction InstallVoiceBackendAction(string pythonPath, IReadOnlyList<string> packages, string providerName, bool canRun) =>
        LocalAiSetupActionFactory.InstallVoiceBackendAction(pythonPath, packages, providerName, canRun);

    private static LocalAiSetupAction CreateScriptAction(string target) =>
        LocalAiSetupActionFactory.CreateScriptAction(target);

    private static LocalAiSetupAction CreateDirectoryAction(string id, string title, string target) =>
        LocalAiSetupActionFactory.CreateDirectoryAction(id, title, target);

    private static LocalAiSetupAction DownloadGgufModelAction(string modelPath, string url) =>
        LocalAiSetupActionFactory.DownloadGgufModelAction(modelPath, url);

    private static LocalAiSetupAction DownloadTtsModelAction(string modelPath, string url) =>
        LocalAiSetupActionFactory.DownloadTtsModelAction(modelPath, url);

    private static LocalAiSetupAction DownloadLlamaServerAction(string installPath) =>
        LocalAiSetupActionFactory.DownloadLlamaServerAction(installPath);

    private static async Task<LocalAiSetupResult> CreateVenvAsync(string target, AppSettings settings, IProgress<string>? progress, CancellationToken ct)
    {
        if (Directory.Exists(target) && File.Exists(PythonPathForVenv(target)))
            return new LocalAiSetupResult(true, $"Venv already exists at {target}", PythonPathForVenv(target));

        Directory.CreateDirectory(Path.GetDirectoryName(target) ?? target);
        var pythonCommand = await ResolveCompatiblePythonCommandAsync(progress, ct);
        if (pythonCommand is null)
            return new LocalAiSetupResult(false,
                "No compatible Python interpreter was found for XTTS. Install Python 3.9, 3.10, or 3.11 and retry.");

        var result = await RunProcessAsync(
            pythonCommand.FileName,
            [.. pythonCommand.PrefixArgs, "-m", "venv", target],
            Path.GetDirectoryName(target) ?? Environment.CurrentDirectory,
            progress,
            ct);
        // Detect GPU backend on the host and update in-memory settings so UI can persist it.
        try
        {
            var detection = await DetectGpuBackendAsync();
            settings.Tts.Device = detection.Device;
            if (!string.IsNullOrWhiteSpace(detection.Warning))
                progress?.Report(detection.Warning);
            progress?.Report($"Detected GPU backend: {detection.Device}");
        }
        catch { }

        return result with { UpdatedPath = PythonPathForVenv(target) };
    }

    private sealed record GpuBackendDetection(string Device, string? Warning);
}
