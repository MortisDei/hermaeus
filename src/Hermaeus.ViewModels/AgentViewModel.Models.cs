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

public sealed class AgentContextItemViewModel
{
    public string Source { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Content { get; init; } = string.Empty;
    public string ScoreDisplay { get; init; } = string.Empty;
    public string Locator { get; init; } = string.Empty;
    public bool HasLocator => !string.IsNullOrWhiteSpace(Locator);
}

/// <summary>One row of the per-step context receipt: "why were these files selected" (r6 1.5).</summary>
public sealed class AgentContextReceiptSectionViewModel
{
    public AgentContextReceiptSectionViewModel(AgentContextReceiptSection section)
    {
        SectionLabel = section.SectionLabel;
        ItemCount = section.ItemCount;
        EstimatedTokens = section.EstimatedTokens;
        Identifiers = string.Join(", ", section.ItemIdentifiers);
    }

    public string SectionLabel { get; }
    public int ItemCount { get; }
    public int EstimatedTokens { get; }
    public string Identifiers { get; }
    public string Summary => $"{SectionLabel}: {ItemCount} item{(ItemCount == 1 ? "" : "s")}, ~{EstimatedTokens} tokens";
}

public sealed record AgentSubTaskModelOption(string ModelId, string Label, bool IsAvailable = true);

public partial class AgentSubTaskModelChoiceViewModel : ObservableObject
{
    public int Index { get; init; }
    public string Goal { get; init; } = string.Empty;
    public UiBoundCollection<AgentSubTaskModelOption> Options { get; } = [];
    [ObservableProperty] private AgentSubTaskModelOption? _selectedOption;
}

public sealed class AgentReviewQueueItemViewModel
{
    public AgentReviewQueueItemViewModel(
        AgentReviewQueueItem item,
        string recipePreview = "",
        string activeWorkspaceRoot = "",
        IReadOnlyList<LlmModel>? availableModels = null,
        AgentTaskState? fullState = null)
    {
        TaskId = item.TaskId;
        Goal = item.Goal;
        Status = item.Status;
        UpdatedAt = item.UpdatedAt;
        ActiveStep = item.ActiveStep;
        Summary = item.Summary;
        ApprovalCount = item.ApprovalCount;
        LastApprovalAction = item.LastApprovalAction ?? string.Empty;
        LastApprovalApproved = item.LastApprovalApproved;
        LastApprovalAt = item.LastApprovalAt;
        PendingToolName = item.PendingToolAction?.ToolName ?? string.Empty;
        PendingRiskLevel = item.PendingToolAction?.RiskLevel;
        PendingReason = item.PendingToolAction?.Reason ?? string.Empty;
        // Computed fresh from the pending action as just loaded, not read off
        // a possibly-stale stored value, so a legacy (pre-r23) task without a
        // stored Fingerprint still gets a correct one here (r23 4.1). This is
        // "the fingerprint of the action actually rendered": AppendApprovalAsync
        // recomputes the same way from current state and compares.
        PendingFingerprint = AgentApprovalFingerprint.Resolve(item.PendingToolAction);
        RecipePreview = recipePreview;
        ParentGoal = item.ParentGoal ?? string.Empty;
        ParentTaskId = item.ParentTaskId;
        WorkspaceRoot = item.WorkspaceRoot ?? string.Empty;
        DifferentWorkspaceLabel = WorkspaceRoot.Length > 0
            && !string.Equals(WorkspaceRoot, activeWorkspaceRoot, StringComparison.OrdinalIgnoreCase)
                ? $"workspace: {Path.GetFileName(WorkspaceRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))}"
                : string.Empty;
        BuildSubTaskModelChoices(item.PendingToolAction, availableModels ?? [], fullState);
    }

