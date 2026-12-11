using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Hermaeus.Agent.Models;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Microsoft.Data.Sqlite;

namespace Hermaeus.Agent.Services;

public sealed partial class FileAgentTaskStateStore
{
    /// <summary>
    /// Resolves the only ambiguous crash window in a prepared mutation: the
    /// process may have written the target after the Pending receipt was saved
    /// but before the terminal outcome was persisted. A matching complete
    /// post-image is Applied, a matching pre-image remains Unknown, and any
    /// other content is Conflict. No outcome is replayed and no caller-provided
    /// workspace is trusted during startup recovery.
    /// </summary>
    private async Task<bool> ReconcileIncompleteReceiptsAsync(AgentTaskState state, CancellationToken ct)
    {
        var changed = false;
        foreach (var receipt in state.MutationReceipts.Where(receipt =>
                     receipt.Outcome == AgentMutationOutcome.Pending && receipt.FinishedAt == default))
        {
            ct.ThrowIfCancellationRequested();
            var root = receipt.WorkspaceRoot.Length > 0 ? receipt.WorkspaceRoot : state.WorkspaceRoot;
            if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(receipt.RelativePath)
                || receipt.MutationKind == AgentMutationKind.Command)
            {
                CompleteUnknownReceipt(receipt,
                    "The execution context disappeared before a safe post-image could be observed.");
                changed = true;
                continue;
            }

            string fullPath;
            try
            {
                root = AgentWorkspaceTools.ResolveWorkspaceRoot(root);
                fullPath = AgentWorkspaceTools.ResolveSafePath(root, receipt.RelativePath);
            }
            catch (Exception ex) when (ex is InvalidOperationException or DirectoryNotFoundException or ArgumentException)
            {
                CompleteUnknownReceipt(receipt, $"The post-image could not be safely resolved during startup recovery: {ex.Message}");
                changed = true;
                continue;
            }

            string? observed = null;
            try
            {
                if (File.Exists(fullPath))
                    observed = await File.ReadAllTextAsync(fullPath, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                CompleteUnknownReceipt(receipt, $"The post-image could not be read during startup recovery: {ex.Message}");
                changed = true;
                continue;
            }

            receipt.ObservedPostImageExisted = observed is not null;
            receipt.ObservedPostImageSha256 = observed is null
                ? string.Empty
                : AgentMutationPreparation.ComputeContentSha256(observed);
            var postMatches = observed is not null
                && string.Equals(receipt.ObservedPostImageSha256, receipt.ProposedContentSha256, StringComparison.Ordinal);
            var preMatches = observed is null
                ? !receipt.ExpectedPreImageExisted
                : receipt.ExpectedPreImageExisted
                    && string.Equals(receipt.ObservedPostImageSha256, receipt.ExpectedPreImageSha256, StringComparison.Ordinal);
            receipt.Changed = receipt.ObservedPostImageExisted != receipt.ExpectedPreImageExisted
                || !string.Equals(receipt.ObservedPostImageSha256, receipt.ExpectedPreImageSha256, StringComparison.Ordinal);
            receipt.Verified = postMatches;
            if (postMatches)
            {
                receipt.Outcome = receipt.Changed ? AgentMutationOutcome.Applied : AgentMutationOutcome.AlreadySatisfied;
                receipt.CompletionReason = receipt.Changed
                    ? "Startup recovery matched the complete prepared post-image after an interrupted execution."
                    : "Startup recovery confirmed that the complete prepared output was already present.";
            }
            else
            {
                receipt.Outcome = preMatches ? AgentMutationOutcome.Unknown : AgentMutationOutcome.Conflict;
                receipt.CompletionReason = preMatches
                    ? "Startup recovery found the pre-image, so execution did not establish a post-image. No replay was attempted."
                    : "Startup recovery found content that matched neither the prepared pre-image nor post-image. No replay was attempted.";
            }

            receipt.FinishedAt = DateTime.UtcNow;
            receipt.EvidenceId = $"startup-recovery:{receipt.ReceiptId}";
            changed = true;
        }

        if (changed)
        {
            var incomplete = state.MutationReceipts.Any(receipt =>
                receipt.Outcome == AgentMutationOutcome.Pending && receipt.FinishedAt == default);
            // Approval execution persists its Pending receipt while the task
            // can still be WaitingForUser. Once that execution disappears,
            // clearing the action alone would leave a phantom review state.
            // Deliberate terminal and blocked owner states stay intact.
            if (!incomplete && state.Status is AgentTaskStatus.Running or AgentTaskStatus.WaitingForUser)
                MarkInterrupted(state,
                    "The previous Agent execution was interrupted; its prepared mutation receipt was reconciled without replay.");
            else if (!incomplete && state.PendingToolAction is not null)
                state.PendingToolAction = null;
        }

        return changed;
    }

