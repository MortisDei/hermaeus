# ADR-0007: Provider Capability Model and Live Runtime Discovery

- **Status:** Accepted
- **Decision Date:** 2026-07-06
- **Recorded Date:** 2026-11-02 (retrospective)

## Context and Problem

Hermaeus integrates multiple language model backends: managed local `llama.cpp` (`llama-server`), local `Ollama`, and remote `OpenAI-compatible` APIs. Prior to Review Round 1 (July 2026):
1. `CompositeLlmService` routed requests using hard-coded string switches and if-else chains based on model prefixes (for example, routing `gpt-*` to OpenAI).
2. Different subsystems (Doctor, Services UI, Privacy Audit) independently re-implemented logic to determine provider capabilities (such as whether a provider runs locally or sends data remotely).
3. Context window sizes were either manually asserted by the user or hard-coded to arbitrary defaults, causing context-pack calculations to guess token budgets blindly.

## Options Considered (where evidenced)

- **Curated Model Registry:** Maintain a static database of model families, context windows, and tokenizers. Rejected during architecture review as "maintenance quicksand" because open-source models evolve rapidly and maintaining an external catalog creates indefinite maintenance overhead.
- **Provider Capability Descriptors and Live Probing:** Create a lightweight `ProviderDescriptor` registering each provider's operational kind (managed-local, local-api, remote-api) and capability flags, combined with lightweight runtime HTTP probes against local server endpoints to discover actual context lengths dynamically.

## Decision

1. **Provider Descriptor Model:** Introduce `ProviderDescriptor` registering provider identity, deployment kind (`ManagedLocal`, `LocalApi`, `RemoteApi`), and capability flags (`IsRemote`, `SupportsStreaming`, `SupportsUsage`).
2. **Capability-Driven Subsystems:** Subsystems query `ProviderDescriptor` instead of matching provider string names. For example, Privacy Audit checks `descriptor.IsRemote` to identify external data flows.
3. **Unified Streaming API:** Standardize `ILlmService` around a single primary streaming method (`StreamChatAsync`) taking an extensible options record (`LlmChatOptions`), removing provider-specific method leaks.
4. **Live Runtime Probing:**
   - For `llama.cpp`: Probe `/props` endpoint on connection to read `default_generation_settings.n_ctx`.
   - For `Ollama`: Probe `/api/show` to extract `context_length` from model info.
   - Cache probed results in-memory and assign them to `LlmModel.ProbedContextLength`, ensuring context-budget calculations use measured runtime limits when explicit user overrides are absent.

## Rationale

- Replaces duplicated switch statements across four subsystems with a single source of truth.
- Obtains authentic hardware and runtime limits directly from the running engine rather than guessing.

## Consequences

- Provider implementations must declare their capabilities explicitly during registration.
- Probing introduces an asynchronous initialization check when a provider or model is selected.

## Evidence

- **Documented:** Architecture review records identify provider dispatch if-chains as an extensibility bottleneck and document the adoption of capability descriptors and live probing.
- **Documented:** Contemporary implementation introduced `ProviderDescriptor`, implemented `/props` and `/api/show` probes, and updated Privacy Audit to read descriptor flags.

## Related ADRs

- **Amends:** ADR-0000 (replaces early ad-hoc provider routing).
- **Related to:** ADR-0009 (Unified Inspection Engine), ADR-0010 (Shared ContextPackBuilder).
