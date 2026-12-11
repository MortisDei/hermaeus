using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Hermaeus.Services.ProcessManagement;

namespace Hermaeus.Services;

public sealed record LabWorkloadRequest(
    string RunId,
    int Port,
    LabConfiguration Configuration,
    EmpiricalProfileFingerprintV2 Fingerprint,
    string Prompt,
    int Seed,
    int MaximumTokens,
    string CaseId,
    int Repetition,
    TimeSpan Timeout,
    bool DisablePromptCache = false,
    string DirectReusedTokenCounterField = "");

public sealed record LabWorkloadResult(
    IReadOnlyList<LabObservation> Observations,
    LabOutputEvidence? Output,
    string? Failure);

public interface ILabWorkloadExecutor
{
    Task<LabWorkloadResult> ExecuteAsync(LabWorkloadRequest request, CancellationToken ct = default);
}

public sealed class LlamaServerLabWorkloadExecutor : ILabWorkloadExecutor
{
    public async Task<LabWorkloadResult> ExecuteAsync(LabWorkloadRequest request, CancellationToken ct = default)
    {
        using var http = new HttpClient { Timeout = request.Timeout };
        var timer = Stopwatch.StartNew();
        try
        {
            using var response = await http.PostAsJsonAsync($"http://127.0.0.1:{request.Port}/v1/chat/completions", new
            {
                model = "local",
                messages = new[] { new { role = "user", content = request.Prompt } },
                temperature = 0,
                seed = request.Seed,
                max_tokens = request.MaximumTokens,
                stream = false,
                cache_prompt = !request.DisablePromptCache
            }, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            timer.Stop();
            if (!response.IsSuccessStatusCode)
                return new([], null, $"HTTP {(int)response.StatusCode} from isolated workload endpoint.");
            return ParseSuccessfulResponse(request, body, timer.Elapsed);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new([], null, ex is TaskCanceledException && ct.IsCancellationRequested
                ? "Workload cancelled." : $"Isolated workload failed: {ex.Message}");
        }
    }

    public static LabWorkloadResult ParseSuccessfulResponse(LabWorkloadRequest request, string body, TimeSpan elapsed)
    {
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        var text = ReadContent(root);
        var usage = root.TryGetProperty("usage", out var usageElement) ? usageElement : default;
        var timings = root.TryGetProperty("timings", out var timingsElement) ? timingsElement : default;
        var drafted = Number(timings, "draft_n") ?? Number(root, "draft_n");
        var accepted = Number(timings, "draft_n_accepted") ?? Number(root, "draft_n_accepted");
        double? acceptance = drafted is > 0 && accepted.HasValue ? accepted.Value / drafted.Value : null;
        var acceptanceObservation = Metric(request, "speculative.acceptance.rate", acceptance, "ratio",
            "runtime-timings", EvidenceOrigin.DeterministicCalculation);
        if (!acceptance.HasValue && drafted == 0)
            acceptanceObservation = acceptanceObservation with
            {
                MissingReason = "The runtime reported zero drafted tokens, so an acceptance ratio is undefined."
            };
        var reused = PromptReuseEvidenceAdapter.ReadDirectCounter(root, request.DirectReusedTokenCounterField);
        var observations = new List<LabObservation>
        {
            Metric(request, "request.total.milliseconds", elapsed.TotalMilliseconds, "ms", "wall-clock", EvidenceOrigin.DirectObservation),
            Metric(request, "prompt.tokens", Number(usage, "prompt_tokens"), "tokens", "runtime-response", EvidenceOrigin.DirectObservation),
            Metric(request, "completion.tokens", Number(usage, "completion_tokens"), "tokens", "runtime-response", EvidenceOrigin.DirectObservation),
            Metric(request, "tokens.served", Number(usage, "total_tokens"), "tokens", "runtime-response", EvidenceOrigin.DirectObservation),
            Metric(request, "context.accepted.tokens", Number(usage, "prompt_tokens"), "tokens", "runtime-response", EvidenceOrigin.DirectObservation),
            Metric(request, "prompt.tokens_per_second", Number(timings, "prompt_per_second"), "tokens/s", "runtime-timings", EvidenceOrigin.DirectObservation),
            Metric(request, "prompt.milliseconds", Number(timings, "prompt_ms"), "ms", "runtime-timings", EvidenceOrigin.DirectObservation),
            Metric(request, "prompt.reused.tokens", reused, "tokens",
                request.DirectReusedTokenCounterField.Length == 0 ? "unavailable" : "runtime-counter",
                EvidenceOrigin.DirectObservation) with
            {
                MissingReason = reused.HasValue ? string.Empty
                    : request.DirectReusedTokenCounterField.Length == 0
                        ? "No proven machine-readable reused-token counter schema is available for this runtime."
                        : "The proven reused-token counter field was absent from this response."
            },
            Metric(request, "decode.tokens_per_second", Number(timings, "predicted_per_second"), "tokens/s", "runtime-timings", EvidenceOrigin.DirectObservation),
            Metric(request, "speculative.draft.tokens", drafted, "tokens", "runtime-timings", EvidenceOrigin.DirectObservation),
            Metric(request, "speculative.accepted.tokens", accepted, "tokens", "runtime-timings", EvidenceOrigin.DirectObservation),
            acceptanceObservation,
            Missing(request, "ttft.milliseconds", "ms", "The buffered llama-server response does not expose trustworthy TTFT.")
        };
        return new(observations, LabCorrectnessEvaluator.Capture(
            request.Configuration.Id, request.CaseId, request.Repetition, text), null);
    }

    private static string ReadContent(JsonElement root)
    {
        if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array
            || choices.GetArrayLength() == 0) return string.Empty;
        var first = choices[0];
        return first.TryGetProperty("message", out var message) && message.TryGetProperty("content", out var content)
            ? content.GetString() ?? string.Empty : string.Empty;
    }

