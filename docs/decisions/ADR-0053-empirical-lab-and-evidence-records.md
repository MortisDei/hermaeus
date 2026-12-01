# ADR-0053: Empirical Lab Framework and Normalized Evidence Records

- **Status**: Accepted
- **Decision Date**: 2026-08-30
- **Recorded Date**: 2026-11-02 (retrospective reconstruction)

## Context and Problem

As model tuning, speculative decoding (ADR-0050), prompt prefix caching, and quantization options grew in complexity, configuring local models increasingly relied on user guesswork and internet folklore (such as assuming that speculative drafting always speeds up generation, or that maxing out thread counts maximizes throughput). In reality, hardware performance on local consumer machines varies wildly depending on memory bandwidth, CPU cache sizes, PCIe bus lane speeds, and thermal throttling.

Without an isolated experimentation environment and structured evidence records, optimizing local configurations was fraught with risk: running tests corrupted user chat history or altered active server configurations, and performance gains could not be verified scientifically.

## Options Considered

1. *In-situ profiling during user conversations*: Collect performance metrics during live chat turns and adapt settings automatically. Rejected because live chat prompts vary in token lengths and system load, introducing uncontrolled variables that make reproducible scientific comparisons impossible.
2. *Synthetic theoretical estimation*: Rely purely on mathematical formulas to estimate optimal configurations without running local probes. Rejected because hardware anomalies (thermal throttling, driver bugs, memory bus contention) cannot be captured by static formulas alone.
3. *Isolated Empirical Lab with persistent evidence records*: Build a dedicated, isolated experiment harness ("The Lab") in `Hermaeus.Services` that executes controlled, multi-pass inference recipes in a sandbox. Store normalized performance measurements (throughput, first-token latency, memory footprint, acceptance rate) in `evaluation.db`, enforcing the rule: *normalized outcomes -> empirical experience -> measured optimization*.

## Decision

The project established the Empirical Lab framework and persistent evidence store in `Hermaeus.Services`:

1. **Isolated Lab Experiment Harness**:
   - Executes controlled inference experiments across model pairs, context windows, draft configurations, and quantization levels.
   - Experiments execute in disposable sandbox runs that never alter production chat sessions, agent task state, or user memories.
2. **Normalized Empirical Evidence Store (`evaluation.db`)**:
   - Persists structured experiment receipts capturing:
     - Exact hardware snapshot (GPU model, driver version, VRAM, system RAM, CPU architecture).
     - Full runtime parameters (threads, batch size, context size, draft model, speculative max tokens).
     - Measured metrics: prompt processing rate, generation rate, time to first token, peak memory, and draft acceptance ratio.
3. **Evidence-Gated Optimizations**:
   - Advanced features (such as speculative drafting or prefix cache reuse) require positive local Lab evidence before the system recommends or enables them by default.
   - If an empirical probe reveals negative speedup (e.g. draft model acceptance is too low to offset verification overhead), the system marks the configuration as ineffective with concrete evidence.
4. **Inspectable Empirical Experience**:
   - Lab results are exposed in a dedicated Lab workbench panel where users can review performance curves, compare runs, and export evidence receipts.

## Rationale

True workstation optimization requires empirical evidence, not intuition. An optimization that works on an enterprise datacenter GPU often degrades performance on a bandwidth-constrained desktop machine.

Anchoring system recommendations in normalized local evidence records guarantees that every configuration advice presented to the user is backed by reproducible measurements performed on their specific machine.

## Consequences

### Positive
- Users can scientifically measure and verify the real-world impact of speculative decoding, context sizing, and thread allocations.
- System recommendations are grounded in reproducible local measurements rather than speculation.
- Experiments run safely without risking production data corruption.

### Negative / Trade-offs
- Running Lab experiments consumes GPU time and system resources while benchmarks are executing.
- Requires maintaining controlled experiment suites and test prompt fixtures.

## Evidence

- Implemented and verified in release `v0.38.0-beta`, delivering the empirical experience store and isolated Lab framework.
- Unit tests in `LabExperimentRunnerTests` and `EmpiricalEvidenceStoreTests` verified sandbox isolation, metric normalization, and evidence-gated recommendation queries.

## Related ADRs

- ADR-0011: Unified Evaluation Store and Benchmark Framework (shared eval database)
- ADR-0030: Deterministic Benchmark Insights and Recommendation Engine (insights calculations)
- ADR-0050: Asynchronous Non-Blocking Startup and Speculative Decoding Architecture (speculative decoding)
- ADR-0054: Whole-Workload Resource Coordination and Adaptive Planning (resource admission)
