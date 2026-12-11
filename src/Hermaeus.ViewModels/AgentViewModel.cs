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

public partial class AgentViewModel : ViewModelBase
{
    private Func<DraftPatchPreviewRequest, Task<bool>>? _requestDraftPatchPreview;
    public Func<DraftPatchPreviewRequest, Task<bool>>? RequestDraftPatchPreview
    {
        get => _requestDraftPatchPreview;
        set
        {
            _requestDraftPatchPreview = value;
            ReviewSuggestedAgentsCommand.NotifyCanExecuteChanged();
            OnPropertyChanged(nameof(CanReviewSuggestedAgents));
        }
    }
    public Func<string, Task<bool>>? RequestCopyToClipboard { get; set; }

    [RelayCommand]
    private async Task CopyResponseAsync()
    {
        var text = CurrentTaskSummaryLabel;
        if (RequestCopyToClipboard is null || string.IsNullOrWhiteSpace(text))
        {
            StatusMessage = "Response copying is unavailable.";
            return;
        }

        StatusMessage = await RequestCopyToClipboard(text) ? "Copied Agent response." : "Could not copy Agent response.";
    }
    /// <summary>
    /// Emitted before RewindTaskAsync touches anything, listing exactly which
    /// files will be restored and which will be deleted; returning false
    /// cancels without reverting a single file (r23 1.4). Destructive-adjacent,
    /// so this confirmation is never optional and has no "do not ask again".
    /// </summary>
    public Func<AgentTaskRewindConfirmation, Task<bool>>? RequestRewindConfirmation { get; set; }
    private readonly IAgentService _agent;
    private readonly IAgentTaskStateStore _store;
    private readonly Hermaeus.Services.Recall.RecallIndexingService? _recallIndexing;
    private readonly IAgentWorkspaceMemoryStore _workspaceMemory;
    private readonly IAgentWorkspaceTools _workspaceTools;
    private readonly ILlmService _llm;
    private readonly RagQueryService _rag;
    private readonly IRuntimeLogService _logs;
    private readonly IWorkspaceAnalysisService _workspaceAnalysis;
    private readonly IWorkspaceActivationService _workspaceActivation;
    private readonly IWorkspaceManifestStore _workspaceManifests;
    private readonly AgentPatchReviewService _patchReview;
    private readonly IAgentTaskCommandOwner _commandOwner;
    private readonly ISettingsService? _settings;
    private readonly ILessonStore? _lessons;
    private readonly IVoiceOrchestrator? _voice;
    private readonly IAudioFeedbackService? _audioFeedback;
    /// <summary>r29 doc 03 3.5: steering refusals need a reason the user sees.
    /// Optional so the existing test constructions are unaffected.</summary>
    private readonly IToastService? _toasts;
    private CancellationTokenSource? _cts;
    private readonly object _runGate = new();
    private TaskCompletionSource? _runCompletion;
    private string? _activeRunTaskId;
    private bool _stopRequested;
    /// <summary>
    /// The task id the user actually opened (Start or LoadTask), independent
    /// of which task an in-flight orchestrated run's steps currently belong
    /// to. During orchestration, onStep fires with the running CHILD's step
    /// results (r15 02-orchestration-ui.md 2.2); CurrentTask must keep
    /// pointing at this id rather than flip to whichever child is active.
    /// </summary>
    private string? _openedTaskId;
    private string _activeWorkspaceVoiceProfile = string.Empty;
    private Task? _loadTask;
    private CancellationTokenSource? _workspaceFileQueryCts;
    private int _workspaceFilesGeneration;
    private int _workspaceFileSelectionGeneration;
    private string? _workspaceFilesErrorMessage;
    private string? _workspaceFileLoadErrorMessage;
    private int _taskViewGeneration;
    private bool _preserveWorkspaceEditorOnRefresh;
    private string _workspaceFileRevisionHash = string.Empty;
    private bool _workspaceFileRevisionExisted;

