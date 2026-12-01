# ADR-0048: Non-Destructive Conversation Tree Branching and Context Receipts

- **Status**: Accepted
- **Decision Date**: 2026-07-29
- **Recorded Date**: 2026-11-02 (retrospective reconstruction)

## Context and Problem

In early versions of Hermaeus, conversations were stored as linear lists of messages (`List<Message>`). When a user edited a previous prompt or clicked "Regenerate" on an unsatisfactory response, the application destructively overwrote the previous message in place or truncated the subsequent conversation history. 

This destructive behavior caused significant data loss: valuable model responses, code snippets, or reasoning paths were permanently deleted. Users hesitated to experiment with alternative phrasings for fear of losing useful prior answers. Furthermore, messages lacked an immutable record of what exact context (memories, RAG chunks, attachments) was presented to the model at the time of generation, making retrospective auditing impossible.

## Options Considered

1. *Destructive message replacement with undo stack*: Keep linear conversation lists and maintain a transient in-memory undo buffer. Rejected because undo history is lost on application restart and cannot support exploring multiple concurrent conversational branches.
2. *Conversation cloning*: Clone the entire conversation into a new conversation entity whenever the user forks. Rejected because cloning duplicates the full conversation history, clutters the conversation sidebar, and breaks the user's mental model of exploring variations within a single topic.
3. *Immutable message tree branching with per-message context receipts*: Model conversations as directed acyclic trees of messages linked via `ParentMessageId`. Regenerating or editing a turn creates a new sibling node, with UI branch navigation (`< 2/3 >`). Store an immutable `ContextReceipt` with each assistant message recording exact prompt inputs.

## Decision

The project implemented non-destructive conversation branching and context receipts in `Hermaeus.Core` and `Hermaeus.Services`:

1. **Tree-Structured Message Data Model**:
   - `Message` model tracks `ParentMessageId` and `BranchIndex`.
   - Re-prompting from a previous point or regenerating a response creates a new sibling node linked to the same parent, rather than mutating or deleting historical turns.
   - The active conversation path is derived by walking the tree from root to leaf following the selected branch trajectory.
2. **Interactive Branch Navigation**:
   - The Chat UI renders branching controls (`< 1 of 3 >`) on turns with multiple versions.
   - Users can flip between different model generations or prompt variations without losing alternative branches.
3. **Immutable Per-Turn Context Receipts (`ContextReceipt`)**:
   - Every generated assistant message persists a structured `ContextReceipt` capturing:
     - Exact memory IDs recalled and their scores.
     - Attached RAG chunk IDs and file paths.
     - Document/image attachments included.
     - Evaluated token counts and model generation parameters.
   - Surfaced in the UI via an expandable receipt drawer, providing 100% transparent attribution for every answer.

## Rationale

Modeling conversations as immutable trees guarantees that user ideas and model outputs are never discarded. Users can freely branch off in new exploratory directions, compare different sampling settings or models side-by-side, and return to earlier paths at any time.

Recording immutable context receipts provides complete auditability: users can verify precisely which document chunk or memory fact influenced an answer, transforming trust from an assumption into verifiable proof.

## Consequences

### Positive
- Regenerating responses or editing prompts never destroys prior conversational turns or generated code.
- Users can explore multiple branches within a single conversation topic seamlessly.
- Context receipts provide permanent, inspectable proof of prompt inputs and retrieval citations.

### Negative / Trade-offs
- Tree traversal and branch path derivation require more complex querying than simple flat list queries.
- Persisting unselected branches increases SQLite database storage over time.

## Evidence

- Implemented and verified in release `v0.32.0-alpha`, delivering conversation branching and context receipts.
- Unit tests in `ConversationTreeTests` verified node branching, parent linkage, active path traversal, and receipt serialization.

## Related ADRs

- ADR-0005: Atomic State Persistence and Corruption Recovery (message store)
- ADR-0021: Typed Stream Events and Retrieval Provenance (provenance metadata)
- ADR-0042: Direct RAG Dataset Attachment to Chat Conversations (retrieval context)
- ADR-0045: Unified Project Containers Across Subsystems (project conversations)