    public string TaskId { get; }
    public string Goal { get; }
    /// <summary>The parent task's goal, set only when this entry is a sub-task child (r15 02-orchestration-ui.md 2.3).</summary>
    public string ParentGoal { get; }
    /// <summary>The parent task's id, set only when this entry is a sub-task child (r16 01-orchestration-hardening.md 1.1).</summary>
    public string? ParentTaskId { get; }
    public bool IsSubTask => !string.IsNullOrWhiteSpace(ParentGoal);
    public string ParentGoalLabel => IsSubTask ? $"for: {ParentGoal}" : string.Empty;
    /// <summary>The task's own workspace root (r16 01-orchestration-hardening.md 1.4); empty for pre-r16 tasks.</summary>
    public string WorkspaceRoot { get; }
    /// <summary>Non-empty only when this task's workspace differs from the currently active workbench workspace.</summary>
    public string DifferentWorkspaceLabel { get; }
    public bool HasDifferentWorkspace => DifferentWorkspaceLabel.Length > 0;
    public AgentTaskStatus Status { get; }
    public DateTime UpdatedAt { get; }
    public string ActiveStep { get; }
    public string Summary { get; }
    public int ApprovalCount { get; }
    public string LastApprovalAction { get; }
    public bool? LastApprovalApproved { get; }
    public DateTime? LastApprovalAt { get; }
    public string StatusLabel => AgentPresentationText.TaskStatus(Status);
    public string ApprovalLabel => ApprovalCount == 0
        ? "No approvals"
        : $"{ApprovalCount} approval(s), last {LastApprovalAction}={(LastApprovalApproved == true ? "yes" : "no")}";

    public string LatestApprovalLabel => LastApprovalAt is null
        ? string.Empty
        : $"Last review {LocalTimeFormat.DateTimeMinutes(LastApprovalAt.Value)}";

    /// <summary>Name of the gated tool waiting on approval, e.g. "run_command"; empty if this queue entry has none (r6 1.7).</summary>
    public string PendingToolName { get; }
    public AgentRiskLevel? PendingRiskLevel { get; }
    public string PendingRiskLabel => PendingRiskLevel switch
    {
        AgentRiskLevel.Low => "Low risk",
        AgentRiskLevel.Medium => "Medium risk",
        AgentRiskLevel.High => "High risk",
        _ => string.Empty
    };
    /// <summary>Why the safety gate gated this action (AgentToolPolicyDecision.Reason).</summary>
    public string PendingReason { get; }
    /// <summary>The pending action's fingerprint as rendered here; passed back to AppendApprovalAsync so approval executes only what was actually shown (r23 4.1).</summary>
    public string PendingFingerprint { get; }
    public bool HasPendingAction => !string.IsNullOrEmpty(PendingToolName);

    /// <summary>r26 01 1.3: WaitingForUser with nothing pending means the agent asked a
    /// question; the row offers Open (which reaches the reply box), not Approve.</summary>
    public bool NeedsReply => !HasPendingAction && Status == AgentTaskStatus.WaitingForUser;

    /// <summary>r26 01 1.3: a Blocked run needs an instruction, not a decision; Open reaches
    /// the Continue box.</summary>
    public bool NeedsInstruction => !HasPendingAction && Status == AgentTaskStatus.Blocked;

    /// <summary>The single honest line that replaces Approve/Reject on a row with no pending action.</summary>
    public string NoDecisionLabel => NeedsReply
        ? "The agent asked you a question. Open it to reply."
        : NeedsInstruction ? "This run stopped and needs an instruction. Open it to continue." : string.Empty;

    /// <summary>What a pending run_command approval will actually execute (r6 3.2); empty for non-command tools.</summary>
    public string RecipePreview { get; }
    public bool HasRecipePreview => !string.IsNullOrWhiteSpace(RecipePreview);
    public UiBoundCollection<AgentSubTaskModelChoiceViewModel> SubTaskModelChoices { get; } = [];
    public bool HasSubTaskModelChoices => SubTaskModelChoices.Count > 0;

    /// <summary>
    /// The command family this row is blocked on, when the agent asked for a
    /// real family this workspace simply has not declared. Empty when the
    /// request was not a command at all, or was not a family the agent can
    /// ever run: there is nothing to offer in that case, and offering
    /// something would imply an approval that will never exist.
    /// </summary>
    public string UndeclaredCommandFamily { get; init; } = string.Empty;
    public bool CanDeclareCommandFamily => UndeclaredCommandFamily.Length > 0;
    public string DeclareCommandFamilyLabel => $"Allow '{UndeclaredCommandFamily}' in this workspace";

