using Hermaeus.Core.Models;

namespace Hermaeus.Agent.Models;

public enum AgentToolDisposition
{
    Allowed,
    RequiresApproval,
    Blocked
}

/// <summary>Lifecycle of one entry in a parent task's <see cref="AgentTaskState.SubTaskPlan"/>.</summary>
public enum AgentSubTaskStatus
{
    Pending,
    Running,
    Complete,
    Failed,
    Skipped,
    Interrupted
}

/// <summary>
/// One planned sub-task from an approved <c>plan_subtasks</c> action. See
/// docs/review/01-subtask-orchestration.md 1.1.
/// </summary>
public sealed class AgentSubTaskSpec
{
    public string Goal { get; set; } = string.Empty;
    /// <summary>Key into the fixed <see cref="Hermaeus.Agent.Services.AgentSpecialistProfiles"/> catalog.</summary>
    public string ProfileName { get; set; } = string.Empty;
    public string SuccessCriteria { get; set; } = string.Empty;
    /// <summary>Explicit proposed/user-selected child model. Empty means inherit parent.</summary>
    public string ModelId { get; set; } = string.Empty;
    /// <summary>Actual model resolved when the plan is approved.</summary>
    public string ResolvedModelId { get; set; } = string.Empty;
    public string ModelDisplayName { get; set; } = string.Empty;
    public string ModelLabel => string.IsNullOrWhiteSpace(ResolvedModelId)
        ? "inherit parent (legacy unresolved)"
        : string.IsNullOrWhiteSpace(ModelId)
            ? $"inherit {(string.IsNullOrWhiteSpace(ModelDisplayName) ? ResolvedModelId : ModelDisplayName)} ({ResolvedModelId})"
            : $"{(string.IsNullOrWhiteSpace(ModelDisplayName) ? ResolvedModelId : ModelDisplayName)} ({ResolvedModelId})";
    public AgentSubTaskStatus Status { get; set; } = AgentSubTaskStatus.Pending;
    /// <summary>Set when the child task is actually created (lazily, at execution time - not at plan-approval time).</summary>
    public string? TaskId { get; set; }
    /// <summary>Bounded copy of the child's outcome (its Summary plus final user message, truncated), written at child terminal state.</summary>
    public string ResultSummary { get; set; } = string.Empty;
}

public enum AgentPlanStepStatus
{
    Pending,
    InProgress,
    Done
}

public sealed class AgentPlanStep
{
    public string Description { get; set; } = string.Empty;
    public AgentPlanStepStatus Status { get; set; } = AgentPlanStepStatus.Pending;
}

public sealed record AgentApprovalRecord(
    string Action,
    bool Approved,
    DateTime Timestamp);

/// <summary>
/// Outcome of an approval decision (AgentService.AppendApprovalAsync).
/// <see cref="Applied"/> means the approved proposal produced a verified
/// filesystem change. A refusal, conflict, failed attempt or no-effect result
/// is not an applied mutation.
/// </summary>
public sealed record AgentApprovalResult(bool Applied, string Message)
{
    public AgentMutationOutcome Outcome { get; init; } = AgentMutationOutcome.Unknown;
    public string ReceiptId { get; init; } = string.Empty;
}

/// <summary>One approval decision the ledger surfaces (r23 1.1).</summary>
public sealed record AgentLedgerApprovalEntry(
    string Action,
    bool Approved,
    DateTime Timestamp,
    string TaskId);

/// <summary>One sub-task line for an orchestration parent's ledger (r23 1.1).</summary>
public sealed record AgentLedgerSubTaskEntry(
    string Goal,
    AgentSubTaskStatus Status,
    string? TaskId,
    string ModelId = "",
    string ModelDisplayName = "");

/// <summary>A run's total footprint: every file, command, and approval it produced (r23 1.1, the Run Ledger).</summary>
public sealed record AgentRunLedger(
    IReadOnlyList<AgentLedgerFileEntry> Files,
    IReadOnlyList<AgentLedgerCommandEntry> Commands,
    IReadOnlyList<AgentLedgerApprovalEntry> Approvals,
    IReadOnlyList<AgentLedgerSubTaskEntry> SubTasks)
{
    public bool IsEmpty => Files.Count == 0 && Commands.Count == 0 && Approvals.Count == 0;
}

