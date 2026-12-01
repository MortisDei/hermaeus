# Disposition Record: Review Round 31 (r31)

- **Review Period**: August 2026
- **Release Target**: `0.38.0-beta` (finalized at PR #9, merge commit `8b7c17e`)
- **Disposition Status**: Provisional (pending independent maintainer verification)
- **Recorded Date**: 2026-11-02

## 1. Architectural Decisions Extracted

The following architectural decisions have been extracted from Round 31 into standalone Architecture Decision Records:

- [`ADR-0053: Empirical Lab Framework and Normalized Evidence Records`](ADR-0053-empirical-lab-and-evidence-records.md)
  - Extracted from `docs/review/archived/r31/02-empirical-evidence-store.md` and `04-isolated-lab-core.md`.
  - Establishes the isolated Lab experiment harness, persistent empirical evidence records (`evaluation.db`), normalized outcome models, and evidence-gated optimization rules (`normalized outcomes -> empirical experience -> measured optimization`).

## 2. Audit Trail and Contemporary Commit Mapping

- **Archived Documentation Sources**:
  - `docs/review/archived/r31/README.md`: Theme overview ("experience, not intuition") and the evidence-based product rule.
  - `docs/review/archived/r31/01-capability-registry.md`: Local capability registry and v2 identity models.
  - `docs/review/archived/r31/02-empirical-evidence-store.md`: Normalized metric schemas and empirical experience store.
  - `docs/review/archived/r31/03-gpu-fit-telemetry.md`: Analytical GPU Fit metrics and hardware telemetry.
  - `docs/review/archived/r31/04-isolated-lab-core.md`: Isolated Lab experiment runner and sandbox lifecycle.
  - `docs/review/archived/r31/05-lab-engine-recipes.md`: Bounded Lab experiment recipes and test prompts.
  - `docs/review/archived/r31/06-speculative-adapters.md`: Evidence-gated speculative drafting and prefix reuse.
  - `docs/review/archived/r31/07-roadmap.md`: Delivery roadmap, test criteria, and explicit rejections.
  - `docs/review/archived/r31/r31-final-dogfood-closure.md`: Final dogfooding verification matrix.
- **Key Implementation Commits Checked**:
  - `c4afbf4`: `docs: define r31 experience and evidence round` (2026-08-24)
  - `474eb5e`: `feat: add deterministic Agent outcomes` (2026-08-24)
  - `0dc9ce4`: `feat: add empirical experience store and Lab evidence` (2026-08-24)
  - `bc9ab6f`: `feat: add capability registry and v2 identities` (2026-08-24)
  - `a9147a8`: `feat: add isolated Lab experiment core` (2026-08-24)
  - `da2135e`: `feat: add evidence-gated speculative Lab adapters` (2026-08-25)
  - `d60181e`: `feat: measure controlled prompt-prefix reuse` (2026-08-25)
  - `2f6c08f`: `release: graduate R31 to 0.38.0-beta` (2026-08-26)
  - `8b7c17e`: `R31: Beta readiness and reliability hardening (#9)` (2026-08-30)

## 3. Durable Non-ADR Knowledge and Permanent Placement

The following durable engineering knowledge from Round 31 is preserved across active documentation:

- **Controlled Prefix Reuse Profiling**: Empirical methodology for measuring token processing speedups when KV cache chunks are preserved across prompt turns; documented in [`docs/benchmarks.md`](../benchmarks.md).
- **Evidence-Gated Feature Flags**: Advanced inference flags (speculative drafting, custom batching) are disabled by default until verified by a positive local Lab run; documented in [`docs/features.md`](../features.md).
- **Hugging Face Artwork Cache**: Secure, locally cached model artwork and iconography loaded without remote network dependencies during offline use; documented in [`docs/security-review.md`](../security-review.md).

## 4. Unresolved Questions and Historical Gaps

- None identified. Full empirical experience store and Lab recipes verified in `0.38.0-beta`.

## 5. Provisional Retirement Assessment

- **Archive Directory**: `docs/review/archived/r31/`
- **Assessment**: The Empirical Lab framework and evidence schemas are completely captured in ADR-0053 and active documentation. The archive remains intact and will be scheduled for retirement only after independent maintainer review.
