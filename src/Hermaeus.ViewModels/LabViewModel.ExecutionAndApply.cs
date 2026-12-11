using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Hermaeus.Services;
using System.Text;
using System.Text.Json;

namespace Hermaeus.ViewModels;

public partial class LabViewModel
{
    [RelayCommand(CanExecute = nameof(CanStartRun))]
    private async Task FreezeAndStartAsync()
    {
        if (_experiments is null)
        {
            StatusMessage = "Lab experiments are unavailable in this session.";
            return;
        }
        if (SelectedServer is null)
        {
            StatusMessage = "Select a configured Chat server before starting a Lab run.";
            return;
        }
        if (IsRunActive || IsRecipeRunning)
        {
            StatusMessage = "Another Lab run is already active.";
            return;
        }
        var source = SelectedServer;
        var baseline = ConfigurationFrom(source, "baseline", "Baseline");
        var candidate = baseline with { Id = "candidate-1", Label = "Candidate", ContextSize = CandidateContextSize };
        var experimentName = ExperimentName;
        IsBusy = true;
        try
        {
            if (_suspendedSourceServers.Count == 0)
                RestoreStatus = "Not required";
            await SuspendSelectedSourceAsync(source);
            var definition = await _experiments.CreateDefinitionAsync(
                experimentName, "isolated-runtime-v1", source, baseline, [candidate], 1,
                LabCorrectnessRequirement.ExactEquivalence);
            DefinitionPreview = definition.CanonicalJson();
            _currentRun = await _experiments.StartAsync(definition, source);
            RunStatus = _currentRun.Status.ToString();
            IsRunActive = _currentRun.Status == LabRunStatus.Running;
            RuntimeIsolation = _currentRun.TemporaryPort is int port
                ? $"Dedicated loopback runtime on 127.0.0.1:{port}. Saved Services settings are unchanged."
                : _currentRun.Failures.FirstOrDefault() ?? "The isolated runtime did not start.";
            var failureMessage = _currentRun.Status == LabRunStatus.Failed
                ? $"Lab run failed: {_currentRun.Failures.FirstOrDefault() ?? "The isolated runtime did not start."}"
                : null;
            await RefreshEvidenceCoreAsync(failureMessage);
            if (!IsRunActive)
                await RestoreSuspendedSourceAsync();
        }
        catch (Exception ex)
        {
            RunStatus = "Failed";
            StatusMessage = $"Lab run failed: {ex.Message}";
            _toasts.Show("Could not start Lab run", ex.Message, ToastKind.Error, 5000);
            await CancelActiveRunAfterFailureAsync();
            await RestoreSuspendedSourceAsync();
        }
        finally { IsBusy = false; }
    }

    private async Task CancelActiveRunAfterFailureAsync()
    {
        if (_experiments is null || !IsRunActive || _currentRun?.Status != LabRunStatus.Running)
            return;

        try
        {
            _currentRun = await _experiments.CancelAsync(_currentRun.Id);
            ShowCompletedRun(_currentRun);
        }
        catch (Exception ex)
        {
            _toasts.Show("Could not clean up failed Lab run", ex.Message, ToastKind.Warning, 7000);
        }
    }

    private async Task RefreshEvidenceCoreAsync(string? statusMessage = null)
    {
        var query = new EmpiricalExperienceQuery
        {
            Domain = Choice(DomainFilter), ProjectId = Text(ProjectFilter), WorkspaceFingerprint = Text(WorkspaceFilter),
            ModelFingerprint = Text(ModelFilter), RuntimeFingerprint = Text(RuntimeFilter),
            Outcome = ParseChoice<NormalizedOutcome>(OutcomeFilter), Origin = ParseChoice<EvidenceOrigin>(OriginFilter),
            Status = ParseChoice<EmpiricalExperienceStatus>(StatusFilter),
            CreatedFromUtc = CreatedFrom?.UtcDateTime, CreatedToUtc = CreatedTo?.UtcDateTime, Limit = 500
        };
        var rows = await _store.QueryAsync(query);
        HasAnyEvidence = rows.Count > 0 || (await _store.QueryAsync(new EmpiricalExperienceQuery { Limit = 1 })).Count > 0;
        // Rebuilding the ItemsSource does not reliably clear a two-way ListBox
        // selection. Clear it explicitly so the first newly-created row always
        // hydrates every selected-result binding, including nested result data.
        SelectedExperience = null;
        Experiences.Clear();
        foreach (var group in rows.GroupBy(row => EvidenceExecutionKey(row), StringComparer.Ordinal))
        {
            Experiences.Add(new ExperienceRowViewModel(group.ToArray()));
        }
        SelectedExperience = Experiences.FirstOrDefault();
        OnPropertyChanged(nameof(EvidenceEmptyState));
        OnPropertyChanged(nameof(EvidenceEmptyHint));
        StatusMessage = statusMessage ?? (rows.Count == 0
            ? "No evidence matches these filters."
            : $"{Experiences.Count} execution/result entry(ies) from {rows.Count} persisted evidence record(s).");

        static string EvidenceExecutionKey(EmpiricalExperience row) =>
            row.Domain == EmpiricalExperienceDomains.LabRun
            && ExperienceRowViewModel.GetLabRunId(row) is { } runId
                ? $"lab:{runId}"
                : $"experience:{row.Id}";
    }

