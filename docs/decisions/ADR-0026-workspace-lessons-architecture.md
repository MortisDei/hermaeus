# ADR-0026: Deterministic Workspace Lessons and Self-Learning Architecture

- **Status**: Accepted
- **Decision Date**: 2026-07-08
- **Recorded Date**: 2026-11-02 (retrospective reconstruction)

## Context and Problem

As an agent performs tasks within a workspace, it repeatedly discovers environment-specific idiosyncrasies, such as required build flags, test scripts, project conventions, or tools that fail in specific directories. Without a persistent self-learning mechanism, every new task began from scratch, frequently repeating identical mistakes and re-exploring dead ends.

However, incorporating self-learning into an approval-gated local workstation introduces significant safety and reliability risks. If an agent could modify its own security policies or approval rules through learned habits, approval gates would quickly degrade. Furthermore, unstructured LLM self-reflection is prone to hallucinations and false generalisations.

## Options Considered

1. *Unstructured LLM reflection in system memory*: Have the language model write free-form reflection notes at the end of each task into general chat memory. Rejected because free-form text lacks verifiable evidence, cannot be ranked or decayed deterministically, and pollutes general conversation memory.
2. *Adaptive security rules*: Allow the agent to automatically mark frequently approved commands as auto-approved. Strictly rejected as a violation of non-negotiable security invariants (ADR-0004).
3. *Deterministic evidence-backed lesson store*: Implement a dedicated SQLite store (`agent/lessons.db`) recording deterministic outcomes from command executions, patch applications, and approval interactions. Inject high-confidence lessons into task prompts while keeping the safety gate completely separate.

## Decision

The project established a deterministic self-learning architecture in `Hermaeus.Agent`:

1. **Dedicated Lesson Store (`ILessonStore`)**: Implemented `SqliteLessonStore` backed by `agent/lessons.db` under the data root, recording structured observations keyed by scope (Workspace or Global) and semantic signature.
2. **Deterministic Evidence Sources**: Lessons originate primarily from objective runtime signals:
   - Command outcomes (exit code success vs. failure).
   - Patch application results (successful hunks vs. rejects or syntax errors).
   - User approval actions (explicit approval or rejection).
   - Explicit user corrections or stated lessons via `[LESSON: ...]` syntax.
3. **Evidence-Weighted Confidence**: Each lesson tracks evidence count, last observed timestamp, and success/failure counts. Confidence grows asymptotically with repeated confirming evidence and decays when contradicted.
4. **Strict Boundary with Safety Gates**: Lessons inform the language model prompt; they never inform or bypass the `AgentSafetyGate`. Approval rules remain strictly deterministic and immutable regardless of historical lesson confidence.
5. **Inspectable and Manageable**: Lessons are fully exposed in the Agent workbench UI, where users can inspect, edit, or delete them at any time.

## Rationale

Anchoring learning in concrete runtime observations (command exit codes, patch results, user rejections) ensures that lessons reflect verifiable reality rather than LLM speculation. 

Keeping safety policy completely independent of learned lessons maintains Hermaeus's core security invariants. The model learns how to be more effective within the workspace, but never gains the ability to circumvent approval gates.

## Consequences

### Positive
- The agent avoids repeating known syntax or build errors across tasks in the same workspace.
- Learning is auditable, evidence-backed, and reversible by the user.
- Security posture remains fully intact with zero gate bypass vulnerabilities.

### Negative / Trade-offs
- Stored lessons require periodic relevance filtering and decay to prevent prompt bloat.
- Signature generation must be carefully designed to prevent false contradictions or partitioned duplicate rows.

## Evidence

- Unit and integration tests verified that command failures and patch rejections reliably create and reinforce lesson records.
- Architecture guard tests confirmed that `AgentSafetyGate` has no dependency on `ILessonStore`.

## Related ADRs

- ADR-0004: Supervised Agent Safety Architecture (immutable approval gates)
- ADR-0008: Scoped Memory Store Architecture (scope model)
- ADR-0024: Autonomous Multi-Step Agent Loop and Transcript Journaling (loop integration)
- ADR-0028: Lesson Contradiction Resolution and Terminal Outcome Learning (v2 signature model)