    private static void CompleteUnknownReceipt(AgentMutationReceipt receipt, string reason)
    {
        receipt.Outcome = AgentMutationOutcome.Unknown;
        receipt.Verified = false;
        receipt.Changed = false;
        receipt.CompletionReason = reason;
        receipt.EvidenceId = $"startup-recovery:{receipt.ReceiptId}";
        receipt.FinishedAt = DateTime.UtcNow;
    }

    private static void MarkInterrupted(AgentTaskState state, string reason)
    {
        state.Status = AgentTaskStatus.Interrupted;
        state.InterruptionReason = reason;
        state.ActiveStep = "Interrupted during startup recovery";
        state.PendingToolAction = null;
        state.PlanApprovalPending = false;
        state.LastUserMessage = string.Empty;
        state.Decisions.Add(new AgentDecision("Execution interrupted", reason, DateTime.UtcNow));
        state.Summary = string.IsNullOrWhiteSpace(state.Summary)
            ? reason
            : $"{state.Summary} {reason}";

        foreach (var spec in state.SubTaskPlan.Where(spec => spec.Status == AgentSubTaskStatus.Running))
        {
            spec.Status = AgentSubTaskStatus.Interrupted;
            spec.ResultSummary = reason;
        }
    }

    private static void MarkIncompleteOrchestration(AgentTaskState state)
    {
        const string reason = "The parent run was marked complete while one or more required sub-tasks were still unfinished. Review the child states before continuing.";
        state.Status = AgentTaskStatus.Blocked;
        state.ActiveStep = "Blocked: unfinished sub-task plan requires review";
        state.LastUserMessage = reason;
        state.Decisions.Add(new AgentDecision("Incomplete orchestration recovered", reason, DateTime.UtcNow));
        state.Summary = string.IsNullOrWhiteSpace(state.Summary)
            ? reason
            : $"{state.Summary} {reason}";
    }