    private static double? Number(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.TryGetDouble(out var number)
            ? number : null;

    private static LabObservation Metric(LabWorkloadRequest request, string metric, double? value,
        string unit, string source, EvidenceOrigin origin) => new()
    {
        RunId = request.RunId, ConfigurationId = request.Configuration.Id, CaseId = request.CaseId,
        Repetition = request.Repetition, MetricId = metric, Value = value, Unit = unit, Source = source,
        Origin = origin, Trust = "TrustedRuntime", MissingReason = value.HasValue ? string.Empty : "The runtime response omitted this counter.",
        RuntimeFingerprint = request.Fingerprint.Runtime.StableId, ModelFingerprint = request.Fingerprint.Model.StableId,
        HardwareFingerprint = request.Fingerprint.Hardware.StableId,
        ConfigurationFingerprint = request.Fingerprint.Configuration.StableId
    };

    private static LabObservation Missing(LabWorkloadRequest request, string metric, string unit, string reason) =>
        Metric(request, metric, null, unit, "unavailable", EvidenceOrigin.DirectObservation) with { MissingReason = reason, Trust = "Unknown" };
}

public static class PromptReuseEvidenceAdapter
{
    private static readonly IReadOnlySet<string> ReviewedFields =
        new HashSet<string>(["reused_tokens", "prompt_tokens_reused"], StringComparer.Ordinal);

    public static string ProvenCounterField(IEnumerable<RuntimeCapabilityObservation> observations)
    {
        var capability = observations.FirstOrDefault(item =>
            item.CapabilityId == "runtime.prompt-cache.reused-token-counter"
            && item.State == CapabilityState.Available);
        if (capability is null || !capability.Parameters.TryGetValue("response_field", out var field)
            || !ReviewedFields.Contains(field)) return string.Empty;
        return field;
    }

