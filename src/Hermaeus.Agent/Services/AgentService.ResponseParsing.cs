using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Hermaeus.Agent.Models;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;

namespace Hermaeus.Agent.Services;

public sealed partial class AgentService
{
    internal static AgentPlannerResponse ParseResponse(string raw)
    {
        var json = ExtractJson(raw);
        AgentPlannerResponse? response;
        try
        {
            response = JsonSerializer.Deserialize<AgentPlannerResponse>(json, AgentJson.Options);
        }
        catch (JsonException)
        {
            // The document itself is fine; one field is not. Overwhelmingly the
            // field is next_action.type carrying a TOOL NAME ("set_plan")
            // instead of one of the four action kinds, with tool_name left
            // null. The strict enum rejected the whole response for it, the
            // step was reported to the user as unparseable JSON (which it was
            // not), and the run stalled. Repair that one shape and retry once;
            // anything else still throws.
            if (!TryRepairActionType(json, out var repaired))
                throw;

            response = JsonSerializer.Deserialize<AgentPlannerResponse>(repaired, AgentJson.Options);
        }

        return response ?? new AgentPlannerResponse
        {
            ThoughtSummary = "The model returned an empty response.",
            CurrentStep = "Model response parsing failed.",
            NextAction = new AgentNextAction
            {
                Type = AgentActionKind.AskUser,
                RequiresApproval = false,
                RiskLevel = AgentRiskLevel.None
            },
            UserMessage = "The agent could not parse the model response."
        };
    }

    /// <summary>
    /// The four action kinds the protocol defines. Anything else in
    /// <c>next_action.type</c> is the model naming a tool where it should have
    /// said "tool".
    /// </summary>
    private static readonly HashSet<string> KnownActionKinds =
        new(["none", "tool", "ask_user", "final"], StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Rewrites <c>next_action.type: "&lt;tool name&gt;"</c> into the protocol's
    /// own shape (<c>type: "tool"</c>, <c>tool_name: "&lt;tool name&gt;"</c>).
    ///
    /// Observed against real local-model runs: four stalls in one task, all of
    /// them a complete, well-formed response whose only fault was
    /// <c>"type": "set_plan", "tool_name": null</c>. The safety gate still
    /// classifies whatever tool comes out of this exactly as if the model had
    /// named it correctly, so a repaired response can no more skip approval
    /// than an unrepaired one; only the shape of the request is corrected,
    /// never its authority.
    ///
    /// Returns false, changing nothing, when the type is already a known kind
    /// (so the failure was something else), when tool_name is already set to
    /// something different (ambiguous, and guessing at authority is not this
    /// method's job), or when the document cannot be read at all.
    /// </summary>
    internal static bool TryRepairActionType(string json, out string repaired)
    {
        repaired = json;
        try
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(json);
            if (node?["next_action"] is not System.Text.Json.Nodes.JsonObject action)
                return false;

            if (action["type"]?.GetValue<string>() is not { Length: > 0 } declared)
                return false;

            if (KnownActionKinds.Contains(declared))
                return false;

            var existingToolName = action["tool_name"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(existingToolName)
                && !string.Equals(existingToolName, declared, StringComparison.OrdinalIgnoreCase))
                return false;

            action["type"] = "tool";
            action["tool_name"] = declared;
            repaired = node!.ToJsonString();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            // A non-string type/tool_name (a number, an object). Not the shape
            // this repairs.
            return false;
        }
    }

