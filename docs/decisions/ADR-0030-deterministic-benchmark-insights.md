# ADR-0030: Deterministic Benchmark Insights and Recommendation Engine

- **Status**: Accepted
- **Decision Date**: 2026-07-12
- **Recorded Date**: 2026-11-02 (retrospective reconstruction)

## Context and Problem

The unified evaluation store (ADR-0011) systematically recorded benchmark runs, tracking tokens per second, latency to first token, memory footprint, stability, quality scores, and hardware snapshots. However, users were presented only with tabular lists of raw numbers.

Translating raw performance metrics into practical decisions (such as "which quantized model offers the best balance of coding accuracy and generation speed on an RTX 4060 with 8 GB VRAM?") required tedious manual calculation. Users needed actionable model recommendations tailored to their hardware, but using an LLM to analyze the data would introduce non-deterministic hallucinations, latency, and circular dependencies (requiring a running model to recommend models).

## Options Considered

1. *LLM-generated narrative recommendations*: Feed stored benchmark results to an active language model with a prompt asking for hardware recommendations. Rejected because LLMs are non-deterministic, prone to calculation errors when evaluating floating-point trade-offs, slow to evaluate, and unusable when no model runtime is currently active.
2. *Deterministic analytical insights engine*: Implement a pure, non-LLM aggregation and ranking engine (`BenchmarkInsightsService` / `BenchmarkInsightsMath`) that computes Pareto efficiency curves, statistical aggregates, and hardware-constrained model recommendations directly from stored SQLite benchmark runs.

## Decision

The project implemented a purely deterministic benchmark recommendation engine in `Hermaeus.Services`:

1. **Tag Propagation**: Updated `BenchmarkResult` to persist case categorization tags (such as `coding`, `reasoning`, `creative`, `concise`), enabling workload-specific aggregation. A suite-join fallback was provided for older runs.
2. **Deterministic Aggregation Engine (`BenchmarkInsightsService`)**:
   - Calculates statistical aggregates (mean, median, p95 speed, quality, and memory usage) per model and quantization level.
   - Evaluates pairwise comparisons and Pareto frontiers (identifying models that dominate others on both speed and accuracy).
   - Generates confidence scores based on sample counts and statistical consistency.
3. **Hardware-Filtered Recommendations**: Filters recommendations against current hardware constraints (detected GPU VRAM and system RAM), ensuring that suggested models can fit comfortably within memory.
4. **Zero-Inference Contract**: The insights engine relies entirely on standard mathematical formulas and rule-based sorting; no neural network or language model inference is permitted in the recommendation path.

## Rationale

Hardware configuration and model selection decisions require absolute mathematical reproducibility. A user running on constrained local hardware needs verifiable answers based on concrete local measurements, not probabilistic approximations.

Eliminating LLM inference from the insights pipeline ensures that recommendations render instantly, consume zero GPU resources, and remain accessible even when no model servers are running or when offline.

## Consequences

### Positive
- Users receive instantaneous, evidence-backed model recommendations tailored to their hardware and workload.
- Comparisons and rankings are mathematically reproducible and auditable.
- Operates with zero memory overhead and zero external or neural dependencies.

### Negative / Trade-offs
- The engine can only recommend models that have been explicitly benchmarked on the local machine; novel or unmeasured configurations require benchmark runs before insights can be derived.
- Complex qualitative nuances not captured in benchmark scoring metrics are excluded from mathematical rankings.

## Evidence

- Unit tests in `BenchmarkInsightsMathTests` verified statistical aggregation, Pareto dominance filtering, and confidence score calculations across synthetic benchmark datasets.
- Integration tests verified tag propagation and graceful fallback on legacy benchmark tables without tag columns.

## Related ADRs

- ADR-0011: Unified Evaluation Store and Benchmark Framework (foundation data store)
- ADR-0035: GGUF Metadata Header Inspection and VRAM Fit Estimation (hardware memory fit)