    public static double? ReadDirectCounter(JsonElement root, string provenField)
    {
        if (!ReviewedFields.Contains(provenField)) return null;
        if (root.TryGetProperty(provenField, out var direct) && direct.TryGetDouble(out var value)) return value;
        return root.TryGetProperty("timings", out var timings) && timings.ValueKind == JsonValueKind.Object
            && timings.TryGetProperty(provenField, out var nested) && nested.TryGetDouble(out value)
                ? value : null;
    }
}

public static class SharedPrefixPromptFixture
{
    public static string Build(string sharedPrefix, int repetition)
    {
        if (repetition is < 0 or > 19) throw new ArgumentOutOfRangeException(nameof(repetition));
        return $"{sharedPrefix.TrimEnd()}\n\nControlled suffix {repetition + 1}: answer with one concise sentence.";
    }
}

public sealed class LabRecipeRunner
{
    private readonly ILabExperimentService _experiments;
    private readonly ILabWorkloadExecutor _workload;
    private readonly IRuntimeTelemetrySource _telemetry;
    private readonly ISystemInfoService _systemInfo;

    public LabRecipeRunner(ILabExperimentService experiments, ILabWorkloadExecutor workload,
        IRuntimeTelemetrySource telemetry, ISystemInfoService systemInfo)
    {
        _experiments = experiments;
        _workload = workload;
        _telemetry = telemetry;
        _systemInfo = systemInfo;
    }

