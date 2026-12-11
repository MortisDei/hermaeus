using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Hermaeus.Services.ProcessManagement;

namespace Hermaeus.Services;

/// <summary>Combines bounded GGUF facts with executable and live /props evidence.</summary>
public sealed partial class LocalModelCapabilityService
{
    private static readonly SemaphoreSlim CapabilityCacheWriteGate = new(1, 1);
    /// <summary>
    /// Capability ids for the R32 launch contract. The list is deliberately
    /// fixed and bounded so a runtime cannot create an unreviewed setting by
    /// printing an arbitrary help token.
    /// </summary>
    public static IReadOnlyList<string> LaunchCapabilityIds { get; } =
    [
        "runtime.gpu-placement.cpu",
        "runtime.gpu-placement.auto",
        "runtime.gpu-placement.all",
        "runtime.gpu-placement.exact",
        "runtime.fit",
        "runtime.fit.target",
        "runtime.fit.minimum-context",
        "runtime.fit.report.effective",
        "runtime.device.list",
        "runtime.placement.device",
        "runtime.placement.split",
        "runtime.placement.split.none",
        "runtime.placement.split.layer",
        "runtime.placement.split.row",
        "runtime.placement.split.tensor",
        "runtime.placement.tensor-split",
        "runtime.placement.main-gpu",
        "runtime.kv-offload",
        "runtime.cache.host-ram",
        "runtime.context.checkpoints",
        "runtime.context.checkpoint-min-step",
        "runtime.kv-unified",
        "runtime.kv-unified-per-slot",
        "runtime.cache.idle-slots",
        "runtime.cache.slot-save"
    ];

    private readonly ISettingsService _settings;
    private readonly IRuntimeLogService _logs;
    private readonly IActivityRecorder? _activity;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public LocalModelCapabilityService(ISettingsService settings, IRuntimeLogService logs, IActivityRecorder? activity = null)
    {
        _settings = settings;
        _logs = logs;
        _activity = activity;
    }

    public static LlamaRuntimeCapabilityFacts ParseHelp(string? help)
    {
        if (string.IsNullOrWhiteSpace(help))
            return new(false, false, false, false, false, false, null, [], [], false, false, false);

        return new(
            true,
            help.Contains("--spec-type", StringComparison.Ordinal) && help.Contains("draft-mtp", StringComparison.OrdinalIgnoreCase),
            help.Contains("--reasoning-format", StringComparison.Ordinal),
            help.Contains("--reasoning", StringComparison.Ordinal) && !help.Contains("--no-reasoning", StringComparison.Ordinal),
            help.Contains("--reasoning-preserve", StringComparison.Ordinal) && help.Contains("--no-reasoning-preserve", StringComparison.Ordinal),
            false,
            null,
            [],
            ParseSpeculativeTypes(help),
            help.Contains("--threads-batch", StringComparison.Ordinal),
            // Backend sampling has no stable, installed-runtime contract in
            // this r30 environment. Do not infer it from generic sampler flags.
            false,
            help.Contains("--perf", StringComparison.Ordinal),
            SupportedKvCacheTypes: ParseKvCacheTypes(help),
            SupportsFlashAttention: help.Contains("--flash-attn", StringComparison.Ordinal),
            SupportsCpuMoePlacement: help.Contains("--cpu-moe", StringComparison.Ordinal)
                && help.Contains("--n-cpu-moe", StringComparison.Ordinal),
            SupportsSpeculativeNMax: help.Contains("--spec-draft-n-max", StringComparison.Ordinal),
            SupportsSpeculativeNMin: help.Contains("--spec-draft-n-min", StringComparison.Ordinal),
            SupportsSpeculativePMin: help.Contains("--spec-draft-p-min", StringComparison.Ordinal),
            SupportsSpeculativeDraftGpuLayers: help.Contains("--spec-draft-ngl", StringComparison.Ordinal)
                || help.Contains("--gpu-layers-draft", StringComparison.Ordinal)
                || help.Contains("-ngld", StringComparison.Ordinal),
            SupportsLoadMode: help.Contains("--load-mode", StringComparison.Ordinal),
            SupportsCorsOrigins: help.Contains("--cors-origins", StringComparison.Ordinal),
            LaunchCapabilities: ParseLaunchCapabilities(help),
            VersionOrHelpText: help);
    }