    [RelayCommand]
    private async Task CompleteRunAsync()
    {
        if (_experiments is null || _currentRun?.Status != LabRunStatus.Running) return;
        try
        {
            var fingerprint = _currentRun.Definition.ProfileFingerprint;
            var observation = new LabObservation
            {
                RunId = _currentRun.Id, ConfigurationId = _currentRun.Definition.Baseline.Id,
                CaseId = "runtime-start", Repetition = 0, MetricId = "runtime.ready", Value = 1,
                Unit = "boolean", Source = "isolated-runtime-health", Trust = "TrustedRuntime",
                RuntimeFingerprint = fingerprint.Runtime.StableId, ModelFingerprint = fingerprint.Model.StableId,
                HardwareFingerprint = fingerprint.Hardware.StableId,
                ConfigurationFingerprint = _currentRun.Definition.ConfigurationFingerprints[_currentRun.Definition.Baseline.Id]
            };
            _currentRun = await _experiments.CompleteAsync(_currentRun.Id, [observation], []);
            ShowCompletedRun(_currentRun);
            await RefreshAsync();
            await RestoreSuspendedSourceAsync();
            PublishLongOperationCompletion();
        }
        catch (Exception ex) { _toasts.Show("Could not complete Lab run", ex.Message, ToastKind.Error, 5000); }
    }

    [RelayCommand]
    private async Task CancelRunAsync()
    {
        if (_experiments is null || _currentRun is null || !IsRunActive) return;
        try
        {
            _currentRun = await _experiments.CancelAsync(_currentRun.Id);
            ShowCompletedRun(_currentRun);
            await RefreshAsync();
            await RestoreSuspendedSourceAsync();
            PublishLongOperationCompletion();
        }
        catch (Exception ex) { _toasts.Show("Could not cancel Lab run", ex.Message, ToastKind.Error, 5000); }
    }

