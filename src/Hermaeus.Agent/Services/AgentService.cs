using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Hermaeus.Agent.Models;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;

namespace Hermaeus.Agent.Services;

public sealed partial class AgentService : IAgentService
{
    private const string AgentSystemPrompt = """
        You are Hermaeus Agent, a local-first semi-autonomous task assistant.
        Use explicit task state and retrieved context. Be practical and concise.
        You may run several steps in a row without the user clicking anything;
        keep working until the goal is done, you need to ask the user
        something, or an action needs approval.
        You may request supported local tools: list_files (optional
        subdirectory, max_depth), search_files (optional regex, context_lines),
        glob_files (pattern), read_file (optional line_offset, line_limit),
        summarize_file, inspect_git_diff, draft_patch, apply_draft_patch,
        edit_file, create_file, set_plan, plan_subtasks, and run_command.
        Read-only tools
        (list_files, search_files, glob_files, read_file, summarize_file,
        inspect_git_diff, set_plan) execute immediately. A read_file result
        marked truncated is not the whole file and is not a dead end: call
        read_file again with line_offset set past what you already have (and a
        line_limit of a few hundred lines) until you have read what you need.
        Never conclude a file cannot be read because one read came back
        truncated. Prefer edit_file
        (relative_path, old_string, new_string) for changing part of an
        existing file over draft_patch/apply_draft_patch, which rewrite the
        whole file; old_string must match the file's current content exactly
        once. Use create_file (relative_path, content) only for new files; it
        refuses to overwrite an existing one. draft_patch, edit_file, create_file,
        apply_draft_patch, and run_command always require approval. Use
        ask_user only when required information or a real user decision is
        missing. Do not ask for permission to continue ordinary read-only
        work, and do not repeat a question that the user has already answered.
        set_plan (steps: array of {description, status: pending|in_progress|done})
        to keep a visible checklist for multi-step goals; it replaces the
        whole plan each time. Use plan_subtasks (subtasks: array of 2 to 6
        {goal, profile, success_criteria, model_id?}, profile one of general|correctness|
        security|tests|performance|docs) only for a broad, multi-domain goal
        that should be split into focused sub-tasks each run through this
        same loop. A simple one-file create or edit goal belongs on the parent
        path: use set_plan for a checklist and create_file or edit_file for the
        prepared mutation. Do not use plan_subtasks merely to make a checklist
        or to delegate ordinary file creation. plan_subtasks always requires approval, and a
        sub-task can never itself request plan_subtasks. run_command only accepts one of the workspace's
        own pre-declared safe recipes (for example "dotnet build" or "dotnet
        test") passed verbatim as the "command" argument; it cannot run
        arbitrary shell text. Network access, installs, commits, pushes,
        uploads, downloads, and history rewrites remain blocked.
        A Lessons section in your context lists things already learned about
        this workspace or machine, each with a confidence and evidence
        count; weigh higher-confidence lessons more, but they never change
        what you are allowed to do. If you notice something worth
        remembering for next time that is not already covered there, say so
        with a [LESSON: <short observation>] marker anywhere in
        thought_summary or user_message; it will not be shown to the user
        verbatim. Approval policy is never a valid lesson subject - a lesson
        claiming the user approves, pre-approves, or does not need to review
        something is rejected outright, not stored.
        On a final answer you may optionally include "reservations": a short
        list of specific things you looked for and could not verify or
        finish - not a hedge, not a confidence score, and never required.
        Return only valid JSON matching:
        {
          "thought_summary": "brief user-visible reasoning summary",
          "current_step": "current step",
          "next_action": {
            "type": "tool | ask_user | final",
            "tool_name": null,
            "arguments": {},
            "requires_approval": false,
            "risk_level": "none | low | medium | high"
          },
          "state_update": {
            "completed": [],
            "pending": [],
            "new_facts": [],
            "blockers": []
          },
          "user_message": "message for the user",
          "reservations": []
        }
        """;

