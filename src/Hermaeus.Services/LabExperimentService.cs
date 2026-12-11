using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Hermaeus.Services.ProcessManagement;

namespace Hermaeus.Services;

public sealed partial class LabExperimentService : ILabExperimentService, IAsyncDisposable
{
    private readonly ISettingsService _settings;
    private readonly ISystemInfoService _systemInfo;
    private readonly IEmpiricalExperienceStore _experience;
    private readonly ILabRuntimeHost _runtimeHost;
    private readonly ModelManifestStore? _manifest;
    private readonly ConcurrentDictionary<string, RunState> _runs = new(StringComparer.Ordinal);
    private string? _activeRunId;

    public LabExperimentService(ISettingsService settings, ISystemInfoService systemInfo,
        IEmpiricalExperienceStore experience, ILabRuntimeHost runtimeHost, ModelManifestStore? manifest = null)
    {
        _settings = settings;
        _systemInfo = systemInfo;
        _experience = experience;
        _runtimeHost = runtimeHost;
        _manifest = manifest;
    }

    public Task<LabExperimentDefinition> CreateDefinitionAsync(string name, string protocolId,
        ServerConfig source, LabConfiguration baseline, IReadOnlyList<LabConfiguration> candidates,
        int repetitions, LabCorrectnessRequirement correctness, CancellationToken ct = default) =>
        CreateDefinitionAsync(name, protocolId, source, baseline, candidates, repetitions, correctness, ct, null);

    public async Task<LabExperimentDefinition> CreateDefinitionAsync(string name, string protocolId,
        ServerConfig source, LabConfiguration baseline, IReadOnlyList<LabConfiguration> candidates,
        int repetitions, LabCorrectnessRequirement correctness, CancellationToken ct,
        IReadOnlyList<string>? requiredEffectiveFields)
    {
        var profile = await CreateFingerprintAsync(source, baseline, ct);
        LabDefinitionValidator.ValidateIsolationArguments(source.ExtraArgs);
        LabDefinitionValidator.ValidateConfiguration(baseline, source.ExtraArgs);
        foreach (var candidate in candidates)
            LabDefinitionValidator.ValidateConfiguration(candidate, source.ExtraArgs);
        var configurationIdentities = candidates.Append(baseline)
            .ToDictionary(item => item.Id, item => CreateConfigurationIdentity(source, item), StringComparer.Ordinal);
        var configurationFingerprints = configurationIdentities
            .ToDictionary(item => item.Key, item => item.Value.StableId, StringComparer.Ordinal);
        var definition = new LabExperimentDefinition
        {
            Name = name.Trim(), ProtocolId = protocolId.Trim(), TargetServerId = source.Id,
            ProfileFingerprint = profile, Baseline = baseline,
            ConfigurationFingerprints = configurationFingerprints,
            ConfigurationIdentities = configurationIdentities,
            Candidates = candidates.ToArray(), WorkloadId = "lab-shell-baseline",
            Repetitions = repetitions, RequiredMetrics = ["runtime.ready", "process.ram.current"],
            RequiredEffectiveFields = (requiredEffectiveFields ?? []).ToArray(),
            CorrectnessRequirement = correctness
        };
        LabDefinitionValidator.Validate(definition);
        return definition;
    }

