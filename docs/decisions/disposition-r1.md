# Review Round 1 (R1) Disposition Record

- **Date:** 2026-11-02
- **Scope:** Archived Review Pack R1 (`docs/review/archived/r1/`, covering documents 01 through 10, July 2026)
- **Status:** **Provisional**. Mapped and extracted for maintainer review. Deletion of archived review documents remains unauthorized pending independent verification.

## 1. Architectural Decisions Extracted to ADRs (Audit Mapping)

| ADR Reference | Title | Source R1 Documents | Key Implementation Commits (Audit Trail) |
|---|---|---|---|
| [ADR-0007](ADR-0007-provider-capability-model.md) | Provider Capability Model and Live Runtime Discovery | `01-architecture-review.md` §3, `03-architectural-opportunities.md` §1-2 | `fd224f9`, `4eee53e`, `aa8cbd7`, `6199af5`, `5d5ce16` |
| [ADR-0008](ADR-0008-scoped-memory-unification.md) | Scoped Memory Unification and Redundant Feature Retirement | `01-architecture-review.md` §2, `03-architectural-opportunities.md` §4, `05-feature-audit.md` §Memory | `ac5a60d`, `e8ff5f6`, `365c8f0` |
| [ADR-0009](ADR-0009-unified-inspection-engine.md) | Unified Inspection Engine and Check/Fix Registry | `01-architecture-review.md` §1, `03-architectural-opportunities.md` §5 | `e8453d0` |
| [ADR-0010](ADR-0010-shared-context-pack-builder.md) | Shared ContextPackBuilder and Unified Trace Schema | `01-architecture-review.md` §5, `03-architectural-opportunities.md` §6, `06-technical-debt.md` §6 | `22ecc24`, `74611e4`, `4268a95` |
| [ADR-0011](ADR-0011-unified-evaluation-engine.md) | Unified Evaluation Engine | `10-evaluation-system.md`, `05-feature-audit.md` §Model Management | `f65d755`, `d916f11`, `ce92d79`, `cf3541c` |
| [ADR-0012](ADR-0012-architectural-layering-enforcement.md) | Architectural Layering Enforcement and Interface Ceremony Reduction | `01-architecture-review.md` §1, §4, `02-dependency-review.md`, `06-technical-debt.md` §4 | `40ccae1`, `c4eb193`, `4b0ebde`, `2d3b240`, `bddd174`-`70b05bf` |
| [ADR-0013](ADR-0013-syntax-highlighting-dependency.md) | Syntax Highlighting Dependency Retention | `02-dependency-review.md` §AvaloniaEdit | `ca3dc96` |
| [ADR-0014](ADR-0014-extensibility-and-process-boundary-tool-protocols.md) | Extensibility Architecture: Bounding Plugins and Adopting Process-Boundary Tool Protocols | `03-architectural-opportunities.md` §7, §8 | `49990dc` (later 2.0 horizon) |
| [ADR-0015](ADR-0015-rejection-of-silent-provider-failover.md) | Rejection of Silent Provider Failover | `03-architectural-opportunities.md` §11 | Documented policy gate |
| [ADR-0016](ADR-0016-deprecation-of-local-tasks-and-automations.md) | Deprecation and Removal of Local Tasks and Automations | `05-feature-audit.md` §Setup & System | `4d0d72e` |
| [ADR-0017](ADR-0017-workspace-as-organizing-concept.md) | Workspace-as-Organizing-Concept and In-Repo Configuration | `03-architectural-opportunities.md` §10, `07-roadmap.md` §2.0 Phase 1 | `dcd3e65`, `8d63d79` |
| [ADR-0018](ADR-0018-native-in-process-voice-kokoro-onnx.md) | Native In-Process Voice Architecture with Kokoro-ONNX | `02-dependency-review.md` §Voice, `05-feature-audit.md` §Voice, `07-roadmap.md` §2.0 Phase 5 | `d440155`, `5b388a7`, `cfe2259` |

## 2. Durable Knowledge Outside ADR Scope

The following durable knowledge from R1 was audited to ensure it is preserved outside the review archive:

1. **Product Spine vs Capability Taxonomy (`09-system-map.md`):**
   - *Content:* Categorizes subsystems into the foundational spine (Chat, Context, Workspaces), capabilities (RAG, Memory, Benchmarks), and tools (Doctor, System Overview).
   - *Durable Home:* Preserved in `README.md` and `docs/index.md`.
2. **Product Vision and Developer Substrate Positioning (`04-vision.md`, `08-brutal-critique.md`):**
   - *Content:* The core product thesis that Hermaeus succeeds by being an auditable, transparent local AI workstation rather than an unconstrained chat wrapper or cloud client.
   - *Durable Home:* Preserved in `README.md` ("Why Hermaeus?") and `AGENTS.md`.
3. **Avalonia Version Pinning and Upgrade Policy (`02-dependency-review.md`, `07-roadmap.md`):**
   - *Content:* Guidelines for pinning Avalonia minor versions and treating upgrades as deliberate, multi-platform verification events.
   - *Durable Home:* Authoritative in `docs/avalonia-upgrade.md`.
4. **Data Retention and Pruning Ceilings (`06-technical-debt.md` §9):**
   - *Content:* Exact retention thresholds: 500 traces per kind, 200 benchmark runs, 10 rotated log archives, 200 tune profiles.
   - *Durable Home:* Implemented in service constants and documented in `docs/testing.md` and `docs/features.md`.
5. **Security Audit Finding on Memory Encryption (`05-feature-audit.md`):**
   - *Content:* Historical record documenting that pre-R1 `EncryptMemoriesAtRest` was a phantom setting that performed no AES encryption, justifying its removal.
   - *Durable Home:* Preserved in `docs/security-history.md` and ADR-0008.

## 3. Unresolved Questions and Historical Gaps

- **Aether Rebranding Timing:** R1 was authored when the repository was named `Aether`. The rename to `Hermaeus` occurred later in Review Round 20 (commit `f4ec345`). Historical documents retain original naming accurately.
- **Pre-R1 Commit Gaps:** Pre-R1 decisions were traced directly to verifiable Git commits (May 10 to May 18, 2026).

## 4. Provisional Retirement Readiness Assessment

- **Decision Coverage:** Provisional. The 12 decisions mapped above capture the major architectural forks, feature retirements, and design commitments of Round 1.
- **Knowledge Preservation:** Provisional. Durable knowledge identified in Section 2 is reflected in active documentation.
- **Readiness:** **Provisional only**. Deletion of archived R1 files is **not** authorized until independent maintainer verification of coverage and accuracy has been completed.
