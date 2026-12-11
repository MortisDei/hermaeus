using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Hermaeus.Rag.Embeddings;
using Hermaeus.Rag.Storage;
using Hermaeus.Rag.Retrieval;
using Hermaeus.Voice;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Hermaeus.Services;

public sealed partial class DoctorService
{
    private static readonly TimeSpan LlamaProbeTimeout = TimeSpan.FromSeconds(15);
    private const int MaxProbeOutputCharacters = 8_000;

    private async Task<DoctorCheck> CheckLlamaServerBinaryAsync(CancellationToken ct)
    {
        var configuredPath = (_settings.Settings.ManagedServers.FirstOrDefault(s => !s.EmbeddingsMode)
            ?? _settings.Settings.ManagedServers.FirstOrDefault())?.ExecutablePath ?? string.Empty;
        var resolved = ResolveManagedLlamaExecutable(configuredPath);
        if (string.IsNullOrWhiteSpace(resolved))
        {
            return BuildCheck(
                "llama-server",
                "llama-server usable",
                DoctorCheckStatus.Error,
                "llama-server not found",
                $"No usable configured or managed llama-server executable was found. Hermaeus can download the latest release for {RuntimeInformation.OSDescription} ({RuntimeInformation.ProcessArchitecture}) here, or you can set the path manually in Services.",
                "Download llama.cpp",
                true,
                $"Configured path: {configuredPath}\nManaged install root: {ResolveLlamaServerInstallDirectory()}",
                "Runtime");
        }

        var exists = !string.IsNullOrWhiteSpace(resolved) && File.Exists(resolved);
        if (!exists)
        {
            return BuildCheck(
                "llama-server",
                "llama-server usable",
                DoctorCheckStatus.Error,
                "llama-server missing",
                $"Executable not found on disk or PATH: {resolved}. Hermaeus can download the latest release for {RuntimeInformation.OSDescription} ({RuntimeInformation.ProcessArchitecture}) here.",
                "Download llama.cpp",
                true,
                resolved,
                "Runtime");
        }

        var probe = await ReadLlamaServerVersionAsync(resolved, ct);
        if (!probe.Started)
        {
            return BuildCheck(
                "llama-server",
                "llama-server usable",
                DoctorCheckStatus.Error,
                "llama-server exists but cannot execute",
                probe.Error,
                "Download llama.cpp",
                true,
                $"Executable: {resolved}\n{probe.Error}",
                "Runtime");
        }

        if (probe.FailureKind is LlamaProbeFailureKind.NonZeroExit or LlamaProbeFailureKind.TimedOut)
        {
            return BuildCheck(
                "llama-server",
                "llama-server usable",
                DoctorCheckStatus.Error,
                DescribeLlamaProbeFailure(probe),
                "The executable started but did not complete a valid probe. Reinstall the managed llama.cpp package or correct its companion libraries.",
                "Download llama.cpp",
                true,
                FormatProbeEvidence(resolved, "--version", probe),
                "Runtime");
        }

        var healthy = probe.BuildNumber is not null;
        return BuildCheck(
            "llama-server",
            "llama-server usable",
            healthy ? DoctorCheckStatus.Ready : DoctorCheckStatus.Warning,
            healthy ? $"llama-server executed successfully ({probe.Label})" : DescribeLlamaProbeFailure(probe),
            healthy ? resolved : "The executable ran successfully but did not report a recognizable llama.cpp build identifier.",
            "Open Services",
            true,
            FormatProbeEvidence(resolved, "--version", probe),
            "Runtime");
    }

