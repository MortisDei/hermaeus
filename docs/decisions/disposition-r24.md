# Disposition Record: Review Round 24 (r24)

- **Review Period**: July 2026
- **Release Target**: `0.31.0-alpha` (finalized at PR #2, merge commit `1bd3f2d`)
- **Disposition Status**: Provisional (pending independent maintainer verification)
- **Recorded Date**: 2026-11-02

## 1. Architectural Decisions Extracted

The following architectural decisions have been extracted from Round 24 into standalone Architecture Decision Records:

- [`ADR-0045: Unified Project Containers Across Subsystems`](ADR-0045-project-context-containers.md)
  - Extracted from `docs/review/archived/r24/01-one-place.md`.
  - Establishes the `Project` entity and `ProjectStore`, unifying workspace directories, default LLM models, default RAG datasets, system instructions, and memory scopes into a primary organizing container.
- [`ADR-0046: Federated Local Search Index via Reciprocal Rank Fusion`](ADR-0046-recall-federated-search-index.md)
  - Extracted from `docs/review/archived/r24/02-one-memory.md`.
  - Establishes the Recall federated search index (`recall.db`), Reciprocal Rank Fusion (RRF) combining lexical FTS5 and vector similarity, universal Command Palette (`Ctrl+K`) discovery, and chat context recall.
- [`ADR-0047: Local In-Process Speech Recognition via Whisper-ONNX`](ADR-0047-local-speech-recognition-whisper.md)
  - Extracted from `docs/review/archived/r24/05-one-voice-input.md`.
  - Establishes in-process Whisper speech recognition via ONNX Runtime, transient in-memory PCM audio buffers with zero disk persistence, and push-to-talk/VAD state machines.

## 2. Audit Trail and Contemporary Commit Mapping

- **Archived Documentation Sources**:
  - `docs/review/archived/r24/README.md`: Theme overview ("one place, one memory, one voice") and coherence mandate.
  - `docs/review/archived/r24/01-one-place.md`: Project container model, project switcher UI, and cross-subsystem bindings.
  - `docs/review/archived/r24/02-one-memory.md`: Recall index architecture, multi-silo federation, and Reciprocal Rank Fusion.
  - `docs/review/archived/r24/03-living-knowledge.md`: Watched source directories and background re-indexing.
  - `docs/review/archived/r24/04-one-voice-feedback.md`: Unified Command Registry and global Activity feed.
  - `docs/review/archived/r24/05-one-voice-input.md`: In-process Whisper STT engine, zero audio persistence invariants, and dictation.
  - `docs/review/archived/r24/06-roadmap.md`: Delivery roadmap, test criteria, and explicit rejections.
- **Key Implementation Commits Checked**:
  - `46e8fdb`: `docs(review): r24 pack - one place, one memory, one voice` (2026-07-26)
  - `dcb14ab`: `r24 1.1-1.2: Project model, ProjectStore, and the four subsystem bindings` (2026-07-26)
  - `72b7279`: `r24 1.3-1.6: project switcher, detail editor, zero-ceremony creation, switch semantics` (2026-07-27)
  - `abb39c2`: `r24 4.1: one command registry, out of doc order ahead of the palette` (2026-07-27)
  - `11f452d`: `r24 2.0-2.4: Recall index, four federated sources, and RRF fusion` (2026-07-27)
  - `cc1e328`: `r24 2.0/2.2/2.3: wire Recall indexing into chat, agent, and Settings > Memory` (2026-07-27)
  - `05d1888`: `r24 2.5: the command palette (Ctrl+K)` (2026-07-27)
  - `4af3365`: `r24 2.6: Recall in chat - doc 02 complete` (2026-07-27)
  - `83ce9b3`: `r24 4.2-4.3: the Activity feed ("did that actually work")` (2026-07-27)
  - `8adb65e`: `r24 3.1-3.5: living knowledge - watched sources` (2026-07-27)
  - `fabd82c`: `r24 5.1-5.3/5.6/5.7: voice input foundation - in-process ONNX STT` (2026-07-29)
  - `27e1c3f`: `r24 5.4/5.5: dictation and the hands-free state machine` (2026-07-29)
  - `8ead0c3`: `r24 housekeeping: docs, changelog, version bump, flaky-test root cause` (2026-07-29)
  - `94de86b`: `r24 close-out: archive spec pack to docs/review/archived/r24/` (2026-07-29)
  - `d7768b4`: `r24: security docs (Reviewed Controls, round history, roadmap)` (2026-07-29)
  - `1bd3f2d`: `Merge pull request #2 from MortisDei/r24/round` (2026-07-29)

## 3. Durable Non-ADR Knowledge and Permanent Placement

The following durable engineering knowledge from Round 24 is preserved across active documentation:

- **Command Palette (`Ctrl+K`)**: Universal command registry allowing keyboard navigation to commands, settings panels, active projects, and recalled documents; documented in [`docs/features.md`](../features.md).
- **Global Activity Feed**: Consolidated activity notification strip exposing real-time operation status and errors across background tasks; documented in [`docs/features.md`](../features.md).
- **Watched Source Ingestion**: File system watcher hooks that trigger incremental RAG re-indexing when source files change on disk; documented in [`docs/rag.md`](../rag.md).

## 4. Unresolved Questions and Historical Gaps

- Whisper audio chunking, punctuation tuning, and long-audio streaming bounds were audited and hardened in Round 25.

## 5. Provisional Retirement Assessment

- **Archive Directory**: `docs/review/archived/r24/`
- **Assessment**: The Project model, Recall federated search architecture, and in-process Whisper STT engine are completely captured in ADR-0045, ADR-0046, ADR-0047, and active documentation. The archive remains intact and will be scheduled for retirement only after independent maintainer review.
