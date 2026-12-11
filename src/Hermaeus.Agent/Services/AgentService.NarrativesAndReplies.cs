using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Hermaeus.Agent.Models;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;

namespace Hermaeus.Agent.Services;

public sealed partial class AgentService
{
    private static string BuildPendingMutationNarrative(AgentPendingToolAction pending) =>
        pending.ToolName.Equals("draft_patch", StringComparison.OrdinalIgnoreCase)
            ? $"Prepared patch {pending.ProposalId} revision {pending.ProposalRevision} for '{pending.RelativePath}' with SHA256 {pending.ProposedContentSha256}. It is awaiting explicit approval; no file was changed."
            : $"Prepared {pending.ToolName} for '{pending.RelativePath}'. It is awaiting explicit approval; no workspace mutation has been applied.";

    private static string BuildPendingMutationNarrative(AgentDraftPatch patch) =>
        $"Prepared patch {patch.ProposalId} revision {patch.ProposalRevision} for '{patch.RelativePath}' with SHA256 {patch.ProposedContentSha256}. It is awaiting explicit approval; no file was changed.";

    private static string BuildAuthoritativeDraftPatchNarrative(AgentDraftPatch patch) => patch.Status switch
    {
        AgentDraftPatchStatus.Pending => BuildPendingMutationNarrative(patch),
        AgentDraftPatchStatus.Approved => $"Patch {patch.ProposalId} revision {patch.ProposalRevision} is approved, but no completed execution receipt exists. It is not applied or verified.",
        AgentDraftPatchStatus.Applied => $"Patch {patch.ProposalId} revision {patch.ProposalRevision} was applied and verified by receipt {patch.MutationReceiptId}.",
        AgentDraftPatchStatus.AlreadySatisfied => $"Patch {patch.ProposalId} revision {patch.ProposalRevision} was already present and verified by receipt {patch.MutationReceiptId}.",
        AgentDraftPatchStatus.Rejected => $"Patch {patch.ProposalId} revision {patch.ProposalRevision} was rejected. No file was changed.",
        AgentDraftPatchStatus.Blocked => $"Patch {patch.ProposalId} revision {patch.ProposalRevision} was blocked before application: {patch.BlockReason}",
        AgentDraftPatchStatus.Reverted => $"Patch {patch.ProposalId} revision {patch.ProposalRevision} was applied and later reverted. It is not currently applied.",
        _ => $"Patch {patch.ProposalId} revision {patch.ProposalRevision} has an unclassified execution state. It is not claimed applied or verified."
    };

    private static void UpdateDraftPatchFromReceipt(
        AgentDraftPatch patch,
        AgentPendingToolAction pending,
        AgentMutationReceipt receipt,
        string? preImage,
        string postContent)
    {
        patch.ApprovedAt = DateTime.UtcNow;
        patch.ApprovedBy = "User";
        patch.BlockedAt = null;
        patch.BlockedBy = null;
        patch.BlockReason = string.Empty;
        patch.PreImageContent = preImage;
        patch.PreImageExisted = pending.ExpectedPreImageExisted;
        patch.AppliedContent = postContent;
        patch.MutationReceiptId = receipt.ReceiptId;
        patch.Status = receipt.Outcome == AgentMutationOutcome.Applied
            ? AgentDraftPatchStatus.Applied
            : AgentDraftPatchStatus.AlreadySatisfied;
    }

    private static bool TryNormalizeDraftPatchArguments(
        Dictionary<string, object?> arguments,
        out Dictionary<string, object?> normalized,
        out string rationale,
        out string error)
    {
        normalized = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        rationale = string.Empty;
        error = string.Empty;

        foreach (var key in arguments.Keys)
        {
            if (!key.Equals("relative_path", StringComparison.OrdinalIgnoreCase)
                && !key.Equals("proposed_content", StringComparison.OrdinalIgnoreCase)
                && !key.Equals("rationale", StringComparison.OrdinalIgnoreCase))
            {
                error = $"The draft patch contains unknown argument '{key}'.";
                return false;
            }
        }

        if (!TryReadStringArgument(arguments, "relative_path", allowEmpty: false, out var relativePath, out error)
            || !TryReadStringArgument(arguments, "proposed_content", allowEmpty: true, out var proposedContent, out error))
            return false;
        if (arguments.ContainsKey("rationale")
            && !TryReadStringArgument(arguments, "rationale", allowEmpty: true, out rationale, out error))
            return false;

        normalized["relative_path"] = relativePath;
        normalized["proposed_content"] = proposedContent;
        return true;
    }

