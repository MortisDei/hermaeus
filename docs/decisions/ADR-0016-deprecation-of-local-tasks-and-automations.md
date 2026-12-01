# ADR-0016: Deprecation and Removal of Local Tasks and Automations

- **Status:** Accepted
- **Decision Date:** 2026-07-06
- **Recorded Date:** 2026-11-02 (retrospective)

## Context and Problem

In early alpha iterations, Hermaeus added a built-in "Tasks and Automations" feature comprising `TasksViewModel`, `AutomationScheduler`, `TasksView`, and dedicated configuration lists in `AppSettings`.

During the Review Round 1 feature audit (July 2026), all application capabilities were evaluated against their long-term maintenance cost and alignment with the product's core identity as a native AI workstation.

The audit identified that the tasks subsystem suffered from significant architectural isolation:
1. It operated as an isolated vertical feature that composed with no other subsystem (it had no integration with Chat, RAG datasets, or the Agent Workbench).
2. It competed poorly with built-in operating system schedulers (Windows Task Scheduler, systemd timers, cron) and native desktop reminder applications.
3. It added cognitive load to the application navigation bar and contributed to configuration schema bloat.

## Options Considered (where evidenced)

- **Retain and Expand:** Attempt to integrate the scheduler with the emerging Agent Workbench. Rejected during feature audit: retrofitting an ad-hoc reminder scheduler into an agent execution engine creates awkward abstractions. If agent scheduling is needed in the future, it should be designed directly within the Agent Workbench.
- **Deprecate and Remove Outright:** Completely remove the tasks panel, view models, scheduler classes, and settings schema properties to trim maintenance surface before reaching version 1.0.

## Decision

1. **Retire Subsystem:** Formally deprecate and remove the local tasks, reminders, and automation scheduler from the application.
2. **Delete Component Surface:** Delete `TasksViewModel`, `AutomationScheduler`, `TasksView`, and associated AXAML styles.
3. **Clean Navigation and Settings:** Remove the tasks sidebar icon and entry point from `MainWindow.axaml` and prune corresponding task collections from `AppSettings`.

## Rationale

- Pruning uncomposed, non-core features keeps the codebase lean and aligns engineering effort with core AI workflows.
- Eliminates unnecessary background timer threads and redundant settings properties.

## Consequences

- The application no longer provides a standalone task list or recurring alarm scheduler.
- Future scheduled agent workflows must be architected as primary agent capabilities rather than relying on legacy reminder code.

## Evidence

- **Documented:** Feature audit records document the deprecation of local tasks and automations ("Removed entirely: TasksViewModel, AutomationScheduler, TasksView... It composed with nothing and competed with every OS's native reminders").
- **Documented:** Contemporary codebase removals deleted the scheduler classes, view models, and configuration fields.

## Related ADRs

- **Preceded by:** ADR-0000 (Founding Architecture).
- **Related to:** ADR-0004 (Supervised Agent Safety Architecture).
