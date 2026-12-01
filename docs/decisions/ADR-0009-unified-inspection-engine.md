# ADR-0009: Unified Inspection Engine and Check/Fix Registry

- **Status:** Accepted
- **Decision Date:** 2026-07-06
- **Recorded Date:** 2026-11-02 (retrospective)

## Context and Problem

As Hermaeus grew, diagnosing system health and operational readiness became spread across four independent components:
1. `DoctorService`: Evaluated runtime, model, voice, storage, and GPU health.
2. `LocalAiSetupService`: Verified first-run prerequisites and configuration plans.
3. `TrustAndSafetyService`: Scanned local executables, scripts, and file permissions.
4. `PrivacyAuditService`: Checked data routing, remote API calls, and secret references.

In the pre-R1 codebase, `DoctorService` had grown into a 45 KB monolithic class that hard-coded direct knowledge of every subsystem in the application. Adding or modifying any feature (such as adding a voice provider or changing model directory rules) required directly editing `DoctorService`. This broke the Open/Closed Principle and created a central bottleneck for regressions.

## Options Considered (where evidenced)

- **Maintain Monolithic Doctor:** Continue appending checks to `DoctorService`. Rejected during architecture review as the single highest-impact architectural risk in the codebase.
- **Inverted Check/Fix Registry:** Invert `DoctorService` into a small runner and define a modular provider contract (`IInspectionCheckProvider`). Each subsystem registers its own diagnostic checks and optional remediation actions.

## Decision

1. **Inspection Engine Inversion:** Replace monolithic inspection methods with a shared `IInspectionEngine` registry. Subsystems contribute their own inspection logic by implementing `IInspectionCheckProvider`.
2. **Unified Check Model:** Each diagnostic check produces an immutable result containing:
   - Unique check identifier and originating subsystem.
   - Severity level (`Info`, `Warning`, `Error`).
   - Diagnostic status message.
   - Optional remediation action (`IInspectionFix`) that can be executed on user demand.
3. **Filtered Surface Views:** Replace redundant inspection runners across the app with filtered views over the shared engine:
   - **Doctor:** Evaluates the entire registry.
   - **Setup Wizard:** Executes the first-run installation subset.
   - **Trust & Safety:** Executes the security and permission subset.
   - **Privacy Audit:** Executes the data-flow and remote communication subset.

## Rationale

- Subsystems own their own diagnostic checks and fixes; adding new capabilities no longer requires modifying core diagnostic runners.
- Eliminates duplicated inspection logic and inconsistent status reporting across different panels.

## Consequences

- Subsystem projects must reference inspection interfaces to register their diagnostic providers.
- Remediation actions that modify disk or configuration must respect user confirmation workflows.

## Evidence

- **Documented:** Architecture review records document the technical debt of the monolithic Doctor class and record the decision to invert inspection into a shared registry.
- **Documented:** Contemporary implementation introduced `IInspectionEngine` and refactored Doctor, Trust, and Privacy Audit to use shared check providers.

## Related ADRs

- **Preceded by:** ADR-0000 (Founding Architecture), ADR-0007 (Provider Capability Model).
- **Related to:** ADR-0012 (Architectural Layering Enforcement).