    /// <summary>
    /// Builds the same <see cref="AgentPlannerResponse"/> shape the JSON
    /// protocol produces, but from native tool call(s) instead of parsing
    /// prose. Only the first tool call executes; a model that requests
    /// several tools in one turn gets the rest re-offered next step, which
    /// keeps this on the same one-action-per-step model as the JSON
    /// protocol rather than introducing a second, parallel execution path.
    /// Any prose the model streamed alongside the call(s) becomes the
    /// thought summary instead of a synthetic "Calling X." placeholder, so
    /// tool-calling providers get transcripts as informative as the JSON
    /// fallback's.
    /// </summary>
    private static AgentPlannerResponse BuildResponseFromToolCall(IReadOnlyList<LlmToolCallRequest> calls, string raw)
    {
        var call = calls[0];
        Dictionary<string, object?> arguments;
        try
        {
            arguments = JsonSerializer.Deserialize<Dictionary<string, object?>>(call.ArgumentsJson, AgentJson.CompactOptions) ?? [];
        }
        catch (JsonException)
        {
            arguments = [];
        }

        var thought = string.IsNullOrWhiteSpace(raw) ? $"Calling {call.Name}." : raw.Trim();
        if (calls.Count > 1)
        {
            var dropped = string.Join(", ", calls.Skip(1).Select(c => c.Name));
            thought += $" (also requested: {dropped}; one action per step, requesting the rest next.)";
        }

        return new AgentPlannerResponse
        {
            ThoughtSummary = thought,
            CurrentStep = $"Run {call.Name}.",
            NextAction = new AgentNextAction
            {
                Type = AgentActionKind.Tool,
                ToolName = call.Name,
                Arguments = arguments,
                RequiresApproval = false,
                RiskLevel = AgentRiskLevel.None
            },
            UserMessage = $"Requested tool {call.Name}."
        };
    }

    /// <summary>
    /// r25 follow-up: "could not be parsed as valid JSON" told the user nothing
    /// they could act on, and the three underlying causes need three different
    /// responses from them. Classifies which one it was.
    ///
    /// The extraction in <see cref="ExtractJson"/> already strips markdown fences
    /// and brace-matches, so reaching here means the output was genuinely not
    /// recoverable rather than merely untidy.
    /// </summary>
    /// <summary>Bounded excerpt so a huge malformed response cannot bloat the trace file.</summary>
    private const int ParseFailureExcerptChars = 600;

    internal static string Excerpt(string text, bool fromStart)
    {
        var trimmed = (text ?? string.Empty).Trim();
        if (trimmed.Length <= ParseFailureExcerptChars)
            return fromStart ? trimmed : string.Empty;

        return fromStart
            ? trimmed[..ParseFailureExcerptChars]
            : trimmed[^ParseFailureExcerptChars..];
    }

    /// <param name="constraintApplied">
    /// Whether this step's planner call was sent with the protocol schema
    /// enforced by the provider's sampler (r28 doc 05 5.4). It changes what
    /// the prose branch can honestly say: unconstrained, the format was a
    /// request the model declined; constrained, the request was not a request
    /// and the model still missed, which is a different problem with a
    /// different answer.
    /// </param>
    /// <param name="constraintAvailableButUndeclared">
    /// True when the model is served by an OpenAI-compatible endpoint that has
    /// not been declared as enforcing <c>response_format</c>. That is the one
    /// case where the fix is a checkbox rather than a different model, so the
    /// message names it.
    /// </param>
    internal static string DescribeParseFailure(string raw, bool constraintApplied = false, bool constraintAvailableButUndeclared = false)
    {
        var trimmed = (raw ?? string.Empty).Trim();

        if (trimmed.Length == 0)
            return "The model returned an empty response. If this repeats, the runtime may have "
                + "stopped mid-generation; check the Services log for the model server.";

        if (!trimmed.Contains('{'))
        {
            if (constraintApplied)
                return "The model replied in prose even though the response shape was constrained to the "
                    + "action format. The shape was enforced, so this is the model rather than the "
                    + "request: a model with stronger instruction following, or one that supports "
                    + "native tool calling, handles this better.";

            if (constraintAvailableButUndeclared)
                return "The model replied in prose instead of the JSON action format it was asked for. "
                    + "Hermaeus can require that shape instead of asking for it, but it does not assume "
                    + "an OpenAI-compatible endpoint supports it. If yours does, tick \"This endpoint "
                    + "enforces response_format\" in Settings, under LLM.";

            return "The model replied in prose instead of the JSON action format it was asked for. "
                + "This provider cannot enforce a response shape, so the format is a request the "
                + "model can decline. A local llama.cpp or Ollama model has the shape enforced "
                + "for it and does not hit this.";
        }

        var opens = trimmed.Count(c => c == '{');
        var closes = trimmed.Count(c => c == '}');
        if (opens > closes)
            return "The model's JSON response was cut off before it finished "
                + $"({opens} opening braces to {closes} closing). This is usually the response token "
                + "limit; raise it for the agent model and try again.";

        return "The model's response could not be parsed as valid JSON.";
    }

