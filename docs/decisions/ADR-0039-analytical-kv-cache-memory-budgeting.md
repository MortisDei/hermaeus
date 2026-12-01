# ADR-0039: Analytical KV-Cache Memory Budgeting and Context Sizing

- **Status**: Accepted
- **Decision Date**: 2026-07-19
- **Recorded Date**: 2026-11-02 (retrospective reconstruction)

## Context and Problem

Configuring context windows and GPU layer offload in Hermaeus initially relied on coarse heuristics. The application issued a static warning whenever context exceeded 16,384 tokens, firing identically on a 6 GB card and a 24 GB card. `ModelFitEstimator` weighed only the raw model file weight against VRAM and completely ignored the memory consumed by the key-value (KV) cache. 

In modern transformers, KV cache memory scales linearly with context length, layer count, head dimension, and KV head count. Running an 8B model with 32k context can allocate 4 GB to 8 GB of VRAM solely for the KV cache. When users configured large context sizes without accounting for KV memory, the inference server ran out of GPU memory during execution, leading to CUDA out-of-memory crashes or silent fallback to CPU offload.

Furthermore, benchmark performance metrics calculated token generation speed as total output characters divided by 4 over the entire request duration (including prompt evaluation), producing misleading generation speed measurements.

## Options Considered

1. *Empirical trial-and-error probing*: Launch the server at varying context sizes until an out-of-memory error occurs. Rejected because trial-and-error probing is slow, causes screen freezes, leaves orphaned server processes on crash, and cannot predict memory exhaustion for arbitrary user context lengths.
2. *Static tabular lookup by parameter count*: Maintain a hardcoded table estimating KV cache size per model family (e.g. Llama-3 8B, Mistral 7B). Rejected because models vary widely in architecture (Grouped-Query Attention vs Multi-Head Attention, sliding-window attention, custom head dimensions) and quantizations (FP16 vs Q8_0 vs Q4_0 KV cache).
3. *Direct GGUF metadata header inspection with analytical KV-cache math*: Implement an in-house GGUF header parser (`GgufMetadataReader`) to read exact layer counts, KV head counts, head dimensions, and context limits directly from model files. Calculate KV-cache memory analytically using `KvCacheMath`, and incorporate context memory into `ModelFitEstimator` with safety headroom margins.

## Decision

The project implemented analytical KV-cache memory budgeting in `Hermaeus.Services`:

1. **Direct GGUF Header Parser (`GgufMetadataReader`)**:
   - Implemented an in-house binary parser that reads GGUF metadata headers without external dependencies.
   - Extracts architecture, block count (layer count), attention head count, key-value head count, head dimension, context training length, and tensor type.
2. **Analytical KV-Cache Calculation (`KvCacheMath`)**:
   - Calculates exact memory footprint for a given context size:
     `Bytes = 2 * n_layers * n_ctx * n_kv_heads * head_dim * bytes_per_element`
   - Accounts for Grouped-Query Attention (GQA), KV quantization types (FP16, Q8_0, Q4_0), and sliding-window attention configurations.
3. **Context-Aware Fit Estimation and Auto-Tuning**:
   - `ModelFitEstimator` computes total required memory as `WeightBytes + KvCacheBytes + HeadroomBytes`.
   - Applies an explicit safety headroom margin (preserving memory for operating system display surfaces and desktop rendering).
   - Auto-Tune calculates the maximum context size that fits entirely within available VRAM, dynamically preventing out-of-memory errors.
4. **Benchmark Throughput Truth**:
   - Updated `BenchmarkService` to record distinct timings:
     - Prompt evaluation rate: `prompt_tokens / prompt_eval_duration_seconds`.
     - Generation rate: `completion_tokens / generation_duration_seconds`.
   - Eliminates composite string-based speed approximations.

## Rationale

Reading model architecture parameters directly from the GGUF header allows Hermaeus to compute exact memory requirements with mathematical certainty. Whether a user loads a dense model or a GQA model, the application knows the precise VRAM cost per token before spawning the server process.

Analytical memory budgeting prevents out-of-memory crashes, provides transparent feedback on why a specific context size will not fit in VRAM, and enables Auto-Tune to select optimal layer offloading and context limits deterministically.

## Consequences

### Positive
- Out-of-memory crashes from oversized context configurations are eliminated.
- Users receive accurate, model-specific context size recommendations based on their exact GPU VRAM.
- Benchmark reports cleanly distinguish prompt processing throughput from token generation throughput.

### Negative / Trade-offs
- Reading GGUF headers requires opening and parsing binary files at the start of model selection.
- Non-GGUF providers (e.g. remote OpenAI endpoints) cannot provide architectural metadata and continue to rely on reported context properties.

## Evidence

- Implemented and verified in release `v0.22.0-alpha`, delivering `GgufMetadataReader` and `KvCacheMath`.
- Unit tests in `GgufMetadataReaderTests` and `KvCacheMathTests` validated header parsing across synthetic GGUF fixtures and confirmed mathematical accuracy for GQA and sliding-window architectures.

## Related ADRs

- ADR-0011: Unified Evaluation Store and Benchmark Framework (benchmark framework)
- ADR-0030: Deterministic Benchmark Insights and Recommendation Engine (insights calculations)
- ADR-0036: Flat Model Directory Organization and Hardware Fit Estimation (model fit)
- ADR-0037: Hardware-Aware GPU Runtime Selection and Single-Tenant Context Allocation (runtime allocation)
