using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Hermaeus.Services;
using System.Text;
using System.Text.Json;

namespace Hermaeus.ViewModels;

public partial class LabViewModel : ViewModelBase
{
    private readonly IEmpiricalExperienceStore _store;
    private readonly IToastService _toasts;
    private readonly ILabExperimentService? _experiments;
    private readonly ILabRecipeService? _recipes;
    private readonly ISettingsService? _settings;
    private readonly ServicesViewModel? _services;
    private bool _refreshingServerSelection;
    private readonly RecommendationDerivationService? _recommendationDerivation;
    private readonly RecommendationApplicationService? _recommendationApplication;
    private readonly IAudioFeedbackService? _audioFeedback;
    private string? _reviewRecommendationId;

    public LabViewModel(IEmpiricalExperienceStore store, IToastService toasts)
        : this(store, toasts, null, null, null)
    {
    }

    public LabViewModel(IEmpiricalExperienceStore store, IToastService toasts,
        ILabExperimentService? experiments, ISettingsService? settings, ILabRecipeService? recipes,
        ServicesViewModel? services = null,
        RecommendationDerivationService? recommendationDerivation = null,
        RecommendationApplicationService? recommendationApplication = null,
        IAudioFeedbackService? audioFeedback = null)
    {
        _store = store;
        _toasts = toasts;
        _experiments = experiments;
        _settings = settings;
        _recipes = recipes;
        _services = services;
        _recommendationDerivation = recommendationDerivation;
        _recommendationApplication = recommendationApplication;
        _audioFeedback = audioFeedback;
        if (_services is not null)
            _services.ServerAvailabilityChanged += OnServicesAvailabilityChanged;

        RefreshConfiguredServers();
        if (SelectedServer is not null)
            CandidateContextSize = SelectedServer.ContextSize;
    }

    public UiBoundCollection<ExperienceRowViewModel> Experiences { get; } = [];
    public IReadOnlyList<string> DomainOptions { get; } = ["All", .. EmpiricalExperienceDomains.Initial.OrderBy(x => x)];
    public IReadOnlyList<string> OutcomeOptions { get; } = ["All", .. Enum.GetNames<NormalizedOutcome>()];
    public IReadOnlyList<string> OriginOptions { get; } = ["All", .. Enum.GetNames<EvidenceOrigin>()];
    public IReadOnlyList<string> StatusOptions { get; } = ["All", .. Enum.GetNames<EmpiricalExperienceStatus>()];