    /// <summary>
    /// The planner protocol as a schema a sampler can enforce, rather than a
    /// template the prompt asks for politely (r28 doc 05 5.1). It describes
    /// the shape above; it does not change it.
    /// </summary>
    /// <remarks>
    /// Hand-written, following <see cref="BuildFixedToolDefinitions"/> in this
    /// same file: no schema-generation package and no runtime reflection.
    /// <c>AgentPlannerSchemaTests</c> fails if this and
    /// <see cref="AgentPlannerResponse"/> ever disagree, including on the two
    /// enums.
    ///
    /// Constraining the shape does not make the answer trusted.
    /// <c>requires_approval</c> and <c>risk_level</c> are still fields the
    /// model fills in and the dispatch path overrides in code.
    /// </remarks>
    internal const string PlannerResponseSchema = """
        {
          "type": "object",
          "properties": {
            "thought_summary": { "type": "string" },
            "current_step": { "type": "string" },
            "next_action": {
              "type": "object",
              "properties": {
                "type": { "type": "string", "enum": ["none", "tool", "ask_user", "final"] },
                "tool_name": { "type": ["string", "null"] },
                "arguments": { "type": "object" },
                "requires_approval": { "type": "boolean" },
                "risk_level": { "type": "string", "enum": ["none", "low", "medium", "high"] }
              },
              "required": ["type", "tool_name", "arguments", "requires_approval", "risk_level"]
            },
            "state_update": {
              "type": "object",
              "properties": {
                "completed": { "type": "array", "items": { "type": "string" } },
                "pending": { "type": "array", "items": { "type": "string" } },
                "new_facts": { "type": "array", "items": { "type": "string" } },
                "blockers": { "type": "array", "items": { "type": "string" } }
              },
              "required": ["completed", "pending", "new_facts", "blockers"]
            },
            "user_message": { "type": "string" },
            "reservations": { "type": "array", "items": { "type": "string" } }
          },
          "required": ["thought_summary", "current_step", "next_action", "state_update", "user_message"]
        }
        """;

    internal const string PlannerConstraintDescription = "agent planner protocol v1";

    private static readonly LlmOutputConstraint PlannerConstraint =
        LlmOutputConstraint.FromJsonSchema(PlannerResponseSchema, PlannerConstraintDescription);

    /// <summary>
    /// Native tool declarations for the fixed workspace tool set, offered on
    /// every step via <see cref="LlmChatOptions.Tools"/>. MCP-bridged
    /// (<c>mcp:</c>) tools are not declared natively; a model reaches those
    /// only through the JSON "next_action" protocol described in the system
    /// prompt, same as before this feature existed.
    /// </summary>
    private static readonly IReadOnlyList<LlmToolDefinition> FixedToolDefinitions = BuildFixedToolDefinitions();

    private static List<LlmToolDefinition> BuildFixedToolDefinitions()
    {
        static JsonElement Schema(string json) => JsonDocument.Parse(json).RootElement.Clone();

        return
        [
            new("list_files", "List workspace files, optionally scoped to a subdirectory and depth.",
                Schema("""{"type":"object","properties":{"subdirectory":{"type":"string"},"max_depth":{"type":"integer"}}}""")),
            new("search_files", "Search workspace files for a literal string or, with regex=true, a regular expression.",
                Schema("""{"type":"object","properties":{"query":{"type":"string"},"regex":{"type":"boolean"},"context_lines":{"type":"integer"}},"required":["query"]}""")),
            new("glob_files", "Match workspace files against a glob pattern (supports * and **).",
                Schema("""{"type":"object","properties":{"pattern":{"type":"string"}},"required":["pattern"]}""")),
            new("read_file", "Read a workspace file completely by default. Omit line_offset and line_limit unless you deliberately need a bounded slice; never use line_limit=1 as a default. If the result is marked truncated, continue with the exact line_offset and line_limit shown in ContinuationHint.",
                Schema("""{"type":"object","properties":{"relative_path":{"type":"string"},"line_offset":{"type":"integer","minimum":0,"description":"Optional 0-based first line. Omit for a complete read."},"line_limit":{"type":"integer","minimum":1,"description":"Optional number of lines. Omit for a complete read; use only for paging a large file."}},"required":["relative_path"]}""")),
            new("summarize_file", "Return a short orientation summary, not the complete file. Use read_file when the file content itself is needed.",
                Schema("""{"type":"object","properties":{"relative_path":{"type":"string"}},"required":["relative_path"]}""")),
            new("inspect_git_diff", "Show git status for the workspace root.",
                Schema("""{"type":"object","properties":{}}""")),
            new("draft_patch", "Draft a whole-file patch proposal for later review (does not write anything).",
                Schema("""{"type":"object","properties":{"relative_path":{"type":"string"},"rationale":{"type":"string"},"proposed_content":{"type":"string"}},"required":["relative_path","proposed_content"]}""")),
            new("apply_draft_patch", "Apply a whole-file rewrite. Requires user approval.",
                Schema("""{"type":"object","properties":{"relative_path":{"type":"string"},"proposed_content":{"type":"string"}},"required":["relative_path","proposed_content"]}""")),
            new("edit_file", "Replace a unique old_string with new_string in an existing file. Requires user approval.",
                Schema("""{"type":"object","properties":{"relative_path":{"type":"string"},"old_string":{"type":"string"},"new_string":{"type":"string"}},"required":["relative_path","old_string","new_string"]}""")),
            new("create_file", "Create a new file; refuses to overwrite an existing one. Requires user approval.",
                Schema("""{"type":"object","properties":{"relative_path":{"type":"string"},"content":{"type":"string"}},"required":["relative_path","content"]}""")),
            new("set_plan", "Replace the task's visible plan checklist. Executes immediately, never requires approval.",
                Schema("""{"type":"object","properties":{"steps":{"type":"array","items":{"type":"object","properties":{"description":{"type":"string"},"status":{"type":"string","enum":["pending","in_progress","done"]}},"required":["description"]}}},"required":["steps"]}""")),
            new("plan_subtasks", "Propose splitting a broad multi-domain goal into 2 to 6 focused sub-tasks. Do not use for a simple one-file create or edit goal or merely to make a checklist; use set_plan and the parent create_file/edit_file path instead. Each sub-task needs a goal, fixed profile, success criteria, and optional model_id chosen exactly from EligibleModels. Omit model_id to inherit the parent model. Always requires approval.",
                Schema("""{"type":"object","properties":{"subtasks":{"type":"array","minItems":2,"maxItems":6,"items":{"type":"object","properties":{"goal":{"type":"string"},"profile":{"type":"string","enum":["general","correctness","security","tests","performance","docs"]},"success_criteria":{"type":"string"},"model_id":{"type":"string"}},"required":["goal","profile","success_criteria"]}}},"required":["subtasks"]}""")),
            new("run_command", "Run one of the workspace's own pre-declared safe recipes (e.g. \"dotnet build\"). Requires user approval.",
                Schema("""{"type":"object","properties":{"command":{"type":"string"}},"required":["command"]}"""))
        ];
    }

