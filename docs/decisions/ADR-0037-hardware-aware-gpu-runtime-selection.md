# ADR-0037: Hardware-Aware GPU Runtime Selection and Single-Tenant Context Allocation

- **Status**: Accepted
- **Decision Date**: 2026-07-18
- **Recorded Date**: 2026-11-02 (retrospective reconstruction)

## Context and Problem

Field performance logs revealed severe latency during normal chat interactions: multi-turn prompts with attached files took minutes to respond, evaluating prompts at 50 tokens/second on CPU despite high-end GPUs being available. Investigation identified two systemic architectural flaws in process launch configuration:

1. **Hardcoded CPU Runtimes**: `LlamaServerSetupService` downloaded only the CPU build (`-bin-win-cpu-x64.zip`) on Windows and defaulted GPU offload layers to 0, running models exclusively on system RAM and CPU threads.
2. **Multi-Slot Context Contention**: `ServerProcessManager` omitted the `--parallel` flag. The upstream inference server defaulted to 4 parallel request slots, which divided the user's configured context window into four equal slices (e.g. 16,384 total context became 4,096 per slot). On a single-user workstation, consecutive user messages landed on cold slots, wiping the prompt cache and forcing full prompt re-evaluation on every turn.

## Options Considered

1. *Manual binary and argument selection*: Require the user to manually select runtime variants (CPU/CUDA/Vulkan) and manually supply command-line flags. Rejected because ordinary desktop users cannot be expected to know CUDA toolkit versions or internal server slot mechanics.
2. *Always-on CUDA assumption*: Default all Windows installs to NVIDIA CUDA builds. Rejected because AMD Radeon and Intel Arc users would experience immediate startup crashes due to missing CUDA drivers.
3. *Deterministic hardware-aware variant resolution and single-tenant defaults*: Inspect detected GPU hardware to automatically resolve appropriate binaries (NVIDIA to CUDA, AMD/Intel to Vulkan, fallback to CPU), install companion runtime archives, and configure single-tenant workstation flags (`--parallel 1`, `--cache-reuse 256`, explicit `cache_prompt`).

## Decision

The project established hardware-driven runtime resolution and single-user serving defaults in `Hermaeus.Services`:

1. **Automated Runtime Variant Resolution (`LlamaRuntimeVariant`)**:
   - Added `LlamaRuntimeVariant` setting (`Auto`, `Cuda`, `Vulkan`, `Cpu`), defaulting to `Auto`.
   - `Auto` inspects the system hardware snapshot:
     - NVIDIA GPUs resolve to `Cuda` (downloading the matching CUDA runtime archive and `cudart` companion libraries).
     - AMD or Intel discrete GPUs resolve to `Vulkan`.
     - Systems without dedicated GPUs or probe data resolve to `Cpu`.
   - Explicit user selection overrides `Auto`.
2. **Post-Install Verification**:
   - Executes `llama-server --version` immediately after extraction. If the binary fails to run (such as an outdated graphics driver or missing DLL), the installer rolls back safely and reports the failure.
3. **Single-Tenant Workstation Serving Defaults**:
   - Configured `ServerConfig.Slots` to default to `1`, emitting `--parallel 1` in launch arguments.
   - Allocates the full configured context size to the active user conversation, eliminating slot splitting.
4. **Explicit Prompt Cache Reuse**:
   - Emits `--cache-reuse 256` at server launch and explicitly includes `cache_prompt: true` in chat request bodies, ensuring that conversational turns reuse existing KV-cache state rather than reprocessing earlier turns.
5. **Prompt Evaluation Observability (`ChatStreamingPhase`)**:
   - Instrumented the chat streaming pipeline to distinguish prompt processing from generation, reporting evaluation progress (such as "Evaluating prompt (X/Y tokens)") to the user interface.

## Rationale

Hermaeus is a native desktop workstation, not a multi-tenant cloud server. Spreading context across 4 slots serves multi-user concurrency that does not exist in a local desktop app, while penalizing the single active user with quartered context limits and cold-cache stalls.

Resolving GPU builds automatically matches the user's physical hardware without manual setup friction, while runtime post-install checks prevent broken binaries from stranding users in silent failure loops.

## Consequences

### Positive
- Chat generation latency dropped dramatically on GPU-equipped machines, utilizing hardware acceleration out of the box.
- The entire configured context window is available to the user's active session without artificial slot partitioning.
- Prompt cache reuse eliminates redundant token processing on follow-up conversation turns.

### Negative / Trade-offs
- CUDA and Vulkan archives are significantly larger to download than CPU-only binaries.
- Managing multiple release asset variants requires robust asset pattern matching across upstream releases.

## Evidence

- Implemented and verified in release `v0.19.0-alpha`, delivering runtime variant selection and `--parallel 1` defaults.
- Unit tests in `LlamaRuntimeVariantTests` and `ServerLaunchArgumentTests` verified variant resolution across NVIDIA, AMD, and Intel hardware, and confirmed `--parallel 1` argument emission.

## Related ADRs

- ADR-0001: Shell-Free Process Supervision and Loopback Binding (process arguments)
- ADR-0034: Managed Child Process Lifetime Binding via OS Job Objects and Port Preflight (process supervision)
- ADR-0036: Flat Model Directory Organization and Hardware Fit Estimation (hardware inspection)
- ADR-0038: Analytical KV-Cache Memory Budgeting and Context Sizing (KV cache formalization)
