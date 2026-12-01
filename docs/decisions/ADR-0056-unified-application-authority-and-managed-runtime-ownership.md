# ADR-0056: Unified Application Authority and Managed Runtime Ownership

- **Status**: Accepted
- **Decision Date**: 2026-10-08
- **Recorded Date**: 2026-11-02 (retrospective reconstruction)

## Context and Problem

As Hermaeus evolved into a comprehensive AI workstation, lifecycle management and mutation authority became fragmented. Desktop view models owned significant operational logic (such as server lifecycle start/stop, background indexing orchestration, RAG ingest suspension during Lab runs, and task patch applications). 

This fragmentation produced three distinct architectural hazards:
1. **Host Inconsistency**: Running headless or non-UI hosts (such as `Hermaeus.LocalApi`) lacked the lifecycle orchestration owned by Desktop view models, producing inconsistent behavior between desktop and headless modes.
2. **UI-Tied Runtime Lifetimes**: If a view model was disposed or re-instantiated (such as navigating away from the Services page or re-opening a tab), server state machines were disrupted or lost track of running processes.
3. **Task Retargeting Hazards**: In-flight agent tasks could be inadvertently retargeted if the user changed the active Project selection in the sidebar, risking mutations executing against the wrong workspace directory.

## Options Considered

1. *Monolithic ViewModel coordinator*: Keep all orchestration inside `MainWindowViewModel`. Rejected because view models cannot be referenced by headless hosts, violating layering rules (ADR-0000, ADR-0012).
2. *Universal service locator / event bus*: Introduce a heavyweight global event broker. Rejected because untyped global event buses obscure call flows, degrade auditability, and introduce memory leaks.
3. *Capability-specific application authority with centralized runtime ownership*: Move lifecycle ownership into core service registries in `Hermaeus.Services` and `Hermaeus.Agent`. Decouple runtime process management from UI view models; freeze task-to-project associations at task creation; and introduce immutable operation snapshots to track asynchronous work authoritatively.

## Decision

The project established a unified application authority and runtime ownership architecture in `Hermaeus.Services` and `Hermaeus.Agent`:

1. **Authoritative Managed Runtime Ownership**:
   - `ServerProcessManager` and runtime registries own server lifetimes keyed by stable server IDs.
   - View models act strictly as presentation clients that project server state and issue commands, rather than owning process handles directly.
   - Navigating between UI panels never interrupts active server processes or ongoing health polling.
2. **Frozen Task Workspace Authority**:
   - An agent task's Project association and workspace path are permanently frozen at task creation.
   - Changing the active Project or workspace in the sidebar does not retarget in-flight or background tasks.
   - Cross-task file operations addressing identical files must acquire a target write lock and verify expected pre-images, preventing concurrent overwrite races.
3. **Structured Operation Lifecycle Snapshots**:
   - Long-running workflows (Lab experiments, RAG ingest, benchmark evaluations, agent runs) report progress through structured, immutable operation snapshots.
   - Snapshots track: unique Operation ID, capability domain, owner session epoch, monotonic revision, timestamps, progress, and terminal evidence receipts.
4. **Coordinated Service Suspension and Restore**:
   - Background tasks (such as watched RAG source re-indexing or Recall backfilling) are formally suspended during high-priority operations (such as Lab runs or benchmarks) and restored automatically upon completion, leaving audit receipts if restoration encounters failures.

## Rationale

Decoupling operational authority from UI view models establishes a robust, headless-ready architecture. Runtimes, agent runs, and background indexing are managed by authoritative services, ensuring that closing tabs, switching views, or running headlessly behaves identically and safely.

Freezing project and workspace bindings at task creation guarantees workspace containment: an agent cannot be tricked or accidentally diverted into mutating files outside its designated project directory.

## Consequences

### Positive
- Server lifecycles and background tasks survive desktop UI navigation without state corruption.
- Headless hosts (`Hermaeus.LocalApi`) share identical operational authority with the desktop shell.
- Concurrent file operations across tasks are protected by target write locks and pre-image checks.

### Negative / Trade-offs
- View models must interact with services via command and snapshot subscriptions rather than direct method invocation.
- Operation tracking requires managing monotonic state snapshots and cancellation tokens across all long-running workflows.

## Evidence

- Implemented and verified in release `v0.40.0-beta`, delivering centralized runtime ownership and mutation authority.
- Integration tests in `ServerProcessManagerLifecycleTests` and `AgentTaskAuthorityTests` verified that UI navigation does not terminate servers and that task workspace bindings remain immutable.

## Related ADRs

- ADR-0001: Shell-Free Process Supervision and Loopback Binding (process supervision)
- ADR-0004: Supervised Agent Safety Architecture (agent safety gate)
- ADR-0012: Architectural Layering and Interface Consolidation (layering rules)
- ADR-0043: Agent Run Ledger Projection and One-Click Task Rewind (run rollback)
- ADR-0054: Whole-Workload Resource Coordination and Adaptive Planning (resource admission)