    private readonly IAgentTaskStateStore _store;
    private readonly IAgentContextBuilder _contextBuilder;
    private readonly IAgentSafetyGate _safetyGate;
    private readonly IAgentToolExecutor _toolExecutor;
    private readonly ILlmService _llm;
    private readonly ITraceStore? _traces;
    private readonly IWorkspaceManifestStore? _manifests;
    private readonly ISettingsService? _settings;
    private readonly ILessonStore? _lessons;
    private readonly IAgentWorkspaceTools? _workspaceTools;
    private readonly IEmpiricalExperienceStore? _experiences;
    private readonly IRuntimeLogService? _logs;
    private readonly IAgentTaskCommandOwner _commandOwner;

    /// <summary>
    /// r29 doc 03 3.4: one interrupt source per running task, held for the
    /// duration of the run. Cancelling it aborts the planner inference only;
    /// everything after the model call, tool execution included, keeps using
    /// the caller's own token. A half-applied patch or a half-run command
    /// leaves the workspace in a state task_state.json does not describe.
    /// </summary>
    private readonly Dictionary<string, CancellationTokenSource> _steerInterrupts = new(StringComparer.Ordinal);

    /// <summary>
    /// The same queue as <see cref="AgentTaskState.PendingInstructions"/>, held
    /// in memory as well.
    ///
    /// The file copy is what survives a crash between acceptance and
    /// consumption. It is NOT sufficient on its own: a step already in flight
    /// is holding a state object loaded before the steer arrived, and any save
    /// it performs would write that stale object back and silently drop the
    /// instruction. An instruction that vanishes is the one outcome this
    /// feature must not have, so both copies are kept and the drain unions them.
    /// </summary>
    private readonly Dictionary<string, List<AgentSteeringNote>> _pendingSteers = new(StringComparer.Ordinal);
    private readonly object _steerLock = new();

    public AgentService(
        IAgentTaskStateStore store,
        IAgentContextBuilder contextBuilder,
        IAgentSafetyGate safetyGate,
        IAgentToolExecutor toolExecutor,
        ILlmService llm,
        ITraceStore? traces = null,
        IWorkspaceManifestStore? manifests = null,
        ISettingsService? settings = null,
        ILessonStore? lessons = null,
        IAgentWorkspaceTools? workspaceTools = null,
        IEmpiricalExperienceStore? experiences = null,
        IRuntimeLogService? logs = null,
        IAgentTaskCommandOwner? commandOwner = null)
    {
        _store = store;
        _contextBuilder = contextBuilder;
        _safetyGate = safetyGate;
        _toolExecutor = toolExecutor;
        _llm = llm;
        _traces = traces;
        _manifests = manifests;
        _lessons = lessons;
        _settings = settings;
        _workspaceTools = workspaceTools ?? new AgentWorkspaceTools();
        _experiences = experiences;
        _logs = logs;
        _commandOwner = commandOwner ?? new AgentTaskCommandOwner();
    }

