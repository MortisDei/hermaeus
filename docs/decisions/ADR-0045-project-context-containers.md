# ADR-0045: Unified Project Containers Across Subsystems

- **Status**: Accepted
- **Decision Date**: 2026-07-26
- **Recorded Date**: 2026-11-02 (retrospective reconstruction)

## Context and Problem

As Hermaeus expanded to include Chat, Agent Workbenches, RAG Datasets, and Scoped Memories, each subsystem maintained its own isolated settings and paths. When switching between work contexts (for example, switching from a Python web service to a C# desktop project), users had to manually re-select the workspace directory on the Agent page, re-attach the relevant RAG dataset in Chat, select appropriate model configurations, and re-enter custom system instructions.

This fragmentation caused cognitive friction and configuration errors (e.g. accidentally running agent tasks against the wrong workspace, or querying an outdated RAG dataset in chat). The application needed a primary, unified organizing container that bound all workspace-scoped capabilities together.

## Options Considered

1. *Global workspace folder convention*: Treat the filesystem directory as the only project definition, storing all configurations in a `.hermaeus/` folder in that directory. Rejected because users frequently work on projects spanning multiple directories or want to configure project defaults before cloning or opening folders.
2. *Ad-hoc multi-tab sync*: Have each view model listen to path changes in other view models. Rejected as brittle, creating circular update loops and high coupling across view models.
3. *Centralized Project entity and store (`ProjectStore`)*: Introduce a first-class `Project` model in `Hermaeus.Core` managed by `ProjectStore`, binding workspace path, preferred model, default RAG dataset, custom system instructions, and memory scopes into a single selectable container.

## Decision

The project established the Project as the primary organizing container in `Hermaeus.Core` and `Hermaeus.Services`:

1. **First-Class Project Model**:
   - Added `Project` model containing: `Id`, `Name`, `WorkspacePath`, `DefaultModelId`, `DefaultRagDatasetId`, `SystemInstructions`, and `Tags`.
   - Managed by `ProjectStore` in `Hermaeus.Services`, persisting definitions to SQLite under the data root.
2. **Unified Subsystem Binding**:
   - Selecting an active project in the application switcher automatically propagates state across all subsystems:
     - *Agent*: Sets active workspace path and loads workspace boundary policies.
     - *Chat*: Binds the default RAG dataset and custom system instructions.
     - *Memory*: Scopes memory searches and recalls to the project ID.
     - *Runtime*: Pre-selects the preferred model.
3. **Zero-Ceremony Creation**:
   - Opening an unmanaged directory or creating a new workspace automatically generates or updates a matching Project entity without interrupting user workflows.

## Rationale

Unifying disparate subsystem configurations behind a single Project entity eliminates repetitive manual setup and context-switching errors. Users define their project preferences once; switching projects seamlessly aligns the agent workspace, chat retrieval, and prompt instructions.

Centering the architecture on Projects mirrors how software engineers actually work, transforming Hermaeus from a collection of loosely related tools into a cohesive local-first workstation.

## Consequences

### Positive
- One-click context switching aligns Agent, Chat, RAG, and Memory seamlessly.
- Eliminates accidental execution of agent tasks in the wrong workspace or querying mismatched datasets.
- System prompt instructions and preferred models are saved per project.

### Negative / Trade-offs
- Subsystems must subscribe to project switch events and cleanly cancel in-flight operations when the active project changes.
- Project metadata adds another entity table to the application data root.

## Evidence

- Implemented and verified in release `v0.31.0-alpha`, delivering `ProjectStore`, `Project` models, and project switcher UI.
- Unit tests verified project CRUD operations and automatic propagation of workspace paths and dataset IDs to Chat and Agent view models.

## Related ADRs

- ADR-0008: Scoped Memory Store Architecture (workspace scoping)
- ADR-0017: Workspace as Organizing Concept (workspace manifest)
- ADR-0042: Direct RAG Dataset Attachment to Chat Conversations (dataset binding)
- ADR-0046: Federated Local Search Index via Reciprocal Rank Fusion (project search)
