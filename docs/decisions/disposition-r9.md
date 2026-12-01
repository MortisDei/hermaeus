# Disposition Record: Review Round 9 (r9)

- **Review Period**: July 2026
- **Release Target**: `0.14.0-alpha` (finalized at commit `cb1a4ab`)
- **Disposition Status**: Provisional (pending independent maintainer verification)
- **Recorded Date**: 2026-11-02

## 1. Architectural Decisions Extracted

The following architectural decisions have been extracted from Round 9 into standalone Architecture Decision Records:

- [`ADR-0033: UI Thread Safety and Collection Marshaling Architecture`](ADR-0033-ui-thread-safety-and-collection-marshaling.md)
  - Extracted from `docs/review/archived/r9/03-ui-thread-safety.md`.
  - Establishes `UiThreadGuard`, `UiBoundCollection<T>`, explicit desktop arming during framework initialization, centralized `RunOnUi` SynchronizationContext marshaling, and reflection guard enforcement.
- [`ADR-0034: Managed Child Process Lifetime Binding via OS Job Objects and Port Preflight`](ADR-0034-managed-child-process-job-objects-and-port-preflight.md)
  - Extracted from `docs/review/archived/r9/02-server-lifecycle.md`.
  - Establishes Windows Job Object lifetime assignment (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`) for child server processes and non-destructive port preflight with process identification.

## 2. Audit Trail and Contemporary Commit Mapping

- **Archived Documentation Sources**:
  - `docs/review/archived/r9/README.md`: Theme overview ("stability under real use"), crash stack analysis, orphaned server evidence, and send stall diagnostics.
  - `docs/review/archived/r9/01-send-path-latency.md`: Memory search debouncing and chat send latency breakdown.
  - `docs/review/archived/r9/02-server-lifecycle.md`: Job Object child process binding and port preflight design.
  - `docs/review/archived/r9/03-ui-thread-safety.md`: Collection marshaling sweep and `UiThreadGuard` specification.
  - `docs/review/archived/r9/04-roadmap.md`: Delivery roadmap, test criteria, and explicit rejections.
- **Key Implementation Commits Checked**:
  - `50a749c`: `fix(ui): cross-thread collection crash + UiThreadGuard; docs(review): r9 pack (v0.13.1-alpha)` (2026-07-15)
  - `cb1a4ab`: `Implement r9 in full: UI thread safety sweep, send-path latency, server lifecycle (v0.14.0-alpha)` (2026-07-15)
  - `7997db8`: `docs: update features.md for r9 user-visible changes` (2026-07-15)

## 3. Durable Non-ADR Knowledge and Permanent Placement

The following durable engineering knowledge from Round 9 is preserved across active documentation:

- **Send-Path Latency Instrumentation**: Added `ChatSendTiming` breakdown instrumenting client-side memory search, context pack generation, prompt serialization, and time to first token; documented in [`docs/features.md`](../features.md).
- **Headless Test Synchronization Contract**: Explicit rule that `UiThreadGuard` must not arm automatically on `SynchronizationContext.Current` presence, ensuring headless xUnit runners with thread-hopping continuations execute cleanly.

## 4. Unresolved Questions and Historical Gaps

- None identified. Full UI thread safety sweep and server lifecycle fixes verified in `0.14.0-alpha`.

## 5. Provisional Retirement Assessment

- **Archive Directory**: `docs/review/archived/r9/`
- **Assessment**: All core stability, threading, and lifecycle mechanisms are captured in ADR-0033 and ADR-0034. The archive remains intact and will be scheduled for retirement only after independent maintainer review.
