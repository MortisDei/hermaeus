# ADR-0006: SQLite Storage Migration Strategy

- **Status:** Accepted
- **Decision Date:** 2026-05-18
- **Recorded Date:** 2026-11-02 (retrospective)

## Context and Problem

Hermaeus relies on local SQLite databases across multiple subsystems:
- `conversations.db`: conversation metadata and chat message history
- `memories.db`: long-term user memories and facts
- `rag_datasets.db`: document chunk metadata and keyword index
- `agent/task_index.db`: indexing agent tasks for fast search and listing

In the initial implementation, tables were initialized using simple `CREATE TABLE IF NOT EXISTS` statements during repository connection opening. As the feature set expanded across alpha releases, database schemas required structural changes (such as adding columns, indices, and new tables).

Without a structured schema migration mechanism:
1. Upgrading existing user databases resulted in runtime errors when new code queried columns that did not exist in previously initialized databases.
2. Relying on ad-hoc `ALTER TABLE` statements inside try-catch blocks was untracked, difficult to test, and prone to silent failures.
3. Adopting a full Object-Relational Mapping (ORM) framework like Entity Framework Core would introduce significant dependency weight, runtime reflection overhead, and complex startup costs contrary to the project's dependency discipline.

## Options Considered (where evidenced)

- **Entity Framework Core Migrations:** Standard .NET ORM migration system. Inferred rejection: brings heavy transitive NuGet packages and runtime overhead for simple embedded local databases.
- **Ad-hoc Inline Schema Checks:** Running conditional SQL statements on connection open. Rejected during storage migration refactoring as unmaintainable as schema versions multiplied.
- **In-House Versioned Additive Migration Runner (`SqliteMigrationRunner`):** A small, self-contained C# component (~70 lines) that executes versioned, sequential SQL migration scripts and records applied versions in a metadata table.

## Decision

1. **In-House Migration Runner:** Create `SqliteMigrationRunner` using direct `Microsoft.Data.Sqlite` commands without ORM dependencies.
2. **Migration Tracking Table:** Store applied migration versions in an internal table in each SQLite database:
   ```sql
   CREATE TABLE IF NOT EXISTS _migrations (
       version INTEGER PRIMARY KEY,
       applied_at TEXT NOT NULL
   );
   ```
3. **Strictly Additive Migrations:** All schema changes must be strictly additive (`CREATE TABLE`, `CREATE INDEX`, `ALTER TABLE ... ADD COLUMN`). Destructive schema migrations (`DROP COLUMN`, `DROP TABLE`, or destructive data rewrites) are prohibited to ensure user data integrity and downgrade safety.
4. **Rebuildable Agent Index (`task_index.db`):** Use SQLite to index agent tasks for fast UI sorting and filtering, while maintaining `task_state.json` on the filesystem as the authoritative source of truth. If `task_index.db` is missing or corrupted, it can be rebuilt by re-scanning task directories.

## Rationale

- A small internal runner provides complete control over SQL execution with zero third-party framework overhead.
- Strictly additive migrations ensure existing user data is never truncated or destroyed during version upgrades.

## Consequences

- Developers must write explicit raw SQL migration statements for all schema changes.
- Deprecated columns cannot be removed from SQLite tables immediately; they must be phased out cleanly by ceasing writes while retaining column definitions.

## Evidence

- **Documented:** Storage migration implementation introduced `SqliteMigrationRunner.cs` across Services, Rag, and Agent subsystems, replacing ad-hoc table creation.
- **Documented:** Unit tests verify sequential migration application and transaction rollback behavior.
- **Documented:** Architecture review documentation identifies SQLite with a shared additive migration runner as a foundational codebase strength.

## Related ADRs

- **Preceded by:** ADR-0000 (Founding Architecture and Platform Selection).
- **Related to:** ADR-0004 (Supervised Agent Safety Architecture, introducing `task_index.db`).