    private static bool TryReadStringArgument(
        Dictionary<string, object?> arguments,
        string name,
        bool allowEmpty,
        out string value,
        out string error)
    {
        value = string.Empty;
        error = string.Empty;
        if (!arguments.TryGetValue(name, out var raw) || raw is null)
        {
            error = $"The draft patch requires string argument '{name}'.";
            return false;
        }

        if (raw is string text)
            value = text;
        else if (raw is JsonElement { ValueKind: JsonValueKind.String } element)
            value = element.GetString() ?? string.Empty;
        else
        {
            error = $"Draft patch argument '{name}' must be a JSON string.";
            return false;
        }

        if (!allowEmpty && value.Length == 0)
        {
            error = $"Draft patch argument '{name}' cannot be empty.";
            return false;
        }

        return true;
    }

    private static AgentMutationOutcome MapMutationOutcome(NormalizedOutcome outcome) => outcome switch
    {
        NormalizedOutcome.Succeeded => AgentMutationOutcome.Applied,
        NormalizedOutcome.NoEffect => AgentMutationOutcome.AlreadySatisfied,
        NormalizedOutcome.Blocked or NormalizedOutcome.Denied => AgentMutationOutcome.Blocked,
        NormalizedOutcome.Unavailable => AgentMutationOutcome.Unavailable,
        NormalizedOutcome.Failed or NormalizedOutcome.TimedOut => AgentMutationOutcome.Failed,
        NormalizedOutcome.Cancelled => AgentMutationOutcome.Cancelled,
        _ => AgentMutationOutcome.Unknown
    };

    public Task<AgentApprovalResult> DismissTaskAsync(string taskId, CancellationToken ct = default) =>
        _commandOwner.ExecuteTaskAsync(taskId,
            ownerToken => DismissTaskCoreAsync(taskId, ownerToken), ct);

