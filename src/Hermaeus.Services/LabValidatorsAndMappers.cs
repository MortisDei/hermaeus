using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Hermaeus.Services.ProcessManagement;

namespace Hermaeus.Services;

public static class LabDefinitionValidator
{
    public const int MaximumCandidates = 16;
    public const int MaximumRepetitions = 20;

    public static void Validate(LabExperimentDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (definition.SchemaVersion != 1 || definition.ProtocolVersion < 1 || definition.Revision < 1)
            throw new InvalidOperationException("Lab definition versions must be positive and schema version must be 1.");
        RequireId(definition.Id, "definition");
        RequireId(definition.ProtocolId, "protocol");
        RequireId(definition.TargetServerId, "target server");
        if (string.IsNullOrWhiteSpace(definition.Name) || definition.Name.Length > 128)
            throw new InvalidOperationException("Lab experiment name must contain 1 to 128 characters.");
        if (definition.ProfileFingerprint is null)
            throw new InvalidOperationException("An exact v2 profile fingerprint is required.");
        if (definition.Candidates.Count is < 1 or > MaximumCandidates)
            throw new InvalidOperationException($"Lab definitions require 1 to {MaximumCandidates} candidates.");
        if (definition.Repetitions is < 1 or > MaximumRepetitions)
            throw new InvalidOperationException($"Lab repetitions must be between 1 and {MaximumRepetitions}.");
        if (definition.WarmupRepetitions is < 0 or > 5)
            throw new InvalidOperationException("Lab warm-up repetitions must be between 0 and 5.");
        if (definition.TimeoutSeconds is < 1 or > 3600)
            throw new InvalidOperationException("Lab timeout must be between 1 and 3600 seconds.");
        ValidateConfiguration(definition.Baseline);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (!ids.Add(definition.Baseline.Id))
            throw new InvalidOperationException("Lab configuration ids must be unique.");
        foreach (var candidate in definition.Candidates)
        {
            ValidateConfiguration(candidate);
            if (!ids.Add(candidate.Id))
                throw new InvalidOperationException("Lab configuration ids must be unique.");
        }
        if (ids.Any(id => !definition.ConfigurationFingerprints.TryGetValue(id, out var fingerprint)
            || string.IsNullOrWhiteSpace(fingerprint)))
            throw new InvalidOperationException("Every Lab configuration requires a frozen v2 configuration fingerprint.");
        if (ids.Any(id => !definition.ConfigurationIdentities.TryGetValue(id, out var identity)
            || definition.ConfigurationFingerprints[id] != identity.StableId))
            throw new InvalidOperationException("Every Lab configuration requires its matching frozen v2 configuration identity.");
        if (definition.PromptHashes.Count > 64 || definition.RequiredMetrics.Count > 32
            || definition.StopConditions.Count > 16 || definition.RequestedCapabilityIds.Count > 32)
            throw new InvalidOperationException("Lab definition collections exceed their bounded limits.");
    }

