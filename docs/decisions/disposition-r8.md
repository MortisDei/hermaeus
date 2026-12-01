# Disposition Record: Review Round 8 (r8)

- **Review Period**: July 2026
- **Release Target**: `0.13.0-alpha` (finalized at commit `b435037`)
- **Disposition Status**: Provisional (pending independent maintainer verification)
- **Recorded Date**: 2026-11-02

## 1. Architectural Decisions Extracted

The following architectural decisions have been extracted from Round 8 into standalone Architecture Decision Records:

- [`ADR-0032: Lexicon-Assisted Hybrid Phonemization for In-Process Speech`](ADR-0032-lexicon-assisted-phonemization.md)
  - Extracted from `docs/review/archived/r8/01-voice-pronunciation.md`.
  - Establishes `KokoroTextNormalizer` (spoken expansion of numbers, dates, currency, and symbols), embedded dictionary phonemization (`KokoroLexicon`), and rule-based fallback for out-of-vocabulary words without external process dependencies.

## 2. Audit Trail and Contemporary Commit Mapping

- **Archived Documentation Sources**:
  - `docs/review/archived/r8/README.md`: Round mandate ("polish what exists"), usability, performance, and voice debt.
  - `docs/review/archived/r8/01-voice-pronunciation.md`: Text normalization specification, dictionary lookup design, and pronunciation bug fixes.
  - `docs/review/archived/r8/02-onboarding-and-usability.md`: Novice onboarding wizard and tooltip coverage.
  - `docs/review/archived/r8/03-performance.md`: Empirical measurement before optimization rules.
  - `docs/review/archived/r8/04-tech-debt.md`: Resolution of unreviewed optimization commits (`ad618da`, `aea2326`).
  - `docs/review/archived/r8/05-roadmap.md`: Delivery roadmap, test criteria, and explicit rejections.
- **Key Implementation Commits**:
  - `7903893`: `docs(review): r8 pack - voice pronunciation, onboarding, performance, debt` (2026-07-15)
  - `b435037`: `Implement r8 review: voice pronunciation, onboarding, performance, debt (v0.13.0-alpha)` (2026-07-15)

## 3. Durable Non-ADR Knowledge and Permanent Placement

The following durable engineering knowledge from Round 8 is preserved across active documentation:

- **Onboarding Wizard Flow**: Step-by-step first-launch setup guiding runtime selection, starter model downloads, and data root selection; documented in [`docs/user-guide.md`](../user-guide.md).
- **Measurement Before Optimization Invariant**: Principle that performance tuning must be justified by reproducible profiling data rather than speculative assumptions; documented in [`AGENTS.md`](../../AGENTS.md).
- **Cleanup of Unreviewed Optimization Flaws**: Repaired memory search regressions and dead thinking indicator markup introduced between r6 and r7.

## 4. Unresolved Questions and Historical Gaps

- None identified. Voice normalization and onboarding landed in `0.13.0-alpha`.

## 5. Provisional Retirement Assessment

- **Archive Directory**: `docs/review/archived/r8/`
- **Assessment**: The voice phonemization architecture is codified in ADR-0032, and user setup flows are documented in user documentation. The archive remains intact and will be scheduled for retirement only after independent maintainer review.