    /// <summary>
    /// Parses only the reviewed R32 launch capabilities from an authoritative
    /// help response. Exact option matching prevents --fit-target from
    /// accidentally proving --fit, and --n-gpu-layers-draft from proving the
    /// main placement option.
    /// </summary>
    public static IReadOnlyDictionary<string, CapabilityEvidence> ParseLaunchCapabilities(string? help)
    {
        var result = new Dictionary<string, CapabilityEvidence>(StringComparer.Ordinal);
        var placement = HelpOptionWindow(help, "--n-gpu-layers");
        var exact = HasPhrase(placement, "exact number");
        var automatic = exact && HasWord(placement, "auto");
        var all = exact && HasWord(placement, "all");
        AddPlacement("runtime.gpu-placement.cpu", exact,
            "The runtime advertises an exact numeric layer count; zero is the explicit CPU form, subject to effective-placement observation.");
        AddPlacement("runtime.gpu-placement.exact", exact,
            "The runtime advertises an exact numeric GPU-layer count.");
        AddPlacement("runtime.gpu-placement.auto", automatic,
            "The runtime advertises automatic GPU-layer placement.");
        AddPlacement("runtime.gpu-placement.all", all,
            "The runtime advertises all-layer GPU placement.");

        AddFlag("runtime.fit", "--fit", "The runtime advertises explicit fit on/off ownership.");
        AddFlag("runtime.fit.target", "--fit-target", "The runtime advertises a per-device fit target.");
        AddFlag("runtime.fit.minimum-context", "--fit-ctx", "The runtime advertises a minimum context bound for fit.");
        AddUnknown("runtime.fit.report.effective",
            "Help can advertise fit, but cannot prove that effective fit changes are reported.");
        AddFlag("runtime.device.list", "--list-devices", "The runtime advertises device enumeration.");
        AddFlag("runtime.placement.device", "--device", "The runtime advertises an explicit offload device list.");

        var split = HelpOptionWindow(help, "--split-mode");
        AddFlag("runtime.placement.split", "--split-mode", "The runtime advertises explicit split-mode selection.");
        AddPhrase("runtime.placement.split.none", split, "none",
            "The runtime advertises no split across devices.");
        AddPhrase("runtime.placement.split.layer", split, "layer",
            "The runtime advertises layer splitting across devices.");
        AddPhrase("runtime.placement.split.row", split, "row",
            "The runtime advertises row splitting across devices.");
        AddPhrase("runtime.placement.split.tensor", split, "tensor",
            "The runtime advertises tensor splitting across devices; upstream marks this experimental.");
        AddFlag("runtime.placement.tensor-split", "--tensor-split", "The runtime advertises explicit tensor proportions.");
        AddFlag("runtime.placement.main-gpu", "--main-gpu", "The runtime advertises a main-device index.");
        AddFlag("runtime.kv-offload", "--kv-offload", "The runtime advertises explicit KV offload control.");
        AddFlag("runtime.cache.host-ram", "--cache-ram", "The runtime advertises a bounded host prompt-cache RAM control.");
        AddFlag("runtime.context.checkpoints", "--ctx-checkpoints", "The runtime advertises context checkpoint retention.", "--swa-checkpoints");
        AddFlag("runtime.context.checkpoint-min-step", "--checkpoint-min-step", "The runtime advertises checkpoint spacing control.");
        AddFlag("runtime.kv-unified", "--kv-unified", "The runtime advertises unified KV control.");
        AddFlag("runtime.kv-unified-per-slot", "--kv-unified-per-slot", "The runtime advertises a per-slot unified KV context limit.");
        AddFlag("runtime.cache.idle-slots", "--cache-idle-slots", "The runtime advertises idle-slot prompt-cache control.");
        AddFlag("runtime.cache.slot-save", "--slot-save-path", "The runtime advertises persistent slot-cache output.");

        return result;

        void AddFlag(string id, string option, string detail, params string[] aliases)
        {
            var supported = HasOption(help, option) || aliases.Any(alias => HasOption(help, alias));
            result[id] = HelpEvidence(help, supported, option, detail);
        }

        void AddPhrase(string id, string section, string phrase, string detail) =>
            result[id] = HelpEvidence(help, !string.IsNullOrWhiteSpace(help) && HasWord(section, phrase), "--split-mode", detail);

        void AddPlacement(string id, bool supported, string detail) =>
            result[id] = HelpEvidence(help, supported, "--n-gpu-layers", detail);

        void AddUnknown(string id, string detail) =>
            result[id] = string.IsNullOrWhiteSpace(help)
                ? Unknown("runtime-help-unknown", "A successful runtime help probe is required.")
                : Unknown("runtime-effective-placement-unobserved", detail);
    }

