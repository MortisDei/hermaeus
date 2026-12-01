# ADR-0025: Native Tool Calling Protocol and JSON Markup Fallback

- **Status**: Accepted
- **Decision Date**: 2026-07-08
- **Recorded Date**: 2026-11-02 (retrospective reconstruction)

## Context and Problem

The initial Agent subsystem relied entirely on system prompting that instructed the model to "return only valid JSON", accompanied by string parsing and brace-matching heuristics to extract tool calls from free-form text. 

Modern local inference runtimes (including llama.cpp server, Ollama, and OpenAI-compatible endpoints) provide native tool-calling APIs following the OpenAI `tools` and `tool_calls` schema. Models fine-tuned for function calling exhibit significantly lower syntax error rates and higher parameter accuracy when using native tool calling compared to parsing free-form prose. However, `Hermaeus.Core` lacked any tool definitions or tool-calling contracts in `ILlmService`.

## Options Considered

1. *Prompt-only JSON extraction*: Continue prompting models for raw JSON strings and parsing text responses. Rejected due to frequent syntax hallucination, missing parameters, and inability to leverage native function-calling fine-tuning in modern models.
2. *Native-only tool calling*: Support only runtimes and models with native function-calling APIs. Rejected because some legacy or lightweight local models do not support function-calling schemas, requiring a universal fallback.
3. *Dual-mode protocol (Native with JSON fallback)*: Introduce first-class tool definitions in `Hermaeus.Core`, map them to native provider schemas when supported, and automatically fall back to prompt-guided JSON extraction when unsupported.

## Decision

The project introduced a dual-mode tool-calling protocol anchored in `Hermaeus.Core`:

1. **Core Tool Contracts**: Added `LlmToolDefinition` (name, description, JSON schema parameter specification) and `LlmToolCall` (call ID, function name, arguments JSON) to `Hermaeus.Core`. Extended `LlmChatOptions` with an optional `Tools` collection.
2. **Provider Implementation**: Implemented native function-calling serialization and event parsing in `OpenAiService`, `LlamaCppService`, and `OllamaService`. Streaming responses emit typed tool-call completion envelopes when tool invocations occur.
3. **Automatic Fallback Parsing**: When a provider or model does not support native function schemas, the agent prompt injects tool specifications and uses robust JSON extraction (`ExtractJson`) to parse structured actions from the completion text.

## Rationale

Defining tool contracts in `Hermaeus.Core` keeps the domain model provider-agnostic while enabling full utilization of modern function-calling endpoints. Native tool calling drastically reduces parsing failures on tool-tuned models. Preserving JSON extraction as a fallback guarantees backwards compatibility with older local models and non-standard endpoints.

## Consequences

### Positive
- Function-calling accuracy and parameter validation improved noticeably on modern local models.
- Tool schemas are strongly typed and centralized rather than repeated in ad-hoc prompt templates.
- Both native APIs and text-based local models remain fully functional without separate agent code paths.

### Negative / Trade-offs
- Runtimes with varying tool-call formatting nuances require ongoing provider-specific mapping in `Hermaeus.Services`.
- Streaming responses must handle transitions between content tokens and tool argument blocks.

## Evidence

- Unit tests validated parameter serialization against OpenAI, llama.cpp, and Ollama tool schemas.
- Regression tests confirmed that text-based JSON extraction continues to parse valid tool invocations when native tool calling is disabled or unsupported.

## Related ADRs

- ADR-0000: Founding Architecture and System Contracts (Core model purity)
- ADR-0004: Supervised Agent Safety Architecture (tool execution contracts)
- ADR-0024: Autonomous Multi-Step Agent Loop and Transcript Journaling (loop execution)