public sealed class AgentToolResult
{
    public string Tool { get; set; } = string.Empty;
    public Dictionary<string, object?> Arguments { get; set; } = [];
    public string ResultSummary { get; set; } = string.Empty;
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Where this result's evidence actually came from (a file path, a
    /// dataset/chunk, an MCP server:tool pair), when the tool has one clear
    /// locator. Left null for tools with no single source (e.g. run_command).
    /// </summary>
    public SourceReference? Source { get; set; }

    /// <summary>run_command's process exit code; null for every other tool and for a timed-out command.</summary>
    public int? ExitCode { get; set; }
    /// <summary>True only when run_command hit its 5-minute timeout and was killed; ExitCode is meaningless then.</summary>
    public bool TimedOut { get; set; }

    /// <summary>
    /// Deterministic semantic interpretation of the raw fields above. Missing
    /// pre-R31 JSON keeps the legacy Unknown default and is never guessed from
    /// ResultSummary text.
    /// </summary>
    public NormalizedToolOutcome NormalizedOutcome { get; set; } = new();

}

public sealed class AgentPendingToolAction
{
    public string ToolName { get; set; } = string.Empty;
    public Dictionary<string, object?> Arguments { get; set; } = [];
    public AgentRiskLevel RiskLevel { get; set; } = AgentRiskLevel.Medium;
    public DateTime RequestedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Why the safety gate gated this action, from
    /// <see cref="AgentToolPolicyDecision"/>.Reason - shown in the approval
    /// UI so risk is never a bare, unexplained label (r6 01-first-five-minutes.md 1.7).
    /// </summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>
    /// SHA256 (hex) over the tool name and canonicalized arguments, computed
    /// once when this action is created (AgentApprovalFingerprint.Compute).
    /// AppendApprovalAsync refuses to execute an approval whose caller-supplied
    /// expected fingerprint does not match this, binding what was displayed to
    /// what actually executes (r23 4.1). Empty on pre-r23 persisted state; the
    /// approval path recomputes from ToolName/Arguments in that case.
    /// </summary>
    public string Fingerprint { get; set; } = string.Empty;

    /// <summary>
    /// Fingerprint of the model's requested tool and arguments before the
    /// prepared workspace facts are attached. Empty on older task files and
    /// recomputed when needed.
    /// </summary>
    public string RequestedActionFingerprint { get; set; } = string.Empty;

    /// <summary>Immutable proposal identity and prepared execution facts.</summary>
    public string ProposalId { get; set; } = string.Empty;
    public int ProposalRevision { get; set; }
    public int SchemaVersion { get; set; }
    public string WorkspaceRoot { get; set; } = string.Empty;
    public AgentMutationKind MutationKind { get; set; }
    public string RelativePath { get; set; } = string.Empty;
    public string ExpectedPreImageSha256 { get; set; } = string.Empty;
    public bool ExpectedPreImageExisted { get; set; }
    public string ProposedContent { get; set; } = string.Empty;
    public string ProposedContentSha256 { get; set; } = string.Empty;
    public string PolicyFingerprint { get; set; } = string.Empty;
    public DateTime PreparedAt { get; set; }

    /// <summary>
    /// True only when the action passed typed, containment, policy and
    /// capability preparation. Empty on pre-R33 task state.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsPrepared => ProposalId.Length > 0 && SchemaVersion >= 1 && PreparedAt != default;
}

public sealed record AgentToolPolicyDecision(
    AgentToolDisposition Disposition,
    AgentRiskLevel RiskLevel,
    string Reason);

/// <summary>
/// Tracks read_file/summarize_file executions against a workspace policy's
/// MaxFileReadsPerTask for one agent step (r23 3.1). Seeded from
/// AgentTaskState.FileReadCount by the caller and read back afterward so the
/// budget persists across steps and restarts.
/// </summary>
public sealed class AgentReadBudget
{
    public int MaxReads { get; init; }
    public int UsedReads { get; set; }
    public bool IsExhausted => MaxReads > 0 && UsedReads >= MaxReads;
}

public sealed record AgentStepResult(
    AgentTaskState State,
    AgentContextPack ContextPack,
    AgentPlannerResponse PlannerResponse,
    string LogEntry);
