# ADR-0000: Founding Architecture and Platform Selection

- **Status:** Accepted
- **Decision Date:** 2026-05-10
- **Recorded Date:** 2026-11-02 (retrospective)

## Context and Problem

At project inception (originally named Aether, later renamed Hermaeus), the goal was to build a desktop chat client and management interface for local large language models (via `llama.cpp` / `llama-server`) and OpenAI-compatible remote APIs.

The system required:
1. Native desktop integration on both Linux (Wayland and X11) and Windows, following system dark and light themes automatically.
2. Low resource overhead, avoiding the multi-process and memory footprint of embedded browser engines, so host RAM and GPU resources remain available for local model inference.
3. Real-time streaming token output with structured conversation management and local persistence.
4. An initial architectural boundary separating domain contracts, service implementations, view presentation, and desktop hosting.

## Options Considered (where evidenced)

- **Native Avalonia UI vs Embedded Browser / WebView:** The contemporary repository documentation explicitly rejected browser shells in favor of a native renderer ("Markdig parser, no WebView"). Web-based wrappers (such as Electron or embedded Chromium WebViews) were avoided to prevent high idle memory consumption and process proliferation.
- **Cross-Platform .NET Desktop Frameworks:** Target requirements specified Linux (Wayland/X11) and Windows. Contemporary Windows-only frameworks (WPF) or frameworks lacking Linux desktop support (MAUI) could not satisfy the cross-platform desktop target.
- *Note on unevidenced alternatives:* Broader technology options (such as Rust/Slint/Tauri or Python/PyQt) were not documented as considered in contemporary repository records; their exclusion is an inferred consequence of choosing the C#/.NET ecosystem rather than a documented evaluation.

## Decision

1. **Runtime and Language:** Standardize on C# and .NET 10 across all projects, using nullable reference types and modern async streams (`IAsyncEnumerable<string>`).
2. **UI Framework:** Use Avalonia UI (v11.2.1) with Fluent theme, utilizing `UsePlatformDetect()` for transparent Wayland, X11, and Windows support.
3. **Presentation Pattern and Layering:** Adopt Model-View-ViewModel (MVVM) using `CommunityToolkit.Mvvm`:
   - `Aether.Core`: Domain models and service contracts.
   - `Aether.Services`: Concrete implementations of local process supervision, storage, and external API clients.
   - `Aether.ViewModels`: UI-independent presentation state and commands.
   - `Aether.Desktop`: Avalonia views, custom controls, styles, and application entry point with `Microsoft.Extensions.DependencyInjection`.
   - `Aether.Rag`: Initial retrieval-augmented generation pipeline (chunking, BM25 scoring, SQLite storage).
4. **Native Markdown Rendering:** Render chat responses directly through Avalonia UI controls using the Markdig parser, avoiding WebViews.
5. **Local Child Process Supervision:** Supervise local `llama-server` instances as child processes using `ServerProcessManager`, polling loopback (`127.0.0.1:8080/health`) until ready and piping stdout/stderr into an in-memory ring buffer.
6. **Local Conversation Storage:** Persist conversations locally in SQLite via `Microsoft.Data.Sqlite`.
7. **Dependency Restraint:** Restrict external dependencies to foundational platform libraries (`Avalonia`, `CommunityToolkit.Mvvm`, `Microsoft.Data.Sqlite`, `Markdig`, `System.Numerics.Tensors`, `Microsoft.Extensions.DependencyInjection`).

## Rationale

- **Memory Efficiency:** A native Avalonia desktop UI avoids the multi-process overhead and high base memory consumption of Chromium-based shells, keeping host memory free for model weights.
- **Cross-Platform Parity:** Avalonia provides native rendering on Linux Wayland/X11 and Windows without maintaining distinct platform presentation forks.
- **Layering Cleanliness:** Separating ViewModels from views enables automated testing of presentation logic without UI framework dependencies.

## Consequences

- Direct dependency on the Avalonia ecosystem for desktop UI controls and lifetime handling.
- Rich text rendering requires developing bespoke Avalonia controls (`MarkdownViewer`) over Markdig tokens rather than using off-the-shelf HTML renderers.
- Initial project layering contained early coupling that required later refactoring (for example, `Aether.Core` temporarily included a reference to `CommunityToolkit.Mvvm`, and process arguments initially used string formatting rather than argument lists).

## Evidence

- **Documented:** Initial repository structure, solution file, project configurations, and contemporary project README defining platform and architectural scope.
- **Documented:** Founding project README explicitly specifies "Avalonia UI + .NET 10", "Linux (Wayland/X11) and Windows", and "Markdig parser, no WebView".
- **Inferred:** Exclusion of WPF and MAUI based on documented requirement for simultaneous Linux and Windows support.

## Related ADRs

- **ADR-0001 (Shell-free process execution):** Replaced early string argument formatting with `ProcessStartInfo.ArgumentList`.
- **ADR-0002 (ONNX cross-encoder reranker):** Introduced in-process native ONNX inference for RAG.
- **ADR-0003 (Secret storage and redaction):** Extracted secrets from plaintext settings into OS credential stores.
- **ADR-0004 (Supervised agent architecture):** Established deterministic risk gates, read-first execution, and trace logs.
- **ADR-0005 (Atomic persistence):** Implemented safe atomic file replacement across all state stores.
- **ADR-0006 (SQLite migration strategy):** Formalized versioned, additive migrations and query indexes.
