# ADR-0050: Asynchronous Non-Blocking Startup and Speculative Decoding Architecture

- **Status**: Accepted
- **Decision Date**: 2026-07-31
- **Recorded Date**: 2026-11-02 (retrospective reconstruction)

## Context and Problem

As Hermaeus accumulated capabilities (hardware inspection, model catalogs, RAG caches, voice providers, and managed servers), initial application startup suffered from synchronous blocking initialization. The main window blocked rendering while waiting for hardware probes, SQLite migrations, and background server health checks. If an inference server was slow to respond or a data root was located on a network drive, the user experienced a frozen splash screen or blank window for seconds.

Furthermore, running modern 8B to 14B models on local hardware produced generation speeds between 10 and 20 tokens per second. Local runtimes support speculative decoding (drafting tokens with a small 1B/3B model and verifying them in parallel with the target model), but Hermaeus lacked configuration contracts, runtime validation, or empirical verification to leverage speculative decoding safely.

## Options Considered

1. *Synchronous preflight with progress splash screen*: Display a blocking modal splash screen while all subsystems initialize. Rejected because users expect instant desktop responsiveness, and background server startup should never block offline conversation reading or task review.
2. *Always-on background daemon*: Run a background Windows service or systemd daemon to keep runtimes hot. Rejected because background daemons consume system RAM and GPU resources continuously when the user is not actively using the application.
3. *Decoupled asynchronous initialization pipeline with speculative drafting configuration*: Initialize the desktop shell and render UI immediately. Fire hardware probes, model catalog scanning, and server health checks as non-blocking asynchronous background tasks. Add first-class speculative decoding configuration (`--draft-model`, `--draft-max`) with empirical speed verification.

## Decision

The project established an asynchronous startup pipeline and speculative decoding infrastructure in `Hermaeus.Desktop` and `Hermaeus.Services`:

1. **Decoupled Asynchronous Application Startup**:
   - `App.axaml.cs` completes framework initialization and renders the main window immediately with zero blocking I/O on the UI thread.
   - Subsystem initialization (hardware probing, GGUF catalog enumeration, and server health checks) runs as an orchestrated background pipeline (`MainWindowViewModel.InitializeAsync`).
   - UI views display clean loading skeletons and reactive status badges that transition seamlessly as background probes complete.
2. **Speculative Decoding Architecture**:
   - Extended `ServerConfig` with `DraftModelPath` and `DraftMaxTokens`.
   - `ServerProcessManager` passes `--draft-model` and `--draft-max` to `llama-server` when a draft model is configured.
   - Provides companion draft model discovery (automatically detecting matching 1B or 3B quantized variants of the primary target model).
3. **Empirical Speed Verification**:
   - Integrated with `BenchmarkService` ("Speed Check") to measure actual tokens per second with drafting enabled versus disabled, ensuring users only keep speculative decoding active when it empirically improves generation throughput on their hardware.

## Rationale

A native desktop application must feel instantaneous. Allowing the UI to appear immediately while services initialize in the background provides an agile, professional user experience.

Speculative decoding can significantly accelerate generation on local hardware, but memory overhead and draft acceptance rates vary widely depending on model compatibility. Providing automated companion discovery and empirical speed verification ensures that drafting delivers genuine performance gains rather than silent memory bloat.

## Consequences

### Positive
- Desktop application launches and displays the main window instantly without freezing.
- Speculative drafting can accelerate local token generation without altering the target model's output quality.
- Users can empirically verify drafting speedups before saving configurations.

### Negative / Trade-offs
- Speculative decoding requires loading two models into memory simultaneously (target model and draft model), increasing VRAM consumption.
- Asynchronous UI initialization requires view models to handle transient uninitialized states gracefully.

## Evidence

- Implemented and verified in release `v0.34.0-alpha`, delivering non-blocking startup and speculative decoding.
- Unit tests in `ServerLaunchArgumentTests` verified draft model flag emission, and benchmarks validated non-blocking startup execution times.

## Related ADRs

- ADR-0001: Shell-Free Process Supervision and Loopback Binding (process arguments)
- ADR-0011: Unified Evaluation Store and Benchmark Framework (speed check benchmarks)
- ADR-0037: Hardware-Aware GPU Runtime Selection and Single-Tenant Context Allocation (server defaults)
- ADR-0039: Analytical KV-Cache Memory Budgeting and Context Sizing (VRAM allocation)