    private async Task<DoctorCheck> CheckLlamaServerUpdateAsync(CancellationToken ct)
    {
        var server = _settings.Settings.ManagedServers.FirstOrDefault(s => !s.EmbeddingsMode)
            ?? _settings.Settings.ManagedServers.FirstOrDefault();
        var resolved = ResolveManagedLlamaExecutable(server?.ExecutablePath ?? string.Empty);
        if (string.IsNullOrWhiteSpace(resolved))
        {
            return BuildCheck(
                "llama-server-update",
                "llama.cpp update check",
                DoctorCheckStatus.Info,
                "Update check skipped",
                "Configure llama-server before checking for updates.",
                "Open Services",
                true,
                "No executable path resolved.",
                "Runtime");
        }

        var local = await ReadLlamaServerVersionAsync(resolved, ct);
        if (local.BuildNumber is null)
        {
            return BuildCheck(
                "llama-server-update",
                "llama.cpp update check",
                DoctorCheckStatus.Warning,
                "llama-server version unknown",
                "The configured executable did not report a llama.cpp build. Update if this binary is old or not from llama.cpp.",
                "Open Services",
                true,
                $"Executable: {resolved}\nVersion output: {local.Raw}",
                "Runtime");
        }

        var lookup = await TryGetLatestLlamaReleaseAsync(ct);
        var latest = lookup.Release;
        if (latest is null)
        {
            return BuildCheck(
                "llama-server-update",
                "llama.cpp update check",
                DoctorCheckStatus.Info,
                $"Installed {local.Label}",
                "Installed identity is known. Latest release: Unknown because GitHub release metadata was unavailable. Comparison: Unknown; no update or current-state claim is made. " + lookup.Error,
                "Open Services",
                true,
                $"Executable: {resolved}\nVersion output: {local.Raw}\nInstalled: {local.Label}\nLatest: Unknown\nComparison: Unknown\nRelease lookup: {lookup.Error}",
                "Runtime");
        }

        var comparison = CompareLlamaBuilds(local.BuildNumber.Value, latest.BuildNumber);
        var status = comparison == LlamaVersionComparison.Outdated
            ? DoctorCheckStatus.Warning
            : comparison == LlamaVersionComparison.Incomparable
                ? DoctorCheckStatus.Info
                : DoctorCheckStatus.Ready;
        var latestLabel = latest.FromSharedCache
            ? $"{latest.TagName} (cached {latest.MetadataObservedAt:u})"
            : latest.TagName;
        var summary = comparison == LlamaVersionComparison.Incomparable
            ? $"Installed {local.Label}; latest {latestLabel} (not comparable)"
            : $"Installed {local.Label}; latest {latestLabel}";
        var detail = comparison switch
        {
            LlamaVersionComparison.Outdated => "Download a newer llama.cpp release or rerun Local AI setup.",
            LlamaVersionComparison.Incomparable => "The installed and upstream identifiers use different schemes, so Doctor cannot determine whether this build is current.",
            _ => "The installed llama.cpp build is current for the comparable release metadata."
        };

        return BuildCheck(
            "llama-server-update",
            "llama.cpp update check",
            status,
            summary,
            detail,
            comparison == LlamaVersionComparison.Outdated ? "Update llama.cpp" : "Open Services",
            true,
            $"Executable: {resolved}\nVersion output: {local.Raw}\nLatest: {latest.TagName} ({latest.PublishedAt:O})\nMetadata source: {(latest.FromSharedCache ? $"shared cache at {latest.MetadataObservedAt:O}" : "live release lookup")}",
            "Runtime");
    }

    private DoctorCheck CheckGgufModels()
    {
        var layout = LocalAiAssetLocator.Detect(_settings.Settings.DataManagement.LocalAiAssetsRoot);
        var dir = string.IsNullOrWhiteSpace(layout.ModelsDirectory) ? _settings.Settings.DataManagement.LocalAiAssetsRoot.Trim() : layout.ModelsDirectory;
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            return BuildCheck(
                "gguf-models",
                "GGUF models found",
                DoctorCheckStatus.Warning,
                "No model folder detected",
                "Point Hermaeus at a models folder containing GGUF files.",
                "Open Settings",
                true,
                dir,
                "Runtime");
        }

