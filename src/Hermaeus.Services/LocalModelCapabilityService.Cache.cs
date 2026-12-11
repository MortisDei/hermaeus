using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Hermaeus.Services.ProcessManagement;

namespace Hermaeus.Services;

public sealed partial class LocalModelCapabilityService
{
    private static async Task<(string Text, bool Truncated)> ReadHelpOutputAsync(StreamReader reader, CancellationToken ct)
    {
        const int limit = 128 * 1024;
        var output = new System.Text.StringBuilder();
        var buffer = new char[4096];
        var truncated = false;
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), ct)) > 0)
        {
            var keep = Math.Min(count, limit - output.Length);
            output.Append(buffer, 0, keep);
            truncated |= keep < count;
        }
        return (output.ToString(), truncated);
    }

    private async Task SaveCacheAsync(
        string cachePath,
        string modelPath,
        string executablePath,
        LocalModelCapabilities capabilities,
        CancellationToken ct,
        RuntimeIdentityV2? knownRuntimeIdentity = null,
        ModelIdentityV2? knownModelIdentity = null)
    {
        await CapabilityCacheWriteGate.WaitAsync(ct);
        try
        {
            var entries = new List<CapabilityCacheEntry>();
            if (File.Exists(cachePath))
                entries = await ReadCacheEntriesAsync(cachePath, ct);

            var identity = Identity(modelPath, executablePath);
            var runtimeIdentity = knownRuntimeIdentity
                ?? await RuntimeIdentityFactory.CreateRuntimeIdentityAsync(executablePath, null, ct);
            var modelIdentity = knownModelIdentity
                ?? RuntimeIdentityFactory.CreateModelIdentity(modelPath, GgufMetadataReader.TryRead(modelPath));
            entries.RemoveAll(e => e.RuntimeIdentity is not null && e.ModelIdentity is not null
                ? e.RuntimeIdentity.IdentifiesSameRuntime(runtimeIdentity)
                    && string.Equals(e.ModelIdentity.StableId, modelIdentity.StableId, StringComparison.Ordinal)
                : ModelPathSafety.AreSameLocalPath(e.ModelPath, identity.ModelPath)
                    && ModelPathSafety.AreSameLocalPath(e.ExecutablePath, identity.ExecutablePath));
            entries.Add(new CapabilityCacheEntry(
                identity.ModelPath, identity.ModelSize, identity.ModelMtime,
                identity.ExecutablePath, identity.ExecutableSize, identity.ExecutableMtime,
                capabilities, runtimeIdentity, modelIdentity, 2));
            await AtomicFile.WriteAllTextAsync(cachePath, JsonSerializer.Serialize(entries, JsonOptions), ct);
        }
        finally
        {
            CapabilityCacheWriteGate.Release();
        }
    }

    internal string CapabilityCachePath => Path.Combine(SettingsService.ResolveDataRoot(_settings.Settings), "capability-cache.json");

    private static FileStream OpenSharedRead(string path) => new(
        path,
        FileMode.Open,
        FileAccess.Read,
        FileShare.ReadWrite | FileShare.Delete,
        bufferSize: 4096,
        useAsync: true);

    private static async Task<List<CapabilityCacheEntry>> ReadCacheEntriesAsync(string cachePath, CancellationToken ct)
    {
        try
        {
            await using var stream = OpenSharedRead(cachePath);
            return await JsonSerializer.DeserializeAsync<List<CapabilityCacheEntry>>(stream, JsonOptions, ct) ?? [];
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static (string ModelPath, long ModelSize, DateTime ModelMtime, string ExecutablePath, long ExecutableSize, DateTime ExecutableMtime) Identity(string modelPath, string executablePath)
    {
        var model = new FileInfo(modelPath);
        var resolvedExecutable = ExecutableResolver.Resolve(executablePath, "llama-server").Path ?? executablePath;
        var executable = new FileInfo(resolvedExecutable);
        return (Path.GetFullPath(modelPath), model.Exists ? model.Length : 0, model.Exists ? model.LastWriteTimeUtc : DateTime.MinValue,
            Path.GetFullPath(resolvedExecutable), executable.Exists ? executable.Length : 0, executable.Exists ? executable.LastWriteTimeUtc : DateTime.MinValue);
    }

    private static CapabilityEvidence Available(string code, string detail) => new(CapabilityState.Available, code, detail);
    private static CapabilityEvidence Unavailable(string code, string detail) => new(CapabilityState.Unavailable, code, detail);
    private static CapabilityEvidence Unknown(string code, string detail) => new(CapabilityState.Unknown, code, detail);

    private static SpeculativeDrafterKind ClassifyDrafter(string type) =>
        type.StartsWith("ngram-", StringComparison.OrdinalIgnoreCase)
            ? SpeculativeDrafterKind.Self
            : string.Equals(type, "draft-mtp", StringComparison.OrdinalIgnoreCase)
                ? SpeculativeDrafterKind.EmbeddedMtp
                : type is not null && (string.Equals(type, "draft-simple", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(type, "draft-eagle3", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(type, "eagle3", StringComparison.OrdinalIgnoreCase))
                    ? SpeculativeDrafterKind.External
                    : SpeculativeDrafterKind.Unknown;

    private static bool IsConfigurableType(string type) =>
        type.StartsWith("ngram-", StringComparison.OrdinalIgnoreCase)
        || string.Equals(type, "draft-mtp", StringComparison.OrdinalIgnoreCase)
        || string.Equals(type, "draft-simple", StringComparison.OrdinalIgnoreCase)
        || string.Equals(type, "draft-eagle3", StringComparison.OrdinalIgnoreCase)
        || string.Equals(type, "eagle3", StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyList<RuntimeCapabilityObservation> BuildObservations(
        LlamaRuntimeCapabilityFacts runtime,
        CapabilityEvidence mtp,
        CapabilityEvidence reasoning,
        CapabilityEvidence preserve,
        CapabilityEvidence vision,
        CapabilityEvidence promptThreads,
        CapabilityEvidence backendSampling,
        CapabilityEvidence perf,
        RuntimeIdentityV2 runtimeIdentity,
        ModelIdentityV2 modelIdentity,
        DateTime observedAtUtc)
    {
        var result = new List<RuntimeCapabilityObservation>();
        Add("speculative.draft.mtp", mtp, modelIdentity);
        Add("reasoning.separate-output", reasoning, modelIdentity);
        Add("reasoning.preserve-template", preserve, modelIdentity);
        Add("modality.vision", vision, modelIdentity);
        Add("runtime.prompt-threads", promptThreads, null);
        Add("runtime.prompt-cache.reused-token-counter",
            Unknown("runtime-no-stable-reuse-counter",
                "No stable machine-readable reused-token counter schema is proven for this runtime."), null);
        Add("runtime.backend-sampling", backendSampling, null);
        Add("runtime.performance-metrics", perf, null);

        foreach (var type in runtime.SpeculativeTypes)
        {
            var id = CapabilityIdForSpeculativeType(type);
            if (string.Equals(id, "speculative.draft.mtp", StringComparison.Ordinal))
                continue;
            var evidence = Available("runtime-spec-type", $"The selected runtime advertises speculative type {type}.");
            Add(id, evidence, null, new Dictionary<string, string>(StringComparer.Ordinal) { ["runtime_type"] = type });
        }

        foreach (var type in runtime.SupportedKvCacheTypes ?? [])
        {
            var evidence = Available("runtime-kv-cache-type", $"The selected runtime advertises KV cache type {type}.");
            Add($"runtime.kv.type.{type.ToLowerInvariant()}", evidence, null,
                new Dictionary<string, string>(StringComparer.Ordinal) { ["cache_type"] = type });
        }

        var flash = runtime.HelpProbeSucceeded
            ? runtime.SupportsFlashAttention
                ? Available("runtime-flash-attention", "The selected runtime advertises --flash-attn.")
                : Unavailable("runtime-no-flash-attention", "The selected runtime help does not advertise --flash-attn.")
            : Unknown("runtime-help-unknown", "A successful runtime help probe is required.");
        Add("runtime.flash-attention", flash, null);

        var cpuMoe = runtime.HelpProbeSucceeded
            ? runtime.SupportsCpuMoePlacement
                ? Available("runtime-cpu-moe", "The selected runtime advertises CPU-MoE placement controls.")
                : Unavailable("runtime-no-cpu-moe", "The selected runtime help does not advertise CPU-MoE placement controls.")
            : Unknown("runtime-help-unknown", "A successful runtime help probe is required.");
        Add("runtime.moe.cpu-placement", cpuMoe, null);

        AddRuntimeFlag("runtime.speculative.parameter.n-max", runtime.SupportsSpeculativeNMax, "--spec-draft-n-max");
        AddRuntimeFlag("runtime.speculative.parameter.n-min", runtime.SupportsSpeculativeNMin, "--spec-draft-n-min");
        AddRuntimeFlag("runtime.speculative.parameter.p-min", runtime.SupportsSpeculativePMin, "--spec-draft-p-min");
        AddRuntimeFlag("runtime.speculative.parameter.draft-gpu-layers", runtime.SupportsSpeculativeDraftGpuLayers, "--spec-draft-ngl/-ngld");

        var launchCapabilities = NormalizeLaunchCapabilities(runtime.LaunchCapabilities);
        foreach (var capabilityId in LaunchCapabilityIds)
            Add(capabilityId, launchCapabilities[capabilityId], null);

        return result;

        void Add(string id, CapabilityEvidence evidence, ModelIdentityV2? observedModel, IReadOnlyDictionary<string, string>? parameters = null) =>
            result.Add(RuntimeCapabilityObservation.Create(
                id, evidence.State, evidence.EvidenceCode, evidence.Detail, runtimeIdentity,
                observedModel, parameters, observedAtUtc));

        void AddRuntimeFlag(string id, bool supported, string flag)
        {
            var evidence = runtime.HelpProbeSucceeded
                ? supported
                    ? Available("runtime-help-flag", $"The selected runtime advertises {flag}.")
                    : Unavailable("runtime-help-no-flag", $"The selected runtime help does not advertise {flag}.")
                : Unknown("runtime-help-unknown", "A successful runtime help probe is required.");
            Add(id, evidence, null, supported
                ? new Dictionary<string, string>(StringComparer.Ordinal) { ["flag"] = flag }
                : null);
        }
    }

    public static string CapabilityIdForSpeculativeType(string type)
    {
        var normalized = Regex.Replace(type.Trim().ToLowerInvariant(), "[^a-z0-9]+", ".").Trim('.');
        return normalized switch
        {
            "draft.simple" => "speculative.draft.simple",
            "draft.mtp" => "speculative.draft.mtp",
            "ngram.mod" => "speculative.ngram.mod",
            "eagle3" or "draft.eagle3" => "speculative.draft.eagle3",
            "draft.dflash" => "speculative.draft.dflash",
            "draft.dspark" => "speculative.draft.dspark",
            "dflash" => "speculative.draft.dflash",
            _ => $"speculative.observed.{normalized}"
        };
    }

    private static bool HasPositiveDraftCount(JsonElement root)
    {
        if (TryPositiveNumber(root, "draft_n") || TryPositiveNumber(root, "draft_tokens"))
            return true;
        return root.TryGetProperty("speculative", out var speculative)
            && speculative.ValueKind == JsonValueKind.Object
            && (TryPositiveNumber(speculative, "draft_n") || TryPositiveNumber(speculative, "draft_tokens"));
    }

    private static bool TryPositiveNumber(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetDouble(out var number)
        && number > 0;

    private static bool HasCapability(JsonElement root, string capabilityId) =>
        root.TryGetProperty("capabilities", out var capabilities)
        && capabilities.ValueKind == JsonValueKind.Array
        && capabilities.EnumerateArray().Any(item =>
            item.ValueKind == JsonValueKind.String
            && string.Equals(item.GetString(), capabilityId, StringComparison.OrdinalIgnoreCase));

    public static IReadOnlyList<CapabilityDrift> Compare(LocalModelCapabilities? previous, LocalModelCapabilities current)
    {
        if (previous is null) return [];

        var drift = new List<CapabilityDrift>();
        CompareEvidence("embedded MTP", previous.EmbeddedMtp, current.EmbeddedMtp, drift);
        CompareEvidence("reasoning output", previous.ReasoningOutput, current.ReasoningOutput, drift);
        CompareEvidence("reasoning preservation", previous.ReasoningPreservation, current.ReasoningPreservation, drift);
        CompareEvidence("vision", previous.Vision, current.Vision, drift);
        CompareEvidence("prompt-processing threads", previous.RuntimeSurface?.PromptThreads, current.RuntimeSurface?.PromptThreads, drift);
        CompareEvidence("performance diagnostics", previous.RuntimeSurface?.PerformanceInstrumentation, current.RuntimeSurface?.PerformanceInstrumentation, drift);

        var before = previous.RuntimeSurface?.Speculative.Select(item => item.Type).ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];
        var after = current.RuntimeSurface?.Speculative.Select(item => item.Type).ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];
        foreach (var added in after.Except(before, StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
            drift.Add(new CapabilityDrift("speculative", $"llama-server now advertises speculative type {added}."));
        foreach (var removed in before.Except(after, StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
            drift.Add(new CapabilityDrift("speculative", $"llama-server no longer advertises speculative type {removed}.", true));

        foreach (var capabilityId in LaunchCapabilityIds)
        {
            var previousObservation = previous.Observations?.LastOrDefault(item =>
                string.Equals(item.CapabilityId, capabilityId, StringComparison.Ordinal));
            var currentObservation = current.Observations?.LastOrDefault(item =>
                string.Equals(item.CapabilityId, capabilityId, StringComparison.Ordinal));
            if (previousObservation is null || currentObservation is null
                || previousObservation.State == currentObservation.State)
                continue;

            drift.Add(new CapabilityDrift(
                capabilityId,
                $"{capabilityId} changed from {previousObservation.State} to {currentObservation.State}.",
                previousObservation.State == CapabilityState.Available
                    && currentObservation.State != CapabilityState.Available));
        }

        return drift;
    }

    private static void CompareEvidence(string name, CapabilityEvidence? previous, CapabilityEvidence? current, ICollection<CapabilityDrift> drift)
    {
        if (previous is null || current is null || previous.State == current.State)
            return;
        drift.Add(new CapabilityDrift(name, $"{name} changed from {previous.State} to {current.State}.", previous.State == CapabilityState.Available && current.State != CapabilityState.Available));
    }

    private static CapabilityEvidence HelpEvidence(string? help, bool supported, string option, string detail) =>
        string.IsNullOrWhiteSpace(help)
            ? Unknown("runtime-help-unknown", "A successful runtime help probe is required.")
            : supported
                ? Available("runtime-help-flag", $"{detail} ({option}).")
                : Unavailable("runtime-help-no-flag", $"The selected runtime help does not advertise {option}.");

    private static Dictionary<string, CapabilityEvidence> NormalizeLaunchCapabilities(
        IReadOnlyDictionary<string, CapabilityEvidence>? capabilities)
    {
        var normalized = new Dictionary<string, CapabilityEvidence>(StringComparer.Ordinal);
        foreach (var capabilityId in LaunchCapabilityIds)
        {
            normalized[capabilityId] = capabilities is not null && capabilities.TryGetValue(capabilityId, out var evidence)
                ? evidence
                : Unknown("runtime-capability-unknown", "No bounded evidence was supplied for this launch capability.");
        }

        return normalized;
    }

    private static bool HasOption(string? help, string option) =>
        !string.IsNullOrWhiteSpace(help)
        && Regex.IsMatch(help, $@"(?<![A-Za-z0-9_-]){Regex.Escape(option)}(?![A-Za-z0-9_-])", RegexOptions.CultureInvariant);

    private static string HelpOptionWindow(string? help, string option)
    {
        if (string.IsNullOrWhiteSpace(help) || !HasOption(help, option))
            return string.Empty;

        var match = Regex.Match(help, $@"(?<![A-Za-z0-9_-]){Regex.Escape(option)}(?![A-Za-z0-9_-])", RegexOptions.CultureInvariant);
        return help[match.Index..Math.Min(help.Length, match.Index + 640)];
    }

    private static bool HasPhrase(string text, string phrase)
    {
        var words = phrase.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Regex.Escape);
        var pattern = $@"(?<![A-Za-z0-9_-]){string.Join(@"\s+", words)}(?![A-Za-z0-9_-])";
        return Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static bool HasWord(string text, string word) =>
        Regex.IsMatch(text, $@"(?<![A-Za-z0-9_-])['`]?{Regex.Escape(word)}['`]?(?![A-Za-z0-9_-])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static IReadOnlyList<string> ParseEffectivePlacementFields(JsonElement root)
    {
        var knownFields = new[] { "n_gpu_layers", "gpu_layers", "split_mode", "tensor_split", "main_gpu", "fit", "fit_target", "fit_ctx" };
        return knownFields.Where(field => root.TryGetProperty(field, out var value)
            && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined or JsonValueKind.Object)).ToArray();
    }

    private sealed record CapabilityCacheEntry(
        string ModelPath,
        long ModelSize,
        DateTime ModelMtime,
        string ExecutablePath,
        long ExecutableSize,
        DateTime ExecutableMtime,
        LocalModelCapabilities Capabilities,
        RuntimeIdentityV2? RuntimeIdentity = null,
        ModelIdentityV2? ModelIdentity = null,
        int SchemaVersion = 1);
}
