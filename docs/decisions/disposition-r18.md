# Disposition Record: Review Round 18 (r18)

- **Review Period**: July 2026
- **Release Target**: `0.23.0-alpha` (finalized at commit `24a6cde`)
- **Disposition Status**: Provisional (pending independent maintainer verification)
- **Recorded Date**: 2026-11-02

## 1. Architectural Decisions Extracted

Round 18 consolidated open working tree items and resolved usability friction across agent and model runtime settings. Its changes built directly on prior architectural decisions rather than introducing distinct new architectural layers:
- Extended [`ADR-0001: Shell-Free Process Supervision and Loopback Binding`](ADR-0001-shell-free-process-supervision.md) and [`ADR-0037: Hardware-Aware GPU Runtime Selection and Single-Tenant Context Allocation`](ADR-0037-hardware-aware-gpu-runtime-selection.md) by introducing `EngineOptionPreset` presets (configuring Flash Attention, mmap, mlock, and embedding batch sizes).
- Extended [`ADR-0024: Autonomous Multi-Step Agent Loop and Transcript Journaling`](ADR-0024-autonomous-agent-loop-and-transcripts.md) and [`ADR-0027: Human-in-the-Loop Interaction Channel and Failure Escalation`](ADR-0027-agent-interaction-and-failure-escalation.md) by enabling task continuation and clean state resets for new agent tasks without desktop app restarts.

## 2. Audit Trail and Contemporary Commit Mapping

- **Archived Documentation Sources**:
  - `docs/review/archived/r18/README.md`: Round mandate (close open work, agent/model UX, engine options).
  - `docs/review/archived/r18/01-finish-the-open-work.md`: KV math headroom refinement, conversation list auto-save debouncing, and flaky test repairs.
  - `docs/review/archived/r18/02-agents-usability.md`: Agent task continuation and workspace task lifecycle reset.
  - `docs/review/archived/r18/03-model-catalog-and-memory-ui.md`: Model catalog tags and memory item filtering.
  - `docs/review/archived/r18/04-llama-server-engine-options.md`: `EngineOptionPreset` architecture and launch argument serialization.
  - `docs/review/archived/r18/05-roadmap.md`: Delivery roadmap, test criteria, and explicit rejections.
- **Key Implementation Commits Checked**:
  - `24a6cde`: `Implement r18 in full: finish open work, agent/model UX, engine options (v0.23.0-alpha)` (2026-07-21)

## 3. Durable Non-ADR Knowledge and Permanent Placement

The following durable engineering knowledge from Round 18 is preserved across active documentation:

- **Llama Server Engine Presets**: Introduction of curated engine option presets (e.g. Flash Attention enablement, mmap memory mapping, mlock memory pinning) allowing users to apply proven flag combinations safely; documented in [`docs/features.md`](../features.md).
- **Agent Task Continuity Lifecycle**: Allows users to resume stopped or completed agent tasks by appending new user instructions into the existing transcript journal without losing prior tool results or context; documented in [`docs/agent.md`](../agent.md).
- **Conversation Title Debouncing**: Replaced per-keystroke title writes with debounced, cancellation-aware updates to prevent conversation list reload flicker during title editing.

## 4. Unresolved Questions and Historical Gaps

- None identified. All uncommitted tree items and UX items landed in `0.23.0-alpha`.

## 5. Provisional Retirement Assessment

- **Archive Directory**: `docs/review/archived/r18/`
- **Assessment**: The engine presets and task continuity lifecycles are fully integrated into permanent services code and documentation. The archive remains intact and will be scheduled for retirement only after independent maintainer review.
