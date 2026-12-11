using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Hermaeus.Services.ProcessManagement;

namespace Hermaeus.Services;

public sealed partial class LabExperimentService
{
    private async Task<EmpiricalExperience> PersistCompletionAsync(
        LabRunSnapshot run, NormalizedOutcome outcome, CancellationToken ct)
    {
        var drafts = new List<EmpiricalExperienceDraft>();
        var sliceIds = new List<string>();
        var comparisonEvidenceIds = new List<string>();
        var effectiveLaunchEvidenceIds = new List<string>();
        var configurationIds = run.Definition.Candidates.Select(item => item.Id)
            .Prepend(run.Definition.Baseline.Id).ToArray();
        foreach (var configurationId in configurationIds)
        {
            var observations = run.Observations.Where(item => item.ConfigurationId == configurationId).ToArray();
            var outputs = run.Outputs.Where(item => item.ConfigurationId == configurationId).ToArray();
            var chunkIndex = 0;
            foreach (var slice in SplitEvidenceSlices(run.Id, run.DefinitionHash, configurationId, observations, outputs))
            {
                var chunk = slice with { ChunkIndex = chunkIndex++ };
                var sliceId = Guid.NewGuid().ToString("N");
                drafts.Add(new EmpiricalExperienceDraft
                {
                    Id = sliceId,
                    Domain = EmpiricalExperienceDomains.LabRun,
                    ContextJson = LabCanonicalJson.Serialize(new { runId = run.Id, run.DefinitionHash, configurationId, chunk.ChunkIndex }),
                    ActionJson = ExperienceJson.Canonicalize(chunk),
                    RuntimeFingerprint = run.Definition.ProfileFingerprint.Runtime.StableId,
                    ModelFingerprint = run.Definition.ProfileFingerprint.Model.StableId,
                    Provenance =
                    [
                        new EmpiricalExperienceProvenance(run.StartEvidenceId,
                            new SourceReference(ProvenanceKind.Lab, "Frozen Lab definition", run.StartEvidenceId,
                                EvidenceOrigin: EvidenceOrigin.Extracted))
                    ],
                    Outcome = NormalizedToolOutcome.Create(
                        chunk.Observations.Count > 0 ? NormalizedOutcome.Succeeded : NormalizedOutcome.Unknown,
                        "lab-run-evidence-slice",
                        $"Immutable {configurationId} evidence chunk {chunk.ChunkIndex} contains {chunk.Observations.Count} observations and {chunk.Outputs.Count} output hashes.")
                });
                sliceIds.Add(sliceId);
            }
        }

        foreach (var comparison in run.Comparisons)
        {
            var evidenceId = Guid.NewGuid().ToString("N");
            var payload = new LabRunComparisonEvidence(run.Id, run.DefinitionHash, comparison);
            drafts.Add(new EmpiricalExperienceDraft
            {
                Id = evidenceId,
                Domain = EmpiricalExperienceDomains.LabRun,
                ContextJson = LabCanonicalJson.Serialize(new
                {
                    runId = run.Id,
                    run.DefinitionHash,
                    kind = "comparison",
                    comparison.BaselineConfigurationId,
                    comparison.CandidateConfigurationId
                }),
                ActionJson = ExperienceJson.Canonicalize(payload),
                RuntimeFingerprint = run.Definition.ProfileFingerprint.Runtime.StableId,
                ModelFingerprint = run.Definition.ProfileFingerprint.Model.StableId,
                Provenance =
                [
                    new EmpiricalExperienceProvenance(run.StartEvidenceId,
                        new SourceReference(ProvenanceKind.Lab, "Frozen Lab definition", run.StartEvidenceId,
                            EvidenceOrigin: EvidenceOrigin.Extracted))
                ],
                Outcome = NormalizedToolOutcome.Create(NormalizedOutcome.Unknown,
                    "lab-run-comparison-evidence", "One bounded Lab comparison record.")
            });
            comparisonEvidenceIds.Add(evidenceId);
        }

        foreach (var effective in run.EffectiveLaunches)
        {
            var evidenceId = Guid.NewGuid().ToString("N");
            var payload = new LabRunEffectiveLaunchEvidence(
                run.Id, run.DefinitionHash, effective.Key, effective.Value);
            drafts.Add(new EmpiricalExperienceDraft
            {
                Id = evidenceId,
                Domain = EmpiricalExperienceDomains.LabRun,
                ContextJson = LabCanonicalJson.Serialize(new
                {
                    runId = run.Id,
                    run.DefinitionHash,
                    kind = "effective-launch",
                    configurationId = effective.Key
                }),
                ActionJson = ExperienceJson.Canonicalize(payload),
                RuntimeFingerprint = run.Definition.ProfileFingerprint.Runtime.StableId,
                ModelFingerprint = run.Definition.ProfileFingerprint.Model.StableId,
                Provenance =
                [
                    new EmpiricalExperienceProvenance(run.StartEvidenceId,
                        new SourceReference(ProvenanceKind.Lab, "Frozen Lab definition", run.StartEvidenceId,
                            EvidenceOrigin: EvidenceOrigin.Extracted))
                ],
                Outcome = NormalizedToolOutcome.Create(NormalizedOutcome.Unknown,
                    "lab-run-effective-launch-evidence", "One bounded effective-launch audit record.")
            });
            effectiveLaunchEvidenceIds.Add(evidenceId);
        }

        var decisions = run.Comparisons.Select(comparison => new LabComparisonDecision(
            comparison.BaselineConfigurationId, comparison.CandidateConfigurationId,
            comparison.IsControlled, comparison.FingerprintDifferences, comparison.Equivalence,
            comparison.CorrectnessPassed, comparison.CanShowHeadlineDelta, comparison.RefusalReason)).ToArray();
        var summary = new LabRunCompletionSummary(run.Id, run.DefinitionHash, run.Status,
            run.StartedAtUtc, run.CompletedAtUtc, run.Failures, decisions, sliceIds,
            run.Definition.Candidates.Prepend(run.Definition.Baseline).ToArray(), null,
            run.Definition.Name, DescribeModelIdentity(run.Definition.ProfileFingerprint.Model))
        {
            ComparisonEvidenceIds = comparisonEvidenceIds,
            EffectiveLaunchEvidenceIds = effectiveLaunchEvidenceIds
        };
        var summaryReferences = sliceIds.Concat(comparisonEvidenceIds)
            .Concat(effectiveLaunchEvidenceIds)
            .Take(16)
            .ToArray();
        drafts.Add(new EmpiricalExperienceDraft
        {
            Id = Guid.NewGuid().ToString("N"),
            Domain = EmpiricalExperienceDomains.LabRun,
            ContextJson = LabCanonicalJson.Serialize(new { runId = run.Id, run.DefinitionHash }),
            ActionJson = LabCanonicalJson.Serialize(summary),
            RuntimeFingerprint = run.Definition.ProfileFingerprint.Runtime.StableId,
            ModelFingerprint = run.Definition.ProfileFingerprint.Model.StableId,
            Provenance = (summaryReferences.Length == 0
                ? [run.StartEvidenceId]
                : summaryReferences).Select(id => new EmpiricalExperienceProvenance(id,
                new SourceReference(ProvenanceKind.Lab, "Immutable configuration evidence", id,
                    EvidenceOrigin: EvidenceOrigin.Extracted))).ToArray(),
            Outcome = NormalizedToolOutcome.Create(outcome, "lab-run-completed",
                $"Lab run completed as {run.Status} with {run.Observations.Count} observations across {sliceIds.Count} configuration slices.")
        });
        var saved = await _experience.AddBatchAsync(drafts, ct);
        return saved[^1];
    }

