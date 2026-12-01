# Disposition Record: Review Round 17 (r17)

- **Review Period**: July 2026
- **Release Target**: `0.22.0-alpha` (finalized at commit `0b92b6c`, followed by `876cc10`)
- **Disposition Status**: Provisional (pending independent maintainer verification)
- **Recorded Date**: 2026-11-02

## 1. Architectural Decisions Extracted

The following architectural decisions have been extracted from Round 17 into standalone Architecture Decision Records:

- [`ADR-0039: Analytical KV-Cache Memory Budgeting and Context Sizing`](ADR-0039-analytical-kv-cache-memory-budgeting.md)
  - Extracted from `docs/review/archived/r17/01-gguf-context-and-tuning.md` and `02-benchmark-truth.md`.
  - Establishes `GgufMetadataReader` for direct binary header extraction, `KvCacheMath` for exact KV-cache memory sizing with GQA and sliding-window support, headroom-aware Auto-Tune context limits, and distinct prompt vs. generation benchmark throughput accounting.

## 2. Audit Trail and Contemporary Commit Mapping

- **Archived Documentation Sources**:
  - `docs/review/archived/r17/README.md`: Theme overview ("numbers the app shows must be measured or derived, not guessed").
  - `docs/review/archived/r17/01-gguf-context-and-tuning.md`: GGUF header specification, KV-cache math formulas, Auto-Tune integration, and warning thresholds.
  - `docs/review/archived/r17/02-benchmark-truth.md`: Removal of composite string timing approximations and separate logging of prompt evaluation rates.
  - `docs/review/archived/r17/03-roadmap.md`: Delivery roadmap, test criteria, and explicit rejections.
- **Key Implementation Commits Checked**:
  - `112e0d4`: `docs(review): r17 pack - hardware-aware context fit and benchmark truth` (2026-07-19)
  - `0b92b6c`: `Implement r17 in full: hardware-aware context fit and benchmark truth (v0.22.0-alpha)` (2026-07-19)
  - `876cc10`: `Fix sliding-window KV context estimates` (2026-07-21)

## 3. Durable Non-ADR Knowledge and Permanent Placement

The following durable engineering knowledge from Round 17 is preserved across active documentation:

- **Benchmark Measurement Disambiguation**: Generation throughput is formally defined as completion tokens divided by generation time, strictly segregated from prompt ingestion processing; documented in [`docs/benchmarks.md`](../benchmarks.md).
- **VRAM Headroom Policy**: Preserves a minimum configurable safety buffer (typically 512 MB to 1 GB) above model weights and KV cache to accommodate operating system desktop compositor surfaces and display drivers.

## 4. Unresolved Questions and Historical Gaps

- Sliding-window KV cache calculations were corrected immediately post-release in commit `876cc10`.

## 5. Provisional Retirement Assessment

- **Archive Directory**: `docs/review/archived/r17/`
- **Assessment**: GGUF header parsing and KV-cache budgeting formulas are completely captured in ADR-0039 and permanent documentation. The archive remains intact and will be scheduled for retirement only after independent maintainer review.
