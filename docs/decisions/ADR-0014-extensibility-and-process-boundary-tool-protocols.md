# ADR-0014: Extensibility Architecture: Bounding Plugins and Adopting Process-Boundary Tool Protocols

- **Status:** Accepted
- **Decision Date:** 2026-07-06
- **Recorded Date:** 2026-11-02 (retrospective)

## Context and Problem

As the Agent Workbench matured, extending the application with third-party tools, external data sources, and custom actions was evaluated during Review Round 1 (July 2026).

Designing an extensibility mechanism required choosing an architectural boundary:
1. An in-process plugin architecture, loading third-party .NET assemblies directly into the host application runtime.
2. An out-of-process tool protocol operating across operating system process boundaries.

The project's non-negotiable principles prioritize security-conscious defaults, low dependency churn, and transparent user approval gates. Introducing an extensibility model threatened to destabilize these guarantees if third-party code could run with host application privileges.

## Options Considered (where evidenced)

- **In-Process Plugin Framework for 1.x:** Dynamically loading third-party assemblies into the running application process using .NET `AssemblyLoadContext`. Evaluated during architectural review and rejected for the 1.x release cycle. In-process plugins require long-term ABI stability, complex memory isolation, and extensive security sandboxing to prevent plugins from bypassing agent approval gates or reading secrets in process memory. The review noted this could be revisited narrowly at the 2.0 horizon if external tool protocols proved insufficient.
- **Out-of-Process Tool Protocol (Model Context Protocol):** Adopt the open Model Context Protocol (MCP) as a client. Tool integrations run in separate child processes and communicate over standard input/output (stdio) or local endpoints. Every tool invocation flows through Hermaeus's existing deterministic risk classification and UI approval queue.

## Decision

1. **Reject In-Process Plugins for 1.x:** Forbid in-process dynamic assembly loading for third-party extensions during the 1.x release series. Focus on internal feature composition before exposing external extensibility. Narrow reconsideration is reserved for the 2.0 horizon.
2. **Adopt Model Context Protocol (MCP) as the 2.0 Extensibility Target:** Design future agent tool extensibility around an MCP client implementation. When external tool capabilities are introduced, tool servers will execute as separate external processes rather than in-process code.
3. **Preserve Deterministic Gate Enforcement:** All future tool calls discovered via external protocols must remain subject to the host application's deterministic safety gate (`AgentSafetyGate`) and human-in-the-loop approval queue.

## Rationale

- An in-process plugin architecture is one of the most complex abstractions to maintain safely; isolating third-party tools to external processes eliminates binary compatibility and process-memory leakage risks.
- Adopting an open standard like MCP avoids proprietary vendor lock-in while leveraging an emerging multi-provider ecosystem without maintaining a bespoke plugin SDK.

## Consequences

- Third-party extensions are not supported during the 1.x release cycle.
- External tool integration is planned for the 2.0 development horizon, requiring an MCP client implementation and child process lifetime management.

## Evidence

- **Documented:** Architectural opportunities review explicitly documents the rejection of a plugin architecture for 1.x ("REJECT for 1.x, revisit narrowly at 2.0") and records the adoption of MCP client tool orchestration for the 2.0 horizon.

## Related ADRs

- **Preceded by:** ADR-0000 (Founding Architecture), ADR-0004 (Supervised Agent Safety Architecture).
- **Related to:** ADR-0001 (Shell-Free Process Execution).
