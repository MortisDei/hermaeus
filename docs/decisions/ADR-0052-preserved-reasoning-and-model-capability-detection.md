# ADR-0052: Preserved Reasoning Telemetry and Evidence-Based Capability Discovery

- **Status**: Accepted
- **Decision Date**: 2026-08-23
- **Recorded Date**: 2026-11-02 (retrospective reconstruction)

## Context and Problem

With the rise of reasoning models (such as DeepSeek-R1, QwQ, and reasoning-distilled variants), models generate extensive internal chain-of-thought tokens prior to providing a final answer. Initially, Hermaeus had no structured transport for reasoning tokens: thinking tokens either intermixed directly with answer prose or were stripped out destructively.

This caused serious product problems:
1. When intermixed, downstream consumers (TTS voice synthesis, clipboard copying, memory extraction, and Recall indexing) treated internal scratchpad thoughts as user-facing answers, leading to awkward speech and polluted memory indexes.
2. If stripped out destructively, multi-turn reasoning context was lost, preventing reasoning models from maintaining coherent problem-solving state across follow-up conversation turns.
3. Users and view models attempted to infer model capabilities (such as speculative MTP, reasoning formats, or vision support) by scanning marketing filenames, which produced incorrect feature assumptions and startup errors.

## Options Considered

1. *Prompt-level markdown filtering*: Let the model output `<think>` tags in plain markdown and use regex to hide them in the UI. Rejected because downstream services (memory extraction, TTS speech, search indexing) still process the raw string, causing leakage of private reasoning tokens into memories and speech.
2. *Destructive strip-on-completion*: Parse `<think>` tags out of the streaming buffer and discard them upon completion. Rejected because reasoning models require prior reasoning traces to maintain mathematical or logical consistency across follow-up turns.
3. *First-class reasoning channel with evidence-based capability detection*: Add explicit `ThoughtContent` properties to `Message` models, streaming reasoning into an independent collapsible UI drawer while preserving it for multi-turn prompt templates. Strictly isolate the answer channel for copy, speech, and search. Implement `LocalModelCapabilityService` using real GGUF metadata and runtime probes.

## Decision

The project established a dedicated reasoning architecture and evidence-backed capability discovery in `Hermaeus.Core` and `Hermaeus.Services`:

1. **First-Class Reasoning Message Channel**:
   - Extended `Message` with `ThoughtContent` and `ReasoningDurationMs`.
   - Streaming parsers split reasoning tokens from answer tokens at the transport layer (supporting DeepSeek `<think>` tags and OpenAI/llama.cpp structured reasoning fields).
2. **Channel Isolation Invariants**:
   - *Answer Channel*: Copying to clipboard, text-to-speech synthesis (`IVoiceOrchestrator`), memory extraction (`MemoryStore`), and Recall indexing (`RecallService`) consume strictly the sanitized answer text. Private reasoning tokens never leak into speech, memories, or search indexes.
   - *Reasoning Channel*: Rendered in a distinct, collapsible thinking drawer in the chat interface with timing telemetry (e.g. "Thought for 12 seconds").
3. **Template-Preserved Reasoning**:
   - Preserves reasoning traces in message history and transmits them back to the model on subsequent turns only when the model's chat template explicitly supports preserved reasoning (`supports_preserve_reasoning=true`).
4. **Evidence-Based Capability Discovery (`LocalModelCapabilityService`)**:
   - Replaced filename substring sniffing with concrete evidence probing:
     - GGUF header inspection for NextN prediction layers (`NextnPredictLayers > 0`).
     - Cached runtime probe of `llama-server --help` flags and `/props.chat_template_caps`.
   - Capabilities report as `Available`, `Unavailable`, or `Unknown` with traceable evidence strings. Stale probes report as Unknown rather than failing.

## Rationale

Separating reasoning tokens from final answers at the core domain level maintains clean boundaries across the entire system. Users gain complete visibility into the model's inner reasoning steps without sacrificing clean copy-paste, voice narration, or memory accuracy.

Grounding capability discovery in physical GGUF metadata and server property inspection eliminates flaky heuristics, ensuring Hermaeus only enables advanced features (such as MTP drafting or preserved reasoning) when both the model weights and the active server binary prove support.

## Consequences

### Positive
- Thinking traces are fully observable in the UI without cluttering copy-paste, text-to-speech, or memory indexing.
- Multi-turn reasoning models maintain logical continuity without losing prior thought context.
- Model capabilities are derived from physical binary facts, eliminating guesswork from marketing filenames.

### Negative / Trade-offs
- Storing reasoning text alongside answer text increases message storage footprint in SQLite.
- Parsing streaming reasoning tokens requires ongoing maintenance across evolving provider token formats.

## Evidence

- Implemented and verified in release `v0.37.0-beta`, delivering reasoning channel plumbing and `LocalModelCapabilityService`.
- Unit tests in `ChatReasoningStreamTests` and `LocalModelCapabilityServiceTests` verified channel segregation, clipboard sanitization, and GGUF MTP layer detection.

## Related ADRs

- ADR-0021: Typed Stream Events and Retrieval Provenance (stream typing)
- ADR-0029: Asynchronous Voice Orchestration and Prioritized Playback Queue (speech sanitization)
- ADR-0039: Analytical KV-Cache Memory Budgeting and Context Sizing (GGUF header inspection)
- ADR-0046: Federated Local Search Index via Reciprocal Rank Fusion (search isolation)
