# ADR-0023: Local Application Lifecycle Journaling for Native Runtimes

- **Status:** Accepted
- **Decision Date:** 2026-07-11
- **Recorded Date:** 2026-11-02 (retrospective)

## Context and Problem

Hermaeus relies on native C and C++ libraries (primarily `Microsoft.ML.OnnxRuntime` for cross-encoder reranking and Kokoro speech synthesis).

Unmanaged native dependencies present distinct reliability challenges compared to pure managed .NET code:
1. Native runtime bugs, memory access violations, or incompatible GPU driver states can terminate the operating system process immediately without raising catchable .NET exceptions or executing `finally` blocks.
2. Standard managed exception handlers and in-memory loggers do not execute during fatal native aborts, leaving no post-mortem diagnostic trace on disk.
3. Upon restarting, the application had no record of how or why the previous session ended, frequently repeating the fatal native operation (such as loading an incompatible model tensor) in an unassisted crash loop.

## Options Considered (where evidenced)

- **Managed Exception Interception:** Rely on `AppDomain.UnhandledException` or task scheduler unobserved exception handlers. Ineffective: unmanaged segmentation faults and driver crashes terminate the OS process abruptly before managed exception events can execute.
- **Local Preflight Lifecycle Journal:** Maintain a lightweight, disk-persisted journal that records session status and writes immediate preflight markers prior to invoking dangerous native runtime initialization calls.

## Decision

1. **Establish AppLifecycleJournalService:** Place `AppLifecycleJournalService` in `Aether.Core.Services` so that all subsystems (Desktop, Services, Rag, and Voice) can record lifecycle state without violating dependency layering.
2. **State Journaling:** Persist an atomic JSON journal (`app_lifecycle.json`) in the local data directory recording:
   - Unique session ID and start timestamp.
   - `CleanExit`: boolean flag initialized to `false` at startup and updated to `true` during orderly application shutdown.
   - `LastOperation`: preflight marker written immediately before dangerous native actions (such as allocating ONNX runtime sessions or probing GPU backends).
3. **Doctor Diagnostic Surfacing:** On startup, the inspection engine inspects `app_lifecycle.json`. If `CleanExit` is `false`, Doctor reports an unclean prior termination and surfaces the recorded `LastOperation` to help the user identify crashing native components.
4. **Local-Only Privacy:** Keep lifecycle journaling strictly on the local machine; crash evidence is never transmitted across the network.

## Rationale

- Ensures forensic visibility into unmanaged native crashes where normal runtime logging fails.
- Allows the user and diagnostic tools to identify specific failing models or driver initializations before re-executing them.

## Consequences

- Incurs a small disk write during application startup, shutdown, and immediately before major native session allocations.
- Sudden host power cuts or force-kills (`kill -9` / Task Manager termination) will be flagged on next launch as an unclean termination.

## Evidence

- **Documented:** The Round 2 roadmap (Phase 4: Product Hardening) records the decision to establish local-only crash evidence via `AppLifecycleJournalService` in `Aether.Core.Services`, wired into ONNX session loading and Doctor checks.
- **Documented:** Contemporary implementation introduced the journal service and integrated it into RAG reranker initialization and application lifecycle handlers.

## Related ADRs

- **Preceded by:** ADR-0000 (Founding Architecture), ADR-0002 (Native ONNX Reranker), ADR-0005 (Atomic Persistence), ADR-0009 (Unified Inspection Engine), ADR-0018 (Native In-Process Voice).
