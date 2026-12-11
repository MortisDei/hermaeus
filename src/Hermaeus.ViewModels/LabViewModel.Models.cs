using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Hermaeus.Services;
using System.Text;
using System.Text.Json;

namespace Hermaeus.ViewModels;

public partial class ExperienceRowViewModel : ViewModelBase
{
    public ExperienceRowViewModel(EmpiricalExperience experience, string? labGroupLabel = null)
        : this([experience], labGroupLabel)
    {
    }

    public ExperienceRowViewModel(IReadOnlyList<EmpiricalExperience> experiences, string? labGroupLabel = null)
    {
        if (experiences.Count == 0)
            throw new ArgumentException("An evidence row needs at least one persisted record.", nameof(experiences));

        EvidenceRecords = experiences
            .OrderByDescending(IsCompletionSummary)
            .ThenByDescending(experience => experience.CreatedAtUtc)
            .ToArray();
        Experience = EvidenceRecords[0];
        LabRunId = EvidenceRecords.Select(ReadLabRunId).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
        LabGroupLabel = labGroupLabel ?? EvidenceRecords.Select(ReadLabGroupLabel)
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? string.Empty;
        var completion = Experience.Domain == EmpiricalExperienceDomains.LabRun
            ? TryReadSummary(Experience.ActionJson)
            : null;
        ResultDetails = completion is null
            ? null
            : new LabResultSummaryViewModel(Experience, completion, EvidenceRecords);
    }
    public EmpiricalExperience Experience { get; }
    public IReadOnlyList<EmpiricalExperience> EvidenceRecords { get; }
    public string Id => Experience.Id;
    public string Domain => Experience.Domain;
    public string DisplayDomain => string.IsNullOrWhiteSpace(LabGroupLabel) ? Domain : $"Lab: {LabGroupLabel}";
    public string RecordKindLabel => IsLabCompletionSummary ? "Experiment result" : IsLabEvidenceSlice ? "Configuration evidence" : Domain;
    public string EvidenceRecordLabel => EvidenceRecords.Count == 1
        ? "1 persisted evidence record"
        : $"{EvidenceRecords.Count} persisted records in this experiment execution";
    public string? LabRunId { get; }
    public string LabGroupLabel { get; }
    public string RunIdentityLabel => LabRunId is { Length: > 0 } runId ? $"Run {ShortId(runId)}" : string.Empty;
    public bool IsLabCompletionSummary => ResultDetails is not null;
    public bool IsLabEvidenceSlice => Experience.Domain == EmpiricalExperienceDomains.LabRun
        && !IsLabCompletionSummary && LabRunId is not null;
    public string OutcomeLabel => LabPresentationText.Outcome(Experience.Outcome.Outcome);
    public string OriginLabel => Experience.Provenance.Count == 0
        ? "Unknown"
        : string.Join(", ", Experience.Provenance
            .Select(p => LabPresentationText.EvidenceOrigin(p.Source.EvidenceOrigin))
            .Distinct(StringComparer.Ordinal));
    public string ScopeLabel => Experience.ProjectId ?? Experience.WorkspaceFingerprint ?? "Unscoped";
    public string CreatedLabel => Experience.CreatedAtUtc.ToLocalTime().ToString("g");
    public string StatusLabel => LabPresentationText.EvidenceStatus(Experience.Status);
    public string ContextSummary => SummarizeJson(Experience.ContextJson);
    public string ActionSummary => SummarizeJson(Experience.ActionJson);
    public string ResultSummary => SummarizeLabCompletion(Experience.ActionJson, EvidenceRecords);
    /// <summary>Human-readable outcome shown before technical evidence and raw JSON.</summary>
    public string HumanSummary => IsLabCompletionSummary
        ? ResultSummary
        : string.IsNullOrWhiteSpace(Experience.Outcome.Detail)
            ? $"{OutcomeLabel}. {ActionSummary}"
            : $"{OutcomeLabel}: {Experience.Outcome.Detail}";
    public LabResultSummaryViewModel? ResultDetails { get; }
    [ObservableProperty] private bool _isExportSelected;