    public async Task<LabRunSnapshot> RunAsync(LabRecipePlan plan, ServerConfig source,
        LocalModelCapabilities capabilities, string prompt, CancellationToken ct = default,
        IProgress<LabRunProgress>? progress = null)
    {
        if (plan.Availability != CapabilityState.Available)
            throw new InvalidOperationException($"Recipe {plan.Label} is {plan.Availability}: {plan.AvailabilityDetail}");
        LabRecipeCatalog.Validate(plan);
        var candidateTotal = plan.Candidates.Count + 1;
        var total = Math.Max(1, candidateTotal * 3);
        Report(progress, plan.Label, "Preparing", 0, candidateTotal, "Preparing", 0, total);
        var definition = await _experiments.CreateDefinitionAsync(plan.Label, plan.Id, source,
            plan.Baseline, plan.Candidates, 3, plan.CorrectnessRequirement, ct);
        definition = definition with
        {
            RequiredEffectiveFields = LabRecipeCatalog.RequiredEffectiveFields(plan.Kind)
        };
        definition = definition with
        {
            WorkloadId = "greedy-chat-completion-v1",
            PromptHashes = plan.Kind == LabRecipeKind.PromptPrefixReuse
                ? Enumerable.Range(0, 3).Select(repetition =>
                    LabCanonicalJson.Hash(SharedPrefixPromptFixture.Build(prompt, repetition))).ToArray()
                : [LabCanonicalJson.Hash(prompt)],
            SamplingPolicy = "greedy-temperature-zero",
            Seed = 1,
            Repetitions = 3,
            TimeoutSeconds = 180,
            RequiredMetrics = plan.RequiredMetrics,
            RequestedCapabilityIds = plan.RequiredCapabilityIds
        };
        Report(progress, definition.Name, "Preparing", 0, candidateTotal, "Predicting resource fit", 0, total);
        var plannedPredictions = new Dictionary<string, ModelFitPrediction>(StringComparer.Ordinal);
        foreach (var configuration in plan.Candidates.Prepend(plan.Baseline))
        {
            var fingerprint = definition.ProfileFingerprint with
            {
                Configuration = definition.ConfigurationIdentities[configuration.Id]
            };
            plannedPredictions[configuration.Id] = await PredictModelAsync(source, configuration, fingerprint, capabilities, ct);
        }
        var run = await _experiments.StartAsync(definition, source, ct);
        if (run.Status != LabRunStatus.Running)
        {
            ReportTerminal(progress, definition.Name, "Preparing", 0, candidateTotal, run.Status,
                "The isolated runtime did not reach the running state.", 0, total);
            return run;
        }
        Report(progress, definition.Name, "Baseline", 1, candidateTotal, "Starting isolated runtime", 0, total);

        var observations = new List<LabObservation>();
        var outputs = new List<LabOutputEvidence>();
        var failures = new List<string>();
        var completed = 0;
        var currentCandidateIndex = 0;
        var currentCandidateLabel = "Preparing";
        try
        {
            var consecutiveFailures = 0;
            var reusedCounterField = PromptReuseEvidenceAdapter.ProvenCounterField(capabilities.Observations ?? []);
            var configurations = plan.Candidates.Prepend(plan.Baseline).ToArray();
            for (var configurationIndex = 0; configurationIndex < configurations.Length; configurationIndex++)
            {
                var configuration = configurations[configurationIndex];
                var candidateIndex = configurationIndex + 1;
                currentCandidateIndex = candidateIndex;
                currentCandidateLabel = configuration.Label;
                Report(progress, definition.Name, configuration.Label, candidateIndex, candidateTotal,
                    "Starting candidate", completed, total);
                if (configuration.Id != plan.Baseline.Id)
                {
                    try { run = await _experiments.SwitchConfigurationAsync(run.Id, source, configuration.Id, ct); }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        failures.Add($"{configuration.Id}: launch failed: {ex.Message}");
                        run = _experiments.GetRun(run.Id) ?? run;
                        if (run.Status != LabRunStatus.Running)
                            break;
                        if (++consecutiveFailures >= 2) break;
                        continue;
                    }
                }

                var fingerprint = definition.ProfileFingerprint with
                {
                    Configuration = definition.ConfigurationIdentities[configuration.Id]
                };
                observations.AddRange(PredictionObservations(run.Id, configuration.Id, fingerprint, plannedPredictions[configuration.Id]));
                if (plan.Kind == LabRecipeKind.PromptPrefixReuse)
                    observations.Add(PromptReuseLevelObservation(run.Id, configuration.Id, fingerprint,
                        reusedCounterField.Length == 0 ? PromptReuseEvidenceLevel.ControlledTimingEffect : PromptReuseEvidenceLevel.DirectCounter));
                if (plan.RequiredMetrics.Contains("quality.score", StringComparer.Ordinal))
                    observations.Add(MissingQualityObservation(run.Id, configuration.Id, fingerprint));
                for (var repetition = 0; repetition < definition.Repetitions; repetition++)
                {
                    Report(progress, definition.Name, configuration.Label, candidateIndex, candidateTotal,
                        $"Running repetition {repetition + 1} of {definition.Repetitions}", completed, total);
                    var workloadPrompt = plan.Kind == LabRecipeKind.PromptPrefixReuse
                        ? SharedPrefixPromptFixture.Build(prompt, repetition) : prompt;
                    var caseId = plan.Kind == LabRecipeKind.PromptPrefixReuse
                        ? $"shared-prefix-{repetition + 1}" : "greedy-reference";
                    var result = await _workload.ExecuteAsync(new LabWorkloadRequest(
                        run.Id, run.TemporaryPort!.Value, configuration, fingerprint, workloadPrompt,
                        definition.Seed, 128, caseId, repetition,
                        TimeSpan.FromSeconds(definition.TimeoutSeconds),
                        configuration.PromptCacheMode == "disabled", reusedCounterField), ct);
                    observations.AddRange(result.Observations);
                    if (result.Output is not null) outputs.Add(result.Output);
                    observations.AddRange(await CaptureTelemetryAsync(run, configuration, fingerprint, ct));
                    completed++;
                    Report(progress, definition.Name, configuration.Label, candidateIndex, candidateTotal,
                        "Repetition complete", completed, total);
                    if (result.Failure is not null)
                    {
                        failures.Add($"{configuration.Id} repetition {repetition}: {result.Failure}");
                        consecutiveFailures++;
                        break;
                    }
                    consecutiveFailures = 0;
                }
                if (consecutiveFailures >= 2) break;
                if (configuration.Id != plan.Baseline.Id)
                {
                    var comparison = LabCorrectnessEvaluator.Compare(
                        outputs.FirstOrDefault(item => item.ConfigurationId == plan.Baseline.Id),
                        outputs.FirstOrDefault(item => item.ConfigurationId == configuration.Id));
                    if (comparison.State == LabEquivalenceState.Different) break;
                }
            }
            Report(progress, definition.Name, "Finalizing", candidateTotal, candidateTotal,
                "Persisting bounded evidence", completed, total);
            var completedRun = await _experiments.CompleteAsync(run.Id, observations, outputs, failures, ct);
            ReportTerminal(progress, definition.Name, "Finalizing", candidateTotal, candidateTotal,
                completedRun.Status, "Lab evidence persisted.", total, total);
            return completedRun;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            var cancelled = await _experiments.CancelAsync(run.Id, CancellationToken.None);
            ReportTerminal(progress, definition.Name, currentCandidateLabel, currentCandidateIndex, candidateTotal,
                cancelled.Status, "The Lab recipe was cancelled; captured evidence was retained.", completed, total);
            return cancelled;
        }
        catch (Exception ex)
        {
            failures.Add($"run failed: {ex.Message}");
            var current = _experiments.GetRun(run.Id) ?? run;
            if (current.Status != LabRunStatus.Running)
                throw;
            try
            {
                var failedRun = await _experiments.CompleteAsync(run.Id, observations, outputs, failures, CancellationToken.None);
                ReportTerminal(progress, definition.Name, currentCandidateLabel, currentCandidateIndex, candidateTotal,
                    failedRun.Status, "The Lab recipe failed; captured evidence was retained.", completed, total);
                return failedRun;
            }
            catch (Exception cleanupException)
            {
                ReportTerminal(progress, definition.Name, currentCandidateLabel, currentCandidateIndex, candidateTotal,
                    LabRunStatus.Failed, $"Lab evidence finalization failed: {cleanupException.Message}", completed, total);
                throw new AggregateException("The Lab run failed and finalization also failed.", ex, cleanupException);
            }
        }
    }

