# ADR-0043: Agent Run Ledger Projection and One-Click Task Rewind

- **Status**: Accepted
- **Decision Date**: 2026-07-25
- **Recorded Date**: 2026-11-02 (retrospective reconstruction)

## Context and Problem

While Hermaeus enforced strict approval gates for tool execution (ADR-0004), users experienced this trust model primarily as friction: repeatedly reviewing and approving individual file edits and commands. If an agent completed a twenty-step task that produced flawed code, the user had no simple way to undo the run. 

While individual patch reversals existed in theory, rolling back a multi-step task manually was error-prone. Reverting multiple overlapping patches in the wrong order caused merge conflicts, left newly created temporary files stranded in the workspace, and left the workspace in an inconsistent, half-modified state.

## Options Considered

1. *Git branch checkpointing*: Create a temporary git branch or stash before every agent task and hard-reset on undo. Rejected because workspaces are not guaranteed to be git repositories, and external git operations can overwrite unstaged user changes outside the task scope.
2. *Full workspace directory cloning*: Clone the entire workspace folder into a backup location before running tasks. Rejected because large workspaces (several gigabytes) incur unacceptable disk space and I/O copy overhead on every task run.
3. *Run ledger projection with pre-image recording and inverse rollback (`RevertTaskAsync`)*: Capture file pre-images (original contents and base hashes) immediately prior to any mutation. Project the task run into a pure ledger (`AgentRunLedgerBuilder`), and provide a deterministic one-click rewind operation that restores pre-images and removes created files in reverse order.

## Decision

The project implemented the Agent Run Ledger and Task Rewind subsystem in `Hermaeus.Agent`:

1. **Pre-Image Recording**:
   - Before executing `edit_file`, `create_file`, or patch tools, `AgentToolExecutor` captures the target file's pre-mutation state and SHA-256 hash.
   - For newly created files, the pre-image records non-existence.
2. **Run Ledger Projection (`AgentRunLedgerBuilder`)**:
   - Constructs a pure, auditable ledger projecting the complete footprint of an agent run:
     - Files modified (with unified diffs between pre-image and final state).
     - Files created.
     - Files deleted.
     - Commands executed and their exit codes.
3. **One-Click Task Rewind (`AgentPatchReviewService.RevertTaskAsync`)**:
   - Reverts all filesystem mutations executed by the task in reverse chronological order:
     - Restores original file contents using atomic replacement.
     - Deletes files created by the task.
     - Verifies current file hashes match post-task hashes before overwriting, preventing the accidental destruction of subsequent edits made by the user.
4. **Changes View in Workbench UI**:
   - Displays a consolidated Changes tab showing all touched files, net diffs, and an explicit "Rewind Run" action.

## Rationale

A truly trustworthy agent workbench must be reversible. Providing a deterministic one-click undo button transforms user trust from defensive caution into confident operation: users can allow agents to perform complex multi-file refactorings knowing they can restore the exact prior workspace state with a single click.

Relying on file pre-images and atomic writes keeps rollback lightweight, workspace-agnostic (requiring no Git dependency), and mathematically precise.

## Consequences

### Positive
- Users can revert an entire multi-step agent run instantly without leaving orphaned files or broken edits.
- The Changes view provides an immediate, unified summary of everything an agent altered during a task.
- Hash preflight checks prevent rewinding from stomping on concurrent user modifications.

### Negative / Trade-offs
- Storing pre-images in task state consumes storage proportional to the size of modified files.
- Command executions (e.g. `npm install`, network calls) cannot be undone via filesystem restoration; they remain recorded in the ledger as historical events.

## Evidence

- Implemented and verified in release `v0.30.0-alpha`, delivering `AgentRunLedgerBuilder`, `RevertTaskAsync`, and the Changes UI.
- Unit tests in `AgentPatchReviewServiceTests` verified clean reversal of multi-file modifications and newly created files.

## Related ADRs

- ADR-0004: Supervised Agent Safety Architecture (approval gates)
- ADR-0005: Atomic State Persistence and Corruption Recovery (atomic writes)
- ADR-0024: Autonomous Multi-Step Agent Loop and Transcript Journaling (transcript logs)
- ADR-0044: Workspace Boundary Containment and Approval Fingerprinting (security hardening)