    /// <summary>
    /// Reads only the type names printed in the <c>--spec-type</c> section. It
    /// intentionally does not carry a permanent upstream list: unknown names
    /// remain visible as runtime facts but are not made configurable until
    /// Hermaeus has complete semantics for them.
    /// </summary>
    public static IReadOnlyList<string> ParseSpeculativeTypes(string help)
    {
        if (string.IsNullOrWhiteSpace(help)) return [];

        var start = help.IndexOf("--spec-type", StringComparison.Ordinal);
        if (start < 0) return [];

        var section = help[start..Math.Min(help.Length, start + 1800)];
        var nextOption = Regex.Match(section[1..], @"\r?\n\s*-{1,2}[A-Za-z][\w-]*\b");
        if (nextOption.Success)
            section = section[..(nextOption.Index + 1)];

        var types = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in Regex.Matches(section, @"\b[a-z][a-z0-9]*(?:-[a-z0-9]+)+\b", RegexOptions.IgnoreCase))
        {
            var value = match.Value.ToLowerInvariant();
            if (!string.Equals(value, "spec-type", StringComparison.Ordinal))
                types.Add(value);
        }

        // Current upstream names without a separator still occur in some help
        // renderings. They are facts, not a promise that Hermaeus configures
        // them.
        foreach (var name in new[] { "eagle3", "dspark", "dflash" })
            if (Regex.IsMatch(section, $@"\b{Regex.Escape(name)}\b", RegexOptions.IgnoreCase))
                types.Add(name);

        return types.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static IReadOnlyList<string> ParseKvCacheTypes(string help)
    {
        if (string.IsNullOrWhiteSpace(help)) return [];
        var start = help.IndexOf("--cache-type-k", StringComparison.Ordinal);
        if (start < 0) return [];
        var section = help[start..Math.Min(help.Length, start + 1400)];
        var known = new[] { "f32", "f16", "bf16", "q8_0", "q5_0", "q5_1", "q4_0", "q4_1", "iq4_nl" };
        return known.Where(type => Regex.IsMatch(section, $@"\b{Regex.Escape(type)}\b", RegexOptions.IgnoreCase)).ToArray();
    }

    public static async Task<LlamaRuntimeCapabilityFacts> ProbeRuntimeAsync(string executablePath, CancellationToken ct = default) =>
        ParseHelp(await ReadHelpAsync(executablePath, ct));

