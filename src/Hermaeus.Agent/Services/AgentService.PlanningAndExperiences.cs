using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Hermaeus.Agent.Models;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;

namespace Hermaeus.Agent.Services;

public sealed partial class AgentService
{
    /// <summary>
    /// Parses and validates a plan_subtasks action's "subtasks" argument:
    /// 2 to 6 entries, each with a non-empty goal and a known specialist
    /// profile name (r15 01-subtask-orchestration.md 1.2 step 3). An
    /// unparseable, too-short, too-long, empty-goal, or unknown-profile plan
    /// fails validation rather than falling back to a default - the
    /// approving user must see exactly what they authorized.
    /// </summary>
    private static bool TryParsePlanSubtasks(Dictionary<string, object?> arguments, out List<AgentSubTaskSpec> specs, out string error)
    {
        specs = [];
        error = string.Empty;

        if (arguments.Count != 1 || !arguments.TryGetValue("subtasks", out var raw)
            || raw is not JsonElement { ValueKind: JsonValueKind.Array } array)
        {
            error = "Could not parse the proposed sub-task plan: \"subtasks\" was missing or not an array.";
            return false;
        }

        var index = 0;
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                error = $"Proposed sub-task plan entry {index + 1} is not an object.";
                return false;
            }

            var allowed = new HashSet<string>(["goal", "profile", "success_criteria", "model_id"], StringComparer.Ordinal);
            foreach (var property in item.EnumerateObject())
            {
                if (!allowed.Contains(property.Name))
                {
                    error = $"Proposed sub-task plan entry {index + 1} contains unknown field '{property.Name}'.";
                    return false;
                }
                if (property.Value.ValueKind != JsonValueKind.String)
                {
                    error = $"Proposed sub-task plan field '{property.Name}' in entry {index + 1} must be a string.";
                    return false;
                }
            }