    private void BuildSubTaskModelChoices(
        AgentPendingToolAction? pending,
        IReadOnlyList<LlmModel> availableModels,
        AgentTaskState? state)
    {
        if (pending is null || !string.Equals(pending.ToolName, "plan_subtasks", StringComparison.OrdinalIgnoreCase)
            || !pending.Arguments.TryGetValue("subtasks", out var raw)
            || raw is not JsonElement { ValueKind: JsonValueKind.Array } array)
            return;

        var parentLabel = string.IsNullOrWhiteSpace(state?.ModelDisplayName) ? state?.ModelId ?? "parent" : state.ModelDisplayName;
        var subtasks = array.EnumerateArray().ToArray();
        for (var index = 0; index < subtasks.Length; index++)
        {
            var subtask = subtasks[index];
            if (subtask.ValueKind != JsonValueKind.Object) continue;
            var goal = subtask.TryGetProperty("goal", out var goalValue) ? goalValue.GetString() ?? string.Empty : string.Empty;
            var proposed = subtask.TryGetProperty("model_id", out var modelValue) ? modelValue.GetString() ?? string.Empty : string.Empty;
            var choice = new AgentSubTaskModelChoiceViewModel { Index = index, Goal = goal };
            choice.Options.Add(new AgentSubTaskModelOption(string.Empty, $"Inherit {parentLabel}"));
            foreach (var model in availableModels.Where(model => model.IsVisible))
                choice.Options.Add(new AgentSubTaskModelOption(model.Id, model.DisplayName));
            choice.SelectedOption = choice.Options.FirstOrDefault(option => string.Equals(option.ModelId, proposed, StringComparison.Ordinal));
            if (choice.SelectedOption is null)
            {
                choice.SelectedOption = new AgentSubTaskModelOption(proposed, $"Unavailable: {proposed}", false);
                choice.Options.Add(choice.SelectedOption);
            }
            SubTaskModelChoices.Add(choice);
        }
    }
}

/// <summary>
/// One row of the recent-tasks list (r16 03-workbench-and-desktop.md 3.1) -
/// the data layer (<see cref="AgentTaskListItem"/>, ParentTaskId column)
/// shipped in r15 with no view to bind it; this is that view's item shape.
/// </summary>
public sealed class AgentTaskListItemViewModel
{
    private const int GoalPreviewLength = 180;

    public AgentTaskListItemViewModel(AgentTaskListItem item)
    {
        TaskId = item.TaskId;
        Goal = item.Goal;
        Status = item.Status;
        UpdatedAt = item.UpdatedAt;
        ParentTaskId = item.ParentTaskId;
        PendingStepCount = item.PendingStepCount;
        HasReservations = item.HasReservations;
        ModelId = item.ModelId;
        ModelDisplayName = item.ModelDisplayName;
    }

    public string TaskId { get; }
    public string Goal { get; }
    public string GoalPreview => CompactGoal(Goal);
    public AgentTaskStatus Status { get; }
    public DateTime UpdatedAt { get; }
    public string? ParentTaskId { get; }
    public int PendingStepCount { get; }
    public bool HasReservations { get; }
    public string ModelId { get; }
    public string ModelDisplayName { get; }
    public string ModelLabel => string.IsNullOrWhiteSpace(ModelId)
        ? "Model inherits on next run"
        : $"{(string.IsNullOrWhiteSpace(ModelDisplayName) ? ModelId : ModelDisplayName)} ({ModelId})";
    public bool IsSubTask => !string.IsNullOrWhiteSpace(ParentTaskId);
    public bool CanDelete => !IsSubTask && Status != AgentTaskStatus.Running;
    /// <summary>r23 2.3: presentation only - status stays Complete; a non-empty Reservations list just changes what this label says.</summary>
    public string StatusLabel => Status == AgentTaskStatus.Complete && HasReservations
        ? "Complete with reservations"
        : AgentPresentationText.TaskStatus(Status);

    /// <summary>r19 3.3: a terminal task (Complete/Failed/Blocked) whose own plan still lists
    /// pending steps declared victory prematurely; flag it at a glance in the recent-tasks list.</summary>
    public bool IsPrematureComplete =>
        PendingStepCount > 0 && Status is AgentTaskStatus.Complete or AgentTaskStatus.Failed or AgentTaskStatus.Blocked;
    public string PrematureCompleteNote => IsPrematureComplete
        ? $"Finished with {PendingStepCount} planned step{(PendingStepCount == 1 ? "" : "s")} not run."
        : string.Empty;

