# Disposition Record: Review Round 3 (r3)

- **Review Period**: July 2026
- **Release Target**: `0.9.43-alpha` (finalized at commit `107d5d5`)
- **Disposition Status**: Provisional (pending independent maintainer verification)
- **Recorded Date**: 2026-11-02

## 1. Architectural Decisions Extracted

The following architectural decisions have been extracted from Round 3 into standalone Architecture Decision Records:

- [`ADR-0024: Autonomous Multi-Step Agent Loop and Transcript Journaling`](ADR-0024-autonomous-agent-loop-and-transcripts.md)
  - Extracted from `docs/review/archived/r3/01-agent-capability.md` (Sections A and B).
  - Establishes the autonomous execution loop (`RunAsync`), step budget constraints (`AgentSettings.MaxAutoSteps`), durable step logging in `transcript.jsonl`, and token-budgeted prompt compaction.
- [`ADR-0025: Native Tool Calling Protocol and JSON Markup Fallback`](ADR-0025-native-tool-calling-and-protocol-fallback.md)
  - Extracted from `docs/review/archived/r3/01-agent-capability.md` (Section C).
  - Defines `LlmToolDefinition` and `LlmToolCall` in `Hermaeus.Core`, integrates native function calling across OpenAI, llama.cpp, and Ollama providers, and retains robust JSON extraction as a fallback.
- [`ADR-0026: Deterministic Workspace Lessons and Self-Learning Architecture`](ADR-0026-workspace-lessons-architecture.md)
  - Extracted from `docs/review/archived/r3/02-memory-and-self-learning.md` (Part 2).
  - Establishes the dedicated SQLite lesson store (`agent/lessons.db`), evidence-based confidence weighting, and the strict architectural boundary ensuring lessons inform prompts but never safety gates.

## 2. Audit Trail and Contemporary Commit Mapping

- **Archived Documentation Sources**:
  - `docs/review/archived/r3/README.md`: Round mandate and executive overview.
  - `docs/review/archived/r3/01-agent-capability.md`: Gap analysis vs. Claude Code/Codex, transcript loop design, tool calling, surgical editing tools (`edit_file`, `create_file`), and verification loop.
  - `docs/review/archived/r3/02-memory-and-self-learning.md`: Hybrid memory recall, lifecycle tracking, decay, structured extraction, legacy store retirement, and lesson store architecture.
  - `docs/review/archived/r3/03-roadmap.md`: Implementation phases, acceptance criteria, test project relocation, and explicit rejections.
- **Key Implementation Commits**:
  - Series of commits preceding `107d5d5` (`v0.9.43-alpha`), including test suite consolidation under `src/`.

## 3. Durable Non-ADR Knowledge and Permanent Placement

The following durable engineering knowledge from Round 3 is preserved across active documentation:

- **Test Suite Structure**: Relocation of the test project from `tests/Aether.Tests` to `src/Hermaeus.Tests` (then `src/Aether.Tests`) aligning with standard solution structure; documented in [`AGENTS.md`](../../AGENTS.md) and [`docs/testing.md`](../testing.md).
- **Hybrid Memory Embeddings and Lifecycle**: Memory schema migration v4 added `embedding`, `last_recalled_at`, and `recall_count`. Stored memories compute effective importance through lazy decay calculations without background daemon jobs; documented in [`docs/features.md`](../features.md).
- **Legacy Store Retirement**: The file-based `FileAgentWorkspaceMemoryStore` (`memory.json`) was completely retired and migrated into the unified SQLite `WorkspaceMemoryStore`.
- **Surgical File Editing Tools**: Introduction of `edit_file` (targeted string replacement) and `create_file` primitives replacing whole-file overwrite hazards; documented in [`docs/agent.md`](../agent.md).

## 4. Unresolved Questions and Historical Gaps

- **Task-Terminal Lesson Capture Deferred**: Round 3 deferred automatic lesson capture from task-terminal outcomes (Task kind) because goal-normalization across heterogeneous goals required further design. This was completed in Round 4.

## 5. Provisional Retirement Assessment

- **Archive Directory**: `docs/review/archived/r3/`
- **Assessment**: All architectural decisions and technical constraints have been captured in ADR-0024 through ADR-0026 and permanent documentation. The archive remains intact and will be scheduled for retirement only after independent maintainer review.
