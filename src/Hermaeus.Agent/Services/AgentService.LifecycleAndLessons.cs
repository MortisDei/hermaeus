using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Hermaeus.Agent.Models;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;

namespace Hermaeus.Agent.Services;

public sealed partial class AgentService
{
    private async Task<AgentTaskState> ContinueLoadedTaskAsync(
        AgentTaskState state,
        string transcriptInstruction,
        AgentTaskTransitionKind transitionKind,
        CancellationToken ct)
    {
        var taskId = state.TaskId;

        await _store.AppendTranscriptEntryAsync(taskId, new AgentTranscriptEntry(
            state.StepCount, "user", null, $"continue: {transcriptInstruction}", DateTime.UtcNow, ModelId: state.ModelId), ct);

        // Reconcile child statuses first (r16 01-orchestration-hardening.md
        // 1.1) so a resumed orchestration parent advances the next PENDING
        // sub-task rather than re-running one that already finished outside
        // this loop.
        if (state.SubTaskPlan.Count > 0)
        {
            await ReconcileSubTaskPlanAsync(state, ct);
            state = await _store.LoadAsync(taskId, ct) ?? state;
        }

        state.Status = AgentTaskStatus.Running;
        state.ConsecutiveStepErrors = 0;
        state.StepBudgetExhausted = false;
        state.PlanApprovalPending = false;
        state.UserTransitions.Add(new AgentTaskTransition(transitionKind, DateTime.UtcNow,
            transitionKind == AgentTaskTransitionKind.ContinueWithInstruction ? transcriptInstruction : string.Empty));
        // Reopening the task settles whatever it was last asking; the
        // instruction just given is the answer.
        state.LastUserMessage = string.Empty;
        state.PendingOwnerInteractions.Clear();
        state.PendingOwnerInteractionTaskId = string.Empty;
        state.PendingOwnerInteractionId = string.Empty;
        await _store.SaveAsync(state, ct);
        await _store.AppendLogAsync(taskId, $"continued: {transcriptInstruction}", ct);
        return state;
    }

    public Task<AgentTaskState> FinishTaskAsync(string taskId, CancellationToken ct = default) =>
        _commandOwner.ExecuteTaskAsync(taskId,
            ownerToken => FinishTaskCoreAsync(taskId, ownerToken), ct);

    private async Task<AgentTaskState> FinishTaskCoreAsync(string taskId, CancellationToken ct)
    {
        var state = await _store.LoadAsync(taskId, ct)
            ?? throw new InvalidOperationException("Agent task was not found.");
        if (state.Status == AgentTaskStatus.Running)
            throw new InvalidOperationException("This task is still running. Stop it before finishing the run.");
        if (state.PendingToolAction is not null)
            throw new InvalidOperationException("A tool approval is pending. Approve, reject, or dismiss it before finishing the run.");
        if (!string.IsNullOrWhiteSpace(state.ParentTaskId))
            throw new InvalidOperationException("This task is a sub-task; finish the parent instead.");
        if (state.SubTaskPlan.Any(spec => spec.Status is AgentSubTaskStatus.Pending or AgentSubTaskStatus.Running))
            throw new InvalidOperationException(
                "This parent still has unfinished sub-tasks. Run or resolve every child before finishing the parent.");

        if (state.Status != AgentTaskStatus.Complete)
        {
            state.Status = AgentTaskStatus.Complete;
            state.StepBudgetExhausted = false;
            state.PlanApprovalPending = false;
            state.LastUserMessage = string.Empty;
            state.ActiveStep = "Run finished by user. Completed work remains available below.";
            state.Summary = string.IsNullOrWhiteSpace(state.Summary)
                ? state.ActiveStep
                : $"Run finished by user. {state.Summary}";
            state.Decisions.Add(new AgentDecision("Run finished", "The user accepted the current result and ended the run.", DateTime.UtcNow));
        }
        state.PendingOwnerInteractions.Clear();
        state.PendingOwnerInteractionTaskId = string.Empty;
        state.PendingOwnerInteractionId = string.Empty;
        state.UserTransitions.Add(new AgentTaskTransition(AgentTaskTransitionKind.FinishRun, DateTime.UtcNow));
        await _store.AppendTranscriptEntryAsync(taskId,
            new AgentTranscriptEntry(state.StepCount, "user", null, "finish: end run", DateTime.UtcNow, ModelId: state.ModelId), ct);
        await _store.AppendLogAsync(taskId, "run finished by user", ct);
        await _store.SaveAsync(state, ct);
        return state;
    }

