# ADR-0002: Native ONNX Runtime Cross-Encoder Reranker for Local RAG

- **Status:** Accepted
- **Decision Date:** 2026-05-11
- **Recorded Date:** 2026-11-02 (retrospective)

## Context and Problem

Hermaeus includes a local Retrieval-Augmented Generation (RAG) subsystem. At inception, retrieval relied on a hybrid combination of sparse keyword matching (BM25) and dense vector embeddings scored via cosine distance.

While hybrid retrieval is computationally light, top-k candidate chunks frequently include false positives where keyword overlap or generic semantic similarity does not reflect true relevance to the query. In modern RAG pipelines, cross-encoder reranking models jointly evaluate the query and document text to produce significantly higher retrieval precision.

However, most open-source cross-encoder models are distributed for Python environments (using Hugging Face `transformers` or PyTorch). Spawning Python subprocesses for query-time reranking introduces substantial latency, process management fragility, and heavy runtime dependencies that conflict with the goal of a clean, native desktop application.

## Options Considered (where evidenced)

- **External Python Service:** Delegate reranking to a local Python daemon or script. Inferred rejection: introduces system Python dependencies, environment isolation challenges, and inter-process communication serialization overhead during interactive chat queries.
- **In-Process ONNX Inference:** Export cross-encoder models to the standard Open Neural Network Exchange (ONNX) format and execute inference in-process using the official Microsoft .NET bindings for ONNX Runtime.

## Decision

1. **In-Process Native Inference:** Adopt `Microsoft.ML.OnnxRuntime` and `System.Numerics.Tensors` in `Aether.Rag` for native cross-encoder reranker execution.
2. **Architectural Containment:** Strictly isolate ONNX Runtime dependencies and types within the `Aether.Rag` project. Domain models in `Aether.Core` and view models in `Aether.ViewModels` must interact only with high-level score abstractions (`ScoredChunk`), with zero exposure to ONNX `InferenceSession` or tensor types.
3. **Optional Execution:** Make cross-encoder reranking an optional enhancement in settings. If an ONNX reranker model is not configured or fails to load, the retrieval pipeline seamlessly falls back to pure BM25 and embedding similarity ranking.

## Rationale

- Running ONNX Runtime in-process eliminates subprocess overhead and avoids external Python runtime requirements.
- Isolating ONNX dependencies inside `Aether.Rag` prevents native library coupling from spreading across the codebase.

## Consequences

- Distributing ONNX Runtime adds native binaries (`onnxruntime.dll` / `libonnxruntime.so`) to the application package.
- Tokenization and tensor preparation for the cross-encoder must be implemented in-process in C#.

## Evidence

- **Documented:** The RAG subsystem implementation introduced `OnnxCrossEncoderReranker` and packaged ONNX Runtime native assemblies within the RAG project.
- **Documented:** Codebase architecture guidelines record ONNX Runtime containment as an architectural invariant.

## Related ADRs

- **Preceded by:** ADR-0000 (Founding Architecture and Platform Selection).
- **Related to:** ADR-0012 (Architectural Layering Enforcement, which formalized the test guarding ONNX containment).
