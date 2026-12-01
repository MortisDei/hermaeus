# Disposition Record: Review Round 25 (r25)

- **Review Period**: July 2026
- **Release Target**: `0.32.0-alpha` (finalized at PR #3, merge commit `35045fc`)
- **Disposition Status**: Provisional (pending independent maintainer verification)
- **Recorded Date**: 2026-11-02

## 1. Architectural Decisions Extracted

The following architectural decisions have been extracted from Round 25 into standalone Architecture Decision Records:

- [`ADR-0048: Non-Destructive Conversation Tree Branching and Context Receipts`](ADR-0048-non-destructive-conversation-branching.md)
  - Extracted from `docs/review/archived/r25/01-conversation-branching.md` and `02-context-receipt.md`.
  - Establishes immutable tree-structured conversation messages (`ParentMessageId`, `BranchIndex`), branch navigation controls (`< 1 of N >`), and per-turn `ContextReceipt` records tracking exact memories, citations, and tokens.

## 2. Audit Trail and Contemporary Commit Mapping

- **Archived Documentation Sources**:
  - `docs/review/archived/r25/README.md`: Theme overview ("change your mind, and trust what it tells you") and truthfulness mandate.
  - `docs/review/archived/r25/01-conversation-branching.md`: Conversation branching data model, tree traversal, and UI branch controls.
  - `docs/review/archived/r25/02-context-receipt.md`: Unified Context Receipt expander replacing misleading memory collapse pills.
  - `docs/review/archived/r25/03-whisper-in-process.md`: Whisper audio chunking, punctuation adherence, and bounded long-audio streaming.
  - `docs/review/archived/r25/04-benchmark-truth.md`: Ranking "Best overall" only on benchmark cases every model actually executed.
  - `docs/review/archived/r25/05-test-health-and-roadmap.md`: Test suite health pass, bounded temp cleanup, and explicit rejections.
- **Key Implementation Commits Checked**:
  - `bc0c3d5`: `docs(review): r25 pack - change your mind, and trust what it tells you` (2026-07-29)
  - `fa2978c`: `r25 doc 02: one context receipt, replacing the collapse that collapsed nothing` (2026-07-29)
  - `0142f9f`: `r25 doc 01: conversation branching, and the end of destructive regenerate` (2026-07-29)
  - `2b881bc`: `r25 doc 04: rank Best overall on cases every model actually ran` (2026-07-30)
  - `26c8454`: `r25 test health: bounded temp cleanup, one wait helper, no silent waits` (2026-07-30)
  - `091b4c9`: `r25 doc 03: Whisper in-process, punctuation and bounded long audio` (2026-07-30)
  - `f755af5`: `r25 doc 05 and close-out: docs guard, deferred ledger, 0.32.0-alpha` (2026-07-30)
  - `35045fc`: `Merge pull request #3 from MortisDei/r25/round` (2026-07-31)

## 3. Durable Non-ADR Knowledge and Permanent Placement

The following durable engineering knowledge from Round 25 is preserved across active documentation:

- **Benchmark Fair Ranking Principle**: Comparative model rankings (such as "Best overall") must only evaluate models across test suites where all compared models completed identical cases, eliminating artificial score advantages from cherry-picked subsets; documented in [`docs/benchmarks.md`](../benchmarks.md).
- **Test Suite Health Invariant**: Bounded temporary directory cleanup and centralized wait helpers (`AsyncTestHelpers`) to eliminate silent thread sleeps and prevent test runner hanging; documented in [`docs/testing.md`](../testing.md).
- **Whisper Punctuation Tuning**: Enforced post-processing normalization to format raw Whisper STT tokens with natural punctuation and sentence boundaries.

## 4. Unresolved Questions and Historical Gaps

- None identified. Full conversation branching and test health improvements verified in `0.32.0-alpha`.

## 5. Provisional Retirement Assessment

- **Archive Directory**: `docs/review/archived/r25/`
- **Assessment**: The conversation branching model and context receipt architecture are fully captured in ADR-0048 and active documentation. The archive remains intact and will be scheduled for retirement only after independent maintainer review.