    private static bool IsCompletionSummary(EmpiricalExperience experience) =>
        TryReadSummary(experience.ActionJson) is not null;

    private static string SummarizeJson(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return document.RootElement.ToString();

            var fields = document.RootElement.EnumerateObject()
                .Take(8)
                .Select(property => $"{property.Name}: {FormatValue(property.Value)}")
                .ToArray();
            return fields.Length == 0 ? "No structured fields." : string.Join("; ", fields);
        }
        catch (JsonException)
        {
            return string.IsNullOrWhiteSpace(json) ? "No detail." : json;
        }

        static string FormatValue(JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.String => Truncate(value.GetString() ?? string.Empty),
            JsonValueKind.Array => $"[{value.GetArrayLength()} item(s)]",
            JsonValueKind.Object => "{...}",
            JsonValueKind.Null => "null",
            _ => value.ToString()
        };

        static string Truncate(string value) => value.Length <= 120 ? value : value[..117] + "...";
    }

    private static string SummarizeLabCompletion(string json, IReadOnlyList<EmpiricalExperience> evidenceRecords)
    {
        try
        {
            var summary = TryReadSummary(json);
            if (summary is null)
                return string.Empty;

            var configurations = (summary.Configurations ?? []).ToDictionary(item => item.Id, StringComparer.Ordinal);
            var comparisons = summary.Comparisons ?? [];
            var lines = new List<string>();
            if (!string.IsNullOrWhiteSpace(summary.ExperimentName))
                lines.Add($"Experiment: {summary.ExperimentName}.");
            lines.Add($"Result: {FormatStatus(summary.Status)}.");
            lines.Add($"Tested: {FormatConfigurations(configurations, comparisons, summary.Configurations)}.");
            lines.Add($"Started: {summary.StartedAtUtc.ToLocalTime():g}." +
                (summary.CompletedAtUtc is { } completed ? $" Completed: {completed.ToLocalTime():g}." : string.Empty));

            var detailedComparisons = ReadDetailedComparisons(summary, evidenceRecords);
            foreach (var comparison in detailedComparisons)
                lines.Add(FormatComparison(comparison, configurations));

            var hasEligibleComparison = detailedComparisons.Any(comparison => comparison.CanShowHeadlineDelta);
            var eligible = comparisons
                .Where(comparison => comparison.CanShowHeadlineDelta)
                .Select(comparison => configurations.TryGetValue(comparison.CandidateConfigurationId, out var configuration)
                    ? configuration.Label : comparison.CandidateConfigurationId)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            lines.Add(hasEligibleComparison
                ? eligible.Length == 1
                    ? $"Recommendation: {eligible[0]} is the only correctness-eligible candidate; review it before applying."
                    : "Recommendation: multiple candidates are eligible; no automatic winner was selected."
                : "Recommendation: none; no controlled candidate conclusion was established and Apply remains unavailable.");

            var failures = summary.Failures ?? [];
            if (failures.Count > 0)
                lines.Add($"Failures: {string.Join(" ", failures)}");
            lines.Add($"Evidence: {(summary.EvidenceSliceIds ?? []).Count} immutable configuration slice(s).");
            lines.Add($"Effective launch: {FormatEffectiveLaunches(summary, ReadEffectiveLaunches(summary, evidenceRecords))}");
            return string.Join(Environment.NewLine, lines);
        }
        catch (JsonException)
        {
            return string.Empty;
        }
    }

    private static string? ReadLabRunId(EmpiricalExperience experience)
    {
        foreach (var json in new[] { experience.ActionJson, experience.ContextJson })
        {
            try
            {
                using var document = JsonDocument.Parse(json);
                var root = document.RootElement;
                if (root.TryGetProperty("runId", out var runId)
                    && runId.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(runId.GetString()))
                    return runId.GetString();

                // Start/failure snapshots use the snapshot's durable `id`, while
                // completion summaries and evidence slices use `runId`. The
                // definition marker keeps a context definition's own id out of
                // execution grouping.
                if (root.TryGetProperty("definition", out var definition)
                    && definition.ValueKind == JsonValueKind.Object
                    && root.TryGetProperty("id", out var snapshotId)
                    && snapshotId.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(snapshotId.GetString()))
                    return snapshotId.GetString();
            }
            catch (JsonException) { }
        }
        return null;
    }

    public static string? GetLabRunId(EmpiricalExperience experience) => ReadLabRunId(experience);

    private static LabRunCompletionSummary? TryReadSummary(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("runId", out var runId)
                || runId.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(runId.GetString())
                || !root.TryGetProperty("comparisons", out var comparisons)
                || comparisons.ValueKind != JsonValueKind.Array
                || !root.TryGetProperty("evidenceSliceIds", out var evidenceSliceIds)
                || evidenceSliceIds.ValueKind != JsonValueKind.Array)
                return null;

            var summary = JsonSerializer.Deserialize<LabRunCompletionSummary>(json,
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            return summary is { RunId.Length: > 0 } ? summary : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ReadLabGroupLabel(EmpiricalExperience experience)
    {
        if (!string.Equals(experience.Domain, EmpiricalExperienceDomains.LabRun, StringComparison.Ordinal))
            return null;
        var summary = TryReadSummary(experience.ActionJson);
        if (!string.IsNullOrWhiteSpace(summary?.ExperimentName))
            return summary.ExperimentName;
        try
        {
            using var document = JsonDocument.Parse(experience.ActionJson);
            if (document.RootElement.TryGetProperty("definition", out var definition)
                && definition.ValueKind == JsonValueKind.Object
                && definition.TryGetProperty("name", out var name)
                && name.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(name.GetString()))
                return name.GetString();
        }
        catch (JsonException) { }
        return "Lab experiment";
    }

    internal static IReadOnlyList<LabComparison> ReadDetailedComparisons(
        LabRunCompletionSummary summary, IReadOnlyList<EmpiricalExperience> evidenceRecords)
    {
        if (summary.DetailedComparisons is { Count: > 0 } detailed)
            return detailed;

        var ids = summary.ComparisonEvidenceIds.ToHashSet(StringComparer.Ordinal);
        return evidenceRecords
            .Where(record => ids.Count == 0 || ids.Contains(record.Id))
            .Select(record => TryReadComparisonEvidence(record.ActionJson))
            .Where(comparison => comparison is not null)
            .Select(comparison => comparison!)
            .ToArray();
    }

    internal static IReadOnlyDictionary<string, EffectiveLaunchObservation> ReadEffectiveLaunches(
        LabRunCompletionSummary summary, IReadOnlyList<EmpiricalExperience> evidenceRecords)
    {
        if (summary.EffectiveLaunches.Count > 0)
            return summary.EffectiveLaunches;

        var ids = summary.EffectiveLaunchEvidenceIds.ToHashSet(StringComparer.Ordinal);
        return evidenceRecords
            .Where(record => ids.Count == 0 || ids.Contains(record.Id))
            .Select(record => TryReadEffectiveLaunchEvidence(record.ActionJson))
            .Where(evidence => evidence is not null)
            .Select(evidence => evidence!)
            .ToDictionary(evidence => evidence.ConfigurationId, evidence => evidence.Observation,
                StringComparer.Ordinal);
    }

    private static LabComparison? TryReadComparisonEvidence(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("comparison", out var comparison)
                || comparison.ValueKind != JsonValueKind.Object)
                return null;
            return JsonSerializer.Deserialize<LabRunComparisonEvidence>(json,
                new JsonSerializerOptions(JsonSerializerDefaults.Web))?.Comparison;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static LabRunEffectiveLaunchEvidence? TryReadEffectiveLaunchEvidence(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("observation", out var observation)
                || observation.ValueKind != JsonValueKind.Object)
                return null;
            return JsonSerializer.Deserialize<LabRunEffectiveLaunchEvidence>(json,
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string ShortId(string value) => value.Length <= 8 ? value : value[..8];

    private static string FormatStatus(LabRunStatus status) => status switch
    {
        LabRunStatus.PartiallySucceeded => "Partially succeeded",
        LabRunStatus.Inconclusive => "Inconclusive",
        _ => status.ToString()
    };

    private static string FormatConfigurations(IReadOnlyDictionary<string, LabConfiguration> configurations,
        IReadOnlyList<LabComparisonDecision> comparisons, IReadOnlyList<LabConfiguration>? configured)
    {
        var ids = comparisons.SelectMany(item => new[] { item.BaselineConfigurationId, item.CandidateConfigurationId })
            .Distinct(StringComparer.Ordinal).ToArray();
        if (ids.Length == 0)
            ids = (configured ?? []).Select(item => item.Id).Distinct(StringComparer.Ordinal).ToArray();
        return ids.Length == 0 ? "No configuration comparisons were recorded" : string.Join(", ", ids.Select(Label));

        string Label(string id) => configurations.TryGetValue(id, out var configuration)
            ? $"{configuration.Label} ({id})" : id;
    }

    private static string FormatComparison(LabComparisonDecision comparison,
        IReadOnlyDictionary<string, LabConfiguration> configurations)
    {
        var baseline = configurations.TryGetValue(comparison.BaselineConfigurationId, out var baselineConfiguration)
            ? baselineConfiguration.Label : comparison.BaselineConfigurationId;
        var candidate = configurations.TryGetValue(comparison.CandidateConfigurationId, out var candidateConfiguration)
            ? candidateConfiguration.Label : comparison.CandidateConfigurationId;
        return $"{baseline} vs {candidate}: " + (comparison.CanShowHeadlineDelta
            ? $"correctness passed; {comparison.Equivalence.Detail}"
            : comparison.RefusalReason);
    }

    private static string FormatEffectiveLaunches(
        LabRunCompletionSummary summary,
        IReadOnlyDictionary<string, EffectiveLaunchObservation> effectiveLaunches)
    {
        var configurations = summary.Configurations ?? [];
        if (configurations.Count == 0)
            return "Unknown for every configuration; Apply is unavailable.";

        return string.Join("; ", configurations.Select(configuration =>
        {
            if (!effectiveLaunches.TryGetValue(configuration.Id, out var observation))
                return $"{configuration.Id}: Unknown";
            var state = observation.IsAuditable ? "auditable" : "not auditable";
            return $"{configuration.Id}: {state}, context {Field(observation, "context")}, GPU {Field(observation, "gpu_layers")}, slots {Field(observation, "slots")}, {Process(observation)}";
        }));

        static string Field(EffectiveLaunchObservation observation, string name) =>
            observation.Fields.FirstOrDefault(field => field.Field == name)?.EffectiveValue ?? "Unknown";

        static string Process(EffectiveLaunchObservation observation) => observation.Process is { } process
            ? $"PID {process.ProcessId}, argv {string.Join(" ", process.Arguments)}"
            : "PID Unknown, argv Unknown";
    }

    private static string FormatComparison(LabComparison comparison,
        IReadOnlyDictionary<string, LabConfiguration> configurations)
    {
        if (!comparison.CanShowHeadlineDelta)
            return $"{Label(comparison.BaselineConfigurationId)} vs {Label(comparison.CandidateConfigurationId)}: {comparison.RefusalReason}";

        var deltas = comparison.BaselineMetrics.Join(comparison.CandidateMetrics,
                baseline => baseline.MetricId, candidate => candidate.MetricId,
                (baseline, candidate) => FormatDelta(baseline, candidate))
            .Where(delta => delta.Length > 0).ToArray();
        return $"{Label(comparison.BaselineConfigurationId)} vs {Label(comparison.CandidateConfigurationId)}: correctness passed; {comparison.Equivalence.Detail}" +
            (deltas.Length == 0 ? string.Empty : $" Measurements: {string.Join("; ", deltas)}.");

        string Label(string id) => configurations.TryGetValue(id, out var configuration)
            ? configuration.Label : id;
    }

    private static string FormatDelta(LabMetricSummary baseline, LabMetricSummary candidate)
    {
        if (baseline.Median is not { } before || candidate.Median is not { } after)
            return string.Empty;
        var delta = after - before;
        return $"{candidate.MetricId}: {before:0.##} to {after:0.##} {candidate.Unit} ({delta:+0.##;-0.##;0})";
    }
}

public sealed class LabResultSummaryViewModel
{
    public LabResultSummaryViewModel(EmpiricalExperience experience, LabRunCompletionSummary summary,
        IReadOnlyList<EmpiricalExperience> evidenceRecords)
    {
        RunId = summary.RunId;
        ExperimentLabel = string.IsNullOrWhiteSpace(summary.ExperimentName) ? "Lab experiment" : summary.ExperimentName;
        ModelLabel = !string.IsNullOrWhiteSpace(summary.ModelIdentityLabel)
            ? summary.ModelIdentityLabel
            : evidenceRecords.Select(ReadModelIdentityLabel).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))
                ?? (!string.IsNullOrWhiteSpace(experience.ModelFingerprint)
                    ? $"Recorded identity {ShortId(experience.ModelFingerprint)}"
                    : "Not recorded");
        ResultStatus = FormatStatus(summary.Status);
        StartedLabel = summary.StartedAtUtc == default ? "Not recorded" : summary.StartedAtUtc.ToLocalTime().ToString("g");
        CompletedLabel = summary.CompletedAtUtc is { } completed ? completed.ToLocalTime().ToString("g") : "Not recorded";
        EvidenceLabel = summary.EvidenceSliceIds.Count == 1
            ? "1 immutable configuration slice"
            : $"{summary.EvidenceSliceIds.Count} immutable configuration slices";
        var failures = summary.Failures ?? [];
        FailuresLabel = failures.Count == 0 ? string.Empty : string.Join(" ", failures);

        var configurations = (summary.Configurations ?? []).ToDictionary(item => item.Id, StringComparer.Ordinal);
        var decisions = summary.Comparisons ?? [];
        var comparisons = ExperienceRowViewModel.ReadDetailedComparisons(summary, evidenceRecords) is { Count: > 0 } detailed
            ? detailed.Select(comparison => new LabResultComparisonViewModel(comparison, configurations)).ToArray()
            : decisions
                .Select(decision => new LabResultComparisonViewModel(ToComparison(decision), configurations))
                .ToArray();
        Comparisons = comparisons;
        TestedConfigurations = FormatConfigurations(configurations, decisions, summary.Configurations);
        EffectiveLaunchLabel = FormatEffectiveLaunches(summary,
            ExperienceRowViewModel.ReadEffectiveLaunches(summary, evidenceRecords));

        var eligible = comparisons
            .Where(comparison => comparison.IsEligible)
            .Select(comparison => comparison.CandidateLabel)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        RecommendationLabel = eligible.Length switch
        {
            0 => "No recommendation: no correctness-eligible candidate conclusion was established.",
            1 => $"Recommended for review: {eligible[0]} is the only correctness-eligible candidate.",
            _ => "No automatic winner: multiple correctness-eligible candidates remain for review."
        };
    }

    public string RunId { get; }
    public string RunIdentityLabel => $"Run {RunId}";
    public string ExperimentLabel { get; }
    public string ModelLabel { get; }
    public string ResultStatus { get; }
    public string StartedLabel { get; }
    public string CompletedLabel { get; }
    public string TestedConfigurations { get; }
    public string RecommendationLabel { get; }
    public string FailuresLabel { get; }
    public bool HasFailures => FailuresLabel.Length > 0;
    public string EvidenceLabel { get; }
    public string EffectiveLaunchLabel { get; }
    public IReadOnlyList<LabResultComparisonViewModel> Comparisons { get; }

    private static LabComparison ToComparison(LabComparisonDecision decision) => new()
    {
        BaselineConfigurationId = decision.BaselineConfigurationId,
        CandidateConfigurationId = decision.CandidateConfigurationId,
        IsControlled = decision.IsControlled,
        FingerprintDifferences = decision.FingerprintDifferences,
        Equivalence = decision.Equivalence,
        CorrectnessPassed = decision.CorrectnessPassed,
        CanShowHeadlineDelta = decision.CanShowHeadlineDelta,
        RefusalReason = decision.RefusalReason
    };

    private static string FormatEffectiveLaunches(
        LabRunCompletionSummary summary,
        IReadOnlyDictionary<string, EffectiveLaunchObservation> effectiveLaunches)
    {
        var configurations = summary.Configurations ?? [];
        if (configurations.Count == 0)
            return "Unknown for every configuration; Apply is unavailable.";

        return string.Join("; ", configurations.Select(configuration =>
        {
            if (!effectiveLaunches.TryGetValue(configuration.Id, out var observation))
                return $"{configuration.Id}: Unknown";
            var state = observation.IsAuditable ? "auditable" : "not auditable";
            return $"{configuration.Id}: {state}, context {Field(observation, "context")}, GPU {Field(observation, "gpu_layers")}, slots {Field(observation, "slots")}, {Process(observation)}";
        }));

        static string Field(EffectiveLaunchObservation observation, string name) =>
            observation.Fields.FirstOrDefault(field => field.Field == name)?.EffectiveValue ?? "Unknown";

        static string Process(EffectiveLaunchObservation observation) => observation.Process is { } process
            ? $"PID {process.ProcessId}, argv {string.Join(" ", process.Arguments)}"
            : "PID Unknown, argv Unknown";
    }

    private static string? ReadModelIdentityLabel(EmpiricalExperience experience)
    {
        if (!string.Equals(experience.Domain, EmpiricalExperienceDomains.LabRun, StringComparison.Ordinal))
            return null;

        try
        {
            using var document = JsonDocument.Parse(experience.ActionJson);
            if (!document.RootElement.TryGetProperty("definition", out _))
                return null;

            var run = JsonSerializer.Deserialize<LabRunSnapshot>(experience.ActionJson,
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            var model = run?.Definition?.ProfileFingerprint?.Model;
            return model is null ? null : DescribeModelIdentity(model);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? DescribeModelIdentity(ModelIdentityV2 model)
    {
        if (!string.IsNullOrWhiteSpace(model.ManifestIdentity))
            return Truncate(model.ManifestIdentity);

        var descriptor = string.Join(" · ", new[] { model.Architecture, model.Quantization }
            .Where(value => !string.IsNullOrWhiteSpace(value)));
        return string.IsNullOrWhiteSpace(descriptor) ? null : Truncate(descriptor);
    }

    private static string FormatConfigurations(IReadOnlyDictionary<string, LabConfiguration> configurations,
        IReadOnlyList<LabComparisonDecision> comparisons, IReadOnlyList<LabConfiguration>? configured)
    {
        var ids = comparisons.SelectMany(item => new[] { item.BaselineConfigurationId, item.CandidateConfigurationId })
            .Distinct(StringComparer.Ordinal).ToArray();
        if (ids.Length == 0)
            ids = (configured ?? []).Select(item => item.Id).Distinct(StringComparer.Ordinal).ToArray();
        return ids.Length == 0 ? "No configuration comparisons were recorded" : string.Join(", ", ids.Select(Label));

        string Label(string id) => configurations.TryGetValue(id, out var configuration)
            ? $"{configuration.Label} ({id})" : id;
    }

    private static string FormatStatus(LabRunStatus status) => status switch
    {
        LabRunStatus.PartiallySucceeded => "Partially succeeded",
        LabRunStatus.Inconclusive => "Inconclusive",
        _ => status.ToString()
    };

    private static string ShortId(string value) => value.Length <= 12 ? value : value[..12];
    private static string Truncate(string value) => value.Length <= 128 ? value : value[..125] + "...";
}