    private async Task<AgentApprovalResult> DismissTaskCoreAsync(string taskId, CancellationToken ct)
    {
        var state = await _store.LoadAsync(taskId, ct)
            ?? throw new InvalidOperationException("Agent task was not found.");

        if (state.Status == AgentTaskStatus.Running)
            return new AgentApprovalResult(false, "This task is still running. Stop it before dismissing it.");

        if (state.Status == AgentTaskStatus.Cancelled)
            return new AgentApprovalResult(false, "This task was already dismissed.");

        // Same rule ContinueTaskAsync applies, for the same reason: a child is
        // not an independently disposable unit of work. Dismissing one would
        // leave its parent's orchestration loop waiting on a child that is
        // neither complete nor failed. The parent is the thing to dismiss.
        if (!string.IsNullOrWhiteSpace(state.ParentTaskId))
            return new AgentApprovalResult(false, "This is a sub-task. Dismiss its parent task instead.");

        // Validate ownership before changing any child. The parent gate excludes
        // orchestration, and each child gate waits for independent work to reach
        // a safe boundary before discarding its pending action.
        foreach (var spec in state.SubTaskPlan.Where(spec => !string.IsNullOrWhiteSpace(spec.TaskId)))
        {
            var child = await _store.LoadAsync(spec.TaskId!, ct);
            if (child is not null && child.ParentTaskId != state.TaskId)
                return new AgentApprovalResult(false,
                    "A sub-task no longer belongs to this parent. No task was dismissed.");
        }

        foreach (var spec in state.SubTaskPlan)
        {
            AgentTaskState? child = null;
            if (!string.IsNullOrWhiteSpace(spec.TaskId))
            {
                child = await _commandOwner.ExecuteTaskAsync(spec.TaskId, async childToken =>
                {
                    var ownedChild = await _store.LoadAsync(spec.TaskId, childToken);
                    if (ownedChild is null) return null;
                    if (ownedChild.ParentTaskId != state.TaskId)
                        throw new InvalidOperationException("The sub-task's parent changed during dismissal.");
                    if (ownedChild.Status is not (AgentTaskStatus.Complete or AgentTaskStatus.Failed or AgentTaskStatus.Cancelled or AgentTaskStatus.Interrupted))
                        await DismissLoadedTaskAsync(ownedChild, childToken);
                    return ownedChild;
                }, ct);
            }

            if (child is not null)
            {
                spec.Status = child.Status switch
                {
                    AgentTaskStatus.Complete => AgentSubTaskStatus.Complete,
                    AgentTaskStatus.Failed => AgentSubTaskStatus.Failed,
                    AgentTaskStatus.Interrupted => AgentSubTaskStatus.Interrupted,
                    _ => AgentSubTaskStatus.Skipped
                };
            }
            else if (spec.Status is not (AgentSubTaskStatus.Pending or AgentSubTaskStatus.Running))
                continue;
            else
                spec.Status = AgentSubTaskStatus.Skipped;

            if (spec.Status == AgentSubTaskStatus.Skipped)
                spec.ResultSummary = "Dismissed with the parent; pending work was not executed.";
        }

        await DismissLoadedTaskAsync(state, ct);
        return new AgentApprovalResult(true, string.Empty);
    }

    private async Task DismissLoadedTaskAsync(AgentTaskState state, CancellationToken ct)
    {
        // Discarding, not deciding: no approval record is written, because the
        // user did not approve or reject the action, they walked away from it.
        // The trace records that so the history stays readable.
        var dismissedTool = state.PendingToolAction?.ToolName ?? string.Empty;
        if (state.PendingToolAction is { } dismissedPending)
            MarkDraftPatchBlocked(state, dismissedPending, "Task dismissed without approval.", approved: false);
        state.PendingToolAction = null;
        state.PlanApprovalPending = false;
        state.PendingOwnerInteractions.Clear();
        state.PendingOwnerInteractionTaskId = string.Empty;
        state.PendingOwnerInteractionId = string.Empty;
        state.Status = AgentTaskStatus.Cancelled;
        state.LastUserMessage = string.Empty;
        state.ActiveStep = "Dismissed by user.";
        await _store.SaveAsync(state, ct);

        await _store.AppendTraceAsync(state.TaskId, new
        {
            task_id = state.TaskId,
            type = "task_dismissed",
            tool = dismissedTool,
            logged_at = DateTime.UtcNow
        }, ct);
        await _store.AppendLogAsync(state.TaskId, dismissedTool.Length > 0
            ? $"task dismissed by user; pending {dismissedTool} discarded without executing"
            : "task dismissed by user", ct);
    }

    public Task AppendUserReplyAsync(string taskId, string reply, CancellationToken ct = default) =>
        _commandOwner.ExecuteTaskAsync(taskId,
            ownerToken => AppendUserReplyCoreAsync(taskId, reply, ownerToken), ct);