    [RelayCommand]
    private async Task ReviewApplyAsync()
    {
        var run = GetReviewRun();
        if (_experiments is null || run is null)
        {
            ApplyReviewSummary = "This historical evidence is read-only. Review the current in-memory run before applying settings.";
            OnPropertyChanged(nameof(CanConfirmApply));
            OnPropertyChanged(nameof(ApplyStateLabel));
            return;
        }
        try
        {
            var candidateId = run.Comparisons
                .FirstOrDefault(comparison => comparison.CanShowHeadlineDelta)?.CandidateConfigurationId
                ?? run.Definition.Candidates.FirstOrDefault()?.Id;
            if (candidateId is null)
            {
                ApplyReviewSummary = "The completed Lab run has no candidate to review.";
                OnPropertyChanged(nameof(CanConfirmApply));
                OnPropertyChanged(nameof(ApplyStateLabel));
                return;
            }

            _applyReview = _experiments.CreateApplyReview(run.Id, candidateId);
            _reviewRecommendationId = null;
            try
            {
                if (_recommendationDerivation is not null && _recommendationApplication is not null
                    && _settings is not null && _settings.Settings.ManagedServers.FirstOrDefault(server => server.Id == run.Definition.TargetServerId) is { } current
                    && run.Definition.Candidates.FirstOrDefault(candidate => candidate.Id == candidateId) is { } candidate
                    && run.Comparisons.FirstOrDefault(comparison => comparison.CandidateConfigurationId == candidateId) is { } comparison
                    && comparison.CanShowHeadlineDelta)
                {
                    var proposed = _settings.Settings.Clone().ManagedServers.First(server => server.Id == current.Id);
                    LabConfigurationMapper.ApplyTo(proposed, candidate);
                    var currentIdentity = ConfigurationIdentityFactory.Create(current);
                    var evaluatedAt = run.CompletedAtUtc ?? DateTime.UtcNow;
                    var evidenceId = string.IsNullOrWhiteSpace(run.CompletionEvidenceId)
                        ? $"lab-completion-{run.Id}"
                        : run.CompletionEvidenceId;
                    var recommendation = await _recommendationDerivation.DeriveAsync(new RecommendationProposal(
                        RecommendationKind.RuntimeConfiguration,
                        current.Id,
                        currentIdentity.StableId,
                        ManagedServerRecommendationPatch.Create(current.Id, current, proposed),
                        [new RecommendationEvidenceReference(
                            evidenceId,
                            "lab-correctness-gated-comparison",
                            Required: true,
                            run.Definition.ProfileFingerprint.Completeness == IdentityCompleteness.Complete
                                ? CapabilityState.Available : CapabilityState.Unknown,
                            evaluatedAt,
                            TimeSpan.FromDays(30))],
                        [new RecommendationCondition("candidate", candidate.Id),
                            new RecommendationCondition("correctness", "passed")],
                        [new RecommendationTradeoff("restart", "requires-explicit-restart")],
                        "review-lab-winner",
                        1,
                        "lab-correctness-gated-winner",
                        evaluatedAt,
                        currentIdentity.Completeness == IdentityCompleteness.Complete,
                        TargetExists: true,
                        RequiredEvidenceRevoked: false,
                        Contradicted: false,
                        RequiredEvidenceExpired: false,
                        MinimumFactsComplete: run.Definition.ProfileFingerprint.Completeness == IdentityCompleteness.Complete,
                        Actionable: true,
                        ExpiresAtUtc: evaluatedAt.AddDays(30)));
                    if (recommendation.Eligibility == RecommendationEligibility.Actionable)
                        _reviewRecommendationId = recommendation.Id;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or JsonException)
            {
                _reviewRecommendationId = null;
            }
            ApplyReviewSummary = _applyReview.CanApply
                ? "Review ready. No settings have been saved." + Environment.NewLine
                    + string.Join(Environment.NewLine, _applyReview.Changes.Select(change => $"{change.Field}: {change.CurrentValue} -> {change.ProposedValue}"))
                    + (_reviewRecommendationId is null ? string.Empty : Environment.NewLine + $"Recommendation {_reviewRecommendationId} is ready for explicit Apply.")
                : _applyReview.RefusalReason;
            OnPropertyChanged(nameof(CanConfirmApply));
            OnPropertyChanged(nameof(ApplyStateLabel));
        }
        catch (Exception ex)
        {
            _applyReview = null;
            OnPropertyChanged(nameof(CanConfirmApply));
            OnPropertyChanged(nameof(ApplyStateLabel));
            _toasts.Show("Could not review Lab result", ex.Message, ToastKind.Error, 5000);
        }
    }

    [RelayCommand]
    private async Task ConfirmApplyAsync()
    {
        var review = _applyReview;
        var selectedRunId = SelectedExperience?.LabRunId;
        if (_experiments is null || review?.CanApply != true || ConfirmApply is null
            || !await ConfirmApply(review)) return;

        if (!ReferenceEquals(_applyReview, review)
            || !string.Equals(SelectedExperience?.LabRunId, selectedRunId, StringComparison.Ordinal))
        {
            ApplyReviewSummary = "The selected evidence changed while Apply was being confirmed. Review the current selection again.";
            OnPropertyChanged(nameof(CanConfirmApply));
            OnPropertyChanged(nameof(ApplyStateLabel));
            return;
        }

        try
        {
            if (_reviewRecommendationId is not null && _recommendationApplication is not null)
            {
                var result = await _recommendationApplication.ApplyAsync(_reviewRecommendationId);
                if (!result.Succeeded)
                    throw new InvalidOperationException(result.Message);
                AppliedRecommendationId = _reviewRecommendationId;
            }
            else
            {
                await _experiments.ApplyAsync(review);
            }
            ApplyReviewSummary = "Reviewed fields were saved through the normal Settings flow.";
            _applyReview = null;
            _reviewRecommendationId = null;
            OnPropertyChanged(nameof(CanConfirmApply));
            OnPropertyChanged(nameof(CanUndoAppliedRecommendation));
            OnPropertyChanged(nameof(ApplyStateLabel));
        }
        catch (Exception ex) { _toasts.Show("Could not apply Lab result", ex.Message, ToastKind.Error, 5000); }
    }

    [RelayCommand]
    private async Task UndoAppliedRecommendationAsync()
    {
        if (_recommendationApplication is null || string.IsNullOrWhiteSpace(AppliedRecommendationId))
            return;
        try
        {
            var result = await _recommendationApplication.UndoAsync(AppliedRecommendationId);
            if (!result.Succeeded)
                throw new InvalidOperationException(result.Message);
            AppliedRecommendationId = string.Empty;
            ApplyReviewSummary = "The reviewed settings were restored. Any running server remains unchanged.";
            OnPropertyChanged(nameof(CanUndoAppliedRecommendation));
            OnPropertyChanged(nameof(ApplyStateLabel));
        }
        catch (Exception ex) { _toasts.Show("Could not undo Lab result", ex.Message, ToastKind.Error, 5000); }
    }

    private LabRunSnapshot? GetReviewRun()
    {
        if (_experiments is null)
            return null;

        var selectedRunId = SelectedExperience?.LabRunId;
        return selectedRunId is not null
            ? _experiments.GetRun(selectedRunId)
            : _currentRun;
    }

    private void ShowCompletedRun(LabRunSnapshot run)
    {
        RunStatus = run.Status.ToString();
        IsRunActive = false;
        HasRunProgress = true;
        ProgressExperimentName = run.Definition.Name;
        ProgressCandidateLabel = "Finalizing";
        ProgressCandidatePosition = $"{run.Definition.Candidates.Count + 1} of {run.Definition.Candidates.Count + 1}";
        ProgressStage = run.Status.ToString();
        ProgressRemaining = 0;
        ProgressPercent = 100;
        OnPropertyChanged(nameof(CanReviewCurrentRun));
        RuntimeIsolation = "The dedicated Lab runtime is stopped and its ownership record is cleaned up.";
        EffectiveLaunchSummary = FormatEffectiveLaunches(run);
        ComparisonSummary = run.Comparisons.Count == 0
            ? "No controlled comparison was produced."
                : string.Join(Environment.NewLine, run.Comparisons.Select(comparison => comparison.CanShowHeadlineDelta
                ? $"{comparison.CandidateConfigurationId}: controlled and correctness-gated"
                : $"{comparison.CandidateConfigurationId}: {comparison.RefusalReason}"));
    }

    private void ApplyRunProgress(LabRunProgress progress)
    {
        ProgressExperimentName = progress.ExperimentName;
        ProgressCandidateLabel = progress.CandidateLabel;
        ProgressCandidatePosition = progress.CandidateTotal > 0
            ? $"{Math.Clamp(progress.CandidateIndex, 0, progress.CandidateTotal)} of {progress.CandidateTotal}"
            : string.Empty;
        ProgressStage = progress.Stage;
        ProgressCompleted = Math.Max(0, progress.Completed);
        ProgressTotal = Math.Max(0, progress.Total);
        ProgressRemaining = Math.Max(0, progress.Remaining);
        ProgressPercent = progress.Percent;
        HasRunProgress = true;
        if (progress.TerminalStatus is { } terminal)
            RunStatus = terminal.ToString();
        else if (IsRecipeRunning)
            RunStatus = LabRunStatus.Running.ToString();
    }

    private static string FormatEffectiveLaunches(LabRunSnapshot run)
    {
        var configurations = run.Definition.Candidates.Prepend(run.Definition.Baseline).ToArray();
        if (configurations.Length == 0)
            return "Effective launch evidence: Unknown; Apply is unavailable.";

        return "Effective launch evidence: " + string.Join("; ", configurations.Select(configuration =>
        {
            if (!run.EffectiveLaunches.TryGetValue(configuration.Id, out var observation))
                return $"{configuration.Id}=Unknown";
            var state = observation.IsAuditable ? "auditable" : "not auditable";
            return $"{configuration.Id}={state}, context {Field(observation, "context")}, GPU {Field(observation, "gpu_layers")}, slots {Field(observation, "slots")}, {Process(observation)}";
        }));

        static string Field(EffectiveLaunchObservation observation, string name) =>
            observation.Fields.FirstOrDefault(field => field.Field == name)?.EffectiveValue ?? "Unknown";

        static string Process(EffectiveLaunchObservation observation) => observation.Process is { } process
            ? $"PID {process.ProcessId}, argv {string.Join(" ", process.Arguments)}"
            : "PID Unknown, argv Unknown";
    }

    private void PublishLongOperationCompletion()
    {
        _ = _audioFeedback?.PublishAsync(AudioFeedbackEventKind.LongOperationCompleted);
    }

    private static string BuildTradeoffSummary(LabRunSnapshot run)
    {
        if (run.Comparisons.Count == 0) return "No candidate comparison completed.";
        var summaries = run.Comparisons.Select(comparison =>
        {
            var baseline = comparison.BaselineMetrics.FirstOrDefault(metric => metric.MetricId == "decode.tokens_per_second");
            var candidate = comparison.CandidateMetrics.FirstOrDefault(metric => metric.MetricId == "decode.tokens_per_second");
            var speed = baseline?.Median is double before && candidate?.Median is double after
                ? $"decode {before:0.0} -> {after:0.0} tokens/s ({after - before:+0.0;-0.0;0.0}, {Percent(before, after)})"
                : "decode Unknown (a performance delta cannot be calculated)";
            var predictedRam = comparison.CandidateMetrics.FirstOrDefault(metric => metric.MetricId == "memory.ram.predicted")?.Median;
            var observedRam = comparison.CandidateMetrics.FirstOrDefault(metric => metric.MetricId == "memory.ram.observed")?.Maximum;
            var predictedGpu = comparison.CandidateMetrics.FirstOrDefault(metric => metric.MetricId == "memory.gpu.predicted")?.Median;
            var observedGpu = comparison.CandidateMetrics.FirstOrDefault(metric => metric.MetricId == "memory.gpu.observed")?.Maximum;
            var candidateLabel = run.Definition.Candidates.FirstOrDefault(candidate => candidate.Id == comparison.CandidateConfigurationId)?.Label
                ?? comparison.CandidateConfigurationId;
            var prefix = run.Definition.ProtocolId == "prompt-prefix-reuse-v1" ? PrefixSummary(comparison) : string.Empty;
            var eligibility = comparison.CanShowHeadlineDelta
                ? comparison.Equivalence.State == LabEquivalenceState.Equivalent
                    ? "eligible: controlled and equivalent"
                    : "eligible: controlled"
                : $"excluded: {comparison.RefusalReason}";
            return $"{candidateLabel}: {speed}; {prefix}RAM {Bytes(predictedRam)} predicted, {Bytes(observedRam)} observed peak; "
                + $"GPU {Bytes(predictedGpu)} predicted, {Bytes(observedGpu)} observed peak; correctness {comparison.Equivalence.State}; {eligibility}";
        }).ToList();

        var measured = run.Comparisons
            .Select(comparison => (Comparison: comparison, Value: comparison.CandidateMetrics.FirstOrDefault(metric => metric.MetricId == "decode.tokens_per_second")?.Median))
            .Where(value => value.Value.HasValue && value.Comparison.CanShowHeadlineDelta)
            .ToArray();
        if (measured.Length > 1 && measured.Select(value => value.Value!.Value).Max() - measured.Select(value => value.Value!.Value).Min() < 0.05)
            summaries.Add("Measured decode performance is effectively tied across the eligible candidates; no best result is established.");

        var eligible = run.Comparisons
            .Where(comparison => comparison.CanShowHeadlineDelta)
            .Select(comparison => run.Definition.Candidates.FirstOrDefault(candidate => candidate.Id == comparison.CandidateConfigurationId)?.Label
                ?? comparison.CandidateConfigurationId)
            .ToArray();
        summaries.Insert(0, eligible.Length switch
        {
            0 => "Recommendation: none. No correctness-eligible candidate is available.",
            1 => $"Recommendation: {eligible[0]} is the only correctness-eligible candidate. Review before applying.",
            _ => "Recommendation: multiple candidates are eligible; no automatic winner was selected."
        });
        return string.Join(Environment.NewLine, summaries);

        static string Bytes(double? value) => value.HasValue ? $"{value.Value / 1024 / 1024 / 1024:0.00} GiB" : "Unknown";
        static string Percent(double before, double after) => before > 0 ? $"{(after - before) / before:+0.0%;-0.0%;0.0%}" : "percentage Unknown";
        static string PrefixSummary(LabComparison comparison)
        {
            var before = comparison.BaselineMetrics.FirstOrDefault(metric => metric.MetricId == "prompt.milliseconds")?.Median;
            var after = comparison.CandidateMetrics.FirstOrDefault(metric => metric.MetricId == "prompt.milliseconds")?.Median;
            var reused = comparison.CandidateMetrics.FirstOrDefault(metric => metric.MetricId == "prompt.reused.tokens")?.Median;
            var timing = before.HasValue && after.HasValue ? $"prompt {before:0.0} -> {after:0.0} ms" : "prompt timing Unknown";
            var evidence = reused.HasValue ? $"direct reused {reused:0} tokens" : "controlled timing effect; reused tokens Unknown";
            return $"{timing}; {evidence}; ";
        }
    }

    private static LabConfiguration ConfigurationFrom(ServerConfig source, string id, string label)
        => LabConfigurationMapper.FromServer(source, id, label);

    private async Task SuspendSelectedSourceAsync(ServerConfig sourceConfiguration)
    {
        if (_services is null || _suspendedSourceServers.Count > 0)
            return;

        var source = _services.Servers.FirstOrDefault(server => server.Id == sourceConfiguration.Id);
        if (source is null)
            return;

        _suspendedSourceConfigurationFingerprints[source.Id] = JsonSerializer.Serialize(source.BuildConfig());
        _suspendedSourceServers = await _services.SuspendRunningServersAsync([sourceConfiguration.Id]);
        if (_suspendedSourceServers.Count > 0)
        {
            RestoreStatus = "Pending";
            RuntimeIsolation = "The source Chat runtime is stopped and fully unloaded while Lab uses the GPU. It will be restored when the run ends.";
        }
        else
        {
            RestoreStatus = "Not required";
            _suspendedSourceConfigurationFingerprints.Clear();
        }
    }

    private async Task RestoreSuspendedSourceAsync()
    {
        if (_services is null || _suspendedSourceServers.Count == 0)
            return;
        var suspended = _suspendedSourceServers;
        var changed = suspended.Where(id =>
        {
            var server = _services.Servers.FirstOrDefault(item => item.Id == id);
            return server is null
                || !_suspendedSourceConfigurationFingerprints.TryGetValue(id, out var before)
                || !string.Equals(before, JsonSerializer.Serialize(server.BuildConfig()), StringComparison.Ordinal);
        }).ToArray();
        if (changed.Length > 0)
        {
            _toasts.Show("Lab source was not restarted", "The source configuration changed during the run. Review it and start the original runtime manually instead of silently launching a different configuration.", ToastKind.Warning, 7000);
            RestoreStatus = "Blocked: source configuration changed during Lab.";
            RuntimeIsolation = "The source Chat runtime stayed stopped because its configuration changed during Lab. Review Services before restarting it.";
            _suspendedSourceServers = [];
            _suspendedSourceConfigurationFingerprints.Clear();
            return;
        }

        try
        {
            await _services.RestartServersAsync(suspended);
            var failed = suspended.Where(id => _services.Servers.FirstOrDefault(server => server.Id == id)?.IsRunning != true).ToArray();
            if (failed.Length > 0)
                throw new InvalidOperationException($"The source runtime did not return to Running state: {string.Join(", ", failed)}.");
            _suspendedSourceServers = [];
            _suspendedSourceConfigurationFingerprints.Clear();
            RestoreStatus = "Restored";
            RuntimeIsolation = "The isolated Lab runtime was torn down and the original source Chat runtime was restored.";
        }
        catch (Exception ex)
        {
            _toasts.Show("Could not restore Lab source", ex.Message, ToastKind.Warning, 7000);
            RestoreStatus = $"Failed: {ex.Message}";
            RuntimeIsolation = $"The source Chat runtime remains stopped after Lab. Restore failed: {ex.Message}";
        }
    }

    private static string? Choice(string value) => string.Equals(value, "All", StringComparison.Ordinal) ? null : value;
    private static string? Text(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private static T? ParseChoice<T>(string value) where T : struct, Enum =>
        string.Equals(value, "All", StringComparison.Ordinal) ? null : Enum.TryParse<T>(value, out var parsed) ? parsed : null;
}
