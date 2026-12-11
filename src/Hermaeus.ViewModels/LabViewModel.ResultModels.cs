using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Hermaeus.Services;
using System.Text;
using System.Text.Json;

namespace Hermaeus.ViewModels;

public sealed class LabResultComparisonViewModel
{
    public LabResultComparisonViewModel(LabComparison comparison,
        IReadOnlyDictionary<string, LabConfiguration> configurations)
    {
        BaselineLabel = configurations.TryGetValue(comparison.BaselineConfigurationId, out var baseline)
            ? baseline.Label : comparison.BaselineConfigurationId;
        CandidateLabel = configurations.TryGetValue(comparison.CandidateConfigurationId, out var candidate)
            ? candidate.Label : comparison.CandidateConfigurationId;
        ConfigurationLabel = $"{BaselineLabel} vs {CandidateLabel}";
        ThroughputLabel = FormatMetricPair(
            comparison.BaselineMetrics.FirstOrDefault(metric => metric.MetricId == "decode.tokens_per_second"),
            comparison.CandidateMetrics.FirstOrDefault(metric => metric.MetricId == "decode.tokens_per_second"));
        RamLabel = FormatMemoryPair(comparison.BaselineMetrics, comparison.CandidateMetrics,
            "memory.ram.observed", "memory.ram.predicted");
        VramLabel = FormatMemoryPair(comparison.BaselineMetrics, comparison.CandidateMetrics,
            "memory.gpu.observed", "memory.gpu.predicted");
        IsEligible = comparison.CanShowHeadlineDelta;
        CorrectnessLabel = comparison.CorrectnessPassed
            ? "Passed"
            : comparison.Equivalence.State == LabEquivalenceState.Different ? "Failed" : "Not established";
        CorrectnessDetail = comparison.CanShowHeadlineDelta
            ? comparison.Equivalence.Detail
            : comparison.RefusalReason;
    }

    public string BaselineLabel { get; }
    public string CandidateLabel { get; }
    public string ConfigurationLabel { get; }
    public string ThroughputLabel { get; }
    public string RamLabel { get; }
    public string VramLabel { get; }
    public bool IsEligible { get; }
    public string CorrectnessLabel { get; }
    public string CorrectnessDetail { get; }

    private static string FormatMetricPair(LabMetricSummary? baseline, LabMetricSummary? candidate)
    {
        var before = baseline?.Median;
        var after = candidate?.Median;
        if (before is null && after is null)
            return "Unknown";

        var unit = candidate?.Unit ?? baseline?.Unit ?? string.Empty;
        var result = $"{FormatNumber(before)} -> {FormatNumber(after)} {unit}".TrimEnd();
        if (before is { } beforeValue && after is { } afterValue)
        {
            var delta = afterValue - beforeValue;
            var percentage = beforeValue > 0 ? $", {delta / beforeValue:+0.0%;-0.0%;0.0%}" : string.Empty;
            result += $" ({delta:+0.##;-0.##;0} {unit}{percentage})".TrimEnd();
        }
        return result;
    }

    private static string FormatMemoryPair(IReadOnlyList<LabMetricSummary> baselineMetrics,
        IReadOnlyList<LabMetricSummary> candidateMetrics, string observedId, string predictedId)
    {
        var before = SelectMemory(baselineMetrics, observedId, predictedId);
        var after = SelectMemory(candidateMetrics, observedId, predictedId);
        if (before.Value is null && after.Value is null)
            return "Unknown";

        var result = $"{FormatNumber(before.Value)} -> {FormatNumber(after.Value)} GiB";
        if (before.Value is { } beforeValue && after.Value is { } afterValue)
        {
            var delta = afterValue - beforeValue;
            var percentage = beforeValue > 0 ? $", {delta / beforeValue:+0.0%;-0.0%;0.0%}" : string.Empty;
            result += $" ({delta:+0.##;-0.##;0} GiB{percentage})";
        }

        var source = before.Source == after.Source
            ? before.Source
            : $"{before.Source} -> {after.Source}";
        return string.IsNullOrWhiteSpace(source) ? result : $"{result}; {source}";
    }

    private static (double? Value, string Source) SelectMemory(IReadOnlyList<LabMetricSummary> metrics,
        string observedId, string predictedId)
    {
        var observed = metrics.FirstOrDefault(metric => metric.MetricId == observedId);
        if (observed is not null && (observed.Maximum ?? observed.Median) is { } observedValue)
            return (observedValue / 1024 / 1024 / 1024, "observed peak");

        var predicted = metrics.FirstOrDefault(metric => metric.MetricId == predictedId);
        return predicted?.Median is { } predictedValue
            ? (predictedValue / 1024 / 1024 / 1024, "predicted")
            : (null, string.Empty);
    }

    private static string FormatNumber(double? value) => value?.ToString("0.##") ?? "Unknown";
}

public sealed class LabRecipeRowViewModel
{
    public LabRecipeRowViewModel(LabRecipePlan plan) => Plan = plan;
    public LabRecipePlan Plan { get; }
    public string Label => Plan.Label;
    public string AvailabilityLabel => LabPresentationText.CapabilityState(Plan.Availability);
    public string AvailabilityHint => LabPresentationText.CapabilityHint(Plan.Availability);
    public string Detail => Plan.AvailabilityDetail;
    public string CandidateLabel => $"Baseline + {Plan.Candidates.Count} candidate(s), max {Plan.MaximumRunCount} runs";
    public string BaselineLabel => $"Baseline: context {Plan.Baseline.ContextSize:N0}, {Plan.Baseline.Threads} thread(s), {Plan.Baseline.Slots} slot(s)";
    public string RequiredCapabilitiesLabel => Plan.RequiredCapabilityIds.Count == 0
        ? "Required runtime capabilities: none"
        : $"Required runtime capabilities: {string.Join(", ", Plan.RequiredCapabilityIds)}";
    public bool CanRun => Plan.Availability == CapabilityState.Available;
}
