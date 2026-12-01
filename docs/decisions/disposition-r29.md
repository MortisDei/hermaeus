# Disposition Record: Review Round 29 (r29)

- **Review Period**: August 2026
- **Release Target**: `0.36.0-alpha` (finalized at PR #7, merge commit `6def37e`)
- **Disposition Status**: Provisional (pending independent maintainer verification)
- **Recorded Date**: 2026-11-02

## 1. Architectural Decisions Extracted

Round 29 focused on mid-task agent steering, Mixture-of-Experts runtime tuning, and third-party licensing integrity rather than introducing new structural layers:
- Extended [`ADR-0024: Autonomous Multi-Step Agent Loop and Transcript Journaling`](ADR-0024-autonomous-agent-loop-and-transcripts.md) and [`ADR-0027: Human-in-the-Loop Interaction Channel and Failure Escalation`](ADR-0027-agent-interaction-and-failure-escalation.md) by introducing mid-run task steering, allowing users to inject corrective instructions into an active autonomous loop without terminating the task.
- Extended [`ADR-0037: Hardware-Aware GPU Runtime Selection and Single-Tenant Context Allocation`](ADR-0037-hardware-aware-gpu-runtime-selection.md) by adding support for Mixture-of-Experts (MoE) CPU offload flags (`--moe-cpu-offload`) for resource-constrained VRAM hardware.

No separate standalone ADR was created for Round 29 to avoid proliferation of minor records.

## 2. Audit Trail and Contemporary Commit Mapping

- **Archived Documentation Sources**:
  - `docs/review/archived/r29/README.md`: Theme overview ("things that look like they work") and UI truthfulness audit.
  - `docs/review/archived/r29/01-ui-controls.md`: Services, Chat, and Voice control binding fixes and save semantics.
  - `docs/review/archived/r29/02-running-task-steering.md`: Mid-flight steering input channel and transcript integration.
  - `docs/review/archived/r29/03-moe-and-runtime-flags.md`: Mixture-of-Experts offload flags and layer tuning.
  - `docs/review/archived/r29/04-roadmap.md`: Delivery roadmap, test criteria, and explicit rejections.
- **Key Implementation Commits Checked**:
  - `3cfacb9`: `docs(r29): spec pack, things that look like they work` (2026-08-01)
  - `1637628`: `fix(ui): controls on Services, Chat and Voice do what they look like` (2026-08-01)
  - `7f8721d`: `feat(models): the model list is a grid of cards that says where each came from` (2026-08-01)
  - `bcac4a1`: `feat(agent): steer a task that is already running` (2026-08-01)
  - `c97cda8`: `feat(runtime): Mixture-of-Experts CPU offload, and a llama.cpp flag survey` (2026-08-01)
  - `e0939a0`: `fix: embed chunks over 512 tokens, and stop a cleared text box crashing the app` (2026-08-01)
  - `0dd6daf`: `fix: the cursor flicker (confirmed), RAG responsiveness and Ask, tray, icons` (2026-08-01)
  - `6def37e`: `Merge pull request #7 from MortisDei/r29/round` (2026-08-02)
  - `0bf23a9`: `chore(docs): moved r29 docs to archive.` (2026-08-02)

## 3. Durable Non-ADR Knowledge and Permanent Placement

The following durable engineering knowledge from Round 29 is preserved across active documentation:

- **Mid-Task Steering Invariant**: Users can append guidance directly into the active agent loop while it is in the `Running` state; the injected steering instruction is queued and incorporated into the next turn's transcript context pack without aborting the task; documented in [`docs/agent.md`](../agent.md).
- **MoE Expert Offload Support**: When loading Mixture-of-Experts models (such as Mixtral or Qwen-MoE) on systems where all experts cannot fit into VRAM, passes `--moe-cpu-offload` to keep shared attention weights in VRAM while streaming sparse expert computations; documented in [`docs/features.md`](../features.md).
- **Third-Party Licensing Audit**: Exhaustive licensing survey matching all embedded libraries and companion model weights against approved OSI licenses, documented in [`NOTICE.md`](../../NOTICE.md) and [`THIRD-PARTY-NOTICES.md`](../../THIRD-PARTY-NOTICES.md).

## 4. Unresolved Questions and Historical Gaps

- None identified. Full UI control repairs, task steering, and MoE offload verified in `0.36.0-alpha`.

## 5. Provisional Retirement Assessment

- **Archive Directory**: `docs/review/archived/r29/`
- **Assessment**: The task steering mechanisms and runtime offload flags are fully integrated into permanent agent and runtime code. The archive remains intact and will be scheduled for retirement only after independent maintainer review.