    [ObservableProperty] private string _domainFilter = "All";
    [ObservableProperty] private string _outcomeFilter = "All";
    [ObservableProperty] private string _originFilter = "All";
    [ObservableProperty] private string _statusFilter = "All";
    [ObservableProperty] private string _projectFilter = string.Empty;
    [ObservableProperty] private string _workspaceFilter = string.Empty;
    [ObservableProperty] private string _modelFilter = string.Empty;
    [ObservableProperty] private string _runtimeFilter = string.Empty;
    [ObservableProperty] private DateTimeOffset? _createdFrom;
    [ObservableProperty] private DateTimeOffset? _createdTo;
    [ObservableProperty] private ExperienceRowViewModel? _selectedExperience;
    [ObservableProperty] private string _correctionOutcome = nameof(NormalizedOutcome.Unknown);
    [ObservableProperty] private string _correctionDetail = string.Empty;
    [ObservableProperty] private string _exportJson = string.Empty;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _statusMessage = string.Empty;
    [ObservableProperty] private ServerConfig? _selectedServer;
    [ObservableProperty] private string _experimentName = "Isolated baseline";
    [ObservableProperty] private int _candidateContextSize = 4096;
    [ObservableProperty] private string _definitionPreview = string.Empty;
    [ObservableProperty] private string _runStatus = "Not started";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRestoreFailure))]
    private string _restoreStatus = "Not required";
    [ObservableProperty] private string _runtimeIsolation = "No Lab runtime is active.";
    [ObservableProperty] private string _comparisonSummary = string.Empty;
    [ObservableProperty] private string _effectiveLaunchSummary = "Effective launch evidence: not captured.";
    [ObservableProperty] private string _applyReviewSummary = string.Empty;
    [ObservableProperty] private bool _isRunActive;
    [ObservableProperty] private string _progressExperimentName = string.Empty;
    [ObservableProperty] private string _progressCandidateLabel = string.Empty;
    [ObservableProperty] private string _progressCandidatePosition = string.Empty;
    [ObservableProperty] private string _progressStage = string.Empty;
    [ObservableProperty] private int _progressCompleted;
    [ObservableProperty] private int _progressTotal;
    [ObservableProperty] private int _progressRemaining;
    [ObservableProperty] private int _progressPercent;
    [ObservableProperty] private bool _hasRunProgress;
    [ObservableProperty] private LabRecipeRowViewModel? _selectedRecipe;
    [ObservableProperty] private string _recipePrompt = "Reply with exactly: Hermaeus Lab.";
    [ObservableProperty] private bool _isRecipeRunning;
    [ObservableProperty] private string _tradeoffSummary = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanUndoAppliedRecommendation))]
    private string _appliedRecommendationId = string.Empty;

    private LabRunSnapshot? _currentRun;
    private LabApplyReview? _applyReview;
    private CancellationTokenSource? _recipeCts;
    private TaskCompletionSource<bool>? _recipeCompletion;
    private IReadOnlyList<string> _suspendedSourceServers = [];
    private readonly Dictionary<string, string> _suspendedSourceConfigurationFingerprints = new(StringComparer.Ordinal);

    public bool HasSelection => SelectedExperience is not null;
    public bool HasRestoreFailure => RestoreStatus.StartsWith("Failed:", StringComparison.Ordinal)
        || RestoreStatus.StartsWith("Blocked:", StringComparison.Ordinal);
    [ObservableProperty] private bool _hasAnyEvidence;
    public string EvidenceEmptyState => HasAnyEvidence
        ? "No evidence matches these filters."
        : "No evidence has been captured yet.";
    public string EvidenceEmptyHint => HasAnyEvidence
        ? "Clear or broaden the filters to inspect the evidence already captured."
        : "Run an isolated experiment or guided recipe to capture the first evidence record.";
    public bool HasConfiguredServers => ConfiguredServers.Count > 0;
    public bool HasRecipeOptions => RecipeOptions.Count > 0;
    public bool HasSelectedRecipe => SelectedRecipe is not null;
    public string RunStatusLabel => LabPresentationText.RunStatus(RunStatus);
    public string RunNextActionLabel
    {
        get
        {
            if (IsRunActive)
                return "Finish the run to capture the comparison, or cancel it to retain the cancellation evidence.";
            if (IsRecipeRunning)
                return "The guided recipe is running. Cancel it if needed; captured evidence is retained.";
            if (RunStatus == "Failed")
                return "Inspect the failure detail and correct the runtime or model before trying again.";
            if (RunStatus == "Cancelled")
                return "The run was cancelled. Review retained evidence or start a new isolated run.";
            if (RunStatus == "Inconclusive")
                return "The run completed, but effective runtime configuration was not verified. Review the evidence and rerun after the runtime exposes an auditable receipt.";
            if (CanReviewCurrentRun)
                return "A correctness-eligible candidate is ready. Review its exact fields before any Apply.";
            if (RunStatus is "Succeeded" or "PartiallySucceeded")
                return "Inspect the Evidence tab for the recorded comparisons and any refusal reasons.";
            if (!HasConfiguredServers)
                return "Save a configured non-embedding Chat server on Services before starting Lab.";
            return "Choose a configured Chat server, set the candidate, then start an isolated run.";
        }
    }
    public string ApplyStateLabel
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(AppliedRecommendationId))
                return "Applied through Services";
            if (CanConfirmApply)
                return "Ready to confirm reviewed settings";
            if (!string.IsNullOrWhiteSpace(_reviewRecommendationId))
                return "Recommendation ready for review";
            return CanReviewCurrentRun
                ? "Candidate available for review"
                : "No candidate ready to apply";
        }
    }
    private readonly UiBoundCollection<ServerConfig> _configuredServers = [];
    public IReadOnlyList<ServerConfig> ConfiguredServers => _configuredServers;
    public string ConfiguredServerHint => ConfiguredServers.Count switch
    {
        0 => "No configured Chat server is available. Save a non-embedding managed server on Services first.",
        1 => "Using the only configured Chat server.",
        _ => "Choose the configured Chat server used as the Lab source."
    };
    public bool HasMultipleConfiguredServers => ConfiguredServers.Count > 1;
    public UiBoundCollection<LabRecipeRowViewModel> RecipeOptions { get; } = [];
    public Func<EmpiricalExperience, Task<bool>>? ConfirmRemoval { get; set; }
    public Func<LabApplyReview, Task<bool>>? ConfirmApply { get; set; }
    public Func<string, Task<bool>>? RequestCopyToClipboard { get; set; }
    public bool CanStartRun => _experiments is not null && SelectedServer is not null
        && !IsRunActive && !IsRecipeRunning && !IsBusy;
    public bool CanRunRecipe => _recipes is not null && SelectedServer is not null
        && SelectedRecipe?.CanRun == true && !IsRunActive && !IsRecipeRunning && !IsBusy;
    public bool CanReviewCurrentRun => GetReviewRun() is
        { Status: LabRunStatus.Succeeded or LabRunStatus.PartiallySucceeded } run
        && run.Comparisons.Any(comparison => comparison.CanShowHeadlineDelta);
    public bool CanConfirmApply => _applyReview?.CanApply == true && ConfirmApply is not null;
    public bool CanUndoAppliedRecommendation => _recommendationApplication is not null
        && !string.IsNullOrWhiteSpace(AppliedRecommendationId);

    partial void OnSelectedServerChanged(ServerConfig? oldValue, ServerConfig? newValue)
    {
        // Availability refreshes rebuild snapshots of the same server. They must
        // not replace the candidate the owner is about to run.
        if (!_refreshingServerSelection && newValue is not null
            && !string.Equals(oldValue?.Id, newValue.Id, StringComparison.Ordinal))
            CandidateContextSize = newValue.ContextSize;
        OnPropertyChanged(nameof(HasMultipleConfiguredServers));
        NotifyRunCommands();
    }

    partial void OnSelectedRecipeChanged(LabRecipeRowViewModel? value)
    {
        OnPropertyChanged(nameof(HasSelectedRecipe));
        NotifyRunCommands();
    }

    partial void OnIsRunActiveChanged(bool value) => NotifyRunCommands();
    partial void OnIsRecipeRunningChanged(bool value) => NotifyRunCommands();
    partial void OnIsBusyChanged(bool value) => NotifyRunCommands();
    partial void OnRunStatusChanged(string value)
    {
        OnPropertyChanged(nameof(RunStatusLabel));
        OnPropertyChanged(nameof(RunNextActionLabel));
    }
    partial void OnProgressCompletedChanged(int value) => OnPropertyChanged(nameof(ProgressCountLabel));
    partial void OnProgressTotalChanged(int value) => OnPropertyChanged(nameof(ProgressCountLabel));
    partial void OnProgressRemainingChanged(int value) => OnPropertyChanged(nameof(ProgressRemainingLabel));
    partial void OnRestoreStatusChanged(string value) => OnPropertyChanged(nameof(RunNextActionLabel));
    partial void OnAppliedRecommendationIdChanged(string value) => OnPropertyChanged(nameof(ApplyStateLabel));

    public string ProgressCountLabel => ProgressTotal > 0
        ? $"{ProgressCompleted} of {ProgressTotal} workload step(s) completed"
        : "No workload steps completed";
    public string ProgressRemainingLabel => $"{ProgressRemaining} remaining";

    private void NotifyRunCommands()
    {
        FreezeAndStartCommand.NotifyCanExecuteChanged();
        RunSelectedRecipeCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanStartRun));
        OnPropertyChanged(nameof(CanRunRecipe));
        OnPropertyChanged(nameof(RunNextActionLabel));
        OnPropertyChanged(nameof(ApplyStateLabel));
    }

    private void OnServicesAvailabilityChanged(object? sender, EventArgs e) => RunOnUi(RefreshConfiguredServers);

    private void RefreshConfiguredServers()
    {
        var selectedId = SelectedServer?.Id;
        var servers = _services is null
            ? _settings?.Settings.ManagedServers.Where(server => !server.EmbeddingsMode)
            : _services.Servers.Where(server => !server.EmbeddingsMode).Select(server => server.BuildConfig());

        // A bound picker writes null back when its items are cleared. Treat
        // publication as one refresh so that transient selection cannot reset
        // the owner's candidate during source suspension or restoration.
        _refreshingServerSelection = true;
        try
        {
            _configuredServers.Clear();
            if (servers is not null)
            {
                foreach (var server in servers)
                    _configuredServers.Add(server);
            }

            SelectedServer = _configuredServers.FirstOrDefault(server => string.Equals(server.Id, selectedId, StringComparison.Ordinal))
                ?? _configuredServers.FirstOrDefault();
        }
        finally { _refreshingServerSelection = false; }

        if (SelectedServer is { } selected && !string.Equals(selected.Id, selectedId, StringComparison.Ordinal))
            CandidateContextSize = selected.ContextSize;
        OnPropertyChanged(nameof(ConfiguredServerHint));
        OnPropertyChanged(nameof(HasConfiguredServers));
        OnPropertyChanged(nameof(HasMultipleConfiguredServers));
        OnPropertyChanged(nameof(RunNextActionLabel));
    }

    partial void OnSelectedExperienceChanged(ExperienceRowViewModel? value)
    {
        _applyReview = null;
        ApplyReviewSummary = string.Empty;
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(CanReviewCurrentRun));
        OnPropertyChanged(nameof(CanConfirmApply));
        OnPropertyChanged(nameof(ApplyStateLabel));
        if (value is null) return;
        CorrectionOutcome = value.Experience.Outcome.Outcome.ToString();
        CorrectionDetail = value.Experience.Outcome.Detail;
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        if (IsBusy)
        {
            StatusMessage = "Lab is busy; evidence will refresh when the current operation finishes.";
            return;
        }
        IsBusy = true;
        try
        {
            await RefreshEvidenceCoreAsync();
        }
        catch (Exception ex) { _toasts.Show("Could not load evidence", ex.Message, ToastKind.Error, 5000); }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task CorrectSelectedAsync()
    {
        if (SelectedExperience?.Experience is not { } prior || !Enum.TryParse<NormalizedOutcome>(CorrectionOutcome, out var outcome)) return;
        try
        {
            var provenance = prior.Provenance.Take(15).Concat([
                new EmpiricalExperienceProvenance($"correction:{prior.Id}", new SourceReference(
                    ProvenanceKind.Experience, "User correction", prior.Id, EvidenceOrigin: EvidenceOrigin.UserProvided))
            ]).ToArray();
            await _store.CorrectAsync(prior.Id, new EmpiricalExperienceDraft
            {
                SchemaVersion = prior.SchemaVersion, Domain = prior.Domain, ProjectId = prior.ProjectId,
                WorkspaceFingerprint = prior.WorkspaceFingerprint, ContextJson = prior.ContextJson, ActionJson = prior.ActionJson,
                RuntimeFingerprint = prior.RuntimeFingerprint, ModelFingerprint = prior.ModelFingerprint, Provenance = provenance,
                Outcome = NormalizedToolOutcome.Create(outcome, "user-correction", CorrectionDetail)
            });
            await RefreshAsync();
        }
        catch (Exception ex) { _toasts.Show("Could not correct evidence", ex.Message, ToastKind.Error, 5000); }
    }

    [RelayCommand]
    private async Task RemoveSelectedAsync()
    {
        if (SelectedExperience?.Experience is not { } selected) return;
        if (ConfirmRemoval is null || !await ConfirmRemoval(selected)) return;
        try { await _store.RemoveAsync(selected.Id); await RefreshAsync(); }
        catch (Exception ex) { _toasts.Show("Could not remove evidence", ex.Message, ToastKind.Error, 5000); }
    }

    [RelayCommand]
    private async Task ExportSelectedAsync()
    {
        var ids = Experiences.Where(x => x.IsExportSelected)
            .SelectMany(x => x.EvidenceRecords)
            .Select(x => x.Id)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (ids.Length == 0 && SelectedExperience is not null)
            ids = SelectedExperience.EvidenceRecords.Select(x => x.Id).ToArray();
        if (ids.Length == 0) return;
        try { ExportJson = await _store.ExportAsync(ids); StatusMessage = $"Prepared {ids.Length} record(s) for copy or save."; }
        catch (Exception ex) { _toasts.Show("Could not export evidence", ex.Message, ToastKind.Error, 5000); }
    }

    [RelayCommand]
    private async Task CopyEvidenceDetailAsync()
    {
        if (SelectedExperience is null)
            return;
        if (RequestCopyToClipboard is null)
        {
            StatusMessage = "Clipboard access is unavailable in this session.";
            return;
        }

        var copied = await RequestCopyToClipboard(BuildEvidenceDetail(SelectedExperience));
        StatusMessage = copied
            ? "Copied Lab evidence detail."
            : "Could not copy Lab evidence detail.";
    }

    internal static string BuildEvidenceDetail(ExperienceRowViewModel row)
    {
        var text = new StringBuilder();
        text.AppendLine("Lab evidence detail");
        text.AppendLine($"Record: {row.Id}");
        text.AppendLine($"Domain: {row.Domain}");
        text.AppendLine($"Outcome: {row.OutcomeLabel}");
        text.AppendLine($"Status: {row.StatusLabel}");
        text.AppendLine();
        foreach (var evidence in row.EvidenceRecords)
        {
            text.AppendLine($"Evidence {evidence.Id}");
            text.AppendLine($"Created: {evidence.CreatedAtUtc:O}");
            text.AppendLine($"Domain: {evidence.Domain}");
            text.AppendLine($"Outcome: {evidence.Outcome.Outcome} - {evidence.Outcome.Detail}");
            text.AppendLine($"Context: {evidence.ContextJson}");
            text.AppendLine($"Action: {evidence.ActionJson}");
            foreach (var provenance in evidence.Provenance)
                text.AppendLine($"Source: {provenance.Source.Title} ({provenance.Source.EvidenceOrigin})");
            text.AppendLine();
        }
        return text.ToString().TrimEnd();
    }

    [RelayCommand]
    private async Task RefreshRecipesAsync()
    {
        if (_recipes is null)
        {
            StatusMessage = "Lab recipes are unavailable in this session.";
            return;
        }
        if (SelectedServer is null)
        {
            StatusMessage = "Select a configured Chat server before inspecting recipes.";
            return;
        }
        if (IsRecipeRunning || IsRunActive)
        {
            StatusMessage = "Another Lab run is already active.";
            return;
        }
        try
        {
            var plans = await _recipes.InspectAsync(SelectedServer);
            RecipeOptions.Clear();
            foreach (var plan in plans) RecipeOptions.Add(new LabRecipeRowViewModel(plan));
            SelectedRecipe = RecipeOptions.FirstOrDefault(row => row.CanRun) ?? RecipeOptions.FirstOrDefault();
            OnPropertyChanged(nameof(HasRecipeOptions));
            StatusMessage = RecipeOptions.Count == 0 ? "No recipes are available for this runtime." : $"{RecipeOptions.Count} recipe(s) inspected.";
        }
        catch (Exception ex) { _toasts.Show("Could not inspect Lab recipes", ex.Message, ToastKind.Error, 5000); }
    }

    [RelayCommand(CanExecute = nameof(CanRunRecipe))]
    private async Task RunSelectedRecipeAsync()
    {
        if (_recipes is null)
        {
            StatusMessage = "Lab recipes are unavailable in this session.";
            return;
        }
        if (SelectedServer is null)
        {
            StatusMessage = "Select a configured Chat server before running a recipe.";
            return;
        }
        if (SelectedRecipe?.CanRun != true)
        {
            StatusMessage = "The selected recipe is unavailable for this exact runtime.";
            return;
        }
        if (IsRecipeRunning || IsRunActive)
        {
            StatusMessage = "Another Lab run is already active.";
            return;
        }
        var source = SelectedServer;
        var plan = SelectedRecipe.Plan;
        var prompt = RecipePrompt;
        _recipeCts = new CancellationTokenSource();
        _recipeCompletion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        IsRecipeRunning = true;
        IsBusy = true;
        try
        {
            if (_suspendedSourceServers.Count == 0)
                RestoreStatus = "Not required";
            await SuspendSelectedSourceAsync(source);
            var progress = new Progress<LabRunProgress>(value => RunOnUi(() => ApplyRunProgress(value)));
            _currentRun = await _recipes.RunAsync(plan, source, prompt,
                _recipeCts.Token, progress);
            ShowCompletedRun(_currentRun);
            TradeoffSummary = BuildTradeoffSummary(_currentRun);
            var failureMessage = _currentRun.Status switch
            {
                LabRunStatus.Failed => $"Lab recipe failed: {_currentRun.Failures.FirstOrDefault() ?? "The Lab run failed without a detail."}",
                LabRunStatus.Inconclusive => "Lab recipe completed, but effective runtime configuration was not verified. No recommendation or Apply is available.",
                _ => null
            };
            await RefreshEvidenceCoreAsync(failureMessage);
            PublishLongOperationCompletion();
        }
        catch (OperationCanceledException) when (_recipeCts?.IsCancellationRequested == true)
        {
            RunStatus = "Cancelled";
            StatusMessage = "Lab recipe cancelled; any captured evidence was retained.";
            await RefreshEvidenceCoreAsync();
            PublishLongOperationCompletion();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            RunStatus = "Failed";
            var failureMessage = $"Lab recipe failed: {ex.Message}";
            StatusMessage = failureMessage;
            _toasts.Show("Lab recipe failed", ex.Message, ToastKind.Error, 5000);
            try { await RefreshEvidenceCoreAsync(failureMessage); }
            catch (Exception refreshEx)
            {
                _toasts.Show("Could not refresh Lab evidence", refreshEx.Message, ToastKind.Warning, 5000);
                StatusMessage = failureMessage;
            }
            PublishLongOperationCompletion();
        }
        finally
        {
            await RestoreSuspendedSourceAsync();
            IsRecipeRunning = false;
            IsBusy = false;
            _recipeCts.Dispose();
            _recipeCts = null;
            _recipeCompletion?.TrySetResult(true);
            _recipeCompletion = null;
        }
    }

    public async Task ShutdownAsync(CancellationToken ct = default)
    {
        _recipeCts?.Cancel();
        if (_recipeCompletion?.Task is { } recipeCompletion)
            await Task.WhenAny(recipeCompletion, Task.Delay(TimeSpan.FromSeconds(10), ct));

        if (_experiments is not null && _currentRun?.Status == LabRunStatus.Running)
        {
            try
            {
                _currentRun = await _experiments.CancelAsync(_currentRun.Id, ct);
                ShowCompletedRun(_currentRun);
            }
            catch (Exception ex)
            {
                _toasts.Show("Could not stop Lab", ex.Message, ToastKind.Warning, 7000);
            }
        }

        await RestoreSuspendedSourceAsync();
    }

    [RelayCommand]
    private void CancelRecipe()
    {
        if (_recipeCts is null)
        {
            StatusMessage = "No Lab recipe is running.";
            return;
        }
        StatusMessage = "Cancelling Lab recipe...";
        _recipeCts.Cancel();
    }
}
