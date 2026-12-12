# Round 34 Disposition Record (Provisional)

- Review Round: R34 (Harden, Simplify, Accelerate)
- Review Document Path: `docs/review/r34/` (Active round pack)
- Disposition Status: Provisional (Active round on `r34/round`; not ready for retirement)
- Audit Date: 2026-12-12

## 1. Architectural Decisions Extracted

The following standalone Architecture Decision Records capture the significant architectural choices finalized during Round 34:

- [ADR-0057: Authenticated Fallback Secret Vault and Atomic Migration](ADR-0057-authenticated-fallback-secret-vault-and-atomic-migration.md)
  - Transitioned the local fallback secret store to an authenticated AEAD envelope (`v3:`) using .NET 10 built-in `AesGcm` (16-byte salt, 12-byte nonce, 16-byte tag, 100k PBKDF2-SHA256 iterations) with Additional Authenticated Data (AAD) binding to the normalized key name. Mandates physical separation of the protected key directory from Data Root, exclusive file locking, transactional pre-v3 recovery snapshots, and fail-closed reader semantics. Production activation remains gated.
- [ADR-0058: Client-Side ComfyUI and OpenAI-Compatible Media Generation Substrate](ADR-0058-client-side-comfyui-media-generation-substrate.md)
  - Established media generation (image, audio, video) as an external HTTP client consuming user-managed ComfyUI API prompt workflows (via `{{prompt}}` template substitution) and OpenAI-compatible endpoints. Explicitly rejected and deferred in-process Python runtimes, native worker processes, and custom node management, preserving workstation memory and security boundaries.

## 2. Durable Non-ADR Knowledge and Hardening

The following durable operational knowledge, security hardening, and concurrency mechanisms were implemented in Round 34 and belong in permanent repository documentation:

- **Process Output Bounding across Subsystems:**
  - Standardized bounded output capture across `AgentProcessCapture`, `DoctorService` probes, voice setup, and secret command readers. All process runners enforce maximum character/byte retention limits while continuing background stream drains to prevent buffer deadlocks on long-running commands. OS termination calls execute synchronously to prevent orphaned processes during cancellation cleanup.
- **Strict Ingestion Ceilings:**
  - Enforced defensive ingestion limits in RAG: 512 MiB maximum local source size, 16 million extracted characters, 2,000 PDF pages, and 256 MiB candidate text/vector payload. Oversized payloads fail closed before memory allocation.
- **Editor Save and Agent Mutation Coordination:**
  - Implemented mutual exclusion between owner workspace editor saves and Agent patch application using the shared `AgentTaskCommandOwner`. Editor saves capture target paths, file content, and expected revisions under lock, rejecting stale saves if an Agent patch committed concurrently.
- **ZIP Restore CRC32 and Path Verification:**
  - Hardened `BackupService` restore processing to verify streamed ZIP member CRC32 checksums alongside declared header lengths and byte budgets before staging files for publication. This defends against corrupted archives or forged central-directory length attacks.
- **Credential Artifact Exclusion and Path Containment:**
  - Explicitly excluded private credential artifacts (`.vault-*.tmp`, `*.pre-v3.snapshot`, `*.locator`, and `secrets.local.lock`) from backup archives. Restoring archives containing private credential artifacts is rejected. Added path validation ensuring the protected key directory never overlaps with or resides inside the Data Root.
- **Third-Party Package Notices and Legal Delivery:**
  - Updated build packaging scripts (`build.sh`, `build.ps1`) to automatically bundle versioned upstream license and notice texts into distributed application packages.

## 3. Contemporary Git Commits Examined

The following commits on branch `r34/round` were audited in conjunction with the Round 34 review pack:

- `8780c9a`: docs: separate R34 safety and host acceptance baselines
- `0ac5b6b`: fix: bound Agent command capture and cancellation cleanup
- `7023270`: fix: bound native probe output and cancellation cleanup
- `a921432`: fix: bound voice setup and secret command output
- `479b7c4`: fix: enforce owner-approved ingestion payload limits
- `408f93e`: fix: preserve Chat and RAG callback ownership across navigation
- `344ba75`: fix: reconnect native page callbacks and retry failed benchmark loads
- `1629c92`: fix: coordinate owner editor saves with Agent target mutations
- `b26fad5`: fix: deliver third-party and dictionary notices in packages
- `1a169ae`: docs: record R34 safety evidence and conditional vault contract
- `f026705`: feat: add isolated authenticated fallback vault codec
- `8da8a37`: feat: isolate atomic vault migration and reviewed recovery
- `b044ba3`: fix: preserve fallback key identity and fail closed on vault errors
- `625ca55`: fix: reject inconsistent ZIP restore members before publication
- `8d22606`: fix: reconcile interrupted approvals before projecting child state
- `0de3e0c`: test: exercise approval diagnostics and Local API authority boundaries
- `4f86c9b`: docs: retain R34 native vault and recovery evidence
- `164e55c`: docs: retain versioned upstream licence and notice texts
- `2eed469`: fix: deliver versioned upstream notices in archive packages
- `df072fd`: fix: exclude credential artifacts and validate backup paths
- `268de86`: fix: enforce separate protected vault storage
- `9d44eb4`: test: control autosave during trust scan isolation
- `3021293`: docs: record backup privacy repairs and final verification
- `bda6332`: docs: distinguish planning gates from current R34 receipts
- `d79000b`: feat: add bounded media provider clients and atomic export
- `5e2d00b`: feat: expose optional media generation in the native workspace
- `71843d3`: build: deliver media help and retain integration receipts
- `007013c`: docs: defer first-party inference and preserve the R34 research
- `506a71b`: fix: retain restore recovery and close media lifecycle gaps
- `c5fd8db`: fix: restore opaque desktop surfaces and record crash diagnostics

## 4. Unresolved Questions and Active Release Gates

- **Production Vault Activation:** The v3 AEAD fallback vault codec is implemented and verified under test harnesses, but production activation remains disabled pending explicit owner validation of recovery and downgrade procedures.
- **Native Crash Investigation:** An unresolved Linux native allocator abort (invalid pointer) during test suites requires diagnosis.
- **Host Walkthroughs:** Final Windows and Linux/COSMIC desktop interactive acceptance tests and performance baselines remain required before release.

## 5. Disposition Assessment

- **Archive Readiness:** NOT READY FOR RETIREMENT.
- **Rationale:** Round 34 represents active, in-flight engineering on branch `r34/round`. The pack documents in `docs/review/r34/` are live working plans, threat models, and validation checklists. They must remain intact throughout the active development lifecycle of Round 34.

## 6. Release Preparation Evidence

The current release and archive audit is recorded in
[`docs/review/r34/24-release-and-archive-reconciliation.md`](../review/r34/24-release-and-archive-reconciliation.md).
Development metadata is `0.42.0-beta`; this is not a tag or published release.
The canonical build, test and coverage results are above the configured
coverage floor, but do not close owner-gated or unresolved release criteria.

R1-R33 disposition records remain provisional pending independent maintainer
verification. R32 and R33 release-target references were corrected in their
disposition records; this does not authorize removal of their archived packs.
The archive-retirement decision remains NOT READY FOR RETIREMENT.
