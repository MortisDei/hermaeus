# ADR-0055: Temporal Memory Lineage and Immutable Fact Revision

- **Status**: Accepted
- **Decision Date**: 2026-09-01
- **Recorded Date**: 2026-11-02 (retrospective reconstruction)

## Context and Problem

As a developer uses Hermaeus over weeks and months, facts recorded in the memory store (`MemoryStore`) naturally evolve. For example, a user may initially prefer a specific compiler version, test framework, or local runtime, and later transition to different tooling. 

Initially, updating a memory either overwrote the existing row in place or inserted an independent new row. Overwriting records in place destroyed historical auditability: earlier conversation traces and agent run logs referenced memory IDs whose contents had silently changed, making it impossible to reconstruct why an agent made specific past decisions. Conversely, inserting new rows without superseding older facts resulted in contradictory memories (such as "Prefers Python 3.10" and "Prefers Python 3.12") being injected side-by-side into prompt context.

## Options Considered

1. *Destructive in-place row updates*: Overwrite SQLite rows with the latest text. Rejected because it destroys historical auditability and breaks causal attribution in historical conversation traces.
2. *Unstructured duplicate insertion with LLM resolution*: Insert new memories and let the model resolve contradictory facts during prompt evaluation. Rejected because LLMs often hallucinate or blend contradictory facts when presented with opposing instructions, and injecting duplicate memories burns valuable token budget.
3. *Immutable temporal memory lineage with explicit supersession*: Treat memory records as immutable temporal revisions. When a fact is updated, persist a new revision, link the prior record via `superseded_by_id`, and bound its validity period (`valid_to`). Filter prompt injections strictly on active, un-superseded records while preserving full temporal lineage in the database.

## Decision

The project established a temporal memory lineage architecture in `Hermaeus.Services`:

1. **Immutable Memory Revisions**:
   - Memory records in `MemoryStore` are treated as immutable facts.
   - Extended the memory schema with temporal lineage columns:
     - `revision_number`: Sequential revision counter.
     - `valid_from`: Timestamp when the fact became active.
     - `valid_to`: Timestamp when the fact was superseded or expired (null while active).
     - `superseded_by_id`: Unique identifier of the replacing memory record.
2. **Deterministic Supersession Lifecycle**:
   - When a memory is updated via user edit or automated reflection:
     - The existing record's `valid_to` is stamped with the current timestamp and its `superseded_by_id` points to the new record.
     - A new immutable record is inserted with incremented revision number and `valid_from = now`.
3. **Active-Only Prompt Retrieval**:
   - Retrieval and prompt injection queries enforce `superseded_by_id IS NULL AND is_archived = 0`.
   - Only currently active, un-superseded facts are injected into Chat and Agent context packs, preventing contradictory facts from entering prompts.
4. **Inspectable Lineage Tree**:
   - The Memories workbench UI exposes the complete revision history for any fact, allowing users to inspect previous iterations, see when changes occurred, or revert to an earlier revision.

## Rationale

Knowledge evolution is an intrinsic property of human-agent collaboration. Storing memory as an immutable temporal ledger reflects this reality, preserving complete auditability without sacrificing retrieval precision.

Injecting only currently active, un-superseded facts guarantees that the language model receives clear, unambiguous guidance, while retaining full historical lineage ensures that past agent decisions remain 100% reproducible and verifiable.

## Consequences

### Positive
- Memories evolve over time without creating contradictory prompt injection conflicts.
- Past conversational decisions and agent traces maintain complete historical attribution.
- Users can inspect and audit the full evolutionary history of any remembered fact.

### Negative / Trade-offs
- The memory database retains historical revisions, requiring slightly more storage than destructive overwrites.
- Memory search queries must apply additional filtering predicates on supersession state.

## Evidence

- Implemented and verified in release `v0.39.0-beta`, delivering revisioned memory lineage.
- Unit tests in `MemoryStoreLineageTests` verified immutable revision insertion, `superseded_by_id` pointer updates, and active-only retrieval filtering.

## Related ADRs

- ADR-0006: SQLite Database Migration Strategy (schema versioning)
- ADR-0008: Scoped Memory Store Architecture (memory scope foundation)
- ADR-0026: Deterministic Workspace Lessons and Self-Learning Architecture (lessons counterpart)
- ADR-0046: Federated Local Search Index via Reciprocal Rank Fusion (memory search)
