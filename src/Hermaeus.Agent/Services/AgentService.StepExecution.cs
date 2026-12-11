using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Hermaeus.Agent.Models;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;

namespace Hermaeus.Agent.Services;

public sealed partial class AgentService
{
    private async Task<AgentStepResult> RunStepCoreAsync(
        string taskId,
        AgentWorkspaceOptions options,
        CancellationToken ct,
        string operationId)
    {
        var state = await _store.LoadAsync(taskId, ct)
            ?? throw new InvalidOperationException("Agent task was not found.");
        if (state.WorkspaceRoot is { Length: > 0 })
            options = options with { WorkspaceRoot = state.WorkspaceRoot };
        var firstNewToolResult = state.ToolResults.Count;
        if (state.Status is AgentTaskStatus.Complete or AgentTaskStatus.Failed or AgentTaskStatus.Cancelled or AgentTaskStatus.Interrupted)
            throw new InvalidOperationException("Agent task is already finished.");
        if (state.SubTaskPlan.Any(s => s.Status is AgentSubTaskStatus.Pending or AgentSubTaskStatus.Running))
        {
            // A parent with an approved, unfinished SubTaskPlan never runs a
            // bare parent model step (r15 01-subtask-orchestration.md 1.4);
            // that would let the parent answer "final" with children unrun,
            // or re-propose plan_subtasks and silently discard the in-flight
            // plan (r16 01-orchestration-hardening.md 1.2). Callers must go
            // through RunAsync, which routes to RunOrchestrationAsync
            // instead. RunSynthesisAsync's own direct RunStepAsync call is
            // unaffected: it only runs once every spec is terminal.
            throw new InvalidOperationException(
                "This task has an unfinished sub-task plan; call RunAsync to advance orchestration instead of stepping the parent directly.");
        }

        var modelWasFrozen = !string.IsNullOrWhiteSpace(state.ModelId);
        var visibleModels = await GetVisibleModelsAsync(ct);
        var requestedModelId = modelWasFrozen ? state.ModelId : options.ModelId.Trim();
        var selectedModel = AgentModelIdentityResolver.Resolve(visibleModels, requestedModelId);
        if (selectedModel is null)
        {
            if (modelWasFrozen || requestedModelId.Length == 0)
                return await PauseForUnavailableModelAsync(state, ct);

            // Preserve the explicit caller-selected model path for providers
            // whose inventory endpoint does not enumerate every directly
            // addressable model. This is not a fallback: no other model is
            // guessed, and a frozen task still requires a visible exact or
            // unambiguous legacy reference before it can resume.
            state.ModelId = requestedModelId;
            state.ModelDisplayName = requestedModelId;
        }
        else
        {
            // Stable inventory identity is authoritative after the compatibility
            // resolver has accepted a legacy display label.
            state.ModelId = selectedModel.Id;
            state.ModelDisplayName = selectedModel.DisplayName;
        }

        state.Status = AgentTaskStatus.Running;
        await _store.SaveAsync(state, ct);

        // r29 doc 03 3.3: fold anything the user said mid-run into the task's
        // own record before building context, so the model sees it on this
        // call. Consumed exactly once, even if this step then fails.
        await DrainPendingInstructionsAsync(state, ct);

        var context = await _contextBuilder.BuildAsync(state, options, ct);
        PopulateModelContext(context, state, visibleModels);
        // Tracked across the whole task so a successful completion can
        // confirm (bump evidence on) every lesson that actually informed
        // it, not just the ones from the final step.
        foreach (var lesson in context.Lessons)
        {
            if (lesson.Locator is { Length: > 0 } id && !state.InjectedLessonIds.Contains(id))
                state.InjectedLessonIds.Add(id);
        }
        var prompt = BuildPrompt(context);
        var modelId = state.ModelId;
        // r28 doc 05 5.2: the text protocol is what runs when the provider
        // returns no native tool calls, and it is the only path to an MCP tool
        // for any provider. Constraining it costs nothing where the provider
        // cannot enforce it (null, so the request is exactly what it was
        // before) and removes a whole class of stall where it can.
        var plannerConstraint = await ResolvePlannerConstraintAsync(modelId, ct);
        state.PlannerConstrained = plannerConstraint is not null;
        // Only for the parse-failure message: an OpenAI-compatible endpoint
        // that has not declared it enforces response_format is the one case
        // where the fix is a setting rather than a different model.
        var constraintIsOneCheckboxAway = plannerConstraint is null && await IsUndeclaredOpenAiEndpointAsync(modelId, ct);
        var raw = new StringBuilder();
        IReadOnlyList<LlmToolCallRequest>? nativeToolCalls = null;
        // r29 doc 03 3.4: only the planner inference is cancellable by a steer.
        // Everything below this block, tool execution included, keeps using ct.
        using var plannerCts = CreateSteerInterrupt(taskId, ct);
        try
        {
            await foreach (var evt in _llm.StreamChatAsync(
                modelId,
                [new ChatMessage("user", prompt)],
                new LlmChatOptions { SystemPrompt = AgentSystemPrompt, Temperature = 0.2, Tools = FixedToolDefinitions, OutputConstraint = plannerConstraint },
                plannerCts.Token))
            {
                if (!string.IsNullOrEmpty(evt.ContentDelta))
                    raw.Append(evt.ContentDelta);
                if (evt.ToolCalls is { Count: > 0 })
                    nativeToolCalls = evt.ToolCalls;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // A steer fired, not the caller. Absorb it: discard the partial
            // response, note the interruption, and hand back a result that lets
            // RunAsync's loop continue. The next iteration drains the
            // instruction and the model sees it on the very next call.
            //
            // The caller's own cancellation (Stop) is NOT this case; it still
            // propagates, unchanged, through the filter above.
            return await BuildSteerInterruptedStepAsync(state, context, options, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The model call itself failed (provider unreachable, etc.), not
            // just an unparseable reply; state was already saved as Running
            // above, so this exception path must not leave it there.
            state.Status = AgentTaskStatus.WaitingForUser;
            await _store.SaveAsync(state, ct);
            throw;
        }
        finally
        {
            ReleaseSteerInterrupt(taskId);
        }

        // A model/provider that supports native tool calling ends the
        // response in structured tool_calls instead of prose; only then do
        // we skip the "return JSON matching this schema" text protocol.
        // Anything else (no tool calls, or a provider/model that ignores the
        // declared tools) falls straight back to parsing raw as JSON exactly
        // as before, so non-tool-calling local models keep working unchanged.
        AgentPlannerResponse response;
        var parseFailed = false;
        try
        {
            response = nativeToolCalls is { Count: > 0 }
                ? BuildResponseFromToolCall(nativeToolCalls, raw.ToString())
                : ParseResponse(raw.ToString());
            state.ConsecutiveStepErrors = 0;
        }
        catch (JsonException)
        {
            parseFailed = true;
            state.ConsecutiveStepErrors++;
            state.TotalStepErrors++;
            response = new AgentPlannerResponse
            {
                ThoughtSummary = DescribeParseFailure(raw.ToString(), state.PlannerConstrained, constraintIsOneCheckboxAway),
                CurrentStep = state.ActiveStep,
                NextAction = new AgentNextAction
                {
                    Type = AgentActionKind.AskUser,
                    RequiresApproval = false,
                    RiskLevel = AgentRiskLevel.None
                },
                UserMessage = "The agent could not parse the model's response."
            };

            // r25 follow-up: the raw response was discarded here, so a parse
            // failure was undiagnosable after the fact. The transcript records the
            // summary, not the model's actual output, and the runtime log recorded
            // only that it happened. Trace a bounded excerpt of both ends: a
            // truncation shows up as a response that stops mid-structure, which is
            // invisible from the summary alone.
            var rawText = raw.ToString();
            await _store.AppendTraceAsync(state.TaskId, new
            {
                task_id = state.TaskId,
                step = state.StepCount,
                @event = "parse_failed",
                diagnosis = response.ThoughtSummary,
                planner_constrained = state.PlannerConstrained,
                raw_length = rawText.Length,
                raw_head = Excerpt(rawText, fromStart: true),
                raw_tail = Excerpt(rawText, fromStart: false),
                logged_at = DateTime.UtcNow
            }, ct);
        }
        ApplyResponse(state, response);
        await RecordStatedLessonsAsync(state, options, response, ct);
        var nextTool = response.NextAction.ToolName ?? string.Empty;
        AgentToolResult? executedToolResult = null;
        AgentToolResult? attemptedToolResult = null;
        AgentToolResult? preparedToolResult = null;
        var stoppedForNonProgress = false;
        if (response.NextAction.Type == AgentActionKind.Tool)
        {
            var manifest = _manifests is null ? null : await _manifests.LoadAsync(options.WorkspaceRoot, ct);
            // Carries the workspace policy (r23 3.1) and a per-task read
            // budget seeded from persisted state into every tool call this
            // step makes - both the Allowed-tool direct-execute path below
            // and, via AppendApprovalAsync, the later approved-write path.
            var toolOptions = options with
            {
                Policy = manifest?.Policy,
                ReadBudget = new AgentReadBudget { MaxReads = manifest?.Policy?.MaxFileReadsPerTask ?? 0, UsedReads = state.FileReadCount }
            };

            AgentToolPolicyDecision decision;
            AgentMutationPreparationResult? preparation = null;
            AgentPendingToolAction? preparedPlan = null;
            AgentDraftPatch? preparedDraftPatch = null;
            if (string.Equals(nextTool, "plan_subtasks", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(state.ParentTaskId))
            {
                // Depth limit enforced in code, not prompt text (r15
                // 01-subtask-orchestration.md 1.2 step 2): a sub-task can
                // never itself propose sub-tasks, regardless of what the
                // model set in requires_approval. This check runs before the
                // gate call and takes precedence over it.
                decision = new AgentToolPolicyDecision(AgentToolDisposition.Blocked, AgentRiskLevel.High, "Sub-tasks cannot create sub-tasks (depth limit 1).");
            }
            else if (string.Equals(nextTool, "plan_subtasks", StringComparison.OrdinalIgnoreCase) && state.SubTaskPlan.Count > 0)
            {
                // Defense in depth alongside RunStepAsync's own guard above
                // (r16 01-orchestration-hardening.md 1.3): the one path that
                // still reaches this gate with a non-empty SubTaskPlan is the
                // synthesis step itself (every spec terminal by then), and a
                // model that proposes plan_subtasks there must not be allowed
                // to replace the plan it was just asked to summarize.
                decision = new AgentToolPolicyDecision(AgentToolDisposition.Blocked, AgentRiskLevel.High, "This task already has a sub-task plan.");
            }
            else if (string.Equals(nextTool, "run_command", StringComparison.OrdinalIgnoreCase))
            {
                preparation = await AgentMutationPreparation.PrepareAsync(
                    nextTool, response.NextAction.Arguments, options, manifest?.Policy, _workspaceTools, ct);
                if (!preparation.IsValid)
                {
                    decision = new AgentToolPolicyDecision(
                        AgentToolDisposition.Blocked,
                        AgentRiskLevel.High,
                        $"mutation proposal refused before review: {preparation.Error}");
                }
                else
                {
                    response.NextAction.Arguments = preparation.Pending!.Arguments;
                    var requestedCommand = (string)preparation.Pending.Arguments["command"]!;
                    decision = _safetyGate.EvaluateCommand(requestedCommand, manifest?.AllowedCommands ?? []);
                    if (decision.Disposition == AgentToolDisposition.RequiresApproval
                        && state.RememberedCommandApprovals.Any(c => string.Equals(c, requestedCommand.Trim(), StringComparison.OrdinalIgnoreCase)))
                    {
                        // Same exact command string was approved earlier in this
                        // task; skip asking again. A different command, even in
                        // the same template family, still requires a fresh
                        // approval - this never widens to "the family is now
                        // trusted".
                        decision = decision with { Disposition = AgentToolDisposition.Allowed, Reason = "Command was already approved once in this task." };
                    }
                }
            }
            else if (string.Equals(nextTool, "draft_patch", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryNormalizeDraftPatchArguments(response.NextAction.Arguments, out var draftArguments, out var rationale, out var draftError))
                {
                    decision = new AgentToolPolicyDecision(
                        AgentToolDisposition.Blocked,
                        AgentRiskLevel.High,
                        $"mutation proposal refused before review: {draftError}");
                }
                else
                {
                    preparation = await AgentMutationPreparation.PrepareAsync(
                        nextTool, draftArguments, options, manifest?.Policy, _workspaceTools, ct);
                    decision = preparation.IsValid
                        ? _safetyGate.Evaluate(nextTool)
                        : new AgentToolPolicyDecision(
                            AgentToolDisposition.Blocked,
                            AgentRiskLevel.High,
                            $"mutation proposal refused before review: {preparation.Error}");
                    if (preparation.IsValid)
                    {
                        response.NextAction.Arguments = preparation.Pending!.Arguments;
                        preparedDraftPatch = BuildPreparedDraftPatch(preparation.Pending, rationale);
                    }
                }
            }
            else if (nextTool is "edit_file" or "create_file" or "apply_draft_patch")
            {
                preparation = await AgentMutationPreparation.PrepareAsync(
                    nextTool, response.NextAction.Arguments, options, manifest?.Policy, _workspaceTools, ct);
                decision = preparation.IsValid
                    ? _safetyGate.Evaluate(nextTool, response.NextAction.RequiresApproval)
                    : new AgentToolPolicyDecision(
                        AgentToolDisposition.Blocked,
                        AgentRiskLevel.High,
                        $"mutation proposal refused before review: {preparation.Error}");
                if (preparation.IsValid)
                    response.NextAction.Arguments = preparation.Pending!.Arguments;
            }
            else if (string.Equals(nextTool, "plan_subtasks", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryParsePlanSubtasks(response.NextAction.Arguments, out var specs, out var planError))
                {
                    decision = new AgentToolPolicyDecision(AgentToolDisposition.Blocked, AgentRiskLevel.High,
                        $"mutation proposal refused before review: {planError}");
                }
                else
                {
                    var unavailable = specs.Select(s => s.ModelId).FirstOrDefault(modelId =>
                        !string.IsNullOrWhiteSpace(modelId)
                        && AgentModelIdentityResolver.Resolve(visibleModels, modelId) is null);
                    if (unavailable is not null)
                    {
                        decision = new AgentToolPolicyDecision(AgentToolDisposition.Blocked, AgentRiskLevel.High,
                            $"mutation proposal refused before review: proposed sub-task model '{unavailable}' is not visible and available.");
                    }
                    else
                    {
                        preparedPlan = BuildPreparedPlanPending(response.NextAction.Arguments, options, manifest?.Policy);
                        decision = _safetyGate.Evaluate(nextTool, response.NextAction.RequiresApproval);
                    }
                }
            }
            else
            {
                decision = _safetyGate.Evaluate(nextTool, response.NextAction.RequiresApproval);
            }
            response.NextAction.RiskLevel = decision.RiskLevel;
            response.NextAction.RequiresApproval = decision.Disposition != AgentToolDisposition.Allowed;
            if (decision.Disposition == AgentToolDisposition.RequiresApproval
                && preparation?.Pending is { } pendingForNarrative)
            {
                response.ThoughtSummary = BuildPendingMutationNarrative(pendingForNarrative);
                response.UserMessage = response.ThoughtSummary;
            }
            else if (decision.Disposition == AgentToolDisposition.Blocked
                     && IsPreparedMutationTool(nextTool))
            {
                response.ThoughtSummary = $"The requested {nextTool} action was blocked before execution: {decision.Reason}";
                response.UserMessage = response.ThoughtSummary;
            }
            if (preparation?.Pending is { } preparedMutation
                && preparedMutation.MutationKind is not (AgentMutationKind.Command or AgentMutationKind.SubTaskPlan))
            {
                var equivalentReason = AgentConvergencePolicy.FindEquivalentMutation(state, preparedMutation);
                if (equivalentReason is not null)
                {
                    decision = new AgentToolPolicyDecision(
                        AgentToolDisposition.Blocked,
                        decision.RiskLevel,
                        equivalentReason);
                    attemptedToolResult = new AgentToolResult
                    {
                        Tool = nextTool,
                        Arguments = AgentMutationPreparation.CloneArguments(response.NextAction.Arguments),
                        ResultSummary = equivalentReason,
                        NormalizedOutcome = AgentToolOutcomeNormalizer.Normalize(
                            nextTool,
                            new AgentToolOutcomeEvidence(
                                AgentToolOutcomeSignal.NoEffect,
                                Detail: "A verified receipt already established this mutation or its complete output."))
                    };
                    response.ThoughtSummary = equivalentReason;
                    response.UserMessage = equivalentReason;
                }
            }
            if (decision.Disposition == AgentToolDisposition.RequiresApproval)
            {
                if (_toolExecutor.CanExecute(nextTool))
                {
                    state.Status = AgentTaskStatus.WaitingForUser;
                    state.PendingToolAction = preparation?.Pending ?? preparedPlan ?? new AgentPendingToolAction
                    {
                        ToolName = nextTool,
                        Arguments = AgentMutationPreparation.CloneArguments(response.NextAction.Arguments),
                        RiskLevel = decision.RiskLevel,
                        Reason = decision.Reason,
                        Fingerprint = AgentApprovalFingerprint.Compute(nextTool, response.NextAction.Arguments)
                    };
                    state.PendingToolAction.RiskLevel = decision.RiskLevel;
                    state.PendingToolAction.Reason = decision.Reason;
                    state.PendingToolAction.Fingerprint = AgentApprovalFingerprint.Resolve(state.PendingToolAction);
                    if (preparedDraftPatch is not null
                        && !state.DraftPatches.Any(patch => string.Equals(patch.ProposalId, preparedDraftPatch.ProposalId, StringComparison.Ordinal)))
                    {
                        state.DraftPatches.Add(preparedDraftPatch);
                        preparedToolResult = BuildPreparedDraftPatchResult(preparedDraftPatch);
                        state.ToolResults.Add(preparedToolResult);
                    }
                }
                else
                {
                    // A gated action with no registered executor has nothing
                    // to approve; leaving it WaitingForUser with no
                    // PendingToolAction strands the task (AppendUserReplyAsync
                    // is the only way out, which the user has no reason to
                    // guess). Treat it like the allowed-but-unexecutable case
                    // below: Blocked, with an explanatory result (r15
                    // 03-scenarios-and-hardening.md 3.2).
                    state.Status = AgentTaskStatus.Blocked;
                    var unavailableResult = new AgentToolResult
                    {
                        Tool = nextTool,
                        Arguments = response.NextAction.Arguments,
                        ResultSummary = "The tool required approval, but no local executor is registered for it.",
                        NormalizedOutcome = AgentToolOutcomeNormalizer.Normalize(nextTool,
                            new AgentToolOutcomeEvidence(AgentToolOutcomeSignal.Unavailable,
                                Detail: "No registered executor exists for the requested tool."))
                    };
                    state.ToolResults.Add(unavailableResult);
                    attemptedToolResult = unavailableResult;
                }
            }
            if (decision.Disposition == AgentToolDisposition.Blocked)
                state.Status = AgentTaskStatus.Blocked;

            state.ToolResults.Add(new AgentToolResult
            {
                Tool = "safety_gate",
                Arguments =
                {
                    ["tool_name"] = nextTool,
                    ["disposition"] = decision.Disposition.ToString(),
                    ["risk_level"] = decision.RiskLevel.ToString()
                },
                ResultSummary = decision.Reason,
                NormalizedOutcome = AgentToolOutcomeNormalizer.Normalize("safety_gate",
                    new AgentToolOutcomeEvidence(decision.Disposition switch
                    {
                        AgentToolDisposition.Allowed => AgentToolOutcomeSignal.Completed,
                        AgentToolDisposition.RequiresApproval => AgentToolOutcomeSignal.ApprovalRequired,
                        _ => AgentToolOutcomeSignal.PolicyBlocked
                    }, Detail: decision.Disposition switch
                    {
                        AgentToolDisposition.Allowed => "The deterministic safety gate allowed the requested action.",
                        AgentToolDisposition.RequiresApproval => "The deterministic safety gate requires user approval before execution.",
                        _ => "The deterministic safety gate refused the requested action."
                    }))
            });

            if (decision.Disposition == AgentToolDisposition.Allowed)
            {
                if (string.Equals(nextTool, "set_plan", StringComparison.OrdinalIgnoreCase))
                {
                    var previousPlanCount = state.Plan.Count;
                    var planResult = ApplySetPlan(state, response.NextAction.Arguments);
                    state.ToolResults.Add(planResult);
                    executedToolResult = planResult;
                    state.Status = AgentTaskStatus.Running;
                    response.UserMessage = $"Updated plan ({state.Plan.Count} step(s)).";

                    // r23 2.2: set_plan silently replacing an existing
                    // checklist used to be invisible; a revision after the
                    // first set_plan call is now logged (counts, not a diff)
                    // and the workbench annotates the plan with when.
                    if (previousPlanCount > 0)
                    {
                        // state.StepCount++ has not run yet for this step
                        // (it happens later in the method), so the step this
                        // revision belongs to is one ahead of the current value.
                        var currentStep = state.StepCount + 1;
                        state.PlanRevisedAtStep = currentStep;
                        var revisionNote = $"plan revised: {previousPlanCount} items -> {state.Plan.Count} items";
                        await _store.AppendLogAsync(taskId, revisionNote, ct);
                        await _store.AppendTranscriptEntryAsync(taskId, new AgentTranscriptEntry(
                            currentStep, "tool", "set_plan", revisionNote, DateTime.UtcNow, ModelId: state.ModelId), ct);
                    }

                    // r23 2.1: opt-in pause after the FIRST set_plan of a
                    // fresh task, so the user can review the plan before the
                    // run proceeds unattended. Fires at most once per task
                    // (PlanApprovalCheckpointFired never resets) and never
                    // for a sub-task, whose own plan_subtasks approval
                    // already showed the user the full sub-task plan.
                    if (_settings?.Settings.Agent.RequirePlanApproval == true
                        && !state.PlanApprovalCheckpointFired
                        && string.IsNullOrEmpty(state.ParentTaskId))
                    {
                        state.PlanApprovalCheckpointFired = true;
                        state.PlanApprovalPending = true;
                        state.Status = AgentTaskStatus.WaitingForUser;
                        response.UserMessage = "Plan is ready for review. Continue when you are ready to let the run proceed.";
                    }
                }
                else if (_toolExecutor.CanExecute(nextTool))
                {
                    AgentToolResult toolResult;
                    try
                    {
                        toolResult = await _toolExecutor.ExecuteAsync(nextTool, response.NextAction.Arguments, toolOptions, ct, operationId);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        await RecordLessonEvidenceForToolAsync(state, options, nextTool, response.NextAction.Arguments, ex.Message, success: false, ct);
                        // State was already saved as Running at the top of
                        // this step; an unhandled tool exception must not
                        // leave the task stranded there with no path back.
                        state.Status = AgentTaskStatus.WaitingForUser;
                        await _store.SaveAsync(state, ct);
                        throw;
                    }

                    // Persists the read budget's usage so it survives a
                    // restart (r23 3.1); a policy-denied or budget-exhausted
                    // attempt returns gracefully without incrementing, so it
                    // never counts against the budget it was refused by.
                    state.FileReadCount = toolOptions.ReadBudget!.UsedReads;
                    state.ToolResults.Add(toolResult);
                    executedToolResult = toolResult;
                    if (toolResult.NormalizedOutcome.Outcome == NormalizedOutcome.Cancelled && ct.IsCancellationRequested)
                    {
                        state.Status = AgentTaskStatus.WaitingForUser;
                        await _store.AppendTranscriptEntryAsync(taskId,
                            AgentTranscriptCompactor.FromToolResult(state.StepCount, toolResult, DateTime.UtcNow) with { ModelId = state.ModelId }, CancellationToken.None);
                        await _store.SaveAsync(state, CancellationToken.None);
                        await RecordExperiencesAsync(state, options, firstNewToolResult, CancellationToken.None);
                        ct.ThrowIfCancellationRequested();
                    }
                    state.Status = AgentTaskStatus.Running;
                    response.UserMessage = $"Executed {nextTool}.";
                    await RecordLessonEvidenceForToolAsync(state, options, nextTool, response.NextAction.Arguments,
                        toolResult.ResultSummary, IsSuccessfulOutcome(toolResult), ct, toolResult.ExitCode, toolResult.TimedOut);
                }
                else
                {
                    state.Status = AgentTaskStatus.Blocked;
                    var unavailableResult = new AgentToolResult
                    {
                        Tool = nextTool,
                        Arguments = response.NextAction.Arguments,
                        ResultSummary = "Supported policy allowed the tool, but no local executor is registered for it.",
                        NormalizedOutcome = AgentToolOutcomeNormalizer.Normalize(nextTool,
                            new AgentToolOutcomeEvidence(AgentToolOutcomeSignal.Unavailable,
                                Detail: "No registered executor exists for the requested tool."))
                    };
                    state.ToolResults.Add(unavailableResult);
                    attemptedToolResult = unavailableResult;
                }
            }

            // Deterministic precedence for a step that both reports a
            // blocker and requests a tool: a tool that went on to execute
            // successfully this step wins (progress wins) and the blocker
            // is left recorded in Decisions only; any other outcome (gated,
            // blocked, or unexecutable) makes the blocker the visible
            // status instead of a plain WaitingForUser (r15
            // 03-scenarios-and-hardening.md 3.3).
            if (response.StateUpdate.Blockers.Count > 0 && executedToolResult is null)
            {
                state.Status = AgentTaskStatus.Blocked;
                if (state.PendingToolAction is { } blockedPending)
                    MarkDraftPatchBlocked(state, blockedPending, "The task reported a blocker before the approved mutation could execute.", approved: false);
                // Blocked never coexists with something pending approval
                // elsewhere in this loop (the gate-Blocked and 3.2
                // unexecutable-gated paths above never set one either); a
                // blocker overriding WaitingForUser must not leave a stale
                // approval behind it.
                state.PendingToolAction = null;
            }

            var convergence = AgentConvergencePolicy.ObserveTool(
                state,
                nextTool,
                response.NextAction.Arguments,
                decision,
                executedToolResult ?? attemptedToolResult);
            if (convergence.ShouldStop)
            {
                stoppedForNonProgress = true;
                StopForNonProgress(state, response, convergence);
            }
        }

        if (response.NextAction.Type == AgentActionKind.AskUser && !stoppedForNonProgress)
        {
            var convergence = AgentConvergencePolicy.ObserveAskUser(state, response.UserMessage);
            if (convergence.ShouldStop)
            {
                stoppedForNonProgress = true;
                StopForNonProgress(state, response, convergence);
            }
            else
            {
                state.Status = AgentTaskStatus.WaitingForUser;
            }
        }
        if (response.NextAction.Type == AgentActionKind.Final)
        {
            state.Status = AgentTaskStatus.Complete;
            // r23 2.3: optional, model-provided, never required; an empty
            // list (the common case) means nothing is shown anywhere.
            state.Reservations = response.Reservations?.Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim()).ToList() ?? [];
        }

        if (response.NextAction.Type == AgentActionKind.Final
            && FindLatestPreparedDraftPatch(state) is { } finalPatch)
        {
            response.ThoughtSummary = BuildAuthoritativeDraftPatchNarrative(finalPatch);
            response.UserMessage = response.ThoughtSummary;
        }

        if (parseFailed && state.ConsecutiveStepErrors < 3)
        {
            // An unreadable response is the model's problem to fix, not the
            // user's. The synthesized response above is an ask_user, which set
            // the task WaitingForUser and stopped the autonomous loop dead -
            // so the user was shown "the agent is waiting for your reply" with
            // no question to answer, and the three-strike budget below was
            // effectively unreachable because reaching it needed three manual
            // Run Step clicks. Stay Running so the loop takes another step; the
            // corrective note appended to the transcript tells the model what
            // was wrong with the last one.
            state.Status = AgentTaskStatus.Running;
            response.UserMessage =
                $"The model's last response could not be read (attempt {state.ConsecutiveStepErrors} of 3). Trying again.";
            await _store.AppendTranscriptEntryAsync(taskId, new AgentTranscriptEntry(
                state.StepCount, "user", null,
                "Your last response could not be parsed. Reply with ONLY the JSON object described in the system "
                + "prompt: no prose around it, and next_action.type must be exactly one of none, tool, ask_user or "
                + "final, with the tool's name in next_action.tool_name.",
                DateTime.UtcNow, ModelId: state.ModelId), ct);
        }

        if (parseFailed && state.ConsecutiveStepErrors >= 3)
        {
            state.Status = AgentTaskStatus.Failed;
            state.Decisions.Add(new AgentDecision(
                "Task failed", "model responses unparseable 3 times in a row", DateTime.UtcNow));
            response.UserMessage = "The agent could not parse the model's response 3 times in a row and has stopped.";
        }

        state.ActiveStep = string.IsNullOrWhiteSpace(response.CurrentStep)
            ? state.ActiveStep
            : response.CurrentStep;
        state.Summary = BuildSummary(state, response);

        var logEntry = string.IsNullOrWhiteSpace(response.UserMessage)
            ? response.ThoughtSummary
            : response.UserMessage;
        await _store.AppendLogAsync(taskId, logEntry, ct);
        // Persisted, not just logged: on an ask_user step this IS the question,
        // and the workbench had no way to show it.
        state.LastUserMessage = response.UserMessage ?? string.Empty;

        state.StepCount++;
        if (state.StepCount == 1)
        {
            // Full context pack only on the first step of a task; later steps
            // trace a small delta instead of re-serializing the whole pack
            // every time, which used to make agent.trace.jsonl grow
            // quadratically with task length.
            await _store.AppendTraceAsync(taskId, new
            {
                task_id = taskId,
                step = state.StepCount,
                state.Status,
                model_id = modelId,
                context,
                response,
                // r28 doc 05 5.6: one boolean per run, so "did constraining
                // help" can be answered from real runs rather than claimed.
                planner_constrained = state.PlannerConstrained,
                logged_at = DateTime.UtcNow
            }, ct);
        }
        else
        {
            await _store.AppendTraceAsync(taskId, new
            {
                task_id = taskId,
                step = state.StepCount,
                state.Status,
                model_id = modelId,
                action = response.NextAction.Type.ToString(),
                tool = response.NextAction.ToolName,
                thought_summary = response.ThoughtSummary,
                message = logEntry,
                logged_at = DateTime.UtcNow
            }, ct);
        }

        await _store.AppendTranscriptEntryAsync(taskId, new AgentTranscriptEntry(
            state.StepCount,
            "assistant",
            null,
            string.IsNullOrWhiteSpace(response.ThoughtSummary) ? logEntry : response.ThoughtSummary,
            DateTime.UtcNow,
            ModelId: modelId), ct);
        if (executedToolResult is not null)
        {
            await _store.AppendTranscriptEntryAsync(taskId,
                AgentTranscriptCompactor.FromToolResult(state.StepCount, executedToolResult, DateTime.UtcNow) with { ModelId = state.ModelId }, ct);
        }
        else if (preparedToolResult is not null)
        {
            await _store.AppendTranscriptEntryAsync(taskId,
                AgentTranscriptCompactor.FromToolResult(state.StepCount, preparedToolResult, DateTime.UtcNow) with { ModelId = state.ModelId }, ct);
        }

        SyncOwnOwnerInteraction(state);
        await _store.SaveAsync(state, ct);
        if (!string.IsNullOrWhiteSpace(state.ParentTaskId))
            await RefreshParentOwnerInteractionsAsync(state.ParentTaskId, ct);
        await RecordExperiencesAsync(state, options, firstNewToolResult, ct);

        if (_traces is not null)
        {
            // The task-directory JSONL above is the reviewable workspace artifact
            // (schema-validated); the unified store row indexes the step for the
            // shared trace timeline.
            try
            {
                await _traces.AppendAsync(new TraceRecord
                {
                    Kind = TraceKind.Agent,
                    SourceId = taskId,
                    Operation = "agent-step",
                    ModelId = modelId,
                    DetailJson = JsonSerializer.Serialize(new
                    {
                        status = state.Status.ToString(),
                        action = response.NextAction.Type.ToString(),
                        tool = response.NextAction.ToolName,
                        step = state.ActiveStep,
                        message = logEntry
                    })
                }, ct);
            }
            catch
            {
                // The JSONL artifact above already recorded the step.
            }
        }

        await RecordTaskTerminalLessonAsync(state, options, ct);

        return new AgentStepResult(state, context, response, logEntry);
    }
}
