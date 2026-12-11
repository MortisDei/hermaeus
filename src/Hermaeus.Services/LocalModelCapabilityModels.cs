using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Hermaeus.Services.ProcessManagement;

namespace Hermaeus.Services;

public sealed record LlamaRuntimeCapabilityFacts(
    bool HelpProbeSucceeded,
    bool SupportsDraftMtp,
    bool SupportsReasoningFormat,
    bool SupportsReasoningFlag,
    bool SupportsReasoningPreserve,
    bool PropsProbeSucceeded,
    bool? SupportsPreserveReasoningTemplate,
    IReadOnlyList<string> Modalities,
    IReadOnlyList<string> SpeculativeTypes,
    bool SupportsPromptThreads,
    bool SupportsBackendSampling,
    bool SupportsPerformanceInstrumentation,
    bool ModelSpecificMtpConfirmed = false,
    IReadOnlyList<string>? SupportedKvCacheTypes = null,
    bool SupportsFlashAttention = false,
    bool SupportsCpuMoePlacement = false,
    bool SupportsSpeculativeNMax = false,
    bool SupportsSpeculativeNMin = false,
    bool SupportsSpeculativePMin = false,
    bool SupportsSpeculativeDraftGpuLayers = false,
    bool SupportsLoadMode = false,
    bool SupportsCorsOrigins = false,
    IReadOnlyDictionary<string, CapabilityEvidence>? LaunchCapabilities = null,
    string? VersionOrHelpText = null);

/// <summary>A meaningful change between two capability snapshots, never a raw help-text diff.</summary>
public sealed record CapabilityDrift(string Capability, string Detail, bool AffectsConfiguredCapability = false);

public enum CapabilityCacheWriteState
{
    NotAttempted,
    Succeeded,
    Failed
}

public sealed record CapabilityCacheWriteResult(
    string Path,
    CapabilityCacheWriteState State,
    string? Error = null);

public sealed record LocalModelCapabilityProbe(
    LocalModelCapabilities Capabilities,
    IReadOnlyList<CapabilityDrift> Drift,
    CapabilityCacheWriteResult? CacheWrite = null);
