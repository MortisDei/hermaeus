# Architecture Decision Records (ADRs)

This directory documents the significant architectural and engineering decisions made in Hermaeus, reconstructed chronologically from repository commits and contemporary review records.

Each ADR records a focused architectural choice, its context, considered options, technical rationale, consequences, and verifiable evidence.

## Decision Records

### Founding and Pre-Review Architecture (May 2026)

| Record | Title | Status | Decision Date |
|---|---|---|---|
| [ADR-0000](ADR-0000-founding-architecture.md) | Founding Architecture and Platform Selection | Accepted | 2026-05-10 |
| [ADR-0001](ADR-0001-shell-free-process-supervision.md) | Shell-Free Child Process Execution and Loopback Supervision | Accepted | 2026-05-10 |
| [ADR-0002](ADR-0002-native-onnx-reranker.md) | Native ONNX Runtime Cross-Encoder Reranker for Local RAG | Accepted | 2026-05-11 |
| [ADR-0003](ADR-0003-secret-storage-and-log-redaction.md) | Secret Storage Architecture and Log Redaction | Accepted | 2026-05-12 |
| [ADR-0004](ADR-0004-supervised-agent-safety-architecture.md) | Supervised Agent Safety Architecture | Accepted | 2026-05-12 |
| [ADR-0005](ADR-0005-atomic-persistence-and-recovery.md) | Atomic File Persistence and Corrupt-State Recovery | Accepted | 2026-05-18 |
| [ADR-0006](ADR-0006-sqlite-migration-strategy.md) | SQLite Storage Migration Strategy | Accepted | 2026-05-18 |

### Review Round 1 (July 2026)

| Record | Title | Status | Decision Date |
|---|---|---|---|
| [ADR-0007](ADR-0007-provider-capability-model.md) | Provider Capability Model and Live Runtime Discovery | Accepted | 2026-07-06 |
| [ADR-0008](ADR-0008-scoped-memory-unification.md) | Scoped Memory Unification and Redundant Feature Retirement | Accepted | 2026-07-06 |
| [ADR-0009](ADR-0009-unified-inspection-engine.md) | Unified Inspection Engine and Check/Fix Registry | Accepted | 2026-07-06 |
| [ADR-0010](ADR-0010-shared-context-pack-builder.md) | Shared ContextPackBuilder and Unified Trace Schema | Accepted | 2026-07-06 |
| [ADR-0011](ADR-0011-unified-evaluation-engine.md) | Unified Evaluation Engine | Accepted | 2026-07-06 |
| [ADR-0012](ADR-0012-architectural-layering-enforcement.md) | Architectural Layering Enforcement and Interface Ceremony Reduction | Accepted | 2026-07-06 |
| [ADR-0013](ADR-0013-syntax-highlighting-dependency.md) | Syntax Highlighting Dependency Retention | Accepted | 2026-07-06 |
| [ADR-0014](ADR-0014-extensibility-and-process-boundary-tool-protocols.md) | Extensibility Architecture: Bounding Plugins and Adopting Process-Boundary Tool Protocols | Accepted | 2026-07-06 |
| [ADR-0015](ADR-0015-rejection-of-silent-provider-failover.md) | Rejection of Silent Provider Failover | Accepted | 2026-07-06 |
| [ADR-0016](ADR-0016-deprecation-of-local-tasks-and-automations.md) | Deprecation and Removal of Local Tasks and Automations | Accepted | 2026-07-06 |
| [ADR-0017](ADR-0017-workspace-as-organizing-concept.md) | Workspace-as-Organizing-Concept and In-Repo Configuration | Accepted | 2026-07-06 |
| [ADR-0018](ADR-0018-native-in-process-voice-kokoro-onnx.md) | Native In-Process Voice Architecture with Kokoro-ONNX | Accepted | 2026-07-06 |

### Review Round 2 (July 2026)

