# ADR-0028: Lesson Contradiction Resolution and Terminal Outcome Learning

- **Status**: Accepted
- **Decision Date**: 2026-07-10
- **Recorded Date**: 2026-11-02 (retrospective reconstruction)

## Context and Problem

The initial lesson store implementation (ADR-0026) suffered from architectural flaws in its signature and capture mechanisms:

1. **Outcome Baked Into Deduplication Signatures**: Signatures included the execution result (for example, `command:dotnet build:ok` and `command:dotnet build:fail`). Because different outcomes generated distinct signatures, they created isolated rows. As a result, contradiction logic was unreachable; the store accumulated mutually contradictory lessons (such as "X succeeds" and "X fails") with high confidence on both.
2. **Permanent Approval Rejection Bias**: Only user rejections generated approval lessons (`approval:{tool}:rejected`). Because approvals never recorded counter-evidence, a single accidental rejection permanently branded a tool as rejected, with no mechanism for subsequent approvals to weaken the warning.
3. **Brittle String-Based Outcome Detection**: Command success was determined by checking whether the output string contained `"Exit code 0"`. Command timeouts produced generic failure messages without exit codes, erroneously generating false lessons claiming that the command always fails.
4. **Missing Task-Terminal Learning**: Learning from overall task success or failure remained unimplemented because tasks lacked reliable terminal states until ADR-0027.

## Options Considered

1. *Independent positive and negative lesson tracking*: Maintain separate tables for successes and failures and resolve conflicts during prompt generation using an LLM. Rejected because it introduces non-deterministic evaluation and wastes prompt tokens.
2. *Signature restructuring with unified outcome column (Schema v2)*: Redesign lesson signatures to identify only the subject, place outcomes in a separate column, enable mathematical contradiction curves, and add structured execution metadata.

## Decision

The project restructured the lesson store under Schema v2:

1. **Subject-Only Deduplication Signatures**:
   - Commands: `command:{cmd lowercased}`
   - Patches: `patch:{tool}:{path lowercased}`
   - Approvals: `approval:{tool}`
   - Outcomes (`Worked`, `Failed`, `UserRejected`) are stored strictly in the `outcome` column, allowing opposing evidence to target the same row and trigger contradiction calculations.
2. **Deterministic Contradiction and Confidence Curves**: When incoming evidence contradicts an existing row's outcome, confidence decays. If contradictory evidence persists beyond a threshold, the row's outcome flips, reflecting verified changes in the environment.
3. **Approval Counter-Evidence (`CounterOnly`)**: Approved actions record positive counter-evidence against matching `approval:{tool}` signatures only if a rejection lesson already exists. Routine approvals do not create noise rows, but legitimate approvals systematically weaken prior rejections.
4. **Structured Tool Execution Metadata**: `AgentToolResult` was updated with `int? ExitCode` and `bool TimedOut`. Command lessons are captured based on explicit exit code checks (`ExitCode == 0`), and timeouts skip lesson capture entirely.
5. **Task-Terminal Learning**: Implemented terminal outcome capture using deterministic goal tokenization (`AgentLessonText`). When tasks complete or fail, validated goal patterns capture high-level guidance for similar future workflows.
6. **Additive Schema v2 Migration**: Implemented a database migration that strips outcome suffixes from legacy signatures and consolidates duplicate rows by retaining the record with the highest evidence count.

## Rationale

Decoupling the subject identity from the outcome allows the lesson store to genuinely learn from evolving state. When a broken build is fixed, subsequent successful runs actively counteract and eventually retire the stale failure warning.

Filtering approval counter-evidence prevents cluttering the database with routine confirmations while ensuring that accidental rejections can be overcome through normal usage. Relying on process exit codes rather than string pattern matching ensures robust, deterministic outcome evaluation.

## Consequences

### Positive
- Contradictory lessons are eliminated; the agent receives unified, up-to-date guidance for commands and tools.
- User rejections can be naturally corrected by subsequent approvals.
- Command timeouts no longer corrupt the lesson store with misleading failure claims.
- Overall task success and failure signals inform future task planning.

### Negative / Trade-offs
- The v2 schema migration performed a lossy consolidation on existing colliding v1 rows, though lesson databases remain rebuildable local indexes.
- Goal tokenization for task-terminal lessons must remain conservative to avoid false generalization across disparate goals.

## Evidence

- Unit tests demonstrated that recording three failures followed by two successes on a command reduces confidence and flips the outcome.
- Migration tests verified that v1 databases with separate `:ok` and `:fail` signatures migrate cleanly to single consolidated v2 rows.
- Tests confirmed that timeouts produce no lesson entries.

## Related ADRs

- ADR-0004: Supervised Agent Safety Architecture (approval gates)
- ADR-0026: Deterministic Workspace Lessons and Self-Learning Architecture (founding lesson store)
- ADR-0027: Human-in-the-Loop Interaction Channel and Failure Escalation (terminal failure states)