    private static void Report(
        IProgress<LabRunProgress>? progress,
        string experimentName,
        string candidateLabel,
        int candidateIndex,
        int candidateTotal,
        string stage,
        int completed,
        int total,
        string detail = "")
    {
        if (progress is null)
            return;
        try
        {
            progress.Report(new LabRunProgress(experimentName, candidateLabel,
                candidateIndex, candidateTotal, stage, completed,
                total, Math.Max(0, total - completed), Detail: detail));
        }
        catch (Exception)
        {
            // Progress is presentation-only and must never change Lab evidence.
        }
    }

    private static void ReportTerminal(
        IProgress<LabRunProgress>? progress,
        string experimentName,
        string candidateLabel,
        int candidateIndex,
        int candidateTotal,
        LabRunStatus status,
        string detail,
        int completed,
        int total)
    {
        if (progress is null)
            return;
        try
        {
            progress.Report(new LabRunProgress(experimentName, candidateLabel,
                candidateIndex, candidateTotal, status.ToString(), completed,
                total, Math.Max(0, total - completed), status, detail));
        }
        catch (Exception)
        {
            // Progress is presentation-only and must never change Lab evidence.
        }
    }

    private async Task<ModelFitPrediction> PredictModelAsync(ServerConfig source,
        LabConfiguration configuration, EmpiricalProfileFingerprintV2 fingerprint,
        LocalModelCapabilities capabilities, CancellationToken ct)
    {
        var hardware = await _systemInfo.GetHardwareProfileAsync(ct);
        var info = GgufMetadataReader.TryRead(source.ModelPath);
        var modelBytes = File.Exists(source.ModelPath) ? new FileInfo(source.ModelPath).Length : 0;
        var companions = new List<FitCompanionInput>();
        if (configuration.SpeculativeTypes.Any(type => type.StartsWith("draft-", StringComparison.OrdinalIgnoreCase)))
        {
            var path = source.Speculative?.DraftModelPath ?? string.Empty;
            var bytes = File.Exists(path) ? new FileInfo(path).Length : 0;
            var companionInfo = GgufMetadataReader.TryRead(path);
            var placement = configuration.SpeculativeDraftGpuLayers switch
            {
                0 => FitPlacement.SystemRam,
                > 0 when companionInfo?.BlockCount is int blocks
                    && configuration.SpeculativeDraftGpuLayers >= blocks => FitPlacement.Gpu,
                _ => FitPlacement.Unknown
            };
            companions.Add(new FitCompanionInput("Speculative companion", bytes, placement,
                EvidenceOrigin.DeterministicCalculation,
                "Companion file bytes placed from the explicit draft GPU-layer setting; partial placement is not inferred."));
        }
        return ModelFitPredictor.Predict(new ModelFitPredictionRequest(
            fingerprint, modelBytes, configuration.ContextSize, configuration.GpuLayers, configuration.Slots,
            configuration.KvCacheTypeK, configuration.KvCacheTypeV,
            KvState(capabilities, configuration.KvCacheTypeK), KvState(capabilities, configuration.KvCacheTypeV),
            KvCacheMath.HasSwaFull(source.ExtraArgs), configuration.CpuMoeLayers, hardware, companions), info);
    }

