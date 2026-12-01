# ADR-0011: Unified Evaluation Engine

- **Status:** Accepted
- **Decision Date:** 2026-07-06
- **Recorded Date:** 2026-11-02 (retrospective)

## Context and Problem

To evaluate local AI model performance and retrieval quality, Hermaeus originally built three separate measurement tools:
1. **Model Benchmarks:** Measured prompt processing speed, generation throughput (tokens per second), first-token latency, and deterministic quality across local models, persisting runs in `benchmarks.db`.
2. **Compare Models:** Executed identical prompts side-by-side across two or more configured models to compare responses directly.
3. **RAG Evaluation Harness:** Evaluated retrieval precision, recall, and answer faithfulness against synthetic or ground-truth question sets, persisting runs in a dedicated RAG database.

Prior to Review Round 1 (July 2026), these tools maintained separate storage schemas, duplicate execution pipelines, separate export code (CSV, JSON, Markdown), and independent history management. Maintaining three vertical evaluation stacks was redundant and inflated the maintenance surface.

## Options Considered (where evidenced)

- **Maintain Separate Specialized Systems:** Keep Benchmarks, Compare Models, and RAG Evaluation isolated. Rejected in contemporary review documentation because all three tools execute the same fundamental workflow: run a scenario, record timing and token metrics, score outputs, and report comparative results.
- **Unified Engine with Domain-Specific Projections:** Build a single underlying `EvaluationEngine` and storage schema (`evaluation.db`), while presenting specialized UI views tailored to each domain.

## Decision

1. **Shared Engine and Storage:** Create a unified evaluation engine backed by `evaluation.db` and managed via `SqliteMigrationRunner`.
2. **Unified EvaluationRun Model:** Represent all evaluation outcomes using a common `EvaluationRun` data structure containing run metadata, model parameters, scenario definitions, raw measurements, and calculated scores.
3. **Domain Projections:** Implement three domain-specific projections over the shared engine:
   - **Benchmarks View:** Focuses on throughput (tokens/sec), first-token latency, and benchmark suite leaderboards.
   - **Compare Models View:** Focuses on side-by-side qualitative comparisons and differential latency.
   - **RAG Evaluation View:** Focuses on retrieval hit rates, citation correctness, and answer faithfulness.
4. **Phased Consolidation:** Migrate the subsystems sequentially:
   - Step 1: Establish shared models and schema.
   - Step 2: Move Compare Models to the engine.
   - Step 3: Move RAG eval harness to the engine.
   - Step 4: Retire duplicate databases and obsolete schemas.
5. **Run Retention Limit:** Cap stored evaluation history to the 200 most recent runs per scenario suite to bound database file growth.

## Rationale

- Consolidating three execution engines into one eliminates significant duplicate code in storage, calculation, and export.
- Common metric improvements (such as high-resolution timer measurements or GPU resource tracking) immediately benefit all evaluation tools.

## Consequences

- Legacy evaluation records from pre-R1 alpha databases were consolidated into the new schema.
- UI view models must project the general `EvaluationRun` structure into domain-specific view items.

## Evidence

- **Documented:** The Evaluation System design note documents folding Benchmarks, Compare Models, and RAG evaluation into one engine with three projections.
- **Documented:** Phased implementation commits introduced shared evaluation models, migrated Compare Models and RAG evals, and retired duplicate storage.

## Related ADRs

- **Preceded by:** ADR-0000 (Founding Architecture), ADR-0006 (SQLite Migration Strategy).
- **Related to:** ADR-0007 (Provider Capability Model).
