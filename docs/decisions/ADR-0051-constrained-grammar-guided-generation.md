# ADR-0051: Constrained Grammar-Guided Generation for Structured Outputs

- **Status**: Accepted
- **Decision Date**: 2026-07-31
- **Recorded Date**: 2026-11-02 (retrospective reconstruction)

## Context and Problem

A primary objective of Hermaeus is enabling reliable autonomous agent workflows and structured memory extraction using local, consumer-tier language models (3B, 7B, and 8B parameter classes). However, smaller models struggle with strict syntax adherence: they frequently omit closing braces, hallucinate invalid schema keys, emit trailing commas, or intermix explanatory markdown commentary with structured JSON.

While Hermaeus implemented retry loops and fallback JSON parsers (ADR-0025, ADR-0027), syntax errors still resulted in wasted inference cycles, degraded step budgets, and occasional task failures. Relying solely on prompt instructions to enforce syntax correctness placed an undue burden on small models.

## Options Considered

1. *Aggressive retry prompting*: Resend syntax error messages back to the model repeatedly. Rejected because retrying consumes prompt tokens, increases user latency, and does not guarantee that a small model will correct its syntax on the second attempt.
2. *Post-processing AST auto-repair*: Attempt to repair malformed JSON using heuristic string parsers. Rejected because guessing missing fields or unclosed brackets can silently distort critical tool arguments.
3. *Constrained grammar-guided sampling (GBNF / JSON Schema)*: Enforce syntax directly at the inference engine's logit level by passing GBNF (GGML BNF) grammars or JSON Schema constraints to local inference runtimes (`llama-server` and Ollama). Mask invalid tokens during sampling so the model cannot produce syntactically invalid output.

## Decision

The project implemented constrained grammar sampling in `Hermaeus.Core` and `Hermaeus.Services`:

1. **Provider-Level Grammar Constraints**:
   - Extended `LlmChatOptions` with `Grammar` and `ResponseSchema` parameters.
   - `LlamaCppService` and `OllamaService` pass native GBNF grammars or structured JSON Schema objects directly to the server's sampling endpoint.
2. **Logit-Level Token Masking**:
   - The inference engine restricts token selection during sampling: at every step, tokens that violate the grammar or schema are masked out before softmax, making malformed outputs mathematically impossible.
3. **Application Across Structured Workflows**:
   - *Agent Planner Protocol*: Employs a strict planner grammar defining valid action types (`tool`, `plan`, `ask_user`, `final`) and argument shapes.
   - *Structured Memory Extraction*: Enforces schema constraints when extracting facts, categories, and importance scores from conversation summaries.
4. **Graceful Degradation for Unconstrained Providers**:
   - When communicating with remote endpoints that lack grammar support (such as standard OpenAI endpoints), requests fall back cleanly to system prompting accompanied by robust JSON extraction (`ExtractJson`).

## Rationale

Constrained grammar generation shifts the burden of syntax compliance from the model's probabilistic weights to deterministic sampling rules. A 3B or 8B model cannot hallucinate markdown chatter or syntax errors when the grammar strictly forbids non-JSON tokens.

This architectural shift allows small local models to perform agentic planning with the reliability of frontier models, eliminating syntax parsing failures and maximizing task success rates on consumer hardware.

## Consequences

### Positive
- Syntax parsing failures on small local models are virtually eliminated for structured agent steps and memory extraction.
- Eliminates wasted inference tokens and latency caused by parse-retry loops.
- Agent action protocols are deterministically bounded.

### Negative / Trade-offs
- Grammar compilation and token masking add a minor CPU overhead to logit evaluation during inference.
- Grammars must be maintained and updated whenever tool schemas or action protocols evolve.

## Evidence

- Implemented and verified in release `v0.35.0-alpha`, delivering constrained output and the constrained planner protocol.
- Unit tests in `ConstrainedGrammarTests` verified GBNF grammar generation, JSON Schema mapping, and error-free parsing across constrained local model completions.

## Related ADRs

- ADR-0024: Autonomous Multi-Step Agent Loop and Transcript Journaling (agent loop)
- ADR-0025: Native Tool Calling Protocol and JSON Markup Fallback (tool protocol)
- ADR-0027: Human-in-the-Loop Interaction Channel and Failure Escalation (error handling)
