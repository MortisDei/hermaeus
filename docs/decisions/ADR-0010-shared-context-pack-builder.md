# ADR-0010: Shared ContextPackBuilder and Unified Trace Schema

- **Status:** Accepted
- **Decision Date:** 2026-07-06
- **Recorded Date:** 2026-11-02 (retrospective)

## Context and Problem

Preparing prompts for large language models requires assembling heterogeneous information sources (system instructions, user preferences, retrieved RAG document chunks, file attachments, conversation turns) into a coherent prompt string constrained by the model's context window.

Prior to Review Round 1 (July 2026), context assembly and token budget calculations were implemented independently in three different locations:
1. `ChatViewModel`: contained private methods to estimate token usage, inject memories, append file attachments, and prune message history.
2. `RagPipeline`: formatted retrieved chunks and packed them into prompt templates.
3. `AgentContextBuilder`: assembled tools, workspace metadata, and task notes for the agent loop.

This fragmentation led to significant architectural defects:
- Core business logic (context packing and token math) was embedded inside a UI ViewModel, making it untestable without UI mock plumbing and unavailable to future headless or CLI surfaces.
- Token calculation and context truncation bugs were fixed in one place but persisted in the others.
- Chat, RAG, and Agent workflows produced three distinct, incompatible trace formats, preventing unified provenance tracking in the Context Inspector.

## Options Considered (where evidenced)

- **Retain Subsystem-Specific Packers:** Keep packing logic inline within ViewModels and pipelines. Rejected during architecture review because context packing is the central function of an AI workstation and belongs in a dedicated, testable service.
- **Shared ContextPackBuilder and Unified TraceRecord:** Extract a reusable service to assemble prioritized prompt sections within token budgets, and converge all subsystem diagnostics onto a single unified trace record schema.

## Decision

1. **First-Class ContextPackBuilder:** Extract `ContextPackBuilder` into application services. Chat, RAG, and Agent subsystems must all use this shared builder to construct prompt payloads.
2. **Prioritized Budget Enforcement:** The builder partitions context into named sections (System, Memories, Knowledge/RAG, Attachments, Conversation History), enforcing deterministic token ceilings and truncating lower-priority sections when budgets are exceeded.
3. **Unified TraceRecord Schema:** Converge diagnostic logging on a single `TraceRecord` model. Chat Trace, RAG Retrieval Trace, and Agent Execution Trace share the same underlying schema and storage, while presenting customized projections in their respective UI viewers.
4. **Trace Retention Policies:** Introduce a strict retention cap of 500 records per trace kind, preventing unbounded growth in local diagnostic stores.

## Rationale

- Relocating orchestration logic out of `ChatViewModel` restores clean MVVM separation and enables headless testing of prompt construction.
- A single context packing pipeline guarantees consistent token budgeting and prevents silent context window overflows.
- A unified trace schema ensures provenance (source citations, memory origins, tool invocations) is recorded consistently across all features.

## Consequences

- All subsystems feeding context to models must structure their inputs as formal context sections accepted by `ContextPackBuilder`.
- Traces older than the retention ceiling are automatically pruned.

## Evidence

- **Documented:** Architecture review records identify ViewModel orchestration breadth as a major structural weakness and document the decision to extract `ContextPackBuilder`.
- **Documented:** Contemporary implementation introduced `ContextPackBuilder`, converged Chat, RAG, and Agent onto it, and unified traces onto the `TraceRecord` schema.

## Related ADRs

- **Preceded by:** ADR-0000 (Founding Architecture), ADR-0004 (Agent Safety Architecture), ADR-0007 (Provider Capability Model).
- **Related to:** ADR-0008 (Scoped Memory Unification), ADR-0012 (Architectural Layering Enforcement).