    private static IReadOnlyList<(string Path, AgentTaskState State)> ReconcileOwnerInteractions(
        IReadOnlyDictionary<string, (string Path, AgentTaskState State)> states)
    {
        var changed = new Dictionary<string, (string Path, AgentTaskState State)>(StringComparer.Ordinal);

        foreach (var entry in states.Values)
        {
            var state = entry.State;
            if (string.IsNullOrWhiteSpace(state.ParentTaskId))
                continue;

            var parentExists = states.TryGetValue(state.ParentTaskId, out var parentEntry)
                && parentEntry.State.SubTaskPlan.Any(spec => string.Equals(spec.TaskId, state.TaskId, StringComparison.Ordinal));
            if (parentExists)
                continue;

            const string reason = "This sub-task no longer has a persisted parent owner, so its pending interaction was closed during startup recovery.";
            var stateChanged = state.PendingToolAction is not null
                || state.PendingOwnerInteractions.Count > 0
                || state.PendingOwnerInteractionTaskId.Length > 0
                || state.PendingOwnerInteractionId.Length > 0;
            state.PendingToolAction = null;
            state.PendingOwnerInteractions.Clear();
            state.PendingOwnerInteractionTaskId = string.Empty;
            state.PendingOwnerInteractionId = string.Empty;
            state.LastUserMessage = string.Empty;
            if (state.Status is not (AgentTaskStatus.Complete or AgentTaskStatus.Failed or AgentTaskStatus.Cancelled or AgentTaskStatus.Interrupted))
            {
                state.Status = AgentTaskStatus.Interrupted;
                state.InterruptionReason = reason;
                state.ActiveStep = "Interrupted: orphaned sub-task";
                state.Decisions.Add(new AgentDecision("Orphaned sub-task recovered", reason, DateTime.UtcNow));
                state.Summary = string.IsNullOrWhiteSpace(state.Summary) ? reason : $"{state.Summary} {reason}";
                stateChanged = true;
            }

            if (stateChanged)
                changed[state.TaskId] = entry;
        }

        foreach (var entry in states.Values)
        {
            var parent = entry.State;
            // A valid child interaction is projected into its persisted parent.
            // The child remains directly routable through its indexed queue row,
            // but its own PendingOwnerInteractions list is not an independent
            // owner-facing projection. The first pass has already closed
            // orphaned children, so do not rebuild a valid child as standalone
            // owner work here. This must not depend on task-file enumeration
            // order across filesystems.
            if (!string.IsNullOrWhiteSpace(parent.ParentTaskId))
                continue;

            var interruptedMirror = parent.PendingOwnerInteractionTaskId.Length > 0
                && states.TryGetValue(parent.PendingOwnerInteractionTaskId, out var mirroredChild)
                && mirroredChild.State.Status == AgentTaskStatus.Interrupted
                && string.Equals(mirroredChild.State.ParentTaskId, parent.TaskId, StringComparison.Ordinal)
                && parent.SubTaskPlan.Any(spec => string.Equals(spec.TaskId, mirroredChild.State.TaskId, StringComparison.Ordinal));
            var desired = new List<AgentOwnerInteraction>();
            if (parent.SubTaskPlan.Count > 0)
            {
                foreach (var (spec, index) in parent.SubTaskPlan
                    .Select((spec, index) => (spec, index))
                    .Where(item => !string.IsNullOrWhiteSpace(item.spec.TaskId)))
                {
                    if (!states.TryGetValue(spec.TaskId!, out var childEntry)
                        || !string.Equals(childEntry.State.ParentTaskId, parent.TaskId, StringComparison.Ordinal))
                    {
                        if (spec.Status is AgentSubTaskStatus.Pending or AgentSubTaskStatus.Running)
                        {
                            spec.Status = AgentSubTaskStatus.Interrupted;
                            spec.ResultSummary = "The persisted sub-task state is missing, so this sub-task was closed during startup recovery.";
                            changed[parent.TaskId] = entry;
                        }
                        continue;
                    }

                    if (childEntry.State.PendingOwnerInteractions.Count > 0
                        || childEntry.State.PendingOwnerInteractionTaskId.Length > 0
                        || childEntry.State.PendingOwnerInteractionId.Length > 0)
                    {
                        childEntry.State.PendingOwnerInteractions.Clear();
                        childEntry.State.PendingOwnerInteractionTaskId = string.Empty;
                        childEntry.State.PendingOwnerInteractionId = string.Empty;
                        changed[childEntry.State.TaskId] = childEntry;
                    }

                    if (BuildOwnerInteraction(childEntry.State, index) is { } childInteraction)
                    {
                        PreserveInteractionIdentity(parent.PendingOwnerInteractions, childInteraction);
                        desired.Add(childInteraction);
                    }
                }

                if (desired.Count == 0 && string.IsNullOrWhiteSpace(parent.PendingOwnerInteractionTaskId)
                    && BuildOwnerInteraction(parent, sequence: -1) is { } ownInteraction)
                {
                    PreserveInteractionIdentity(parent.PendingOwnerInteractions, ownInteraction);
                    desired.Add(ownInteraction);
                }
            }
            else if (BuildOwnerInteraction(parent, sequence: -1) is { } ownInteraction)
            {
                PreserveInteractionIdentity(parent.PendingOwnerInteractions, ownInteraction);
                desired.Add(ownInteraction);
            }

            if (!OwnerInteractionListsEqual(parent.PendingOwnerInteractions, desired))
            {
                parent.PendingOwnerInteractions = desired;
                changed[parent.TaskId] = entry;
            }

            var selected = desired
                .OrderBy(item => item.Sequence)
                .ThenBy(item => item.CreatedAtUtc)
                .ThenBy(item => item.InteractionId, StringComparer.Ordinal)
                .FirstOrDefault();
            var selectedSource = selected is null || selected.SourceTaskId == parent.TaskId
                ? string.Empty
                : selected.SourceTaskId;
            var selectedId = selected?.InteractionId ?? string.Empty;
            var expectedStatus = selected is null
                ? parent.Status
                : selected.Kind == AgentOwnerInteractionKind.Instruction
                    ? AgentTaskStatus.Blocked
                    : AgentTaskStatus.WaitingForUser;
            var expectedPrompt = selected?.Prompt ?? string.Empty;
            var expectedPending = selected?.PendingToolAction;
            var expectedActiveStep = selectedSource.Length == 0
                ? parent.ActiveStep
                : BuildChildActiveStep(parent, selectedSource);
            var mirrorChanged = !string.Equals(parent.PendingOwnerInteractionTaskId, selectedSource, StringComparison.Ordinal)
                || !string.Equals(parent.PendingOwnerInteractionId, selectedId, StringComparison.Ordinal)
                || !string.Equals(parent.LastUserMessage, expectedPrompt, StringComparison.Ordinal)
                || !string.Equals(
                    parent.PendingToolAction is null ? string.Empty : AgentApprovalFingerprint.Resolve(parent.PendingToolAction),
                    expectedPending is null ? string.Empty : AgentApprovalFingerprint.Resolve(expectedPending),
                    StringComparison.Ordinal)
                || (selected is not null && parent.Status != expectedStatus);
            if (selected is null)
            {
                if (parent.PendingOwnerInteractionTaskId.Length > 0 || parent.PendingOwnerInteractionId.Length > 0
                    || parent.PendingToolAction is not null || parent.LastUserMessage.Length > 0)
                    mirrorChanged = true;
                parent.PendingOwnerInteractionTaskId = string.Empty;
                parent.PendingOwnerInteractionId = string.Empty;
                parent.PendingToolAction = null;
                parent.LastUserMessage = string.Empty;
                if (interruptedMirror && parent.Status == AgentTaskStatus.WaitingForUser)
                {
                    MarkInterrupted(parent,
                        "The sub-task behind the pending owner interaction was interrupted; continue explicitly to resume the parent.");
                    mirrorChanged = true;
                }
                else if (parent.SubTaskPlan.Any(spec => spec.Status is AgentSubTaskStatus.Pending or AgentSubTaskStatus.Running)
                    && (parent.Status is AgentTaskStatus.WaitingForUser or AgentTaskStatus.Blocked))
                {
                    parent.Status = AgentTaskStatus.Running;
                    mirrorChanged = true;
                }
            }
            else
            {
                parent.PendingOwnerInteractionTaskId = selectedSource;
                parent.PendingOwnerInteractionId = selectedId;
                parent.PendingToolAction = ClonePendingToolAction(expectedPending);
                parent.LastUserMessage = expectedPrompt;
                parent.Status = expectedStatus;
                if (selectedSource.Length > 0)
                    parent.ActiveStep = expectedActiveStep;
            }

            if (mirrorChanged)
                changed[parent.TaskId] = entry;
        }

        return changed.Values.ToList();
    }