    public Task<AgentTaskState> StopTaskAsync(string taskId, CancellationToken ct = default) =>
        _commandOwner.ExecuteTaskAsync(taskId,
            ownerToken => StopTaskCoreAsync(taskId, ownerToken), ct);

    private async Task<AgentTaskState> StopTaskCoreAsync(string taskId, CancellationToken ct)
    {
        var state = await _store.LoadAsync(taskId, ct)
            ?? throw new InvalidOperationException("Agent task was not found.");
        if (state.Status is AgentTaskStatus.Complete or AgentTaskStatus.Failed or AgentTaskStatus.Cancelled or AgentTaskStatus.Interrupted)
            return state;
        if (!string.IsNullOrWhiteSpace(state.ParentTaskId))
            throw new InvalidOperationException("This task is a sub-task; stop the parent run instead.");

        state.Status = AgentTaskStatus.Blocked;
        state.StepBudgetExhausted = false;
        state.PlanApprovalPending = false;
        state.LastUserMessage = string.Empty;
        state.ActiveStep = "Stopped by user. Completed work remains available below.";
        state.Summary = string.IsNullOrWhiteSpace(state.Summary)
            ? "Stopped by user. Completed work remains available below."
            : $"Stopped by user. Completed work remains available below. {state.Summary}";
        state.PendingOwnerInteractions.Clear();
        state.PendingOwnerInteractionTaskId = string.Empty;
        state.PendingOwnerInteractionId = string.Empty;
        state.Decisions.Add(new AgentDecision("Run stopped", "The user stopped active work after cancellation reached a safe boundary.", DateTime.UtcNow));
        state.UserTransitions.Add(new AgentTaskTransition(AgentTaskTransitionKind.StopRun, DateTime.UtcNow));
        await _store.AppendTranscriptEntryAsync(taskId,
            new AgentTranscriptEntry(state.StepCount, "user", null, "stop: active work cancelled", DateTime.UtcNow, ModelId: state.ModelId), ct);
        await _store.AppendLogAsync(taskId, "run stopped by user; completed work retained", ct);
        await _store.SaveAsync(state, ct);
        return state;
    }

    /// <summary>
    /// Deterministic, evidence-backed capture for the lesson store: a
    /// command's exit status, or a patch/edit/create tool's success or
    /// failure. Best-effort - a lesson-capture failure must never break the
    /// agent step or the approval flow. Approval-rejection evidence is
    /// recorded separately by <see cref="RecordApprovalRejectionLessonAsync"/>,
    /// stated evidence by <see cref="RecordStatedLessonsAsync"/>, and
    /// task-terminal evidence by <see cref="RecordTaskTerminalLessonAsync"/>.
    /// The signature identifies only the subject (command text, or
    /// tool+path); the outcome lives in <see cref="AgentLessonEvidence.Outcome"/>
    /// so that the store's contradiction/reinforcement logic actually has
    /// something to compare against instead of every outcome creating its
    /// own permanently-separate row.
    /// </summary>
    private async Task RecordLessonEvidenceForToolAsync(
        AgentTaskState state,
        AgentWorkspaceOptions options,
        string toolName,
        Dictionary<string, object?> arguments,
        string resultText,
        bool success,
        CancellationToken ct,
        int? exitCode = null,
        bool timedOut = false)
    {
        if (_lessons is null) return;
        try
        {
            var normalized = toolName.Trim().ToLowerInvariant();
            var scopeId = NormalizeWorkspaceScopeId(options.WorkspaceRoot);

            if (normalized == "run_command")
            {
                // A timeout says nothing about whether the command itself
                // works; capturing it as a failure would teach the wrong
                // lesson (docs/review/02-lessons-v2.md L3).
                if (timedOut) return;
                var command = AgentToolExecutor.Arg(arguments, "command").Trim();
                if (command.Length == 0) return;
                var ok = exitCode == 0;
                var errorToken = ok ? string.Empty : ExtractLessonErrorToken(resultText);
                var signature = $"command:{command.ToLowerInvariant()}";
                var claim = ok
                    ? $"'{command}' succeeds in this workspace."
                    : errorToken.Length == 0 || errorToken == "generic"
                        ? $"'{command}' fails in this workspace."
                        : $"'{command}' fails in this workspace with {errorToken}.";
                var guidance = ok
                    ? "Safe to re-run; a prior run in this task succeeded."
                    : "Read the command output before retrying; the same failure recurred.";
                await RecordEvidenceTrackingNewAsync(_lessons, state, new AgentLessonEvidence(
                    AgentLessonScope.Workspace, scopeId, AgentLessonKind.Command, signature, claim, guidance,
                    ok ? AgentLessonOutcome.Worked : AgentLessonOutcome.Failed, state.TaskId), ct);
            }
            else if (normalized is "draft_patch" or "apply_draft_patch" or "edit_file" or "create_file")
            {
                var path = AgentToolExecutor.Arg(arguments, "relative_path", "path").Trim();
                if (path.Length == 0) return;
                var signature = $"patch:{normalized}:{path.ToLowerInvariant()}";
                var claim = success
                    ? $"{normalized} on {path} applies cleanly."
                    : $"{normalized} on {path} keeps failing: {TruncateForLesson(resultText, 120)}";
                var guidance = success ? string.Empty : "Re-read the file before proposing another edit to this path.";
                await RecordEvidenceTrackingNewAsync(_lessons, state, new AgentLessonEvidence(
                    AgentLessonScope.Workspace, scopeId, AgentLessonKind.Patch, signature, claim, guidance,
                    success ? AgentLessonOutcome.Worked : AgentLessonOutcome.Failed, state.TaskId), ct);
            }
        }
        catch
        {
            // Lesson capture is best-effort; it must never break the agent step.
        }
    }