    private async Task AppendUserReplyCoreAsync(string taskId, string reply, CancellationToken ct)
    {
        var trimmed = reply?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
            throw new InvalidOperationException("A reply cannot be empty.");

        var state = await _store.LoadAsync(taskId, ct)
            ?? throw new InvalidOperationException("Agent task was not found.");
        if (state.PendingOwnerInteractionTaskId.Length > 0
            && TryGetPendingOwnerInteraction(state, out var routedInteraction)
            && routedInteraction.Kind is AgentOwnerInteractionKind.Question or AgentOwnerInteractionKind.Instruction)
        {
            var child = await _store.LoadAsync(routedInteraction.SourceTaskId, ct);
            if (child is null
                || child.Status != AgentTaskStatus.WaitingForUser
                || child.PendingToolAction is not null
                || child.StepCount != routedInteraction.SourceStepCount
                || !string.Equals(child.LastUserMessage, routedInteraction.Prompt, StringComparison.Ordinal))
                throw new InvalidOperationException("The sub-task question changed before it was answered. Open it again and review the current question.");

            await AppendUserReplyAsync(routedInteraction.SourceTaskId, trimmed, ct);
            await RefreshParentOwnerInteractionsAsync(state.TaskId, ct);
            return;
        }
        if (state.Status != AgentTaskStatus.WaitingForUser)
            throw new InvalidOperationException("This task is not waiting for a reply.");
        if (state.PendingToolAction is not null)
            throw new InvalidOperationException("A tool approval is pending; approve or reject it instead of replying.");

        state.LastAnsweredQuestion = state.LastUserMessage;

        await _store.AppendTranscriptEntryAsync(taskId, new AgentTranscriptEntry(
            state.StepCount, "user", null, trimmed, DateTime.UtcNow, ModelId: state.ModelId), ct);
        state.Status = AgentTaskStatus.Running;
        // The question has been answered, so it stops being the task's open
        // question. Leaving it set meant a later pause that sets no message of
        // its own (the step budget running out, for one) re-displayed a
        // question the user had already dealt with.
        state.LastUserMessage = string.Empty;
        RemoveOwnOwnerInteractions(state);
        await _store.SaveAsync(state, ct);
        if (!string.IsNullOrWhiteSpace(state.ParentTaskId))
            await RefreshParentOwnerInteractionsAsync(state.ParentTaskId, ct);
        await _store.AppendLogAsync(taskId, "user reply recorded", ct);
    }

    /// <summary>
    /// r29 doc 03 3.2: accepts an instruction for a task that is already
    /// running (or paused mid-run), queues it on the task state so it survives
    /// a crash between acceptance and consumption, and signals the planner
    /// interrupt so the current model call is abandoned rather than waited out.
    ///
    /// The instruction is user text. It is not an approval, it does not touch
    /// <see cref="AgentTaskState.PendingToolAction"/>, and it reaches the model
    /// through the context pack exactly as the goal and constraints do.
    /// </summary>
    public async Task<AgentSteeringResult> SteerTaskAsync(string taskId, string instruction, CancellationToken ct = default)
    {
        var trimmed = instruction?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
            return AgentSteeringResult.Refused("An instruction cannot be empty.");

        var state = await _store.LoadAsync(taskId, ct)
            ?? throw new InvalidOperationException("Agent task was not found.");

        if (state.Status is AgentTaskStatus.Complete or AgentTaskStatus.Failed or AgentTaskStatus.Cancelled or AgentTaskStatus.Interrupted)
            return AgentSteeringResult.Refused("This task has finished. Use Continue to reopen it with a new instruction.");

        // An orchestration parent delegates each child to its own RunAsync
        // loop. Steering the parent while a child runs would either be
        // silently dropped or silently retarget the child, and neither is
        // something a user can reason about. Refuse and name the child.
        var runningChild = state.SubTaskPlan.FirstOrDefault(s => s.Status == AgentSubTaskStatus.Running);
        if (runningChild is not null)
            return AgentSteeringResult.Refused(
                $"This task is orchestrating sub-tasks. Steer the running sub-task instead: \"{runningChild.Goal}\".");

        var note = new AgentSteeringNote(trimmed, DateTime.UtcNow, state.StepCount);
        lock (_steerLock)
        {
            if (!_pendingSteers.TryGetValue(taskId, out var queue))
                _pendingSteers[taskId] = queue = [];

            // Whichever copy is fuller decides; the file's is authoritative
            // after a restart, the in-memory one during a run.
            if (Math.Max(queue.Count, state.PendingInstructions.Count) >= AgentSteering.MaxPending)
                return AgentSteeringResult.Refused(
                    $"There are already {AgentSteering.MaxPending} instructions waiting. Let the task work through them first.");

            queue.Add(note);
        }

        state.PendingInstructions.Add(note);
        await _store.SaveAsync(state, ct);
        await _store.AppendTranscriptEntryAsync(taskId, new AgentTranscriptEntry(
            state.StepCount, "user", null, $"steer: {trimmed}", DateTime.UtcNow, ModelId: state.ModelId), ct);
        await _store.AppendLogAsync(taskId, $"steered: {trimmed}", ct);

        SignalSteerInterrupt(taskId);
        return AgentSteeringResult.Ok();
    }

