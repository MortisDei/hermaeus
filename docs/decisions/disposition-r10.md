# Disposition Record: Review Round 10 (r10)

- **Review Period**: July 2026
- **Release Target**: `0.15.0-alpha` (finalized at commit `4c9f9cd`)
- **Disposition Status**: Provisional (pending independent maintainer verification)
- **Recorded Date**: 2026-11-02

## 1. Architectural Decisions Extracted

Round 10 was a deep-dive audit of `Hermaeus.Rag` and post-release field follow-ups from `0.14.0-alpha`. Rather than introducing new external architectural abstractions, it corrected core RAG retrieval semantics and desktop application shutdown lifecycles:
- Refined [`ADR-0002: Native In-Process ONNX Cross-Encoder Reranking`](ADR-0002-native-onnx-reranker.md) and RAG storage by establishing explicit `is_parent` database schema flags to properly separate embedded leaf child chunks from broader parent context chunks (`UpgradeToParentsAsync`).
- Refined [`ADR-0022: Model Context Protocol Tool Boundaries`](ADR-0022-mcp-client-tool-boundaries.md) and DI lifecycle by establishing asynchronous container disposal in `App.axaml.cs` (`IAsyncDisposable`), resolving unhandled shutdown exceptions caused by async bridges (`McpToolBridge`).

## 2. Audit Trail and Contemporary Commit Mapping

- **Archived Documentation Sources**:
  - `docs/review/archived/r10/README.md`: RAG deep-dive theme, retrieval failure modes, shutdown exception diagnostics, and voice punctuation issues.
  - `docs/review/archived/r10/01-rag-correctness.md`: Parent-child retrieval reversal bug, dataset cascade deletion, re-ingest cache stale data bugs, and BM25 term frequency edge cases.
  - `docs/review/archived/r10/02-rag-quality.md`: Chunking window vs. embedding prefix token alignment and cosine scan threshold tuning.
  - `docs/review/archived/r10/03-field-follow-ups.md`: Desktop async DI container shutdown disposal (`ShutdownDisposalTests`), server-side prompt evaluation latency breakdown, and Kokoro phonemizer punctuation handling.
  - `docs/review/archived/r10/04-roadmap.md`: Delivery roadmap, test criteria, and explicit rejections.
- **Key Implementation Commits Checked**:
  - `fa2a107`: `docs(review): r10 pack - RAG deep-dive + 0.14.0-alpha field follow-ups; archive r9` (2026-07-16)
  - `4c9f9cd`: `Implement r10 in full: RAG correctness + quality, shutdown fix, voice pronunciation, send-lag observability (v0.15.0-alpha)` (2026-07-16)
  - `f245fc6`: `chore(docs): moved r10 to archive` (2026-07-16)

## 3. Durable Non-ADR Knowledge and Permanent Placement

The following durable engineering knowledge from Round 10 is preserved across active documentation:

- **Parent-Child Retrieval Storage Contract**: Child chunks (small, targeted segments) are embedded and scanned during retrieval (`is_parent = 0`); upon matching, the query pipeline upgrades them to their enclosing parent chunks (`UpgradeToParentsAsync`) to provide richer LLM context without diluting embedding specificity; documented in [`docs/rag.md`](../rag.md).
- **Embedding Token Limit Alignment**: Chunks were previously sized at ~400 tokens while default ONNX embedding models truncated at ~192 tokens; chunking boundaries were synchronized with embedding token ceilings to eliminate silent representation loss; documented in [`docs/rag.md`](../rag.md).
- **Asynchronous Desktop Shutdown Disposal**: Clean resolution of synchronous container disposal crashes by awaiting `IAsyncDisposable` singletons (such as MCP stdio bridges and background queue drains) prior to application exit; documented in [`docs/architecture.md`](../architecture.md).

## 4. Unresolved Questions and Historical Gaps

- None identified. Full RAG correctness suite and shutdown disposal tests verified in `0.15.0-alpha`.

## 5. Provisional Retirement Assessment

- **Archive Directory**: `docs/review/archived/r10/`
- **Assessment**: The parent-child retrieval rules, token alignment invariants, and async shutdown lifecycle are fully documented in active architecture and RAG documentation. The archive remains intact and will be scheduled for retirement only after independent maintainer review.