    private static IReadOnlyList<LabObservation> PredictionObservations(string runId,
        string configurationId, EmpiricalProfileFingerprintV2 fingerprint, ModelFitPrediction prediction)
    {
        return
        [
            PredictionObservation(runId, configurationId, fingerprint, "memory.gpu.predicted", prediction.GpuRequiredBytes),
            PredictionObservation(runId, configurationId, fingerprint, "memory.ram.predicted", prediction.SystemRamRequiredBytes),
            new LabObservation
            {
                RunId = runId, ConfigurationId = configurationId, CaseId = "fit", Repetition = 0,
                MetricId = "fit.tier", Value = (double)prediction.Tier, Unit = "enum", Source = "gpu-fit-v1",
                Origin = EvidenceOrigin.DeterministicCalculation, Trust = "DeterministicCalculation",
                RuntimeFingerprint = fingerprint.Runtime.StableId, ModelFingerprint = fingerprint.Model.StableId,
                HardwareFingerprint = fingerprint.Hardware.StableId, ConfigurationFingerprint = fingerprint.Configuration.StableId
            }
        ];
    }

    private async Task<IReadOnlyList<LabObservation>> CaptureTelemetryAsync(LabRunSnapshot run,
        LabConfiguration configuration, EmpiricalProfileFingerprintV2 fingerprint, CancellationToken ct)
    {
        if (run.RuntimeProcessId is not int processId || run.RuntimeProcessStartedAtUtc is not DateTime started)
            return [MissingObservation(run.Id, configuration.Id, fingerprint, "memory.ram.observed", "Runtime process identity is unavailable."),
                MissingObservation(run.Id, configuration.Id, fingerprint, "memory.gpu.observed", "Runtime process identity is unavailable.")];
        var samples = await _telemetry.CaptureAsync(new RuntimeTelemetryRequest(
            $"lab-{run.Id}-{configuration.Id}", processId, started, fingerprint.Runtime, fingerprint), ct);
        var ram = samples.FirstOrDefault(sample => sample.Metric == RuntimeTelemetryMetric.ProcessWorkingSetBytes);
        var gpu = samples.FirstOrDefault(sample => sample.Metric is RuntimeTelemetryMetric.ProcessGpuMemoryBytes or RuntimeTelemetryMetric.RuntimeReportedGpuMemoryBytes);
        return [TelemetryObservation(run.Id, configuration.Id, fingerprint, "memory.ram.observed", ram),
            TelemetryObservation(run.Id, configuration.Id, fingerprint, "memory.gpu.observed", gpu)];
    }

    private static CapabilityState KvState(LocalModelCapabilities capabilities, string type) =>
        capabilities.Observations?.FirstOrDefault(value => value.CapabilityId == $"runtime.kv.type.{type.ToLowerInvariant()}")?.State
        ?? CapabilityState.Unknown;

