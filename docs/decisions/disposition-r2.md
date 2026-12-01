# Review Round 2 (R2) Disposition Record

- **Date:** 2026-11-02
- **Scope:** Archived Review Pack R2 (`docs/review/archived/r2/`, covering documents 01 through 03, July 2026)
- **Status:** **Provisional**. Mapped and extracted for maintainer review. Deletion of archived review documents remains unauthorized pending independent verification.

## 1. Architectural Decisions Extracted to ADRs (Audit Mapping)

| ADR Reference | Title | Source R2 Documents | Key Implementation Commits (Audit Trail) |
|---|---|---|---|
| [ADR-0019](ADR-0019-shared-composition-root.md) | Shared Dependency Injection Composition Root | `02-architecture-assessment.md` §What worked | `3408786`, `10037a7` |
| [ADR-0020](ADR-0020-headless-local-api-substrate.md) | Headless Local API Substrate and Per-App Token Isolation | `01-code-audit.md` §P1-1, `03-next-level-roadmap.md` §Phase 2 | `569aa3e`, `9297b5f`, `10037a7` |
| [ADR-0021](ADR-0021-typed-stream-events-and-provenance.md) | Typed Stream Events and Structured Provenance Architecture | `02-architecture-assessment.md` §Residue 3, `03-next-level-roadmap.md` §Phase 1 | `988f705`, `10037a7` |
| [ADR-0022](ADR-0022-mcp-client-tool-boundaries.md) | Model Context Protocol (MCP) Client and Tool Execution Boundaries | `01-code-audit.md` §P2-1-3, `03-next-level-roadmap.md` §Phase 3 | `49990dc`, `10037a7` |
| [ADR-0023](ADR-0023-native-runtime-lifecycle-journaling.md) | Local Application Lifecycle Journaling for Native Runtimes | `03-next-level-roadmap.md` §Phase 4 | `10037a7` |

## 2. Durable Knowledge Outside ADR Scope

The following durable operational and architectural knowledge from R2 was audited to ensure it is preserved outside the review archive:

1. **Large Service Line-Count Philosophy (`02-architecture-assessment.md` §1):**
   - *Content:* `DoctorService`, `LocalAiSetupService`, and `BenchmarkService` stabilized around ~1,000 lines each. R2 established that raw line count is no longer tracked as debt for these services because their remaining weight is per-check or per-step diagnostic content; the enforceable architectural invariant is that new subsystem knowledge must live with the subsystem, not in Doctor.
   - *Durable Home:* Reflected in `AGENTS.md` ("Known hot spots").
2. **Sequential Test Suite Strategy (`02-architecture-assessment.md` §6):**
   - *Content:* Tests run sequentially due to shared temporary data roots and SQLite connection pools. R2 established that if suite duration becomes an issue as test counts grow, the solution is per-test isolated temp roots, not re-enabling parallelization blindly.
   - *Durable Home:* Preserved in `AGENTS.md` and `docs/testing.md`.
3. **Explicit Non-Goals Reaffirmed (`02-architecture-assessment.md` §Non-goals):**
   - *Content:* Reaffirmed that Hermaeus will not adopt hosted cloud accounts, telemetry, in-process C# plugin APIs, provider failover, external vector databases, heavyweight ORMs, or web-based UIs.
   - *Durable Home:* Preserved in `README.md` and `AGENTS.md`.
4. **Deferred Headless Agent Execution (`03-next-level-roadmap.md` §Phase 2.4):**
   - *Content:* Exposing agent run/step routes headlessly over HTTP was explicitly refused until an out-of-band or non-interactive approval story exists equivalent to the desktop UI review queue.
   - *Durable Home:* Preserved in `docs/local-api.md`.

## 3. Unresolved Questions and Historical Gaps

- None identified. Review Round 2 documents and the implementation commit `10037a7` provide clear, complete traceability for the 0.9.42-alpha release wave.

## 4. Provisional Retirement Readiness Assessment

- **Decision Coverage:** Provisional. The 5 ADRs extracted represent the significant architectural decisions of the R2 review wave.
- **Knowledge Preservation:** Provisional. Durable operational principles (sequential test strategy, service hot spots, and deferred headless routes) are preserved in authoritative project contracts.
- **Readiness:** **Provisional only**. Deletion of archived R2 files remains unauthorized until independent maintainer verification is complete.