    public UiBoundCollection<LlmModel> AvailableModels { get; } = [];
    public UiBoundCollection<RagDataset> Datasets { get; } = [];
    public UiBoundCollection<AgentTaskListItemViewModel> RecentTasks { get; } = [];
    public UiBoundCollection<AgentReviewQueueItemViewModel> ReviewQueue { get; } = [];
    public UiBoundCollection<AgentWorkspaceMemoryEntryViewModel> WorkspaceMemory { get; } = [];
    public UiBoundCollection<AgentLessonViewModel> Lessons { get; } = [];
    /// <summary>Lessons newly created (not merely reinforced) by the open task, for the "new lessons" review strip (r6 3.3).</summary>
    public UiBoundCollection<AgentLessonViewModel> NewLessons { get; } = [];
    public UiBoundCollection<AgentWorkspaceFileViewModel> WorkspaceFiles { get; } = [];
    public UiBoundCollection<AgentContextItemViewModel> RetrievedContext { get; } = [];
    /// <summary>Per-section counts/token estimates for the most recent step's context pack (r6 1.5).</summary>
    public UiBoundCollection<AgentContextReceiptSectionViewModel> ContextReceipt { get; } = [];
    public UiBoundCollection<AgentDraftPatchViewModel> QueuedPatches { get; } = [];
    /// <summary>The Run Ledger's files section for the open task, folding in any orchestration children (r23 1.1/1.2).</summary>
    public UiBoundCollection<AgentLedgerFileEntryViewModel> LedgerFiles { get; } = [];
    public UiBoundCollection<AgentLedgerCommandEntryViewModel> LedgerCommands { get; } = [];
    public UiBoundCollection<AgentLedgerApprovalEntryViewModel> LedgerApprovals { get; } = [];
    public UiBoundCollection<ProjectInstructionFileViewModel> ProjectInstructions { get; } = [];
    public UiBoundCollection<WorkspaceCommandRecipeViewModel> CommandRecipes { get; } = [];
    public UiBoundCollection<string> WorkspaceRisks { get; } = [];
    public UiBoundCollection<string> InstructionWarnings { get; } = [];
    /// <summary>Raw glob rules behind WorkspacePolicySummary, for the capability disclosure's expandable detail (r23 3.3). Read-only; the manifest is hand-edited, not edited from here.</summary>
    public UiBoundCollection<string> WorkspacePolicyRules { get; } = [];
    [ObservableProperty] private string _workspacePolicySummary = string.Empty;
    public bool HasWorkspacePolicy => WorkspacePolicySummary.Length > 0;
    partial void OnWorkspacePolicySummaryChanged(string value)
    {
        OnPropertyChanged(nameof(HasWorkspacePolicy));
        RefreshCapabilityNotes();
    }

    /// <summary>
    /// r26 03 3.1: derived from the executor's tool set, this workspace's own
    /// declared command recipes, its policy summary and whether an MCP bridge
    /// is configured, instead of the five hardcoded sentences this used to be.
    /// Rebuilt by <see cref="RefreshCapabilityNotes"/> whenever any of those change.
    /// </summary>
    public UiBoundCollection<string> CapabilityNotes { get; } = [];

    public string CapabilityLabel => "What the agent can do here";

    private void RefreshCapabilityNotes()
    {
        var notes = AgentCapabilityNotes.Describe(new AgentCapabilityContext(
            HasWorkspace: !string.IsNullOrWhiteSpace(WorkspaceRoot),
            CommandRecipes: [.. CommandRecipes.Select(recipe => recipe.Command)],
            WorkspacePolicySummary: WorkspacePolicySummary,
            HasMcpBridge: _settings?.Settings.Mcp.Servers.Any(server => server.Enabled) == true));

        CapabilityNotes.Clear();
        foreach (var note in notes) CapabilityNotes.Add(note);
    }

    /// <summary>
    /// Drives the workbench's Scenario Evals panel (r7): deterministic
    /// behaviour checks run against isolated sandbox copies of small
    /// scenario workspaces. Null only when a caller constructs
    /// <see cref="AgentViewModel"/> without it (existing tests that do not
    /// exercise this panel); real DI wiring always supplies one.
    /// </summary>
    public AgentScenarioSuiteViewModel? ScenarioSuite { get; }

    public Action? RequestWorkspaceRootPicker { get; set; }
    /// <summary>Opens a path with the OS default handler (same shape as LogsViewModel.RequestOpenFolder); used here for the synthesis report.md (r15 02-orchestration-ui.md 2.4).</summary>
    public Action<string>? RequestOpenFolder { get; set; }
    public Func<AgentTaskListItemViewModel, Task<bool>>? RequestDeleteTaskConfirmation { get; set; }

    /// <summary>r24 doc 01 1.6: id of the active project, captured onto every new task at
    /// creation time. Wired by MainWindowViewModel; a running task never rereads this.</summary>
    public string ActiveProjectId { get; set; } = string.Empty;

