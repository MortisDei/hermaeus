# Disposition Record: Review Round 14 (r14)

- **Review Period**: July 2026
- **Release Target**: `0.19.0-alpha` (finalized at commit `fb74681`)
- **Disposition Status**: Provisional (pending independent maintainer verification)
- **Recorded Date**: 2026-11-02

## 1. Architectural Decisions Extracted

The following architectural decisions have been extracted from Round 14 into standalone Architecture Decision Records:

- [`ADR-0037: Hardware-Aware GPU Runtime Selection and Single-Tenant Context Allocation`](ADR-0037-hardware-aware-gpu-runtime-selection.md)
  - Extracted from `docs/review/archived/r14/01-gpu-runtime.md`, `02-serving-defaults.md`, and `04-latency-truth.md`.
  - Establishes `LlamaRuntimeVariant` automatic selection (CUDA for NVIDIA, Vulkan for AMD/Intel, CPU fallback), `--parallel 1` single-slot allocation, `--cache-reuse 256` KV caching, and prompt evaluation phase reporting.

## 2. Audit Trail and Contemporary Commit Mapping

- **Archived Documentation Sources**:
  - `docs/review/archived/r14/README.md`: "Fast by default" theme, CPU-only diagnosis, and latency breakdown.
  - `docs/review/archived/r14/01-gpu-runtime.md`: Specification for variant selection, CUDA companion archives, and execution verification.
  - `docs/review/archived/r14/02-serving-defaults.md`: Slots default to 1, `--parallel 1`, and prompt cache reuse flags.
  - `docs/review/archived/r14/03-update-hygiene.md`: Safe in-place runtime updates without process locks.
  - `docs/review/archived/r14/04-latency-truth.md`: Prompt evaluation latency tracking and `ChatStreamingPhase` UI states.
  - `docs/review/archived/r14/05-roadmap.md`: Delivery roadmap, test criteria, and explicit rejections.
- **Key Implementation Commits Checked**:
  - `c19e29c`: `docs(review): r14 pack - GPU runtime, serving defaults, update hygiene, latency truth` (2026-07-18)
  - `7c6f61f`: `docs(review): point r14 README at the pack location` (2026-07-18)
  - `fb74681`: `Implement r14 in full: fast by default (v0.19.0-alpha)` (2026-07-18)
  - `d77691c`: `Fix chat streaming, scroll, drag-select, Enter-to-send, and add single-instance guard` (2026-07-18)

## 3. Durable Non-ADR Knowledge and Permanent Placement

The following durable engineering knowledge from Round 14 is preserved across active documentation:

- **Desktop Single-Instance Guard**: Contemporary commit `d77691c` introduced a named mutex single-instance check on desktop startup to prevent multiple instances from opening the same data root simultaneously; documented in [`docs/architecture.md`](../architecture.md).
- **Latency Truth Transparency**: Chat send pipelines distinguish prompt evaluation time from token generation time, ensuring users see progress during large prompt ingestion rather than perceived freezes; documented in [`docs/features.md`](../features.md).
- **In-Place Runtime Update Safety**: Active runtime processes are stopped cleanly before extracting updated binaries to avoid Windows file-locking errors during version upgrades.

## 4. Unresolved Questions and Historical Gaps

- None identified. Full GPU runtime selection and single-slot allocation verified in `0.19.0-alpha`.

## 5. Provisional Retirement Assessment

- **Archive Directory**: `docs/review/archived/r14/`
- **Assessment**: The GPU runtime selection mechanics, server launch flags, and single-tenant context contracts are fully codified in ADR-0037 and active documentation. The archive remains intact and will be scheduled for retirement only after independent maintainer review.
