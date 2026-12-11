using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Hermaeus.Agent.Models;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;

namespace Hermaeus.Agent.Services;

public sealed partial class AgentService
{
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
            ProposalId = pending.ProposalId,
            ProposalRevision = pending.ProposalRevision,
            SchemaVersion = pending.SchemaVersion,
            RequestedActionFingerprint = AgentApprovalFingerprint.ResolveRequestedAction(pending),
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

    /// <summary>
    /// One final ordinary model step on the parent once every sub-task is
    /// terminal (r15 01-subtask-orchestration.md 1.6): the model is expected
    /// to answer "final" with the consolidated report as user_message. A
    /// model call failure or an unparseable response falls back to a
    /// deterministic report built from the spec entries themselves - the
    /// sub-task work already happened, so a flaky synthesis step must not
    /// fail the whole run.
    /// </summary>
    private async Task<AgentStepResult> RunSynthesisAsync(AgentTaskState parent, AgentWorkspaceOptions options, bool budgetTruncated, CancellationToken ct, string operationId)
    {
        parent.ActiveStep = "All sub-tasks are finished. Respond with next_action.type=\"final\" and a consolidated report covering every sub-task's outcome as user_message.";
        await _store.SaveAsync(parent, ct);

        AgentStepResult? stepResult;
        try
        {
            stepResult = await RunStepOwnedAsync(parent.TaskId, options, ct, operationId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            stepResult = null;
        }

        var state = stepResult?.State ?? await _store.LoadAsync(parent.TaskId, ct) ?? parent;
        var synthesisSucceeded = stepResult is not null
            && state.Status == AgentTaskStatus.Complete
            && !string.IsNullOrWhiteSpace(stepResult.PlannerResponse.UserMessage);

        var report = synthesisSucceeded ? stepResult!.PlannerResponse.UserMessage : BuildFallbackSynthesisReport(state);
        var modelRoster = "## Models\n" + string.Join("\n", state.SubTaskPlan.Select(spec =>
            $"- {spec.Goal}: {DescribeSubTaskModel(spec)}"));
        report = modelRoster + "\n\n" + report;
        if (budgetTruncated && !report.Contains("budget", StringComparison.OrdinalIgnoreCase))
            report += "\n\nNote: this run was truncated by the orchestration step budget; some sub-tasks were skipped.";

        // r23 2.3: a child's own reservations are otherwise invisible once
        // synthesis folds its outcome into one line of ResultSummary; carry
        // them into the parent's report so the user still sees them.
        var childReservations = await CollectChildReservationsAsync(state.SubTaskPlan, ct);
        if (childReservations.Count > 0)
            report += "\n\n## Reservations\n" + string.Join("\n", childReservations.Select(r => $"- {r}"));

        state.Status = AgentTaskStatus.Complete;
        state.PendingToolAction = null;
        state.PendingOwnerInteractions.Clear();
        state.PendingOwnerInteractionTaskId = string.Empty;
        state.PendingOwnerInteractionId = string.Empty;
        state.Summary = report;
        await _store.SaveAsync(state, ct);
        await _store.AppendTranscriptEntryAsync(state.TaskId, new AgentTranscriptEntry(
            state.StepCount, "assistant", null, report, DateTime.UtcNow, ModelId: state.ModelId), ct);
        await WriteReportFileAsync(state, report, ct);

        if (!synthesisSucceeded)
        {
            // RunStepAsync's own terminal-lesson capture only fires when it
            // sees the task end Complete/Failed; a fallback that forces
            // Complete after the fact never went through that path.
            await RecordTaskTerminalLessonAsync(state, options, ct);
        }

        return stepResult is not null && synthesisSucceeded
            ? stepResult with { State = state }
            : new AgentStepResult(state, stepResult?.ContextPack ?? new AgentContextPack(), stepResult?.PlannerResponse ?? new AgentPlannerResponse { UserMessage = report }, report);
    }

    private async Task<List<string>> CollectChildReservationsAsync(IReadOnlyList<AgentSubTaskSpec> subTaskPlan, CancellationToken ct)
    {
        var reservations = new List<string>();
        foreach (var spec in subTaskPlan)
        {
            if (string.IsNullOrEmpty(spec.TaskId)) continue;
            var child = await _store.LoadAsync(spec.TaskId, ct);
            if (child is null) continue;
            foreach (var reservation in child.Reservations)
                reservations.Add($"{spec.Goal}: {reservation}");
        }
        return reservations;
    }

    private static string BuildFallbackSynthesisReport(AgentTaskState state)
    {
        var lines = new List<string>
        {
            $"Sub-task run for \"{state.Goal}\" finished. Synthesis could not be generated automatically; here is a summary of each sub-task:"
        };
        foreach (var spec in state.SubTaskPlan)
        {
            var summary = string.IsNullOrWhiteSpace(spec.ResultSummary) ? "no result recorded." : spec.ResultSummary;
            lines.Add($"- [{spec.Status}] ({spec.ProfileName}, {DescribeSubTaskModel(spec)}) {spec.Goal}: {summary}");
        }

        return string.Join("\n", lines);
    }

    private static string DescribeSubTaskModel(AgentSubTaskSpec spec) => string.IsNullOrWhiteSpace(spec.ResolvedModelId)
        ? "model not recorded (legacy task)"
        : $"{(string.IsNullOrWhiteSpace(spec.ModelDisplayName) ? spec.ResolvedModelId : spec.ModelDisplayName)} ({spec.ResolvedModelId})";

    private async Task WriteReportFileAsync(AgentTaskState state, string report, CancellationToken ct)
    {
        var dir = _store.GetTaskDirectory(state.TaskId);
        Directory.CreateDirectory(dir);
        await AtomicFileWriter.WriteAllTextAsync(Path.Combine(dir, "report.md"), report, ct);
    }

    public Task<IReadOnlyList<AgentTaskListItem>> LoadRecentTasksAsync(CancellationToken ct = default) =>
        _store.ListRecentAsync(25, ct);

    public Task DeleteTaskAsync(string taskId, CancellationToken ct = default) =>
        _commandOwner.ExecuteTaskAsync(taskId, ownerToken => _store.DeleteAsync(taskId, ownerToken), ct);

    public Task<string> UpdatePendingPlanModelsAsync(
        string taskId,
        string expectedFingerprint,
        IReadOnlyDictionary<int, string> modelIds,
        CancellationToken ct = default) =>
        _commandOwner.ExecuteTaskAsync(taskId,
            ownerToken => UpdatePendingPlanModelsCoreAsync(taskId, expectedFingerprint, modelIds, ownerToken), ct);

    private async Task<string> UpdatePendingPlanModelsCoreAsync(
        string taskId,
        string expectedFingerprint,
        IReadOnlyDictionary<int, string> modelIds,
        CancellationToken ct)
    {
        var state = await _store.LoadAsync(taskId, ct)
            ?? throw new InvalidOperationException("Agent task was not found.");
        var pending = state.PendingToolAction;
        if (pending is null || !pending.ToolName.Equals("plan_subtasks", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("This task has no pending sub-task plan to edit.");
        if (!string.Equals(AgentApprovalFingerprint.Resolve(pending), expectedFingerprint, StringComparison.Ordinal))
            throw new InvalidOperationException("The pending sub-task plan changed since it was displayed. Review it again.");
        if (!pending.IsPrepared)
            throw new InvalidOperationException("The pending sub-task plan predates the prepared proposal contract and must be proposed again.");

        var raw = pending.Arguments.TryGetValue("subtasks", out var rawSubtasks)
            ? rawSubtasks
            : null;
        if (raw is not JsonElement { ValueKind: JsonValueKind.Array } array)
            throw new InvalidOperationException("The pending sub-task plan has no editable sub-task list.");

        var nodes = System.Text.Json.Nodes.JsonNode.Parse(array.GetRawText())?.AsArray()
            ?? throw new InvalidOperationException("The pending sub-task plan could not be read.");
        foreach (var selection in modelIds)
        {
            if (selection.Key < 0 || selection.Key >= nodes.Count)
                throw new InvalidOperationException($"Sub-task model selection index {selection.Key} is outside the pending plan.");
            if (nodes[selection.Key] is not System.Text.Json.Nodes.JsonObject node)
                throw new InvalidOperationException($"Sub-task {selection.Key + 1} is not an editable object.");
            if (string.IsNullOrWhiteSpace(selection.Value))
                node.Remove("model_id");
            else
                node["model_id"] = selection.Value.Trim();
        }

        var arguments = AgentMutationPreparation.CloneArguments(pending.Arguments);
        arguments["subtasks"] = JsonSerializer.SerializeToElement(nodes);
        if (!TryParsePlanSubtasks(arguments, out var specs, out var parseError))
            throw new InvalidOperationException(parseError);

        var visibleModels = await GetVisibleModelsAsync(ct);
        var unavailable = specs.Select(s => s.ModelId).FirstOrDefault(modelId =>
            !string.IsNullOrWhiteSpace(modelId)
            && AgentModelIdentityResolver.Resolve(visibleModels, modelId) is null);
        if (unavailable is not null)
            throw new InvalidOperationException($"The selected sub-task model '{unavailable}' is not visible and available.");

        foreach (var selection in modelIds.Where(item => !string.IsNullOrWhiteSpace(item.Value)))
        {
            var model = AgentModelIdentityResolver.Resolve(visibleModels, selection.Value);
            if (model is null)
                throw new InvalidOperationException($"The selected sub-task model '{selection.Value}' is not visible and available.");
            if (nodes[selection.Key] is System.Text.Json.Nodes.JsonObject node)
                node["model_id"] = model.Id;
        }
        arguments["subtasks"] = JsonSerializer.SerializeToElement(nodes);

        var root = state.WorkspaceRoot.Length > 0
            ? AgentWorkspaceTools.ResolveWorkspaceRoot(state.WorkspaceRoot)
            : pending.WorkspaceRoot;
        WorkspacePolicy? policy = null;
        if (_manifests is not null)
            policy = (await _manifests.LoadAsync(root, ct))?.Policy;
        var updated = BuildPreparedPlanPending(arguments, new AgentWorkspaceOptions(root), policy);
        updated.ProposalId = pending.ProposalId;
        updated.ProposalRevision = pending.ProposalRevision + 1;
        updated.Fingerprint = AgentApprovalFingerprint.Compute(updated);
        state.PendingToolAction = updated;
        await _store.SaveAsync(state, ct);
        return AgentApprovalFingerprint.Resolve(updated);
    }

    public Task<AgentTaskState> ChangeTaskModelAsync(string taskId, string modelId, CancellationToken ct = default) =>
        _commandOwner.ExecuteTaskAsync(taskId,
            ownerToken => ChangeTaskModelCoreAsync(taskId, modelId, ownerToken), ct);

    private async Task<AgentTaskState> ChangeTaskModelCoreAsync(string taskId, string modelId, CancellationToken ct)
    {
        var state = await _store.LoadAsync(taskId, ct) ?? throw new InvalidOperationException("Agent task was not found.");
        if (state.Status == AgentTaskStatus.Running)
            throw new InvalidOperationException("Stop or pause the task before changing its model.");
        if (state.PendingToolAction is not null)
            throw new InvalidOperationException("Review the pending action before changing this task's model.");
        var model = AgentModelIdentityResolver.Resolve(await GetVisibleModelsAsync(ct), modelId);
        if (model is null)
            throw new InvalidOperationException($"Model '{modelId}' is not currently visible and available.");

        var previous = state.ModelId;
        state.ModelId = model.Id;
        state.ModelDisplayName = model.DisplayName;
        if (state.Status == AgentTaskStatus.Blocked
            && state.Decisions.LastOrDefault()?.Decision == "Selected model unavailable")
        {
            state.Status = AgentTaskStatus.WaitingForUser;
            state.ActiveStep = "Task model changed. Continue when ready.";
            state.LastUserMessage = "The task model changed. Review the task and continue when ready.";
        }
        var note = $"User changed task model from '{previous}' to '{model.Id}'.";
        state.Decisions.Add(new AgentDecision("Task model changed", note, DateTime.UtcNow));
        await _store.AppendTranscriptEntryAsync(taskId,
            new AgentTranscriptEntry(state.StepCount, "user", null, note, DateTime.UtcNow, ModelId: model.Id), ct);
        await _store.AppendLogAsync(taskId, note, ct);
        await _store.SaveAsync(state, ct);
        return state;
    }

    public async Task<AgentApprovalResult> AppendApprovalAsync(string taskId, string action, bool approved, string expectedFingerprint, AgentWorkspaceOptions? options = null, CancellationToken ct = default)
    {
        var operationId = OperationCorrelation.NewId();
        return await _commandOwner.ExecuteTaskAsync(taskId,
            ownerToken => AppendApprovalCoreAsync(taskId, action, approved, block: false,
                expectedFingerprint: expectedFingerprint, options: options, ct: ownerToken, operationId: operationId), ct);
    }

    public async Task<AgentApprovalResult> BlockPendingActionAsync(string taskId, string action, string expectedFingerprint, AgentWorkspaceOptions? options = null, CancellationToken ct = default)
    {
        var operationId = OperationCorrelation.NewId();
        return await _commandOwner.ExecuteTaskAsync(taskId,
            ownerToken => AppendApprovalCoreAsync(taskId, action, approved: false, block: true,
                expectedFingerprint: expectedFingerprint, options: options, ct: ownerToken, operationId: operationId), ct);
    }

    private async Task<AgentApprovalResult> AppendApprovalCoreAsync(
        string taskId,
        string action,
        bool approved,
        bool block,
        string expectedFingerprint,
        AgentWorkspaceOptions? options,
        CancellationToken ct,
        string operationId)
    {
        var state = await _store.LoadAsync(taskId, ct)
            ?? throw new InvalidOperationException("Agent task was not found.");
        var firstNewToolResult = state.ToolResults.Count;

        if (state.PendingOwnerInteractionTaskId.Length > 0
            && TryGetPendingOwnerInteraction(state, out var routedInteraction)
            && routedInteraction.IsApproval)
        {
            var routedFingerprint = AgentApprovalFingerprint.Resolve(routedInteraction.PendingToolAction);
            if (!string.Equals(routedFingerprint, expectedFingerprint, StringComparison.Ordinal))
                return new AgentApprovalResult(false, "The sub-task approval changed since it was displayed. Review it again.");

            var child = await _store.LoadAsync(routedInteraction.SourceTaskId, ct);
            if (child?.PendingToolAction is not { } childPending
                || !string.Equals(AgentApprovalFingerprint.Resolve(childPending), routedFingerprint, StringComparison.Ordinal)
                || childPending.ProposalRevision != routedInteraction.ProposalRevision
                || !string.Equals(childPending.ProposalId, routedInteraction.ProposalId, StringComparison.Ordinal))
                return new AgentApprovalResult(false, "The sub-task approval changed since it was displayed. Review it again.");

            var routedResult = block
                ? await BlockPendingActionAsync(
                    routedInteraction.SourceTaskId,
                    action,
                    routedFingerprint,
                    options,
                    ct)
                : await AppendApprovalAsync(
                    routedInteraction.SourceTaskId,
                    action,
                    approved,
                    routedFingerprint,
                    options,
                    ct);
            await RefreshParentOwnerInteractionsAsync(state.TaskId, ct);
            return routedResult;
        }

        // A task with nothing pending has no decision to record (r26 01 1.2).
        // Before this, an approval here appended a history record and set the
        // status to Running, which un-completed a finished task and let the
        // caller restart the agent loop on it. Nothing is written and the task
        // is left exactly as it was found. This sits before the fingerprint
        // block deliberately: that block treats a null pending action as a
        // legitimate no-op, and it is a caller error instead.
        if (state.PendingToolAction is null)
            return new AgentApprovalResult(false, "This task has no action waiting for a decision.");

        // Binds the approval to the pending action as it exists right now,
        // not as it was when the UI rendered it (r23 4.1). A concurrent step,
        // a crash-restore race, or a tampered task_state.json could otherwise
        // let the user approve one thing and execute another. A pre-r23
        // pending action has no stored Fingerprint; recompute it from
        // ToolName/Arguments so old tasks keep working without a migration -
        // the UI does the same recompute when it renders a legacy task.
        var pendingAtStart = state.PendingToolAction;
        var actualFingerprint = AgentApprovalFingerprint.Resolve(pendingAtStart);
        var fingerprintMismatch = pendingAtStart is not null
            && !string.Equals(actualFingerprint, expectedFingerprint, StringComparison.Ordinal);
        if (fingerprintMismatch)
        {
            await _store.AppendTraceAsync(taskId, new
            {
                task_id = taskId,
                type = "approval_fingerprint_mismatch",
                tool = pendingAtStart!.ToolName,
                expected_fingerprint = expectedFingerprint,
                actual_fingerprint = actualFingerprint,
                approved,
                logged_at = DateTime.UtcNow
            }, ct);
        }

        if (approved && fingerprintMismatch)
        {
            // Refuse execution: the pending action stays pending and the task
            // stays waiting_for_review. Rejections do not need this refusal
            // (rejecting the wrong thing executes nothing) - only the trace
            // event above, already written.
            state.ToolResults.Add(BuildApprovalToolResult(pendingAtStart!.ToolName, approved: true, fingerprintBlocked: true));
            await _store.SaveAsync(state, ct);
            await RecordExperiencesAsync(state, options ?? new AgentWorkspaceOptions(state.WorkspaceRoot), firstNewToolResult, ct);
            await _store.AppendLogAsync(taskId, $"approval refused: pending action changed since it was displayed ({pendingAtStart.ToolName})", ct);
            return new AgentApprovalResult(false, "The pending action changed since it was displayed. Review it again.");
        }

        state.ApprovalHistory.Add(new AgentApprovalRecord(action, approved, DateTime.UtcNow));
        state.ToolResults.Add(BuildApprovalToolResult(state.PendingToolAction!.ToolName, approved, fingerprintBlocked: false));
        if (approved)
            MarkDraftPatchApproved(state, state.PendingToolAction);
        AgentApprovalResult? executionOutcome = null;
        if (approved && state.PendingToolAction is not null && string.Equals(state.PendingToolAction.ToolName, "plan_subtasks", StringComparison.OrdinalIgnoreCase))
        {
            var planPending = state.PendingToolAction;
            var planError = await ValidatePreparedPlanAsync(state, planPending, options, ct);
            if (planError is not null)
            {
                state.Status = AgentTaskStatus.Blocked;
                state.PendingToolAction = null;
                state.PlanApprovalPending = false;
                state.LastUserMessage = planError;
                state.ActiveStep = "Blocked: the approved sub-task plan is no longer valid.";
                state.ToolResults.Add(BuildMutationRefusalResult(planPending, planError));
                executionOutcome = new AgentApprovalResult(false, planError)
                {
                    Outcome = AgentMutationOutcome.Conflict
                };
            }
            else
            {
                await ApplyPlanSubtasksApprovalAsync(state, state.PendingToolAction, options, ct);
                executionOutcome = new AgentApprovalResult(
                    state.SubTaskPlan.Count > 0,
                    state.SubTaskPlan.Count > 0 ? string.Empty : "The proposed sub-task plan was not applied.")
                {
                    Outcome = state.SubTaskPlan.Count > 0 ? AgentMutationOutcome.Applied : AgentMutationOutcome.Blocked
                };
            }
        }
        else if (approved && state.PendingToolAction is not null)
        {
            var effectiveOptions = state.WorkspaceRoot is { Length: > 0 }
                ? options is not null ? options with { WorkspaceRoot = state.WorkspaceRoot } : new AgentWorkspaceOptions(state.WorkspaceRoot)
                : options ?? throw new InvalidOperationException("Workspace options are required to execute the pending action.");
            if (_manifests is not null)
            {
                var manifest = await _manifests.LoadAsync(effectiveOptions.WorkspaceRoot, ct);
                effectiveOptions = effectiveOptions with { Policy = manifest?.Policy };
            }
            executionOutcome = IsPreparedMutationTool(state.PendingToolAction.ToolName)
                ? await ExecutePreparedMutationAsync(state, state.PendingToolAction, effectiveOptions, operationId, ct)
                : await ExecuteApprovedNonMutationAsync(state, state.PendingToolAction, effectiveOptions, operationId, ct);
        }
        else if (block)
        {
            var blocked = state.PendingToolAction!;
            MarkDraftPatchBlocked(state, blocked, "Blocked during review.", approved: false);
            state.Status = AgentTaskStatus.Blocked;
            state.ActiveStep = "The pending action was blocked. Provide an instruction to continue.";
            state.LastUserMessage = "The pending action was blocked. Provide an instruction to continue.";
            state.PendingToolAction = null;
        }
        else
        {
            // Rejection: the guard above guarantees there is a pending action
            // here, so this branch is only ever the rejected case.
            var rejected = state.PendingToolAction!;
            await RecordApprovalRejectionLessonAsync(state, options, rejected.ToolName, ct);
            MarkDraftPatchRejected(state, rejected);
            state.Status = AgentTaskStatus.WaitingForUser;
            state.PendingToolAction = null;
        }
        if (FindLatestPreparedDraftPatch(state) is { } updatedPatch)
            state.Summary = BuildAuthoritativeDraftPatchNarrative(updatedPatch);
        SyncOwnOwnerInteraction(state);
        await _store.SaveAsync(state, ct);
        if (!string.IsNullOrWhiteSpace(state.ParentTaskId))
            await RefreshParentOwnerInteractionsAsync(state.ParentTaskId, ct);
        await RecordExperiencesAsync(state, options ?? new AgentWorkspaceOptions(state.WorkspaceRoot), firstNewToolResult, ct);
        await _store.AppendLogAsync(taskId, $"approval recorded: {action} approved={approved}", ct);
        _logs?.Add(new RuntimeLogEntry(
            DateTime.UtcNow,
            RuntimeLogLevel.Info,
            RuntimeLogCategory.Agent,
            $"Agent approval recorded: task={taskId}, action={action}, approved={approved}.",
            operationId));
        return executionOutcome ?? new AgentApprovalResult(true, block ? "The pending action was blocked." : string.Empty)
        {
            Outcome = approved ? AgentMutationOutcome.Applied : AgentMutationOutcome.Blocked
        };
    }

    private async Task<AgentApprovalResult> ExecuteApprovedNonMutationAsync(
        AgentTaskState state,
        AgentPendingToolAction pending,
        AgentWorkspaceOptions options,
        string operationId,
        CancellationToken ct)
    {
        AgentToolResult result;
        try
        {
            result = await _toolExecutor.ExecuteAsync(pending.ToolName, pending.Arguments, options, ct, operationId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await RecordLessonEvidenceForToolAsync(state, options, pending.ToolName, pending.Arguments, ex.Message, success: false, ct);
            throw;
        }

        state.ToolResults.Add(result);
        if (result.NormalizedOutcome.Outcome == NormalizedOutcome.Cancelled && ct.IsCancellationRequested)
        {
            state.Status = AgentTaskStatus.WaitingForUser;
            await _store.AppendTranscriptEntryAsync(state.TaskId,
                AgentTranscriptCompactor.FromToolResult(state.StepCount, result, DateTime.UtcNow) with { ModelId = state.ModelId }, CancellationToken.None);
            await _store.SaveAsync(state, CancellationToken.None);
            await RecordExperiencesAsync(state, options, state.ToolResults.Count - 1, CancellationToken.None);
            ct.ThrowIfCancellationRequested();
        }

        await RecordLessonEvidenceForToolAsync(state, options, pending.ToolName, pending.Arguments,
            result.ResultSummary, IsSuccessfulOutcome(result), ct, result.ExitCode, result.TimedOut);
        await RecordApprovalApprovedCounterEvidenceAsync(state, options, pending.ToolName, ct);
        await _store.AppendTranscriptEntryAsync(state.TaskId,
            AgentTranscriptCompactor.FromToolResult(state.StepCount, result, DateTime.UtcNow) with { ModelId = state.ModelId }, ct);

        state.PendingToolAction = null;
        state.Status = AgentTaskStatus.Running;
        var outcome = result.NormalizedOutcome.Outcome == NormalizedOutcome.Succeeded
            ? AgentMutationOutcome.Applied
            : MapMutationOutcome(result.NormalizedOutcome.Outcome);
        return new AgentApprovalResult(outcome == AgentMutationOutcome.Applied,
            outcome == AgentMutationOutcome.Applied ? string.Empty : result.ResultSummary)
        {
            Outcome = outcome
        };
    }
}