    public string RelativeTimeLabel
    {
        get
        {
            var elapsed = DateTime.UtcNow - UpdatedAt;
            if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
            return elapsed switch
            {
                { TotalSeconds: < 60 } => "just now",
                { TotalMinutes: < 60 } => $"{(int)elapsed.TotalMinutes}m ago",
                { TotalHours: < 24 } => $"{(int)elapsed.TotalHours}h ago",
                { TotalDays: < 7 } => $"{(int)elapsed.TotalDays}d ago",
                _ => UpdatedAt.ToLocalTime().ToString("d MMM")
            };
        }
    }

    private static string CompactGoal(string goal)
    {
        var compact = string.Join(' ', goal.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return compact.Length <= GoalPreviewLength
            ? compact
            : compact[..(GoalPreviewLength - 3)] + "...";
    }
}

public sealed class AgentWorkspaceMemoryEntryViewModel
{
    public AgentWorkspaceMemoryEntryViewModel(AgentWorkspaceMemoryEntry entry)
    {
        Id = entry.Id;
        WorkspaceRoot = entry.WorkspaceRoot;
        Title = entry.Title;
        Body = entry.Body;
        Tags = string.Join(", ", entry.Tags);
        CreatedAt = entry.CreatedAt;
        UpdatedAt = entry.UpdatedAt;
    }

    public string Id { get; }
    public string WorkspaceRoot { get; }
    public string Title { get; }
    public string Body { get; }
    public string Tags { get; }
    public DateTime CreatedAt { get; }
    public DateTime UpdatedAt { get; }
}

/// <summary>
/// UI-editable view of one <see cref="AgentLesson"/>: the self-learning
/// panel's row. Claim/Guidance are mutable here so a manual edit can be
/// staged before <c>UpdateLessonCommand</c> persists it.
/// </summary>
public sealed partial class AgentLessonViewModel : ObservableObject
{
    public AgentLessonViewModel(AgentLesson lesson)
    {
        Id = lesson.Id;
        Scope = lesson.Scope;
        ScopeId = lesson.ScopeId;
        Kind = lesson.Kind;
        Signature = lesson.Signature;
        Outcome = lesson.Outcome;
        Confidence = lesson.Confidence;
        EvidenceCount = lesson.EvidenceCount;
        UpdatedAt = lesson.UpdatedAt;
        Status = lesson.Status;
        _isPinned = lesson.IsPinned;
        _claim = lesson.Claim;
        _guidance = lesson.Guidance;
    }

    public string Id { get; }
    public AgentLessonScope Scope { get; }
    public string ScopeId { get; }
    public AgentLessonKind Kind { get; }
    public string Signature { get; }
    public AgentLessonOutcome Outcome { get; }
    public double Confidence { get; }
    public int EvidenceCount { get; }
    public DateTime UpdatedAt { get; }
    public AgentLessonStatus Status { get; }

    [ObservableProperty] private bool _isPinned;
    [ObservableProperty] private string _claim;
    [ObservableProperty] private string _guidance;

    public bool IsRetired => Status == AgentLessonStatus.Retired;
    public string ScopeLabel => Scope == AgentLessonScope.Global ? "Global" : "This workspace";
    public string ConfidenceLabel => $"{Confidence:P0} confidence, seen {EvidenceCount}x";
    public string StatusLabel => IsRetired ? "Retired" : "Active";
    public bool HasGuidance => !string.IsNullOrWhiteSpace(Guidance);
}

public sealed class AgentWorkspaceFileViewModel
{
    public AgentWorkspaceFileViewModel(string relativePath, string snippet, DateTime? modifiedUtc, bool isDirectory = false)
    {
        RelativePath = relativePath;
        Snippet = snippet;
        ModifiedUtc = modifiedUtc;
        IsDirectory = isDirectory;
    }

    public string RelativePath { get; }
    public string Snippet { get; }
    public DateTime? ModifiedUtc { get; }
    public bool IsDirectory { get; }
    public string ModifiedLabel => ModifiedUtc is { } value
        ? LocalTimeFormat.DateTimeMinutes(value)
        : "Modified time unavailable";
}

public sealed class ProjectInstructionFileViewModel
{
    public ProjectInstructionFileViewModel(ProjectInstructionFile file)
    {
        RelativePath = file.RelativePath;
        Summary = file.Summary;
        Content = file.Content;
        IsPrimary = file.IsPrimary;
    }

