# ADR-0027: Human-in-the-Loop Interaction Channel and Failure Escalation

- **Status**: Accepted
- **Decision Date**: 2026-07-10
- **Recorded Date**: 2026-11-02 (retrospective reconstruction)

## Context and Problem

The initial autonomous agent loop (ADR-0024) introduced two major interaction and lifecycle defects:

1. **Missing User-Reply Feedback**: When an agent executed `ask_user`, the task transitioned to `WaitingForUser`, but there was no mechanism for the user to provide an answer. Manual stepping merely resent the identical prompt context to the model, leading to repeated identical inquiries.
2. **Stranded Tasks and Missing Terminal Failure**: Tasks could never reach the `Failed` status. If a model returned invalid JSON, threw unhandled parser exceptions, or hit communication errors, the task remained perpetually in `Running`. Furthermore, when an autonomous run exhausted its maximum step budget, it halted silently without explaining why or updating its status.
3. **Transcript Gaps for Approved Actions**: When a user approved a gated tool action, the tool executed and stored results in the temporary tool list, but never appended an entry to `transcript.jsonl`. Consequently, the most impactful actions aged out of the context window while trivial read-only actions remained preserved.

## Options Considered

1. *Ad-hoc UI chat routing*: Route agent inquiries into the main chat interface. Rejected because agent tasks are scoped to independent workspaces, transcripts, and execution contexts; mixing agent questions into general chat breaks task encapsulation.
2. *Indefinite looping with silent retries*: Continue retrying failed steps automatically until successful. Rejected because unparseable model outputs or broken tools lead to infinite token-burning loops.
3. *Structured user-reply channel with deterministic failure escalation*: Add explicit `AppendUserReplyAsync` API, record user replies as first-class transcript entries, enforce deterministic failure thresholds, and capture approved actions in transcripts.

## Decision

The project implemented a robust user interaction channel and deterministic failure escalation in `Hermaeus.Agent`:

1. **User-Reply Channel (`AppendUserReplyAsync`)**:
   - `IAgentService` provides an explicit method to deliver answers to waiting tasks.
   - Requires `Status == WaitingForUser` and ensures no pending approval action exists (user replies cannot substitute for tool approvals).
   - Appends a first-class `user`-role entry to `transcript.jsonl` and transitions task status to `Running`.
   - The workbench UI displays a reply input box and automatically resumes the loop upon submission.
2. **Deterministic Failure Escalation (`ConsecutiveStepErrors`)**:
   - Added `ConsecutiveStepErrors` tracking to `AgentTaskState`.
   - A single JSON parsing or formatting error generates a synthetic clarifying prompt and increments the counter, rather than crashing the loop.
   - If `ConsecutiveStepErrors >= 3`, the task transitions to `Failed` with an explicit blocker recorded in state and transcript. Valid responses reset the counter to zero.
3. **Safe Exception and Budget Transitions**:
   - Unhandled transport or executor exceptions set `Status = WaitingForUser` with detailed diagnostic notes before rethrowing, preventing stranded `Running` states.
   - When the loop reaches `AgentSettings.MaxAutoSteps`, it appends a budget exhaustion note and transitions to `WaitingForUser`.
4. **Complete Approved Action Journaling**:
   - Approved tool executions immediately append structured result entries to `transcript.jsonl`, ensuring the model retains full visibility of permitted modifications in subsequent turns.

## Rationale

An agent that asks questions without receiving answers is unusable in practice. Recording user replies directly into the task transcript maintains clear conversational context and keeps prompts compact.

Deterministic error thresholds prevent infinite execution loops while tolerating occasional transient formatting glitches. Ensuring that tasks always reach explicit terminal or paused states (`Failed` or `WaitingForUser`) eliminates confusing zombie tasks and provides honest status feedback.

## Consequences

### Positive
- Users can answer agent questions directly in the workbench, and the loop seamlessly resumes.
- Model formatting failures fail gracefully after bounded retries rather than hanging indefinitely.
- Transcripts faithfully represent the complete history of both approved actions and user clarifications.

### Negative / Trade-offs
- The agent loop requires more state-transition validation logic to prevent race conditions between replies and approvals.
- Step-budget exhaustion requires user intervention to extend or complete.

## Evidence

- Unit tests verified that `AppendUserReplyAsync` rejects submission when tool approvals are pending and correctly transitions task status.
- Integration tests verified that three consecutive malformed model outputs transition the task to `Failed` with diagnostic blockers recorded in state.
- Automated tests confirmed that approved tool executions append entries to `transcript.jsonl`.

## Related ADRs

- ADR-0004: Supervised Agent Safety Architecture (approval gates)
- ADR-0024: Autonomous Multi-Step Agent Loop and Transcript Journaling (execution loop)
- ADR-0028: Lesson Contradiction Resolution and Terminal Outcome Learning (terminal states enabling learning)