    private static AgentOwnerInteraction? BuildOwnerInteraction(AgentTaskState state, int sequence)
    {
        if (state.Status == AgentTaskStatus.WaitingForUser && state.PendingToolAction is { } pending)
        {
            return new AgentOwnerInteraction
            {
                SourceTaskId = state.TaskId,
                Kind = AgentOwnerInteractionKind.Approval,
                SourceStatus = state.Status,
                Prompt = string.IsNullOrWhiteSpace(state.LastUserMessage)
                    ? string.IsNullOrWhiteSpace(pending.Reason) ? "Review the pending action." : pending.Reason
                    : state.LastUserMessage,
                PendingToolAction = ClonePendingToolAction(pending),
                ProposalId = pending.ProposalId,
                ProposalRevision = pending.ProposalRevision,
                Fingerprint = AgentApprovalFingerprint.Resolve(pending),
                SourceStepCount = state.StepCount,
                Sequence = sequence
            };
        }

        if (state.Status == AgentTaskStatus.WaitingForUser && state.LastUserMessage.Length > 0)
        {
            return new AgentOwnerInteraction
            {
                SourceTaskId = state.TaskId,
                Kind = AgentOwnerInteractionKind.Question,
                SourceStatus = state.Status,
                Prompt = state.LastUserMessage,
                SourceStepCount = state.StepCount,
                Sequence = sequence
            };
        }

        if (state.Status == AgentTaskStatus.Blocked
            && state.UserTransitions.LastOrDefault()?.Kind != AgentTaskTransitionKind.StopRun)
        {
            var prompt = state.LastUserMessage.Length > 0 ? state.LastUserMessage : state.ActiveStep;
            if (prompt.Length == 0)
                return null;
            return new AgentOwnerInteraction
            {
                SourceTaskId = state.TaskId,
                Kind = AgentOwnerInteractionKind.Instruction,
                SourceStatus = state.Status,
                Prompt = prompt,
                SourceStepCount = state.StepCount,
                Sequence = sequence
            };
        }

        return null;
    }

