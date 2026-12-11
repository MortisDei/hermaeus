using System.Text.Json;
using Hermaeus.Agent.Models;
using Hermaeus.Agent.Services;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Hermaeus.Rag;
using Hermaeus.Rag.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Hermaeus.ViewModels;

public partial class AgentViewModel
{
    /// <summary>
    /// Milestone-only agent narration (never per-step, never model text
    /// verbatim): task started, waiting for approval/reply (Critical - the
    /// run is blocked on the user), and terminal Complete/Failed states.
    /// No-op when no orchestrator was wired in (e.g. plain unit tests).
    /// </summary>
    private void NarrateStatusTransition(AgentTaskStatus? previousStatus, AgentTaskState state)
    {
        if (previousStatus == state.Status)
            return;

        if (_audioFeedback is not null)
        {
            var audioKind = state.Status switch
            {
                AgentTaskStatus.WaitingForUser when state.PendingToolAction is not null
                    => AudioFeedbackEventKind.TaskNeedsApproval,
                AgentTaskStatus.Complete => AudioFeedbackEventKind.TaskCompleted,
                AgentTaskStatus.Failed => AudioFeedbackEventKind.TaskFailed,
                _ => (AudioFeedbackEventKind?)null
            };
            if (audioKind is { } kind)
                _ = _audioFeedback.PublishAsync(kind);
        }

        if (_voice is null)
            return;

        switch (state.Status)
        {
            case AgentTaskStatus.WaitingForUser:
                var reason = state.PendingToolAction is not null ? "waiting for your approval" : "waiting for your reply";
                Narrate($"Agent task {reason}.", VoicePriority.Critical, $"{state.TaskId}:waiting:{state.StepCount}");
                break;
            case AgentTaskStatus.Complete:
                Narrate("Agent task completed.", VoicePriority.Normal, $"{state.TaskId}:complete");
                break;
            case AgentTaskStatus.Failed:
                Narrate("Agent task failed.", VoicePriority.Critical, $"{state.TaskId}:failed");
                break;
        }
    }

    private void Narrate(string text, VoicePriority priority, string dedupeKey)
    {
        if (_voice is null) return;
        _ = _voice.EnqueueAsync(new VoiceUtterance(text, VoiceChannel.Agent, priority, ResolveWorkspaceVoiceOverride(), dedupeKey));
    }

    private string? ResolveWorkspaceVoiceOverride()
    {
        if (_settings is null || string.IsNullOrWhiteSpace(_activeWorkspaceVoiceProfile))
            return null;
        var profile = _settings.Settings.Tts.Profiles.FirstOrDefault(p =>
            string.Equals(p.Name, _activeWorkspaceVoiceProfile, StringComparison.OrdinalIgnoreCase));
        return string.IsNullOrWhiteSpace(profile?.VoiceId) ? null : profile.VoiceId;
    }

    /// <summary>
    /// Uses the open task's OWN stored workspace root when it has one
    /// (r16 01-orchestration-hardening.md 1.4), so resuming a task steps
    /// against its own workspace even when the workbench's active
    /// <see cref="WorkspaceRoot"/> currently points somewhere else. Falls
    /// back to the workbench root for task creation (no task open yet) and
    /// for pre-r16 task state with no stored root.
    /// </summary>
    private AgentWorkspaceOptions BuildOptions() => new(
        CurrentTask?.WorkspaceRoot is { Length: > 0 } root ? root : WorkspaceRoot,
        SelectedDataset?.Id,
        SelectedModel?.Id ?? string.Empty);

    private bool CanStart() =>
        !IsRunning
        && CurrentTask is null
        && !string.IsNullOrWhiteSpace(GoalText)
        && !string.IsNullOrWhiteSpace(WorkspaceRoot)
        && SelectedModel is not null;

    private bool CanRunStep() => ShowRunStep;

    [RelayCommand(CanExecute = nameof(CanChangeTaskModel))]
    private async Task ChangeTaskModelAsync()
    {
        if (CurrentTask is null || SelectedModel is null) return;
        try
        {
            CurrentTask = await _agent.ChangeTaskModelAsync(CurrentTask.TaskId, SelectedModel.Id);
            RefreshTaskPreview();
            await RefreshRecentAsync();
            StatusMessage = $"Task model changed to {SelectedModel.DisplayName}. Run or continue when ready.";
        }
        catch (Exception ex)
        {
            SetError(ex.Message);
        }
    }

