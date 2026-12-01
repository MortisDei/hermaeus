# Disposition Record: Review Round 20 (r20)

- **Review Period**: July 2026
- **Release Target**: `0.25.0-alpha` (finalized at commit `f4ec345`)
- **Disposition Status**: Provisional (pending independent maintainer verification)
- **Recorded Date**: 2026-11-02

## 1. Architectural Decisions Extracted

The following architectural decisions have been extracted from Round 20 into standalone Architecture Decision Records:

- [`ADR-0041: Solution Identity Migration and Backwards-Compatible Data Root Transition`](ADR-0041-solution-identity-and-migration-lifecycle.md)
  - Extracted from `docs/review/archived/r20/01-solution-and-namespaces.md`, `02-runtime-identity.md`, and `03-docs-branding-and-copy.md`.
  - Establishes the full solution rename from `Aether` to `Hermaeus` across all 7 projects, automated data root directory migration (`%LOCALAPPDATA%\Hermaeus`), OS secret store target migration, and backwards-compatible `.aether/workspace.json` fallback loading.

## 2. Audit Trail and Contemporary Commit Mapping

- **Archived Documentation Sources**:
  - `docs/review/archived/r20/README.md`: Why the rename exists (trademark check findings) and fixed naming decisions.
  - `docs/review/archived/r20/01-solution-and-namespaces.md`: Solution renaming, assembly renaming, project file updates, and avares URI migrations.
  - `docs/review/archived/r20/02-runtime-identity.md`: Data root migration logic, secret store migration, user agents, HTTP headers, and crash log filenames.
  - `docs/review/archived/r20/03-docs-branding-and-copy.md`: Authoritative documentation updates, brand theme alignment, and mascot integration.
  - `docs/review/archived/r20/04-guardrails-and-owner-checklist.md`: Regression verification checklist and release validation.
  - `docs/review/archived/r20/05-roadmap.md`: Delivery roadmap, test criteria, and explicit rejections.
- **Key Implementation Commits Checked**:
  - `e7d42f3`: `docs(review): r20 pack - rename Aether to Hermaeus` (2026-07-22)
  - `f4ec345`: `Rename Aether to Hermaeus (r20), v0.25.0-alpha` (2026-07-22)
  - `d2e2e1b`: `Track .vscode/launch.json and tasks.json, fix stale Aether paths` (2026-07-22)
  - `4ee1982`: `Replace Aether app/taskbar/tray icon with Moss, v0.25.1-alpha` (2026-07-22)

## 3. Durable Non-ADR Knowledge and Permanent Placement

The following durable engineering knowledge from Round 20 is preserved across active documentation:

- **Resource URI Invariant**: Renaming assemblies requires updating all `avares://<Assembly>/...` resource strings; failure to update causes silent 404 errors during runtime UI rendering; documented in [`docs/architecture.md`](../architecture.md).
- **Branding and License Truth**: Authoritative notices and documentation updated to reflect Hermaeus while maintaining the PolyForm Noncommercial 1.0.0 license model; documented in [`NOTICE.md`](../../NOTICE.md) and [`LICENSE.md`](../../LICENSE.md).

## 4. Unresolved Questions and Historical Gaps

- None identified. Full solution rename and backwards compatibility tests verified in `0.25.0-alpha`.

## 5. Provisional Retirement Assessment

- **Archive Directory**: `docs/review/archived/r20/`
- **Assessment**: The solution identity migration and data root transition contracts are completely codified in ADR-0041 and permanent documentation. The archive remains intact and will be scheduled for retirement only after independent maintainer review.