    private async Task RecordApprovalRejectionLessonAsync(AgentTaskState state, AgentWorkspaceOptions? options, string toolName, CancellationToken ct)
    {
        if (_lessons is null) return;
        try
        {
            var normalized = toolName.Trim().ToLowerInvariant();
            if (normalized.Length == 0) return;
            var scopeId = options is null ? string.Empty : NormalizeWorkspaceScopeId(options.WorkspaceRoot);
            var scope = string.IsNullOrEmpty(scopeId) ? AgentLessonScope.Global : AgentLessonScope.Workspace;
            var signature = $"approval:{normalized}";
            await RecordEvidenceTrackingNewAsync(_lessons, state, new AgentLessonEvidence(
                scope, scopeId, AgentLessonKind.Approval, signature,
                $"The user rejects {normalized} requests in this context.",
                "Avoid proposing this again without a materially different rationale.",
                AgentLessonOutcome.UserRejected, state.TaskId), ct);
        }
        catch
        {
            // Lesson capture is best-effort; it must never break the approval flow.
        }
    }

    /// <summary>
    /// Counter-evidence for a prior rejection lesson: approving a gated
    /// action on the same signature as an earlier rejection contradicts it,
    /// letting the store's normal contradiction/reinforcement logic weaken
    /// or eventually flip that lesson. Routine approvals must not spawn new
    /// "user approves X" rows on their own, so this only ever writes when a
    /// lesson with the signature already exists (see AgentLessonEvidence.CounterOnly).
    /// </summary>
    private async Task RecordApprovalApprovedCounterEvidenceAsync(AgentTaskState state, AgentWorkspaceOptions? options, string toolName, CancellationToken ct)
    {
        if (_lessons is null) return;
        try
        {
            var normalized = toolName.Trim().ToLowerInvariant();
            if (normalized.Length == 0) return;
            var scopeId = options is null ? string.Empty : NormalizeWorkspaceScopeId(options.WorkspaceRoot);
            var scope = string.IsNullOrEmpty(scopeId) ? AgentLessonScope.Global : AgentLessonScope.Workspace;
            var signature = $"approval:{normalized}";
            await RecordEvidenceTrackingNewAsync(_lessons, state, new AgentLessonEvidence(
                scope, scopeId, AgentLessonKind.Approval, signature,
                $"The user approves {normalized} requests in this context.",
                string.Empty,
                AgentLessonOutcome.Worked, state.TaskId, CounterOnly: true), ct);
        }
        catch
        {
            // Lesson capture is best-effort; it must never break the approval flow.
        }
    }

