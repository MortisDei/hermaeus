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

public sealed partial class RagQueryService
{
    /// <summary>
    /// Builds a trace chunk with the per-signal breakdown ("why did
    /// retrieval choose this chunk", r6 01-first-five-minutes.md 1.6):
    /// vector score from the semantic candidate list, keyword score from
    /// the BM25 candidate list (both null if this chunk id is not present
    /// there, e.g. a parent-upgraded chunk), and rerank score only when the
    /// final scored chunk's source is actually <see cref="ScoreSource.Reranker"/>
    /// (the reranker leaves the source untouched when it is disabled).
    /// </summary>
    private static RagTraceChunk ToTraceChunk(
        ScoredChunk scored,
        int rank,
        int outOf,
        IReadOnlyDictionary<string, ScoredChunk> semanticById,
        IReadOnlyDictionary<string, ScoredChunk> bm25ById,
        IReadOnlyCollection<string> queryTerms)
    {
        var id = scored.Chunk.Id;
        var key = ChunkKey(scored.Chunk);
        var (matchedTerm, matchedCount) = FindDominantMatchedTerm(scored.Chunk.Content, queryTerms);

        return new RagTraceChunk
        {
            Rank = rank,
            OutOfCount = outOf,
            ChunkId = id,
            Title = scored.Chunk.SourceTitle,
            File = scored.Chunk.SourceFile,
            Path = scored.Chunk.SourcePath,
            SourceId = scored.Chunk.SourceId,
            SourceRevisionId = scored.Chunk.SourceRevisionId,
            ContentHash = scored.Chunk.SourceHash,
            GenerationId = scored.Chunk.GenerationId,
            Score = scored.Score,
            Content = scored.Chunk.Content,
            VectorScore = semanticById.TryGetValue(key, out var sem) ? sem.Score : null,
            KeywordScore = bm25ById.TryGetValue(key, out var kw) ? kw.Score : null,
            RerankScore = scored.Source == ScoreSource.Reranker ? scored.Score : null,
            MatchedTerm = matchedTerm,
            MatchedTermCount = matchedCount
        };
    }

    private static string ChunkKey(RagChunk chunk) =>
        $"{chunk.DatasetId}\u001f{chunk.Id}";

    /// <summary>The query term that appears most often in the chunk, for the "term 'x' matched N times" summary phrase.</summary>
    private static (string Term, int Count) FindDominantMatchedTerm(string content, IReadOnlyCollection<string> queryTerms)
    {
        var bestTerm = string.Empty;
        var bestCount = 0;
        foreach (var term in queryTerms)
        {
            if (string.IsNullOrWhiteSpace(term) || term.Length < 2) continue;
            var count = CountOccurrences(content, term);
            if (count > bestCount)
            {
                bestCount = count;
                bestTerm = term;
            }
        }

        return (bestTerm, bestCount);
    }

    private static int CountOccurrences(string content, string term)
    {
        var count = 0;
        var index = 0;
        while ((index = content.IndexOf(term, index, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            count++;
            index += term.Length;
        }

        return count;
    }
}
