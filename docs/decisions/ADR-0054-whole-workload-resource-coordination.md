# ADR-0054: Whole-Workload Resource Coordination and Adaptive Planning

- **Status**: Accepted
- **Decision Date**: 2026-09-06
- **Recorded Date**: 2026-11-02 (retrospective reconstruction)

## Context and Problem

Hermaeus integrates multiple concurrent, resource-intensive AI subsystems: interactive chat, multi-step agent tasks, local RAG embedding and reranking, and voice synthesis. On a local desktop machine equipped with a single GPU, these subsystems historically managed their own processes and memory without coordination. 

If an agent began a large subtask while a user was conducting a chat conversation with a large context window, or if RAG ingest began embedding thousands of chunks while a local server was active, GPU memory was exhausted, causing CUDA out-of-memory errors, display driver crashes, or severe thrashing. Furthermore, naive auto-tuning systems often silently degraded configurations (e.g. silently switching to a smaller model or slashing context length) without informing the user or leaving a record of why the adjustment was made.

## Options Considered

1. *Uncoordinated OS-level preemption*: Allow each process to allocate memory freely and rely on the operating system virtual memory manager or GPU driver to handle paging. Rejected because GPU driver paging causes severe performance degradation (tokens/sec drops by 90%), and CUDA allocations frequently fail hard rather than paging cleanly.
2. *Strict global mutex queue*: Enforce a global lock allowing only one subsystem to execute at any time (e.g. locking Chat while an Agent is running). Rejected as excessively restrictive: light tasks (such as short chat turns or voice playback) can run comfortably alongside background workloads if memory is budgeted properly.
3. *Centralized whole-workload resource coordinator with adaptation receipts*: Implement a centralized resource registry (`ResourceRegistry`) and admission controller (`AdaptiveInferencePlanner`). Track total VRAM, active allocations, and pending workloads. Permit adaptive parameter adjustments strictly within a user-approved envelope, producing an immutable *adaptation receipt* explaining every decision.

## Decision

The project established the Whole-Workload Resource Coordination architecture in `Hermaeus.Services`:

1. **Centralized Resource Registry (`ResourceRegistry`)**:
   - Tracks total available physical VRAM, allocated model memory, active KV-cache footprints, CPU thread pools, and active server processes across all subsystems.
   - Provides an authoritative snapshot of system resource pressure and current allocations.
2. **Workload Admission and Adaptive Planning (`AdaptiveInferencePlanner`)**:
   - Evaluates incoming workloads (agent runs, RAG batch ingests, chat sends) prior to execution.
   - Determines whether concurrent workloads can safely coexist within memory headroom margins.
   - If memory is constrained, the planner generates bounded proposals (such as adjusting context allocations, staggering batch embedding, or queuing tasks).
3. **Adaptation Receipts Invariant**:
   - Hermaeus may adapt launch parameters only within a user-approved envelope.
   - The system must never silently switch models, drop quantization tiers, or truncate context without generating an immutable *Adaptation Receipt*.
   - Each receipt records: active workload, detected hardware, evidence used, constraints evaluated, and the explicit compromise applied.
4. **User Confirmation Transactions**:
   - Significant configuration compromises require explicit user review and confirmation before execution.

## Rationale

A workstation assistant must never deceive its user. Silently swapping a model or slashing context to make a workload fit destroys user trust and compromises output quality. 

Centralizing resource management behind an admission controller prevents out-of-memory crashes before they occur. Coupling adaptive adjustments with immutable receipts ensures that every system change is justifiable, transparent, and auditable.

## Consequences

### Positive
- GPU out-of-memory crashes from concurrent multi-subsystem workloads are prevented.
- Subsystems share hardware resources safely according to explicit admission rules.
- Users receive complete transparency regarding how and why system resources are budgeted.

### Negative / Trade-offs
- Coordinating resources adds a pre-execution admission check to all heavy tasks.
- If resources are completely saturated, background tasks must be queued or rejected until active inference completes.

## Evidence

- Implemented and verified in release `v0.39.0-beta`, delivering `ResourceRegistry` and `AdaptiveInferencePlanner`.
- Unit tests in `ResourceRegistryTests` and `AdaptiveInferencePlannerTests` verified concurrent admission gating, headroom enforcement, and adaptation receipt generation.

## Related ADRs

- ADR-0001: Shell-Free Process Supervision and Loopback Binding (process supervision)
- ADR-0037: Hardware-Aware GPU Runtime Selection and Single-Tenant Context Allocation (serving defaults)
- ADR-0039: Analytical KV-Cache Memory Budgeting and Context Sizing (KV cache math)
- ADR-0053: Empirical Lab Framework and Normalized Evidence Records (evidence foundation)