    private static string? DescribeModelIdentity(ModelIdentityV2 model)
    {
        if (!string.IsNullOrWhiteSpace(model.ManifestIdentity))
            return model.ManifestIdentity;

        var descriptor = string.Join(" · ", new[] { model.Architecture, model.Quantization }
            .Where(value => !string.IsNullOrWhiteSpace(value)));
        return string.IsNullOrWhiteSpace(descriptor) ? null : descriptor;
    }

    private static IReadOnlyDictionary<string, EffectiveLaunchObservation> WithEffectiveLaunch(
        IReadOnlyDictionary<string, EffectiveLaunchObservation> existing,
        string configurationId,
        EffectiveLaunchObservation? observation)
    {
        var result = existing.ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
        if (observation is null)
            result.Remove(configurationId);
        else
            result[configurationId] = observation;
        return result;
    }

    private static IEnumerable<LabRunEvidenceSlice> SplitEvidenceSlices(
        string runId,
        string definitionHash,
        string configurationId,
        IReadOnlyList<LabObservation> observations,
        IReadOnlyList<LabOutputEvidence> outputs)
    {
        if (observations.Count == 0)
        {
            yield return new LabRunEvidenceSlice(runId, definitionHash, configurationId, [], outputs);
            yield break;
        }

        var current = new List<LabObservation>();
        var pendingOutputs = outputs;
        foreach (var observation in observations)
        {
            var candidate = new LabRunEvidenceSlice(runId, definitionHash, configurationId,
                [.. current, observation], pendingOutputs);
            if (current.Count > 0 && !FitsExperienceDocument(candidate))
            {
                yield return new LabRunEvidenceSlice(runId, definitionHash, configurationId, current.ToArray(), pendingOutputs);
                current.Clear();
                pendingOutputs = [];
                candidate = new LabRunEvidenceSlice(runId, definitionHash, configurationId, [observation], pendingOutputs);
            }

            if (!FitsExperienceDocument(candidate))
                throw new InvalidOperationException("A single Lab observation exceeds the evidence document limit.");
            current.Add(observation);
        }

        if (current.Count > 0)
            yield return new LabRunEvidenceSlice(runId, definitionHash, configurationId, current.ToArray(), pendingOutputs);
    }