    public static void ValidateConfiguration(LabConfiguration configuration, string? extraArguments = null)
    {
        RequireId(configuration.Id, "configuration");
        if (string.IsNullOrWhiteSpace(configuration.Label) || configuration.Label.Length > 96)
            throw new InvalidOperationException("Lab configuration labels must contain 1 to 96 characters.");
        if (configuration.ContextSize is < 128 or > 2_097_152)
            throw new InvalidOperationException("Lab context must be between 128 and 2,097,152 tokens.");
        if (configuration.GpuLayers < -1 || configuration.Threads < 0 || configuration.PromptThreads < 0
            || configuration.Slots is < 1 or > 64 || configuration.CpuMoeLayers < -1)
            throw new InvalidOperationException("Lab configuration contains an out-of-range runtime value.");
        if (configuration.SpeculativeTypes.Count > 4
            || configuration.SpeculativeNMax is < 0 or > 128
            || configuration.SpeculativeNMin is < 0 or > 128
            || configuration.SpeculativeNMin > configuration.SpeculativeNMax
            || configuration.SpeculativePMin is < 0 or > 1
            || configuration.SpeculativeDraftGpuLayers is < 0 or > 4096)
            throw new InvalidOperationException("Lab speculative configuration is outside the reviewed bounds.");
        if (configuration.PromptCacheMode is not ("default" or "enabled" or "disabled"))
            throw new InvalidOperationException("Lab prompt-cache mode must be default, enabled, or disabled.");
        var effectiveFlashAttention = EffectiveFlashAttention(configuration.FlashAttention, extraArguments);
        if (KvCacheMath.RequiresRuntimeAdvertisement(configuration.KvCacheTypeV)
            && !string.Equals(effectiveFlashAttention, "on", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                "Lab configurations with a quantized V cache require Flash Attention to be explicitly on.");
        if (!string.IsNullOrWhiteSpace(configuration.ExtraArgumentsSha256)
            && (configuration.ExtraArgumentsSha256.Length != 64
                || configuration.ExtraArgumentsSha256.Any(character => !Uri.IsHexDigit(character))))
            throw new InvalidOperationException("Lab extra-argument identity must be an opaque SHA256 value.");
    }

    public static bool IsExplicitFlashAttentionOn(string configuredFlashAttention, string extraArguments)
    {
        var overrideValue = FlashAttentionOverride(extraArguments);
        return string.Equals(configuredFlashAttention, "on", StringComparison.OrdinalIgnoreCase)
            && (overrideValue is null || string.Equals(overrideValue, "on", StringComparison.OrdinalIgnoreCase));
    }

    private static string EffectiveFlashAttention(string configuredFlashAttention, string? extraArguments) =>
        FlashAttentionOverride(extraArguments ?? string.Empty) ?? configuredFlashAttention;

    private static string? FlashAttentionOverride(string extraArguments)
    {
        var tokens = ExtraArgsParser.Split(extraArguments).ToArray();
        string? value = null;
        for (var index = 0; index < tokens.Length; index++)
        {
            var token = tokens[index];
            if (token.StartsWith("--flash-attn=", StringComparison.OrdinalIgnoreCase))
                value = token["--flash-attn=".Length..];
            else if (token.StartsWith("-fa=", StringComparison.OrdinalIgnoreCase))
                value = token["-fa=".Length..];
            else if (token.Equals("--flash-attn", StringComparison.OrdinalIgnoreCase)
                || token.Equals("-fa", StringComparison.OrdinalIgnoreCase))
                value = index + 1 < tokens.Length && !tokens[index + 1].StartsWith("-", StringComparison.Ordinal)
                    ? tokens[++index] : string.Empty;
        }

        return value;
    }

    public static void ValidateIsolationArguments(string extraArguments)
    {
        if (extraArguments.Length > 4096)
            throw new InvalidOperationException("Lab extra arguments exceed 4,096 characters.");
        var tokens = ExtraArgsParser.Split(extraArguments);
        if (tokens.Any(IsNetworkOverride))
            throw new InvalidOperationException("Lab extra arguments cannot override the isolated loopback host or temporary port.");
    }

    private static bool IsNetworkOverride(string value) =>
        value.Equals("--host", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("--host=", StringComparison.OrdinalIgnoreCase)
        || value.Equals("--port", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("--port=", StringComparison.OrdinalIgnoreCase)
        || value.Equals("--listen", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("--listen=", StringComparison.OrdinalIgnoreCase);

    private static void RequireId(string value, string label)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 128
            || value.Any(character => !char.IsLetterOrDigit(character) && character is not '-' and not '_' and not '.'))
            throw new InvalidOperationException($"The Lab {label} id must be a safe opaque identifier.");
    }
}

public static class LabObservationValidator
{
    public static void Validate(LabObservation observation)
    {
        if (string.IsNullOrWhiteSpace(observation.Id) || string.IsNullOrWhiteSpace(observation.RunId)
            || string.IsNullOrWhiteSpace(observation.ConfigurationId) || string.IsNullOrWhiteSpace(observation.CaseId)
            || string.IsNullOrWhiteSpace(observation.MetricId) || string.IsNullOrWhiteSpace(observation.Unit)
            || string.IsNullOrWhiteSpace(observation.Source))
            throw new InvalidOperationException("Lab observations require ids, metric, unit, and source.");
        if (observation.Repetition < 0)
            throw new InvalidOperationException("Lab observation repetition cannot be negative.");
        if (observation.Value is double value && (double.IsNaN(value) || double.IsInfinity(value)))
            throw new InvalidOperationException("Lab observation values must be finite.");
        if (observation.Value.HasValue && !string.IsNullOrWhiteSpace(observation.MissingReason))
            throw new InvalidOperationException("A present Lab observation cannot also have a missing reason.");
        if (!observation.Value.HasValue && string.IsNullOrWhiteSpace(observation.MissingReason))
            throw new InvalidOperationException("A missing Lab observation requires a reason.");
        if (string.IsNullOrWhiteSpace(observation.RuntimeFingerprint)
            || string.IsNullOrWhiteSpace(observation.ModelFingerprint)
            || string.IsNullOrWhiteSpace(observation.HardwareFingerprint)
            || string.IsNullOrWhiteSpace(observation.ConfigurationFingerprint))
            throw new InvalidOperationException("Lab observations require all v2 fingerprint components.");
    }
}

public static class LabConfigurationMapper
{
    public static LabConfiguration FromServer(ServerConfig source, string id, string label) => new()
    {
        Id = id,
        Label = label,
        ContextSize = source.ContextSize,
        GpuLayers = source.GpuLayers,
        GpuPlacement = source.TryGetGpuPlacement(out var placement, out _) ? placement : null,
        Threads = source.Threads,
        PromptThreads = source.PromptThreads,
        Slots = source.Slots,
        KvCacheTypeK = EffectiveKv(source.KvCacheTypeK, source.KvCacheType),
        KvCacheTypeV = EffectiveKv(source.KvCacheTypeV, source.KvCacheType),
        FlashAttention = source.FlashAttention,
        CpuMoeLayers = source.CpuMoeLayers,
        SpeculativeTypes = source.Speculative?.Types.ToArray() ?? [],
        SpeculativeCompanionIdentity = CompanionIdentity(source.Speculative?.DraftModelPath),
        SpeculativeDraftGpuLayers = source.Speculative?.DraftGpuLayers,
        SpeculativeNMax = source.Speculative?.NMax,
        SpeculativeNMin = source.Speculative?.NMin,
        SpeculativePMin = source.Speculative?.PMin,
        PromptCacheMode = "enabled",
        ExtraArgumentsSha256 = string.IsNullOrWhiteSpace(source.ExtraArgs)
            ? string.Empty : LabCanonicalJson.Hash(source.ExtraArgs)
    };

    public static ServerConfig Apply(ServerConfig source, LabConfiguration configuration, int port) => new()
    {
        Id = source.Id,
        Name = $"Lab {source.Name}",
        ExecutablePath = source.ExecutablePath,
        ModelPath = source.ModelPath,
        Port = port,
        ContextSize = configuration.ContextSize,
        GpuLayers = configuration.GpuLayers,
        GpuPlacement = configuration.GpuPlacement,
        EnableRuntimePropertiesEndpoint = true,
        Threads = configuration.Threads,
        PromptThreads = configuration.PromptThreads,
        Slots = configuration.Slots,
        EmbeddingsMode = source.EmbeddingsMode,
        AutoStart = false,
        ExtraArgs = source.ExtraArgs,
        ReasoningPreserveSupported = source.ReasoningPreserveSupported,
        KvCacheType = configuration.KvCacheTypeK == configuration.KvCacheTypeV ? configuration.KvCacheTypeK : source.KvCacheType,
        KvCacheTypeK = configuration.KvCacheTypeK,
        KvCacheTypeV = configuration.KvCacheTypeV,
        PreserveReasoning = source.PreserveReasoning,
        FlashAttention = configuration.FlashAttention,
        ContextShift = source.ContextShift,
        MemoryLock = source.MemoryLock,
        NoMemoryMap = source.NoMemoryMap,
        CpuMoeLayers = configuration.CpuMoeLayers,
        Speculative = new SpeculativeDecodingConfig
        {
            Types = configuration.SpeculativeTypes.ToList(),
            DraftModelPath = configuration.SpeculativeTypes.Any(type => type.StartsWith("draft-", StringComparison.OrdinalIgnoreCase))
                ? source.Speculative?.DraftModelPath ?? string.Empty : string.Empty,
            DraftGpuLayers = configuration.SpeculativeDraftGpuLayers,
            NMax = configuration.SpeculativeNMax,
            NMin = configuration.SpeculativeNMin,
            PMin = configuration.SpeculativePMin
        },
        MmprojPath = source.MmprojPath,
        UseProjector = source.UseProjector
    };

    public static string Hash(ServerConfig source) =>
        LabCanonicalJson.Hash(LabCanonicalJson.Serialize(FromServer(source, "current", "Current")));

    public static IReadOnlyList<LabApplyChange> Differences(ServerConfig source, LabConfiguration proposed)
    {
        var current = FromServer(source, "current", "Current");
        var changes = new List<LabApplyChange>();
        Add(nameof(ServerConfig.ContextSize), current.ContextSize, proposed.ContextSize);
        Add(nameof(ServerConfig.GpuLayers), current.GpuLayers, proposed.GpuLayers);
        Add(nameof(ServerConfig.GpuPlacement), PlacementValue(current.GpuPlacement, current.GpuLayers),
            PlacementValue(proposed.GpuPlacement, proposed.GpuLayers));
        Add(nameof(ServerConfig.Threads), current.Threads, proposed.Threads);
        Add(nameof(ServerConfig.PromptThreads), current.PromptThreads, proposed.PromptThreads);
        Add(nameof(ServerConfig.Slots), current.Slots, proposed.Slots);
        Add(nameof(ServerConfig.KvCacheTypeK), current.KvCacheTypeK, proposed.KvCacheTypeK);
        Add(nameof(ServerConfig.KvCacheTypeV), current.KvCacheTypeV, proposed.KvCacheTypeV);
        Add(nameof(ServerConfig.FlashAttention), current.FlashAttention, proposed.FlashAttention);
        Add(nameof(ServerConfig.CpuMoeLayers), current.CpuMoeLayers, proposed.CpuMoeLayers);
        Add(nameof(SpeculativeDecodingConfig.Types), string.Join(',', current.SpeculativeTypes), string.Join(',', proposed.SpeculativeTypes));
        Add(nameof(SpeculativeDecodingConfig.DraftGpuLayers), current.SpeculativeDraftGpuLayers, proposed.SpeculativeDraftGpuLayers);
        Add(nameof(SpeculativeDecodingConfig.NMax), current.SpeculativeNMax, proposed.SpeculativeNMax);
        Add(nameof(SpeculativeDecodingConfig.NMin), current.SpeculativeNMin, proposed.SpeculativeNMin);
        Add(nameof(SpeculativeDecodingConfig.PMin), current.SpeculativePMin, proposed.SpeculativePMin);
        return changes;

        void Add<T>(string field, T before, T after)
        {
            if (EqualityComparer<T>.Default.Equals(before, after)) return;
            changes.Add(new LabApplyChange(field, Convert.ToString(before, CultureInfo.InvariantCulture) ?? string.Empty,
                Convert.ToString(after, CultureInfo.InvariantCulture) ?? string.Empty));
        }
    }

    public static void ApplyTo(ServerConfig target, LabConfiguration proposed)
    {
        target.ContextSize = proposed.ContextSize;
        target.GpuLayers = proposed.GpuLayers;
        target.GpuPlacement = ClonePlacement(proposed.GpuPlacement, proposed.GpuLayers);
        target.Threads = proposed.Threads;
        target.PromptThreads = proposed.PromptThreads;
        target.Slots = proposed.Slots;
        target.KvCacheTypeK = proposed.KvCacheTypeK;
        target.KvCacheTypeV = proposed.KvCacheTypeV;
        if (proposed.KvCacheTypeK == proposed.KvCacheTypeV)
            target.KvCacheType = proposed.KvCacheTypeK;
        target.FlashAttention = proposed.FlashAttention;
        target.CpuMoeLayers = proposed.CpuMoeLayers;
        target.Speculative ??= new SpeculativeDecodingConfig();
        target.Speculative.Types = proposed.SpeculativeTypes.ToList();
        target.Speculative.DraftGpuLayers = proposed.SpeculativeDraftGpuLayers;
        target.Speculative.NMax = proposed.SpeculativeNMax;
        target.Speculative.NMin = proposed.SpeculativeNMin;
        target.Speculative.PMin = proposed.SpeculativePMin;
    }

    private static string EffectiveKv(string specific, string shared) =>
        string.IsNullOrWhiteSpace(specific) ? shared : specific;

    private static string PlacementValue(GpuPlacementIntent? placement, int legacyGpuLayers)
    {
        if (placement is not null)
            return placement.CanonicalValue;
        return GpuPlacementIntent.TryFromLegacy(legacyGpuLayers, out var legacy, out _)
            ? legacy!.CanonicalValue : string.Empty;
    }

    private static GpuPlacementIntent? ClonePlacement(GpuPlacementIntent? placement, int legacyGpuLayers)
    {
        placement ??= GpuPlacementIntent.TryFromLegacy(legacyGpuLayers, out var legacy, out _)
            ? legacy : null;
        return placement is null ? null : new GpuPlacementIntent
        {
            SchemaVersion = placement.SchemaVersion,
            Kind = placement.Kind,
            ExactLayerCount = placement.ExactLayerCount
        };
    }

    private static string CompanionIdentity(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        return RuntimeIdentityFactory.CreateModelIdentity(path, GgufMetadataReader.TryRead(path)).StableId;
    }

}

public static class LabCorrectnessEvaluator
{
    public static LabOutputEvidence Capture(
        string configurationId,
        string caseId,
        int repetition,
        string text,
        IReadOnlyList<int>? tokenIds = null) =>
        new(configurationId, caseId, repetition, tokenIds?.Take(4096).ToArray(),
            LabCanonicalJson.Hash(text), text[..Math.Min(text.Length, 512)]);

    public static LabEquivalenceResult Compare(LabOutputEvidence? baseline, LabOutputEvidence? candidate)
    {
        if (baseline is null || candidate is null)
            return Unknown("Baseline or candidate output evidence is missing.");
        if (baseline.TokenIds is not null && candidate.TokenIds is not null)
        {
            var equal = baseline.TokenIds.SequenceEqual(candidate.TokenIds);
            return Result(equal, LabEquivalenceLevel.TokenIds, baseline, candidate,
                equal ? string.Empty : FirstTokenDifference(baseline.TokenIds, candidate.TokenIds));
        }
        if (string.IsNullOrWhiteSpace(baseline.Utf8Sha256) || string.IsNullOrWhiteSpace(candidate.Utf8Sha256))
            return Unknown("The runtime did not expose token ids and an output hash is missing.");
        var same = string.Equals(baseline.Utf8Sha256, candidate.Utf8Sha256, StringComparison.Ordinal);
        return Result(same, LabEquivalenceLevel.ExactUtf8, baseline, candidate,
            same ? string.Empty : "Exact UTF-8 output hashes differ; private output text is omitted.");
    }

    private static LabEquivalenceResult Result(bool equal, LabEquivalenceLevel level, LabOutputEvidence baseline, LabOutputEvidence candidate, string diff) =>
        new(equal ? LabEquivalenceState.Equivalent : LabEquivalenceState.Different, level,
            baseline.Utf8Sha256, candidate.Utf8Sha256,
            equal ? "Outputs are equivalent at the declared comparison level." : "Outputs differ at the declared comparison level.", diff);

    private static LabEquivalenceResult Unknown(string reason) =>
        new(LabEquivalenceState.Unknown, LabEquivalenceLevel.Unknown, string.Empty, string.Empty, reason, string.Empty);

    private static string FirstTokenDifference(IReadOnlyList<int> baseline, IReadOnlyList<int> candidate)
    {
        var length = Math.Min(baseline.Count, candidate.Count);
        for (var index = 0; index < length; index++)
            if (baseline[index] != candidate[index])
                return $"First token difference at index {index}; token values are omitted from export.";
        return $"Token sequence lengths differ ({baseline.Count} versus {candidate.Count}).";
    }
}

public static class LabEffectiveConfigurationValidator
{
    public static IReadOnlyList<string> FindMismatches(
        LabExperimentDefinition definition,
        IReadOnlyDictionary<string, EffectiveLaunchObservation>? effectiveLaunches,
        IReadOnlyCollection<string>? configurationIds = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var mismatches = new List<string>();
        foreach (var configuration in definition.Candidates.Prepend(definition.Baseline))
        {
            if (configurationIds is not null && !configurationIds.Contains(configuration.Id, StringComparer.Ordinal))
                continue;

            if (effectiveLaunches is null
                || !effectiveLaunches.TryGetValue(configuration.Id, out var observation))
            {
                mismatches.Add($"effective:{configuration.Id}:unknown");
                continue;
            }

            if (!observation.PropsProbeSucceeded || !observation.IsAuditable)
            {
                mismatches.Add($"effective:{configuration.Id}:not-auditable");
                continue;
            }

            if (!HasProcessEvidence(observation.Process))
            {
                mismatches.Add($"effective:{configuration.Id}:process");
                continue;
            }

            var fields = observation.Fields
                .Where(field => !string.IsNullOrWhiteSpace(field.Field))
                .GroupBy(field => field.Field, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);
            RequireInteger(configuration.Id, fields, "context", configuration.ContextSize, mismatches);
            RequireInteger(configuration.Id, fields, "slots", Math.Max(1, configuration.Slots), mismatches);
            RequireGpuPlacement(configuration, fields, mismatches);

            foreach (var requiredField in definition.RequiredEffectiveFields)
                RequireRecipeField(configuration, fields, requiredField, mismatches);

            if (ResolvePlacement(configuration)?.Kind == GpuPlacementKind.Auto
                && !MatchesBoolean(fields, "fit", expected: true))
                mismatches.Add($"effective:{configuration.Id}:fit");
        }

        return mismatches;
    }

    private static bool HasProcessEvidence(RuntimeLaunchProcessEvidence? value) =>
        value is { ProcessId: > 0 }
        && !string.IsNullOrWhiteSpace(value.ExecutablePath)
        && value.Arguments is { Count: > 0 };

    private static void RequireInteger(
        string configurationId,
        IReadOnlyDictionary<string, AdaptiveFieldObservation> fields,
        string fieldName,
        int expected,
        ICollection<string> mismatches)
    {
        if (!fields.TryGetValue(fieldName, out var field)
            || field.EvidenceState != AdaptiveEvidenceState.Proven
            || !int.TryParse(field.EffectiveValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var actual)
            || actual != expected)
            mismatches.Add($"effective:{configurationId}:{fieldName}");
    }

    private static void RequireGpuPlacement(
        LabConfiguration configuration,
        IReadOnlyDictionary<string, AdaptiveFieldObservation> fields,
        ICollection<string> mismatches)
    {
        if (!fields.TryGetValue("gpu_layers", out var field)
            || field.EvidenceState != AdaptiveEvidenceState.Proven
            || string.IsNullOrWhiteSpace(field.EffectiveValue))
        {
            mismatches.Add($"effective:{configuration.Id}:gpu_layers");
            return;
        }

        var placement = ResolvePlacement(configuration);
        if (placement is null)
        {
            mismatches.Add($"effective:{configuration.Id}:gpu_layers");
            return;
        }

        var value = field.EffectiveValue.Trim();
        var matches = placement!.Kind switch
        {
            GpuPlacementKind.Cpu => IsInteger(value, 0),
            GpuPlacementKind.All => value.Equals("all", StringComparison.OrdinalIgnoreCase) || IsInteger(value, -1),
            GpuPlacementKind.Exact => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var actual)
                && actual == placement.ExactLayerCount,
            GpuPlacementKind.Auto => value.Equals("all", StringComparison.OrdinalIgnoreCase)
                || int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _),
            _ => false
        };
        if (!matches)
            mismatches.Add($"effective:{configuration.Id}:gpu_layers");
    }