    /// <summary>
    /// The deterministic task-terminal capture deferred from r3
    /// (docs/review/archived/r3/README.md) and specified in
    /// docs/review/02-lessons-v2.md L4. Two signals, both goal-fingerprint
    /// keyed (no LLM): a Worked/Failed lesson on the goal itself, and - the
    /// compounding half of the loop - confirming every lesson that was
    /// actually injected into a task that completed successfully.
    /// </summary>
    private async Task RecordTaskTerminalLessonAsync(AgentTaskState state, AgentWorkspaceOptions options, CancellationToken ct)
    {
        if (_lessons is null) return;
        if (state.Status is not (AgentTaskStatus.Complete or AgentTaskStatus.Failed)) return;
        try
        {
            var scopeId = NormalizeWorkspaceScopeId(options.WorkspaceRoot);
            if (state.Status == AgentTaskStatus.Complete)
            {
                // An uneventful success teaches nothing; only worth a
                // lesson if the task actually recovered from trouble.
                if (TaskHadPriorFailure(state))
                {
                    var signature = $"task:{AgentLessonText.Fingerprint(state.Goal)}";
                    await RecordEvidenceTrackingNewAsync(_lessons, state, new AgentLessonEvidence(
                        AgentLessonScope.Workspace, scopeId, AgentLessonKind.Task, signature,
                        $"Goals like '{TruncateForLesson(state.Goal, 80)}' complete in this workspace.",
                        string.Empty, AgentLessonOutcome.Worked, state.TaskId), ct);
                }

                if (state.InjectedLessonIds.Count > 0)
                    await _lessons.ConfirmAsync(state.InjectedLessonIds, state.TaskId, ct);
            }
            else
            {
                var blocker = state.Decisions.LastOrDefault(d => d.Decision == "Task failed")?.Reason
                    ?? "no specific blocker was recorded.";
                var signature = $"task:{AgentLessonText.Fingerprint(state.Goal)}";
                await RecordEvidenceTrackingNewAsync(_lessons, state, new AgentLessonEvidence(
                    AgentLessonScope.Workspace, scopeId, AgentLessonKind.Task, signature,
                    $"Goals like '{TruncateForLesson(state.Goal, 80)}' have failed in this workspace: {blocker}",
                    "Check the blockers from the failed task before retrying this goal.",
                    AgentLessonOutcome.Failed, state.TaskId), ct);
            }
        }
        catch
        {
            // Lesson capture is best-effort; it must never break the agent step.
        }
    }

    /// <summary>
    /// Wraps every <see cref="ILessonStore.RecordEvidenceAsync"/> call so a
    /// genuinely new lesson (evidence count 1 right after the write - the
    /// store only ever assigns that on insert or on a full contradiction
    /// flip, never on reinforcement or a no-op counter) is tracked on the
    /// task for the "new lessons" review strip (r6 3.3).
    /// </summary>
    private static async Task<AgentLesson> RecordEvidenceTrackingNewAsync(
        ILessonStore lessons, AgentTaskState state, AgentLessonEvidence evidence, CancellationToken ct)
    {
        var lesson = await lessons.RecordEvidenceAsync(evidence, ct);
        if (lesson.EvidenceCount == 1 && !state.NewLessonIds.Contains(lesson.Id))
            state.NewLessonIds.Add(lesson.Id);
        return lesson;
    }

    private static bool TaskHadPriorFailure(AgentTaskState state) =>
        state.TotalStepErrors > 0
        || state.ToolResults.Any(t => string.Equals(t.Tool, "run_command", StringComparison.OrdinalIgnoreCase)
            && (t.TimedOut || (t.ExitCode.HasValue && t.ExitCode != 0)));

    private static readonly System.Text.RegularExpressions.Regex StatedLessonMarkerRegex = new(
        @"\[LESSON:\s*(.+?)\]",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(500));

    private static string? MatchedApprovalClaimToken(string claim) => AgentApprovalClaimTokens.FirstMatch(claim);

