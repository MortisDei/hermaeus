# ADR-0021: Typed Stream Events and Structured Provenance Architecture

- **Status:** Accepted
- **Decision Date:** 2026-07-11
- **Recorded Date:** 2026-11-02 (retrospective)

## Context and Problem

In local Retrieval-Augmented Generation (RAG) queries, the backend must stream text tokens back to the caller in real time while simultaneously transmitting source citations, retrieved chunk metadata, and query planning traces.

In early prototypes, this stream was multiplexed into a single `IAsyncEnumerable<string>` stream using magical prefix strings (sentinel strings):
- `__RAG_SOURCES__:<json>`
- `__RAG_TRACE__:<json>`

This sentinel string approach created fragile boundaries across the codebase:
1. Every consumer (`RagViewModel`, `RagEvalService`, `LocalApiEndpoints`) had to parse strings and implement duplicate regex or substring parsing logic.
2. If a model output legitimately contained the sentinel prefix, stream processing would truncate or fail.
3. Live stream parsing omitted key diagnostic context (expanded query variants, planner notes, and context packing summaries) that were recorded in database traces but never reached the live UI.
4. Facts extracted into long-term memory lacked structured provenance pointing back to the conversation or document that created them.

## Options Considered (where evidenced)

- **Maintain Sentinel Protocol:** Continue parsing magical prefix strings across stream handlers. Rejected in post-R1 review as a brittle, stringly-typed protocol that was already spreading across multiple consumers.
- **Typed Asynchronous Stream Events and Structured SourceReference:** Replace the string stream with an asynchronous stream of strongly-typed events (`RagStreamEvent`), and introduce a shared `SourceReference` type to represent provenance across Memory, RAG, and Chat.

## Decision

1. **Delete Sentinel Strings:** Completely remove magical string prefix delimiters from RAG streaming pipelines.
2. **Typed Stream Events (`RagStreamEvent`):** Refactor `RagQueryService.StreamQueryAsync` to yield `IAsyncEnumerable<RagStreamEvent>`. Events are explicitly discriminated by kind:
   - `Token`: Incremental generated text chunks.
   - `Sources`: Retrieved candidate chunks, relevance scores, and citations.
   - `Trace`: Complete retrieval diagnostics (`RagTraceSummary`), including query expansion variants and context packing statistics.
3. **Structured Provenance (`SourceReference`):** Define a structured `SourceReference` model capturing source title, URI or conversation locator, and excerpt metadata.
4. **Memory Schema Migration v3:** Add an additive `source_json` column to `memories.db` via `SqliteMigrationRunner`, allowing memory extraction services to record structured provenance. Legacy memories backfill a `SourceReference` from conversation IDs at read time without destructive data rewrites.
5. **Chat Citation Rendering:** Display source citations visually in the chat message interface via dedicated source chips (`MessageViewModel.Sources`).

## Rationale

- Using strongly-typed discriminated stream events eliminates parsing fragility and delimiter collisions.
- Full query transparency diagnostics are delivered to the UI in real time as structured objects.
- Structured source references ensure facts in memory retain a clear, inspectable lineage.

## Consequences

- All consumers of RAG queries must consume `RagStreamEvent` rather than raw text strings.
- Long-term memory records now carry structured JSON payloads describing their origins.

## Evidence

- **Documented:** Architecture assessment records note that the sentinel string protocol had spread to three consumers and was scheduled for replacement.
- **Documented:** The Round 2 roadmap (Phase 1: Provenance Convergence) documents deleting sentinel strings in favor of `RagStreamEvent` and adding `SourceReference` to `MemoryStore` via schema migration v3.

## Related ADRs

- **Preceded by:** ADR-0000 (Founding Architecture), ADR-0002 (Native ONNX Reranker), ADR-0008 (Scoped Memory Unification).
- **Related to:** ADR-0010 (Shared ContextPackBuilder), ADR-0020 (Headless Local API Substrate).
