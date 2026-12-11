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
    public bool CanSaveWorkspaceFile => !IsRunning
        && SelectedWorkspaceFile is not null
        && WorkspaceEditorDirty;

    public AgentViewModel(
        IAgentService agent,
        IAgentTaskStateStore store,
        IAgentWorkspaceMemoryStore workspaceMemory,
        IAgentWorkspaceTools workspaceTools,
        ILlmService llm,
        RagQueryService rag,
        IRuntimeLogService logs,
        IWorkspaceAnalysisService workspaceAnalysis,
        IWorkspaceActivationService workspaceActivation,
        IWorkspaceManifestStore workspaceManifests,
        ISettingsService? settings = null,
        ILessonStore? lessons = null,
        IVoiceOrchestrator? voice = null,
        AgentScenarioSuiteViewModel? scenarioSuite = null,
        Hermaeus.Services.Recall.RecallIndexingService? recallIndexing = null,
        IToastService? toasts = null,
        IAgentTaskCommandOwner? commandOwner = null,
        IAudioFeedbackService? audioFeedback = null)
    {
        _toasts = toasts;
        _agent = agent;
        _store = store;
        _recallIndexing = recallIndexing;
        _workspaceMemory = workspaceMemory;
        _workspaceTools = workspaceTools;
        _llm = llm;
        _rag = rag;
        _logs = logs;
        _workspaceAnalysis = workspaceAnalysis;
        _workspaceActivation = workspaceActivation;
        _workspaceManifests = workspaceManifests;
        _settings = settings;
        _lessons = lessons;
        _voice = voice;
        _audioFeedback = audioFeedback;
        ScenarioSuite = scenarioSuite;
        _commandOwner = commandOwner ?? new AgentTaskCommandOwner();
        _patchReview = new AgentPatchReviewService(workspaceTools, store, workspaceManifests, _commandOwner);
        // r12 03-runtime-vm-correctness.md 3.5: defaulting to the whole user
        // profile meant every startup (and every Agent panel navigation)
        // silently enumerated and analyzed it, writing a "Workspace profile"
        // workspace-memory entry for a folder the user never chose. The
        // existing HasWorkspace empty-state UI (r8 2.6) already handles "no
        // workspace selected"; LoadAsync's own guards skip file listing and
        // analysis while it is empty.

        RecentTasks.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(RecentTaskCount));
            OnPropertyChanged(nameof(HasTaskHistory));
        };

        ReviewQueue.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(ReviewQueueCount));
            OnPropertyChanged(nameof(ReviewQueueLabel));
            OnPropertyChanged(nameof(HasReviewQueue));
            OnPropertyChanged(nameof(HasDecisionWaiting));
        };

        WorkspaceMemory.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(WorkspaceMemoryCount));
            OnPropertyChanged(nameof(HasWorkspaceMemory));
        };

        WorkspaceFiles.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(WorkspaceFileCount));
            OnPropertyChanged(nameof(HasWorkspaceFiles));
        };

        RetrievedContext.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(RetrievedContextCount));
            OnPropertyChanged(nameof(HasRetrievedContext));
        };

        QueuedPatches.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(QueuedPatchCount));
            OnPropertyChanged(nameof(PendingPatchCount));
            OnPropertyChanged(nameof(ShowPendingPatchBadge));
            OnPropertyChanged(nameof(AppliedPatchCount));
            OnPropertyChanged(nameof(RejectedPatchCount));
            OnPropertyChanged(nameof(BlockedPatchCount));
            OnPropertyChanged(nameof(HasQueuedPatches));
        };

        ProjectInstructions.CollectionChanged += (_, _) => OnPropertyChanged(nameof(ProjectInstructionCount));
        CommandRecipes.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(CommandRecipeCount));
            // The capability text names this workspace's declared recipes
            // (r26 03 3.1), so it is derived state over this collection.
            RefreshCapabilityNotes();
        };
        WorkspaceRisks.CollectionChanged += (_, _) => OnPropertyChanged(nameof(WorkspaceRiskCount));
        NewLessons.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasNewLessons));

        RefreshCapabilityNotes();
    }

    public bool HasTaskHistory => RecentTaskCount > 0;
    public bool HasReviewQueue => ReviewQueueCount > 0;

    /// <summary>
    /// Whether the pinned decision strip has anything to show. Approval cards
    /// remain here; reply and continue actions are summarized here and owned
    /// by the Run tab beside the response they act on.
    /// </summary>
    public bool HasNonReviewDecision => IsWaitingForReply || ShowContinueBox;
    public bool HasDecisionWaiting => HasReviewQueue || HasNonReviewDecision;
    public string DecisionStripLabel => HasReviewQueue ? ReviewQueueLabel : "Action needed in Run";

    /// <summary>Plain-language next step for the normal workbench flow, not an internal state label.</summary>
    public string NextUserActionLabel => DescribeNextUserAction(CurrentTask);

    public static string DescribeNextUserAction(AgentTaskState? task) => task switch
    {
        null => "Describe a goal, choose a workspace and model, then start the agent.",
        { Status: AgentTaskStatus.Running } => "Agent is working. You can follow progress above or stop the task.",
        { Status: AgentTaskStatus.WaitingForUser, PendingToolAction: not null } => "Review the requested action above, then approve or reject it.",
        { StepBudgetExhausted: true } => "Step budget exhausted. Add steps or continue the remaining plan, or stop the task.",
        { Status: AgentTaskStatus.WaitingForUser } => "Agent needs your answer. Reply below its response in the Run tab.",
        { Status: AgentTaskStatus.Blocked, UserTransitions: var transitions } when transitions.LastOrDefault()?.Kind == AgentTaskTransitionKind.StopRun
            => "The run was stopped. Review its outcome, continue planned work, add an instruction, or finish it.",
        { Status: AgentTaskStatus.Blocked } => "Agent is blocked. Read the reason in Run, then provide an instruction or change the workspace policy.",
        { Status: AgentTaskStatus.Complete } => "Review the outcome below, then inspect Changes or start a follow-up task.",
        { Status: AgentTaskStatus.Failed } => "Review the failure and transcript, then provide a new instruction or start again.",
        { Status: AgentTaskStatus.Cancelled } => "This task was stopped. Review its outcome or start a new task.",
        _ => "Review the task details, then run or continue it when ready."
    };

    public bool HasNewLessons => NewLessons.Count > 0;
    public bool HasWorkspaceMemory => WorkspaceMemoryCount > 0;
    public bool HasWorkspaceFiles => WorkspaceFileCount > 0;
    public bool HasRetrievedContext => RetrievedContextCount > 0;
    public int WorkspaceFileCount => WorkspaceFiles.Count;
    public int ProjectInstructionCount => ProjectInstructions.Count;
    public int CommandRecipeCount => CommandRecipes.Count;
    public int WorkspaceRiskCount => WorkspaceRisks.Count;

    /// <summary>
    /// Re-entrancy-safe (r12 02-async-and-threading.md 2.5): overlapping
    /// callers (startup, Agent panel navigation) share the one in-flight
    /// load instead of each running their own Clear/re-add pass.
    /// </summary>
    [RelayCommand]
    public Task LoadAsync()
    {
        if (_loadTask is { IsCompleted: false } inFlight)
            return inFlight;

        var task = LoadCoreAsync();
        _loadTask = task;
        return task;
    }

    private async Task LoadCoreAsync()
    {
        try
        {
            // r12 03-runtime-vm-correctness.md 3.4: GetModelsAsync/GetDatasetsAsync
            // always materialize fresh instances, so a stale-reference
            // ??= kept the ComboBox pointing at an object no longer in
            // AvailableModels/Datasets (renders blank) while CanStart still
            // passed on the stale id. Re-match by id like Chat does.
            var previousModelId = SelectedModel?.Id;
            var previousDatasetId = SelectedDataset?.Id;

            var models = await _llm.GetModelsAsync();
            AvailableModels.Clear();
            foreach (var model in models.Where(m => m.IsVisible)) AvailableModels.Add(model);
            SelectedModel = AvailableModels.FirstOrDefault(m => m.Id == previousModelId) ?? AvailableModels.FirstOrDefault();

            var datasets = await _rag.GetDatasetsAsync();
            Datasets.Clear();
            foreach (var dataset in datasets) Datasets.Add(dataset);
            SelectedDataset = previousDatasetId is null ? null : Datasets.FirstOrDefault(d => d.Id == previousDatasetId);

            await RefreshRecentAsync();
            await RefreshReviewQueueAsync();
            await RefreshWorkspaceMemoryAsync();
            await RefreshLessonsAsync();
            await RefreshWorkspaceFilesAsync();
            await ExplainWorkspaceAsync();
            if (ScenarioSuite is not null)
            {
                ScenarioSuite.ModelId = string.Empty;
                await ScenarioSuite.LoadDefinitionsAsync();
                ScenarioSuite.ModelId = SelectedModel?.Id ?? string.Empty;
            }
        }
        catch (Exception ex)
        {
            SetError(ex.Message);
        }
    }

    /// <summary>doc 04 4.1: registered next to the ViewModel that owns the action.</summary>
    public void RegisterCommands(ICommandRegistry registry)
    {
        registry.Register(new AppCommand(
            Id: "agent.start-task", Title: "Start agent task", Area: "Agent",
            Description: "Start a new agent task with the current goal.",
            Keywords: ["agent", "task", "start", "run"], Shortcut: "",
            CanExecute: () => StartCommand.CanExecute(null),
            DisabledReason: () => string.IsNullOrWhiteSpace(GoalText) ? "No goal entered." : "Agent is already running.",
            Execute: () => StartCommand.ExecuteAsync(null)));

        registry.Register(new AppCommand(
            Id: "agent.stop-task", Title: "Stop agent task", Area: "Agent",
            Description: "Stop the running agent task.",
            Keywords: ["agent", "stop", "cancel"], Shortcut: "",
            CanExecute: () => IsRunning,
            DisabledReason: () => "No agent task is running.",
            Execute: () => { StopCommand.Execute(null); return Task.CompletedTask; }));

        registry.Register(new AppCommand(
            Id: "agent.choose-workspace-root", Title: "Choose workspace folder", Area: "Agent",
            Description: "Pick the folder the agent works in.",
            Keywords: ["agent", "workspace", "folder", "root"], Shortcut: "",
            CanExecute: () => RequestWorkspaceRootPicker is not null,
            DisabledReason: () => "Workspace picker is not available.",
            Execute: () => { RequestWorkspaceRootPicker?.Invoke(); return Task.CompletedTask; }));
    }

    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task StartAsync()
    {
        var viewGeneration = ++_taskViewGeneration;
        IsRunning = true;
        var runCompletion = BeginRun();
        _stopRequested = false;
        _activeRunTaskId = null;
        IsError = false;
        StatusMessage = string.Empty;
        _cts = new CancellationTokenSource();
        try
        {
            _logs.Add(new RuntimeLogEntry(DateTime.UtcNow, RuntimeLogLevel.Info, RuntimeLogCategory.Agent,
                $"Agent started: {GoalText}"));
            var created = await _agent.CreateTaskAsync(GoalText, BuildOptions(), _cts.Token, ActiveProjectId);
            if (viewGeneration != _taskViewGeneration)
                return;
            CurrentTask = created;
            _openedTaskId = CurrentTask.TaskId;
            _activeRunTaskId = CurrentTask.TaskId;
            _currentTaskParentGoal = string.Empty;
            Narrate("Agent task started.", VoicePriority.Normal, $"{CurrentTask.TaskId}:started");
            await RunAgentLoopAsync();
            await RefreshRecentAsync();
            // A run that pauses for approval belongs in the queue immediately
            // (r26 01 1.4); it used to wait for a manual refresh click.
            await RefreshReviewQueueAsync();
        }
        catch (OperationCanceledException)
        {
            await FinalizeRequestedStopAsync();
            StatusMessage = _stopRequested ? "Agent stopped. Completed work remains available." : "Agent stopped.";
        }
        catch (Exception ex) { SetError(ex.Message); }
        finally
        {
            IsRunning = false;
            _cts?.Dispose();
            _cts = null;
            StartCommand.NotifyCanExecuteChanged();
            RunStepCommand.NotifyCanExecuteChanged();
            SendReplyCommand.NotifyCanExecuteChanged();
            ContinuePlannedTaskCommand.NotifyCanExecuteChanged();
            FinishTaskCommand.NotifyCanExecuteChanged();
            _activeRunTaskId = null;
            _stopRequested = false;
            CompleteRun(runCompletion);
        }
    }

    [RelayCommand(CanExecute = nameof(CanRunStep))]
    private async Task RunStepAsync()
    {
        IsRunning = true;
        var runCompletion = BeginRun();
        _stopRequested = false;
        _activeRunTaskId = CurrentTask?.TaskId;
        IsError = false;
        _cts = new CancellationTokenSource();
        try
        {
            _logs.Add(new RuntimeLogEntry(DateTime.UtcNow, RuntimeLogLevel.Info, RuntimeLogCategory.Agent,
                $"Agent step started for task {CurrentTask?.TaskId}"));
            await RunCurrentStepAsync();
            await RefreshRecentAsync();
            await RefreshReviewQueueAsync();
        }
        catch (OperationCanceledException)
        {
            await FinalizeRequestedStopAsync();
            StatusMessage = _stopRequested ? "Agent stopped. Completed work remains available." : "Agent stopped.";
        }
        catch (Exception ex) { SetError(ex.Message); }
        finally
        {
            IsRunning = false;
            _cts?.Dispose();
            _cts = null;
            StartCommand.NotifyCanExecuteChanged();
            RunStepCommand.NotifyCanExecuteChanged();
            SendReplyCommand.NotifyCanExecuteChanged();
            ContinuePlannedTaskCommand.NotifyCanExecuteChanged();
            FinishTaskCommand.NotifyCanExecuteChanged();
            _activeRunTaskId = null;
            _stopRequested = false;
            CompleteRun(runCompletion);
        }
    }

    [RelayCommand]
    private Task StopAsync()
    {
        if (!IsRunning)
            return Task.CompletedTask;

        _stopRequested = true;
        _cts?.Cancel();
        return Task.CompletedTask;
    }

    public async Task ShutdownAsync(CancellationToken ct = default)
    {
        if (IsRunning)
        {
            _stopRequested = true;
            _cts?.Cancel();
        }

        Task? run;
        lock (_runGate)
            run = _runCompletion?.Task;
        if (run is not null)
            await run.WaitAsync(ct);
    }

    private TaskCompletionSource BeginRun()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_runGate)
            _runCompletion = completion;
        return completion;
    }

    private void CompleteRun(TaskCompletionSource completion)
    {
        completion.TrySetResult();
        lock (_runGate)
        {
            if (ReferenceEquals(_runCompletion, completion))
                _runCompletion = null;
        }
    }

    private async Task FinalizeRequestedStopAsync()
    {
        if (!_stopRequested || string.IsNullOrWhiteSpace(_activeRunTaskId))
            return;

        try
        {
            CurrentTask = await _agent.StopTaskAsync(_activeRunTaskId, CancellationToken.None);
            RefreshTaskPreview();
            await RefreshRecentAsync();
            await RefreshReviewQueueAsync();
        }
        catch (Exception ex)
        {
            SetError($"The run stopped, but its stop transition could not be recorded: {ex.Message}");
        }
    }

    /// <summary>
    /// r19 3.2: once a task is loaded the workbench is visually and mentally
    /// owned by it and nothing said "you can just type a new goal" - the
    /// owner read that as impossible. Clears composer/preview state only;
    /// never touches the persisted task (Recent tasks still resumes it
    /// exactly as before) and never clears the review queue.
    /// </summary>
    public bool CanShowNewTaskButton => !IsRunning && CurrentTask is not null;
    private bool CanNewTask() => CanShowNewTaskButton;

    [RelayCommand(CanExecute = nameof(CanNewTask))]
    private void NewTask()
    {
        ++_taskViewGeneration;
        CurrentTask = null;
        _openedTaskId = null;
        _currentTaskParentGoal = string.Empty;
        GoalText = string.Empty;
        ReplyText = string.Empty;
        ContinueInstructionText = string.Empty;
        DraftRationale = string.Empty;
        DraftProposedContent = string.Empty;
        DraftPreview = string.Empty;
        SelectedTabIndex = RunTabIndex;
        StatusMessage = "New task ready. Describe a goal, choose a workspace and model, then start the agent.";
        IsError = false;
        RetrievedContext.Clear();
        ContextReceipt.Clear();
        NewLessons.Clear();
        QueuedPatches.Clear();
        LedgerFiles.Clear();
        LedgerCommands.Clear();
        LedgerApprovals.Clear();
        SelectedLedgerFile = null;
        NextActionPreview = string.Empty;
        LogPreview = string.Empty;
        RunOutcome = AgentRunOutcomeSummary.None;
        ClearSelectedWorkspaceFile();
        RefreshTaskPreview();
    }

    [RelayCommand]
    private async Task DeleteRecentTaskAsync(AgentTaskListItemViewModel? item)
    {
        if (item is null || !item.CanDelete || RequestDeleteTaskConfirmation is null)
            return;
        if (!await RequestDeleteTaskConfirmation(item))
            return;

        try
        {
            await _agent.DeleteTaskAsync(item.TaskId);
            if (CurrentTask?.TaskId == item.TaskId)
                NewTask();
            await RefreshRecentAsync();
            await RefreshReviewQueueAsync();
            StatusMessage = $"Deleted historical agent run: {item.GoalPreview}";
        }
        catch (Exception ex)
        {
            SetError(ex.Message);
        }
    }

    /// <summary>
    /// Takes a bare task id, not an item view model (r16
    /// 03-workbench-and-desktop.md 3.1), so both the recent-tasks list
    /// (<see cref="AgentTaskListItemViewModel.TaskId"/>) and the review
    /// queue's Open button (<see cref="AgentReviewQueueItemViewModel.TaskId"/>)
    /// can invoke this same command.
    /// </summary>
    [RelayCommand]
    private async Task LoadTaskAsync(string? taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId)) return;
        var viewGeneration = ++_taskViewGeneration;
        ClearSelectedWorkspaceFile();
        var loaded = await _store.LoadAsync(taskId);
        if (viewGeneration != _taskViewGeneration)
            return;
        CurrentTask = loaded;
        _openedTaskId = CurrentTask?.TaskId;
        SelectedTabIndex = RunTabIndex;

        // r25 follow-up: r16 1.4 persists the workspace a task was created against,
        // precisely so an approval executes where it was approved. Resuming the task
        // never restored it into the workbench, so the box still showed whatever was
        // there before and the user had to remember and retype it.
        if (CurrentTask?.WorkspaceRoot is { Length: > 0 } persistedRoot
            && !string.Equals(WorkspaceRoot, persistedRoot, StringComparison.OrdinalIgnoreCase))
            WorkspaceRoot = persistedRoot;

        // Opening a child directly (recent-tasks list, review queue Open) has
        // no other cue that it belongs to a parent orchestration run (r16
        // 03-workbench-and-desktop.md 3.1's "clicking a child shows its
        // parent context" acceptance) - the review queue's own ParentGoal
        // column only covers items still in that queue.
        _currentTaskParentGoal = CurrentTask?.ParentTaskId is { Length: > 0 } parentId
            ? (await _store.LoadAsync(parentId))?.Goal ?? string.Empty
            : string.Empty;

        if (viewGeneration != _taskViewGeneration || CurrentTask?.TaskId != taskId)
            return;

        RefreshTaskPreview();
        await RefreshQueuedPatchesCoreAsync(viewGeneration, taskId);
        await RefreshNewLessonsAsync(viewGeneration, taskId);
        RunStepCommand.NotifyCanExecuteChanged();
    }

    private string _currentTaskParentGoal = string.Empty;
    /// <summary>"for: &lt;parent goal&gt;" when the open task is a sub-task child, empty otherwise.</summary>
    public string CurrentTaskParentGoalLabel => _currentTaskParentGoal.Length > 0 ? $"for: {_currentTaskParentGoal}" : string.Empty;
    public bool HasCurrentTaskParentGoal => _currentTaskParentGoal.Length > 0;

    [RelayCommand]
    private async Task RefreshReviewQueueAsync()
    {
        ReviewQueue.Clear();
        var options = BuildOptions();
        foreach (var item in await _store.ListReviewQueueAsync())
        {
            var fullState = await _store.LoadAsync(item.TaskId);
            // The recipe preview describes what a pending run_command would
            // execute; it must reflect the TASK's own workspace, not the
            // workbench's active one (r16 01-orchestration-hardening.md 1.4).
            var previewOptions = item.WorkspaceRoot is { Length: > 0 } root ? options with { WorkspaceRoot = root } : options;
            var preview = item.PendingToolAction is null ? string.Empty : AgentApprovalPreview.Describe(item.PendingToolAction, previewOptions);
            ReviewQueue.Add(new AgentReviewQueueItemViewModel(item, preview, WorkspaceRoot, AvailableModels, fullState)
            {
                UndeclaredCommandFamily = ResolveUndeclaredFamily(item)
            });
        }
    }
}
