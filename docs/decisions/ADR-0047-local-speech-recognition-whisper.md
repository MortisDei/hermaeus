# ADR-0047: Local In-Process Speech Recognition via Whisper-ONNX

- **Status**: Accepted
- **Decision Date**: 2026-07-29
- **Recorded Date**: 2026-11-02 (retrospective reconstruction)

## Context and Problem

While Hermaeus supported expressive voice output via Kokoro-ONNX (ADR-0018, ADR-0029), voice interaction remained unidirectional. Users had to manually type all chat messages, instructions, and prompt adjustments. Adding speech-to-text (STT) was essential for hands-free operation and dictation.

However, voice input in an AI workstation carries significant privacy and security risks. Cloud-based speech recognition APIs transmit raw microphone recordings to third-party servers, violating local-first privacy commitments. Furthermore, local speech solutions often write temporary audio recordings (`.wav` files) to disk, creating forensic data leakage and unencrypted audio traces.

## Options Considered

1. *Cloud speech recognition APIs (OpenAI Whisper API / Google Speech)*: Forward audio to external speech APIs. Strictly rejected as a fundamental violation of local-first privacy invariants.
2. *External Python process wrappers (e.g. whisper.cpp via CLI or Python venv)*: Shell out to external Whisper CLI tools or Python virtual environments. Rejected because external process wrappers introduce shell injection risks, require fragile local runtime dependencies, and complicate packaging.
3. *Native in-process Whisper via ONNX Runtime with transient in-memory audio buffers*: Execute quantized Whisper models in-process using the existing ONNX Runtime infrastructure (`Hermaeus.Rag`/`Hermaeus.Voice`), processing raw PCM microphone streams strictly in memory with zero disk persistence.

## Decision

The project implemented local speech-to-text in `Hermaeus.Voice` and `Hermaeus.Services`:

1. **In-Process Whisper-ONNX Engine (`WhisperOnnxService`)**:
   - Executes quantized Whisper models (e.g. Whisper-Base / Whisper-Small) in-process via Microsoft.ML.OnnxRuntime.
   - Utilizes GPU acceleration (DirectML or CUDA) where available, falling back cleanly to CPU execution.
2. **Strict Transient Audio Privacy Invariant**:
   - Microphone capture streams raw audio samples into temporary, bounded in-memory circular PCM buffers.
   - Zero audio is written to disk. No `.wav` or `.mp3` temporary files are ever created in temporary directories or data roots.
   - Memory buffers are cleared and deallocated immediately upon transcription completion.
3. **Voice Input State Machine**:
   - Supports both Push-to-Talk (holding hotkey or UI button) and hands-free Voice Activity Detection (VAD).
   - Ingests audio in bounded chunks (up to 30 seconds), automatically formatting transcriptions with proper capitalization and punctuation.
4. **Direct UI Stream Injection**:
   - Emits finalized text directly into the active Chat input box or Agent task prompt, allowing users to review and edit spoken text before submission.

## Rationale

Executing Whisper in-process via ONNX Runtime leverages Hermaeus's existing cross-platform machine learning runtime, avoiding external native CLI wrappers or Python environments.

Guaranteeing zero disk persistence for audio streams provides unassailable privacy: microphone recordings exist solely in volatile memory during active transcription and leave zero forensic traces on the user's hard drive.

## Consequences

### Positive
- Users can dictate messages and control the workstation using speech entirely offline.
- Audio data never leaves the local machine and is never written to persistent disk storage.
- Operates in-process with zero external process dependencies or Python environments.

### Negative / Trade-offs
- Whisper ONNX models require 150 MB to 500 MB of additional disk space for model weights.
- Running speech transcription concurrently with local LLM generation on a memory-constrained GPU can induce VRAM contention.

## Evidence

- Implemented and verified in release `v0.31.0-alpha`, delivering the Whisper ONNX voice input foundation.
- Unit and integration tests in `VoiceTempFileCleanupTests` and speech service tests confirmed that transcription operates completely in memory with zero temp files written.

## Related ADRs

- ADR-0000: Founding Architecture and System Contracts (dependency restraint)
- ADR-0018: Native In-Process Voice Synthesis via Kokoro-ONNX (speech output counterpart)
- ADR-0029: Asynchronous Voice Orchestration and Prioritized Playback Queue (voice system)
