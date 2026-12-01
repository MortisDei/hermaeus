# ADR-0049: Dedicated FIFO Agent Review Queue and Decoupled Workbench

- **Status**: Accepted
- **Decision Date**: 2026-07-31
- **Recorded Date**: 2026-11-02 (retrospective reconstruction)

## Context and Problem

In early versions of the Agent workbench, approval gating was implemented as a synchronous, single-item modal blocker. When an agent requested permission to edit a file or execute a shell command, the entire workbench UI locked onto that single request. 

As subtask orchestration (ADR-0038) and multi-step tasks matured, this modal model broke down. If an agent generated multiple patch proposals or hit several approval gates across subtasks, requests clobbered each other or queued invisibly. Users could not see how many actions were pending, could not review actions out of sequence, could not inspect the ongoing task transcript while an approval was pending, and could not dismiss stale or superseded approval requests.

## Options Considered

1. *Retain single-item modal prompts*: Continue presenting modal confirmation dialogs one at a time. Rejected because modal dialogs prevent users from consulting earlier transcript steps or checking workspace files before approving.
2. *Automatic batch auto-approval*: Automatically approve sequential low-risk actions. Strictly rejected as a violation of non-negotiable security invariants (ADR-0004).
3. *Dedicated prioritized FIFO review queue and decoupled workbench*: Architect an explicit review queue (`AgentReviewQueue`) separating background agent execution state from user decision interfaces. Present pending actions in a dedicated review strip with diff inspection, stale request dismissal, and batch processing options while keeping the workbench fully interactive.

## Decision

The project implemented a dedicated FIFO review queue in `Hermaeus.Agent`:

1. **Explicit Review Queue (`AgentReviewQueue`)**:
   - Gated tool actions enter an explicit, prioritized FIFO decision queue rather than triggering modal popups.
   - Each queue item encapsulates: unique action ID, cryptographic approval fingerprint (ADR-0044), tool name, target file path, unified diff, deterministic risk level, and timestamp.
2. **Dedicated Review Strip in Workbench UI**:
   - The workbench presents an interactive review strip displaying all pending authorizations with queue depth indicators (e.g. "3 actions waiting for review").
   - Users can expand any item to inspect side-by-side or unified syntax-highlighted diffs before acting.
3. **Decoupled Workbench Interaction**:
   - While actions await review, the rest of the workbench remains completely responsive: users can scroll transcripts, inspect task trees, check logs, or view the run ledger.
   - Users can dismiss stale approval requests if a subtask was canceled or re-planned.
4. **Batch Review Capabilities**:
   - Supports safe batch operations: "Approve All" and "Reject All" (requiring explicit bulk confirmation), accelerating review for multi-file refactoring runs without bypassing individual risk classification.

## Rationale

Decoupling the review queue from the execution thread respects the user's agency. An engineer supervising an agent needs to review code changes with the same diligence as a pull request: inspecting context, checking diffs, and understanding the sequence of modifications without being forced to click through blocking popups.

Modeling approvals as a first-class queue provides structural transparency, prevents lost approval states, and supports complex multi-task workflows cleanly.

## Consequences

### Positive
- Users can review multiple pending actions with full visibility of queue depth and net changes.
- The workbench remains completely responsive and readable while approvals are pending.
- Stale or orphaned approval requests can be dismissed cleanly.

### Negative / Trade-offs
- Managing an asynchronous queue requires robust state synchronization between UI view models and background agent runners.
- Batch approvals require careful safeguard warnings to ensure users do not accidentally authorize risky commands in bulk.

## Evidence

- Implemented and verified in release `v0.33.0-alpha`, delivering the review queue and workbench decoupling.
- Unit tests in `AgentReviewQueueTests` verified FIFO queue ordering, fingerprint validation on queue dequeue, and dismissal state handling.

## Related ADRs

- ADR-0004: Supervised Agent Safety Architecture (approval gates)
- ADR-0024: Autonomous Multi-Step Agent Loop and Transcript Journaling (agent loop)
- ADR-0038: Hierarchical Subtask Orchestration and Transcript Isolation (subtask approvals)
- ADR-0044: Workspace Boundary Containment and Cryptographic Approval Fingerprinting (approval fingerprints)
