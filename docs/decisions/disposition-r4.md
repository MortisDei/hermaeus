# Disposition Record: Review Round 4 (r4)

- **Review Period**: July 2026
- **Release Target**: `0.9.44-alpha` (finalized at commit `d7fb646`)
- **Disposition Status**: Provisional (pending independent maintainer verification)
- **Recorded Date**: 2026-11-02

## 1. Architectural Decisions Extracted

The following architectural decisions have been extracted from Round 4 into standalone Architecture Decision Records:

- [`ADR-0027: Human-in-the-Loop Interaction Channel and Failure Escalation`](ADR-0027-agent-interaction-and-failure-escalation.md)
  - Extracted from `docs/review/archived/r4/01-interaction-and-failure-semantics.md`.
  - Establishes the user-reply channel (`AppendUserReplyAsync`), deterministic failure escalation (`ConsecutiveStepErrors`), safe exception transitions to `WaitingForUser`, and complete transcript journaling for approved actions.
- [`ADR-0028: Lesson Contradiction Resolution and Terminal Outcome Learning`](ADR-0028-lesson-contradiction-and-terminal-learning.md)
  - Extracted from `docs/review/archived/r4/02-lessons-v2.md`.
  - Establishes Schema v2 subject-based signatures, mathematical contradiction curves, approval counter-evidence (`CounterOnly`), structured command outcome metadata, and task-terminal goal fingerprinting.

## 2. Audit Trail and Contemporary Commit Mapping

- **Archived Documentation Sources**:
  - `docs/review/archived/r4/README.md`: Overview of feedback channel gaps and lesson contradiction defects.
  - `docs/review/archived/r4/01-interaction-and-failure-semantics.md`: Detailed specification for user-reply, failure states, approved tool transcript capture, and dead code cleanup.
  - `docs/review/archived/r4/02-lessons-v2.md`: Signature redesign, schema migration v2, counter-evidence logic, structured exit codes, and task-terminal learning.
  - `docs/review/archived/r4/03-roadmap.md`: Sequencing, test additions, coverage ratchet, and explicit rejections.
- **Key Implementation Commits**:
  - Audit baseline: commit `107d5d5`.
  - Finalized round release: commit `d7fb646` (`v0.9.44-alpha`).

## 3. Durable Non-ADR Knowledge and Permanent Placement

The following durable engineering knowledge from Round 4 is preserved across active documentation:

- **Dead Code Cleanup**: `ExecuteApprovedToolAsync` was removed in favor of a unified execution and transcript-journaling pipeline in `AppendApprovalAsync`.
- **Chat Global Lesson Read-Only View**: Phase 4 added an optional Memory settings toggle to inject Global-scope lessons as a read-only block in chat system prompts, strictly segregated from `[MEMORY_UPDATE]` and `[MEMORY_FORGET]` markers to prevent chat from mutating the lesson store; documented in [`docs/features.md`](../features.md).
- **Execution Metadata in Tool Results**: Addition of `ExitCode` and `TimedOut` fields to `AgentToolResult` in `Hermaeus.Agent` for robust process outcome evaluation without brittle string scraping.

## 4. Unresolved Questions and Historical Gaps

- None identified. All r4 objectives and deferred r3 items were verified as completed in `0.9.44-alpha`.

## 5. Provisional Retirement Assessment

- **Archive Directory**: `docs/review/archived/r4/`
- **Assessment**: The core interaction and learning repairs are fully codified in ADR-0027, ADR-0028, and active feature documentation. The archive remains intact and will be scheduled for retirement only after independent maintainer review.