    private static void RequireRecipeField(
        LabConfiguration configuration,
        IReadOnlyDictionary<string, AdaptiveFieldObservation> fields,
        string fieldName,
        ICollection<string> mismatches)
    {
        if (fieldName is "context" or "slots" or "gpu_layers")
            return;
        if (fieldName == "fit")
        {
            if (ResolvePlacement(configuration)?.Kind == GpuPlacementKind.Auto
                && !MatchesBoolean(fields, "fit", true))
                mismatches.Add($"effective:{configuration.Id}:fit");
            return;
        }

        if (!fields.TryGetValue(fieldName, out var field)
            || field.EvidenceState != AdaptiveEvidenceState.Proven
            || string.IsNullOrWhiteSpace(field.EffectiveValue))
        {
            mismatches.Add($"effective:{configuration.Id}:{fieldName}");
            return;
        }

        var expected = fieldName switch
        {
            "kv_cache_type_k" => configuration.KvCacheTypeK,
            "kv_cache_type_v" => configuration.KvCacheTypeV,
            "flash_attention" => configuration.FlashAttention,
            "cpu_moe_layers" => configuration.CpuMoeLayers.ToString(CultureInfo.InvariantCulture),
            "speculative_nmax" => configuration.SpeculativeNMax?.ToString(CultureInfo.InvariantCulture),
            "speculative_nmin" => configuration.SpeculativeNMin?.ToString(CultureInfo.InvariantCulture),
            "speculative_pmin" => configuration.SpeculativePMin?.ToString(CultureInfo.InvariantCulture),
            "speculative_draft_gpu_layers" => configuration.SpeculativeDraftGpuLayers?.ToString(CultureInfo.InvariantCulture),
            "speculative_mechanism" => string.Join(',', configuration.SpeculativeTypes),
            _ => null
        };
        if (expected is not null
            && !string.Equals(field.EffectiveValue.Trim(), expected.Trim(), StringComparison.OrdinalIgnoreCase))
            mismatches.Add($"effective:{configuration.Id}:{fieldName}");
    }

