# 24. Release and archive reconciliation

Date: 2026-12-12. Branch: `r34/round`.

This record updates release metadata and reconciles the evidence available on
the branch. It does not close R34, establish release readiness, create a tag or
release, or authorize deletion of archived review material.

## Development version and changelog

The development version is `0.42.0-beta` (`VersionPrefix` 0.42.0 and beta
suffix). README and the bug-report version placeholder match. The changelog
records the 0.42.0-beta entry dated 2026-12-12 and retains an empty
`[Unreleased]` heading. The root changelog now contains the newest ten release
sections; the eight older sections from 0.32.0-alpha through 0.27.0-alpha were
moved, unchanged, to `docs/changelog-archive.md`.

The latest existing version tag remains `v0.41.0-beta`. No `v0.42.0-beta` tag
or release was created. Historical package and acceptance records that say
0.41.0-beta continue to describe the artifacts inspected at that time.

## Automated evidence and remaining release gates

The final local Debug and Release builds completed with zero warnings and
errors. The canonical sequential test suite passed 3,216 tests with zero
failures and zero skips. The canonical coverage script passed at 73.46%
(62,048/84,462 lines), above the 60% floor. Results were written outside the
repository. These results establish automated verification only.

R34 is not release-ready:

- A06 remains unresolved. The original Linux allocator abort has not been
  reproduced in later runs, and no application dump from that failure exists.
  Repeated passing suites are stability evidence, not proof of a repair.
- Owner Windows and Linux/COSMIC acceptance remains incomplete. The Windows
  evidence in [22](22-crash-diagnostics-and-windows-acceptance.md) is partial
  and does not satisfy the remaining platform matrix.
- Third-party notice delivery and unresolved asset redistribution terms remain
  release gates, as recorded in [16](16-notice-delivery-and-integration.md).
- Production activation of the v3 fallback vault remains gated on owner
  validation of recovery and downgrade procedures, as recorded in
  [14](14-vault-format-decision.md).

No owner-gated outcome is promoted to a pass by the automated results here.

## Archived-round retirement audit

All 33 records from `docs/decisions/disposition-r1.md` through
`disposition-r33.md` remain provisional and explicitly await independent
maintainer verification. Active documentation also retains archive links,
including the documentation index and Lab's R33 evidence references. The
disposition records themselves cite their source packs and audit trails.

The R32 and R33 disposition release targets were stale by one release:
R32 is associated with `0.40.0-beta` at PR #15 / `c944feb`, and R33 with
`0.41.0-beta` at PR #20 / `23cec51`. Their active disposition records have
been corrected. These corrections do not complete the independent
verification required by either record.

**Decision: archived review packs are not ready for deletion.** Preserve all
archives, dispositions, and their references. No archive tag, deletion commit,
or history rewrite was created as part of this audit.
