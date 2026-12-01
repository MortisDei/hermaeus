# Disposition Record: Review Round 19 (r19)

- **Review Period**: July 2026
- **Release Target**: `0.24.0-alpha` (finalized at commit `d7fce2b`)
- **Disposition Status**: Provisional (pending independent maintainer verification)
- **Recorded Date**: 2026-11-02

## 1. Architectural Decisions Extracted

The following architectural decisions have been extracted from Round 19 into standalone Architecture Decision Records:

- [`ADR-0040: Multimodal Chat Attachments and Scoped Conversation Artifacts`](ADR-0040-multimodal-chat-attachments-and-scoped-artifacts.md)
  - Extracted from `docs/review/archived/r19/05-chat-attachments-and-artifacts.md`.
  - Establishes `ChatContextAttachment` supporting `.docx`, `.pdf`, and images, in-house `DocxTextExtractor` without external dependencies, vision gating via `mmproj` and OpenAI vision, and scoped artifact storage under `<data-root>/conversations/<id>/artifacts/`.

## 2. Audit Trail and Contemporary Commit Mapping

- **Archived Documentation Sources**:
  - `docs/review/archived/r19/README.md`: Theme overview ("daily-driver truth"), field crash report, and feature gaps.
  - `docs/review/archived/r19/01-stability-and-truthful-failure.md`: MarkdownViewer crash containment, crash log surfacing, and tray-restore double-initialization bug.
  - `docs/review/archived/r19/02-services-models-and-update.md`: Model-card defaults feeding Services, runtime updates while running, and CUDA runtime reuse (`CudaRuntimeReuse`).
  - `docs/review/archived/r19/03-agent-continuity.md`: Resuming stopped/finished tasks and workbench continuity.
  - `docs/review/archived/r19/04-voice.md`: Audio chunk clipping at seams, punctuation adherence, and stop-playback affordance.
  - `docs/review/archived/r19/05-chat-attachments-and-artifacts.md`: Multimodal attachment extraction and conversation artifacts directory.
  - `docs/review/archived/r19/06-ui-truth-and-polish.md`: Memory pill observability and benchmark rankings redesign.
  - `docs/review/archived/r19/07-roadmap.md`: Delivery roadmap, test criteria, and explicit rejections.
- **Key Implementation Commits Checked**:
  - `9bd96f5`: `docs(review): r19 pack - daily-driver truth (field-report round)` (2026-07-22)
  - `d7fce2b`: `Implement r19 in full (v0.24.0-alpha), fix pre-existing test flakes, wire OpenAI vision` (2026-07-22)
  - `cad7ebd`: `Fix chat attachment/artifact bugs from dogfooding, v0.25.2-alpha` (2026-07-22)

## 3. Durable Non-ADR Knowledge and Permanent Placement

The following durable engineering knowledge from Round 19 is preserved across active documentation:

- **MarkdownViewer Crash Containment**: Handled layout and tokenization exceptions in Avalonia's MarkdownViewer control to ensure malformed HTML/markdown tokens never crash the desktop application; documented in [`docs/architecture.md`](../architecture.md).
- **CUDA Runtime Asset Reuse**: `CudaRuntimeReuse` identifies existing extracted CUDA companion DLLs (`cudart64_*.dll`) during llama-server updates, avoiding redundant 500+ MB re-downloads when only the server binary has changed; documented in [`docs/features.md`](../features.md).
- **Voice Seam Smoothing**: Addressed audio clipping at synthesis chunk boundaries by ensuring natural sentence pauses and zero-crossing alignment; documented in [`docs/voice.md`](../voice.md).

## 4. Unresolved Questions and Historical Gaps

- None identified. Full daily-driver stability fixes and attachment pipeline verified in `0.24.0-alpha`.

## 5. Provisional Retirement Assessment

- **Archive Directory**: `docs/review/archived/r19/`
- **Assessment**: The attachment ingestion pipeline, artifact storage rules, and crash boundaries are fully codified in ADR-0040 and permanent documentation. The archive remains intact and will be scheduled for retirement only after independent maintainer review.
