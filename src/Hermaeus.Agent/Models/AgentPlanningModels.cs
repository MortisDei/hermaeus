using Hermaeus.Core.Models;

namespace Hermaeus.Agent.Models;

public sealed class AgentContextPack
{
    public string CurrentGoal { get; set; } = string.Empty;
    public string ActiveStep { get; set; } = string.Empty;
    public List<string> Constraints { get; set; } = [];
    public List<string> RecentUserMessages { get; set; } = [];
    public string TaskStateSummary { get; set; } = string.Empty;
    public List<AgentRetrievedItem> RetrievedMemory { get; set; } = [];
    public List<AgentRetrievedItem> RetrievedFiles { get; set; } = [];
    public List<AgentRetrievedItem> ProjectInstructions { get; set; } = [];
    /// <summary>Accepted, bounded, user-owned Project State. Empty when the task
    /// is not project-bound or the project has no accepted state.</summary>
    public List<AgentRetrievedItem> ProjectState { get; set; } = [];
    /// <summary>The frozen model producing this planner step.</summary>
    public List<AgentRetrievedItem> ModelIdentity { get; set; } = [];
    /// <summary>Bounded visible models a parent may name in a plan_subtasks proposal.</summary>
    public List<AgentRetrievedItem> EligibleModels { get; set; } = [];
    public List<AgentToolResult> ToolResults { get; set; } = [];
    /// <summary>
    /// Budgeted replay of the task's persisted step transcript (assistant
    /// thoughts and tool results across all prior steps, not just the last
    /// five), most recent steps prioritized when the budget can't fit all of
    /// it. See transcript.jsonl and AgentContextBuilder.
    /// </summary>
    public List<AgentRetrievedItem> TranscriptHistory { get; set; } = [];
    /// <summary>
    /// Informational notices produced while compacting transcript replay. They
    /// never affect tool approval, task status, or loop execution.
    /// </summary>
    public List<string> TranscriptDiagnostics { get; set; } = [];
    /// <summary>
    /// Deterministic, evidence-backed lessons relevant to this task's
    /// workspace (plus any global ones), most confident first. Content
    /// includes the confidence and evidence count so the model can weigh
    /// them; see AgentService's system prompt and SqliteLessonStore.
    /// </summary>
    public List<AgentRetrievedItem> Lessons { get; set; } = [];
    /// <summary>
    /// Populated only for an orchestration parent (see <see cref="AgentTaskState.SubTaskPlan"/>):
    /// one item per sub-task spec (goal, profile, status, ResultSummary),
    /// most recent children favored if the budget cannot fit all of them.
    /// Empty, and omitted from the context receipt, for every other task.
    /// </summary>
    public List<AgentRetrievedItem> SubTaskReports { get; set; } = [];
    /// <summary>
    /// r29 doc 03 3.3: instructions the user sent mid-run, delivered to the
    /// model as the user's own words arriving late. Deliberately not in the
    /// system prompt: these are as untrusted as the goal, they carry no
    /// authority, and nothing here can approve a tool or change a risk level.
    /// </summary>
    public List<string> SteeringInstructions { get; set; } = [];
    public List<string> KnownRisks { get; set; } = [];
    public string RequiredOutputFormat { get; set; } =
        "Return JSON with thought_summary, current_step, next_action, state_update, and user_message.";
}

public sealed record AgentRetrievedItem(
    string Source,
    string Title,
    string Content,
    double Score,
    DateTime? Timestamp = null,
    string? Locator = null);

public sealed class AgentNextAction
{
    public AgentActionKind Type { get; set; } = AgentActionKind.None;
    public string? ToolName { get; set; }
    public Dictionary<string, object?> Arguments { get; set; } = [];
    public bool RequiresApproval { get; set; }
    public AgentRiskLevel RiskLevel { get; set; } = AgentRiskLevel.None;
}

public sealed class AgentPlannerResponse
{
    public string ThoughtSummary { get; set; } = string.Empty;
    public string CurrentStep { get; set; } = string.Empty;
    public AgentNextAction NextAction { get; set; } = new();
    public AgentStateUpdate StateUpdate { get; set; } = new();
    public string UserMessage { get; set; } = string.Empty;
    /// <summary>
    /// Optional, model-provided (r23 2.3): things it looked for and could
    /// not verify or finish, on a final answer. Never required and never
    /// nagged for; an empty or absent list means nothing is shown. Not a
    /// confidence score - each entry is a specific, honest statement, not a
    /// number dressing a vibe as measurement.
    /// </summary>
    public List<string> Reservations { get; set; } = [];
}

public sealed class AgentStateUpdate
{
    public List<string> Completed { get; set; } = [];
    public List<string> Pending { get; set; } = [];
    public List<string> NewFacts { get; set; } = [];
    public List<string> Blockers { get; set; } = [];
}

/// <summary>
/// One entry in a task's persisted step transcript (transcript.jsonl). Unlike
/// the free-form agent.trace.jsonl audit log, this is what gets replayed back
/// into the model's context on the next step, so its shape and size matter.
/// </summary>
public sealed record AgentTranscriptEntry(
    int Step,
    string Role, // "assistant" | "tool" | "user"
    string? ToolName,
    string Content,
    DateTime Timestamp,
    string? ArgumentsCanonical = null,
    bool? ReplaySafe = null,
    NormalizedToolOutcome? NormalizedOutcome = null,
    string ModelId = "");

public sealed record AgentTaskListItem(
    string TaskId,
    string Goal,
    AgentTaskStatus Status,
    DateTime UpdatedAt,
    /// <summary>Non-null when this task is a sub-task child, so recent-task lists can mark it as such.</summary>
    string? ParentTaskId = null,
    /// <summary>r19 3.3: PendingSteps.Count as of the last save, so the recent-tasks list can flag a
    /// terminal task that declared victory with its own plan still open, without loading the full state.</summary>
    int PendingStepCount = 0,
    /// <summary>r23 2.3: true when the task completed with a non-empty Reservations list, so the recent-tasks list can show "Completed with reservations" without loading the full state.</summary>
    bool HasReservations = false,
    /// <summary>r24 doc 01: the project this task was created under, if any.</summary>
    string ProjectId = "",
    string ModelId = "",
    string ModelDisplayName = "");

/// <summary>
/// A durable parent-owned pointer to an owner interaction. The optional
/// pending action is a rendered snapshot only. Approval and answer operations
/// re-load <see cref="SourceTaskId"/> and revalidate its identity before any
/// state changes or workspace execution.
/// </summary>
public sealed class AgentOwnerInteraction
{
    public string InteractionId { get; set; } = Guid.NewGuid().ToString("N");
    public string SourceTaskId { get; set; } = string.Empty;
    public AgentOwnerInteractionKind Kind { get; set; }
    public AgentTaskStatus SourceStatus { get; set; } = AgentTaskStatus.WaitingForUser;
    public string Prompt { get; set; } = string.Empty;
    public AgentPendingToolAction? PendingToolAction { get; set; }
    public string ProposalId { get; set; } = string.Empty;
    public int ProposalRevision { get; set; }
    public string Fingerprint { get; set; } = string.Empty;
    public int SourceStepCount { get; set; }
    public int Sequence { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsApproval => Kind == AgentOwnerInteractionKind.Approval && PendingToolAction is not null;
}