    /// <summary>
    /// The only model-authored lesson source: a [LESSON: ...] marker in the
    /// model's own thought/user message, captured at low starting
    /// confidence (see SqliteLessonStore.InitialConfidence) and labelled
    /// AgentLessonKind.Stated so it is never confused with the
    /// deterministic command/patch/approval evidence sources. Stripped from
    /// both fields afterward so raw marker syntax never reaches the user.
    /// </summary>
    private async Task RecordStatedLessonsAsync(AgentTaskState state, AgentWorkspaceOptions options, AgentPlannerResponse response, CancellationToken ct)
    {
        var thoughtMatches = StatedLessonMarkerRegex.Matches(response.ThoughtSummary ?? string.Empty);
        var messageMatches = StatedLessonMarkerRegex.Matches(response.UserMessage ?? string.Empty);
        if (thoughtMatches.Count == 0 && messageMatches.Count == 0)
            return;

        if (_lessons is not null)
        {
            try
            {
                var scopeId = NormalizeWorkspaceScopeId(options.WorkspaceRoot);
                foreach (System.Text.RegularExpressions.Match match in thoughtMatches.Concat(messageMatches))
                {
                    var claim = match.Groups[1].Value.Trim();
                    if (claim.Length == 0) continue;

                    var matchedToken = MatchedApprovalClaimToken(claim);
                    if (matchedToken is not null)
                    {
                        // Rejected outright, not stored at any confidence
                        // (r23 4.2): the safety gate never reads the lesson
                        // store, but a stored claim like this would still be
                        // persistent social engineering in every future
                        // context pack and the Lessons panel.
                        await _store.AppendTraceAsync(state.TaskId, new
                        {
                            task_id = state.TaskId,
                            type = "lesson_rejected",
                            claim,
                            matched_token = matchedToken,
                            logged_at = DateTime.UtcNow
                        }, ct);
                        continue;
                    }

                    var signature = "stated:" + Convert.ToHexString(
                        System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(claim.ToLowerInvariant())))[..16];
                    await RecordEvidenceTrackingNewAsync(_lessons, state, new AgentLessonEvidence(
                        AgentLessonScope.Workspace, scopeId, AgentLessonKind.Stated, signature,
                        claim, string.Empty, AgentLessonOutcome.Observation, state.TaskId), ct);
                }
            }
            catch
            {
                // Lesson capture is best-effort; it must never break the agent step.
            }
        }