    private bool CanChangeTaskModel() => !IsRunning && CurrentTask is not null && SelectedModel is not null
        && !string.Equals(CurrentTask.ModelId, SelectedModel.Id, StringComparison.Ordinal);

    private async Task RefreshRecentAsync()
    {
        RecentTasks.Clear();
        foreach (var task in await _agent.LoadRecentTasksAsync())
            RecentTasks.Add(new AgentTaskListItemViewModel(task));
    }

    private async Task RefreshLogAsync()
    {
        await RefreshLogAsync(_taskViewGeneration, CurrentTask?.TaskId);
    }

    private async Task RefreshLogAsync(int generation, string? taskId)
    {
        if (!IsTaskViewCurrent(generation, taskId) || taskId is null)
            return;

        var path = Path.Combine(_store.GetTaskDirectory(taskId), "agent.log");
        var content = File.Exists(path) ? await File.ReadAllTextAsync(path) : string.Empty;
        if (IsTaskViewCurrent(generation, taskId))
            LogPreview = content;
    }

    private bool IsTaskViewCurrent(int generation, string? taskId) =>
        generation == _taskViewGeneration
        && string.Equals(CurrentTask?.TaskId, taskId, StringComparison.Ordinal);

    private void ClearSelectedWorkspaceFile()
    {
        ++_workspaceFilesGeneration;
        ++_workspaceFileSelectionGeneration;
        SelectedWorkspaceFile = null;
        WorkspaceFilePreview = string.Empty;
        WorkspaceFileSummary = string.Empty;
        _workspaceFileRevisionHash = string.Empty;
        _workspaceFileRevisionExisted = false;
        DraftProposedContent = string.Empty;
        WorkspaceEditorDirty = false;
        WorkspaceEditorStatus = string.Empty;
        DraftPreview = string.Empty;
    }

    private void RefreshTaskPreview()
    {
        OnPropertyChanged(nameof(CurrentTaskStatusLabel));
        OnPropertyChanged(nameof(NextUserActionLabel));
        OnPropertyChanged(nameof(HasReservations));
        OnPropertyChanged(nameof(CurrentStepCountLabel));
        OnPropertyChanged(nameof(CurrentTaskGoalLabel));
        OnPropertyChanged(nameof(CurrentTaskModelLabel));
        OnPropertyChanged(nameof(CurrentTaskSummaryLabel));
        OnPropertyChanged(nameof(QueuedPatchCount));
        OnPropertyChanged(nameof(PendingPatchCount));
        OnPropertyChanged(nameof(ShowPendingPatchBadge));
        OnPropertyChanged(nameof(AppliedPatchCount));
        OnPropertyChanged(nameof(RejectedPatchCount));
        OnPropertyChanged(nameof(BlockedPatchCount));
        OnPropertyChanged(nameof(HasQueuedPatches));
        OnPropertyChanged(nameof(HasReport));
        OnPropertyChanged(nameof(HasTaskArtifacts));
        OnPropertyChanged(nameof(HasSubTaskPlan));
        OnPropertyChanged(nameof(HasUnfinishedSubTaskPlan));
        OnPropertyChanged(nameof(CurrentTaskParentGoalLabel));
        OnPropertyChanged(nameof(HasCurrentTaskParentGoal));

        if (CurrentTask is null)
        {
            TaskStatePreview = string.Empty;
            CurrentStep = string.Empty;
            QueuedPatches.Clear();
            _ = RefreshRunLedgerAsync();
            return;
        }

        CurrentStep = CurrentTask.ActiveStep;
        TaskStatePreview = JsonSerializer.Serialize(CurrentTask, new JsonSerializerOptions { WriteIndented = true });
        _ = RefreshQueuedPatchesAsync();
        _ = RefreshRunLedgerAsync();
    }

    private void SetError(string message)
    {
        IsError = true;
        StatusMessage = message;
        _logs.Add(new RuntimeLogEntry(DateTime.UtcNow, RuntimeLogLevel.Error, RuntimeLogCategory.Agent, message));
    }

    private void ClearWorkspaceError(ref string? errorMessage)
    {
        // Recovery owns only its earlier read error, never a newer task or save failure.
        if (errorMessage is not null && IsError && StatusMessage == errorMessage)
        {
            IsError = false;
            StatusMessage = string.Empty;
        }
        errorMessage = null;
    }