    /// <summary>r24 doc 01 1.6: pre-fills the workspace root box from a newly activated
    /// project's folder root. Pre-fill only, never auto-select: it never overwrites a
    /// root the user already has typed, and starting a task still requires the user's
    /// own confirmation exactly as before (docs/features.md 300-303).</summary>
    public void PrefillWorkspaceRootFromProject(string folderRoot)
    {
        if (string.IsNullOrWhiteSpace(WorkspaceRoot) && !string.IsNullOrWhiteSpace(folderRoot))
            WorkspaceRoot = folderRoot;
    }

    /// <summary>Drives the "no workspace selected" empty state (r8 02-onboarding-and-usability.md 2.6).</summary>
    public bool HasWorkspace => !string.IsNullOrWhiteSpace(WorkspaceRoot) && Directory.Exists(WorkspaceRoot);

    public bool CanReviewSuggestedAgents => HasWorkspace
        && !IsRunning
        && RequestDraftPatchPreview is not null
        && SuggestedAgentsMd.Length > 0
        && !File.Exists(Path.Combine(WorkspaceRoot, "AGENTS.md"));

    /// <summary>An orchestration parent whose synthesis has written report.md (r15 02-orchestration-ui.md 2.4).</summary>
    public bool HasReport => CurrentTask is { SubTaskPlan.Count: > 0 } && File.Exists(ReportPath);
    private string ReportPath => CurrentTask is null ? string.Empty : Path.Combine(_store.GetTaskDirectory(CurrentTask.TaskId), "report.md");

    /// <summary>Whether the persisted state, transcript, trace and log folder for the open run is available to inspect.</summary>
    public bool HasTaskArtifacts => CurrentTask is not null
        && CurrentTask.TaskId.Length > 0
        && Directory.Exists(TaskArtifactDirectory);
    private string TaskArtifactDirectory => CurrentTask is null
        ? string.Empty
        : _store.GetTaskDirectory(CurrentTask.TaskId);

    /// <summary>
    /// Null-safe replacement for the Sub-tasks border's old
    /// <c>!!CurrentTask.SubTaskPlan.Count</c> binding (r16
    /// 03-workbench-and-desktop.md 3.4): a compiled binding with a null
    /// <c>CurrentTask</c> intermediate produces UnsetValue, which leaves
    /// IsVisible at its default true - the empty "Sub-tasks" chrome showed
    /// on a fresh workbench before any task was loaded.
    /// </summary>
    public bool HasSubTaskPlan => CurrentTask is { SubTaskPlan.Count: > 0 };

    [RelayCommand]
    private void OpenReport()
    {
        if (HasReport)
            RequestOpenFolder?.Invoke(ReportPath);
    }

    [RelayCommand]
    private void OpenTaskArtifacts()
    {
        if (!HasTaskArtifacts)
        {
            StatusMessage = "Run artifacts are not available for this task.";
            return;
        }

        RequestOpenFolder?.Invoke(TaskArtifactDirectory);
        StatusMessage = "Opened the run artifacts. The folder contains persisted state, transcript, trace, and log files.";
    }

    [ObservableProperty] private string _goalText = string.Empty;
    [ObservableProperty] private string _workspaceRoot = string.Empty;
    [ObservableProperty] private LlmModel? _selectedModel;
    [ObservableProperty] private RagDataset? _selectedDataset;
    [ObservableProperty] private AgentTaskState? _currentTask;
    [ObservableProperty] private bool _isRunning;

    /// <summary>
    /// The rotating "still working" line shown while a run is in flight
    /// ("Step 3: Weighing the plan... 12s"). Empty when idle, and for the
    /// first <see cref="AgentActivityPhase.GraceMs"/> of a step so a fast step
    /// never flickers a placeholder.
    /// </summary>
    [ObservableProperty] private string _activityStatus = string.Empty;
    public bool HasActivityStatus => ActivityStatus.Length > 0;
    partial void OnActivityStatusChanged(string value) => OnPropertyChanged(nameof(HasActivityStatus));

    /// <summary>Steps taken by the autonomous run currently in flight, which is what MaxAutoSteps actually caps.</summary>
    private int _stepsThisRun;

