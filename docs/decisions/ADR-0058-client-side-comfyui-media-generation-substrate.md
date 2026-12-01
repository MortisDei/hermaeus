# ADR-0058: Client-Side ComfyUI and OpenAI-Compatible Media Generation Substrate

- Status: Accepted
- Decision Date: 2026-10-17
- Recorded Date: 2026-11-02

## Context and Problem Statement

Hermaeus workstation users require media generation capabilities (text-to-image, speech-to-audio synthesis, and text-to-video generation) integrated into their local workflow alongside existing text chat, local RAG retrieval, and voice capabilities.

Modern generative media models (such as Flux, Stable Diffusion, Wan, and ACE-Step) impose extreme resource demands on host memory and GPUs (often requiring 6 GiB to 16+ GiB of VRAM and specialized PyTorch or C++ runtime pipelines). Hermaeus targets consumer desktop hardware (including 6 GiB and 8 GiB GPU configurations) where simultaneous allocation of LLM context, embedding models, ONNX speech synthesizers, and diffusion models risks immediate out-of-memory crashes. Furthermore, the local diffusion ecosystem moves rapidly with evolving model architectures, custom nodes, LoRA adapters, and scheduler algorithms.

Hermaeus needed an architectural strategy for media generation that provides access to advanced image, audio, and video models without ballooning workstation dependencies, destabilizing memory budgets, or introducing unmaintainable native Python/C++ pipeline wrappers.

## Options Considered

- Bundle First-Party Managed Native Diffusion Engine: Integrate an embedded C++ inference worker (such as a pinned build of `stable-diffusion.cpp` using Vulkan/CUDA) managed directly by the Hermaeus runtime process supervisor. Evaluated and explicitly deferred by the maintainer. While offering a self-contained installation, it introduced massive native packaging overhead, high driver maintenance, rigid model architecture limitations (such as baseline SD 1.5 inability to support modern distilled diffusion architectures), and severe resource competition with the LLM server.
- Embed a Controlled Python/Diffusers Worker: Bundle an embedded Python virtual environment with PyTorch and Hugging Face Diffusers. Rejected due to enormous disk footprint (several gigabytes), fragile cross-platform Python environment distribution, non-trivial CUDA/ROCm library conflicts, and security concerns surrounding Python script execution and model pickle deserialization.
- Implement Pure External Client Substrate (ComfyUI and OpenAI-Compatible): Operate strictly as an HTTP client connecting to user-managed external or local media generation servers, specifically supporting ComfyUI API workflows and OpenAI-compatible media generation endpoints. Selected.

## Decision

Hermaeus established a client-side media generation architecture operating via standard HTTP API boundaries, governed by the following principles:

1. **Service Boundary in Core:**
   - Introduced `IMediaGenerationService`, `MediaGenerationRequest`, `GeneratedMedia`, and `MediaGenerationResult` in `Hermaeus.Core`.
   - Generative media operations are modeled as discrete, asynchronous jobs rather than streaming chat tokens. persistant chat and LLM contracts remain unpolluted by media-specific schemas.
2. **ComfyUI API Integration:**
   - Supports direct submission of trusted ComfyUI API prompt workflows.
   - Workflows are defined by the user as standard JSON templates containing exact `{{prompt}}` string placeholders, leaving model selection, sampling parameters, and node configurations under user control in ComfyUI.
   - Connects to ComfyUI server endpoints, polls task execution history, and retrieves resulting image, audio, or video buffers.
   - Strictly refuses to manage, install, or execute ComfyUI custom nodes, Python extensions, or server launch commands.
3. **OpenAI-Compatible Media Endpoints:**
   - Provides client adapters for standard OpenAI-compatible image generations (`/v1/images/generations`), audio completions, and asynchronous video generation endpoints.
4. **Client-Side Safety, Resource Bounds, and Containment:**
   - Endpoints are restricted to configured HTTP/HTTPS origins without embedded credentials. Automatic HTTP redirects and speculative cross-origin fetches are disabled.
   - Client response budgets enforce strict upper bounds: at most 8 files and 128 MiB combined payload per generation operation.
   - Cancellation cleanly aborts HTTP polling and discards pending buffers, without falsely claiming remote server job cancellation.
   - Results are held in session memory only; persisting generated media requires explicit user export through atomic file replacement.
   - Decoded images in the native desktop UI are clamped to maximum preview dimensions and memory-managed via explicit bitmap disposal.

## Rationale

- Separation of Resource Domains: Offloading heavy diffusion pipelines to an external process (or dedicated machine) prevents generative media tasks from starving the primary LLM or Avalonia UI thread of VRAM and system memory.
- Community and Model Agility: ComfyUI is the primary community standard for local generative workflows. Supporting ComfyUI API workflows allows users to immediately leverage state-of-the-art models (such as Flux, SDXL, and Wan) without requiring Hermaeus code changes or engine updates.
- Security Invariants: Treating media generation servers as untrusted external network endpoints eliminates the risk of executing arbitrary Python code or deserializing unsafe model weights within the Hermaeus security perimeter.
- Zero New Dependencies: Implemented using standard .NET 10 `HttpClient`, `System.Text.Json`, and existing Avalonia image rendering controls, adding zero third-party NuGet dependencies or native runtime binaries to Hermaeus.

## Consequences

- Lightweight Footprint: Hermaeus adds full generative image, audio, and video capabilities with zero increase in binary size, native runtime dependencies, or background memory idle usage.
- User Prerequisite: Users who desire local generation must independently run ComfyUI or an OpenAI-compatible server. Hermaeus does not provide a zero-configuration "one-click" local diffusion install.
- Session Isolation: Generated media items do not pollute conversation databases or SQLite storage; they remain ephemeral until explicitly exported by the user.
- First-party native inference remains deferred unless compelling user requirements emerge that external API providers cannot satisfy.

## Evidence

- Documented in the Round 34 media generation plan and local image inference decision record.
- Implemented in `Hermaeus.Services` via `MediaGenerationService` and `MediaFileService`, and exposed in `Hermaeus.ViewModels` via `MediaGenerationViewModel`.
- Validated through test suites covering ComfyUI workflow template substitution, OpenAI image/audio/video responses, payload truncation bounds, cross-origin redirection refusal, cancellation semantics, and atomic export.

## Related ADRs

- ADR-0000: Founding Architecture and Local-First Workstation Invariants
- ADR-0001: Process Supervision and Shell-Free Invocation
- ADR-0008: External LLM Integration and Provider Abstraction
- ADR-0043: Multi-Provider Speech Synthesis Engine
