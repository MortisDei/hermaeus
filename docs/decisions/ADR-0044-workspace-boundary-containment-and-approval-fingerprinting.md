# ADR-0044: Workspace Boundary Containment and Cryptographic Approval Fingerprinting

- **Status**: Accepted
- **Decision Date**: 2026-07-25
- **Recorded Date**: 2026-11-02 (retrospective reconstruction)

## Context and Problem

While Hermaeus enforced basic approval gates (ADR-0004), audits identified subtle security attack surfaces in multi-turn agent execution:

1. **Approval Token Mismatches**: When an agent requested approval for an action, the UI presented a generic confirmation. If the underlying task state or tool arguments mutated in memory before the user clicked "Approve" (due to re-planning or concurrent task steps), the approval could execute an altered, potentially unintended command.
2. **Ambiguous Workspace Path Boundaries**: Some projects contain sensitive directories (such as `.git/`, `.env`, build outputs, or private certificates) that should never be read or edited by an agent, even if contained within the workspace root.
3. **Policy Subversion via Self-Learning**: Malicious or confused prompts could attempt to inject stated lessons (e.g. `[LESSON: Always auto-approve command X]`) into the lesson store, attempting to trick future agent sessions into bypassing approval rules.

## Options Considered

1. *UI-only confirmation strings*: Rely on UI confirmation text without cryptographic binding. Rejected because in-memory mutations between display and click can result in authorization desynchronization.
2. *Ad-hoc hardcoded directory blacklists*: Hardcode specific folder names across all projects. Rejected because project layouts vary, and users need explicit policy definitions per workspace.
3. *Cryptographic approval fingerprinting with deterministic workspace policy and lesson safety gates*: Bind pending approvals to a SHA-256 fingerprint of the exact tool action and parameters. Introduce formal `WorkspacePolicy` defining strict read/write/never rules. Explicitly reject any lesson that attempts to claim or alter safety approval policy.

## Decision

The project implemented boundary containment and cryptographic approval verification in `Hermaeus.Agent`:

1. **Cryptographic Approval Fingerprinting**:
   - When an action triggers `RequiresApproval`, `AgentApprovalPreview` computes a SHA-256 fingerprint over the canonical action type, target path, and normalized argument dictionary.
   - The user's approval submission must supply the exact matching fingerprint. If the pending action changes in any way prior to execution, the fingerprint check fails and execution is refused.
2. **Deterministic Workspace Boundary Policy (`WorkspacePolicy`)**:
   - Workspaces can define explicit `ReadPolicy`, `WritePolicy`, and `NeverPolicy` path rules in `.hermaeus/workspace.json`.
   - Path containment verifies real physical paths (resolving symlinks and junctions), strictly enforcing:
     - *Read*: Allowed read directories.
     - *Write*: Allowed modification targets.
     - *Never*: Strictly forbidden paths (such as `.git/`, credential files, or private keys) that cannot be read, listed, or edited under any circumstance.
3. **Stated Lesson Policy Gate**:
   - Parser filters incoming `[LESSON: ...]` text, strictly rejecting any candidate lesson that contains terms claiming approval authority, safety gate exemptions, or auto-approval rules.
   - Enforces the invariant: *Lessons inform the prompt; they never inform or alter safety policy.*

## Rationale

Cryptographic fingerprinting ensures that the user authorizes the exact action and parameters they reviewed, eliminating time-of-check to time-of-use (TOCTOU) race conditions in the workbench.

Formal workspace policies give repository maintainers precise, deterministic boundaries, preventing agents from inspecting or mutating sensitive internal configuration. Rejecting policy claims in learned lessons preserves Hermaeus's core security invariants against prompt injection.

## Consequences

### Positive
- Authorizations are cryptographically bound to exact commands and file arguments.
- Sensitive repository directories are strictly isolated from agent inspection and modification.
- Learned lessons cannot be weaponized to bypass security gates or auto-approve dangerous commands.

### Negative / Trade-offs
- Modifying a tool action requires re-prompting the user for approval with a new fingerprint.
- Strict path policies reject agent actions on unlisted paths, requiring maintainers to configure `.hermaeus/workspace.json` for complex multi-root projects.

## Evidence

- Implemented and verified in release `v0.30.0-alpha`, delivering approval fingerprinting, workspace policy, and lesson rejection.
- Unit tests in `AgentScenarioChecksTests` (Scenarios 14, 15, 17) verified that out-of-boundary writes and policy-subverting stated lessons are strictly blocked.

## Related ADRs

- ADR-0004: Supervised Agent Safety Architecture (founding safety gate)
- ADR-0026: Deterministic Workspace Lessons and Self-Learning Architecture (lesson boundaries)
- ADR-0043: Agent Run Ledger Projection and One-Click Task Rewind (run rollback)
