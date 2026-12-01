# ADR-0004: Supervised Agent Safety Architecture

- **Status:** Accepted
- **Decision Date:** 2026-05-12
- **Recorded Date:** 2026-11-02 (retrospective)

## Context and Problem

To assist developers within local software repositories, Hermaeus introduced an Agent Workbench capable of reading workspace files, proposing code changes, and running diagnostic tools.

Allowing language models to execute filesystem and shell operations on a user's machine creates substantial risks:
1. Model hallucination or prompt injection could trigger unintended file deletions, data destruction, or arbitrary shell execution.
2. Prompt-based safety guidelines ("do not delete files without asking") are inherently unreliable and easily subverted by adversarial or confusing inputs.
3. Applying patches to files that have been modified concurrently by the user in an external editor could silently overwrite user work.
4. Without structured audit trails, diagnosing erratic agent decisions after the fact is difficult.

## Options Considered (where evidenced)

- **Autonomous Agent with Prompt Safeguards:** Relying on system prompts to bound model behavior. Rejected: prompt boundaries lack deterministic enforcement and cannot protect against prompt injection or model degradation.
- **Deterministic Programmatic Policy Gate:** Implement a strict, non-bypassable supervisory layer in compiled C# code that intercepts every tool call, classifies risk deterministically, enforces user approvals, and records sequential traces.

## Decision

1. **Dedicated Agent Subsystem:** Establish `Aether.Agent` as an isolated project with its own tool abstractions, task state management, and safety boundaries.
2. **Read-First Execution Contract:** Tasks operate in a read-first posture. The agent is permitted to explore, search, and inspect the workspace without interruption, but cannot mutate disk state without proposing a plan.
3. **Deterministic Risk Classification (`AgentSafetyGate`):**
   - **Low Risk (Allowed):** Read-only operations (`list_files`, `search_files`, `read_file`, `summarize_file`, `inspect_git_diff`).
   - **Medium Risk (Requires Approval):** File modifications, patch proposals, and content writes.
   - **High Risk (Requires Approval):** High-impact actions (`delete_file`, `run_command`, `install_package`, network access, git commit/push).
   - **Blocked:** Any unrecognized or unregistered tool name.
   - The risk level is calculated deterministically in C#; language models have no capability to downgrade or bypass risk evaluations.
4. **Stale Write Detection (`baseHash`):** When proposing file modifications via draft patches, the agent records the SHA-256 hash of the target file at proposal time (`baseHash`). The application checks this hash before applying the patch and aborts if the file has changed on disk.
5. **State and Trace Persistence:**
   - Authoritative task state is persisted to a dedicated task directory (`tasks/<taskId>/task_state.json`).
   - Agent steps, tool evaluations, and user approval decisions are appended sequentially to a JSONL log file (`tasks/<taskId>/agent.trace.jsonl`) for inspection and debugging.

## Rationale

- Programmatic safety gates enforce hard security invariants in host application code regardless of model capability or prompt contents.
- `baseHash` validation helps prevent accidental overwrites of concurrent edits made in external editors.
- Sequential JSONL traces provide an inspectable record of agent actions and user approvals.

## Consequences

- The agent cannot operate as a fully autonomous unattended background daemon; all write operations require human review in the UI review queue.
- `baseHash` verification detects changes between proposal and application, but is not an atomic transactional filesystem lock; concurrent writes during the brief window between hash verification and file writing could still race.
- Trace logs provide an append-only audit trail within the application, but are plain text files that are not cryptographically signed or tamper-proof against local modification.
- Managing task state on disk creates many small files, requiring structured indexing and eventual retention limits.

## Evidence

- **Documented:** Agent tools, task state persistence, and `AgentSafetyGate` were introduced together in the initial agent workbench implementation.
- **Documented:** The agent subsystem reference document establishes risk levels, the read-first loop, patch semantics, and trace contracts.
- **Documented:** Architecture review documentation identifies the deterministic safety model as a core structural strength.

## Related ADRs

- **Preceded by:** ADR-0000 (Founding Architecture and Platform Selection), ADR-0001 (Shell-Free Process Execution).
- **Related to:** ADR-0005 (Atomic persistence for task state files).
- **Related to:** ADR-0006 (SQLite migration strategy and `task_index.db`).
