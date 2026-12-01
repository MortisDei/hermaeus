# ADR-0038: Hierarchical Subtask Orchestration and Transcript Isolation

- **Status**: Accepted
- **Decision Date**: 2026-07-19
- **Recorded Date**: 2026-11-02 (retrospective reconstruction)

## Context and Problem

Broad or complex engineering goals (such as "prepare this project for release" or "audit test suite coverage and repair failures") rapidly exhausted the agent transcript token budget (`AgentSettings.TranscriptTokenBudget`). As transcript compaction summarized older steps, the language model lost critical detail from earlier turns, wandering into repetitive loops or losing track of the original goal.

Proposals emerged to introduce a "Specialist Agent Router" with multiple parallel autonomous agents. However, on a local-first desktop workstation running a single local model on one GPU, true multi-agent parallelism is impossible. Running four concurrent agents would serialize onto the same GPU queue, executing the same quantized model with different roleplay prompts. The actual bottleneck was context exhaustion, not persona diversity.

## Options Considered

1. *Monolithic context window expansion*: Drastically increase the transcript token budget. Rejected because local model context windows are constrained by hardware VRAM limits, and bloated context slows down inference evaluation speeds quadratically.
2. *Multi-agent process router*: Spawn separate background agent processes with distinct system personas. Rejected because local hardware cannot run concurrent LLM processes without context thrashing, and persona switching does not solve state coordination.
3. *Hierarchical subtask decomposition with isolated execution contexts (`plan_subtasks`)*: Enable a parent task to decompose broad goals into an ordered sequence of discrete subtasks. Each subtask executes through the standard agent loop with its own isolated transcript and step budget, returning concise summary findings to the parent task upon completion.

## Decision

The project implemented hierarchical subtask orchestration in `Hermaeus.Agent`:

1. **Parent-Child Task Model**:
   - Extended `AgentTaskState` with `ParentTaskId`, `SubTaskIds`, and a structured `PlanSteps` collection.
   - Introduced the `plan_subtasks` tool allowing the agent to define sequential, targeted child tasks.
2. **Transcript and State Isolation**:
   - Each subtask runs in its own directory with an independent `transcript.jsonl` journal and dedicated step budget (`MaxAutoSteps`).
   - Detailed tool outputs and execution logs remain encapsulated within the child's transcript, preventing intermediate tool noise from polluting the parent task's context.
3. **Identical Safety Gate Enforcement**:
   - Subtasks observe the exact same `AgentSafetyGate`, path traversal restrictions, and user approval workflows as parent tasks.
   - Gated actions in a subtask pause execution and prompt the user in the workbench; approvals are never bypassed or auto-granted.
4. **Bounded Depth and Resource Limits**:
   - Enforced a strict maximum hierarchy depth of 1: subtasks cannot spawn child subtasks (`plan_subtasks` is disabled for child tasks).
   - Enforced maximum subtask counts per parent to prevent runaway plan proliferation.
5. **Deterministic Failure and Synthesis Semantics**:
   - If a subtask fails or requires user clarification, the parent task transitions to `WaitingForUser` with the failure reason.
   - When all subtasks complete successfully, the parent task synthesizes the collected subtask summaries into a single cohesive final report.

## Rationale

Encapsulating subtasks with isolated transcripts solves the context budget dilemma without expanding prompt sizes. A complex workflow (e.g. search, edit, compile, test) can execute across hundreds of tool calls within child transcripts, while the parent task context receives only the clean, high-level outcome summaries.

Restricting nesting depth to 1 and enforcing identical safety approval gates ensures that hierarchical execution remains completely predictable, auditable, and safe on local hardware.

## Consequences

### Positive
- Large, multi-step engineering tasks complete reliably without burning parent context budgets.
- Intermediate tool outputs are cleanly partitioned into inspectable child task journals.
- Safety approval gates remain fully deterministic and uncompromised across all child executions.

### Negative / Trade-offs
- Orchestrating multiple subtasks sequentially requires multiple round-trip model inference passes.
- Subtask failures pause the parent task and require user guidance to resume or replan.

## Evidence

- Implemented and hardened across releases `v0.20.0-alpha` and `v0.21.0-alpha`.
- Integration tests in `AgentOrchestrationViewModelTests` and agent scenario tests (Scenarios 11, 12, 13) verified subtask depth limits, approval pauses, and transcript isolation.

## Related ADRs

- ADR-0004: Supervised Agent Safety Architecture (approval gates)
- ADR-0024: Autonomous Multi-Step Agent Loop and Transcript Journaling (execution loop)
- ADR-0027: Human-in-the-Loop Interaction Channel and Failure Escalation (failure states)
