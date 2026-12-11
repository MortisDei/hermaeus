using Hermaeus.Core.Models;

namespace Hermaeus.Agent.Models;

public enum AgentTaskStatus
{
    New,
    Running,
    WaitingForUser,
    Blocked,
    Complete,
    Failed,

    /// <summary>
    /// The user abandoned the task instead of answering it. Terminal, and the
    /// only status the user assigns directly (every other one is the run's own
    /// account of itself). Appended last deliberately: status is persisted by
    /// name, but an appended member keeps any numeric reading stable too.
    ///
    /// Exists because a paused task had no way out. Rejecting a pending action
    /// returned the task to WaitingForUser, so a run the user had finished
    /// with sat in the review queue forever with no action that could clear it.
    /// </summary>
    Cancelled,

    /// <summary>
    /// The persisted run was active when its execution context disappeared,
    /// normally because the application restarted. This is distinct from a
    /// user cancellation and is recoverable only through an explicit continue.
    /// </summary>
    Interrupted
}

/// <summary>
/// A deliberate user transition at an Agent run boundary. Persisting this
/// separately from the resulting status keeps "continue", "finish", and
/// "stop" distinguishable in task history.
/// </summary>
public enum AgentTaskTransitionKind
{
    ContinueWithInstruction,
    ContinuePlannedWork,
    FinishRun,
    StopRun
}

public sealed record AgentTaskTransition(
    AgentTaskTransitionKind Kind,
    DateTime AtUtc,
    string Instruction = "");

public enum AgentRiskLevel
{
    None,
    Low,
    Medium,
    High
}

public enum AgentActionKind
{
    None,
    Tool,
    AskUser,
    Final
}

public enum AgentOwnerInteractionKind
{
    Question,
    Approval,
    Instruction
}

/// <summary>Deterministic operation class for a prepared Agent mutation.</summary>
public enum AgentMutationKind
{
    Create,
    Edit,
    Replace,
    ApplyDraftPatch,
    Command,
    SubTaskPlan
}

/// <summary>
/// Authoritative outcome of a prepared mutation attempt. The model's prose is
/// never allowed to upgrade one of these outcomes to Verified.
/// </summary>
public enum AgentMutationOutcome
{
    Pending,
    Applied,
    AlreadySatisfied,
    Blocked,
    Unavailable,
    Failed,
    Cancelled,
    Conflict,
    Unknown
}

/// <summary>Where a lesson applies: every task in every workspace, or one specific workspace.</summary>
public enum AgentLessonScope
{
    Global,
    Workspace
}

/// <summary>What kind of evidence produced this lesson.</summary>
public enum AgentLessonKind
{
    Command,
    Patch,
    Approval,
    Task,
    Stated
}

public enum AgentLessonOutcome
{
    Worked,
    Failed,
    UserRejected,
    Observation
}

public enum AgentLessonStatus
{
    Active,
    Retired
}

public sealed class AgentTaskState
{
    public string TaskId { get; set; } = Guid.NewGuid().ToString("N");
    public string Goal { get; set; } = string.Empty;
    public AgentTaskStatus Status { get; set; } = AgentTaskStatus.New;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public string ActiveStep { get; set; } = string.Empty;
    public List<string> Constraints { get; set; } = [];
    public List<string> CompletedSteps { get; set; } = [];
    public List<string> PendingSteps { get; set; } = [];
    public List<AgentDecision> Decisions { get; set; } = [];
    public List<AgentToolResult> ToolResults { get; set; } = [];
    public List<AgentApprovalRecord> ApprovalHistory { get; set; } = [];

    /// <summary>Explicit user lifecycle decisions. Additive for older task files.</summary>
    public List<AgentTaskTransition> UserTransitions { get; set; } = [];

