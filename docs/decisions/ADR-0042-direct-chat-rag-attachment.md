# ADR-0042: Direct RAG Dataset Attachment to Chat Conversations

- **Status**: Accepted
- **Decision Date**: 2026-07-23
- **Recorded Date**: 2026-11-02 (retrospective reconstruction)

## Context and Problem

Although local retrieval-augmented generation (RAG) was a core capability of Hermaeus, it was initially isolated within a dedicated "Query" tab on the RAG panel (`RagViewModel.QueryAsync`). This query interface was purely one-shot: it supported no conversational history, no follow-up turns, no memory injection, and no sampling controls.

Conversely, the primary Chat interface had no connection to RAG datasets. A user who indexed thousands of project documents or technical manuals in `Hermaeus.Rag` could not query those documents from their active conversation. Unifying local retrieval with multi-turn chat was required to deliver the core product promise of a local-first AI workstation.

## Options Considered

1. *Global automatic dataset retrieval*: Automatically query all existing RAG datasets on every chat turn. Rejected because scanning disparate, unrelated datasets causes query latency, introduces irrelevant noise into prompts, and violates user intentionality.
2. *Ad-hoc clipboard/context pasting*: Require the user to manually run queries in the RAG view and paste retrieved snippets into chat. Rejected as cumbersome and incapable of preserving citation trace provenance.
3. *Explicit conversation-level dataset attachment with inline retrieval orchestration*: Allow users to attach a specific RAG dataset to a conversation via `Conversation.RagDatasetId`. Integrate retrieval into `ChatSendOrchestrator`, performing hybrid retrieval, reranking, and parent chunk expansion before prompt assembly, and rendering interactive citation chips in chat bubbles.

## Decision

The project integrated RAG datasets directly into multi-turn chat sessions:

1. **Conversation-Dataset Binding**:
   - Added `RagDatasetId` to `Conversation` model, persisted in `ConversationStore`.
   - The Chat UI provides a dataset attachment selector in the conversation header.
2. **Inline Retrieval Orchestration**:
   - In `ChatSendOrchestrator`, when a conversation has an attached dataset, the user query triggers `RagQueryService.RetrieveAsync` ahead of model generation.
   - Executes the full retrieval pipeline: hybrid sparse BM25 and dense cosine scanning, in-process ONNX cross-encoder reranking, and parent-chunk upgrades.
3. **Structured Citation Provenance**:
   - Retrieved chunks inject into the prompt with clear delimitations and source attribution.
   - Responses track structured `SourceReference` citations (ADR-0021), rendering interactive citation chips in chat bubbles that show matched excerpts and document file locations.
4. **Independent Retrieval Tuning**:
   - Retrieval parameters (top-k candidates, similarity thresholds, rerank cutoffs) are governed by `RagSettings` and apply consistently across chat turns without altering chat sampling settings.

## Rationale

Explicitly binding a dataset to a conversation gives users precise control over context sources. The model receives domain-specific knowledge relevant to the ongoing discussion without noise from unrelated projects.

Reusing the existing `RagQueryService` pipeline guarantees that chat-based retrieval benefits from the same cross-encoder reranking and parent-child chunking protections established in earlier rounds.

## Consequences

### Positive
- Users can conduct interactive, multi-turn Q&A over local document corpuses directly in Chat.
- Answers include verifiable citation chips linking to exact source documents and chunk excerpts.
- Chat history, memory, and RAG retrieval operate harmoniously within a single unified prompt.

### Negative / Trade-offs
- Retrieval adds an embedding and reranking latency pass before token generation begins.
- Large parent chunks consume conversational context budget, leaving fewer tokens for long conversation history.

## Evidence

- Implemented and verified in release `v0.27.0-alpha`, wiring dataset attachment into `ChatViewModel` and `ChatSendOrchestrator`.
- Unit tests in `ChatRagInjectionTests` verified that attached datasets inject retrieved chunks, generate citation metadata, and respect token budgets during chat sends.

## Related ADRs

- ADR-0002: Native In-Process ONNX Cross-Encoder Reranking (reranker pipeline)
- ADR-0021: Typed Stream Events and Retrieval Provenance (citation structures)
- ADR-0040: Multimodal Chat Attachments and Scoped Conversation Artifacts (chat context)
