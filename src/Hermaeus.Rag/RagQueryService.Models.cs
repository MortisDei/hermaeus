using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Hermaeus.Rag.Embeddings;
using Hermaeus.Rag.Models;
using Hermaeus.Rag.Retrieval;
using Hermaeus.Rag.Storage;

namespace Hermaeus.Rag;

public record RagQueryOptions(
    int    TopK            = 5,
    bool   UseParentChild  = false,
    bool   StreamAnswer    = true,
    string ModelId         = "",
    RagGroundingMode GroundingMode = RagGroundingMode.TokenOverlap,
    int    ContextTokenBudget = 3200,
    int    MaxContextChunks   = 8,
    int    MaxChunksPerSource = 2,
    // r10 02-rag-quality.md 2.2: this is now a cosine-score floor for the
    // refusal preflight (retrieval strength), not a token-overlap ratio.
    float  RefusalThreshold   = 0.35f);

public sealed record RagRetrievalResult(
    string Question,
    string ExpandedQuery,
    List<string> QueryVariants,
    string PlannerNotes,
    List<ScoredChunk> SemanticCandidates,
    List<ScoredChunk> Bm25Candidates,
    List<ScoredChunk> Selected,
    long LatencyMs,
    RagDatasetConfig? DatasetConfig);

/// <summary>
/// r27 2.7: the scan-index state of one dataset, so the RAG panel can show the
/// cache ceiling as a fact rather than the user discovering it as a slow query.
/// </summary>
public sealed record RagScanIndexInfo(
    string DatasetId,
    bool Cached,
    long IndexBytes,
    int ChunkCount,
    long BudgetBytes);

internal sealed record QueryPlan(string PrimaryQuery, List<string> QueryVariants, string PlannerNotes);

internal sealed record AliasExpansionPlan(string ExpandedQuery, List<string> AliasTerms, string Notes);

public sealed record RagContextPack(string Text, string Summary, IReadOnlyList<RagContextPackedChunk> PackedChunks);

public sealed record RagContextPackedChunk(RagChunk Chunk, string Content, bool Truncated);