    /// <summary>
    /// Instructions the user sent while the task was running, not yet folded
    /// into the planner context. Drained at the next step boundary, in order.
    /// User text: carries no approval and no risk decision (r29 doc 03).
    /// Empty for pre-existing task files (JSON-additive).
    /// </summary>
    public List<AgentSteeringNote> PendingInstructions { get; set; } = [];
    public List<AgentDraftPatch> DraftPatches { get; set; } = [];
    /// <summary>
    /// Durable mutation attempts. Older task files have an empty list and are
    /// treated as legacy evidence rather than being given fabricated
    /// post-images.
    /// </summary>
    public List<AgentMutationReceipt> MutationReceipts { get; set; } = [];
    public AgentPendingToolAction? PendingToolAction { get; set; }
    /// <summary>
    /// Owner-facing interactions retained by an orchestration parent. A child
    /// task keeps its own authoritative state, while this additive list keeps
    /// the parent's interaction queue from being replaced by a late child
    /// completion. Older task files deserialize with an empty list.
    /// </summary>
    public List<AgentOwnerInteraction> PendingOwnerInteractions { get; set; } = [];
    /// <summary>
    /// Empty when the parent's visible owner interaction belongs to itself;
    /// otherwise the authoritative child task id being mirrored here. This is
    /// routing metadata, not a second approval authority.
    /// </summary>
    public string PendingOwnerInteractionTaskId { get; set; } = string.Empty;
    public string PendingOwnerInteractionId { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;

    /// <summary>
    /// Explains an interrupted persisted run. Empty for ordinary tasks and
    /// pre-existing state files (JSON-additive).
    /// </summary>
    public string InterruptionReason { get; set; } = string.Empty;

    /// <summary>
    /// The model's own last message to the user (the planner's
    /// <c>user_message</c>), which is what an <c>ask_user</c> step's question
    /// actually is. It used to go only to the log and the transcript, so a
    /// task paused on a question showed a reply box with no question next to
    /// it and the user had no way to see what they were being asked. Empty
    /// for pre-existing task files (JSON-additive).
    /// </summary>
    public string LastUserMessage { get; set; } = string.Empty;

    /// <summary>
    /// True when an autonomous run stopped because it reached MaxAutoSteps.
    /// This is distinct from an ask_user wait, so the workbench cannot render
    /// a reply box for a pause that has no question. JSON-additive for older
    /// task files.
    /// </summary>
    public bool StepBudgetExhausted { get; set; }

    public int StepCount { get; set; }
    /// <summary>
    /// Consecutive steps in a row whose model response could not be parsed
    /// as valid JSON. Reset to 0 on any step that parses successfully; at 3
    /// the task moves to <see cref="AgentTaskStatus.Failed"/> instead of
    /// looping forever in <see cref="AgentTaskStatus.WaitingForUser"/>.
    /// </summary>
    public int ConsecutiveStepErrors { get; set; }
    /// <summary>
    /// Total parse failures across the task's whole lifetime; unlike
    /// <see cref="ConsecutiveStepErrors"/> this never resets, so a
    /// terminal-state lesson can tell an uneventful success apart from one
    /// that recovered from trouble along the way.
    /// </summary>
    public int TotalStepErrors { get; set; }
    /// <summary>
    /// Signature of the most recent materially equivalent blocked, no-effect,
    /// or uninformative action. JSON-additive. The Agent uses it to stop a
    /// task-level sequence of non-progressing planner actions after a small
    /// bounded number of attempts.
    /// </summary>
    public string LastNonProgressSignature { get; set; } = string.Empty;
    public string LastNonProgressDescription { get; set; } = string.Empty;
    public int ConsecutiveNonProgressCount { get; set; }
    /// <summary>
    /// Signature of the last read-only result used to distinguish a changed
    /// observation from the same observation repeated after an intervening
    /// non-progressing action. JSON-additive for older task files.
    /// </summary>
    public string LastReadResultSignature { get; set; } = string.Empty;
    /// <summary>The last ask_user question answered by the owner, if any.</summary>
    public string LastAnsweredQuestion { get; set; } = string.Empty;
    /// <summary>
    /// Whether the most recent planner call was sent with the protocol schema
    /// enforced by the provider's sampler (r28 doc 05 5.6). Read beside
    /// <see cref="TotalStepErrors"/>: it is the only way to tell a run whose
    /// shape was guaranteed from one that was asked nicely, without running a
    /// benchmark. Not a metric panel, not a comparison view.
    /// </summary>
    public bool PlannerConstrained { get; set; }
    /// <summary>
    /// Ids of every lesson that has appeared in this task's context pack
    /// across all steps. On a successful completion, each is confirmed
    /// (evidence bumped) via <see cref="Hermaeus.Agent.Services.ILessonStore"/> -
    /// the compounding half of the self-learning loop.
    /// </summary>
    public List<string> InjectedLessonIds { get; set; } = [];
    /// <summary>
    /// Ids of lessons actually created (not merely reinforced or confirmed)
    /// by this task, in creation order. Drives the "new lessons" review
    /// strip so a freshly captured lesson is seen once by a human before it
    /// can influence future prompts (r6 03-platform-cleanup.md 3.3).
    /// </summary>
    public List<string> NewLessonIds { get; set; } = [];
    /// <summary>
    /// The model's current plan, replaced atomically by the set_plan tool.
    /// Purely informational task-state, like <see cref="CompletedSteps"/>/
    /// <see cref="PendingSteps"/>; it cannot authorize or bypass anything.
    /// </summary>
    public List<AgentPlanStep> Plan { get; set; } = [];
    /// <summary>
    /// Exact run_command strings the user has already approved once in this
    /// task; a later request for the identical command may auto-execute
    /// instead of pausing for approval again. Scoped to the task (never
    /// persists beyond it) and to the exact command string (never a
    /// different command, even in the same family). See AgentSafetyGate and
    /// AgentService.AppendApprovalAsync.
    /// </summary>
    public List<string> RememberedCommandApprovals { get; set; } = [];
    /// <summary>
    /// Non-null only on a child task created by an approved <c>plan_subtasks</c>
    /// action (r15 01-subtask-orchestration.md 1.1). A child can never itself
    /// gain a <see cref="SubTaskPlan"/> - depth is limited to one level, and
    /// that limit is enforced in code (AgentService.RunStepAsync), not by the
    /// model.
    /// </summary>
    public string? ParentTaskId { get; set; }
    /// <summary>
    /// The workspace root this task was created against, captured once at
    /// creation time (r16 01-orchestration-hardening.md 1.4). Empty for
    /// pre-r16 task state files (JSON-additive); a pending approval on such
    /// a task falls back to the caller-supplied options as before. Approval
    /// execution and resumed steps use this instead of whatever workspace
    /// happens to be active in the workbench, so an action always lands
    /// where the user actually approved it.
    /// </summary>
    public string WorkspaceRoot { get; set; } = string.Empty;
    /// <summary>
    /// r24 doc 01: the project this task was created under, if any, captured
    /// once at creation time. Switching the active project never changes it,
    /// including while the task is running (doc 01 1.3). Empty for pre-r24
    /// task state files (JSON-additive).
    /// </summary>
    public string ProjectId { get; set; } = string.Empty;
    /// <summary>The model frozen for this task at its first planner boundary.
    /// Empty on legacy tasks until they next run.</summary>
    public string ModelId { get; set; } = string.Empty;
    public string ModelDisplayName { get; set; } = string.Empty;
    /// <summary>
    /// Populated only on a parent task, only by an approved <c>plan_subtasks</c>
    /// action. Empty for every ordinary task and for every child task.
    /// </summary>
    public List<AgentSubTaskSpec> SubTaskPlan { get; set; } = [];
    /// <summary>
    /// Total model steps spent across every child plus synthesis under this
    /// parent's orchestration loop, checked against
    /// <see cref="Hermaeus.Core.Models.AgentSettings.MaxOrchestrationSteps"/>.
    /// Always 0 for a task that is not an orchestration parent.
    /// </summary>
    public int OrchestrationStepsUsed { get; set; }
    /// <summary>
    /// Successful read_file/summarize_file executions so far this task,
    /// checked against the workspace policy's MaxFileReadsPerTask (r23 3.1).
    /// Persisted so a restart does not reset the budget.
    /// </summary>
    public int FileReadCount { get; set; }
    /// <summary>
    /// Set true the first time the plan-approval checkpoint pauses this task
    /// (r23 2.1, AgentSettings.RequirePlanApproval) and never cleared
    /// afterward, so the checkpoint fires at most once per task even across
    /// a restart. See <see cref="PlanApprovalPending"/> for whether the pause
    /// is currently active.
    /// </summary>
    public bool PlanApprovalCheckpointFired { get; set; }
    /// <summary>
    /// True only while the task is actively paused at the plan-approval
    /// checkpoint (r23 2.1): distinguishes that pause from an ordinary
    /// ask_user reply-wait, since both otherwise look identical (WaitingForUser
    /// with no PendingToolAction). Cleared as soon as the run resumes.
    /// </summary>
    public bool PlanApprovalPending { get; set; }
    /// <summary>Step count at which set_plan last replaced a non-empty plan (r23 2.2); null until the first revision.</summary>
    public int? PlanRevisedAtStep { get; set; }
    /// <summary>
    /// Set from the model's final answer when non-empty (r23 2.3): things it
    /// looked for and could not verify or finish. Status stays Complete;
    /// this is presentation ("Completed with reservations") plus persisted
    /// metadata, not a new state machine value. Empty means nothing to show.
    /// </summary>
    public List<string> Reservations { get; set; } = [];
}

/// <summary>
/// A deterministic, evidence-backed observation about what works or fails on
/// this machine/workspace: "dotnet test fails in this workspace with
/// CS0246 unless X". Confidence grows with repeated matching evidence and
/// falls (eventually retiring the lesson) when new evidence contradicts it.
/// Never authorizes anything on its own - the safety gate never reads this.
/// </summary>
public sealed class AgentLesson
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public AgentLessonScope Scope { get; set; } = AgentLessonScope.Global;
    /// <summary>Normalized workspace root for Workspace scope; empty for Global.</summary>
    public string ScopeId { get; set; } = string.Empty;
    public AgentLessonKind Kind { get; set; } = AgentLessonKind.Task;
    /// <summary>Dedupe key, e.g. "command:dotnet test:exit!=0:CS0246".</summary>
    public string Signature { get; set; } = string.Empty;
    public string Claim { get; set; } = string.Empty;
    public string Guidance { get; set; } = string.Empty;
    public AgentLessonOutcome Outcome { get; set; } = AgentLessonOutcome.Observation;
    public double Confidence { get; set; } = 0.3;
    public int EvidenceCount { get; set; } = 1;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public DateTime LastConfirmedAt { get; set; } = DateTime.UtcNow;
    public AgentLessonStatus Status { get; set; } = AgentLessonStatus.Active;
    public bool IsPinned { get; set; }
    /// <summary>Task id(s) this lesson's evidence came from, most recent first, bounded.</summary>
    public List<string> SourceTaskIds { get; set; } = [];
}

