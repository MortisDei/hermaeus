using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Reflection;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Microsoft.Data.Sqlite;
using Hermaeus.Services.ProcessManagement;

namespace Hermaeus.Services;

public sealed partial class BenchmarkService
{
    private async Task<BenchmarkRuntimeAuthority> CaptureBenchmarkAuthorityAsync(
        BenchmarkRun run, LlmModel model, CancellationToken ct)
    {
        var authority = new BenchmarkRuntimeAuthority
        {
            Fingerprint = run.Metadata.ProfileFingerprintV2
        };
        var isLocalGguf = model.Id.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) && File.Exists(model.Id);
        var server = isLocalGguf
            ? _settings.Settings.ManagedServers.FirstOrDefault(candidate =>
                !string.IsNullOrWhiteSpace(candidate.ModelPath)
                && ModelPathSafety.AreSameLocalPath(candidate.ModelPath, model.Id))
            : null;
        if (server is null)
        {
            authority.Reasons.Add("managed-runtime-not-applicable");
            return authority;
        }

        if (_runtimeRegistry is null)
        {
            authority.Reasons.Add("managed-runtime-registry-unavailable");
            return authority;
        }

        var manager = _runtimeRegistry.GetOrCreate(server.Id);
        authority = new BenchmarkRuntimeAuthority
        {
            Configuration = server,
            Manager = manager,
            Fingerprint = run.Metadata.ProfileFingerprintV2,
            EffectiveLaunch = manager.LastEffectiveLaunch,
            Process = manager.LastEffectiveLaunch?.Process
        };
        if (manager.Status != ServerStatus.Running)
            authority.Reasons.Add("managed-runtime-not-running");
        if (authority.Process is null)
            authority.Reasons.Add("launch-process-receipt-missing");
        if (authority.EffectiveLaunch is null)
            authority.Reasons.Add("effective-runtime-receipt-missing");

