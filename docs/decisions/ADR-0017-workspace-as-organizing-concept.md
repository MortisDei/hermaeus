# ADR-0017: Workspace-as-Organizing-Concept and In-Repo Configuration

- **Status:** Accepted
- **Decision Date:** 2026-07-06
- **Recorded Date:** 2026-11-02 (retrospective)

## Context and Problem

Developers working across multiple projects require different AI operational contexts for each codebase:
- A specific model suited for a language or framework (for example, a specialized code model).
- A specific linked RAG dataset containing project-relevant documentation or API references.
- Tailored system instructions specifying repository coding conventions, architecture constraints, and testing rules.

Prior to Review Round 1 (July 2026), workspace configurations were stored exclusively within Hermaeus's internal application data directory. This created several friction points:
1. Workspace preferences did not travel with the repository; checking out a project on another machine or sharing it with team members required manually reconfiguring models, datasets, and prompts.
2. Project instruction files committed in the repository (such as `AGENTS.md` or `CONTRIBUTING.md`) had to be manually copy-pasted into chat prompts or agent goals.

## Options Considered (where evidenced)

- **Retain App-Internal Workspace Profiles:** Continue storing repository preferences inside internal application settings. Rejected during architectural review because project AI configuration naturally belongs with the codebase it governs.
- **In-Repository Version-Controlled Manifest (`.aether/workspace.json`):** Define a discoverable, portable JSON manifest residing directly inside the workspace directory, supported by fallback to local application profiles when no manifest is present.

## Decision

1. **In-Repo Workspace Manifest:** Introduce `WorkspaceManifestService` to read and persist repository-level AI configuration in `.aether/workspace.json` (later migrated to Project State) at the project root.
2. **Declarative Configuration Schema:** The manifest records:
   - Preferred chat model and embedding model.
   - Linked RAG dataset identifier.
   - Relative paths to project instruction files.
3. **Automatic Workspace Activation:** Selecting or opening a workspace triggers `WorkspaceActivationService`:
   - Automatically activates the preferred model and binds the linked RAG dataset across Chat, RAG, and Agent panels.
   - Reads declared instruction files directly into the agent's context pack (`AgentContextPack.ProjectInstructions`), ensuring project rules are respected without manual user prompting.
4. **Local Fallback:** If a project does not contain an in-repo manifest, the application falls back transparently to its internally stored `WorkspaceProfile`.

## Rationale

- Treating the workspace as a primary organizing concept unifies Chat, Agent, and RAG around the developer's current repository context.
- Storing configuration in-repo allows teams to version-control model recommendations and AI prompt instructions alongside source code.

## Consequences

- File paths referenced in manifests must be validated against directory traversal and symlink escape vulnerabilities.
- Activating a workspace changes active model and dataset selections across the entire application simultaneously.

## Evidence

- **Documented:** Architectural review documents record the decision to establish project-level AI configuration in an on-disk format so configuration travels with repositories.
- **Documented:** Roadmap documentation specifies "Workspace as the organizing concept" as a primary milestone, with contemporary implementation adding `WorkspaceManifestService` and folding project instructions into agent context packs.

## Related ADRs

- **Preceded by:** ADR-0004 (Agent Safety Architecture), ADR-0008 (Scoped Memory Unification), ADR-0010 (Shared ContextPackBuilder).