    private const int ActivityTickMs = 500;
    private readonly System.Diagnostics.Stopwatch _activityClock = new();
    private CancellationTokenSource? _activityCts;
    private int _activityWordOffset;
    [ObservableProperty] private string _statusMessage = string.Empty;
    [ObservableProperty] private string _currentStep = string.Empty;
    [ObservableProperty] private string _taskStatePreview = string.Empty;
    [ObservableProperty] private string _nextActionPreview = string.Empty;
    [ObservableProperty] private string _logPreview = string.Empty;
    [ObservableProperty] private string _workspaceFileQuery = string.Empty;
    [ObservableProperty] private AgentWorkspaceFileViewModel? _selectedWorkspaceFile;
    [ObservableProperty] private string _workspaceFilePreview = string.Empty;
    [ObservableProperty] private bool _workspaceEditorDirty;
    [ObservableProperty] private string _workspaceEditorStatus = string.Empty;
    [ObservableProperty] private string _draftRationale = string.Empty;
    [ObservableProperty] private string _draftProposedContent = string.Empty;
    [ObservableProperty] private string _draftPreview = string.Empty;
    [ObservableProperty] private string _workspaceFileSummary = string.Empty;
    [ObservableProperty] private bool _isError;
    [ObservableProperty] private bool _isAnalyzingWorkspace;
    [ObservableProperty] private string _workspaceProfileSummary = string.Empty;
    [ObservableProperty] private string _workspaceRepoType = string.Empty;
    [ObservableProperty] private string _workspaceLanguages = string.Empty;
    [ObservableProperty] private string _workspaceFrameworks = string.Empty;
    [ObservableProperty] private string _workspaceImportantFiles = string.Empty;
    [ObservableProperty] private string _workspaceRagIngestPlan = string.Empty;
    [ObservableProperty] private string _suggestedAgentsMd = string.Empty;
    [ObservableProperty] private string _replyText = string.Empty;
    [ObservableProperty] private string _workspaceVoiceProfileName = string.Empty;

    /// <summary>r23 2.3: presentation only - status stays Complete; a non-empty Reservations list just changes what this label says.</summary>
    public string CurrentTaskStatusLabel => CurrentTask switch
    {
        null => "No active task",
        { StepBudgetExhausted: true } => "Paused at step budget",
        { Status: AgentTaskStatus.Complete, Reservations.Count: > 0 } => "Complete with reservations",
        { Status: AgentTaskStatus.Blocked, UserTransitions: var transitions } when transitions.LastOrDefault()?.Kind == AgentTaskTransitionKind.StopRun => "Stopped",
        { Status: AgentTaskStatus.WaitingForUser, PendingToolAction: not null } => "Approval needed",
        { Status: AgentTaskStatus.WaitingForUser } => "Waiting for your answer",
        { Status: AgentTaskStatus.Interrupted } => "Recovered after interruption",
        _ => AgentPresentationText.TaskStatus(CurrentTask.Status)
    };
    public bool HasReservations => CurrentTask is { Reservations.Count: > 0 };
    /// <summary>
    /// Plain "step N/max" for an ordinary task; "sub-task X/N, step Y" for
    /// an orchestration parent, sourced from SubTaskPlan and
    /// OrchestrationStepsUsed rather than the parent's own (low) StepCount,
    /// which only counts the parent's own propose/synthesis steps
    /// (r15 02-orchestration-ui.md 2.2).
    /// </summary>
    public string CurrentStepCountLabel
    {
        get
        {
            if (CurrentTask is null) return string.Empty;
            if (CurrentTask.SubTaskPlan.Count == 0)
            {
                // StepCount is the task's whole life; MaxAutoSteps caps ONE
                // autonomous run. Printing them as "step 111/20" compared two
                // different things and read as a broken counter. The budget is
                // only shown while a run is actually spending it.
                var total = $"step {CurrentTask.StepCount}";
                if (!IsRunning || _stepsThisRun <= 0)
                    return total;

                var budget = Math.Max(_settings?.Settings.Agent.MaxAutoSteps ?? 20, 1);
                return $"{total} ({_stepsThisRun} of {budget} this run)";
            }

            var specs = CurrentTask.SubTaskPlan;
            var firstUnfinished = specs.FindIndex(s => s.Status is AgentSubTaskStatus.Pending or AgentSubTaskStatus.Running);
            var progress = firstUnfinished < 0 ? specs.Count : firstUnfinished + 1;
            return $"sub-task {progress}/{specs.Count}, step {CurrentTask.OrchestrationStepsUsed}";
        }
    }
    public string CurrentTaskGoalLabel => CurrentTask is null || string.IsNullOrWhiteSpace(CurrentTask.Goal) ? "No goal loaded" : CurrentTask.Goal;
    public string CurrentTaskModelLabel => CurrentTask is null || string.IsNullOrWhiteSpace(CurrentTask.ModelId)
        ? string.Empty
        : $"{(string.IsNullOrWhiteSpace(CurrentTask.ModelDisplayName) ? CurrentTask.ModelId : CurrentTask.ModelDisplayName)} ({CurrentTask.ModelId})";
    public string CurrentTaskSummaryLabel
    {
        get
        {
            if (CurrentTask is null)
                return "No summary yet";
            if (CurrentTask.StepBudgetExhausted)
                return "The automatic run paused after reaching its step budget. Continue to resume the remaining work.";
            if (CurrentTask.Status is (AgentTaskStatus.Complete or AgentTaskStatus.Failed or AgentTaskStatus.Cancelled or AgentTaskStatus.Interrupted)
                && !string.IsNullOrWhiteSpace(CurrentTask.LastUserMessage))
                return CurrentTask.LastUserMessage;
            return string.IsNullOrWhiteSpace(CurrentTask.Summary) ? "No summary yet" : CurrentTask.Summary;
        }
    }

