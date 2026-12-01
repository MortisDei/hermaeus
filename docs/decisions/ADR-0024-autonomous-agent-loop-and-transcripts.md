# ADR-0024: Autonomous Multi-Step Agent Loop and Transcript Journaling

- **Status**: Accepted
- **Decision Date**: 2026-07-08
- **Recorded Date**: 2026-11-02 (retrospective reconstruction)

## Context and Problem

The initial Agent subsystem operated as a single-step planner (ADR-0004). After every individual step, the user had to manually click "Run step" to invoke the language model again. Furthermore, context retention between steps was severely limited: each turn rebuilt an ephemeral context pack holding only the last five tool results, with each result flattened to JSON and truncated at 4,000 characters. 

When an agent attempted to inspect source files or run diagnostic commands, critical file contents and terminal output fell out of context within two to three turns. Without conversational continuity or an autonomous execution loop, local models could not solve multi-stage programming or debugging tasks.

## Options Considered

1. *Retain single-step manual stepping with increased in-memory history*: Increase the five-result in-memory buffer and character limit while requiring user confirmation for every turn. Rejected because manual stepping fundamentally constrained agent utility, turning routine file exploration into tedious repetitive clicking.
2. *Autonomous loop with durable transcript journaling and token-budgeted compaction*: Implement an autonomous multi-step loop bounded by explicit step budgets and gate pauses. Persist step-by-step assistant reasoning, tool calls, and tool outputs to an append-only `transcript.jsonl` log, sending system prompts, task goals, and a token-budgeted transcript tail to the model.

## Decision

The project implemented an autonomous multi-step agent loop alongside durable transcript journaling:

1. **Autonomous Loop (`RunAsync`)**: `IAgentService` runs steps iteratively until reaching terminal goals (`final`), user questions (`ask_user`), approval-gated actions (`RequiresApproval` or `Blocked`), a configurable maximum auto-step limit (`AgentSettings.MaxAutoSteps`), or cancellation.
2. **Approval Gate Integration**: Autonomous execution automatically pauses whenever a tool action requires approval. It never bypasses approval gates. Once approved by the user, the loop resumes.
3. **Durable Step Transcripts (`transcript.jsonl`)**: Each task maintains an append-only JSONL journal recording task initialization, assistant thoughts, tool calls, tool outputs, and user interactions.
4. **Token-Budgeted Context Compaction**: Prompts assemble the initial context pack and the tail of the transcript within a configurable token budget (`AgentSettings.TranscriptTokenBudget`). Evicted older tool results are summarized into rolling status state, while recent outputs are retained verbatim with clear truncation markers (`[truncated: N of M lines]`).

## Rationale

Autonomous looping transforms the agent from an interactive stepper into an effective assistant capable of navigating directories, inspecting source code, and synthesizing findings without constant intervention.

Persisting full transcripts in `transcript.jsonl` decouples durable history from volatile prompt budgets. Prompt context can be trimmed or summarized dynamically to fit local model context limits while preserving a verifiable audit trail on disk. Storing tool results with tool-specific limits and structured truncation indicators prevents premature amnesia without blowing past token windows.

## Consequences

### Positive
- Tasks involving read-only exploration and multi-file analysis complete in a single user session without repetitive manual intervention.
- Agent reasoning, tool arguments, and execution outputs survive application restarts and can be inspected in full.
- The approval gate remains completely intact: risky operations reliably pause the loop and require explicit user consent.

### Negative / Trade-offs
- Autonomous loops can exhaust local context windows or run into loops if a model repeats failing actions without reaching termination criteria.
- Local inference servers experience longer sustained workloads while multi-step tasks execute.

## Evidence

- Unit and harness test coverage verified autonomous termination on final responses, pause semantics on approval-gated actions, cancellation token handling, and replay from `transcript.jsonl`.
- Long-context task tests confirmed that files exceeding 300 lines can be referenced across multiple subsequent steps via transcript retention.

## Related ADRs

- ADR-0004: Supervised Agent Safety Architecture (established approval gates and initial single-step contract)
- ADR-0010: Shared Context Pack Builder and Uniform Tracing (initial context packing)
- ADR-0025: Native Tool Calling and Protocol Fallback (structured tool invocations in the loop)
- ADR-0027: Human-in-the-Loop Interaction Channel and Failure Escalation (user reply channel and loop failure handling)