    public string RelativePath { get; }
    public string Summary { get; }
    public string Content { get; }
    public bool IsPrimary { get; }
    public string PriorityLabel => IsPrimary ? "Primary" : "Secondary";
}

public sealed class WorkspaceCommandRecipeViewModel
{
    public WorkspaceCommandRecipeViewModel(WorkspaceCommandRecipe recipe)
    {
        Command = recipe.Command;
        Why = recipe.Why;
        RiskLevel = recipe.RiskLevel;
    }

    public string Command { get; }
    public string Why { get; }
    public AgentRiskLevel RiskLevel { get; }
    public string RiskLabel => RiskLevel.ToString();
    public bool IsElevatedRisk => RiskLevel is AgentRiskLevel.Medium or AgentRiskLevel.High;
}

/// <summary>
/// One pickable command family in the workbench's recipe editor. The list is
/// fixed by the safety gate, so this is a chooser, never a free-text field:
/// anything outside these families is refused at run time regardless.
/// </summary>
public sealed class CommandFamilyOptionViewModel
{
    public CommandFamilyOptionViewModel(string family)
    {
        Family = family;
        Description = WorkspaceCommandRecipes.DescribeFamily(family);
    }

    public string Family { get; }
    public string Description { get; }
    public string Display => Description.Length == 0 ? Family : $"{Family} - {Description}";
}

public sealed class AgentDraftPatchViewModel
{
    public AgentDraftPatchViewModel(AgentDraftPatch patch)
    {
        Id = patch.Id;
        RelativePath = patch.RelativePath;
        Rationale = patch.Rationale;
        ProposedContent = patch.ProposedContent;
        PreImageContent = patch.PreImageContent ?? string.Empty;
        AppliedContent = patch.AppliedContent;
        MutationReceiptId = patch.MutationReceiptId ?? string.Empty;
        PreImageLabel = patch.PreImageExisted ? PreImageContent : "(file did not exist before this mutation)";
        Status = patch.Status;
        CreatedAt = patch.CreatedAt;
        ApprovedAt = patch.ApprovedAt;
        ApprovedBy = patch.ApprovedBy;
        BlockedAt = patch.BlockedAt;
        BlockedBy = patch.BlockedBy;
        BlockReason = patch.BlockReason;
        RevertedAt = patch.RevertedAt;
        RevertedBy = patch.RevertedBy;
    }

    public string Id { get; }
    public string RelativePath { get; }
    public string Rationale { get; }
    public string ProposedContent { get; }
    public string PreImageContent { get; }
    public string AppliedContent { get; }
    public string MutationReceiptId { get; }
    public string PreImageLabel { get; }
    public bool HasHistoricalImages => MutationReceiptId.Length > 0;
    public string ReceiptLabel => HasHistoricalImages ? $"Verified receipt {MutationReceiptId}" : string.Empty;
    public AgentDraftPatchStatus Status { get; }
    public DateTime CreatedAt { get; }
    public DateTime? ApprovedAt { get; }
    public string? ApprovedBy { get; }
    public DateTime? BlockedAt { get; }
    public string? BlockedBy { get; }
    public string BlockReason { get; }
    public DateTime? RevertedAt { get; }
    public string? RevertedBy { get; }
    public string StatusLabel => AgentPresentationText.PatchStatus(Status);
    public string CreatedLabel => $"Created {LocalTimeFormat.DateTimeMinutes(CreatedAt)}";
    public bool CanReview => Status is not (AgentDraftPatchStatus.Applied or AgentDraftPatchStatus.Reverted or AgentDraftPatchStatus.AlreadySatisfied);
    /// <summary>Only an applied patch that came with a captured pre-image can be reverted (r6 1.8); pre-r6 applied patches have none.</summary>
    public bool CanRevert => Status == AgentDraftPatchStatus.Applied;
    public string OutcomeLabel => Status switch
    {
        AgentDraftPatchStatus.Pending => "Needs review",
        AgentDraftPatchStatus.Applied => $"Applied and verified {ApprovedAt:yyyy-MM-dd HH:mm} by {ApprovedBy}",
        AgentDraftPatchStatus.Approved => $"Approved, not applied {ApprovedAt:yyyy-MM-dd HH:mm} by {ApprovedBy}",
        AgentDraftPatchStatus.AlreadySatisfied => $"Already satisfied and verified {ApprovedAt:yyyy-MM-dd HH:mm} by {ApprovedBy}",
        AgentDraftPatchStatus.Rejected => $"Rejected {BlockedAt:yyyy-MM-dd HH:mm} by {BlockedBy}",
        AgentDraftPatchStatus.Blocked => string.IsNullOrWhiteSpace(BlockReason)
            ? $"Blocked {BlockedAt:yyyy-MM-dd HH:mm} by {BlockedBy}"
            : $"Blocked {BlockedAt:yyyy-MM-dd HH:mm} by {BlockedBy}: {BlockReason}",
        AgentDraftPatchStatus.Reverted => $"Reverted {RevertedAt:yyyy-MM-dd HH:mm} by {RevertedBy}",
        _ => Status.ToString()
    };
}

public sealed record DraftPatchPreviewRequest(string PatchId, string RelativePath, string OldContent, string NewContent);

/// <summary>One row of the Changes (Run Ledger) view's file list (r23 1.1/1.2).</summary>
public sealed class AgentLedgerFileEntryViewModel
{
    public AgentLedgerFileEntryViewModel(AgentLedgerFileEntry entry, bool conflicted)
    {
        RelativePath = entry.RelativePath;
        Kind = entry.Kind;
        AppliedPatchCount = entry.AppliedPatchCount;
        LineDelta = entry.LineDelta;
        TaskId = entry.TaskId;
        EarliestPreImageContent = entry.EarliestPreImageContent ?? string.Empty;
        LatestAppliedContent = entry.LatestAppliedContent;
        // The builder only ever reports Applied/Reverted (r23 1.1); Conflicted
        // is layered on here, the caller with workspace access, once a live
        // read shows the file no longer matches what the run last wrote.
        Status = conflicted && entry.Status == AgentLedgerFileStatus.Applied
            ? AgentLedgerFileStatus.Conflicted
            : entry.Status;
    }