            var goal = item.TryGetProperty("goal", out var g) ? g.GetString() ?? string.Empty : string.Empty;
            var profile = item.TryGetProperty("profile", out var p) ? p.GetString() ?? string.Empty : string.Empty;
            var successCriteria = item.TryGetProperty("success_criteria", out var s) ? s.GetString() ?? string.Empty : string.Empty;
            var modelId = item.TryGetProperty("model_id", out var m) ? m.GetString() ?? string.Empty : string.Empty;
            specs.Add(new AgentSubTaskSpec
            {
                Goal = goal.Trim(), ProfileName = profile.Trim(), SuccessCriteria = successCriteria.Trim(), ModelId = modelId.Trim()
            });
            index++;
        }

        if (specs.Count is < 2 or > 6)
        {
            error = $"Proposed sub-task plan has {specs.Count} entr{(specs.Count == 1 ? "y" : "ies")}; must be between 2 and 6.";
            return false;
        }

        if (specs.Any(s => s.Goal.Length == 0))
        {
            error = "Proposed sub-task plan has an entry with an empty goal.";
            return false;
        }

        var unknown = specs.Select(s => s.ProfileName).FirstOrDefault(p => !AgentSpecialistProfiles.IsKnown(p));
        if (unknown is not null)
        {
            error = $"Proposed sub-task plan references an unknown profile '{unknown}'.";
            return false;
        }

        return true;
    }

    /// <summary>
    /// Replaces the task's plan atomically from a set_plan tool call's
    /// "steps" argument: a JSON array of {"description", "status"} objects,
    /// status one of pending/in_progress/done (case-insensitive; anything
    /// else defaults to pending). This only touches task state, never files
    /// or commands, which is why the safety gate allows it without approval.
    /// </summary>
    private static AgentToolResult ApplySetPlan(AgentTaskState state, Dictionary<string, object?> arguments)
    {
        var plan = new List<AgentPlanStep>();
        if (arguments.TryGetValue("steps", out var raw) && raw is JsonElement { ValueKind: JsonValueKind.Array } array)
        {
            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var description = item.TryGetProperty("description", out var d) ? d.GetString() ?? string.Empty : string.Empty;
                if (string.IsNullOrWhiteSpace(description)) continue;
                var statusText = item.TryGetProperty("status", out var s) ? s.GetString() ?? string.Empty : string.Empty;
                var status = statusText.Trim().ToLowerInvariant() switch
                {
                    "in_progress" or "in-progress" or "inprogress" => AgentPlanStepStatus.InProgress,
                    "done" or "complete" or "completed" => AgentPlanStepStatus.Done,
                    _ => AgentPlanStepStatus.Pending
                };
                plan.Add(new AgentPlanStep { Description = description.Trim(), Status = status });
            }
        }

        var changed = state.Plan.Count != plan.Count
            || state.Plan.Where((current, index) =>
                    !string.Equals(current.Description, plan[index].Description, StringComparison.Ordinal)
                    || current.Status != plan[index].Status)
                .Any();
        state.Plan = plan;
        return new AgentToolResult
        {
            Tool = "set_plan",
            Arguments = new Dictionary<string, object?>(arguments, StringComparer.OrdinalIgnoreCase),
            ResultSummary = plan.Count == 0
                ? "Plan cleared."
                : string.Join("; ", plan.Select(p => $"[{p.Status}] {p.Description}")),
            NormalizedOutcome = AgentToolOutcomeNormalizer.Normalize("set_plan",
                new AgentToolOutcomeEvidence(changed ? AgentToolOutcomeSignal.Completed : AgentToolOutcomeSignal.NoEffect,
                    Detail: changed ? "The task plan was replaced." : "The submitted plan matched the persisted plan."))
        };
    }

    private static AgentToolResult BuildApprovalToolResult(string toolName, bool approved, bool fingerprintBlocked)
    {
        var signal = fingerprintBlocked
            ? AgentToolOutcomeSignal.PolicyBlocked
            : approved
                ? AgentToolOutcomeSignal.Completed
                : AgentToolOutcomeSignal.UserDenied;
        return new AgentToolResult
        {
            Tool = "approval",
            Arguments = new Dictionary<string, object?> { ["tool_name"] = toolName },
            ResultSummary = fingerprintBlocked
                ? "Approval was refused because the pending action fingerprint changed."
                : approved
                    ? $"User approved {toolName}; execution outcome is recorded separately."
                    : $"User rejected {toolName}.",
            NormalizedOutcome = AgentToolOutcomeNormalizer.Normalize("approval",
                new AgentToolOutcomeEvidence(signal, Detail: fingerprintBlocked
                    ? "The approval fingerprint guard refused the stale decision."
                    : approved
                        ? "The user approval decision was recorded; it does not claim execution success."
                        : "The user explicitly rejected the requested action."))
        };
    }

    private static bool IsSuccessfulOutcome(AgentToolResult result) =>
        result.NormalizedOutcome.Outcome is NormalizedOutcome.Succeeded or NormalizedOutcome.NoEffect;

    private async Task RecordExperiencesAsync(
        AgentTaskState state,
        AgentWorkspaceOptions options,
        int firstResultIndex,
        CancellationToken ct)
    {
        if (_experiences is null || firstResultIndex >= state.ToolResults.Count) return;
        var workspaceFingerprint = OpaqueFingerprint("workspace", state.WorkspaceRoot);
        var modelFingerprint = OpaqueFingerprint("model",
            string.IsNullOrWhiteSpace(state.ModelId) ? options.ModelId : state.ModelId);
        for (var index = firstResultIndex; index < state.ToolResults.Count; index++)
        {
            var result = state.ToolResults[index];
            try
            {
                var arguments = result.Arguments.ToDictionary(
                    pair => pair.Key,
                    pair => string.Equals(pair.Key, "command", StringComparison.OrdinalIgnoreCase)
                        ? (object?)"[command retained in source task only]"
                        : pair.Value,
                    StringComparer.OrdinalIgnoreCase);
                var codec = new AgentToolExperienceCodec();
                await _experiences.AddAsync(new EmpiricalExperienceDraft
                {
                    Domain = codec.Domain,
                    ProjectId = string.IsNullOrWhiteSpace(state.ProjectId) ? null : state.ProjectId,
                    WorkspaceFingerprint = workspaceFingerprint,
                    ContextJson = codec.EncodeContext(new AgentToolExperienceContext(state.TaskId, state.StepCount, index, result.Tool)),
                    ActionJson = codec.EncodeAction(new AgentToolExperienceAction(
                        JsonSerializer.Serialize(arguments), result.NormalizedOutcome.DerivationVersion)),
                    Outcome = result.NormalizedOutcome,
                    Provenance =
                    [
                        new EmpiricalExperienceProvenance($"{state.TaskId}:tool-result:{index}", new SourceReference(
                            ProvenanceKind.AgentTool, $"{result.Tool} result", state.TaskId,
                            Timestamp: result.Timestamp, EvidenceOrigin: EvidenceOrigin.DirectObservation))
                    ],
                    ModelFingerprint = modelFingerprint
                }, ct);
            }
            catch
            {
                // Experience is a secondary index. The task file and transcript
                // remain authoritative and must not fail because indexing did.
            }
        }
    }

    private static string? OpaqueFingerprint(string prefix, string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(value.Trim()));
        return $"{prefix}-{Convert.ToHexString(hash).ToLowerInvariant()}";
    }

    private static string BuildSummary(AgentTaskState state, AgentPlannerResponse response)
    {
        if (FindLatestPreparedDraftPatch(state) is { } patch)
            return BuildAuthoritativeDraftPatchNarrative(patch);

        var bits = new List<string>();
        if (!string.IsNullOrWhiteSpace(response.ThoughtSummary)) bits.Add(response.ThoughtSummary);
        if (state.CompletedSteps.Count > 0) bits.Add($"Completed: {string.Join("; ", state.CompletedSteps.TakeLast(3))}");
        if (state.PendingSteps.Count > 0) bits.Add($"Pending: {string.Join("; ", state.PendingSteps.Take(3))}");
        return string.Join(" ", bits).Trim();
    }
}
