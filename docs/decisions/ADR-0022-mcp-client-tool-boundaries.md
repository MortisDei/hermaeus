# ADR-0022: Model Context Protocol (MCP) Client and Tool Execution Boundaries

- **Status:** Accepted
- **Decision Date:** 2026-07-11
- **Recorded Date:** 2026-11-02 (retrospective)

## Context and Problem

In accordance with ADR-0014, Hermaeus adopted the Model Context Protocol (MCP) as a client to support extensible agent tools without loading third-party code into the host application process. MCP servers run as external child processes communicating with Hermaeus via JSON-RPC over standard input and output (stdio).

Early code audits of the initial MCP client implementation identified several critical operational and safety vulnerabilities:
1. **Unverified Forwarding:** The execution bridge (`McpToolBridge`) forwarded model tool calls to external servers without verifying whether the server had actually declared the requested tool during the initial `tools/list` handshake.
2. **All-or-Nothing Exposure:** Enabling an MCP server exposed all of its tools unconditionally; users had no mechanism to allow a benign tool (such as reading a file) while blocking a dangerous tool (such as executing a command) from the same server.
3. **Stream Deadlocks:** The client did not asynchronously drain standard error streams from child processes, causing MCP servers to hang indefinitely when buffer limits filled.
4. **Argument Type Flattening:** JSON-RPC argument serialization flattened typed values (numbers, booleans, arrays) into strings, breaking servers expecting strict JSON schemas.

## Options Considered (where evidenced)

- **Unrestricted Tool Forwarding:** Trust external servers and models without local allowlists or declaration verification. Rejected during code audit as a safety hazard that undermined application boundaries.
- **Handshake Verification and User Allowlists:** Verify every tool call against the server's declared capabilities, add user-configurable per-server allowlists, and harden stream handling.

## Decision

1. **Tool Declaration Verification:** Before forwarding a tool call, `McpToolBridge` verifies that the target tool was explicitly advertised by the server in its `tools/list` response. Calls to unadvertised tool names are rejected immediately.
2. **Per-Server Tool Allowlists:** Add `McpServerConfig.AllowedTools`. If populated, only tools explicitly permitted by the user are exposed to the agent and model; all other tools declared by that server are filtered out.
3. **Process Stream Hardening:**
   - Asynchronously consume standard error from MCP child processes, routing lines to the diagnostic log buffer to prevent pipe deadlocks.
   - Preserve native JSON argument typing (strings, integers, booleans, nested objects) during tool parameter serialization.
   - Detect child process termination and fail pending requests immediately.
4. **Gate Enforcement:** MCP tools remain strictly subject to deterministic risk classification and approval gates (`AgentSafetyGate`); external tools cannot bypass user review.

## Rationale

- Enforcing tool declaration checks and user allowlists provides defense-in-depth, preventing unauthorized or unexpected tool execution.
- Asynchronous stream drainage ensures misbehaved or verbose child processes cannot freeze the host application.

## Consequences

- If an MCP server updates its advertised tools, the user must update their server allowlist if restrictions are configured.
- Tool discovery requires executing the MCP initialization handshake before tools become available to the agent.

## Evidence

- **Documented:** Code audit records identify stream deadlocks, fail-fast requirements, and argument typing defects in the early MCP implementation.
- **Documented:** The Round 2 roadmap (Phase 3: MCP Hardening) details implementing per-server allowlists (`McpServerConfig.AllowedTools`) and checking tool declarations against `tools/list` before forwarding.

## Related ADRs

- **Preceded by:** ADR-0001 (Shell-Free Process Execution), ADR-0004 (Agent Safety Architecture), ADR-0014 (Extensibility Architecture).