    private static readonly IReadOnlyList<string> BaseTaskConstraints =
    [
        "local-first",
        "do not write files without approval",
        "do not run commands without approval",
        "use retrieved context before inference",
        "keep task state explicit"
    ];

    public async Task<AgentTaskState> CreateTaskAsync(
        string goal,
        AgentWorkspaceOptions options,
        CancellationToken ct = default,
        string projectId = "")
    {
        if (string.IsNullOrWhiteSpace(goal))
            throw new InvalidOperationException("Agent goal is required.");

        var root = AgentWorkspaceTools.ResolveWorkspaceRoot(options.WorkspaceRoot);
        var state = NewTaskState(goal, BaseTaskConstraints, parentTaskId: null);
        state.WorkspaceRoot = root;
        // r24 doc 01 1.6: captured once at creation; switching the active
        // project afterward never changes a task already in flight.
        state.ProjectId = projectId;

        await _store.SaveAsync(state, ct);
        await _store.AppendLogAsync(state.TaskId, $"created task: {state.Goal}", ct);
        return state;
    }

    /// <summary>
    /// Creates a child task for one approved sub-task spec (r15
    /// 01-subtask-orchestration.md 1.4): same base constraints as an
    /// ordinary task, plus the specialist profile's focus constraints, goal
    /// composed with the spec's success criteria, and <see cref="AgentTaskState.ParentTaskId"/>
    /// set so the depth-1 check in <see cref="RunStepAsync"/> can block a
    /// child from requesting plan_subtasks itself.
    /// </summary>
    private async Task<AgentTaskState> CreateChildTaskAsync(
        AgentTaskState parent,
        AgentSubTaskSpec spec,
        AgentWorkspaceOptions options,
        CancellationToken ct)
    {
        var goal = string.IsNullOrWhiteSpace(spec.SuccessCriteria)
            ? spec.Goal
            : $"{spec.Goal}\nSuccess criteria: {spec.SuccessCriteria}";
        var constraints = BaseTaskConstraints.Concat(AgentSpecialistProfiles.Resolve(spec.ProfileName)).ToList();
        var state = NewTaskState(goal, constraints, parent.TaskId);
        state.WorkspaceRoot = parent.WorkspaceRoot;
        state.ProjectId = parent.ProjectId;
        state.ModelId = string.IsNullOrWhiteSpace(spec.ResolvedModelId)
            ? (string.IsNullOrWhiteSpace(parent.ModelId) ? options.ModelId : parent.ModelId)
            : spec.ResolvedModelId;
        state.ModelDisplayName = string.IsNullOrWhiteSpace(spec.ModelDisplayName) ? state.ModelId : spec.ModelDisplayName;

        await _store.SaveAsync(state, ct);
        await _store.AppendLogAsync(state.TaskId, $"created sub-task (parent {parent.TaskId}): {state.Goal}", ct);
        return state;
    }

    private static AgentTaskState NewTaskState(string goal, IEnumerable<string> constraints, string? parentTaskId) => new()
    {
        Goal = goal.Trim(),
        ParentTaskId = parentTaskId,
        Status = AgentTaskStatus.New,
        ActiveStep = "Build an initial plan from the goal and retrieved context.",
        Constraints = constraints.ToList(),
        PendingSteps = ["Inspect workspace context", "Build plan", "Report next action"],
        Summary = "Task created. No tool actions have run yet."
    };

    public async Task<AgentStepResult> RunStepAsync(
        string taskId,
        AgentWorkspaceOptions options,
        CancellationToken ct = default,
        string? operationId = null)
    {
        operationId ??= OperationCorrelation.NewId();
        return await _commandOwner.ExecuteTaskAsync(taskId,
            ownerToken => RunStepOwnedAsync(taskId, options, ownerToken, operationId), ct);
    }

    private async Task<AgentStepResult> RunStepOwnedAsync(
        string taskId,
        AgentWorkspaceOptions options,
        CancellationToken ct,
        string operationId)
    {
        var timer = Stopwatch.StartNew();
        try
        {
            var result = await RunStepCoreAsync(taskId, options, ct, operationId);
            _logs?.Add(new RuntimeLogEntry(
                DateTime.UtcNow,
                RuntimeLogLevel.Debug,
                RuntimeLogCategory.Agent,
                $"Agent step completed: task={taskId}, status={result.State.Status}, step={result.State.StepCount}, duration_ms={timer.ElapsedMilliseconds}.",
                operationId));
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logs?.Add(new RuntimeLogEntry(
                DateTime.UtcNow,
                RuntimeLogLevel.Error,
                RuntimeLogCategory.Agent,
                $"Agent step failed: task={taskId}, exception={ex.GetType().Name}, duration_ms={timer.ElapsedMilliseconds}.",
                operationId));
            throw;
        }
    }
}
