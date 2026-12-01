# ADR-0019: Shared Dependency Injection Composition Root

- **Status:** Accepted
- **Decision Date:** 2026-07-11
- **Recorded Date:** 2026-11-02 (retrospective)

## Context and Problem

Originally, all service configuration and dependency injection (DI) registrations resided directly in the desktop application entry point (`Aether.Desktop/App.axaml.cs`).

Following Review Round 1, the architecture expanded to support a headless host (`Aether.LocalApi`) capable of running as a background service without a graphical user interface. Both the desktop GUI and the headless host require an identical underlying graph of core services:
- LLM composite routing and runtime process supervision
- SQLite storage repositories and schema migration runners
- RAG retrieval pipelines and ONNX rerankers
- Agent workbench tools and safety gates
- Secret store resolvers and redaction filters

Allowing each host head to maintain its own DI setup created significant maintenance risks:
1. Service registrations would inevitably drift, causing headless endpoints to miss services or configurations registered only in the desktop head.
2. The headless host could not simply reference `Aether.Desktop`, because `Aether.Desktop` contains Avalonia UI controls, AXAML views, and graphical window lifecycles.

## Options Considered (where evidenced)

- **Duplicate Registrations Across Hosts:** Maintain independent service registration classes in `Aether.Desktop` and `Aether.LocalApi`. Rejected during post-R1 review as a maintenance hazard that would lead to synchronization bugs.
- **Shared Headless Composition Library (`Aether.Composition`):** Extract the complete non-UI dependency injection graph into a dedicated, UI-free assembly referenced by all application heads.

## Decision

1. **Establish Aether.Composition:** Create a dedicated project (`Aether.Composition`) responsible solely for service registration and composition.
2. **Unified Core Graph Registration:** Centralize non-UI service wiring in `Aether.Composition`. Both `Aether.Desktop` and `Aether.LocalApi` invoke this shared registration method during startup.
3. **UI-Free Boundary Enforcement:** Enforce via architecture guard tests that `Aether.Composition` maintains zero package references or namespace dependencies on `Avalonia` or presentation libraries.

## Rationale

- Ensures all application hosts (desktop GUI, headless API server, and automated integration test harnesses) resolve an identical, verified service graph.
- Prevents UI presentation dependencies from leaking into headless server or background processes.

## Consequences

- Introducing a new core service requires updating the shared registration in `Aether.Composition`.
- UI-specific view models and window factories remain registered separately within `Aether.Desktop`.

## Evidence

- **Documented:** Architecture assessment records verify the split of the composition root into `Aether.Composition`, noting that both the desktop app and the local API host consume it without UI leakage.
- **Documented:** Solution structure confirms `Aether.Composition` as the shared non-UI dependency root for `Aether.Desktop` and `Aether.LocalApi`.

## Related ADRs

- **Preceded by:** ADR-0000 (Founding Architecture), ADR-0012 (Architectural Layering Enforcement).
- **Related to:** ADR-0020 (Headless Local API Substrate).