/// <summary>One piece of evidence to record against a lesson, identified by its signature.</summary>
public sealed record AgentLessonEvidence(
    AgentLessonScope Scope,
    string ScopeId,
    AgentLessonKind Kind,
    string Signature,
    string Claim,
    string Guidance,
    AgentLessonOutcome Outcome,
    string? SourceTaskId = null,
    /// <summary>
    /// When true and no lesson with this signature exists yet, the store
    /// writes nothing instead of creating one. For evidence that should
    /// only ever counter an existing claim (e.g. an approval confirming a
    /// tool the user previously rejected), never originate one on its own.
    /// </summary>
    bool CounterOnly = false);

public sealed record AgentReviewQueueItem(
    string TaskId,
    string Goal,
    AgentTaskStatus Status,
    DateTime UpdatedAt,
    string ActiveStep,
    string Summary,
    int ApprovalCount,
    string? LastApprovalAction,
    bool? LastApprovalApproved,
    DateTime? LastApprovalAt,
    /// <summary>
    /// The gated action actually waiting on this task, if any - populated
    /// from a full task load (the index table this queue is built from does
    /// not carry it), so the queue can show risk and reason instead of a
    /// bare status (r6 01-first-five-minutes.md 1.7).
    /// </summary>
    AgentPendingToolAction? PendingToolAction = null,
    /// <summary>The parent task's goal, populated only when this entry is a child task (r15 02-orchestration-ui.md 2.3), so the review queue can show "for: &lt;parent goal&gt;".</summary>
    string? ParentGoal = null,
    /// <summary>
    /// The parent task's id, populated only when this entry is a child task
    /// (r16 01-orchestration-hardening.md 1.1). Approving a child's pending
    /// action resumes this id instead of the child's, so orchestration
    /// advances even when the child (not the parent) is the task open in
    /// the workbench.
    /// </summary>
    string? ParentTaskId = null,
    /// <summary>
    /// The task's stored workspace root (r16 01-orchestration-hardening.md
    /// 1.4), populated from a full task load for items that carry a pending
    /// action. Empty for pre-r16 tasks. Lets the review queue show a task's
    /// workspace folder when it differs from the currently active one.
    /// </summary>
    string? WorkspaceRoot = null);

