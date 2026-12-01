# Disposition Record: Review Round 22 (r22)

- **Review Period**: July 2026
- **Release Target**: `0.29.0-alpha` (finalized at commit `e6f38c0`)
- **Disposition Status**: Provisional (pending independent maintainer verification)
- **Recorded Date**: 2026-11-02

## 1. Architectural Decisions Extracted

Round 22 focused on presentation credibility, mascot integration, and automated packaging infrastructure ahead of public release rather than introducing new backend architectural layers:
- Codified UI empty-state conventions through the shared `MossEmptyState` component.
- Established tag-driven automated GitHub Releases (`.github/workflows/release.yml`) driven by changelog extraction scripts.

No separate standalone ADR was created for Round 22 to avoid proliferation of trivial documentation.

## 2. Audit Trail and Contemporary Commit Mapping

- **Archived Documentation Sources**:
  - `docs/review/archived/r22/README.md`: Theme overview ("fit for public view"), Moss visibility, and release credibility.
  - `docs/review/archived/r22/01-moss-presence.md`: Design and implementation of `MossEmptyState` control across empty panels.
  - `docs/review/archived/r22/02-tooltips-and-readability.md`: Tooltip audit (icon-only controls require tooltips) and dark mode contrast fixes.
  - `docs/review/archived/r22/03-release-pipeline.md`: Tag-driven GitHub Actions release pipeline, release note extraction, and packaging.
  - `docs/review/archived/r22/04-roadmap.md`: Delivery roadmap, test criteria, and explicit rejections.
- **Key Implementation Commits Checked**:
  - `36ff825`: `Add r22 spec pack (Moss presence, tooltips/readability, release pipeline) and restructure branding/mascot docs` (2026-07-24)
  - `e6f38c0`: `Ship r22: Moss presence, tooltip/readability fixes, and tag-driven releases, v0.29.0-alpha` (2026-07-24)
  - `98b5404`: `Fix missing 0.28.0-alpha changelog heading dropped by the r22 edit` (2026-07-24)
  - `74c0c00`: `Fix Services page silently dropping edits after any settings save, v0.29.1-alpha` (2026-07-24)

## 3. Durable Non-ADR Knowledge and Permanent Placement

The following durable engineering knowledge from Round 22 is preserved across active documentation:

- **Empty State Design Invariant**: All empty views across the application (Chat, Memories, Agent, Benchmarks, RAG) must use the shared `MossEmptyState` control with helpful contextual guidance; codified in [`docs/mascot.md`](../mascot.md) and [`AGENTS.md`](../../AGENTS.md).
- **Icon-Only Control Tooltip Invariant**: Every icon-only button or interactive control must have a descriptive tooltip, enforced by reflection guard tests (`GuardTests`); codified in [`AGENTS.md`](../../AGENTS.md).
- **Tag-Driven Release Contract**: Releases are triggered strictly by git version tags (`v*.*.*`), running automated builds, tests, and packaging scripts (`build.sh`, `scripts/release-notes.sh`); documented in [`docs/packaging.md`](../packaging.md).

## 4. Unresolved Questions and Historical Gaps

- None identified. Full Moss presence and release pipeline verified in `0.29.0-alpha`.

## 5. Provisional Retirement Assessment

- **Archive Directory**: `docs/review/archived/r22/`
- **Assessment**: The UI copy rules, mascot usage guidelines, and release workflows are fully integrated into permanent documentation and CI configurations. The archive remains intact and will be scheduled for retirement only after independent maintainer review.
