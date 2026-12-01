# Disposition Record: Review Round 28 (r28)

- **Review Period**: July-August 2026
- **Release Target**: `0.35.0-alpha` (finalized at PR #6, merge commit `f03e7c1`)
- **Disposition Status**: Provisional (pending independent maintainer verification)
- **Recorded Date**: 2026-11-02

## 1. Architectural Decisions Extracted

The following architectural decisions have been extracted from Round 28 into standalone Architecture Decision Records:

- [`ADR-0051: Constrained Grammar-Guided Generation for Structured Outputs`](ADR-0051-constrained-grammar-guided-generation.md)
  - Extracted from `docs/review/archived/r28/01-constrained-output.md` and `02-constrained-planner.md`.
  - Establishes logit-level grammar masking (GBNF and JSON Schema constraints) for agent planning and structured memory extraction, eliminating syntax hallucinations on consumer-tier models.

## 2. Audit Trail and Contemporary Commit Mapping

- **Archived Documentation Sources**:
  - `docs/review/archived/r28/README.md`: Theme overview ("small models kept honest") and syntax adherence gap analysis.
  - `docs/review/archived/r28/01-constrained-output.md`: GBNF grammar definitions, provider integration, and logit masking rules.
  - `docs/review/archived/r28/02-constrained-planner.md`: Constrained planner protocol and deterministic action schemas.
  - `docs/review/archived/r28/03-roadmap.md`: Delivery roadmap, test criteria, and explicit rejections.
- **Key Implementation Commits Checked**:
  - `712fddf`: `docs(r28): spec pack, small models kept honest` (2026-07-31)
  - `895b560`: `docs(r28): resolve 6.1, run_command routes through EvaluateCommand` (2026-07-31)
  - `f8f86a0`: `feat(llm): output that cannot be malformed` (2026-07-31)
  - `950edf2`: `feat(agent): a planner protocol a small model cannot get wrong` (2026-07-31)
  - `83578a8`: `feat(benchmarks): drafting you can verify` (2026-07-31)
  - `e04eeaa`: `docs(security): r28 posture for constrained output and the constrained planner` (2026-07-31)
  - `f03e7c1`: `Merge pull request #6 from MortisDei/r28/round` (2026-08-01)

## 3. Durable Non-ADR Knowledge and Permanent Placement

The following durable engineering knowledge from Round 28 is preserved across active documentation:

- **Command Evaluation Safety Pipeline**: Reinforced that all agent `run_command` invocations route through `EvaluateCommand` ahead of the safety gate, ensuring exact path resolution and preventing shell injection; documented in [`docs/security-review.md`](../security-review.md).
- **Activity Link Navigation**: Activity feed rows link directly to the target entities they describe (conversations, models, agent tasks), providing one-click navigation; documented in [`docs/features.md`](../features.md).

## 4. Unresolved Questions and Historical Gaps

- None identified. Full constrained output and planner protocol verified in `0.35.0-alpha`.

## 5. Provisional Retirement Assessment

- **Archive Directory**: `docs/review/archived/r28/`
- **Assessment**: The grammar constraint architecture and planner contracts are completely captured in ADR-0051 and active documentation. The archive remains intact and will be scheduled for retirement only after independent maintainer review.