| Record | Title | Status | Decision Date |
|---|---|---|---|
| [ADR-0019](ADR-0019-shared-composition-root.md) | Shared Dependency Injection Composition Root | Accepted | 2026-07-11 |
| [ADR-0020](ADR-0020-headless-local-api-substrate.md) | Headless Local API Substrate and Per-App Token Isolation | Accepted | 2026-07-11 |
| [ADR-0021](ADR-0021-typed-stream-events-and-provenance.md) | Typed Stream Events and Structured Provenance Architecture | Accepted | 2026-07-11 |
| [ADR-0022](ADR-0022-mcp-client-tool-boundaries.md) | Model Context Protocol (MCP) Client and Tool Execution Boundaries | Accepted | 2026-07-11 |
| [ADR-0023](ADR-0023-native-runtime-lifecycle-journaling.md) | Local Application Lifecycle Journaling for Native Runtimes | Accepted | 2026-07-11 |

### Review Round 3 (July 2026)

| Record | Title | Status | Decision Date |
|---|---|---|---|
| [ADR-0024](ADR-0024-autonomous-agent-loop-and-transcripts.md) | Autonomous Multi-Step Agent Loop and Transcript Journaling | Accepted | 2026-07-08 |
| [ADR-0025](ADR-0025-native-tool-calling-and-protocol-fallback.md) | Native Tool Calling Protocol and JSON Markup Fallback | Accepted | 2026-07-08 |
| [ADR-0026](ADR-0026-workspace-lessons-architecture.md) | Deterministic Workspace Lessons and Self-Learning Architecture | Accepted | 2026-07-08 |

### Review Round 4 (July 2026)

| Record | Title | Status | Decision Date |
|---|---|---|---|
| [ADR-0027](ADR-0027-agent-interaction-and-failure-escalation.md) | Human-in-the-Loop Interaction Channel and Failure Escalation | Accepted | 2026-07-10 |
| [ADR-0028](ADR-0028-lesson-contradiction-and-terminal-learning.md) | Lesson Contradiction Resolution and Terminal Outcome Learning | Accepted | 2026-07-10 |

### Review Round 5 (July 2026)

| Record | Title | Status | Decision Date |
|---|---|---|---|
| [ADR-0029](ADR-0029-voice-orchestration-and-prioritized-playback.md) | Asynchronous Voice Orchestration and Prioritized Playback Queue | Accepted | 2026-07-12 |
| [ADR-0030](ADR-0030-deterministic-benchmark-insights.md) | Deterministic Benchmark Insights and Recommendation Engine | Accepted | 2026-07-12 |

### Review Round 7 (July 2026)

| Record | Title | Status | Decision Date |
|---|---|---|---|
| [ADR-0031](ADR-0031-agent-scenario-evaluation-suite.md) | Deterministic Agent Scenario Evaluation Suite | Accepted | 2026-07-15 |

### Review Round 8 (July 2026)

| Record | Title | Status | Decision Date |
|---|---|---|---|
| [ADR-0032](ADR-0032-lexicon-assisted-phonemization.md) | Lexicon-Assisted Hybrid Phonemization for In-Process Speech | Accepted | 2026-07-15 |

### Review Round 9 (July 2026)

| Record | Title | Status | Decision Date |
|---|---|---|---|
| [ADR-0033](ADR-0033-ui-thread-safety-and-collection-marshaling.md) | UI Thread Safety and Collection Marshaling Architecture | Accepted | 2026-07-15 |
| [ADR-0034](ADR-0034-managed-child-process-job-objects-and-port-preflight.md) | Managed Child Process Lifetime Binding via OS Job Objects and Port Preflight | Accepted | 2026-07-15 |

### Review Round 12 (July 2026)

| Record | Title | Status | Decision Date |
|---|---|---|---|
| [ADR-0035](ADR-0035-buffered-settings-editing-lifecycle.md) | Buffered Settings Lifecycle and Atomic Configuration Swapping | Accepted | 2026-07-18 |

### Review Round 13 (July 2026)

| Record | Title | Status | Decision Date |
|---|---|---|---|
| [ADR-0036](ADR-0036-model-directory-organization-and-hardware-fit-estimation.md) | Flat Model Directory Organization and Hardware Fit Estimation | Accepted | 2026-07-18 |

### Review Round 14 (July 2026)

| Record | Title | Status | Decision Date |
|---|---|---|---|
| [ADR-0037](ADR-0037-hardware-aware-gpu-runtime-selection.md) | Hardware-Aware GPU Runtime Selection and Single-Tenant Context Allocation | Accepted | 2026-07-18 |

### Review Rounds 15 and 16 (July 2026)