    private static void PreserveInteractionIdentity(
        IEnumerable<AgentOwnerInteraction> existing,
        AgentOwnerInteraction desired)
    {
        var prior = existing.FirstOrDefault(item => string.Equals(item.SourceTaskId, desired.SourceTaskId, StringComparison.Ordinal));
        if (prior is null)
            return;
        desired.InteractionId = prior.InteractionId;
        desired.CreatedAtUtc = prior.CreatedAtUtc;
    }

    private static bool OwnerInteractionListsEqual(
        IReadOnlyList<AgentOwnerInteraction> left,
        IReadOnlyList<AgentOwnerInteraction> right) =>
        left.Count == right.Count
        && left.Zip(right).All(pair =>
            string.Equals(pair.First.InteractionId, pair.Second.InteractionId, StringComparison.Ordinal)
            && string.Equals(pair.First.SourceTaskId, pair.Second.SourceTaskId, StringComparison.Ordinal)
            && pair.First.Kind == pair.Second.Kind
            && pair.First.SourceStatus == pair.Second.SourceStatus
            && string.Equals(pair.First.Prompt, pair.Second.Prompt, StringComparison.Ordinal)
            && pair.First.SourceStepCount == pair.Second.SourceStepCount
            && pair.First.Sequence == pair.Second.Sequence
            && string.Equals(
                pair.First.PendingToolAction is null ? string.Empty : AgentApprovalFingerprint.Resolve(pair.First.PendingToolAction),
                pair.Second.PendingToolAction is null ? string.Empty : AgentApprovalFingerprint.Resolve(pair.Second.PendingToolAction),
                StringComparison.Ordinal));

    private static string BuildChildActiveStep(AgentTaskState parent, string childTaskId)
    {
        var index = parent.SubTaskPlan.FindIndex(item => string.Equals(item.TaskId, childTaskId, StringComparison.Ordinal));
        var goal = index >= 0 ? parent.SubTaskPlan[index].Goal : childTaskId;
        return $"Waiting on sub-task {index + 1}/{parent.SubTaskPlan.Count}: {goal}";
    }

    private static AgentPendingToolAction? ClonePendingToolAction(AgentPendingToolAction? pending) => pending is null
        ? null
        : new AgentPendingToolAction
        {
            ToolName = pending.ToolName,
            Arguments = AgentMutationPreparation.CloneArguments(pending.Arguments),
            RiskLevel = pending.RiskLevel,
            RequestedAt = pending.RequestedAt,
            Reason = pending.Reason,
            Fingerprint = pending.Fingerprint,
            RequestedActionFingerprint = AgentApprovalFingerprint.ResolveRequestedAction(pending),
            ProposalId = pending.ProposalId,
            ProposalRevision = pending.ProposalRevision,
            SchemaVersion = pending.SchemaVersion,
            WorkspaceRoot = pending.WorkspaceRoot,
            MutationKind = pending.MutationKind,
            RelativePath = pending.RelativePath,
            ExpectedPreImageSha256 = pending.ExpectedPreImageSha256,
            ExpectedPreImageExisted = pending.ExpectedPreImageExisted,
            ProposedContent = pending.ProposedContent,
            ProposedContentSha256 = pending.ProposedContentSha256,
            PolicyFingerprint = pending.PolicyFingerprint,
            PreparedAt = pending.PreparedAt
        };