    public static LlamaRuntimeCapabilityFacts ParseProps(string? propsJson, LlamaRuntimeCapabilityFacts facts)
    {
        if (string.IsNullOrWhiteSpace(propsJson))
            return facts;

        try
        {
            using var document = JsonDocument.Parse(propsJson);
            var root = document.RootElement;
            bool? preserve = null;
            if (root.TryGetProperty("chat_template_caps", out var caps)
                && caps.ValueKind == JsonValueKind.Object
                && caps.TryGetProperty("supports_preserve_reasoning", out var preserveElement)
                && (preserveElement.ValueKind is JsonValueKind.True or JsonValueKind.False))
            {
                preserve = preserveElement.GetBoolean();
            }

            var modalities = new List<string>();
            if (root.TryGetProperty("modalities", out var modalityElement))
            {
                if (modalityElement.ValueKind == JsonValueKind.Array)
                    modalities.AddRange(modalityElement.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).Take(16));
                else if (modalityElement.ValueKind == JsonValueKind.String)
                    modalities.Add(modalityElement.GetString()!);
            }

            var modelSpecificMtp = HasPositiveDraftCount(root)
                || HasCapability(root, "speculative.draft.mtp");

            var launchCapabilities = NormalizeLaunchCapabilities(facts.LaunchCapabilities);
            var effectiveFields = ParseEffectivePlacementFields(root);
            launchCapabilities["runtime.fit.report.effective"] = effectiveFields.Count == 0
                ? Unknown("runtime-effective-placement-unobserved",
                    "The running server /props response did not expose effective fit or placement fields.")
                : Available("runtime-effective-placement",
                    $"The running server /props response exposed bounded effective field(s): {string.Join(", ", effectiveFields)}.");

            return facts with
            {
                PropsProbeSucceeded = true,
                SupportsPreserveReasoningTemplate = preserve,
                Modalities = modalities,
                ModelSpecificMtpConfirmed = modelSpecificMtp,
                LaunchCapabilities = launchCapabilities
            };
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return facts with { PropsProbeSucceeded = false, SupportsPreserveReasoningTemplate = null, Modalities = [] };
        }
    }

    public static LocalModelCapabilities Combine(string modelPath, GgufModelInfo? gguf, LlamaRuntimeCapabilityFacts runtime)
    {
        var runtimeIdentity = RuntimeIdentityFactory.Unknown("llama.cpp");
        var modelIdentity = RuntimeIdentityFactory.CreateModelIdentity(modelPath, gguf);
        return Combine(modelPath, gguf, runtime, runtimeIdentity, modelIdentity, DateTime.UtcNow);
    }

    public static LocalModelCapabilities Combine(
        string modelPath,
        GgufModelInfo? gguf,
        LlamaRuntimeCapabilityFacts runtime,
        RuntimeIdentityV2 runtimeIdentity,
        ModelIdentityV2 modelIdentity,
        DateTime observedAtUtc)
    {
        var mtp = runtime.ModelSpecificMtpConfirmed
            ? Available("runtime-model-mtp-confirmed", "The selected model/runtime pair reported direct MTP drafting evidence.")
            : gguf?.NextnPredictLayers > 0
            ? runtime.HelpProbeSucceeded
                ? runtime.SupportsDraftMtp
                    ? Unknown("model-mtp-engagement-unknown", "NextN metadata and generic draft-mtp support do not prove that this model/runtime pair engages MTP.")
                    : Unavailable("runtime-no-draft-mtp", "The selected llama-server does not advertise draft-mtp.")
                : Unknown("runtime-help-unknown", "A successful llama-server help probe is required.")
            : Unknown("gguf-nextn-unknown", "The GGUF does not provide positive NextN metadata.");

        var reasoning = runtime.HelpProbeSucceeded
            ? runtime.SupportsReasoningFormat
                ? Available("runtime-reasoning-format", "llama-server advertises a separate reasoning format.")
                : Unavailable("runtime-no-reasoning-format", "The selected llama-server does not advertise a separate reasoning format.")
            : Unknown("runtime-help-unknown", "A successful llama-server help probe is required.");

        var preserve = runtime.HelpProbeSucceeded && !runtime.SupportsReasoningPreserve
            ? Unavailable("runtime-no-reasoning-preserve", "The selected llama-server does not advertise paired reasoning-preserve flags.")
            : runtime.SupportsPreserveReasoningTemplate is true
                ? Available("runtime-props-preserve-reasoning", "The matching llama-server /props result reports supports_preserve_reasoning=true.")
                : Unknown("template-capability-unknown", "A healthy llama-server /props probe has not confirmed reasoning preservation.");

        var vision = runtime.PropsProbeSucceeded
            ? runtime.Modalities.Any(m => m.Contains("vision", StringComparison.OrdinalIgnoreCase) || m.Contains("image", StringComparison.OrdinalIgnoreCase))
                ? Available("runtime-props-modalities", "The running server reports image or vision modality support.")
                : Unknown("runtime-props-no-vision", "The running server did not report a vision modality.")
            : Unknown("runtime-props-unknown", "Vision capability is unknown until a managed server is healthy.");

        var promptThreads = runtime.HelpProbeSucceeded
            ? runtime.SupportsPromptThreads
                ? Available("runtime-threads-batch", "llama-server advertises separate prompt-processing threads.")
                : Unavailable("runtime-no-threads-batch", "The selected llama-server does not advertise --threads-batch.")
            : Unknown("runtime-help-unknown", "A successful llama-server help probe is required.");
        var backendSampling = runtime.HelpProbeSucceeded
            ? runtime.SupportsBackendSampling
                ? Available("runtime-backend-sampling", "llama-server advertises backend sampling.")
                : Unknown("runtime-backend-sampling-unverified", "No stable backend-sampling capability was established from the selected runtime.")
            : Unknown("runtime-help-unknown", "A successful llama-server help probe is required.");
        var perf = runtime.HelpProbeSucceeded
            ? runtime.SupportsPerformanceInstrumentation
                ? Available("runtime-perf", "llama-server advertises --perf diagnostics.")
                : Unknown("runtime-perf-unverified", "The selected runtime does not advertise a stable --perf diagnostic flag.")
            : Unknown("runtime-help-unknown", "A successful llama-server help probe is required.");
        var speculative = runtime.SpeculativeTypes
            .Select(type => new RuntimeSpeculativeCapability(type, ClassifyDrafter(type), IsConfigurableType(type)))
            .ToArray();

        var surface = new RuntimeCapabilitySurface(speculative, promptThreads, backendSampling, perf);
        var observations = BuildObservations(
            runtime, mtp, reasoning, preserve, vision, promptThreads, backendSampling, perf,
            runtimeIdentity, modelIdentity, observedAtUtc);
        return new(modelPath, mtp, reasoning, preserve, vision, observedAtUtc, surface, observations);
    }

    public async Task<LocalModelCapabilities> ProbeAsync(string modelPath, string executablePath, string? propsJson = null, CancellationToken ct = default)
        => (await ProbeWithDriftAsync(modelPath, executablePath, propsJson, ct)).Capabilities;

    public async Task<LocalModelCapabilityProbe> ProbeWithDriftAsync(string modelPath, string executablePath, string? propsJson = null, CancellationToken ct = default)
    {
        var cached = await TryGetCachedAsync(modelPath, executablePath, ct);
        var gguf = await Task.Run(() => GgufMetadataReader.TryRead(modelPath), ct);
        var help = await ReadHelpAsync(executablePath, ct, diagnostic =>
            _logs.Add(new RuntimeLogEntry(DateTime.UtcNow, RuntimeLogLevel.Warning, RuntimeLogCategory.Service, diagnostic)));
        if (help is null && string.IsNullOrWhiteSpace(propsJson) && cached is not null)
            return new LocalModelCapabilityProbe(cached, [],
                new CapabilityCacheWriteResult(CapabilityCachePath, CapabilityCacheWriteState.NotAttempted));

        var previous = await TryGetPreviousSnapshotAsync(modelPath, executablePath, ct);
        var runtime = ParseProps(propsJson, ParseHelp(help));
        var observedAtUtc = DateTime.UtcNow;
        var runtimeIdentity = await RuntimeIdentityFactory.CreateRuntimeIdentityAsync(executablePath, help, ct);
        var modelIdentity = RuntimeIdentityFactory.CreateModelIdentity(modelPath, gguf);
        var result = Combine(modelPath, gguf, runtime, runtimeIdentity, modelIdentity, observedAtUtc);
        var cachePath = CapabilityCachePath;
        CapabilityCacheWriteResult cacheWrite;
        try
        {
            await SaveCacheAsync(cachePath, modelPath, executablePath, result, ct, runtimeIdentity, modelIdentity);
            cacheWrite = new CapabilityCacheWriteResult(cachePath, CapabilityCacheWriteState.Succeeded);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logs.Add(new RuntimeLogEntry(DateTime.UtcNow, RuntimeLogLevel.Warning, RuntimeLogCategory.Service,
                $"Capability cache write failed at '{cachePath}': {ex.Message}"));
            cacheWrite = new CapabilityCacheWriteResult(cachePath, CapabilityCacheWriteState.Failed, ex.Message);
        }
        var drift = Compare(previous, result);
        if (drift.Count > 0)
        {
            _activity.RecordSafe(
                "services.capability-drift",
                modelPath,
                ActivityOutcome.Succeeded,
                "llama.cpp capabilities changed",
                string.Join(" ", drift.Select(change => change.Detail)));
        }
        return new LocalModelCapabilityProbe(result, drift, cacheWrite);
    }

    public async Task<LocalModelCapabilities?> TryGetCachedAsync(string modelPath, string executablePath, CancellationToken ct = default)
    {
        var cachePath = CapabilityCachePath;
        if (!File.Exists(cachePath)) return null;
        try
        {
            await using var stream = OpenSharedRead(cachePath);
            var entries = await JsonSerializer.DeserializeAsync<List<CapabilityCacheEntry>>(stream, JsonOptions, ct) ?? [];
            var identity = Identity(modelPath, executablePath);
            var runtimeIdentity = await RuntimeIdentityFactory.CreateRuntimeIdentityAsync(executablePath, null, ct);
            var modelIdentity = RuntimeIdentityFactory.CreateModelIdentity(modelPath, GgufMetadataReader.TryRead(modelPath));
            return entries.LastOrDefault(e =>
                e.RuntimeIdentity is not null && e.ModelIdentity is not null
                    ? e.RuntimeIdentity.IdentifiesSameRuntime(runtimeIdentity)
                        && string.Equals(e.ModelIdentity.StableId, modelIdentity.StableId, StringComparison.Ordinal)
                    : ModelPathSafety.AreSameLocalPath(e.ModelPath, identity.ModelPath)
                        && e.ModelSize == identity.ModelSize
                        && e.ModelMtime == identity.ModelMtime
                        && ModelPathSafety.AreSameLocalPath(e.ExecutablePath, identity.ExecutablePath)
                        && e.ExecutableSize == identity.ExecutableSize
                        && e.ExecutableMtime == identity.ExecutableMtime)?.Capabilities;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private async Task<LocalModelCapabilities?> TryGetPreviousSnapshotAsync(string modelPath, string executablePath, CancellationToken ct)
    {
        var cachePath = CapabilityCachePath;
        if (!File.Exists(cachePath)) return null;
        try
        {
            await using var stream = OpenSharedRead(cachePath);
            var entries = await JsonSerializer.DeserializeAsync<List<CapabilityCacheEntry>>(stream, JsonOptions, ct) ?? [];
            return entries
                .Where(entry => ModelPathSafety.AreSameLocalPath(entry.ModelPath, modelPath))
                .OrderByDescending(entry => entry.Capabilities.ProbedAtUtc)
                .Select(entry => entry.Capabilities)
                .FirstOrDefault();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task<string?> ReadHelpAsync(string configuredPath, CancellationToken ct,
        Action<string>? cleanupDiagnostic = null)
    {
        var resolution = ExecutableResolver.Resolve(configuredPath, "llama-server");
        if (!resolution.Success || string.IsNullOrWhiteSpace(resolution.Path))
            return null;

        return await RunHelpCommandAsync(resolution.Path, ["--help"], ct, cleanupDiagnostic: cleanupDiagnostic);
    }

    internal static async Task<string?> RunHelpCommandAsync(string executable, IReadOnlyList<string> arguments,
        CancellationToken ct, TimeSpan? timeoutBudget = null, Action<string>? cleanupDiagnostic = null)
    {
        if (ct.IsCancellationRequested) return null;
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = executable, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            }
        };
        foreach (var argument in arguments) process.StartInfo.ArgumentList.Add(argument);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(timeoutBudget ?? TimeSpan.FromSeconds(5));
        Task<(string Text, bool Truncated)>? stdout = null;
        Task<(string Text, bool Truncated)>? stderr = null;
        var started = false;
        try
        {
            if (!process.Start()) return null;
            started = true;
            stdout = ReadHelpOutputAsync(process.StandardOutput, timeout.Token);
            stderr = ReadHelpOutputAsync(process.StandardError, timeout.Token);
            await Task.WhenAll(stdout, stderr);
            await process.WaitForExitAsync(timeout.Token);
            // An incomplete help document must not become authoritative
            // positive/negative runtime capability evidence.
            return stdout.Result.Truncated || stderr.Result.Truncated ? null
                : stdout.Result.Text + Environment.NewLine + stderr.Result.Text;
        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException
            or System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            if (started)
            {
                timeout.Cancel();
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException)
                {
                    // No help evidence is returned unless the command and
                    // readers completed. Tree termination remains best effort.
                    ReportHelpCleanup($"Help probe tree termination could not be confirmed ({ex.GetType().Name}).", cleanupDiagnostic);
                }
                var cleanup = Task.WhenAll(new[] { stdout, stderr }.OfType<Task>().Append(process.WaitForExitAsync()));
                try { await cleanup.WaitAsync(TimeSpan.FromSeconds(2)); }
                catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or IOException)
                {
                    if (ex is not OperationCanceledException || !cleanup.IsCanceled)
                        ReportHelpCleanup($"Help probe root or output cleanup could not be confirmed ({ex.GetType().Name}).", cleanupDiagnostic);
                    _ = cleanup.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                }
            }
        }
    }

    private static void ReportHelpCleanup(string diagnostic, Action<string>? report)
    {
        try
        {
            if (report is not null)
                report(diagnostic);
            else
                Console.Error.WriteLine(diagnostic);
        }
        catch (Exception ex)
        {
            // A diagnostic owner must not interrupt root/reader cleanup.
            // Never forward its exception message, which may contain paths.
            try
            {
                Console.Error.WriteLine($"{diagnostic} Help probe diagnostic delivery failed ({ex.GetType().Name}).");
            }
            catch (Exception fallbackFailure) when (fallbackFailure is IOException or ObjectDisposedException)
            {
                System.Diagnostics.Trace.TraceWarning(
                    $"{diagnostic} Help probe diagnostic delivery failed ({fallbackFailure.GetType().Name}).");
            }
        }
    }
}