| Record | Title | Status | Decision Date |
|---|---|---|---|
| [ADR-0038](ADR-0038-hierarchical-subtask-orchestration-and-transcript-isolation.md) | Hierarchical Subtask Orchestration and Transcript Isolation | Accepted | 2026-07-19 |

### Review Rounds 17 and 18 (July 2026)

| Record | Title | Status | Decision Date |
|---|---|---|---|
| [ADR-0039](ADR-0039-analytical-kv-cache-memory-budgeting.md) | Analytical KV-Cache Memory Budgeting and Context Sizing | Accepted | 2026-07-19 |

### Review Round 19 (July 2026)

| Record | Title | Status | Decision Date |
|---|---|---|---|
| [ADR-0040](ADR-0040-multimodal-chat-attachments-and-scoped-artifacts.md) | Multimodal Chat Attachments and Scoped Conversation Artifacts | Accepted | 2026-07-22 |

### Review Round 20 (July 2026)

| Record | Title | Status | Decision Date |
|---|---|---|---|
| [ADR-0041](ADR-0041-solution-identity-and-migration-lifecycle.md) | Solution Identity Migration and Backwards-Compatible Data Root Transition | Accepted | 2026-07-22 |

### Review Round 21 (July 2026)

| Record | Title | Status | Decision Date |
|---|---|---|---|
| [ADR-0042](ADR-0042-direct-chat-rag-attachment.md) | Direct RAG Dataset Attachment to Chat Conversations | Accepted | 2026-07-23 |

### Review Round 23 (July 2026)

| Record | Title | Status | Decision Date |
|---|---|---|---|
| [ADR-0043](ADR-0043-agent-run-ledger-and-task-rewind.md) | Agent Run Ledger Projection and One-Click Task Rewind | Accepted | 2026-07-25 |
| [ADR-0044](ADR-0044-workspace-boundary-containment-and-approval-fingerprinting.md) | Workspace Boundary Containment and Cryptographic Approval Fingerprinting | Accepted | 2026-07-25 |

### Review Round 24 (July 2026)

| Record | Title | Status | Decision Date |
|---|---|---|---|
| [ADR-0045](ADR-0045-project-context-containers.md) | Unified Project Containers Across Subsystems | Accepted | 2026-07-26 |
| [ADR-0046](ADR-0046-recall-federated-search-index.md) | Federated Local Search Index via Reciprocal Rank Fusion | Accepted | 2026-07-27 |
| [ADR-0047](ADR-0047-local-speech-recognition-whisper.md) | Local In-Process Speech Recognition via Whisper-ONNX | Accepted | 2026-07-29 |

### Review Round 25 (July 2026)

| Record | Title | Status | Decision Date |
|---|---|---|---|
| [ADR-0048](ADR-0048-non-destructive-conversation-branching.md) | Non-Destructive Conversation Tree Branching and Context Receipts | Accepted | 2026-07-29 |

### Review Round 26 (July 2026)

| Record | Title | Status | Decision Date |
|---|---|---|---|
| [ADR-0049](ADR-0049-prioritized-fifo-agent-review-queue.md) | Dedicated FIFO Agent Review Queue and Decoupled Workbench | Accepted | 2026-07-31 |

### Review Round 27 (July 2026)

| Record | Title | Status | Decision Date |
|---|---|---|---|
| [ADR-0050](ADR-0050-asynchronous-nonblocking-startup-and-speculative-decoding.md) | Asynchronous Non-Blocking Startup and Speculative Decoding Architecture | Accepted | 2026-07-31 |

### Review Round 28 (July-August 2026)

| Record | Title | Status | Decision Date |
|---|---|---|---|
| [ADR-0051](ADR-0051-constrained-grammar-guided-generation.md) | Constrained Grammar-Guided Generation for Structured Outputs | Accepted | 2026-07-31 |

### Review Round 30 (August 2026)

| Record | Title | Status | Decision Date |
|---|---|---|---|
| [ADR-0052](ADR-0052-preserved-reasoning-and-model-capability-detection.md) | Preserved Reasoning Telemetry and Evidence-Based Capability Discovery | Accepted | 2026-08-23 |

### Review Round 31 (August 2026)

| Record | Title | Status | Decision Date |
|---|---|---|---|
| [ADR-0053](ADR-0053-empirical-lab-and-evidence-records.md) | Empirical Lab Framework and Normalized Evidence Records | Accepted | 2026-08-30 |