        await SampleBenchmarkAuthorityAsync(run, authority, ct);
        return authority;
    }

    private async Task SampleBenchmarkAuthorityAsync(
        BenchmarkRun run, BenchmarkRuntimeAuthority authority, CancellationToken ct)
    {
        if (authority.Manager is not null)
        {
            var current = authority.Manager.CurrentProcessIdentity;
            if (authority.Process is null || current is null)
                authority.Reasons.Add("runtime-process-unavailable");
            else if (current.ProcessId != authority.Process.ProcessId
                || current.StartedAtUtc.ToUniversalTime() != authority.Process.StartedAtUtc.ToUniversalTime())
                authority.Reasons.Add("runtime-process-drift");

            authority.EffectiveLaunch = authority.Manager.LastEffectiveLaunch;
        }

        if (_telemetry is null || authority.Process is null || authority.Fingerprint is null)
        {
            authority.Reasons.Add("telemetry-source-unavailable");
            return;
        }

        try
        {
            var samples = await _telemetry.CaptureAsync(new RuntimeTelemetryRequest(
                $"benchmark-{run.Id}", authority.Process.ProcessId, authority.Process.StartedAtUtc,
                authority.Fingerprint.Runtime, authority.Fingerprint), ct);
            foreach (var sample in samples)
                if (!string.IsNullOrWhiteSpace(sample.ProcessInstanceId))
                    authority.TelemetryProcessInstanceIds.Add(sample.ProcessInstanceId);
            if (samples.Count == 0)
                authority.Reasons.Add("telemetry-empty");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            authority.Reasons.Add("telemetry-capture-failed");
        }
    }

    private static RuntimeEvidenceEnvelope EvaluateBenchmarkAuthority(
        BenchmarkRun run, BenchmarkRuntimeAuthority authority)
    {
        var fingerprint = authority.Fingerprint;
        var configuration = authority.Configuration;
        var identity = configuration is null ? null : ConfigurationIdentityFactory.Create(configuration);
        var required = configuration is null ? [] : RequiredBenchmarkEffectiveFields(configuration);
        var envelope = RuntimeEvidenceEvaluator.Evaluate(
            "benchmark", run.Id, "benchmark-run",
            fingerprint?.Runtime,
            fingerprint?.Model,
            identity, identity,
            authority.Process is null ? null : identity,
            authority.Process,
            authority.EffectiveLaunch,
            required,
            authority.TelemetryProcessInstanceIds,
            RuntimeEvidenceStatus.Unverified,
            RuntimeEvidenceEvaluator.ExpectedEffectiveValues(identity, required));
        if (authority.Reasons.Count == 0)
            return envelope;

        var reasons = envelope.Reasons.Concat(authority.Reasons).Distinct(StringComparer.Ordinal).ToArray();
        var status = reasons.Any(reason => reason.Contains("drift", StringComparison.Ordinal)
            || reason.Contains("mismatch", StringComparison.Ordinal))
            ? RuntimeEvidenceStatus.Mismatch
            : RuntimeEvidenceStatus.Unverified;
        return envelope with { Status = status, Reasons = reasons };
    }

    private static IReadOnlyList<string> RequiredBenchmarkEffectiveFields(ServerConfig config)
    {
        var fields = new List<string> { "context", "slots", "gpu_layers" };
        if (config.TryGetGpuPlacement(out var placement, out _) && placement?.Kind == GpuPlacementKind.Auto)
            fields.Add("fit");
        if (config.Threads > 0) fields.Add("threads");
        if (config.PromptThreads > 0) fields.Add("prompt_threads");
        if (!string.IsNullOrWhiteSpace(config.KvCacheTypeK)) fields.Add("kv_cache_type_k");
        if (!string.IsNullOrWhiteSpace(config.KvCacheTypeV)) fields.Add("kv_cache_type_v");
        if (!string.IsNullOrWhiteSpace(config.FlashAttention)) fields.Add("flash_attention");
        if (config.CpuMoeLayers != 0) fields.Add("cpu_moe_layers");
        if (config.Speculative is { } speculative)
        {
            if (speculative.Types.Count > 0) fields.Add("speculative_mechanism");
            if (speculative.NMax.HasValue) fields.Add("speculative_nmax");
            if (speculative.NMin.HasValue) fields.Add("speculative_nmin");
            if (speculative.PMin.HasValue) fields.Add("speculative_pmin");
            if (speculative.DraftGpuLayers.HasValue) fields.Add("speculative_draft_gpu_layers");
        }
        return fields;
    }

    /// <summary>
    /// r17 02-benchmark-truth.md 2.4: every run used to stamp Quantization="", RuntimeKind=
    /// "dotnet", GpuLayers=null, ModelPath="", Threads=Environment.ProcessorCount (the app's own
    /// CPU count, not the server's --threads) regardless of the model - but Insights groups
    /// aggregates by ModelId|Quantization|RuntimeKind, so the grouping key was degenerate and
    /// quantization never rendered for a live run. When the model resolves to a local .gguf that
    /// a managed server is currently configured to serve, context/layers/threads/path come from
    /// that ServerConfig and quantization comes from the GGUF header; otherwise these stay
    /// null/empty rather than stamping app-process values that describe nothing about the model.
    /// </summary>
    private BenchmarkRunMetadata CreateMetadata(BenchmarkSuite suite, LlmModel model, SystemSnapshot snapshot)
    {
        var isLocalGguf = model.Id.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) && File.Exists(model.Id);
        var managedServer = isLocalGguf
            ? _settings.Settings.ManagedServers.FirstOrDefault(s =>
                !string.IsNullOrWhiteSpace(s.ModelPath)
                && ModelPathSafety.AreSameLocalPath(s.ModelPath, model.Id))
            : null;
        var ggufInfo = isLocalGguf ? GgufMetadataReader.TryRead(model.Id) : null;

        return new BenchmarkRunMetadata
        {
            AppVersion = Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? string.Empty,
            Backend = model.Provider,
            RuntimeKind = ResolveRuntimeKind(model),
            RuntimeVersion = Environment.Version.ToString(),
            ContextSize = managedServer?.ContextSize ?? model.DefaultContextSize,
            Temperature = suite.Temperature,
            OS = snapshot.OSDescription,
            CPU = snapshot.CpuName,
            RAM = snapshot.TotalMemoryBytes > 0 ? $"{snapshot.TotalMemoryBytes / 1024 / 1024 / 1024.0:F1} GB" : string.Empty,
            GPU = string.Join(", ", snapshot.Gpus.Select(g => string.IsNullOrWhiteSpace(g.Name) ? g.Status : g.Name)),
            EmbeddingModel = string.Empty,
            RerankerEnabled = null,
            PromptTemplate = string.IsNullOrWhiteSpace(suite.Description) ? suite.Name : suite.Description,
            SamplerSettings = $"temperature={suite.Temperature}",
            Threads = managedServer?.Threads,
            PromptThreads = managedServer?.PromptThreads,
            BatchSize = null,
            TopP = null,
            TopK = null,
            RepeatPenalty = null,
            Seed = null,
            GpuLayers = managedServer?.GpuLayers,
            ModelPath = managedServer?.ModelPath ?? string.Empty,
            ModelHash = string.Empty,
            Quantization = ggufInfo?.Quantization ?? string.Empty,
            KvCacheTypeK = managedServer?.KvCacheTypeK ?? string.Empty,
            KvCacheTypeV = managedServer?.KvCacheTypeV ?? string.Empty,
            FlashAttention = managedServer?.FlashAttention ?? string.Empty,

            // r27 03 3.5: a run records the speculative configuration that
            // produced it. Without this, 3.6's comparison has nothing to key on.
            SpeculativeTypes = string.Join(",", managedServer?.Speculative?.Types ?? []),
            SpeculativeDraftModel = string.IsNullOrWhiteSpace(managedServer?.Speculative?.DraftModelPath)
                ? string.Empty
                : Path.GetFileName(managedServer!.Speculative.DraftModelPath),
            SpeculativeNMax = managedServer?.Speculative?.NMax,
            SpeculativeNMin = managedServer?.Speculative?.NMin,
            SpeculativePMin = managedServer?.Speculative?.PMin,
            SpeculativeDraftGpuLayers = managedServer?.Speculative?.DraftGpuLayers
        };
    }

    private async Task<EmpiricalProfileFingerprintV2> CreateProfileFingerprintV2Async(
        BenchmarkRunMetadata metadata,
        SystemSnapshot snapshot,
        LlmModel model,
        CancellationToken ct)
    {
        var isLocalGguf = model.Id.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) && File.Exists(model.Id);
        var managedServer = isLocalGguf
            ? _settings.Settings.ManagedServers.FirstOrDefault(server =>
                !string.IsNullOrWhiteSpace(server.ModelPath)
                && ModelPathSafety.AreSameLocalPath(server.ModelPath, model.Id))
            : null;

        var runtime = managedServer is null
            ? new RuntimeIdentityV2(
                metadata.RuntimeKind, string.Empty, null, null, metadata.RuntimeVersion,
                string.Empty, string.Empty, metadata.Backend, string.Empty,
                IdentityCompleteness.Incomplete)
            : await RuntimeIdentityFactory.CreateRuntimeIdentityAsync(managedServer.ExecutablePath, null, ct);

        var gguf = isLocalGguf ? GgufMetadataReader.TryRead(model.Id) : null;
        var modelIdentity = isLocalGguf
            ? RuntimeIdentityFactory.CreateModelIdentity(model.Id, gguf, metadata.ModelHash)
            : new ModelIdentityV2(
                model.Id, metadata.ModelHash, null, null, string.Empty,
                metadata.Quantization, string.Empty,
                string.IsNullOrWhiteSpace(metadata.ModelHash) ? ModelIdentityStrength.Manifest : ModelIdentityStrength.VerifiedHash,
                IdentityCompleteness.Complete);

        var knownVram = snapshot.Gpus.Where(gpu => gpu.MemoryTotalBytes.HasValue).ToArray();
        var hardware = new HardwareIdentityV2(
            snapshot.OSDescription,
            snapshot.Architecture,
            string.Join(",", snapshot.Gpus.Select(gpu => gpu.Provider).Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.OrdinalIgnoreCase)),
            string.Join(",", snapshot.Gpus.Select(gpu => gpu.Name).Where(value => !string.IsNullOrWhiteSpace(value))),
            knownVram.Length == 0 ? null : knownVram.Sum(gpu => gpu.MemoryTotalBytes),
            snapshot.TotalMemoryBytes > 0 ? snapshot.TotalMemoryBytes : null,
            string.Empty,
            snapshot.Gpus.Count <= 1 ? "single" : $"multi:{snapshot.Gpus.Count}",
            IdentityCompleteness.Incomplete);

        var companionIdentity = string.Empty;
        if (!string.IsNullOrWhiteSpace(managedServer?.Speculative?.DraftModelPath))
            companionIdentity = RuntimeIdentityFactory.CreateModelIdentity(managedServer.Speculative.DraftModelPath, null).StableId;

        var identitySource = managedServer ?? new ServerConfig
        {
            ContextSize = metadata.ContextSize ?? 4096,
            GpuLayers = metadata.GpuLayers ?? 0,
            GpuPlacement = GpuPlacementIntent.TryFromLegacy(metadata.GpuLayers ?? 0, out var placement, out _)
                ? placement
                : null,
            Threads = metadata.Threads ?? 0,
            PromptThreads = metadata.PromptThreads ?? 0,
            KvCacheTypeK = metadata.KvCacheTypeK,
            KvCacheTypeV = metadata.KvCacheTypeV,
            FlashAttention = metadata.FlashAttention,
            Speculative = new SpeculativeDecodingConfig
            {
                Types = (metadata.SpeculativeTypes ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(),
                NMax = metadata.SpeculativeNMax,
                NMin = metadata.SpeculativeNMin,
                PMin = metadata.SpeculativePMin
            }
        };
        var configuration = ConfigurationIdentityFactory.Create(identitySource, companionIdentity) with
        {
            ContextSize = metadata.ContextSize,
            GpuLayers = metadata.GpuLayers,
            Threads = metadata.Threads,
            PromptThreads = metadata.PromptThreads,
            Slots = managedServer?.Slots,
            BatchSize = metadata.BatchSize,
            SpeculativeMechanism = metadata.SpeculativeTypes ?? string.Empty,
            FlashAttention = metadata.FlashAttention ?? string.Empty,
            Completeness = managedServer is not null && string.IsNullOrWhiteSpace(managedServer.ExtraArgs)
                ? IdentityCompleteness.Complete
                : IdentityCompleteness.Incomplete
        };

        return new EmpiricalProfileFingerprintV2(runtime, modelIdentity, hardware, configuration);
    }

    /// <summary>Prefers the model's own ProviderTag ("llama.cpp"/"ollama"/"openai") over the
    /// display-only Provider string; "openai" is rendered as "openai-compatible" since that tag
    /// covers both the OpenAI cloud provider and local OpenAI-compatible endpoints. An
    /// unrecognized-but-present tag is passed through as-is (forward compatible with a future
    /// provider); a genuinely empty tag falls back to whatever Provider does say rather than
    /// guessing.</summary>
    private static string ResolveRuntimeKind(LlmModel model) => model.ProviderTag switch
    {
        "llama.cpp" => "llama.cpp",
        "ollama" => "ollama",
        "openai" => "openai-compatible",
        { Length: > 0 } tag => tag,
        _ => model.Provider
    };

    private static void ApplyFailureCategory(BenchmarkResult result)
    {
        if (result.Passed)
        {
            result.FailureCategory = string.Empty;
            return;
        }

        if (string.IsNullOrWhiteSpace(result.Output))
        {
            result.FailureCategory = "empty_response";
            return;
        }

        if (result.TimedOut)
        {
            result.FailureCategory = "timeout";
            return;
        }

        if (result.Cancelled)
        {
            result.FailureCategory = "cancelled";
            return;
        }

        if (!result.RefusalCorrect)
        {
            result.FailureCategory = "refusal_mismatch";
            return;
        }

        if (!result.KeywordHit || !result.RegexHit)
        {
            result.FailureCategory = "quality_check_failed";
            return;
        }

        result.FailureCategory = "unknown";
    }

    private static string ClassifyException(Exception ex, string output)
    {
        var text = ex.Message;
        if (text.Contains("timeout", StringComparison.OrdinalIgnoreCase)) return "timeout";
        if (text.Contains("cancel", StringComparison.OrdinalIgnoreCase)) return "cancelled";
        if (text.Contains("out of memory", StringComparison.OrdinalIgnoreCase) || text.Contains("vram", StringComparison.OrdinalIgnoreCase)) return "oom";
        if (text.Contains("connection", StringComparison.OrdinalIgnoreCase)) return "connection_failure";
        if (text.Contains("load", StringComparison.OrdinalIgnoreCase)) return "load_failure";
        if (string.IsNullOrWhiteSpace(output)) return "empty_response";
        return ex.GetType().Name;
    }

    private static bool ContainsExpected(string output, string expected)
    {
        if (string.IsNullOrEmpty(expected)) return true;
        if (expected.All(char.IsDigit))
        {
            var normalizedOutput = Regex.Replace(output, @"(?<=\d)[,\s](?=\d)", string.Empty);
            return normalizedOutput.Contains(expected, StringComparison.OrdinalIgnoreCase);
        }
        return output.Contains(expected, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsRegexMatch(string output, string pattern)
    {
        try
        {
            return Regex.IsMatch(output, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static string ToMarkdown(BenchmarkRun run)
    {
        var md = new StringBuilder();
        md.AppendLine($"# {run.SuiteName}");
        md.AppendLine();
        md.AppendLine($"- Model: `{run.ModelName}`");
        md.AppendLine($"- Provider: `{run.Provider}`");
        md.AppendLine($"- Suite version: `{run.SuiteVersion}`");
        md.AppendLine($"- Evaluator version: `{run.EvaluatorVersion}`");
        if (!string.IsNullOrWhiteSpace(run.RerunOfRunId))
            md.AppendLine($"- Rerun of: `{run.RerunOfRunId}`");
        md.AppendLine($"- Scoring profile: `{run.ScoringProfile}`");
        md.AppendLine($"- Run mode: `{run.RunMode}`");
        md.AppendLine($"- Iterations per case: {run.IterationsPerCase}");
        md.AppendLine($"- Failures: {run.FailureCount}");
        md.AppendLine($"- Status: {run.Status}");
        md.AppendLine($"- Ranking: {run.RankingScore:P0}");
        md.AppendLine($"- Pass rate: {run.PassRate:P0}");
        md.AppendLine($"- Median first token: {run.MedianFirstTokenMs:F0} ms");
        md.AppendLine($"- Median total: {run.MedianTotalMs:F0} ms");
        md.AppendLine($"- Median tokens/sec: {run.MedianApproxTokensPerSecond:F2}");
        md.AppendLine($"- P95 first token: {run.P95FirstTokenMs:F0} ms");
        md.AppendLine($"- P95 total: {run.P95TotalMs:F0} ms");
        md.AppendLine($"- Stability: {run.StabilityScore:P0}");
        md.AppendLine($"- Resource score: {run.ResourceScore:P0}");
        var evidenceStatus = string.IsNullOrWhiteSpace(run.Metadata.EvidenceStatus)
            ? run.RuntimeEvidence?.Status.ToString() ?? "not recorded"
            : run.Metadata.EvidenceStatus;
        md.AppendLine($"- Evidence status: `{evidenceStatus}`");
        md.AppendLine($"- Comparison eligible: `{run.ComparisonEligible}`");
        md.AppendLine();
        md.AppendLine("## Metadata");
        md.AppendLine();
        md.AppendLine($"- Hermaeus version: `{run.Metadata.AppVersion}`");
        md.AppendLine($"- Backend: `{run.Metadata.Backend}`");
        md.AppendLine($"- Runtime kind: `{run.Metadata.RuntimeKind}`");
        md.AppendLine($"- Runtime version: `{run.Metadata.RuntimeVersion}`");
        md.AppendLine($"- Context size: {run.Metadata.ContextSize?.ToString() ?? "n/a"}");
        md.AppendLine($"- Prompt threads: {run.Metadata.PromptThreads?.ToString() ?? "not recorded"}");
        md.AppendLine($"- KV cache K type: `{ValueOrNotRecorded(run.Metadata.KvCacheTypeK)}`");
        md.AppendLine($"- KV cache V type: `{ValueOrNotRecorded(run.Metadata.KvCacheTypeV)}`");
        md.AppendLine($"- Flash Attention: `{ValueOrNotRecorded(run.Metadata.FlashAttention)}`");
        md.AppendLine($"- Empirical profile fingerprint: `{run.Metadata.ProfileFingerprint?.StableId ?? "not recorded"}`");
        md.AppendLine($"- Observation provenance: `{run.Metadata.ObservationSource?.EvidenceOrigin.ToString() ?? "not recorded"}`");
        md.AppendLine($"- Sampler settings: `{run.Metadata.SamplerSettings}`");
        md.AppendLine($"- Temperature: {run.Metadata.Temperature?.ToString("0.###") ?? "n/a"}");
        md.AppendLine($"- OS: {run.Metadata.OS}");
        md.AppendLine($"- CPU: {run.Metadata.CPU}");
        md.AppendLine($"- RAM: {run.Metadata.RAM}");
        md.AppendLine($"- GPU: {run.Metadata.GPU}");
        md.AppendLine($"- Runtime evidence envelope: `{run.RuntimeEvidence?.EnvelopeId ?? "not recorded"}`");
        md.AppendLine($"- Evidence reasons: `{string.Join("; ", run.RuntimeEvidence?.Reasons ?? Array.Empty<string>())}`");
        md.AppendLine();
        foreach (var result in run.Results)
        {
            md.AppendLine($"## {result.Phase} {result.IterationIndex + 1} - {(result.Passed ? "PASS" : "FAIL")} - {result.CaseName}");
            md.AppendLine();
            md.AppendLine($"- First token: {result.FirstTokenMs} ms");
            md.AppendLine($"- Total: {result.TotalMs} ms");
            md.AppendLine($"- Approx tokens/sec: {result.ApproxTokensPerSecond:F2}");
            md.AppendLine($"- Quality: {result.QualityScore:P0}");
            md.AppendLine($"- Refusal assessment: `{result.RefusalAssessment}`");
            md.AppendLine($"- Refusal detail: {result.RefusalDetail}");
            md.AppendLine($"- Failure category: {result.FailureCategory}");
            if (!string.IsNullOrWhiteSpace(result.Error))
                md.AppendLine($"- Error: {result.Error}");
            md.AppendLine();
            md.AppendLine("```text");
            md.AppendLine(result.Output);
            md.AppendLine("```");
            md.AppendLine();
        }
        return md.ToString();
    }

    private static string ToCsv(BenchmarkRun run)
    {
        var csv = new StringBuilder();
        csv.AppendLine("case,phase,iteration,passed,first_token_ms,total_ms,approx_tokens_per_second,quality,refusal_assessment,refusal_detail,failure_category,error,evaluator_version,rerun_of_run_id,kv_cache_type_k,kv_cache_type_v,flash_attention,profile_fingerprint,observation_origin,runtime_evidence_id,evidence_status,comparison_eligible");
        var evidenceStatus = string.IsNullOrWhiteSpace(run.Metadata.EvidenceStatus)
            ? run.RuntimeEvidence?.Status.ToString() ?? string.Empty
            : run.Metadata.EvidenceStatus;
        foreach (var result in run.Results)
            csv.AppendLine($"{Csv(result.CaseName)},{Csv(result.Phase)},{result.IterationIndex + 1},{result.Passed},{result.FirstTokenMs},{result.TotalMs},{result.ApproxTokensPerSecond:F2},{result.QualityScore:F4},{Csv(result.RefusalAssessment)},{Csv(result.RefusalDetail)},{Csv(result.FailureCategory)},{Csv(result.Error)},{Csv(run.EvaluatorVersion)},{Csv(run.RerunOfRunId)},{Csv(run.Metadata.KvCacheTypeK)},{Csv(run.Metadata.KvCacheTypeV)},{Csv(run.Metadata.FlashAttention)},{Csv(run.Metadata.ProfileFingerprint?.StableId ?? string.Empty)},{Csv(run.Metadata.ObservationSource?.EvidenceOrigin.ToString() ?? string.Empty)},{Csv(run.RuntimeEvidence?.EnvelopeId ?? string.Empty)},{Csv(evidenceStatus)},{run.ComparisonEligible}");
        return csv.ToString();
    }

    private static string Csv(string value)
    {
        var normalized = value
            .Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\r', ' ')
            .Replace('\n', ' ');
        return $"\"{normalized.Replace("\"", "\"\"")}\"";
    }

    private static string ValueOrNotRecorded(string value) =>
        string.IsNullOrWhiteSpace(value) ? "not recorded" : value;

    private static string EscapeMarkdown(string value) => value.Replace("|", "\\|", StringComparison.Ordinal);

    private static string ShortId(string value) => value.Length <= 8 ? value : value[..8];

    private static string GetRankingGroupKey(BenchmarkRun run) =>
        string.IsNullOrWhiteSpace(run.ModelId) ? run.ModelName : run.ModelId;

    private static string Sanitize(string name)
    {
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        var clean = new string(name.Select(ch => invalid.Contains(ch) ? '-' : ch).ToArray()).Trim('-', ' ');
        return string.IsNullOrWhiteSpace(clean) ? "benchmark" : clean;
    }
}