    /// <summary>r19 3.1/3.3: a task that will not resume its own loop without user action - the
    /// Continue affordance and New task button both key off this.</summary>
    public bool IsTaskTerminal => CurrentTask?.Status is AgentTaskStatus.Complete or AgentTaskStatus.Failed
        or AgentTaskStatus.Blocked or AgentTaskStatus.Cancelled or AgentTaskStatus.Interrupted;

    /// <summary>r19 3.3: presentation only - a terminal task whose own plan still lists pending
    /// steps declared victory prematurely; pairs with the Continue box (3.1) to answer
    /// "it stopped halfway, now what".</summary>
    public string PrematureCompleteNote => CurrentTask?.StepBudgetExhausted == true
        ? "Paused after reaching the automatic step budget."
        : CurrentTask is { } t && IsTaskTerminal && t.PendingSteps.Count > 0
        ? $"Finished with {t.PendingSteps.Count} planned step{(t.PendingSteps.Count == 1 ? "" : "s")} not run."
        : string.Empty;
    public bool HasPrematureCompleteNote => !string.IsNullOrEmpty(PrematureCompleteNote);
    public bool HasUnfinishedSubTaskPlan => CurrentTask is { SubTaskPlan.Count: > 0 }
        && CurrentTask.SubTaskPlan.Any(spec => spec.Status is AgentSubTaskStatus.Pending or AgentSubTaskStatus.Running);

    /// <summary>r23 2.1: the task is paused at the opt-in plan-approval checkpoint, distinct from an ordinary ask_user reply-wait.</summary>
    public bool IsWaitingForPlanApproval => CurrentTask is { Status: AgentTaskStatus.WaitingForUser, PendingToolAction: null } && CurrentTask.PlanApprovalPending;
    /// <summary>The existing "Continue task" box (r19 3.1) also covers resuming past the plan-approval checkpoint (r23 2.1) - same mechanism, ContinueTaskAsync, either way.</summary>
    public bool ShowContinueBox => IsTaskTerminal || IsWaitingForPlanApproval;
    /// <summary>r23 2.2: "revised at step N" annotation on the plan panel, shown once set_plan has replaced a non-empty plan at least once.</summary>
    public string PlanRevisedLabel => CurrentTask?.PlanRevisedAtStep is { } step ? $"revised at step {step}" : string.Empty;
    public bool HasPlanRevision => PlanRevisedLabel.Length > 0;
    /// <summary>True when the task is asking a question, not waiting on a tool approval; only then does the reply box apply.</summary>
    public bool IsWaitingForReply => CurrentTask is { Status: AgentTaskStatus.WaitingForUser, PendingToolAction: null, StepBudgetExhausted: false };

    public bool IsStepBudgetExhausted => CurrentTask?.StepBudgetExhausted == true;
    public bool HasPendingPlan => CurrentTask is { PendingSteps.Count: > 0 };
    public string ContinueBoxTitle => IsStepBudgetExhausted ? "Continue after step budget" : "Continue task";
    public string ContinueInstructionWatermark => IsStepBudgetExhausted
        ? "Tell it what to do next"
        : "Describe the follow-up instruction";
    public bool ShowFinishRun => !IsRunning && CurrentTask is not null
        && !HasUnfinishedSubTaskPlan
        && (IsWaitingForReply || ShowContinueBox) && CurrentTask.PendingToolAction is null;
    public bool ShowRunStep => !IsRunning && CurrentTask is { Status: AgentTaskStatus.New or AgentTaskStatus.Running }
        && (SelectedModel is not null || !string.IsNullOrWhiteSpace(CurrentTask.ModelId));