    private static string ExtractJson(string raw)
    {
        var trimmed = raw.Trim();

        // First, try to extract JSON by removing markdown fence markers
        if (trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            var firstNewline = trimmed.IndexOf('\n');
            var lastFence = trimmed.LastIndexOf("```", StringComparison.Ordinal);
            if (firstNewline >= 0 && lastFence > firstNewline)
                trimmed = trimmed[(firstNewline + 1)..lastFence].Trim();
        }

        // Try parsing using brace matching to handle nested structures
        var candidate = ExtractJsonObject(trimmed);
        if (!string.IsNullOrEmpty(candidate))
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(candidate);
                return candidate;
            }
            catch { }
        }

        // Fallback: find first { and last } for malformed responses
        var start = trimmed.IndexOf('{');
        var end = trimmed.LastIndexOf('}');
        if (start >= 0 && end > start)
        {
            var extracted = trimmed[start..(end + 1)];
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(extracted);
                return extracted;
            }
            catch { }
        }

        throw new JsonException("Agent response did not contain valid JSON object.");
    }

    private static string ExtractJsonObject(string trimmed)
    {
        var start = trimmed.IndexOf('{');
        if (start < 0)
            return string.Empty;

        int depth = 0;
        bool inString = false;
        bool escaped = false;

        for (int i = start; i < trimmed.Length; i++)
        {
            var ch = trimmed[i];

            if (escaped)
            {
                escaped = false;
                continue;
            }

            if (ch == '\\')
            {
                escaped = true;
                continue;
            }

            if (ch == '"')
            {
                inString = !inString;
                continue;
            }

            if (!inString)
            {
                if (ch == '{') depth++;
                else if (ch == '}')
                {
                    depth--;
                    if (depth == 0)
                        return trimmed[start..(i + 1)];
                }
            }
        }

        return string.Empty;
    }

    private static void ApplyResponse(AgentTaskState state, AgentPlannerResponse response)
    {
        foreach (var step in response.StateUpdate.Completed.Where(s => !string.IsNullOrWhiteSpace(s)))
            if (!state.CompletedSteps.Contains(step))
                state.CompletedSteps.Add(step);

        foreach (var step in response.StateUpdate.Pending.Where(s => !string.IsNullOrWhiteSpace(s)))
            if (!state.PendingSteps.Contains(step))
                state.PendingSteps.Add(step);

        foreach (var fact in response.StateUpdate.NewFacts.Where(s => !string.IsNullOrWhiteSpace(s)))
            state.Decisions.Add(new AgentDecision(fact, "model state update", DateTime.UtcNow));

        // A step reported as completed should stop showing up as pending;
        // otherwise long tasks accumulate a PendingSteps list that
        // contradicts CompletedSteps and confuses the model about what is
        // actually left to do.
        state.PendingSteps.RemoveAll(p => state.CompletedSteps.Any(c =>
            string.Equals(c.Trim(), p.Trim(), StringComparison.OrdinalIgnoreCase)));

        // Recorded unconditionally, regardless of what the status ends up
        // being this step - a blocker that gets superseded by a successful
        // tool execution (progress wins; see RunStepAsync) must still leave
        // a trace instead of vanishing (r15 03-scenarios-and-hardening.md 3.3).
        foreach (var blocker in response.StateUpdate.Blockers.Where(s => !string.IsNullOrWhiteSpace(s)))
            state.Decisions.Add(new AgentDecision(blocker, "model-reported blocker", DateTime.UtcNow));
    }

    private static void StopForNonProgress(
        AgentTaskState state,
        AgentPlannerResponse response,
        AgentConvergencePolicy.Observation observation)
    {
        var message = $"The agent stopped after {observation.Count} non-progressing actions. "
            + $"{observation.Description} No further automatic retries were made.";
        state.Status = AgentTaskStatus.Blocked;
        state.StepBudgetExhausted = false;
        state.PlanApprovalPending = false;
        state.PendingToolAction = null;
        state.ActiveStep = "Stopped after repeated non-progress.";
        state.Decisions.Add(new AgentDecision("Non-progress loop stopped", message, DateTime.UtcNow));
        response.CurrentStep = state.ActiveStep;
        response.ThoughtSummary = message;
        response.UserMessage = message;
    }

    /// <summary>
    /// Validates and materializes an approved plan_subtasks action onto the
    /// parent (r15 01-subtask-orchestration.md 1.2 step 3, 1.4). No child
    /// task is created here - only the plan itself. An invalid plan (wrong
    /// entry count, an empty goal, or an unknown profile) rejects instead of
    /// executing: the pending action is cleared and the task returns to
    /// WaitingForUser with an explanatory result, exactly as if the tool had
    /// failed to run.
    /// </summary>
    private async Task ApplyPlanSubtasksApprovalAsync(
        AgentTaskState state,
        AgentPendingToolAction pending,
        AgentWorkspaceOptions? options,
        CancellationToken ct)
    {
        var argumentsCopy = new Dictionary<string, object?>(pending.Arguments, StringComparer.OrdinalIgnoreCase);
        state.PendingToolAction = null;

        if (state.SubTaskPlan.Count > 0)
        {
            // A stale queued approval must not clobber a plan that already
            // exists by the time it is actually approved (r16
            // 01-orchestration-hardening.md 1.3) - the gate check in
            // RunStepAsync closes the common case, this closes the race.
            const string duplicatePlanError = "This task already has a sub-task plan; the proposed plan was rejected.";
            state.Status = AgentTaskStatus.WaitingForUser;
            state.ToolResults.Add(new AgentToolResult
            {
                Tool = "plan_subtasks",
                Arguments = argumentsCopy,
                ResultSummary = duplicatePlanError,
                NormalizedOutcome = AgentToolOutcomeNormalizer.Normalize("plan_subtasks",
                    new AgentToolOutcomeEvidence(AgentToolOutcomeSignal.PolicyBlocked,
                        Detail: "A deterministic duplicate-plan guard refused the proposed plan."))
            });
            await _store.AppendTranscriptEntryAsync(state.TaskId,
                AgentTranscriptCompactor.FromToolResult(state.StepCount, state.ToolResults[^1], DateTime.UtcNow) with { ModelId = state.ModelId }, ct);
            return;
        }

        if (!TryParsePlanSubtasks(pending.Arguments, out var specs, out var error))
        {
            state.Status = AgentTaskStatus.WaitingForUser;
            state.ToolResults.Add(new AgentToolResult
            {
                Tool = "plan_subtasks",
                Arguments = argumentsCopy,
                ResultSummary = error,
                NormalizedOutcome = AgentToolOutcomeNormalizer.Normalize("plan_subtasks",
                    new AgentToolOutcomeEvidence(AgentToolOutcomeSignal.PolicyBlocked,
                        Detail: "The proposed plan failed deterministic validation."))
            });
            await _store.AppendTranscriptEntryAsync(state.TaskId,
                AgentTranscriptCompactor.FromToolResult(state.StepCount, state.ToolResults[^1], DateTime.UtcNow) with { ModelId = state.ModelId }, ct);
            return;
        }

        var visibleModels = await GetVisibleModelsAsync(ct);
        var parentModelReference = string.IsNullOrWhiteSpace(state.ModelId) ? options?.ModelId ?? string.Empty : state.ModelId;
        var parentModel = AgentModelIdentityResolver.Resolve(visibleModels, parentModelReference);
        if (parentModel is null)
        {
            error = $"The parent task model '{parentModelReference}' is not visible and available; inherited child models were not materialized.";
            state.Status = AgentTaskStatus.WaitingForUser;
            state.ToolResults.Add(new AgentToolResult
            {
                Tool = "plan_subtasks",
                Arguments = argumentsCopy,
                ResultSummary = error,
                NormalizedOutcome = AgentToolOutcomeNormalizer.Normalize("plan_subtasks",
                    new AgentToolOutcomeEvidence(AgentToolOutcomeSignal.PolicyBlocked,
                        Detail: "The active parent model was not in the configured visible model list."))
            });
            await _store.AppendTranscriptEntryAsync(state.TaskId,
                AgentTranscriptCompactor.FromToolResult(state.StepCount, state.ToolResults[^1], DateTime.UtcNow) with { ModelId = state.ModelId }, ct);
            return;
        }

        foreach (var spec in specs)
        {
            if (!string.IsNullOrWhiteSpace(spec.ModelId))
            {
                var selected = AgentModelIdentityResolver.Resolve(visibleModels, spec.ModelId);
                if (selected is null)
                {
                    error = $"Proposed sub-task plan references unknown, hidden, or unavailable model '{spec.ModelId}'.";
                    state.Status = AgentTaskStatus.WaitingForUser;
                    state.ToolResults.Add(new AgentToolResult
                    {
                        Tool = "plan_subtasks",
                        Arguments = argumentsCopy,
                        ResultSummary = error,
                        NormalizedOutcome = AgentToolOutcomeNormalizer.Normalize("plan_subtasks",
                            new AgentToolOutcomeEvidence(AgentToolOutcomeSignal.PolicyBlocked,
                                Detail: "The proposed child model was not in the configured visible model list."))
                    });
                    await _store.AppendTranscriptEntryAsync(state.TaskId,
                        AgentTranscriptCompactor.FromToolResult(state.StepCount, state.ToolResults[^1], DateTime.UtcNow) with { ModelId = state.ModelId }, ct);
                    return;
                }
                spec.ResolvedModelId = selected.Id;
                spec.ModelDisplayName = selected.DisplayName;
            }
            else
            {
                spec.ResolvedModelId = parentModel.Id;
                spec.ModelDisplayName = parentModel.DisplayName;
            }
        }

        state.SubTaskPlan = specs;
        state.Status = AgentTaskStatus.Running;
        state.LastUserMessage = string.Empty;
        var summary = $"Approved sub-task plan ({specs.Count}): "
            + string.Join("; ", specs.Select(s => $"[{s.ProfileName}, {s.ModelLabel}] {s.Goal}"));
        state.ToolResults.Add(new AgentToolResult
        {
            Tool = "plan_subtasks",
            Arguments = argumentsCopy,
            ResultSummary = summary,
            NormalizedOutcome = AgentToolOutcomeNormalizer.Normalize("plan_subtasks",
                new AgentToolOutcomeEvidence(AgentToolOutcomeSignal.Completed,
                    Detail: "The approved sub-task plan was persisted."))
        });
        await _store.AppendTranscriptEntryAsync(state.TaskId,
            AgentTranscriptCompactor.FromToolResult(state.StepCount, state.ToolResults[^1], DateTime.UtcNow) with { ModelId = state.ModelId }, ct);
    }

    private static AgentPendingToolAction BuildPreparedPlanPending(
        Dictionary<string, object?> arguments,
        AgentWorkspaceOptions options,
        WorkspacePolicy? policy)
    {
        var root = AgentWorkspaceTools.ResolveWorkspaceRoot(options.WorkspaceRoot);
        var preparedArguments = AgentMutationPreparation.CloneArguments(arguments);
        var proposed = JsonSerializer.Serialize(preparedArguments, AgentJson.CompactOptions);
        var pending = new AgentPendingToolAction
        {
            ToolName = "plan_subtasks",
            Arguments = preparedArguments,
            ProposalId = Guid.NewGuid().ToString("N"),
            ProposalRevision = 1,
            SchemaVersion = 1,
            WorkspaceRoot = root,
            MutationKind = AgentMutationKind.SubTaskPlan,
            ProposedContent = proposed,
            ProposedContentSha256 = AgentMutationPreparation.ComputeContentSha256(proposed),
            PolicyFingerprint = AgentMutationPreparation.ComputePolicyFingerprint(policy),
            PreparedAt = DateTime.UtcNow
        };
        pending.Fingerprint = AgentApprovalFingerprint.Compute(pending);
        return pending;
    }
}