    /// <summary>
    /// Registers the interrupt source for this step's planner call and returns
    /// it linked to the caller's token, so either can end the inference.
    /// </summary>
    private CancellationTokenSource CreateSteerInterrupt(string taskId, CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_steerLock)
        {
            // A previous step's source is replaced rather than reused; the
            // step boundary is exactly where a steer stops being pending.
            if (_steerInterrupts.TryGetValue(taskId, out var previous))
                previous.Dispose();
            _steerInterrupts[taskId] = cts;
        }
        return cts;
    }

    private void ReleaseSteerInterrupt(string taskId)
    {
        lock (_steerLock)
            _steerInterrupts.Remove(taskId);
    }

    /// <summary>
    /// The result of a step whose planner call a steer interrupted. The task
    /// stays Running so RunAsync's loop continues into the next step, which
    /// drains the instruction. The step still counts against maxSteps: a user
    /// who steers repeatedly consumes their step budget, which is the correct
    /// incentive and keeps the run bounded.
    /// </summary>
    private async Task<AgentStepResult> BuildSteerInterruptedStepAsync(
        AgentTaskState state,
        AgentContextPack context,
        AgentWorkspaceOptions options,
        CancellationToken ct)
    {
        const string note = "Step interrupted by a user instruction; the partial response was discarded.";

        // This state object was loaded before the steer arrived, so its
        // PendingInstructions are stale. Take the store's copy before saving,
        // or this save would drop the very instruction that caused the
        // interrupt from the file. (The in-memory queue would still carry it,
        // but only until the process ends.)
        if (await _store.LoadAsync(state.TaskId, ct) is { } current)
            state.PendingInstructions = current.PendingInstructions;

        state.Status = AgentTaskStatus.Running;
        state.StepCount++;
        state.Decisions.Add(new AgentDecision("Step interrupted", note, DateTime.UtcNow));
        await _store.SaveAsync(state, ct);
        await _store.AppendLogAsync(state.TaskId, note, ct);
        await _store.AppendTranscriptEntryAsync(state.TaskId, new AgentTranscriptEntry(
            state.StepCount, "assistant", null, note, DateTime.UtcNow, ModelId: state.ModelId), ct);

        var response = new AgentPlannerResponse
        {
            ThoughtSummary = note,
            CurrentStep = state.ActiveStep,
            NextAction = new AgentNextAction
            {
                // None, not Tool and not AskUser: the interrupted step proposed
                // nothing. Anything else would put a tool through the gate on
                // the strength of a discarded partial response.
                Type = AgentActionKind.None,
                RequiresApproval = false,
                RiskLevel = AgentRiskLevel.None
            },
            UserMessage = string.Empty
        };

        return new AgentStepResult(state, context, response, note);
    }

    /// <summary>
    /// Cancels the planner inference for a run in flight, if there is one. A
    /// task that is not currently running has nothing to interrupt; its
    /// instruction is simply waiting on the state for the next step.
    /// </summary>
    private void SignalSteerInterrupt(string taskId)
    {
        CancellationTokenSource? cts;
        lock (_steerLock)
            _steerInterrupts.TryGetValue(taskId, out cts);

        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The run finished between the lookup and the cancel; nothing to do.
        }
    }

    /// <summary>
    /// Drains queued instructions into the task's own record before a step
    /// runs, and saves before running, so an instruction is consumed exactly
    /// once even if the step then fails. Lives in RunStepAsync so a single-step
    /// run honours a pending instruction and RunAsync inherits it.
    /// </summary>
    private async Task DrainPendingInstructionsAsync(AgentTaskState state, CancellationToken ct)
    {
        List<AgentSteeringNote> inMemory;
        lock (_steerLock)
        {
            _pendingSteers.TryGetValue(state.TaskId, out var queue);
            inMemory = queue is null ? [] : [.. queue];
            _pendingSteers.Remove(state.TaskId);
        }

        // Union of both copies, in arrival order, de-duplicated: a steer
        // accepted just before this step started is in the file, one accepted
        // while the previous step was mid-flight may only be in memory, and one
        // accepted between the two is in both.
        var notes = state.PendingInstructions
            .Concat(inMemory)
            .DistinctBy(n => (n.Text, n.ReceivedAt))
            .OrderBy(n => n.ReceivedAt)
            .ToList();

        if (notes.Count == 0)
            return;

        foreach (var note in notes)
            state.Decisions.Add(new AgentDecision(AgentSteering.DecisionKey, note.Text, DateTime.UtcNow));

        state.PendingInstructions.Clear();
        await _store.SaveAsync(state, ct);
    }

    public Task<AgentTaskState> ContinueTaskAsync(string taskId, string instruction, AgentWorkspaceOptions options, CancellationToken ct = default) =>
        _commandOwner.ExecuteTaskAsync(taskId,
            ownerToken => ContinueTaskCoreAsync(taskId, instruction, options, ownerToken), ct);

    private async Task<AgentTaskState> ContinueTaskCoreAsync(string taskId, string instruction, AgentWorkspaceOptions options, CancellationToken ct)
    {
        var state = await _store.LoadAsync(taskId, ct)
            ?? throw new InvalidOperationException("Agent task was not found.");

        if (!string.IsNullOrWhiteSpace(state.ParentTaskId))
            throw new InvalidOperationException("This task is a sub-task; continue the parent instead.");
        if (state.Status == AgentTaskStatus.Running)
            throw new InvalidOperationException("This task is already running.");
        if (state.PendingToolAction is not null)
            throw new InvalidOperationException("A tool approval is pending; approve or reject it from the review queue instead of continuing.");

        var trimmedInstruction = instruction?.Trim() ?? string.Empty;
        if (trimmedInstruction.Length == 0)
            throw new InvalidOperationException("Enter an instruction, or choose Continue planned work.");

        return await ContinueLoadedTaskAsync(state, trimmedInstruction, AgentTaskTransitionKind.ContinueWithInstruction, ct);
    }

    public Task<AgentTaskState> ContinuePlannedTaskAsync(string taskId, AgentWorkspaceOptions options, CancellationToken ct = default) =>
        _commandOwner.ExecuteTaskAsync(taskId,
            ownerToken => ContinuePlannedTaskCoreAsync(taskId, options, ownerToken), ct);

    private async Task<AgentTaskState> ContinuePlannedTaskCoreAsync(string taskId, AgentWorkspaceOptions options, CancellationToken ct)
    {
        var state = await _store.LoadAsync(taskId, ct)
            ?? throw new InvalidOperationException("Agent task was not found.");

        if (!string.IsNullOrWhiteSpace(state.ParentTaskId))
            throw new InvalidOperationException("This task is a sub-task; continue the parent instead.");
        if (state.Status == AgentTaskStatus.Running)
            throw new InvalidOperationException("This task is already running.");
        if (state.PendingToolAction is not null)
            throw new InvalidOperationException("A tool approval is pending; approve or reject it from the review queue instead of continuing.");
        if (state.PendingSteps.Count == 0)
            throw new InvalidOperationException("This task has no remaining planned work. Enter an instruction for a follow-up, or finish the run.");

        return await ContinueLoadedTaskAsync(state, "Continue with the remaining planned work.", AgentTaskTransitionKind.ContinuePlannedWork, ct);
    }
}
