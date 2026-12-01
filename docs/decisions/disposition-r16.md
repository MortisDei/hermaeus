# Disposition Record: Review Round 16 (r16)

- **Review Period**: July 2026
- **Release Target**: `0.21.0-alpha` (finalized at commit `ebed9fd`)
- **Disposition Status**: Provisional (pending independent maintainer verification)
- **Recorded Date**: 2026-11-02

## 1. Architectural Decisions Extracted

Round 16 was an audit and hardening round reviewing the implementation of subtask orchestration (r15), memory store integrity, and UI truthfulness. Rather than introducing new architectural layers, it hardened existing contracts:
- Hardened [`ADR-0038: Hierarchical Subtask Orchestration and Transcript Isolation`](ADR-0038-hierarchical-subtask-orchestration-and-transcript-isolation.md) by eliminating stuck-forever task states, ensuring subtask cancellations cleanly transition the parent to `WaitingForUser`, and preventing orphaned child plans.
- Hardened [`ADR-0008: Scoped Memory Store Architecture`](ADR-0008-scoped-memory-unification.md) by enforcing strict exclusion of archived memories (`is_archived = 0`) across both lexical and vector recall, and enforcing true memory expiration filtering based on `expiration_date`.

## 2. Audit Trail and Contemporary Commit Mapping

- **Archived Documentation Sources**:
  - `docs/review/archived/r16/README.md`: Theme overview ("what the app persists, recalls, and displays must be true").
  - `docs/review/archived/r16/01-orchestration-hardening.md`: Cancellation race conditions, child status reconciliation, and workspace identity alignment.
  - `docs/review/archived/r16/02-memory-integrity.md`: Archived memory exclusion, expiry date enforcement, and chat memory marker verification.
  - `docs/review/archived/r16/03-workbench-and-desktop-truth.md`: Task tree UI rendering, status color palettes, and scroll hit-test fixes.
  - `docs/review/archived/r16/04-roadmap.md`: Delivery roadmap, test criteria, and explicit rejections.
- **Key Implementation Commits Checked**:
  - `37d491f`: `docs(review): r16 pack - orchestration hardening, memory integrity, workbench truth` (2026-07-19)
  - `ebed9fd`: `Implement r16 in full: orchestration hardening, memory integrity, workbench truth (v0.21.0-alpha)` (2026-07-19)

## 3. Durable Non-ADR Knowledge and Permanent Placement

The following durable engineering knowledge from Round 16 is preserved across active documentation:

- **Archived Memory Recall Invariant**: Memories marked `is_archived = 1` are strictly excluded from all prompt injection and search pipelines, ensuring that forgotten facts are never resurrected by embedding similarity; documented in [`docs/features.md`](../features.md).
- **Subtask Cancellation State Semantics**: Canceling an active subtask guarantees immediate termination of child execution threads and propagates status to the parent task without leaving dangling active tasks.

## 4. Unresolved Questions and Historical Gaps

- None identified. Full orchestration hardening and memory integrity verified in `0.21.0-alpha`.

## 5. Provisional Retirement Assessment

- **Archive Directory**: `docs/review/archived/r16/`
- **Assessment**: Hardening fixes and memory integrity invariants are fully incorporated into ADR-0008, ADR-0038, and permanent documentation. The archive remains intact and will be scheduled for retirement only after independent maintainer review.