### Review Round 32 (August-September 2026)

| Record | Title | Status | Decision Date |
|---|---|---|---|
| [ADR-0054](ADR-0054-whole-workload-resource-coordination.md) | Whole-Workload Resource Coordination and Adaptive Planning | Accepted | 2026-09-06 |
| [ADR-0055](ADR-0055-temporal-memory-lineage-and-fact-revision.md) | Temporal Memory Lineage and Immutable Fact Revision | Accepted | 2026-09-01 |

### Review Round 33 (September-October 2026)

| Record | Title | Status | Decision Date |
|---|---|---|---|
| [ADR-0056](ADR-0056-unified-application-authority-and-managed-runtime-ownership.md) | Unified Application Authority and Managed Runtime Ownership | Accepted | 2026-10-08 |

### Review Round 34 (October 2026)

| Record | Title | Status | Decision Date |
|---|---|---|---|
| [ADR-0057](ADR-0057-authenticated-fallback-secret-vault-and-atomic-migration.md) | Authenticated Fallback Secret Vault and Atomic Migration | Accepted | 2026-10-16 |
| [ADR-0058](ADR-0058-client-side-comfyui-media-generation-substrate.md) | Client-Side ComfyUI and OpenAI-Compatible Media Generation Substrate | Accepted | 2026-10-17 |

## Round Dispositions

Disposition records track the coverage of archived review packs and record provisional audit evidence:

- [Review Round 1 (R1) Disposition (Provisional)](disposition-r1.md)
- [Review Round 2 (R2) Disposition (Provisional)](disposition-r2.md)
- [Review Round 3 (R3) Disposition (Provisional)](disposition-r3.md)
- [Review Round 4 (R4) Disposition (Provisional)](disposition-r4.md)
- [Review Round 5 (R5) Disposition (Provisional)](disposition-r5.md)
- [Review Round 6 (R6) Disposition (Provisional)](disposition-r6.md)
- [Review Round 7 (R7) Disposition (Provisional)](disposition-r7.md)
- [Review Round 8 (R8) Disposition (Provisional)](disposition-r8.md)
- [Review Round 9 (R9) Disposition (Provisional)](disposition-r9.md)
- [Review Round 10 (R10) Disposition (Provisional)](disposition-r10.md)
- [Review Round 11 (R11) Disposition (Provisional)](disposition-r11.md)
- [Review Round 12 (R12) Disposition (Provisional)](disposition-r12.md)
- [Review Round 13 (R13) Disposition (Provisional)](disposition-r13.md)
- [Review Round 14 (R14) Disposition (Provisional)](disposition-r14.md)
- [Review Round 15 (R15) Disposition (Provisional)](disposition-r15.md)
- [Review Round 16 (R16) Disposition (Provisional)](disposition-r16.md)
- [Review Round 17 (R17) Disposition (Provisional)](disposition-r17.md)
- [Review Round 18 (R18) Disposition (Provisional)](disposition-r18.md)
- [Review Round 19 (R19) Disposition (Provisional)](disposition-r19.md)
- [Review Round 20 (R20) Disposition (Provisional)](disposition-r20.md)
- [Review Round 21 (R21) Disposition (Provisional)](disposition-r21.md)
- [Review Round 22 (R22) Disposition (Provisional)](disposition-r22.md)
- [Review Round 23 (R23) Disposition (Provisional)](disposition-r23.md)
- [Review Round 24 (R24) Disposition (Provisional)](disposition-r24.md)
- [Review Round 25 (R25) Disposition (Provisional)](disposition-r25.md)
- [Review Round 26 (R26) Disposition (Provisional)](disposition-r26.md)
- [Review Round 27 (R27) Disposition (Provisional)](disposition-r27.md)
- [Review Round 28 (R28) Disposition (Provisional)](disposition-r28.md)
- [Review Round 29 (R29) Disposition (Provisional)](disposition-r29.md)
- [Review Round 30 (R30) Disposition (Provisional)](disposition-r30.md)
- [Review Round 31 (R31) Disposition (Provisional)](disposition-r31.md)
- [Review Round 32 (R32) Disposition (Provisional)](disposition-r32.md)
- [Review Round 33 (R33) Disposition (Provisional)](disposition-r33.md)
- [Review Round 34 (R34) Disposition (Provisional)](disposition-r34.md)
