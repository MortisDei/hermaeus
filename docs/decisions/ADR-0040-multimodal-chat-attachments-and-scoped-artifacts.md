# ADR-0040: Multimodal Chat Attachments and Scoped Conversation Artifacts

- **Status**: Accepted
- **Decision Date**: 2026-07-22
- **Recorded Date**: 2026-11-02 (retrospective reconstruction)

## Context and Problem

While Hermaeus supported rich text chat and agent-based file edits, the primary chat interface was restricted to plain text entry. Users could not attach documents (such as `.pdf` or `.docx` specifications) or images to chat turns, limiting the application's utility for document analysis and visual reasoning.

Furthermore, when chat models generated structured deliverables (such as reports, configuration files, or diagrams), there was no safe, standardized way for the assistant to write these outputs to disk for the user. Letting chat models write directly to arbitrary user directories would violate path security policies, while confining outputs to chat message markdown bubbles forced users to manually copy and paste code blocks into external editors.

## Options Considered

1. *Third-party document parsing dependencies*: Add heavy document parsing NuGet packages (e.g. DocumentFormat.OpenXml, PDFsharp, Tesseract). Rejected to preserve Hermaeus's strict dependency minimization invariant.
2. *System-wide downloads folder output*: Allow chat to write generated files directly into the user's OS Downloads or Temp directory. Rejected because dumping uncontained files creates clutter, risks overwriting existing user files, and lacks per-conversation isolation.
3. *In-house lightweight document extraction with scoped conversation artifact directories*: Implement lightweight, dependency-free text extractors for Word documents (`DocxTextExtractor` using standard zip decompression and XML reading) and PDFs, wire vision content parts to vision-capable local and OpenAI runtimes, and establish an isolated per-conversation artifacts folder (`conversations/<id>/artifacts/`).

## Decision

The project implemented multimodal attachment ingestion and scoped artifact output storage in `Hermaeus.Core` and `Hermaeus.Services`:

1. **Multimodal Attachment Pipeline (`ChatContextAttachment`)**:
   - Supports document attachments (`.docx`, `.pdf`, `.txt`, `.md`) and image files (`.png`, `.jpg`, `.jpeg`, `.webp`).
   - Implemented an internal `DocxTextExtractor` that reads OpenXML document packages using BCL `System.IO.Compression.ZipArchive` and XML readers, extracting plain text without third-party dependencies.
   - Text documents are extracted and injected into the prompt context pack with bounding provenance markers.
2. **Vision Gating and Content Parts**:
   - Models with vision capabilities (OpenAI vision endpoints or llama.cpp servers launched with multimodal projector `mmproj` companion files) receive images formatted as base64 data URI content parts.
   - Models lacking vision capabilities gate image attachments with clear explanatory warnings rather than crashing or sending raw binary data.
3. **Scoped Conversation Artifacts Directory (`ChatArtifactService`)**:
   - Each conversation provisions a dedicated, contained artifact directory at `<data-root>/conversations/<id>/artifacts/`.
   - Chat assistants can save generated files directly into this directory using atomic writes.
   - The UI presents an artifacts drawer allowing users to open, reveal in OS file manager, or copy generated files cleanly.

## Rationale

Implementing document text extraction using BCL zip and XML utilities honors Hermaeus's dependency minimization policy while providing immediate document question-answering capabilities.

Scoping artifacts to a per-conversation directory provides a safe, contained output sink for generated code and reports. Users gain convenient access to generated files without exposing their root filesystem to unauthorized writes.

## Consequences

### Positive
- Users can attach Word documents, PDFs, and images directly into chat conversations.
- Chat models can generate and hand back complete files into a dedicated artifacts drawer.
- Zero new NuGet package dependencies added for document handling.

### Negative / Trade-offs
- In-house `.docx` extraction extracts plain body text and omits complex table styling or embedded macros.
- Vision support depends on the underlying model runtime providing vision projectors (`mmproj`).

## Evidence

- Implemented and verified in release `v0.24.0-alpha`, delivering `DocxTextExtractor`, `ChatArtifactService`, and vision content parts.
- Unit tests in `DocxTextExtractorTests`, `ChatArtifactServiceTests`, and `ChatVisionGateTests` verified text extraction, artifact sandboxing, and vision model compatibility.

## Related ADRs

- ADR-0000: Founding Architecture and System Contracts (dependency restraint)
- ADR-0005: Atomic State Persistence and Corruption Recovery (atomic file writing)
- ADR-0037: Hardware-Aware GPU Runtime Selection and Single-Tenant Context Allocation (multimodal projector support)