        response.ThoughtSummary = StatedLessonMarkerRegex.Replace(response.ThoughtSummary ?? string.Empty, string.Empty).Trim();
        response.UserMessage = StatedLessonMarkerRegex.Replace(response.UserMessage ?? string.Empty, string.Empty).Trim();
    }

    private static readonly System.Text.RegularExpressions.Regex LessonErrorTokenRegex = new(
        @"\b([A-Z]{1,3}\d{3,5})\b",
        System.Text.RegularExpressions.RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(500));

    private static string ExtractLessonErrorToken(string text)
    {
        var match = LessonErrorTokenRegex.Match(text);
        return match.Success ? match.Value : "generic";
    }

    private static string TruncateForLesson(string text, int maxLength) =>
        text.Length <= maxLength ? text : text[..maxLength] + "...";

    private static string NormalizeWorkspaceScopeId(string workspaceRoot) =>
        string.IsNullOrWhiteSpace(workspaceRoot) ? string.Empty : Path.GetFullPath(workspaceRoot);

    /// <summary>
    /// After a run_command approval executes, remember the exact command
    /// string for the rest of this task so an identical repeat can
    /// auto-execute (see the RunStepAsync run_command branch). Scoped to the
    /// task only; nothing here ever widens to the whole template family.
    /// </summary>
    private static void RememberCommandApprovalIfApplicable(AgentTaskState state, AgentPendingToolAction pending)
    {
        if (!string.Equals(pending.ToolName, "run_command", StringComparison.OrdinalIgnoreCase))
            return;

        var command = AgentToolExecutor.Arg(pending.Arguments, "command").Trim();
        if (command.Length == 0) return;
        if (!state.RememberedCommandApprovals.Any(c => string.Equals(c, command, StringComparison.OrdinalIgnoreCase)))
            state.RememberedCommandApprovals.Add(command);
    }

    /// <summary>
    /// The planner schema when the selected model's provider can enforce one,
    /// null otherwise (r28 doc 05 5.2). A provider that cannot be listed right
    /// now is treated as one that cannot constrain: the step runs exactly as
    /// it did before r28, through the fallbacks that 5.3 keeps.
    /// </summary>
    private async Task<LlmOutputConstraint?> ResolvePlannerConstraintAsync(string modelId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(modelId))
            return null;

        try
        {
            var models = await _llm.GetModelsAsync(ct);
            var selected = models.FirstOrDefault(m => string.Equals(m.Id, modelId, StringComparison.OrdinalIgnoreCase));
            return selected?.SupportsOutputConstraints == true ? PlannerConstraint : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether this model comes from the OpenAI-compatible provider and that
    /// endpoint has not been declared as enforcing <c>response_format</c>
    /// (r28 doc 05 5.4). Read off the provider tag rather than by asking the
    /// provider anything: the Agent project knows nothing about OpenAI, and
    /// this is only ever used to pick which sentence to show a user.
    /// </summary>
    private async Task<bool> IsUndeclaredOpenAiEndpointAsync(string modelId, CancellationToken ct)
    {
        if (_settings is null || _settings.Settings.Llm.OpenAiSupportsStructuredOutputs)
            return false;

        try
        {
            var models = await _llm.GetModelsAsync(ct);
            var selected = models.FirstOrDefault(m => string.Equals(m.Id, modelId, StringComparison.OrdinalIgnoreCase));
            return selected is not null
                && selected.ProviderTag.Equals("openai", StringComparison.OrdinalIgnoreCase)
                && !selected.SupportsOutputConstraints;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    private static string BuildPrompt(AgentContextPack context)
    {
        var json = JsonSerializer.Serialize(context, AgentJson.Options);
        return $"Use this compact context pack for the next decision.\n\n{json}";
    }

    private async Task<List<LlmModel>> GetVisibleModelsAsync(CancellationToken ct)
    {
        try
        {
            return (await _llm.GetModelsAsync(ct))
                .Where(model => model.IsVisible && !string.IsNullOrWhiteSpace(model.Id))
                .GroupBy(model => model.Id, StringComparer.Ordinal)
                .Select(group => group.First())
                .Take(24)
                .ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return [];
        }
    }

    private static void PopulateModelContext(AgentContextPack context, AgentTaskState state, IReadOnlyList<LlmModel> visibleModels)
    {
        if (!string.IsNullOrWhiteSpace(state.ModelId))
        {
            context.ModelIdentity.Add(new AgentRetrievedItem(
                "task-model", state.ModelDisplayName, state.ModelId, 1.0, Locator: state.ModelId));
        }
        if (string.IsNullOrWhiteSpace(state.ParentTaskId) && state.SubTaskPlan.Count == 0)
        {
            foreach (var model in visibleModels)
                context.EligibleModels.Add(new AgentRetrievedItem(
                    "eligible-model", model.DisplayName, model.Id, 1.0, Locator: model.Id));
        }
    }

    private async Task<AgentStepResult> PauseForUnavailableModelAsync(AgentTaskState state, CancellationToken ct)
    {
        var label = string.IsNullOrWhiteSpace(state.ModelDisplayName) ? state.ModelId : state.ModelDisplayName;
        var message = $"Model '{label}' ({state.ModelId}) is not currently available. Start or restore that exact model, or explicitly review a model change before continuing; Hermaeus did not fall back.";
        state.Status = AgentTaskStatus.Blocked;
        state.ActiveStep = "Waiting for the task's selected model to become available.";
        state.LastUserMessage = message;
        state.Decisions.Add(new AgentDecision("Selected model unavailable", message, DateTime.UtcNow));
        SyncOwnOwnerInteraction(state);
        await _store.SaveAsync(state, ct);
        if (!string.IsNullOrWhiteSpace(state.ParentTaskId))
            await RefreshParentOwnerInteractionsAsync(state.ParentTaskId, ct);
        await _store.AppendLogAsync(state.TaskId, message, ct);
        await _store.AppendTraceAsync(state.TaskId, new
        {
            task_id = state.TaskId,
            @event = "task_model_unavailable",
            model_id = state.ModelId,
            logged_at = DateTime.UtcNow
        }, ct);
        var response = new AgentPlannerResponse
        {
            ThoughtSummary = "The persisted task model is unavailable; no fallback was attempted.",
            CurrentStep = state.ActiveStep,
            NextAction = new AgentNextAction { Type = AgentActionKind.AskUser },
            UserMessage = message
        };
        return new AgentStepResult(state, new AgentContextPack(), response, message);
    }
}
