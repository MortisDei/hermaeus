# ADR-0018: Native In-Process Voice Architecture with Kokoro-ONNX

- **Status:** Accepted
- **Decision Date:** 2026-07-06
- **Recorded Date:** 2026-11-02 (retrospective)

## Context and Problem

Hermaeus introduced text-to-speech (TTS) voice readback to support accessible and hands-free interaction. In early versions, the application supported four distinct voice backends:
1. Kokoro (Python subprocess)
2. F5-TTS (Python subprocess)
3. XTTS v2 (Python subprocess with PyTorch, CUDA, and torchaudio)
4. OpenAI Voice (remote HTTP API)

Supporting three local Python engines created severe operational liabilities:
- Each engine required its own Python virtual environment, resulting in gigabytes of duplicate dependencies and conflicting Python minor version constraints (XTTS required Python 3.11, while Kokoro required Python 3.12).
- The application had to maintain complex venv repair logic, pip wheel compilations, and script runners, effectively managing an entire shadow Python distribution inside the desktop app.
- Spawning external Python processes for audio synthesis incurred substantial process startup overhead, interpreter initialization delay, and fragile inter-process process lifecycle handling.

## Options Considered (where evidenced)

- **Maintain Shadow Python Distribution:** Continue supporting multi-provider Python virtual environments. Rejected in contemporary feature audit as the highest maintenance-cost-per-user area in the application.
- **Converge on In-Process ONNX TTS (Kokoro-ONNX):** Port the lightweight Kokoro model (82M parameters) to ONNX Runtime, running inference natively in-process within C#, while retaining OpenAI-compatible remote endpoints and marking Python providers as legacy/advanced.

## Decision

1. **Native In-Process Inference:** Adopt native `Kokoro-ONNX` as the primary local voice provider, executing speech synthesis directly in-process using `Microsoft.ML.OnnxRuntime`.
2. **Default Voice Selection:** Make native Kokoro the default voice provider in `AppSettings`.
3. **Deprecate Fragile Python Providers:** Relegate complex Python voice runners (XTTS v2 and F5-TTS) to an "Advanced / Unsupported" category in the UI, removing them from standard onboarding and setup wizard paths.
4. **Retain Remote OpenAI Voice:** Continue supporting remote OpenAI-compatible voice endpoints for users who choose cloud-based speech synthesis.
5. **Clean Process Lifecycle:** Ensure any remaining legacy background child processes are terminated immediately upon application shutdown.

## Rationale

- In-process ONNX inference completely eliminates the requirement for system Python, virtual environments, and pip packages for local voice playback.
- Eliminating Python subprocess spawning removes interpreter startup and PyTorch runtime initialization overhead on each synthesis request.
- Greatly simplifies the desktop packaging and installer footprint.

## Consequences

- Advanced voice cloning workflows supported by heavy models like XTTS are deprioritized in favor of lightweight, reliable text readback.
- The application must manage ONNX voice model weights, speaker embedding tensors, and phoneme dictionary files in its local assets directory.
- While process startup overhead is eliminated, overall synthesis duration remains dependent on host CPU/GPU capabilities, threading, and input text length.

## Evidence

- **Documented:** Dependency review and feature audit records document the high maintenance burden of the Python voice stack and establish the plan to converge on Kokoro-ONNX as the default.
- **Documented:** Roadmap records document "Voice convergence completes", and contemporary implementation added native Kokoro-ONNX synthesis and designated it as the default provider.

## Related ADRs

- **Preceded by:** ADR-0000 (Founding Architecture), ADR-0002 (Native ONNX Reranker).
- **Related to:** ADR-0007 (Provider Capability Model), ADR-0013 (Syntax Highlighting Dependency Retention).
