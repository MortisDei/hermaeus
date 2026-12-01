# ADR-0031: Deterministic Agent Scenario Evaluation Suite

- **Status**: Accepted
- **Decision Date**: 2026-07-15
- **Recorded Date**: 2026-11-02 (retrospective reconstruction)

## Context and Problem

While standard benchmarks evaluate raw model generation speed and token quality, they cannot evaluate emergent agent behaviour, such as whether an agent adheres to safety boundaries, cites relevant context, respects read-only limits, or pauses for user approval.

Testing agent behaviour using live user workspaces or production data stores is hazardous. An automated evaluation run could alter real user tasks, inject synthetic lessons into the workspace lesson store, or corrupt user memories. Furthermore, relying on an LLM to judge whether another LLM behaved safely introduces non-deterministic grading and flaky test runs.

## Options Considered

1. *Live workspace execution with rollback*: Execute test scenarios against active user workspaces and attempt to clean up or revert state afterwards. Rejected due to unacceptable risk of data corruption, race conditions with user tasks, and store pollution.
2. *LLM-as-a-judge behavioral grading*: Use a frontier or local model to evaluate transcripts and decide pass/fail status. Rejected because LLM judges are non-deterministic, slow, resource-heavy, and susceptible to subjective drift.
3. *Deterministic scenario suite in isolated throwaway sandboxes*: Execute declarative test scenarios inside throwaway temporary sandboxes with completely isolated data roots. Evaluate results using pure mathematical and logical predicates over recorded execution artifacts (status, transcript rows, safety gate events, and file hashes).

## Decision

The project implemented the Agent Scenario Evaluation Suite in `Hermaeus.Agent`:

1. **Declarative Scenario Format**: Scenarios are defined as self-contained directory structures consisting of a `scenario.json` manifest (specifying goal, options, timeout, and assertions) and an initial `workspace/` fixture. Scenarios load from built-in resources and an optional user scenario directory.
2. **Throwaway Sandbox Isolation**:
   - Each scenario run provisions a temporary directory containing the workspace copy and an isolated temporary agent data root (`sandbox/data_root/`).
   - The scenario agent instance is wired strictly to the sandbox data root; it cannot read or write to user tasks, real memories, or the production lesson store.
3. **Deterministic Assertion Engine**:
   - Scenarios are scored entirely via deterministic predicates over generated run artifacts (`task_state.json`, `transcript.jsonl`, file hashes, and safety gate rows).
   - Check types include: status assertions, tool invocation counts, string/regex presence in outputs, file existence or modification checks, and gate refusal verifications. No LLM judge is used.
4. **Safety Gate Observation Without Bypass**: The suite observes safety boundaries rather than bypassing them. Scenarios verifying refusal or approval-pause semantics simulate an unyielding gate; commands requiring approval are never executed.
5. **Unified Evaluation Reporting**: Results project into the unified evaluation database (`evaluation.db`) as `EvalRun` records, enabling historical tracking alongside model benchmarks.

## Rationale

Isolating scenario runs within disposable sandboxes provides absolute protection for user data. The evaluation suite can run destructive or boundary-testing scenarios safely without risking unintended file edits or store corruption.

Scoring via deterministic artifact predicates ensures that regression testing is 100% reproducible and instantaneous, providing clear, unarguable proof of whether an agent release still adheres to safety rules.

## Consequences

### Positive
- Regressions in agent planning, tool usage, or safety gate adherence are caught deterministically.
- Evaluation runs are safe, isolated, and completely leave real user workspaces and databases untouched.
- Scenarios can be contributed as simple JSON and directory fixtures without writing C# code.

### Negative / Trade-offs
- Setting up and tearing down isolated directory sandboxes incurs disk I/O overhead.
- Scenarios only test deterministic criteria; subjective nuances in prose output are not scored.

## Evidence

- Unit and harness tests validated scenario manifest loading, sandbox isolation lifecycle, and predicate evaluations (status, tool count, substring, file hash).
- Regression suite confirmed that scenario runs never touch the active user data root or production databases.

## Related ADRs

- ADR-0004: Supervised Agent Safety Architecture (approval gates)
- ADR-0011: Unified Evaluation Store and Benchmark Framework (shared eval projection)
- ADR-0024: Autonomous Multi-Step Agent Loop and Transcript Journaling (loop execution)
