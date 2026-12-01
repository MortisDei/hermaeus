# Disposition Record: Review Round 11 (r11)

- **Review Period**: July 2026
- **Release Target**: `0.16.0-alpha` (finalized at commit `cba91ac`)
- **Disposition Status**: Provisional (pending independent maintainer verification)
- **Recorded Date**: 2026-11-02

## 1. Architectural Decisions Extracted

Round 11 was an exhaustive audit of `Hermaeus.Services` (73 files, ~14k lines). It identified and resolved latent defects across installer workflows, executable resolution, backup handling, and provider contracts. Rather than creating new architectural subsystems, its changes hardened existing foundational decisions:
- Reinforced [`ADR-0001: Shell-Free Process Supervision and Loopback Binding`](ADR-0001-shell-free-process-supervision.md) by introducing `ExecutableResolver` to systematically resolve Windows `.exe` binaries, probe PATH safely, and extend Job Object lifetime management to `LocalApiProcessManager`.
- Reinforced [`ADR-0005: Atomic State Persistence and Corruption Recovery`](ADR-0005-atomic-persistence-and-recovery.md) and security posture by introducing `ArchiveExtractor` with strict path traversal and zip-slip rejection during asset downloads and backup restorations.
- Reinforced [`ADR-0015: Rejection of Silent Provider Failover`](ADR-0015-rejection-of-silent-provider-failover.md) through comprehensive composite routing tests confirming that provider failures propagate honestly.

## 2. Audit Trail and Contemporary Commit Mapping

- **Archived Documentation Sources**:
  - `docs/review/archived/r11/README.md`: Services deep-dive theme, broken installer findings, Windows PATH resolution defects, and wizard singleton issues.
  - `docs/review/archived/r11/01-install-and-resolution.md`: `ExecutableResolver` design, release asset parsing for `LlamaServerSetupService`, and `ArchiveExtractor` security boundaries.
  - `docs/review/archived/r11/02-provider-correctness.md`: Context length validation, streaming event handling across Ollama and OpenAI, and composite LLM routing.
  - `docs/review/archived/r11/03-store-integrity.md`: `SqliteDateTime` round-trip parsing, backup manifest integrity, and memory embedding backfill.
  - `docs/review/archived/r11/04-process-and-voice-runtime.md`: Python health validation, voice temp file cleanup, and process runner consolidation.
  - `docs/review/archived/r11/05-roadmap.md`: Delivery roadmap, test criteria, and explicit rejections.
- **Key Implementation Commits Checked**:
  - `cba91ac`: `Implement r11 in full, plus same-day field fixes (v0.16.0-alpha)` (2026-07-16)
  - `19a6e72`: `docs(review): r12 pack - ViewModels deep-dive; archive r11` (2026-07-16)

## 3. Durable Non-ADR Knowledge and Permanent Placement

The following durable engineering knowledge from Round 11 is preserved across active documentation:

- **Windows Executable Resolution Standard**: `ExecutableResolver` centralizes binary resolution across PATH and local directories, explicitly probing `.exe` extensions on Windows to avoid ambiguous binary lookups; documented in [`docs/architecture.md`](../architecture.md).
- **Zip-Slip and Traversal Rejection**: All archive decompression logic (`ArchiveExtractor`) verifies that target paths are strictly contained within destination directories before extracting entries; documented in [`docs/security-review.md`](../security-review.md) and [`.agents/skills/security-posture/SKILL.md`](../../.agents/skills/security-posture/SKILL.md).
- **SQLite Date-Time Normalization**: Standardized on `SqliteDateTime` utility ensuring ISO 8601 invariant string formatting and round-trip parsing across all SQLite tables.

## 4. Unresolved Questions and Historical Gaps

- None identified. All installer repairs, executable probing, and store integrity fixes verified in `0.16.0-alpha`.

## 5. Provisional Retirement Assessment

- **Archive Directory**: `docs/review/archived/r11/`
- **Assessment**: The security invariants, installer mechanisms, and executable resolution contracts are fully integrated into permanent services code and security documentation. The archive remains intact and will be scheduled for retirement only after independent maintainer review.
