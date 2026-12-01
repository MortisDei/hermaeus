# ADR-0008: Scoped Memory Unification and Redundant Feature Retirement

- **Status:** Accepted
- **Decision Date:** 2026-07-06
- **Recorded Date:** 2026-11-02 (retrospective)

## Context and Problem

By July 2026 (Review Round 1), Hermaeus had accumulated three distinct, disconnected mechanisms for persisting factual context:
1. Chat memories: stored in SQLite (`memories.db`), categorized by fixed labels (facts, preferences), and extracted from chat messages.
2. Workspace memory: agent-specific project notes stored in local task directories.
3. Workspace profiles: static structural analysis results of project directories.

This fragmentation caused noticeable operational problems:
- A user preference or project fact recorded during a chat session was completely invisible to an agent working in the same project workspace.
- Subsystems maintained parallel database schemas and disparate retrieval methods for the same fundamental concept ("persistent facts").
- A standalone "Session Usage" view existed solely to show memory counts per conversation and export CSVs, duplicating the primary Memories panel.
- An "Encrypt memories at rest" configuration checkbox existed in the UI and persisted an `IsEncrypted` flag in the database, but auditing revealed that no cryptographic transform was ever executed; memories remained plaintext on disk regardless of the toggle.

## Options Considered (where evidenced)

- **Retain Subsystem Silos:** Keep chat memory, workspace notes, and profile facts separate. Rejected during architecture review because maintaining three schemas for one user-facing idea created user confusion and structural maintenance costs.
- **Implement Actual Memory Encryption vs Toggle Removal:** Either build real AES encryption backed by `ISecretStore` or delete the toggle. Contemporary feature audit concluded that building full database-level encryption was disproportionate and that removing the misleading toggle immediately restored security truthfulness.
- **Unified Scoped Store:** Introduce a single memory store with explicit scoping dimensions (`Global`, `Workspace`, `Conversation`).

## Decision

1. **Scoped Memory Store:** Unify all persistent facts under `IMemoryStore` (persisted in `memories.db`), parameterized by `MemoryScope`:
   - `Global`: Applies across all conversations and workspaces.
   - `Workspace`: Bound to a specific repository or project directory path.
   - `Conversation`: Scoped strictly to an individual chat thread.
2. **Workspace Note Convergence:** Migrate agent workspace notes to use the unified scoped store rather than independent JSON files.
3. **Delete Session Usage Panel:** Remove `SessionUsageViewModel`, `SessionUsageView`, and related navigation items. Incorporate conversation-filtered memory counts and scoped CSV export directly into `MemoriesViewModel`.
4. **Remove Deceptive Encryption Setting:** Completely remove the "Encrypt memories at rest" UI checkbox and settings flag. Retain the existing `IsEncrypted` database column with default `false` to avoid destructive schema migrations.

## Rationale

- Unifying memory allows facts learned in Chat to automatically inform the Agent when working in the matching workspace.
- Removing phantom encryption restores honesty to the application's documented security posture.
- Consolidating the Session Usage view eliminates redundant UI code and navigation clutter.

## Consequences

- Memory queries and retrieval pipelines must supply the active workspace and conversation context to retrieve appropriate scoped records.
- Memory schema migrations must remain strictly additive.

## Evidence

- **Documented:** Architecture review records identify the fragmented memory systems as an architectural weakness and record the decision to unify memory into scopes.
- **Documented:** Feature audit records document the merger of Session Usage into Memories and the removal of the phantom encryption toggle.
- **Documented:** Contemporary implementation unified `IMemoryStore` with scopes, updated the database schema, and removed the standalone Session Usage panel.

## Related ADRs

- **Preceded by:** ADR-0000 (Founding Architecture), ADR-0006 (SQLite Migration Strategy).
- **Related to:** ADR-0010 (Shared ContextPackBuilder), ADR-0017 (Workspace-as-Organizing-Concept).