    public async Task<LabRunSnapshot> StartAsync(LabExperimentDefinition definition, ServerConfig source, CancellationToken ct = default)
    {
        LabDefinitionValidator.Validate(definition);
        definition = JsonSerializer.Deserialize<LabExperimentDefinition>(definition.CanonicalJson(),
            new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new InvalidOperationException("The Lab definition could not be frozen.");
        LabDefinitionValidator.Validate(definition);
        if (!string.Equals(definition.TargetServerId, source.Id, StringComparison.Ordinal))
            throw new InvalidOperationException("The selected server no longer matches the frozen Lab definition.");
        if (LabConfigurationMapper.Differences(source, definition.Baseline).Count != 0)
            throw new InvalidOperationException("The saved Services configuration changed after the Lab definition was frozen.");
        LabDefinitionValidator.ValidateIsolationArguments(source.ExtraArgs);
        LabDefinitionValidator.ValidateConfiguration(definition.Baseline, source.ExtraArgs);
        foreach (var candidate in definition.Candidates)
            LabDefinitionValidator.ValidateConfiguration(candidate, source.ExtraArgs);
        var current = await CreateFingerprintAsync(source, definition.Baseline, ct);
        if (!definition.ProfileFingerprint.IsExactlyCompatibleWith(current))
            throw new InvalidOperationException("The runtime, model, hardware, or baseline configuration changed after the Lab definition was frozen.");

        var snapshot = new LabRunSnapshot
        {
            DefinitionHash = definition.DefinitionHash, Definition = definition,
            Status = LabRunStatus.Starting, StartedAtUtc = DateTime.UtcNow
        };
        ClaimActiveRun(snapshot.Id);
        RunState? state = null;
        try
        {
            var startEvidence = await PersistAsync(snapshot, "lab-run-started", NormalizedOutcome.Unknown,
                "The immutable Lab definition was frozen before temporary runtime launch.", [], ct);
            snapshot = snapshot with { StartEvidenceId = startEvidence.Id };
            state = new RunState(snapshot);
            if (!_runs.TryAdd(snapshot.Id, state))
                throw new InvalidOperationException("The Lab run id is already active.");
        }
        catch
        {
            ReleaseActiveRun(snapshot.Id);
            throw;
        }

        try
        {
            state!.Session = await _runtimeHost.StartAsync(snapshot.Id, source, definition.Baseline, ct);
            state.Snapshot = snapshot with
            {
                Status = LabRunStatus.Running,
                TemporaryPort = state.Session.Port,
                RuntimeOwnershipId = state.Session.OwnershipId,
                RuntimeProcessId = state.Session.Process?.ProcessId,
                RuntimeProcessStartedAtUtc = state.Session.Process?.StartedAtUtc,
                EffectiveLaunches = WithEffectiveLaunch(snapshot.EffectiveLaunches,
                    definition.Baseline.Id, state.Session.EffectiveLaunch)
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return await CancelAsync(snapshot.Id, CancellationToken.None);
        }
        catch (Exception ex)
        {
            state!.Snapshot = snapshot with { Status = LabRunStatus.Failed, Failures = [ex.Message], CompletedAtUtc = DateTime.UtcNow };
            try
            {
                await DisposeSessionAsync(state, CancellationToken.None);
                var evidence = await PersistAsync(state.Snapshot, "lab-runtime-launch-failed", NormalizedOutcome.Failed,
                    "The isolated Lab runtime did not start.", [], CancellationToken.None);
                state.Snapshot = state.Snapshot with { CompletionEvidenceId = evidence.Id };
            }
            finally
            {
                ReleaseActiveRun(snapshot.Id);
            }
        }
        return state!.Snapshot;
    }

    public async Task<LabRunSnapshot> SwitchConfigurationAsync(string runId, ServerConfig source,
        string configurationId, CancellationToken ct = default)
    {
        var state = GetActive(runId);
        if (state.Snapshot.Status != LabRunStatus.Running)
            throw new InvalidOperationException("Only a running Lab experiment can switch configurations.");
        if (state.Snapshot.Definition.TargetServerId != source.Id
            || LabConfigurationMapper.Differences(source, state.Snapshot.Definition.Baseline).Count != 0)
            throw new InvalidOperationException("The Services source changed after the Lab run started.");
        var configuration = state.Snapshot.Definition.Candidates.Append(state.Snapshot.Definition.Baseline)
            .FirstOrDefault(item => item.Id == configurationId)
            ?? throw new KeyNotFoundException("The requested Lab configuration does not exist.");
        LabDefinitionValidator.ValidateIsolationArguments(source.ExtraArgs);
        await DisposeSessionAsync(state, ct);
        try
        {
            state.Session = await _runtimeHost.StartAsync(runId, source, configuration, ct);
        }
        catch (Exception ex)
        {
            var failure = $"{configuration.Id}: isolated runtime launch failed: {ex.Message}";
            state.Snapshot = state.Snapshot with
            {
                Status = LabRunStatus.Failed,
                CompletedAtUtc = DateTime.UtcNow,
                Failures = state.Snapshot.Failures.Append(failure).Take(32).ToArray(),
                TemporaryPort = null,
                RuntimeOwnershipId = string.Empty,
                RuntimeProcessId = null,
                RuntimeProcessStartedAtUtc = null
            };
            ReleaseActiveRun(runId);
            throw;
        }
        state.Snapshot = state.Snapshot with
        {
            TemporaryPort = state.Session.Port,
            RuntimeOwnershipId = state.Session.OwnershipId,
            RuntimeProcessId = state.Session.Process?.ProcessId,
            RuntimeProcessStartedAtUtc = state.Session.Process?.StartedAtUtc,
            EffectiveLaunches = WithEffectiveLaunch(state.Snapshot.EffectiveLaunches,
                configuration.Id, state.Session.EffectiveLaunch)
        };
        return state.Snapshot;
    }

    public async Task<LabRunSnapshot> CompleteAsync(string runId, IReadOnlyList<LabObservation> observations,
        IReadOnlyList<LabOutputEvidence> outputs, IReadOnlyList<string>? failures = null, CancellationToken ct = default)
    {
        var state = GetActive(runId);
        var definition = state.Snapshot.Definition;
        var validIds = definition.Candidates.Select(item => item.Id).Append(definition.Baseline.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var observation in observations)
        {
            LabObservationValidator.Validate(observation);
            if (observation.RunId != runId || !validIds.Contains(observation.ConfigurationId))
                throw new InvalidOperationException("A Lab observation does not belong to this frozen run.");
        }
        var safeOutputs = outputs.Select(item => item with { TokenIds = null, BoundedText = string.Empty }).ToArray();
        var comparisons = definition.Candidates.Select(candidate => LabComparisonEngine.Compare(
            definition, candidate, observations, outputs, state.Snapshot.EffectiveLaunches)).ToArray();
        var boundedFailures = (failures ?? []).Take(32).Select(value => value[..Math.Min(value.Length, 512)]).ToArray();
        var effectiveMismatches = LabEffectiveConfigurationValidator.FindMismatches(
            definition, state.Snapshot.EffectiveLaunches);
        var runtimeEvidence = BuildRuntimeEvidence(state.Snapshot, observations);
        var evidenceMismatches = runtimeEvidence.Values
            .Where(evidence => !evidence.ComparisonEligible)
            .SelectMany(evidence => evidence.Reasons.Select(reason =>
                $"effective:{evidence.CandidateId}:{reason}"))
            .ToArray();
        comparisons = comparisons.Select(comparison =>
        {
            var invalidEvidence = new[] { definition.Baseline.Id, comparison.CandidateConfigurationId }
                .Select(id => runtimeEvidence.GetValueOrDefault(id))
                .Where(evidence => evidence is not null && !evidence.ComparisonEligible)
                .Cast<RuntimeEvidenceEnvelope>()
                .ToArray();
            if (invalidEvidence.Length == 0)
                return comparison;

            var reasons = invalidEvidence.SelectMany(evidence => evidence.Reasons)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            var evidenceRefusal = "Runtime evidence is not eligible for a controlled comparison: "
                + string.Join(", ", reasons);
            return comparison with
            {
                IsControlled = false,
                CanShowHeadlineDelta = false,
                FingerprintDifferences = comparison.FingerprintDifferences
                    .Concat(reasons.Select(reason => $"effective:{reason}"))
                    .Distinct(StringComparer.Ordinal)
                    .ToArray(),
                RefusalReason = string.IsNullOrWhiteSpace(comparison.RefusalReason)
                    ? evidenceRefusal
                    : $"{comparison.RefusalReason} {evidenceRefusal}"
            };
        }).ToArray();
        var status = boundedFailures.Length == 0 && (effectiveMismatches.Count > 0 || evidenceMismatches.Length > 0) ? LabRunStatus.Inconclusive
            : boundedFailures.Length == 0 ? LabRunStatus.Succeeded
            : observations.Count > 0 ? LabRunStatus.PartiallySucceeded : LabRunStatus.Failed;
        state.Snapshot = state.Snapshot with
        {
            Status = status, CompletedAtUtc = DateTime.UtcNow,
            Observations = observations.ToArray(), Outputs = safeOutputs,
            Comparisons = comparisons, Failures = boundedFailures,
            RuntimeEvidence = runtimeEvidence
        };
        await DisposeSessionAsync(state, ct);
        var outcome = status switch
        {
            LabRunStatus.Succeeded => NormalizedOutcome.Succeeded,
            LabRunStatus.PartiallySucceeded => NormalizedOutcome.PartiallySucceeded,
            LabRunStatus.Inconclusive => NormalizedOutcome.Unknown,
            _ => NormalizedOutcome.Failed
        };
        try
        {
            var evidence = await PersistCompletionAsync(state.Snapshot, outcome, ct);
            state.Snapshot = state.Snapshot with { CompletionEvidenceId = evidence.Id };
            return state.Snapshot;
        }
        finally
        {
            ReleaseActiveRun(runId);
        }
    }

    private static IReadOnlyDictionary<string, RuntimeEvidenceEnvelope> BuildRuntimeEvidence(
        LabRunSnapshot snapshot, IReadOnlyList<LabObservation> observations)
    {
        if (snapshot.Definition.RequiredEffectiveFields.Count == 0)
            return new Dictionary<string, RuntimeEvidenceEnvelope>(StringComparer.Ordinal);

        var evidence = new Dictionary<string, RuntimeEvidenceEnvelope>(StringComparer.Ordinal);
        foreach (var configuration in snapshot.Definition.Candidates.Prepend(snapshot.Definition.Baseline))
        {
            snapshot.Definition.ConfigurationIdentities.TryGetValue(configuration.Id, out var identity);
            snapshot.EffectiveLaunches.TryGetValue(configuration.Id, out var effective);
            var process = effective?.Process;
            var telemetryIds = observations
                .Where(item => item.ConfigurationId == configuration.Id)
                .Select(item => item.RuntimeProcessInstanceId)
                .Where(value => !string.IsNullOrWhiteSpace(value));
            evidence[configuration.Id] = RuntimeEvidenceEvaluator.Evaluate(
                "lab", snapshot.Id, configuration.Id,
                snapshot.Definition.ProfileFingerprint.Runtime,
                snapshot.Definition.ProfileFingerprint.Model,
                identity, identity, identity,
                process, effective,
                snapshot.Definition.RequiredEffectiveFields,
                telemetryIds,
                RuntimeEvidenceStatus.Inconclusive,
                RuntimeEvidenceEvaluator.ExpectedEffectiveValues(identity,
                    snapshot.Definition.RequiredEffectiveFields));
        }

        return evidence;
    }

    public async Task<LabRunSnapshot> CancelAsync(string runId, CancellationToken ct = default)
    {
        var state = GetActive(runId);
        if (state.Snapshot.Status is LabRunStatus.Succeeded or LabRunStatus.PartiallySucceeded or LabRunStatus.Inconclusive or LabRunStatus.Cancelled or LabRunStatus.Failed)
            return state.Snapshot;
        await DisposeSessionAsync(state, ct);
        var status = state.Snapshot.Observations.Count == 0 ? LabRunStatus.Cancelled : LabRunStatus.PartiallySucceeded;
        state.Snapshot = state.Snapshot with { Status = status, CompletedAtUtc = DateTime.UtcNow };
        try
        {
            var evidence = await PersistAsync(state.Snapshot, "lab-run-cancelled",
                status == LabRunStatus.Cancelled ? NormalizedOutcome.Cancelled : NormalizedOutcome.PartiallySucceeded,
                "The Lab run stopped at an owned runtime boundary and retained completed evidence.", [state.Snapshot.StartEvidenceId], ct);
            state.Snapshot = state.Snapshot with { CompletionEvidenceId = evidence.Id };
            return state.Snapshot;
        }
        finally
        {
            ReleaseActiveRun(runId);
        }
    }

    public LabRunSnapshot? GetRun(string runId) => _runs.TryGetValue(runId, out var state) ? state.Snapshot : null;

    public LabApplyReview CreateApplyReview(string runId, string candidateId)
    {
        var run = GetRun(runId) ?? throw new KeyNotFoundException("The Lab run is not available in this session.");
        var candidate = run.Definition.Candidates.FirstOrDefault(item => item.Id == candidateId)
            ?? throw new KeyNotFoundException("The Lab candidate does not exist.");
        var server = _settings.Settings.ManagedServers.FirstOrDefault(item => item.Id == run.Definition.TargetServerId)
            ?? throw new InvalidOperationException("The target Services configuration no longer exists.");
        var comparison = run.Comparisons.FirstOrDefault(item => item.CandidateConfigurationId == candidateId);
        var changes = LabConfigurationMapper.Differences(server, candidate);
        var effectiveRefusal = LabEffectiveConfigurationValidator.FindMismatches(
            run.Definition, run.EffectiveLaunches,
            [run.Definition.Baseline.Id, candidate.Id]).Count > 0
            ? "Effective runtime configuration evidence is missing or does not match the reviewed Lab configuration."
            : null;
        var refusal = run.Definition.CorrectnessRequirement == LabCorrectnessRequirement.SpeedOnly
            ? "Speed-only experiments cannot produce an Apply recommendation."
            : run.Status is not (LabRunStatus.Succeeded or LabRunStatus.PartiallySucceeded)
                ? "Only a completed Lab run can produce an Apply review."
            : effectiveRefusal is not null
                ? string.IsNullOrWhiteSpace(comparison?.RefusalReason)
                    ? effectiveRefusal
                    : $"{effectiveRefusal} {comparison.RefusalReason}"
            : comparison is null || !comparison.CanShowHeadlineDelta
                ? comparison?.RefusalReason ?? "The candidate has no controlled comparison."
                : changes.Count == 0 ? "The candidate does not change any persisted Services field." : string.Empty;
        return new LabApplyReview
        {
            RunId = run.Id, DefinitionHash = run.DefinitionHash, TargetServerId = server.Id,
            CandidateConfigurationId = candidateId, ExpectedCurrentConfigurationHash = LabConfigurationMapper.Hash(server),
            ExpectedRuntimeFingerprint = run.Definition.ProfileFingerprint.Runtime.StableId,
            ExpectedModelFingerprint = run.Definition.ProfileFingerprint.Model.StableId,
            Changes = changes, CanApply = string.IsNullOrEmpty(refusal), RefusalReason = refusal
        };
    }

    public async Task ApplyAsync(LabApplyReview review, CancellationToken ct = default)
    {
        if (!review.CanApply) throw new InvalidOperationException(review.RefusalReason);
        var run = GetRun(review.RunId) ?? throw new InvalidOperationException("The reviewed Lab run is no longer available.");
        if (review.DefinitionHash != run.DefinitionHash)
            throw new InvalidOperationException("The Lab definition changed after review.");
        var current = _settings.Settings.ManagedServers.FirstOrDefault(item => item.Id == review.TargetServerId)
            ?? throw new InvalidOperationException("The reviewed Services configuration no longer exists.");
        if (LabConfigurationMapper.Hash(current) != review.ExpectedCurrentConfigurationHash)
            throw new InvalidOperationException("The Services configuration changed after Apply review. Review the changes again.");
        var identity = await CreateFingerprintAsync(current, LabConfigurationMapper.FromServer(current, "current", "Current"), ct);
        if (identity.Runtime.StableId != review.ExpectedRuntimeFingerprint || identity.Model.StableId != review.ExpectedModelFingerprint)
            throw new InvalidOperationException("The runtime or model identity changed after the experiment.");

        var clone = _settings.Settings.Clone();
        var target = clone.ManagedServers.First(item => item.Id == review.TargetServerId);
        var candidate = run.Definition.Candidates.First(item => item.Id == review.CandidateConfigurationId);
        LabConfigurationMapper.ApplyTo(target, candidate);
        await _settings.SaveAsync(clone);
        var persisted = _settings.Settings.ManagedServers.FirstOrDefault(item => item.Id == review.TargetServerId);
        if (persisted is null || LabConfigurationMapper.Differences(persisted, candidate).Count != 0)
            throw new InvalidOperationException("The reviewed Lab configuration was not visible in the live Services projection after save.");
        await PersistApplyAsync(run, review, ct);
    }

    private async Task<EmpiricalProfileFingerprintV2> CreateFingerprintAsync(ServerConfig source, LabConfiguration configuration, CancellationToken ct)
    {
        var runtime = await RuntimeIdentityFactory.CreateRuntimeIdentityAsync(source.ExecutablePath, null, ct);
        var gguf = GgufMetadataReader.TryRead(source.ModelPath);
        var manifest = _manifest is null ? null : await _manifest.FindAsync(source.ModelPath, ct);
        var verifiedHash = string.IsNullOrWhiteSpace(manifest?.Sha256) ? null : manifest.Sha256;
        var model = RuntimeIdentityFactory.CreateModelIdentity(source.ModelPath, gguf,
            verifiedHash, verifiedHash is null ? null : string.Join(':', manifest!.RepoId, manifest.RevisionSha, manifest.RepoFile));
        var hardwareProfile = await _systemInfo.GetHardwareProfileAsync(ct);
        var hardware = new HardwareIdentityV2(
            RuntimeInformation.OSDescription, RuntimeInformation.OSArchitecture.ToString(), string.Empty,
            hardwareProfile.GpuName ?? string.Empty,
            hardwareProfile.MaxGpuVramBytes > 0 ? hardwareProfile.MaxGpuVramBytes : null,
            hardwareProfile.TotalRamBytes > 0 ? hardwareProfile.TotalRamBytes : null,
            string.Empty, "unknown", IdentityCompleteness.Incomplete);
        var config = CreateConfigurationIdentity(source, configuration);
        return new EmpiricalProfileFingerprintV2(runtime, model, hardware, config);
    }

    private static ConfigurationIdentityV2 CreateConfigurationIdentity(ServerConfig source, LabConfiguration configuration)
        => ConfigurationIdentityFactory.Create(configuration);

    private async Task<EmpiricalExperience> PersistAsync(LabRunSnapshot run, string code, NormalizedOutcome outcome,
        string detail, IReadOnlyList<string> priorEvidence, CancellationToken ct,
        EvidenceOrigin origin = EvidenceOrigin.DirectObservation)
    {
        var provenance = priorEvidence.Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => new EmpiricalExperienceProvenance(value,
                new SourceReference(ProvenanceKind.Lab, "Prior immutable Lab evidence", value, EvidenceOrigin: EvidenceOrigin.Extracted)))
            .ToList();
        provenance.Add(new EmpiricalExperienceProvenance($"lab:{run.Id}:{code}",
            new SourceReference(ProvenanceKind.Lab, "Lab experiment protocol", run.Definition.ProtocolId,
                EvidenceOrigin: origin)));
        return await _experience.AddAsync(new EmpiricalExperienceDraft
        {
            Domain = EmpiricalExperienceDomains.LabRun,
            ContextJson = run.Definition.CanonicalJson(),
            ActionJson = LabCanonicalJson.Serialize(run),
            RuntimeFingerprint = run.Definition.ProfileFingerprint.Runtime.StableId,
            ModelFingerprint = run.Definition.ProfileFingerprint.Model.StableId,
            Provenance = provenance,
            Outcome = NormalizedToolOutcome.Create(outcome, code, detail)
        }, ct);
    }
}