    partial void OnGoalTextChanged(string value) => StartCommand.NotifyCanExecuteChanged();
    partial void OnWorkspaceRootChanged(string value)
    {
        StartCommand.NotifyCanExecuteChanged();
        ExplainWorkspaceCommand.NotifyCanExecuteChanged();
        ReviewSuggestedAgentsCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(HasWorkspace));
        OnPropertyChanged(nameof(CanReviewSuggestedAgents));
        SuggestedAgentsMd = string.Empty;
        RefreshCapabilityNotes();
        ClearSelectedWorkspaceFile();
        // The file list only ever populated on panel load, so choosing a
        // workspace (or opening a task belonging to a different one) left an
        // empty list behind until the user found the Refresh button. The list
        // describes this root, so it follows the root.
        _ = RunOnUiAsync(RefreshWorkspaceFilesAsync);
    }

    partial void OnDraftProposedContentChanged(string value)
    {
        WorkspaceEditorDirty = SelectedWorkspaceFile is not null
            && !string.Equals(value, WorkspaceFilePreview, StringComparison.Ordinal);
        if (SelectedWorkspaceFile is not null && WorkspaceEditorDirty)
            WorkspaceEditorStatus = "Unsaved owner changes.";
        else if (SelectedWorkspaceFile is not null && WorkspaceEditorStatus.Length == 0)
            WorkspaceEditorStatus = "Loaded.";

        SaveWorkspaceFileCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanSaveWorkspaceFile));
    }

    partial void OnWorkspaceEditorDirtyChanged(bool value)
    {
        SaveWorkspaceFileCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanSaveWorkspaceFile));
    }

    /// <summary>
    /// r12 02-async-and-threading.md 2.3: reuses the 300 ms + CTS debounce
    /// shape from <see cref="MainWindowViewModel.OnSearchQueryChanged"/>
    /// instead of firing a full workspace file enumeration per keystroke.
    /// </summary>
    partial void OnWorkspaceFileQueryChanged(string value)
    {
        _workspaceFileQueryCts?.Cancel();
        _workspaceFileQueryCts?.Dispose();
        _workspaceFileQueryCts = new CancellationTokenSource();
        var token = _workspaceFileQueryCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(300, token);
                if (token.IsCancellationRequested) return;
                await RunOnUiAsync(RefreshWorkspaceFilesAsync);
            }
            catch (OperationCanceledException) { }
        }, token);
    }

    partial void OnSelectedWorkspaceFileChanged(AgentWorkspaceFileViewModel? value)
    {
        OnPropertyChanged(nameof(HasSelectedWorkspaceFile));
        if (_preserveWorkspaceEditorOnRefresh)
        {
            // Invalidate a slower load started for the previous selection before
            // retaining the owner's dirty editor text.
            _workspaceFileSelectionGeneration++;
            SaveWorkspaceFileCommand.NotifyCanExecuteChanged();
            OnPropertyChanged(nameof(CanSaveWorkspaceFile));
            return;
        }
        WorkspaceEditorDirty = false;
        WorkspaceEditorStatus = value is null ? string.Empty : "Loading file...";
        SaveWorkspaceFileCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanSaveWorkspaceFile));
        var generation = ++_workspaceFileSelectionGeneration;
        _ = LoadSelectedWorkspaceFileAsync(value, generation);
    }
    partial void OnSelectedModelChanged(LlmModel? value)
    {
        StartCommand.NotifyCanExecuteChanged();
        RunStepCommand.NotifyCanExecuteChanged();
        ChangeTaskModelCommand.NotifyCanExecuteChanged();
        if (ScenarioSuite is not null)
            ScenarioSuite.ModelId = value?.Id ?? string.Empty;
    }
    partial void OnCurrentTaskChanged(AgentTaskState? value)
    {
        StartCommand.NotifyCanExecuteChanged();
        ReviewSuggestedAgentsCommand.NotifyCanExecuteChanged();
        RunStepCommand.NotifyCanExecuteChanged();
        SendReplyCommand.NotifyCanExecuteChanged();
        NewTaskCommand.NotifyCanExecuteChanged();
        ContinueTaskCommand.NotifyCanExecuteChanged();
        ContinuePlannedTaskCommand.NotifyCanExecuteChanged();
        FinishTaskCommand.NotifyCanExecuteChanged();
        ChangeTaskModelCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CurrentTaskStatusLabel));
        OnPropertyChanged(nameof(NextUserActionLabel));
        OnPropertyChanged(nameof(CurrentTaskSummaryLabel));
        OnPropertyChanged(nameof(HasTaskArtifacts));
        OnPropertyChanged(nameof(CanReviewSuggestedAgents));
        OnPropertyChanged(nameof(HasPendingPlan));
        OnPropertyChanged(nameof(ShowFinishRun));
        OnPropertyChanged(nameof(IsWaitingForReply));
        OnPropertyChanged(nameof(IsSteering));
        OnPropertyChanged(nameof(ReplyBoxTitle));
        OnPropertyChanged(nameof(ReplyWatermark));
        OnPropertyChanged(nameof(ReplyButtonLabel));
        OnPropertyChanged(nameof(ShowReplyBox));
        OnPropertyChanged(nameof(IsStepBudgetExhausted));
        OnPropertyChanged(nameof(HasPendingPlan));
        OnPropertyChanged(nameof(ContinueBoxTitle));
        OnPropertyChanged(nameof(ContinueInstructionWatermark));
        OnPropertyChanged(nameof(ShowFinishRun));
        OnPropertyChanged(nameof(CurrentQuestion));
        OnPropertyChanged(nameof(HasCurrentQuestion));
        OnPropertyChanged(nameof(CurrentTaskStatusLabel));
        OnPropertyChanged(nameof(CurrentTaskSummaryLabel));
        OnPropertyChanged(nameof(ShowRunStep));
        OnPropertyChanged(nameof(CanShowNewTaskButton));
        OnPropertyChanged(nameof(IsTaskTerminal));
        OnPropertyChanged(nameof(HasUnfinishedSubTaskPlan));
        OnPropertyChanged(nameof(PrematureCompleteNote));
        OnPropertyChanged(nameof(HasPrematureCompleteNote));
        OnPropertyChanged(nameof(IsWaitingForPlanApproval));
        OnPropertyChanged(nameof(ShowContinueBox));
        OnPropertyChanged(nameof(HasNonReviewDecision));
        OnPropertyChanged(nameof(HasDecisionWaiting));
        OnPropertyChanged(nameof(DecisionStripLabel));
        OnPropertyChanged(nameof(PlanRevisedLabel));
        OnPropertyChanged(nameof(HasPlanRevision));
        _ = RefreshQueuedPatchesAsync();
        _ = RefreshRunLedgerAsync();

        // r24 doc 02 2.3: re-index on terminal transition only, never per step.
        if (value is { Status: AgentTaskStatus.Complete or AgentTaskStatus.Failed or AgentTaskStatus.Cancelled or AgentTaskStatus.Interrupted })
            _ = IndexTaskForRecallAsync(value);
    }

    /// <summary>Used by MainWindowViewModel's startup Recall backfill (doc 02 2.1/2.3):
    /// only terminal tasks are indexable material.</summary>
    public async Task<IReadOnlyList<Hermaeus.Core.Models.RecallTaskInput>> BuildRecallTaskInputsAsync()
    {
        var recent = await _store.ListRecentAsync(limit: 200);
        var inputs = new List<Hermaeus.Core.Models.RecallTaskInput>();
        foreach (var item in recent.Where(t => t.Status is AgentTaskStatus.Complete or AgentTaskStatus.Failed or AgentTaskStatus.Cancelled or AgentTaskStatus.Interrupted))
        {
            var full = await _store.LoadAsync(item.TaskId);
            if (full is null) continue;
            var parts = new List<string> { full.Goal, full.Summary };
            if (full.Reservations.Count > 0) parts.Add(string.Join("; ", full.Reservations));
            if (full.Plan.Count > 0) parts.Add(string.Join(" ", full.Plan.Select(p => p.Description)));
            var body = string.Join("\n", parts.Where(p => !string.IsNullOrWhiteSpace(p)));
            inputs.Add(new Hermaeus.Core.Models.RecallTaskInput(full.TaskId, full.ParentTaskId, full.Goal, body, full.ProjectId, full.CreatedAt));
        }
        return inputs;
    }

    private async Task IndexTaskForRecallAsync(AgentTaskState task)
    {
        if (_recallIndexing is null) return;
        try
        {
            var parts = new List<string> { task.Goal, task.Summary };
            if (task.Reservations.Count > 0)
                parts.Add("Reservations: " + string.Join("; ", task.Reservations));
            if (task.Plan.Count > 0)
                parts.Add(string.Join(" ", task.Plan.Select(p => p.Description)));

            var reportPath = Path.Combine(_store.GetTaskDirectory(task.TaskId), "report.md");
            if (File.Exists(reportPath))
                parts.Add(await File.ReadAllTextAsync(reportPath));

            var body = string.Join("\n", parts.Where(p => !string.IsNullOrWhiteSpace(p)));
            await _recallIndexing.IndexTaskAsync(new Hermaeus.Core.Models.RecallTaskInput(
                task.TaskId, task.ParentTaskId, task.Goal, body, task.ProjectId, task.CreatedAt));
        }
        catch (Exception ex)
        {
            _logs.Add(new RuntimeLogEntry(DateTime.UtcNow, RuntimeLogLevel.Warning, RuntimeLogCategory.Agent,
                $"Recall indexing failed for task {task.TaskId}: {ex.Message}"));
        }
    }
    partial void OnReplyTextChanged(string value) => SendReplyCommand.NotifyCanExecuteChanged();
    partial void OnContinueInstructionTextChanged(string value)
    {
        ContinueTaskCommand.NotifyCanExecuteChanged();
        FinishTaskCommand.NotifyCanExecuteChanged();
    }
    partial void OnIsRunningChanged(bool value)
    {
        ReviewSuggestedAgentsCommand.NotifyCanExecuteChanged();
        NewTaskCommand.NotifyCanExecuteChanged();
        ContinueTaskCommand.NotifyCanExecuteChanged();
        ContinuePlannedTaskCommand.NotifyCanExecuteChanged();
        FinishTaskCommand.NotifyCanExecuteChanged();
        SendReplyCommand.NotifyCanExecuteChanged();
        SaveWorkspaceFileCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanSaveWorkspaceFile));
        OnPropertyChanged(nameof(CanShowNewTaskButton));
        // r29 doc 03 3.5: the reply row's caption, watermark, button label and
        // visibility all turn on whether a run is in flight.
        OnPropertyChanged(nameof(IsSteering));
        OnPropertyChanged(nameof(ReplyBoxTitle));
        OnPropertyChanged(nameof(ReplyWatermark));
        OnPropertyChanged(nameof(ReplyButtonLabel));
        OnPropertyChanged(nameof(ShowReplyBox));
        OnPropertyChanged(nameof(HasNonReviewDecision));
        OnPropertyChanged(nameof(HasDecisionWaiting));

        OnPropertyChanged(nameof(CurrentStepCountLabel));
        OnPropertyChanged(nameof(ShowRunStep));
        OnPropertyChanged(nameof(ShowFinishRun));

        if (value)
            StartActivityTicker();
        else
            StopActivityTicker();
    }

    partial void OnSuggestedAgentsMdChanged(string value)
    {
        ReviewSuggestedAgentsCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanReviewSuggestedAgents));
    }

    /// <summary>
    /// Drives <see cref="ActivityStatus"/> while a run is in flight. The
    /// workbench set one status message when the run started and did not touch
    /// it again until a step finished, so a long model call showed frozen text
    /// and read as a hung app. Unlike chat there is no token stream to end the
    /// wait, so this ticks until the run stops.
    /// </summary>
    private void StartActivityTicker()
    {
        StopActivityTicker();
        _activityCts = new CancellationTokenSource();
        var token = _activityCts.Token;
        RestartActivityClock();

        _ = Task.Run(async () =>
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    await Task.Delay(ActivityTickMs, token);
                    if (token.IsCancellationRequested) return;
                    RunOnUi(UpdateActivityStatus);
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
        }, token);
    }

    private void StopActivityTicker()
    {
        _activityCts?.Cancel();
        _activityCts?.Dispose();
        _activityCts = null;
        _activityClock.Reset();
        ActivityStatus = string.Empty;
    }

    /// <summary>
    /// Each step restarts the clock and picks a new starting word, so the line
    /// reports how long the CURRENT step has taken rather than the whole run,
    /// and a long run does not show the same rotation over and over.
    /// </summary>
    private void RestartActivityClock()
    {
        _activityWordOffset = Random.Shared.Next(AgentActivityPhase.WhimsyWords.Count);
        _activityClock.Restart();
        UpdateActivityStatus();
    }

    private void UpdateActivityStatus()
    {
        var elapsed = _activityClock.ElapsedMilliseconds;
        ActivityStatus = AgentActivityPhase.Describe(
            elapsed,
            IsRunning,
            CurrentTask?.StepCount ?? 0,
            _activityWordOffset + (int)(elapsed / 2_500));
    }
}
