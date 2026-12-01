# ADR-0036: Flat Model Directory Organization and Hardware Fit Estimation

- **Status**: Accepted
- **Decision Date**: 2026-07-18
- **Recorded Date**: 2026-11-02 (retrospective reconstruction)

## Context and Problem

Models downloaded via standard Hugging Face tools were buried inside deeply nested directory hierarchies (`hub/models--<org>--<repo>/snapshots/<sha>/...`). This structure was opaque to users, complicated backups, made disk cleanup error-prone, and prevented users from easily sharing model files across tools.

Additionally, users had no reliable way to know whether a downloaded model would fit in their GPU VRAM or system RAM prior to launching it. The application relied on naive assumptions, and on Windows, system diagnostics returned 0 for available RAM and failed to detect GPU memory on AMD or Intel graphics configurations, causing hardware recommendations to default to the lowest tier.

## Options Considered

1. *Maintain Hugging Face cache structure with symlinks*: Keep the deep cache directory layout and create symlinks. Rejected because Windows requires elevated administrator privileges or Developer Mode to create symlinks, creating permission failures for standard users.
2. *Unstructured flat file dumping*: Dump all GGUF files directly into a single folder without tracking repository origins. Rejected because users lose upstream model card links, revision hashes, and the ability to check for model updates.
3. *Managed flat model folders with metadata manifests and hardware fit estimation*: Reorganize model files into flat, recognizable directory names (`<model-name>/`) with sidecar metadata manifests (`ModelManifestStore`). Enhance system telemetry with native memory probes (`GlobalMemoryStatusEx`, DXGI/VRAM), and introduce `ModelFitEstimator` to compute memory fit classifications prior to server launch.

## Decision

The project restructured model storage and established preflight hardware fit estimation in `Hermaeus.Services`:

1. **Flat Model Folder Organization (`ModelFolderOrganizer`)**:
   - Organizes local model weights into clean, human-readable directory structures under the AI assets root.
   - Preserves upstream repository associations, revision SHAs, and companion file metadata (chat templates, system prompts, tokenizers) inside local manifests (`ModelManifestStore`).
   - Provides safe reorganization previews with directory cleanup confirmation to eliminate empty snapshot folders.
2. **Native System Telemetry Probing (`SystemInfoService`)**:
   - Replaced GC approximations on Windows with `GlobalMemoryStatusEx` P/Invoke to report actual total and available physical RAM.
   - Enhanced GPU discovery using DXGI and NVML to detect dedicated VRAM across NVIDIA, AMD, and Intel GPUs.
3. **Preflight Hardware Fit Estimation (`ModelFitEstimator`)**:
   - Compares model weight sizes against detected GPU VRAM and available system RAM.
   - Categorizes model candidates into explicit runtime chips:
     - *Fits in VRAM*: Model weights fit entirely into GPU memory with buffer headroom.
     - *Partial Offload*: Fits partially in VRAM with remainder in system RAM.
     - *RAM Only*: Exceeds VRAM; runs strictly on CPU and system memory.
     - *Exceeds System Capacity*: Exceeds total available machine memory; warns user before launch.
4. **Privacy-Preserving Repository Linking (`HuggingFaceClient`)**:
   - Allows users to link local models to Hugging Face repositories to check for quantization updates or template updates.
   - Queries are explicit, user-initiated, and strictly read-only, audited by `PrivacyAuditService` to guarantee zero local telemetry leakage.

## Rationale

A desktop AI workstation must treat model files as user-owned assets. Flat, clearly named folders allow users to locate, move, back up, or delete multi-gigabyte models using standard OS file managers without fear of breaking obscure cache symlinks.

Preflight hardware fit estimation provides honest transparency before execution. Calculating whether a model fits in VRAM prevents frustrating out-of-memory crashes and explains performance trade-offs directly in the model library interface.

## Consequences

### Positive
- Users can inspect and manage model files directly in their OS file explorer.
- Memory fit chips guide users to appropriately sized models for their specific GPU and RAM constraints.
- Native hardware probing delivers accurate system truth across Windows and Linux.

### Negative / Trade-offs
- Reorganizing existing nested Hugging Face snapshot caches requires disk moving operations.
- Initial model fit estimates based strictly on weight size do not account for KV-cache context expansion (addressed subsequently in ADR-0038).

## Evidence

- Implemented and verified in release `v0.18.0-alpha`, delivering `ModelFolderOrganizer`, `SystemInfoService` Windows memory probing, and `ModelFitEstimator`.
- Unit tests in `ModelFolderOrganizerTests` and `ModelFitEstimatorTests` verified folder restructuring and memory threshold evaluations.

## Related ADRs

- ADR-0000: Founding Architecture and System Contracts (dependency restraint)
- ADR-0030: Deterministic Benchmark Insights and Recommendation Engine (hardware-aware metrics)
- ADR-0037: Automatic GPU Runtime Variant Selection and Context Allocation (inference runtime offloading)
- ADR-0038: Analytical KV-Cache Memory Budgeting and Context Sizing (context memory addition)
