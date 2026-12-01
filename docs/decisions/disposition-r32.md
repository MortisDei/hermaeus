# Disposition Record: Review Round 32 (r32)

- **Review Period**: August-September 2026
- **Release Target**: `0.39.0-beta` (finalized at PR #15, merge commit `c944feb`)
- **Disposition Status**: Provisional (pending independent maintainer verification)
- **Recorded Date**: 2026-11-02

## 1. Architectural Decisions Extracted

The following architectural decisions have been extracted from Round 32 into standalone Architecture Decision Records:

- [`ADR-0054: Whole-Workload Resource Coordination and Adaptive Planning`](ADR-0054-whole-workload-resource-coordination.md)
  - Extracted from `docs/review/archived/r32/01-workload-state-and-admission.md` and `02-bounded-proposals-and-receipts.md`.
  - Establishes `ResourceRegistry` tracking system-wide VRAM and thread pressure, `AdaptiveInferencePlanner` for concurrent workload admission, bounded adaptive proposals, and mandatory immutable Adaptation Receipts.
- [`ADR-0055: Temporal Memory Lineage and Immutable Fact Revision`](ADR-0055-temporal-memory-lineage-and-fact-revision.md)
  - Extracted from `docs/review/archived/r32/04-temporal-memory-lineage.md`.
  - Establishes immutable memory revisions in `MemoryStore`, temporal lineage linking via `superseded_by_id` and validity windows (`valid_from`, `valid_to`), and active-only prompt retrieval.

## 2. Audit Trail and Contemporary Commit Mapping

- **Archived Documentation Sources**:
  - `docs/review/archived/r32/README.md`: Theme overview ("adaptation with receipts") and the observation-to-outcome pipeline.
  - `docs/review/archived/r32/01-workload-state-and-admission.md`: Resource tracking, VRAM budgeting, and admission gating.
  - `docs/review/archived/r32/02-bounded-proposals-and-receipts.md`: Adaptation proposals, trade-off explanations, and receipt schemas.
  - `docs/review/archived/r32/03-recommendation-transactions.md`: User review workflows and confirmation transactions.
  - `docs/review/archived/r32/04-temporal-memory-lineage.md`: Evolution of knowledge, revision schemas, and prompt injection filters.
  - `docs/review/archived/r32/05-atomic-rag-generations.md`: Atomic publication of multi-chunk RAG updates.
  - `docs/review/archived/r32/06-roadmap.md`: Delivery roadmap, test criteria, and explicit rejections.
- **Key Implementation Commits Checked**:
  - `5fb2dfc`: `docs: plan R32 adaptation and knowledge evolution` (2026-08-31)
  - `8f1032c`: `feat: add whole-workload resource registry` (2026-08-31)
  - `e872bf2`: `feat: add whole-workload resource admission` (2026-08-31)
  - `a6e352b`: `feat: add bounded adaptive inference launches` (2026-08-31)
  - `f9bc934`: `feat: persist reviewable recommendations` (2026-09-01)
  - `b0c9947`: `feat: add recommendation review transactions` (2026-09-01)
  - `d69c7f0`: `feat: add revisioned memory lineage` (2026-09-01)
  - `fa515bc`: `build: close out R32 Avalonia dependency migration` (2026-09-01)
  - `c944feb`: `R32: adaptation with receipts (#15)` (2026-09-06)

## 3. Durable Non-ADR Knowledge and Permanent Placement

The following durable engineering knowledge from Round 32 is preserved across active documentation:

- **Adaptation Receipts Invariant**: Hermaeus may adapt local launch parameters within a user-approved envelope, but must generate an auditable receipt explaining the hardware constraints, evidence, and compromises; documented in [`docs/features.md`](../features.md).
- **Atomic RAG Generations**: Multi-file or batch RAG updates are committed atomically through SQLite staging tables, ensuring interrupted ingest passes never leave half-indexed datasets; documented in [`docs/rag.md`](../rag.md).
- **Avalonia Framework Dependency Ratchet**: Consolidated Avalonia packages to v11.2.x series, eliminating package drift across solution projects.

## 4. Unresolved Questions and Historical Gaps

- None identified. Full workload resource coordination and temporal memory lineage verified in `0.39.0-beta`.

## 5. Provisional Retirement Assessment

- **Archive Directory**: `docs/review/archived/r32/`
- **Assessment**: The resource coordination and temporal memory models are completely captured in ADR-0054, ADR-0055, and active documentation. The archive remains intact and will be scheduled for retirement only after independent maintainer review.
