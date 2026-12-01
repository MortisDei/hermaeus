# Disposition Record: Review Round 13 (r13)

- **Review Period**: July 2026
- **Release Target**: `0.18.0-alpha` (finalized at commit `1da9a6e`)
- **Disposition Status**: Provisional (pending independent maintainer verification)
- **Recorded Date**: 2026-11-02

## 1. Architectural Decisions Extracted

The following architectural decisions have been extracted from Round 13 into standalone Architecture Decision Records:

- [`ADR-0036: Flat Model Directory Organization and Hardware Fit Estimation`](ADR-0036-model-directory-organization-and-hardware-fit-estimation.md)
  - Extracted from `docs/review/archived/r13/01-system-truth.md`, `02-model-library.md`, and `03-hugging-face.md`.
  - Establishes flat model directory structures (`ModelFolderOrganizer`), metadata manifest persistence (`ModelManifestStore`), native system memory probing via `GlobalMemoryStatusEx` and DXGI, and preflight VRAM fit estimation (`ModelFitEstimator`).

## 2. Audit Trail and Contemporary Commit Mapping

- **Archived Documentation Sources**:
  - `docs/review/archived/r13/README.md`: Model library theme, hardware truth on Windows, and Hugging Face integration requirements.
  - `docs/review/archived/r13/01-system-truth.md`: Specification for `GlobalMemoryStatusEx` P/Invoke, `OsNameFormatter`, CPU thread counting, and DXGI GPU discovery.
  - `docs/review/archived/r13/02-model-library.md`: Model cards redesign, scroll hit-testing fixes, auto-tune lifting, and flat directory organization.
  - `docs/review/archived/r13/03-hugging-face.md`: Read-only Hugging Face metadata queries, update checker, and privacy audit tests.
  - `docs/review/archived/r13/04-chat-sampling.md`: Sampling flyout controls and per-conversation generation parameters.
  - `docs/review/archived/r13/05-roadmap.md`: Delivery roadmap, test criteria, and explicit rejections.
- **Key Implementation Commits Checked**:
  - `efe874d`: `docs(review): r13 pack - model library, hardware truth, HF integration` (2026-07-18)
  - `1da9a6e`: `Implement r13 in full: model library, hardware truth, HF integration (v0.18.0-alpha)` (2026-07-18)
  - `3349e05`: `Fix Save Config clearing the selected model on the Services page` (2026-07-18)

## 3. Durable Non-ADR Knowledge and Permanent Placement

The following durable engineering knowledge from Round 13 is preserved across active documentation:

- **Per-Model Sampling Flyout**: Chat sampling parameters (temperature, top_p, presence penalty, max tokens) decoupled from global settings, permitting per-model overrides via flyout controls; documented in [`docs/features.md`](../features.md).
- **Safe Directory Reorganization**: Manifest-driven model migration ensures that renaming nested directories does not break existing service configurations or active conversation links; documented in [`docs/features.md`](../features.md).
- **Privacy Audit for External Model Hubs**: Architectural rule that queries to Hugging Face Hub must never transmit user data, telemetry, or file contents, restricted strictly to public repository metadata lookups; documented in [`docs/security-review.md`](../security-review.md).

## 4. Unresolved Questions and Historical Gaps

- **KV-Cache Context Memory Gap**: Fit estimation in r13 weighed only raw model file weights against VRAM, ignoring context size; this was prioritized for formalization in Round 17.

## 5. Provisional Retirement Assessment

- **Archive Directory**: `docs/review/archived/r13/`
- **Assessment**: Model organization contracts and hardware fit mechanics are fully captured in ADR-0036 and permanent documentation. The archive remains intact and will be scheduled for retirement only after independent maintainer review.