    /// <summary>
    /// What the agent actually asked, shown with the reply box. The question
    /// only ever reached the log and the transcript, so the workbench offered
    /// somewhere to answer without saying what the question was.
    /// </summary>
    public string CurrentQuestion => CurrentTask?.LastUserMessage ?? string.Empty;
    public bool HasCurrentQuestion => CurrentQuestion.Length > 0;
    public int RecentTaskCount => RecentTasks.Count;
    public int ReviewQueueCount => ReviewQueue.Count;

    /// <summary>r26 01 1.5: the queue now lists only what needs a decision, so the label
    /// names the decision rather than the object it used to over-count.</summary>
    public string ReviewQueueLabel => ReviewQueueCount == 0
        ? "Nothing waiting on you"
        : $"{ReviewQueueCount} waiting on you";

    public int WorkspaceMemoryCount => WorkspaceMemory.Count;
    public int RetrievedContextCount => RetrievedContext.Count;
    public int QueuedPatchCount => QueuedPatches.Count;
    public int PendingPatchCount => QueuedPatches.Count(patch => patch.Status == AgentDraftPatchStatus.Pending);
    public int AppliedPatchCount => QueuedPatches.Count(patch => patch.Status == AgentDraftPatchStatus.Applied);
    public int RejectedPatchCount => QueuedPatches.Count(patch => patch.Status == AgentDraftPatchStatus.Rejected);
    public int BlockedPatchCount => QueuedPatches.Count(patch => patch.Status == AgentDraftPatchStatus.Blocked);
    public bool HasQueuedPatches => QueuedPatchCount > 0;

    /// <summary>
    /// Which workbench tab is showing. Not persisted: the Agent panel opens on
    /// Run every time, because Run is what the panel is for. Nothing in the
    /// app moves this on the user's behalf; a finished run lights the Changes
    /// badge and says so in the run outcome instead of jumping the page.
    /// </summary>
    [ObservableProperty] private int _selectedTabIndex = RunTabIndex;

    public const int RunTabIndex = 0;
    public const int ChangesTabIndex = 1;
    public const int WorkspaceTabIndex = 2;
    public const int HistoryTabIndex = 3;

    /// <summary>The Changes tab's badge: a patch waiting for review is work assigned to the
    /// user, so it earns a count. The other tabs get none; a badge that is always lit
    /// teaches the user to ignore badges.</summary>
    public bool ShowPendingPatchBadge => PendingPatchCount > 0;

    [RelayCommand]
    private void ShowChangesTab() => SelectedTabIndex = ChangesTabIndex;

    [RelayCommand]
    private void ShowRunTab() => SelectedTabIndex = RunTabIndex;

    [RelayCommand]
    private void ShowWorkspaceTab() => SelectedTabIndex = WorkspaceTabIndex;

    [RelayCommand]
    private void ShowHistoryTab() => SelectedTabIndex = HistoryTabIndex;

    private static readonly HashSet<AgentTaskStatus> RewindEligibleStatuses =
    [
        AgentTaskStatus.Complete, AgentTaskStatus.Failed, AgentTaskStatus.Blocked,
        AgentTaskStatus.WaitingForUser, AgentTaskStatus.Cancelled, AgentTaskStatus.Interrupted
    ];

    public bool HasLedgerEntries => LedgerFiles.Count > 0 || LedgerCommands.Count > 0 || LedgerApprovals.Count > 0;

    /// <summary>
    /// r26 03 3.2: the deterministic counterpart to the model's own summary.
    /// <see cref="AgentRunOutcomeSummary.None"/> until the open task reaches a
    /// terminal status, so a running task shows no outcome block at all.
    /// </summary>
    [ObservableProperty] private AgentRunOutcomeSummary _runOutcome = AgentRunOutcomeSummary.None;

    [ObservableProperty] private AgentLedgerFileEntryViewModel? _selectedLedgerFile;
    public bool HasSelectedLedgerFile => SelectedLedgerFile is not null;
    partial void OnSelectedLedgerFileChanged(AgentLedgerFileEntryViewModel? value) => OnPropertyChanged(nameof(HasSelectedLedgerFile));

    public bool HasSelectedWorkspaceFile => SelectedWorkspaceFile is not null;
}