    private static bool HasActionableOwnerInteraction(AgentTaskState state)
    {
        if (state.PendingOwnerInteractionTaskId.Length > 0)
            return state.PendingOwnerInteractions.Any(item =>
                string.Equals(item.InteractionId, state.PendingOwnerInteractionId, StringComparison.Ordinal)
                && item.Kind is AgentOwnerInteractionKind.Approval or AgentOwnerInteractionKind.Question or AgentOwnerInteractionKind.Instruction);

        return state.Status switch
        {
            // WaitingForUser is itself the durable owner-facing pause marker.
            // Older task files may not have the additive interaction mirror or
            // a copied prompt, but must remain reviewable by status.
            AgentTaskStatus.WaitingForUser => true,
            AgentTaskStatus.Blocked => state.UserTransitions.LastOrDefault()?.Kind != AgentTaskTransitionKind.StopRun,
            _ => false
        };
    }

    /// <summary>Additive schema change for r15 sub-task orchestration (doc 01 1.1): a fresh install already gets the column from CREATE TABLE, so this only matters for a pre-r15 index file.</summary>
    private static async Task<bool> AddParentTaskIdColumnAsync(SqliteConnection c, CancellationToken ct)
    {
        await using (var check = c.CreateCommand())
        {
            check.CommandText = "SELECT COUNT(*) FROM pragma_table_info('agent_task_index') WHERE name = 'parent_task_id'";
            var exists = Convert.ToInt64(await check.ExecuteScalarAsync(ct)) > 0;
            if (exists) return false;
        }

        await using var alter = c.CreateCommand();
        alter.CommandText = "ALTER TABLE agent_task_index ADD COLUMN parent_task_id TEXT";
        await alter.ExecuteNonQueryAsync(ct);
        return true;
    }

    /// <summary>Additive schema change for r19 3.3 (premature-complete honesty note): a fresh
    /// install already gets the column from CREATE TABLE, so this only matters for a pre-r19 index file.</summary>
    private static async Task<bool> AddPendingStepCountColumnAsync(SqliteConnection c, CancellationToken ct)
    {
        await using (var check = c.CreateCommand())
        {
            check.CommandText = "SELECT COUNT(*) FROM pragma_table_info('agent_task_index') WHERE name = 'pending_step_count'";
            var exists = Convert.ToInt64(await check.ExecuteScalarAsync(ct)) > 0;
            if (exists) return false;
        }

        await using var alter = c.CreateCommand();
        alter.CommandText = "ALTER TABLE agent_task_index ADD COLUMN pending_step_count INTEGER NOT NULL DEFAULT 0";
        await alter.ExecuteNonQueryAsync(ct);
        return true;
    }

    /// <summary>Additive schema change for r23 2.3 ("Completed with reservations"): a fresh
    /// install already gets the column from CREATE TABLE, so this only matters for a pre-r23 index file.</summary>
    private static async Task<bool> AddHasReservationsColumnAsync(SqliteConnection c, CancellationToken ct)
    {
        await using (var check = c.CreateCommand())
        {
            check.CommandText = "SELECT COUNT(*) FROM pragma_table_info('agent_task_index') WHERE name = 'has_reservations'";
            var exists = Convert.ToInt64(await check.ExecuteScalarAsync(ct)) > 0;
            if (exists) return false;
        }

        await using var alter = c.CreateCommand();
        alter.CommandText = "ALTER TABLE agent_task_index ADD COLUMN has_reservations INTEGER NOT NULL DEFAULT 0";
        await alter.ExecuteNonQueryAsync(ct);
        return true;
    }

    /// <summary>Additive schema change for r24 doc 01 1.2: a fresh install already gets
    /// the column from CREATE TABLE, so this only matters for a pre-r24 index file.</summary>
    private static async Task<bool> AddProjectIdColumnAsync(SqliteConnection c, CancellationToken ct)
    {
        await using (var check = c.CreateCommand())
        {
            check.CommandText = "SELECT COUNT(*) FROM pragma_table_info('agent_task_index') WHERE name = 'project_id'";
            var exists = Convert.ToInt64(await check.ExecuteScalarAsync(ct)) > 0;
            if (exists) return false;
        }

        await using var alter = c.CreateCommand();
        alter.CommandText = "ALTER TABLE agent_task_index ADD COLUMN project_id TEXT NOT NULL DEFAULT ''";
        await alter.ExecuteNonQueryAsync(ct);
        return true;
    }
}