    private static bool MatchesBoolean(
        IReadOnlyDictionary<string, AdaptiveFieldObservation> fields,
        string fieldName,
        bool expected)
    {
        if (!fields.TryGetValue(fieldName, out var field)
            || field.EvidenceState != AdaptiveEvidenceState.Proven
            || string.IsNullOrWhiteSpace(field.EffectiveValue))
            return false;
        var value = field.EffectiveValue.Trim();
        var actual = value.Equals("on", StringComparison.OrdinalIgnoreCase)
            || value.Equals("true", StringComparison.OrdinalIgnoreCase)
            || value.Equals("1", StringComparison.OrdinalIgnoreCase);
        if (value.Equals("off", StringComparison.OrdinalIgnoreCase)
            || value.Equals("false", StringComparison.OrdinalIgnoreCase)
            || value.Equals("0", StringComparison.OrdinalIgnoreCase))
            actual = false;
        return actual == expected;
    }

    private static bool IsInteger(string value, int expected) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var actual) && actual == expected;

    private static GpuPlacementIntent? ResolvePlacement(LabConfiguration configuration)
    {
        if (configuration.GpuPlacement is not null)
            return configuration.GpuPlacement;
        return GpuPlacementIntent.TryFromLegacy(configuration.GpuLayers, out var placement, out _)
            ? placement : null;
    }
}
