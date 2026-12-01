# Disposition Record: Review Round 23 (r23)

- **Review Period**: July 2026
- **Release Target**: `0.30.0-alpha` (finalized at PR #1, merge commit `c398e43`)
- **Disposition Status**: Provisional (pending independent maintainer verification)
- **Recorded Date**: 2026-11-02

## 1. Architectural Decisions Extracted

The following architectural decisions have been extracted from Round 23 into standalone Architecture Decision Records:

- [`ADR-0043: Agent Run Ledger Projection and One-Click Task Rewind`](ADR-0043-agent-run-ledger-and-task-rewind.md)
  - Extracted from `docs/review/archived/r23/01-run-ledger-and-revert.md`.
  - Establishes pre-image capture for file mutations, `AgentRunLedgerBuilder` projection of complete run footprints, the Changes workbench tab, and atomic reverse-order task rewind (`RevertTaskAsync`).
- [`ADR-0044: Workspace Boundary Containment and Cryptographic Approval Fingerprinting`](ADR-0044-workspace-boundary-containment-and-approval-fingerprinting.md)
  - Extracted from `docs/review/archived/r23/03-workspace-policy.md` and `04-hard-limits-and-evidence.md`.
  - Establishes SHA-256 approval fingerprinting on pending tool actions, deterministic `WorkspacePolicy` (Read, Write, and Never rules), and filtering of stated lessons claiming approval policy.

## 2. Audit Trail and Contemporary Commit Mapping

- **Archived Documentation Sources**:
  - `docs/review/archived/r23/README.md`: Theme overview ("trust you can operate"), active trust mechanisms, and external review integration.
  - `docs/review/archived/r23/01-run-ledger-and-revert.md`: Specifications for ledger projection, pre-image capture, and one-click task rollback.
  - `docs/review/archived/r23/02-plan-transparency.md`: Plan-approval checkpoints, plan revisions, and context receipt expansion.
  - `docs/review/archived/r23/03-workspace-policy.md`: Bounded workspace containment policies (read/write/never).
  - `docs/review/archived/r23/04-hard-limits-and-evidence.md`: Approval fingerprinting, stated lesson safety filtering, and Scenarios 14-17.
  - `docs/review/archived/r23/05-security-review-split.md`: Reorganization of security review documentation.
  - `docs/review/archived/r23/06-roadmap.md`: Delivery roadmap, test criteria, and explicit rejections.
- **Key Implementation Commits Checked**:
  - `9161490`: `Add r23 spec pack, PR workflow docs, and skill refresh` (2026-07-25)
  - `046d4f8`: `r23 4.1: bind approval fingerprint to the pending action` (2026-07-25)
  - `f66fdc4`: `r23 1.1: add AgentRunLedgerBuilder, a pure projection of a run's footprint` (2026-07-25)
  - `cb3cd82`: `r23 1.3: add AgentPatchReviewService.RevertTaskAsync (Task Rewind)` (2026-07-25)
  - `5175501`: `r23 1.2/1.4: Changes view and Rewind run UI` (2026-07-25)
  - `21b5260`: `r23 3.1-3.5: workspace policy (deterministic read/write/never narrowing)` (2026-07-25)
  - `1b5cb4c`: `r23 4.2: reject stated lessons that claim approval policy` (2026-07-25)
  - `7dd1c9c`: `r23 4.3-4.6: scenarios 14, 15, 17 and the forbid_active_lesson_matching check` (2026-07-25)
  - `068135c`: `r23 2.1-2.3: plan-approval checkpoint, visible plan revisions, reservations` (2026-07-25)
  - `350b4c4`: `r23 2.4-2.5: split out a dedicated context receipt expander, doc 02` (2026-07-25)
  - `3653e36`: `r23 close-out: v0.30.0-alpha, changelog, and spec archive` (2026-07-25)
  - `c398e43`: `Merge pull request #1 from MortisDei/r23/round` (2026-07-25)

## 3. Durable Non-ADR Knowledge and Permanent Placement

The following durable engineering knowledge from Round 23 is preserved across active documentation:

- **Plan-Approval Checkpoints**: Agents generating structured execution plans can pause for explicit user confirmation before executing any subtasks; documented in [`docs/agent.md`](../agent.md).
- **Context Receipt Inspection**: Surfacing the full context receipt expander in the workbench to reveal exact prompt token counts, injected memory IDs, and retrieval scores; documented in [`docs/features.md`](../features.md).
- **Security Documentation Restructuring**: Split monolithic security documentation into distinct files: security posture, review history, and roadmap; documented in [`docs/security-review.md`](../security-review.md).

## 4. Unresolved Questions and Historical Gaps

- None identified. Full run ledger, task rewind, and approval fingerprinting verified in `0.30.0-alpha`.

## 5. Provisional Retirement Assessment

- **Archive Directory**: `docs/review/archived/r23/`
- **Assessment**: The run ledger, rollback semantics, workspace policy, and approval fingerprinting are fully codified in ADR-0043, ADR-0044, and active documentation. The archive remains intact and will be scheduled for retirement only after independent maintainer review.
