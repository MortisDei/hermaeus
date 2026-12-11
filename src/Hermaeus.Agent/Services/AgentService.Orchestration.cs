using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Hermaeus.Agent.Models;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;

namespace Hermaeus.Agent.Services;

public sealed partial class AgentService
{
    public async Task<AgentStepResult> RunAsync(
        string taskId,
        AgentWorkspaceOptions options,
        Action<AgentStepResult>? onStep = null,
        CancellationToken ct = default)
    {
        var operationId = OperationCorrelation.NewId();
        return await _commandOwner.ExecuteTaskAsync(taskId,
            ownerToken => RunOwnedAsync(taskId, options, onStep, ownerToken, operationId), ct);
    }

    private async Task<AgentStepResult> RunOwnedAsync(
        string taskId,
        AgentWorkspaceOptions options,
        Action<AgentStepResult>? onStep,
        CancellationToken ct,
        string operationId)
    {
        var timer = Stopwatch.StartNew();
        _logs?.Add(new RuntimeLogEntry(
            DateTime.UtcNow,
            RuntimeLogLevel.Info,
            RuntimeLogCategory.Agent,
            $"Agent run started: task={taskId}.",
            operationId));
        try
        {
            var result = await RunCoreAsync(taskId, options, onStep, ct, operationId);
            _logs?.Add(new RuntimeLogEntry(
                DateTime.UtcNow,
                RuntimeLogLevel.Info,
                RuntimeLogCategory.Agent,
                $"Agent run completed: task={taskId}, status={result.State.Status}, steps={result.State.StepCount}, duration_ms={timer.ElapsedMilliseconds}.",
                operationId));
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logs?.Add(new RuntimeLogEntry(
                DateTime.UtcNow,
                RuntimeLogLevel.Error,
                RuntimeLogCategory.Agent,
                $"Agent run failed: task={taskId}, exception={ex.GetType().Name}, duration_ms={timer.ElapsedMilliseconds}.",
                operationId));
            throw;
        }
    }

    private async Task<AgentStepResult> RunCoreAsync(
        string taskId,
        AgentWorkspaceOptions options,
        Action<AgentStepResult>? onStep,
        CancellationToken ct,
        string operationId)
    {
        var loaded = await _store.LoadAsync(taskId, ct) ?? throw new InvalidOperationException("Agent task was not found.");
        if (loaded.SubTaskPlan.Count > 0)
            return await RunOrchestrationAsync(loaded, options, onStep, ct, operationId);

        var maxSteps = Math.Max(_settings?.Settings.Agent.MaxAutoSteps ?? 20, 1);
        AgentStepResult result;
        var steps = 0;
        do
        {
            ct.ThrowIfCancellationRequested();
            result = await RunStepOwnedAsync(taskId, options, ct, operationId);
            steps++;
            onStep?.Invoke(result);
        }
        // Any status other than Running means the step ended in a final
        // answer, a question for the user, or something gated/blocked that
        // needs a human decision; the loop only continues while the model
        // is still working through allowed, read-only tool calls on its own.
        while (steps < maxSteps && result.State.Status == AgentTaskStatus.Running);

        if (steps >= maxSteps && result.State.Status == AgentTaskStatus.Running)
        {
            // Hitting the step cap while still Running must not look like an
            // active task to the workbench; hand it back to the user
            // explicitly instead of leaving it silently stalled.
            var note = $"step budget exhausted after {steps} step(s)";
            result.State.Status = AgentTaskStatus.Blocked;
            result.State.StepBudgetExhausted = true;
            // This pause has its own reason, and it is not whatever the model
            // last asked. Saying so here stops a stale question standing in for
            // it in the workbench.
            result.State.LastUserMessage = string.Empty;
            result.State.ActiveStep = note;
            result.State.Decisions.Add(new AgentDecision(
                "Step budget exhausted",
                $"MaxAutoSteps ({maxSteps}) reached after {steps} step(s).",
                DateTime.UtcNow));
            SyncOwnOwnerInteraction(result.State);
            await _store.AppendLogAsync(taskId, note, ct);
            await _store.AppendTranscriptEntryAsync(taskId, new AgentTranscriptEntry(
                result.State.StepCount, "assistant", null, note, DateTime.UtcNow, ModelId: result.State.ModelId), ct);
            await _store.SaveAsync(result.State, ct);
        }

        return result;
    }

