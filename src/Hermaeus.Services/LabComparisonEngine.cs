using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Hermaeus.Services.ProcessManagement;

namespace Hermaeus.Services;

public static class LabComparisonEngine
{
    public static LabComparison Compare(
        LabExperimentDefinition definition,
        LabConfiguration candidate,
        IReadOnlyList<LabObservation> observations,
        IReadOnlyList<LabOutputEvidence> outputs,
        IReadOnlyDictionary<string, EffectiveLaunchObservation>? effectiveLaunches = null)
    {
        var fingerprints = ValidateFingerprints(definition, observations);
        var effectiveDifferences = effectiveLaunches is null
            ? []
            : LabEffectiveConfigurationValidator.FindMismatches(definition, effectiveLaunches,
                [definition.Baseline.Id, candidate.Id]);
        var allDifferences = fingerprints.Concat(effectiveDifferences).Distinct(StringComparer.Ordinal)
            .OrderBy(value => value, StringComparer.Ordinal).ToArray();
        var equivalence = CombineEquivalence(definition.Baseline.Id, candidate.Id, outputs);
        var correctnessPassed = definition.CorrectnessRequirement switch
        {
            LabCorrectnessRequirement.ExactEquivalence => equivalence.State == LabEquivalenceState.Equivalent,
            LabCorrectnessRequirement.Behavioral => equivalence.State == LabEquivalenceState.Equivalent,
            _ => true
        };
        var missingCorrectnessMetric = definition.RequiredMetrics
            .Where(metric => metric == "quality.score")
            .FirstOrDefault(metric => !HasMetric(observations, definition.Baseline.Id, metric)
                || !HasMetric(observations, candidate.Id, metric));
        if (missingCorrectnessMetric is not null)
            correctnessPassed = false;
        var controlled = allDifferences.Length == 0;
        var canHeadline = controlled && correctnessPassed && definition.CorrectnessRequirement != LabCorrectnessRequirement.SpeedOnly;
        return new LabComparison
        {
            BaselineConfigurationId = definition.Baseline.Id,
            CandidateConfigurationId = candidate.Id,
            IsControlled = controlled,
            FingerprintDifferences = allDifferences,
            BaselineMetrics = Summarize(observations.Where(item => item.ConfigurationId == definition.Baseline.Id)),
            CandidateMetrics = Summarize(observations.Where(item => item.ConfigurationId == candidate.Id)),
            Equivalence = equivalence,
            CorrectnessPassed = correctnessPassed,
            CanShowHeadlineDelta = canHeadline,
            RefusalReason = controlled
                ? correctnessPassed ? definition.CorrectnessRequirement == LabCorrectnessRequirement.SpeedOnly ? "Speed-only experiments cannot produce an Apply recommendation." : string.Empty
                    : missingCorrectnessMetric is not null ? $"Required correctness evidence {missingCorrectnessMetric} is missing." : "The declared correctness requirement failed."
                : effectiveDifferences.Count > 0
                    ? missingCorrectnessMetric is not null
                        ? $"Effective runtime configuration evidence is missing or does not match the reviewed Lab configuration. Required correctness evidence {missingCorrectnessMetric} is missing."
                        : "Effective runtime configuration evidence is missing or does not match the reviewed Lab configuration."
                    : "Uncontrolled fingerprint differences prevent a headline delta."
        };
    }

    private static bool HasMetric(IEnumerable<LabObservation> observations, string configurationId, string metricId) =>
        observations.Any(item => item.ConfigurationId == configurationId && item.MetricId == metricId && item.Value.HasValue);

    private static IReadOnlyList<string> ValidateFingerprints(LabExperimentDefinition definition, IReadOnlyList<LabObservation> observations)
    {
        var expected = definition.ProfileFingerprint;
        var differences = new HashSet<string>(StringComparer.Ordinal);
        foreach (var observation in observations)
        {
            if (observation.RuntimeFingerprint != expected.Runtime.StableId) differences.Add("runtime");
            if (observation.ModelFingerprint != expected.Model.StableId) differences.Add("model");
            if (observation.HardwareFingerprint != expected.Hardware.StableId) differences.Add("hardware");
            if (!definition.ConfigurationFingerprints.TryGetValue(observation.ConfigurationId, out var expectedConfiguration)
                || observation.ConfigurationFingerprint != expectedConfiguration)
                differences.Add($"configuration:{observation.ConfigurationId}");
        }
        return differences.OrderBy(value => value, StringComparer.Ordinal).ToArray();
    }

    private static IReadOnlyList<LabMetricSummary> Summarize(IEnumerable<LabObservation> source) =>
        source.GroupBy(item => (item.MetricId, item.Unit, item.Source))
            .Select(group =>
            {
                var values = group.Where(item => item.Value.HasValue).Select(item => item.Value!.Value).Order().ToArray();
                return new LabMetricSummary(group.Key.MetricId, group.Key.Unit,
                    values.Length == 0 ? null : values.Length % 2 == 1 ? values[values.Length / 2] : (values[values.Length / 2 - 1] + values[values.Length / 2]) / 2,
                    values.Length == 0 ? null : values[0], values.Length == 0 ? null : values[^1], values.Length, group.Key.Source);
            }).ToArray();

    private static LabEquivalenceResult CombineEquivalence(string baselineId, string candidateId, IReadOnlyList<LabOutputEvidence> outputs)
    {
        var results = outputs.Where(item => item.ConfigurationId == baselineId)
            .Select(item => LabCorrectnessEvaluator.Compare(item,
                outputs.FirstOrDefault(candidate => candidate.ConfigurationId == candidateId
                    && candidate.CaseId == item.CaseId && candidate.Repetition == item.Repetition)))
            .ToArray();
        if (results.Length == 0 || results.Any(item => item.State == LabEquivalenceState.Unknown))
            return results.FirstOrDefault(item => item.State == LabEquivalenceState.Unknown)
                ?? new LabEquivalenceResult(LabEquivalenceState.Unknown, LabEquivalenceLevel.Unknown, string.Empty, string.Empty, "No paired outputs were observed.", string.Empty);
        return results.FirstOrDefault(item => item.State == LabEquivalenceState.Different)
            ?? results[0];
    }
}