public sealed record AgentDecision(
    string Decision,
    string Reason,
    DateTime Timestamp);

/// <summary>
/// r29 doc 03: an instruction the user sent while the task was running, waiting
/// to be folded into the planner context at the next step boundary.
///
/// This is USER TEXT and nothing else, exactly as untrusted as the goal the
/// task was created with. It carries no approval, sets no risk classification,
/// and never marks a tool pre-approved.
/// </summary>
/// <param name="Text">What the user typed.</param>
/// <param name="ReceivedAt">When it was accepted, UTC.</param>
/// <param name="StepCount">The task's step count when it arrived.</param>
public sealed record AgentSteeringNote(
    string Text,
    DateTime ReceivedAt,
    int StepCount);

/// <summary>Outcome of <c>AgentService.SteerTaskAsync</c>.</summary>
/// <param name="Accepted">False when the instruction was refused.</param>
/// <param name="Message">The reason, when refused; empty when accepted.</param>
public sealed record AgentSteeringResult(bool Accepted, string Message)
{
    public static AgentSteeringResult Ok() => new(true, string.Empty);
    public static AgentSteeringResult Refused(string message) => new(false, message);
}

/// <summary>Outcome of attempting to revert an applied patch.</summary>
public sealed record AgentRevertResult(bool Reverted, string Message)
{
    public NormalizedToolOutcome NormalizedOutcome { get; init; } = new();
}

