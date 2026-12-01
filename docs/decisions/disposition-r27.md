# Disposition Record: Review Round 27 (r27)

- **Review Period**: July 2026
- **Release Target**: `0.34.0-alpha` (finalized at PR #5, merge commit `c4d9d9b`)
- **Disposition Status**: Provisional (pending independent maintainer verification)
- **Recorded Date**: 2026-11-02

## 1. Architectural Decisions Extracted

The following architectural decisions have been extracted from Round 27 into standalone Architecture Decision Records:

- [`ADR-0050: Asynchronous Non-Blocking Startup and Speculative Decoding Architecture`](ADR-0050-asynchronous-nonblocking-startup-and-speculative-decoding.md)
  - Extracted from `docs/review/archived/r27/01-non-blocking-startup.md` and `03-speculative-decoding.md`.
  - Establishes decoupled asynchronous application initialization, non-blocking UI rendering, speculative decoding configuration (`--draft-model`), companion draft model discovery, and empirical speed verification.

## 2. Audit Trail and Contemporary Commit Mapping

- **Archived Documentation Sources**:
  - `docs/review/archived/r27/README.md`: Theme overview ("fast, and honest about it") and performance benchmarks.
  - `docs/review/archived/r27/01-non-blocking-startup.md`: UI readiness decoupling, background probe scheduling, and skeleton UI loading.
  - `docs/review/archived/r27/02-retrieval-scaling.md`: RAG cache ceiling pagination and query scaling with corpus size.
  - `docs/review/archived/r27/03-speculative-decoding.md`: Draft model pairing, launch argument flags, and Speed Check benchmark validation.
  - `docs/review/archived/r27/04-roadmap.md`: Delivery roadmap, test criteria, and explicit rejections.
- **Key Implementation Commits Checked**:
  - `c757b14`: `docs(review): r27 pack - fast, and honest about it` (2026-07-31)
  - `5d085b3`: `fix(rag): a dataset over the cache ceiling is queried, not silently empty` (2026-07-31)
  - `e3edf7f`: `perf(startup): chat stops waiting for a model that nothing needed` (2026-07-31)
  - `36b9841`: `perf(rag): retrieval scales with the answer, not with the corpus` (2026-07-31)
  - `bf235fd`: `feat(services): speculative decoding, and a way to tell whether it helped` (2026-07-31)
  - `d142663`: `feat(models): a downloaded model arrives complete, in its own folder` (2026-07-31)
  - `333d2d9`: `feat(services): find the draft model, and make drafting a checkbox` (2026-07-31)
  - `c4d9d9b`: `Merge pull request #5 from MortisDei/r27/round` (2026-07-31)

## 3. Durable Non-ADR Knowledge and Permanent Placement

The following durable engineering knowledge from Round 27 is preserved across active documentation:

- **RAG Cache Ceiling Pagination**: Addressed query failures on large RAG datasets exceeding in-memory query cache limits by streaming candidate chunks from SQLite rather than failing silently; documented in [`docs/rag.md`](../rag.md).
- **Speed Check Empirical Benchmark**: Addition of an explicit two-pass benchmark in `BenchmarkService` measuring generation throughput with and without speculative drafting before enabling draft models; documented in [`docs/benchmarks.md`](../benchmarks.md).

## 4. Unresolved Questions and Historical Gaps

- None identified. Full non-blocking startup and speculative decoding verified in `0.34.0-alpha`.

## 5. Provisional Retirement Assessment

- **Archive Directory**: `docs/review/archived/r27/`
- **Assessment**: The non-blocking startup architecture and speculative decoding contracts are completely captured in ADR-0050 and active documentation. The archive remains intact and will be scheduled for retirement only after independent maintainer review.