    /// <summary>
    /// Sequential sub-task orchestration (r15 01-subtask-orchestration.md 1.4):
    /// a parent with an approved, unfinished <see cref="AgentTaskState.SubTaskPlan"/>
    /// never runs a parent model step itself while sub-tasks remain; instead
    /// this advances one child at a time through the ordinary single-task
    /// <see cref="RunAsync(string,AgentWorkspaceOptions,Action{AgentStepResult}?,CancellationToken)"/>
    /// loop, then synthesizes once every spec is terminal. Cancellation
    /// propagates out of the current child's step exactly as it would for a
    /// plain task; remaining specs are left Pending for the next resume.
    /// </summary>
    private async Task<AgentStepResult> RunOrchestrationAsync(
        AgentTaskState parent,
        AgentWorkspaceOptions options,
        Action<AgentStepResult>? onStep,
        CancellationToken ct,
        string operationId)
    {
        if (parent.Status is AgentTaskStatus.Complete or AgentTaskStatus.Failed or AgentTaskStatus.Cancelled or AgentTaskStatus.Interrupted)
            throw new InvalidOperationException("Agent task is already finished.");

        var maxOrchestrationSteps = Math.Max(_settings?.Settings.Agent.MaxOrchestrationSteps ?? 60, 1);

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            parent = await _store.LoadAsync(parent.TaskId, ct) ?? throw new InvalidOperationException("Agent task was not found.");
            await ReconcileSubTaskPlanAsync(parent, ct);

            if (parent.Status is AgentTaskStatus.Cancelled or AgentTaskStatus.Interrupted)
                throw new InvalidOperationException("Agent task is already finished.");

            var next = parent.SubTaskPlan.FirstOrDefault(s => s.Status is AgentSubTaskStatus.Pending or AgentSubTaskStatus.Running);
            if (next is null)
                return await RunSynthesisAsync(parent, options with { ModelId = parent.ModelId }, budgetTruncated: false, ct, operationId);

            if (parent.OrchestrationStepsUsed >= maxOrchestrationSteps)
            {
                foreach (var spec in parent.SubTaskPlan.Where(s => s.Status == AgentSubTaskStatus.Pending))
                    spec.Status = AgentSubTaskStatus.Skipped;
                parent.Decisions.Add(new AgentDecision(
                    "Orchestration step budget exhausted",
                    $"MaxOrchestrationSteps ({maxOrchestrationSteps}) reached; remaining sub-tasks were skipped.",
                    DateTime.UtcNow));
                await _store.SaveAsync(parent, ct);
                await _store.AppendLogAsync(parent.TaskId, "orchestration step budget exhausted; remaining sub-tasks skipped", ct);
                return await RunSynthesisAsync(parent, options with { ModelId = parent.ModelId }, budgetTruncated: true, ct, operationId);
            }

            if (next.Status == AgentSubTaskStatus.Pending)
            {
                var child = await CreateChildTaskAsync(parent, next, options, ct);
                next.TaskId = child.TaskId;
                next.Status = AgentSubTaskStatus.Running;
                await _store.SaveAsync(parent, ct);
            }

            var childTaskId = next.TaskId!;
            var persistedChild = await _store.LoadAsync(childTaskId, ct)
                ?? throw new InvalidOperationException($"Sub-task '{childTaskId}' was not found.");
            var childOptions = options with { ModelId = persistedChild.ModelId };
            var childStepsUsed = 0;
            var childResult = await _commandOwner.ExecuteTaskAsync(childTaskId,
                childToken => RunCoreAsync(childTaskId, childOptions, onStep: r =>
                {
                    childStepsUsed++;
                    onStep?.Invoke(r);
                }, childToken, operationId), ct);

            parent = await _store.LoadAsync(parent.TaskId, ct) ?? parent;
            parent.OrchestrationStepsUsed += childStepsUsed;

            if (childResult.State.Status is AgentTaskStatus.Complete or AgentTaskStatus.Failed or AgentTaskStatus.Interrupted or AgentTaskStatus.Cancelled)
            {
                var spec = parent.SubTaskPlan.First(s => s.TaskId == childTaskId);
                spec.Status = childResult.State.Status switch
                {
                    AgentTaskStatus.Complete => AgentSubTaskStatus.Complete,
                    AgentTaskStatus.Interrupted => AgentSubTaskStatus.Interrupted,
                    AgentTaskStatus.Cancelled => AgentSubTaskStatus.Skipped,
                    _ => AgentSubTaskStatus.Failed
                };
                var combined = string.Join(" ", new[] { childResult.State.Summary, childResult.PlannerResponse.UserMessage }
                    .Where(s => !string.IsNullOrWhiteSpace(s)));
                spec.ResultSummary = combined.Length > 1200 ? combined[..1200] + "..." : combined;
                await _store.SaveAsync(parent, ct);
                continue;
            }

            // Child paused (WaitingForUser or Blocked): the user acts on the
            // CHILD task's own approval queue entry, but the PARENT must say
            // so truthfully too (r16 01-orchestration-hardening.md 1.6) -
            // otherwise it sits "Running" forever in any list that shows it
            // even though nothing is actually happening until the user acts.
            parent.Status = childResult.State.Status;
            var childIndex = parent.SubTaskPlan.FindIndex(s => s.TaskId == childTaskId);
            parent.ActiveStep = $"Waiting on sub-task {childIndex + 1}/{parent.SubTaskPlan.Count}: {next.Goal}";
            UpsertOwnerInteraction(parent, childResult.State, childIndex);
            ApplyParentOwnerInteraction(parent);
            await _store.SaveAsync(parent, ct);
            return childResult;
        }
    }

    /// <summary>
    /// Self-healing reconcile (r16 01-orchestration-hardening.md 1.1): a
    /// child can reach a terminal state OUTSIDE this loop entirely - opened
    /// directly in the workbench and stepped/run to completion, or resumed
    /// via the review queue while it (not the parent) was the open task.
    /// Without this, the parent's own <see cref="AgentSubTaskSpec"/> stays
    /// stuck on <see cref="AgentSubTaskStatus.Running"/> forever, and every
    /// later parent run throws "already finished" trying to <see cref="RunAsync"/>
    /// a terminal child. Mirrors the terminal-copyback done inline below in
    /// this class, just triggered by the child's own persisted state
    /// instead of a <see cref="RunAsync"/> call this loop itself made.
    /// </summary>
    private async Task ReconcileSubTaskPlanAsync(AgentTaskState parent, CancellationToken ct)
    {
        var changed = false;
        foreach (var (spec, index) in parent.SubTaskPlan
            .Select((spec, index) => (spec, index))
            .Where(item => item.spec.TaskId is not null))
        {
            var child = await _store.LoadAsync(spec.TaskId!, ct);
            if (child is null)
                continue;

            if (spec.Status == AgentSubTaskStatus.Running
                && child.Status is AgentTaskStatus.Complete or AgentTaskStatus.Failed or AgentTaskStatus.Interrupted or AgentTaskStatus.Cancelled)
            {
                spec.Status = child.Status switch
                {
                    AgentTaskStatus.Complete => AgentSubTaskStatus.Complete,
                    AgentTaskStatus.Interrupted => AgentSubTaskStatus.Interrupted,
                    AgentTaskStatus.Cancelled => AgentSubTaskStatus.Skipped,
                    _ => AgentSubTaskStatus.Failed
                };
                var summary = string.IsNullOrWhiteSpace(child.InterruptionReason) ? child.Summary : child.InterruptionReason;
                spec.ResultSummary = summary.Length > 1200 ? summary[..1200] + "..." : summary;
                changed = true;
            }

            changed |= UpsertOwnerInteraction(parent, child, index);
        }

        var beforeOwnerTask = parent.PendingOwnerInteractionTaskId;
        var beforeOwnerId = parent.PendingOwnerInteractionId;
        ApplyParentOwnerInteraction(parent);
        changed |= !string.Equals(beforeOwnerTask, parent.PendingOwnerInteractionTaskId, StringComparison.Ordinal)
            || !string.Equals(beforeOwnerId, parent.PendingOwnerInteractionId, StringComparison.Ordinal);

        if (changed)
            await _store.SaveAsync(parent, ct);
    }

    private static AgentOwnerInteraction? BuildOwnerInteraction(AgentTaskState state, int sequence)
    {
        if (state.PendingToolAction is { } pending && state.Status == AgentTaskStatus.WaitingForUser)
        {
            return new AgentOwnerInteraction
            {
                SourceTaskId = state.TaskId,
                Kind = AgentOwnerInteractionKind.Approval,
                SourceStatus = state.Status,
                SourceStepCount = state.StepCount,
                Prompt = string.IsNullOrWhiteSpace(state.LastUserMessage)
                    ? string.IsNullOrWhiteSpace(pending.Reason) ? "Review the pending action." : pending.Reason
                    : state.LastUserMessage,
                PendingToolAction = ClonePendingToolAction(pending),
                ProposalId = pending.ProposalId,
                ProposalRevision = pending.ProposalRevision,
                Fingerprint = AgentApprovalFingerprint.Resolve(pending),
                Sequence = sequence
            };
        }

        if (state.Status == AgentTaskStatus.WaitingForUser
            && !string.IsNullOrWhiteSpace(state.LastUserMessage))
        {
            return new AgentOwnerInteraction
            {
                SourceTaskId = state.TaskId,
                Kind = AgentOwnerInteractionKind.Question,
                SourceStatus = state.Status,
                SourceStepCount = state.StepCount,
                Prompt = state.LastUserMessage,
                Sequence = sequence
            };
        }

        if (state.Status == AgentTaskStatus.Blocked
            && state.UserTransitions.LastOrDefault()?.Kind != AgentTaskTransitionKind.StopRun)
        {
            var prompt = string.IsNullOrWhiteSpace(state.LastUserMessage) ? state.ActiveStep : state.LastUserMessage;
            if (string.IsNullOrWhiteSpace(prompt))
                return null;

            return new AgentOwnerInteraction
            {
                SourceTaskId = state.TaskId,
                Kind = AgentOwnerInteractionKind.Instruction,
                SourceStatus = state.Status,
                SourceStepCount = state.StepCount,
                Prompt = prompt,
                Sequence = sequence
            };
        }

        return null;
    }

    private static void SyncOwnOwnerInteraction(AgentTaskState state)
    {
        if (!string.IsNullOrWhiteSpace(state.ParentTaskId))
        {
            RemoveOwnOwnerInteractions(state);
            return;
        }

        if (state.PendingOwnerInteractionTaskId.Length > 0)
            return;

        var desired = BuildOwnerInteraction(state, sequence: -1);
        if (desired is null)
        {
            RemoveOwnOwnerInteractions(state);
            return;
        }

        var existing = state.PendingOwnerInteractions.FirstOrDefault(item => item.SourceTaskId == state.TaskId);
        if (existing is not null)
        {
            desired.InteractionId = existing.InteractionId;
            desired.CreatedAtUtc = existing.CreatedAtUtc;
        }
        RemoveOwnOwnerInteractions(state);
        state.PendingOwnerInteractions.Add(desired);
    }

    private static void RemoveOwnOwnerInteractions(AgentTaskState state) =>
        state.PendingOwnerInteractions.RemoveAll(item => item.SourceTaskId == state.TaskId);

    private static bool TryGetPendingOwnerInteraction(AgentTaskState state, out AgentOwnerInteraction interaction)
    {
        interaction = state.PendingOwnerInteractions.FirstOrDefault(item =>
            item.InteractionId == state.PendingOwnerInteractionId)
            ?? state.PendingOwnerInteractions.FirstOrDefault(item =>
                item.SourceTaskId == state.PendingOwnerInteractionTaskId)!;
        return interaction is not null;
    }

    private static bool UpsertOwnerInteraction(AgentTaskState parent, AgentTaskState child, int sequence)
    {
        var desired = BuildOwnerInteraction(child, sequence);
        var existing = parent.PendingOwnerInteractions.FirstOrDefault(item => item.SourceTaskId == child.TaskId);
        if (desired is null)
        {
            if (existing is not null)
            {
                parent.PendingOwnerInteractions.Remove(existing);
                return true;
            }

            return false;
        }

        if (existing is not null)
        {
            var equivalent = OwnerInteractionEquivalent(existing, desired);
            if (equivalent)
            {
                desired.InteractionId = existing.InteractionId;
                desired.CreatedAtUtc = existing.CreatedAtUtc;
            }
            parent.PendingOwnerInteractions[parent.PendingOwnerInteractions.IndexOf(existing)] = desired;
            return !equivalent;
        }

        parent.PendingOwnerInteractions.Add(desired);
        return true;
    }

    private static bool OwnerInteractionEquivalent(AgentOwnerInteraction left, AgentOwnerInteraction right) =>
        left.SourceTaskId == right.SourceTaskId
        && left.Kind == right.Kind
        && left.SourceStatus == right.SourceStatus
        && left.SourceStepCount == right.SourceStepCount
        && string.Equals(left.Prompt, right.Prompt, StringComparison.Ordinal)
        && string.Equals(left.ProposalId, right.ProposalId, StringComparison.Ordinal)
        && left.ProposalRevision == right.ProposalRevision
        && string.Equals(left.Fingerprint, right.Fingerprint, StringComparison.Ordinal)
        && left.Sequence == right.Sequence
        && string.Equals(
            left.PendingToolAction is null ? string.Empty : AgentApprovalFingerprint.Resolve(left.PendingToolAction),
            right.PendingToolAction is null ? string.Empty : AgentApprovalFingerprint.Resolve(right.PendingToolAction),
            StringComparison.Ordinal);

    private static void ApplyParentOwnerInteraction(AgentTaskState parent)
    {
        var selected = parent.PendingOwnerInteractions
            .OrderBy(item => item.Sequence)
            .ThenBy(item => item.CreatedAtUtc)
            .ThenBy(item => item.InteractionId, StringComparer.Ordinal)
            .FirstOrDefault();

        if (selected is null)
        {
            if (parent.PendingOwnerInteractionTaskId.Length == 0)
                return;

            parent.PendingOwnerInteractionTaskId = string.Empty;
            parent.PendingOwnerInteractionId = string.Empty;
            parent.PendingToolAction = null;
            parent.LastUserMessage = string.Empty;
            if (parent.SubTaskPlan.Any(item => item.Status is AgentSubTaskStatus.Pending or AgentSubTaskStatus.Running))
                parent.Status = AgentTaskStatus.Running;
            return;
        }

        var selectedSource = selected.SourceTaskId == parent.TaskId ? string.Empty : selected.SourceTaskId;
        var sourceChanged = !string.Equals(parent.PendingOwnerInteractionTaskId, selectedSource, StringComparison.Ordinal);
        var interactionChanged = !string.Equals(parent.PendingOwnerInteractionId, selected.InteractionId, StringComparison.Ordinal);
        var promptChanged = !string.Equals(parent.LastUserMessage, selected.Prompt, StringComparison.Ordinal);
        var pendingChanged = !string.Equals(
            parent.PendingToolAction is null ? string.Empty : AgentApprovalFingerprint.Resolve(parent.PendingToolAction),
            selected.PendingToolAction is null ? string.Empty : AgentApprovalFingerprint.Resolve(selected.PendingToolAction),
            StringComparison.Ordinal);
        var expectedStatus = selected.Kind == AgentOwnerInteractionKind.Instruction
            ? AgentTaskStatus.Blocked
            : AgentTaskStatus.WaitingForUser;
        if (!sourceChanged && !interactionChanged && !promptChanged && !pendingChanged && parent.Status == expectedStatus)
            return;

        parent.PendingOwnerInteractionTaskId = selectedSource;
        parent.PendingOwnerInteractionId = selected.InteractionId;
        parent.PendingToolAction = ClonePendingToolAction(selected.PendingToolAction);
        parent.LastUserMessage = selected.Prompt;
        parent.Status = selected.Kind == AgentOwnerInteractionKind.Instruction
            ? AgentTaskStatus.Blocked
            : AgentTaskStatus.WaitingForUser;
        if (selectedSource.Length > 0)
        {
            var childIndex = parent.SubTaskPlan.FindIndex(item => item.TaskId == selected.SourceTaskId);
            var goal = childIndex >= 0 ? parent.SubTaskPlan[childIndex].Goal : selected.SourceTaskId;
            parent.ActiveStep = $"Waiting on sub-task {childIndex + 1}/{parent.SubTaskPlan.Count}: {goal}";
        }
    }

    private async Task RefreshParentOwnerInteractionsAsync(string parentTaskId, CancellationToken ct)
    {
        var parent = await _store.LoadAsync(parentTaskId, ct);
        if (parent is null || parent.SubTaskPlan.Count == 0)
            return;

        await ReconcileSubTaskPlanAsync(parent, ct);
    }
}