    private static LabObservation PredictionObservation(string runId, string configurationId,
        EmpiricalProfileFingerprintV2 fingerprint, string metric, long? value) => new()
    {
        RunId = runId, ConfigurationId = configurationId, CaseId = "fit", Repetition = 0,
        MetricId = metric, Value = value, Unit = "bytes", Source = "gpu-fit-v1",
        Origin = EvidenceOrigin.DeterministicCalculation, Trust = "DeterministicCalculation",
        MissingReason = value.HasValue ? string.Empty : "GPU Fit withheld this total because a material input is Unknown.",
        RuntimeFingerprint = fingerprint.Runtime.StableId, ModelFingerprint = fingerprint.Model.StableId,
        HardwareFingerprint = fingerprint.Hardware.StableId, ConfigurationFingerprint = fingerprint.Configuration.StableId
    };

    private static LabObservation TelemetryObservation(string runId, string configurationId,
        EmpiricalProfileFingerprintV2 fingerprint, string metric, RuntimeTelemetrySample? sample) => new()
    {
        RunId = runId, ConfigurationId = configurationId, CaseId = "runtime-memory", Repetition = 0,
        MetricId = metric, Value = sample?.ValueBytes, Unit = "bytes",
        Source = sample?.Source.ToString() ?? "unavailable", Origin = EvidenceOrigin.DirectObservation,
        Trust = sample?.Trust.ToString() ?? "Unknown",
        MissingReason = sample?.ValueBytes.HasValue == true ? string.Empty : sample?.Detail ?? "No trustworthy process-scoped measurement is available.",
        RuntimeFingerprint = fingerprint.Runtime.StableId, ModelFingerprint = fingerprint.Model.StableId,
        HardwareFingerprint = fingerprint.Hardware.StableId, ConfigurationFingerprint = fingerprint.Configuration.StableId,
        RuntimeProcessInstanceId = sample?.ProcessInstanceId ?? string.Empty
    };

    private static LabObservation MissingObservation(string runId, string configurationId,
        EmpiricalProfileFingerprintV2 fingerprint, string metric, string reason) =>
        TelemetryObservation(runId, configurationId, fingerprint, metric, null) with { MissingReason = reason };

    private static LabObservation MissingQualityObservation(string runId, string configurationId,
        EmpiricalProfileFingerprintV2 fingerprint) => new()
    {
        RunId = runId, ConfigurationId = configurationId, CaseId = "quality", Repetition = 0,
        MetricId = "quality.score", Value = null, Unit = "suite-score", Source = "unavailable",
        Origin = EvidenceOrigin.DirectObservation, Trust = "Unknown",
        MissingReason = "No referenced benchmark/quality run was supplied; loading success is not quality evidence.",
        RuntimeFingerprint = fingerprint.Runtime.StableId, ModelFingerprint = fingerprint.Model.StableId,
        HardwareFingerprint = fingerprint.Hardware.StableId, ConfigurationFingerprint = fingerprint.Configuration.StableId
    };

    private static LabObservation PromptReuseLevelObservation(string runId, string configurationId,
        EmpiricalProfileFingerprintV2 fingerprint, PromptReuseEvidenceLevel level) => new()
    {
        RunId = runId, ConfigurationId = configurationId, CaseId = "shared-prefix", Repetition = 0,
        MetricId = "prompt.reuse.evidence-level", Value = (double)level, Unit = "enum",
        Source = level == PromptReuseEvidenceLevel.DirectCounter ? "runtime-capability" : "controlled-protocol",
        Origin = level == PromptReuseEvidenceLevel.DirectCounter ? EvidenceOrigin.Extracted : EvidenceOrigin.DeterministicCalculation,
        Trust = level.ToString(), RuntimeFingerprint = fingerprint.Runtime.StableId,
        ModelFingerprint = fingerprint.Model.StableId, HardwareFingerprint = fingerprint.Hardware.StableId,
        ConfigurationFingerprint = fingerprint.Configuration.StableId
    };
}
