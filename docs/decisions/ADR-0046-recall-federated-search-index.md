# ADR-0046: Federated Local Search Index via Reciprocal Rank Fusion

- **Status**: Accepted
- **Decision Date**: 2026-07-27
- **Recorded Date**: 2026-11-02 (retrospective reconstruction)

## Context and Problem

Over twenty-three rounds of development, Hermaeus accumulated rich local knowledge across four isolated silos:
1. Multi-turn conversation transcripts in `ConversationStore`.
2. Extracted and stated facts in `MemoryStore`.
3. Ingested documents and code files in `SqliteRagStore`.
4. Agent goals, transcripts, and patch summaries in `FileAgentTaskStateStore`.

Each subsystem maintained its own search interface with differing search semantics (full-text search, keyword LIKE matches, or dense vector embeddings). If a user needed to locate an architectural decision, error message, or code snippet, they had to remember which specific panel held the information and search each subsystem individually. The application lacked a unified search mechanism to discover knowledge across all local data stores simultaneously.

## Options Considered

1. *Monolithic vector database migration*: Migrate all conversations, memories, documents, and tasks into a single external vector database (e.g. Qdrant or Milvus). Rejected because it violates the in-process zero-dependency invariant, introduces heavy background daemons, and performs poorly on exact lexical keyword queries.
2. *Sequential multi-table UNION queries*: Execute sequential SQLite queries across all tables on every search and concatenate results. Rejected because score calibration across disparate search algorithms (raw FTS rank vs. embedding cosine similarity) is incompatible and produces erratic ranking.
3. *Federated Recall Index using Reciprocal Rank Fusion (RRF)*: Implement a unified search index (`RecallService`) spanning all four sources. Use Reciprocal Rank Fusion (RRF) to combine lexical full-text rankings and semantic vector rankings across disparate data types without requiring normalized raw scores.

## Decision

The project implemented the Recall federated search architecture in `Hermaeus.Services`:

1. **Recall Index Architecture (`RecallService`)**:
   - Indexes records across four distinct source categories: `Conversation`, `Memory`, `RagChunk`, and `AgentTask`.
   - Maintained as an additive SQLite index (`recall.db`), automatically kept up to date as conversations, memories, documents, and agent runs are persisted.
2. **Reciprocal Rank Fusion (RRF)**:
   - Evaluates search queries using both sparse full-text search (SQLite FTS5) and dense semantic vector similarity.
   - Merges candidate rankings using the standard Reciprocal Rank Fusion formula:
     `RRFScore(d) = SUM(1.0 / (k + rank_i(d)))` with constant `k = 60`.
   - Normalizes rankings purely by relative position, eliminating the need to calibrate disparate floating-point similarity scores between vector distances and BM25 frequencies.
3. **Application-Wide Discovery**:
   - Integrated into a universal Command Palette (`Ctrl+K`), allowing instantaneous global navigation to matching conversations, memories, documents, or agent runs.
   - Exposed as an inline search provider for Chat, enabling the assistant to recall related context across all four domains dynamically.

## Rationale

Reciprocal Rank Fusion is mathematically robust against score distribution differences between lexical and dense retrieval. Combining ranks rather than raw scores prevents vector similarity from drowning out exact keyword matches (such as function names, error codes, or UUIDs).

Federating search across all four subsystems turns Hermaeus into a true personal knowledge base: users and agents can locate any previously seen fact, conversation, or task output instantly from a single shortcut.

## Consequences

### Positive
- Users can search all local knowledge (conversations, memories, RAG documents, agent tasks) from a single unified shortcut (`Ctrl+K`).
- RRF combines keyword precision with semantic conceptual matching robustly without score calibration drift.
- Search operates completely in-process within local SQLite with zero external database processes.

### Negative / Trade-offs
- Maintaining the federated index requires write-side hooks across four separate stores.
- Indexing full conversation and agent task histories consumes additional local disk space in `recall.db`.

## Evidence

- Implemented and verified in release `v0.31.0-alpha`, delivering the Recall index and RRF fusion implementation.
- Unit tests in `RecallServiceTests` verified multi-source indexing, RRF rank calculations, and result deduplication across conversations, memories, chunks, and tasks.

## Related ADRs

- ADR-0002: Native In-Process ONNX Cross-Encoder Reranking (reranking foundation)
- ADR-0008: Scoped Memory Store Architecture (memory store)
- ADR-0042: Direct RAG Dataset Attachment to Chat Conversations (RAG retrieval)
- ADR-0045: Unified Project Containers Across Subsystems (project scoping)
