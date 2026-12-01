# Disposition Record: Review Round 7 (r7)

- **Review Period**: July 2026
- **Release Target**: `0.12.0-alpha` (finalized at commit `7f6a1da`)
- **Disposition Status**: Provisional (pending independent maintainer verification)
- **Recorded Date**: 2026-11-02

## 1. Architectural Decisions Extracted

The following architectural decisions have been extracted from Round 7 into standalone Architecture Decision Records:

- [`ADR-0031: Deterministic Agent Scenario Evaluation Suite`](ADR-0031-agent-scenario-evaluation-suite.md)
  - Extracted from `docs/review/archived/r7/01-agent-scenario-suite.md` and `02-scenario-library-and-ui.md`.
  - Establishes the declarative scenario format (`scenario.json`), throwaway sandbox isolation with ephemeral data roots, deterministic artifact predicate evaluation, safety gate observation invariants, and unified `EvalRun` projection into `evaluation.db`.

## 2. Audit Trail and Contemporary Commit Mapping

- **Archived Documentation Sources**:
  - `docs/review/archived/r7/README.md`: Theme overview ("prove the agent behaves") and core design principles.
  - `docs/review/archived/r7/01-agent-scenario-suite.md`: Engine architecture, sandbox provisioning, isolated DI composition, runner, and assertion evaluator.
  - `docs/review/archived/r7/02-scenario-library-and-ui.md`: Built-in scenario definitions and Agent workbench UI integration.
  - `docs/review/archived/r7/03-roadmap.md`: Delivery sequencing, test requirements, and explicit rejections.
- **Key Implementation Commits**:
  - `6b7ecee`: `docs(review): complete r7 pack with roadmap` (2026-07-15)
  - `7f6a1da`: `Implement r7 review: Agent Scenario Suite (v0.12.0-alpha)` (2026-07-15)

## 3. Durable Non-ADR Knowledge and Permanent Placement

The following durable engineering knowledge from Round 7 is preserved across active documentation:

- **Scenario Library**: Specification and fixtures for the 10 built-in behavioural scenarios (e.g. read-only refusal, approval-pause, memory retrieval, context citation) that test edge cases without executing dangerous system commands.
- **Throwaway Sandbox Invariant**: Strict rule that automated evaluation runs must provision a dedicated temporary sandbox and ephemeral data root, never touching user stores; documented in [`docs/agent.md`](../agent.md) and [`docs/features.md`](../features.md).
- **SQLite Dependency Vulnerability Repair**: Contemporary commit `f56a8b1` updated the vulnerable SQLite native library and standardized `dotnet test` as the single working test path.

## 4. Unresolved Questions and Historical Gaps

- None identified. Built-in scenarios and deterministic assertions landed cleanly in `0.12.0-alpha`.

## 5. Provisional Retirement Assessment

- **Archive Directory**: `docs/review/archived/r7/`
- **Assessment**: The scenario suite architecture and design contracts are completely captured in ADR-0031 and active documentation. The archive remains intact and will be scheduled for retirement only after independent maintainer review.