/// <summary>
/// Outcome of AgentPatchReviewService.RevertTaskAsync: a truthful partial-success
/// report. Reverting a run never overwrites content changed after the run, so
/// some files can be skipped while others succeed (r23 1.3).
/// </summary>
public sealed record AgentTaskRevertResult(IReadOnlyList<AgentTaskRevertFileOutcome> Files, string Summary)
{
    public int RevertedCount => Files.Count(f => f.Reverted);
    public int TotalCount => Files.Count;
    public NormalizedToolOutcome NormalizedOutcome { get; init; } = new();
}

/// <summary>
/// One durable attempt to carry a prepared proposal through approval,
/// execution, observation and verification. Additive fields keep older task
/// state readable without inventing receipts for historic writes.
/// </summary>
public sealed class AgentMutationReceipt
{
    public string ReceiptId { get; set; } = Guid.NewGuid().ToString("N");
    public string AttemptId { get; set; } = Guid.NewGuid().ToString("N");
    public string ProposalId { get; set; } = string.Empty;
    public int ProposalRevision { get; set; }
    public string TaskId { get; set; } = string.Empty;
    public string ToolName { get; set; } = string.Empty;
    /// <summary>
    /// Fingerprint of the requested tool and arguments, excluding the prepared
    /// pre-image and proposal timestamp. This lets convergence detect an exact
    /// repeated mutation request even when the workspace has already changed
    /// because an earlier attempt was applied.
    /// </summary>
    public string RequestedActionFingerprint { get; set; } = string.Empty;
    public AgentMutationKind MutationKind { get; set; }
    /// <summary>
    /// The persisted workspace identity needed to reconcile an attempt after
    /// the process disappears between the write and its terminal receipt.
    /// Empty on older receipts, which remain Unknown rather than being
    /// guessed against a caller-supplied workspace.
    /// </summary>
    public string WorkspaceRoot { get; set; } = string.Empty;
    public string RelativePath { get; set; } = string.Empty;
    public string ExpectedPreImageSha256 { get; set; } = string.Empty;
    public bool ExpectedPreImageExisted { get; set; }
    public string ProposedContentSha256 { get; set; } = string.Empty;
    public string ObservedPostImageSha256 { get; set; } = string.Empty;
    public bool ObservedPostImageExisted { get; set; }
    public bool Changed { get; set; }
    public bool ApprovalRecorded { get; set; }
    public bool Verified { get; set; }
    public AgentMutationOutcome Outcome { get; set; } = AgentMutationOutcome.Pending;
    public string CompletionReason { get; set; } = string.Empty;
    public string EvidenceId { get; set; } = string.Empty;
    public DateTime StartedAt { get; set; } = DateTime.UtcNow;
    public DateTime FinishedAt { get; set; }
}

/// <summary>One run_command execution the ledger surfaces (r23 1.1).</summary>
public sealed record AgentLedgerCommandEntry(
    string Command,
    int? ExitCode,
    bool TimedOut,
    DateTime Timestamp,
    string TaskId);
