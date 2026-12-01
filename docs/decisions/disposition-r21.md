# Disposition Record: Review Round 21 (r21)

- **Review Period**: July 2026
- **Release Target**: `0.27.0-alpha` (finalized at commit `27c736d`, with follow-ups through `2bd081b`)
- **Disposition Status**: Provisional (pending independent maintainer verification)
- **Recorded Date**: 2026-11-02

## 1. Architectural Decisions Extracted

The following architectural decisions have been extracted from Round 21 into standalone Architecture Decision Records:

- [`ADR-0042: Direct RAG Dataset Attachment to Chat Conversations`](ADR-0042-direct-chat-rag-attachment.md)
  - Extracted from `docs/review/archived/r21/01-chat-rag-integration.md`.
  - Establishes `Conversation.RagDatasetId` conversation-level binding, inline retrieval orchestration via `ChatSendOrchestrator`, structured citation provenance in chat bubbles, and independent RAG parameter tuning.

## 2. Audit Trail and Contemporary Commit Mapping

- **Archived Documentation Sources**:
  - `docs/review/archived/r21/README.md`: Theme overview ("RAG meets chat") and motivation for unifying retrieval with conversation history.
  - `docs/review/archived/r21/01-chat-rag-integration.md`: Detailed specification for dataset picker UI, send pipeline integration, and citation rendering.
  - `docs/review/archived/r21/02-retrieval-robustness.md`: Empty query handling, reranker fallback, and parent upgrade resilience.
  - `docs/review/archived/r21/03-lifecycle-and-glue.md`: Storage migration for `RagDatasetId` and settings placement.
  - `docs/review/archived/r21/04-roadmap.md`: Delivery roadmap, test criteria, and explicit rejections.
- **Key Implementation Commits Checked**:
  - `27c736d`: `Wire RAG dataset attachment into chat and remove embedded brand fonts, v0.27.0-alpha` (2026-07-23)
  - `d3f29b7`: `Wire Theme setting into RequestedThemeVariant and fill r21 RAG test gaps, v0.27.1-alpha` (2026-07-24)
  - `2bd081b`: `Restructure Benchmarks layout, move RAG/Voice server config into Services, and fix an orphan-detection race, v0.28.0-alpha` (2026-07-24)

## 3. Durable Non-ADR Knowledge and Permanent Placement

The following durable engineering knowledge from Round 21 is preserved across active documentation:

- **Removal of Embedded Fonts**: Deleted embedded TrueType font files (`Cinzel`, `JetBrainsMono`, `SourceSans3`) from desktop project assets, relying on native system fonts (`AppFontService`) to eliminate ~1 MB of binary bloat and third-party font licensing maintenance; documented in [`docs/features.md`](../features.md).
- **Configuration Placement Rule Enforced**: Shifted RAG and Voice server runtime settings from general Settings into the Services page, establishing the strict placement invariant: process/server/runtime configuration belongs on Services; preference-only knobs belong on Settings; codified in [`AGENTS.md`](../../AGENTS.md).

## 4. Unresolved Questions and Historical Gaps

- None identified. Chat RAG attachment and citation integration verified in `0.27.0-alpha`.

## 5. Provisional Retirement Assessment

- **Archive Directory**: `docs/review/archived/r21/`
- **Assessment**: The chat RAG architecture and configuration placement rules are completely captured in ADR-0042 and permanent documentation. The archive remains intact and will be scheduled for retirement only after independent maintainer review.
