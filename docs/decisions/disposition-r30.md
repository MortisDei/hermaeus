# Disposition Record: Review Round 30 (r30)

- **Review Period**: August 2026
- **Release Target**: `0.37.0-beta` (finalized at PR #8, merge commit `fd63b3e`)
- **Disposition Status**: Provisional (pending independent maintainer verification)
- **Recorded Date**: 2026-11-02

## 1. Architectural Decisions Extracted

The following architectural decisions have been extracted from Round 30 into standalone Architecture Decision Records:

- [`ADR-0052: Preserved Reasoning Telemetry and Evidence-Based Capability Discovery`](ADR-0052-preserved-reasoning-and-model-capability-detection.md)
  - Extracted from `docs/review/archived/r30/05-reasoning-and-capabilities.md`.
  - Establishes first-class reasoning channels (`ThoughtContent`), answer channel isolation for speech, clipboard, and search, template-preserved reasoning replay, and `LocalModelCapabilityService` deriving capabilities from physical GGUF metadata and server properties.

## 2. Audit Trail and Contemporary Commit Mapping

- **Archived Documentation Sources**:
  - `docs/review/archived/r30/README.md`: Theme overview ("what is actually broken"), Linux dogfooding findings, and first-run repairs.
  - `docs/review/archived/r30/01-linux-onboarding.md`: Linux path resolution, clean install wizard traps, and data root repoint safety.
  - `docs/review/archived/r30/02-models-and-services.md`: Services startup error states, model path canonicalization, and Qwen embeddings.
  - `docs/review/archived/r30/03-ui-correctness.md`: Layout rendering truth, scroll anchoring, and conversation status sync.
  - `docs/review/archived/r30/04-benchmark-truth.md`: Benchmark fingerprinting and unknown state reporting.
  - `docs/review/archived/r30/05-reasoning-and-capabilities.md`: Preserved reasoning channel design and capability discovery.
  - `docs/review/archived/r30/06-roadmap.md`: Delivery roadmap, test criteria, and explicit rejections.
  - `docs/review/archived/r30/07-final-dogfood.md`: Linux and Windows dogfooding verification matrix.
  - `docs/review/archived/r30/08-final-public-release-security-audit.md`: Release security review and portable secret fallback isolation.
- **Key Implementation Commits Checked**:
  - `ad7650e`: `docs: plan r30 live-use repair round` (2026-08-20)
  - `8222da5`: `Implement r30 live-use repairs` (2026-08-20)
  - `ded5337`: `Adopt Qwen3 embedding default safely` (2026-08-20)
  - `76f6c8f`: `feat(knowledge): add empirical evidence and public release safeguards` (2026-08-22)
  - `9a646db`: `fix(security): close R30 release audit blockers` (2026-08-23)
  - `fd63b3e`: `r30: live-use repairs, reasoning capability plumbing, and safe Qwen embeddings (#8)` (2026-08-23)

## 3. Durable Non-ADR Knowledge and Permanent Placement

The following durable engineering knowledge from Round 30 is preserved across active documentation:

- **Linux First-Run Wizard Invariant**: Addressed model download traps on Pop!_OS where partially downloaded models blocked wizard progression, ensuring atomic download verification and robust directory permissions; documented in [`docs/user-guide.md`](../user-guide.md).
- **Portable Secret Fallback Key Isolation**: Ensured that file-backed fallback encryption keys are stored strictly in secure user app-data roots rather than inside portable USB directories to prevent credential leakage during machine transfers; documented in [`docs/security-review.md`](../security-review.md).
- **Qwen Embedding Default**: Adopted Qwen embedding ONNX models as the default embedding provider for RAG and Memory recall, delivering superior cross-lingual semantic matching.

## 4. Unresolved Questions and Historical Gaps

- None identified. Full Linux onboarding repairs, reasoning channels, and release audit fixes verified in `0.37.0-beta`.

## 5. Provisional Retirement Assessment

- **Archive Directory**: `docs/review/archived/r30/`
- **Assessment**: The reasoning architecture, capability discovery, and Linux onboarding invariants are fully codified in ADR-0052 and active documentation. The archive remains intact and will be scheduled for retirement only after independent maintainer review.