    public string RelativePath { get; }
    public AgentLedgerFileKind Kind { get; }
    public int AppliedPatchCount { get; }
    public int LineDelta { get; }
    public string TaskId { get; }
    public string EarliestPreImageContent { get; }
    public string LatestAppliedContent { get; }
    public AgentLedgerFileStatus Status { get; }

    public string KindLabel => Kind == AgentLedgerFileKind.Created ? "created" : "edited";
    public string StatusLabel => Status switch
    {
        AgentLedgerFileStatus.Applied => "applied and verified",
        AgentLedgerFileStatus.Reverted => "reverted",
        AgentLedgerFileStatus.Conflicted => "changed after apply, review needed",
        _ => Status.ToString()
    };
    public string LineDeltaLabel => LineDelta > 0 ? $"+{LineDelta}" : LineDelta.ToString();
    public string PatchCountLabel => $"{AppliedPatchCount} patch{(AppliedPatchCount == 1 ? string.Empty : "es")}";
}

/// <summary>One row of the Changes view's command list (r23 1.1/1.2).</summary>
public sealed class AgentLedgerCommandEntryViewModel
{
    public AgentLedgerCommandEntryViewModel(AgentLedgerCommandEntry entry)
    {
        Command = entry.Command;
        ExitCode = entry.ExitCode;
        TimedOut = entry.TimedOut;
        Timestamp = entry.Timestamp;
    }

    public string Command { get; }
    public int? ExitCode { get; }
    public bool TimedOut { get; }
    public DateTime Timestamp { get; }
    public string OutcomeLabel => TimedOut ? "timed out" : ExitCode is { } code ? $"exit {code}" : "no exit code recorded";
}

/// <summary>One row of the Changes view's approvals list (r23 1.1/1.2).</summary>
public sealed class AgentLedgerApprovalEntryViewModel
{
    public AgentLedgerApprovalEntryViewModel(AgentLedgerApprovalEntry entry)
    {
        Action = entry.Action;
        Approved = entry.Approved;
        Timestamp = entry.Timestamp;
    }

    public string Action { get; }
    public bool Approved { get; }
    public DateTime Timestamp { get; }
    public string OutcomeLabel => Approved ? "approved" : "rejected";
}

/// <summary>
/// What Rewind is about to do, for the confirmation dialog (r23 1.4): every
/// file it will restore, and every file it will delete (created by the run,
/// so nothing existed before it). The dialog is not optional.
/// </summary>
public sealed record AgentTaskRewindConfirmation(IReadOnlyList<string> FilesToRestore, IReadOnlyList<string> FilesToDelete);