        var hasGguf = Directory.EnumerateFiles(dir, "*.gguf", SearchOption.AllDirectories).Any();
        return BuildCheck(
            "gguf-models",
            "GGUF models found",
            hasGguf ? DoctorCheckStatus.Ready : DoctorCheckStatus.Warning,
            hasGguf ? "GGUF models detected" : "No GGUF models found",
            hasGguf ? dir : "Add GGUF models to your AI assets root.",
            "Open Settings",
            true,
            dir,
            "Runtime");
    }

    /// <summary>
    /// Fires when a real GPU is present but inference is still configured for
    /// the CPU (r14 1.4): either the installed build has no GPU backend, or the
    /// chat server is explicitly configured for CPU placement. Typed Auto is
    /// not treated as CPU merely because its legacy integer is zero. Pure
    /// decision for tests.
    /// </summary>
    public static bool ShouldAdviseGpuInference(bool hasRealGpu, bool installedBuildIsCpu, GpuPlacementIntent? placement)
        => hasRealGpu && (installedBuildIsCpu || placement?.Kind == GpuPlacementKind.Cpu);

    /// <summary>
    /// Compatibility overload for callers that still have only the legacy
    /// integer form. New runtime decisions must use the typed overload above.
    /// </summary>
    public static bool ShouldAdviseGpuInference(bool hasRealGpu, bool installedBuildIsCpu, int chatGpuLayers)
        => hasRealGpu && (installedBuildIsCpu || chatGpuLayers == 0);

    /// <summary>
    /// A quick, short-timeout probe of a managed server's <c>/health</c>
    /// endpoint (same convention as <see cref="ProcessManagement.ServerProcessManager"/>'s
    /// own health poll), used to gate advisories that only make sense while a
    /// model is actually loaded rather than merely configured.
    /// </summary>
    private static Task<bool> IsServerRespondingAsync(int port, CancellationToken ct) =>
        IsServerRespondingAsync($"http://127.0.0.1:{port}", ct);

    /// <summary>Same probe as the port overload, for a config-supplied base URL
    /// (e.g. RAG's EmbeddingBaseUrl) rather than a known-localhost port.
    ///
    /// Reported a running embedding server as "not started". Two causes, both fixed
    /// here:
    ///
    /// 1. **"localhost" resolves to IPv6 ::1 first on Windows**, while llama-server
    ///    binds IPv4 127.0.0.1 only. A base URL of http://localhost:39202 therefore
    ///    failed to connect even with the server live and serving. The port overload
    ///    above never hit this because it hardcodes 127.0.0.1. A localhost host is
    ///    now retried against 127.0.0.1 before concluding anything.
    /// 2. **Only 2xx counted as responding.** A server still loading its model
    ///    answers /health with 503; that is a started server, and reporting it as
    ///    "not started" sends the user to go start the thing that is already running.
    ///    Any HTTP response now means something is listening.
    /// </summary>
    private static async Task<bool> IsServerRespondingAsync(string baseUrl, CancellationToken ct)
    {
        if (await ProbeAsync(baseUrl, ct))
            return true;

        var loopback = RewriteLocalhostToLoopback(baseUrl);
        return loopback is not null && await ProbeAsync(loopback, ct);
    }

    /// <summary>Returns the same URL with a "localhost" host swapped for 127.0.0.1, or
    /// null when the host was not localhost and there is nothing to retry.</summary>
    internal static string? RewriteLocalhostToLoopback(string baseUrl)
    {
        if (!Uri.TryCreate(baseUrl.TrimEnd('/'), UriKind.Absolute, out var uri))
            return null;
        if (!string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase))
            return null;

        return new UriBuilder(uri) { Host = "127.0.0.1" }.Uri.ToString().TrimEnd('/');
    }

    private static async Task<bool> ProbeAsync(string baseUrl, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            // Any status answers the question this probe is actually asking, which is
            // "is a server listening", not "is it healthy".
            await http.GetAsync($"{baseUrl.TrimEnd('/')}/health", timeout.Token);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    private async Task<DoctorCheck?> CheckGpuInferenceAdvisoryAsync(CancellationToken ct)
    {
        var profile = await _systemInfo.GetHardwareProfileAsync(ct);
        var hasRealGpu = profile.MaxGpuVramBytes > 0 || !string.IsNullOrWhiteSpace(profile.GpuName);
        if (!hasRealGpu)
            return null;

        var chat = _settings.Settings.ManagedServers.FirstOrDefault(s => !s.EmbeddingsMode)
            ?? _settings.Settings.ManagedServers.FirstOrDefault();
        if (chat is null)
            return null;

        // Only warn about a model actually loaded at CPU speed right now, not
        // a stopped server's static configuration - the wasted-GPU condition
        // does not exist until a model is actually loaded.
        if (!await IsServerRespondingAsync(chat.Port, ct))
            return null;

        if (!chat.TryGetGpuPlacement(out var placement, out _))
            return null;

        var resolvedExe = ResolveExecutable(chat.ExecutablePath ?? string.Empty);
        var installedBuildIsCpu = IsCpuOnlyBuild(resolvedExe);

        if (!ShouldAdviseGpuInference(hasRealGpu, installedBuildIsCpu, placement))
            return null;

        var reason = installedBuildIsCpu
            ? "the installed llama-server is a CPU-only build"
            : "the chat server is explicitly set to CPU placement";
        return BuildCheck(
            "gpu-inference",
            "GPU inference",
            DoctorCheckStatus.Warning,
            $"GPU present but {reason}",
            $"{profile.GpuName ?? "A GPU"} was detected, but {reason}. Install a GPU build in Services and choose Auto, All, or an exact layer count if you want accelerated inference. Effective placement remains Unknown until the running runtime reports it.",
            "Open Services",
            true,
            $"GPU: {profile.GpuName}\nInstalled build CPU-only: {installedBuildIsCpu}\nConfigured placement: {placement?.CanonicalValue ?? "Unknown"}\nEffective placement: Unknown until /props evidence is available",
            "Runtime");
    }

    /// <summary>
    /// True when no GPU backend runtime sits next to the executable (r14 1.4):
    /// CPU builds ship only ggml-cpu/ggml-base shared libraries, GPU builds add
    /// ggml-cuda/ggml-vulkan (and cudart for CUDA). An empty/unresolved path is
    /// treated as CPU so the advisory nudges toward a real GPU install.
    /// </summary>
    internal static bool IsCpuOnlyBuild(string executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
            return true;
        var dir = Path.GetDirectoryName(executablePath);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
            return true;
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileName(file);
                if (!IsSharedLibrary(name))
                    continue;

                var lower = name.ToLowerInvariant();
                if (lower.Contains("cuda") || lower.Contains("vulkan") || lower.Contains("cudart") || lower.Contains("hip") || lower.Contains("sycl"))
                    return false;
            }
            return true;
        }
        catch
        {
            return true;
        }

        static bool IsSharedLibrary(string name) =>
            name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".dylib", StringComparison.OrdinalIgnoreCase)
            || name.Contains(".so", StringComparison.OrdinalIgnoreCase);
    }

    private DoctorCheck CheckUntunedGgufModels()
    {
        var models = LocalAiAssetLocator.FindGgufModels(_settings.Settings.DataManagement.LocalAiAssetsRoot);
        if (models.Count == 0)
        {
            return BuildCheck(
                "llama-tune-profiles",
                "llama.cpp tuned profiles",
                DoctorCheckStatus.Info,
                "No local GGUF models found",
                "Add GGUF models before tuning launch profiles.",
                "Open Benchmarks",
                true,
                "No GGUF files found under the AI assets root.",
                "Runtime");
        }

        var untuned = models.Where(model => FindTuneProfile(model) is null).ToList();
        if (untuned.Count == 0)
        {
            return BuildCheck(
                "llama-tune-profiles",
                "llama.cpp tuned profiles",
                DoctorCheckStatus.Ready,
                "All local GGUF models have tuned profiles",
                $"{models.Count} model(s) have matching saved tune profiles.",
                "Open Services",
                true,
                string.Join('\n', models),
                "Runtime");
        }

        return BuildCheck(
            "llama-tune-profiles",
            "llama.cpp tuned profiles",
            DoctorCheckStatus.Warning,
            $"{untuned.Count} GGUF model(s) need tuning",
            "Run Services auto-tune for each model before benchmarking or chatting.",
            "Open Services",
            true,
            string.Join('\n', untuned),
            "Runtime");
    }

    private const int LargeContextSizeThreshold = 16384;

    /// <summary>
    /// Large KV caches spill out of VRAM and make prompt processing crawl (r9
    /// 01-send-path-latency.md 1.5). Advisory only, no auto-tuning or
    /// clamping: the value may have been chosen deliberately.
    /// </summary>
    private List<DoctorCheck> CheckOversizedContextAdvisories()
    {
        return _settings.Settings.ManagedServers
            .Where(server => server.ContextSize > LargeContextSizeThreshold)
            .Select(server => BuildCheck(
                $"oversized-context-{server.Id}",
                $"{server.Name} context size",
                DoctorCheckStatus.Info,
                $"Large context configured ({server.ContextSize:N0})",
                $"{server.Name} is configured with ContextSize {server.ContextSize:N0}, above {LargeContextSizeThreshold:N0}. Large KV caches can spill out of VRAM and slow prompt processing and increase memory use.",
                "Open Services",
                true,
                $"ContextSize: {server.ContextSize}",
                "Runtime"))
            .ToList();
    }

    /// <summary>
    /// r27 03-drafting-and-proof.md 3.7: a server configured with a
    /// <c>draft-*</c> speculative type but no draft model path, or a draft path
    /// that no longer exists on disk. Both are configurations that will fail at
    /// start, and Doctor's job is to say so before the user finds out by
    /// starting. Only appears when there is something to report.
    /// </summary>
    private List<DoctorCheck> CheckDraftModelAdvisories()
    {
        var checks = new List<DoctorCheck>();
        foreach (var server in _settings.Settings.ManagedServers)
        {
            var speculative = server.Speculative;
            if (speculative is not { RequiresDraftModel: true })
                continue;

            var path = speculative.DraftModelPath?.Trim() ?? string.Empty;
            var types = string.Join(", ", speculative.Types);

            if (path.Length == 0)
            {
                checks.Add(BuildCheck(
                    $"draft-model-{server.Id}",
                    $"{server.Name} draft model",
                    DoctorCheckStatus.Warning,
                    "Speculative decoding needs a draft model",
                    $"{server.Name} is set to {types}, which drafts from a second model file, but no draft model is selected. The server will refuse to start.",
                    "Open Services",
                    true,
                    $"Speculative types: {types}; draft model path: (empty)",
                    "Runtime"));
                continue;
            }

            if (!File.Exists(path))
            {
                checks.Add(BuildCheck(
                    $"draft-model-{server.Id}",
                    $"{server.Name} draft model",
                    DoctorCheckStatus.Warning,
                    "Draft model file is missing",
                    $"{server.Name} is set to {types} with a draft model at '{path}', which is not on disk. The server will refuse to start.",
                    "Open Services",
                    true,
                    $"Speculative types: {types}; draft model path: {path}",
                    "Runtime"));
            }
        }

        return checks;
    }
}