    private static bool FitsExperienceDocument(LabRunEvidenceSlice slice)
    {
        try
        {
            _ = ExperienceJson.Canonicalize(slice);
            return true;
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("exceeds", StringComparison.Ordinal))
        {
            return false;
        }
    }

    private Task<EmpiricalExperience> PersistApplyAsync(LabRunSnapshot run, LabApplyReview review, CancellationToken ct) =>
        _experience.AddAsync(new EmpiricalExperienceDraft
        {
            Domain = EmpiricalExperienceDomains.LabRun,
            ContextJson = LabCanonicalJson.Serialize(new { runId = run.Id, run.DefinitionHash, review.ReviewId }),
            ActionJson = LabCanonicalJson.Serialize(new LabApplyEvidence(
                run.Id, run.DefinitionHash, review.ReviewId, review.TargetServerId,
                review.CandidateConfigurationId, review.Changes)),
            RuntimeFingerprint = run.Definition.ProfileFingerprint.Runtime.StableId,
            ModelFingerprint = run.Definition.ProfileFingerprint.Model.StableId,
            Provenance =
            [
                new EmpiricalExperienceProvenance(run.CompletionEvidenceId,
                    new SourceReference(ProvenanceKind.Lab, "Completed Lab comparison", run.CompletionEvidenceId,
                        EvidenceOrigin: EvidenceOrigin.Extracted))
            ],
            Outcome = NormalizedToolOutcome.Create(NormalizedOutcome.Succeeded, "lab-apply-confirmed",
                $"User applied {review.Changes.Count} reviewed Services field changes.")
        }, ct);

    private RunState GetActive(string runId) => _runs.TryGetValue(runId, out var state)
        ? state : throw new KeyNotFoundException("The Lab run is not available in this session.");

    private void ClaimActiveRun(string runId)
    {
        if (Interlocked.CompareExchange(ref _activeRunId, runId, null) is not null)
            throw new InvalidOperationException("Another Lab run is already active. Complete or cancel it before starting another.");
    }

    private void ReleaseActiveRun(string runId) =>
        Interlocked.CompareExchange(ref _activeRunId, null, runId);

    private static async Task DisposeSessionAsync(RunState state, CancellationToken ct)
    {
        if (state.Session is null) return;
        await state.Session.StopAsync(ct);
        await state.Session.DisposeAsync();
        state.Session = null;
    }

    private sealed class RunState(LabRunSnapshot snapshot)
    {
        public LabRunSnapshot Snapshot { get; set; } = snapshot;
        public ILabRuntimeSession? Session { get; set; }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var state in _runs.Values)
        {
            try { await DisposeSessionAsync(state, CancellationToken.None); }
            catch { }
            finally { ReleaseActiveRun(state.Snapshot.Id); }
        }
        _runs.Clear();
    }
}
