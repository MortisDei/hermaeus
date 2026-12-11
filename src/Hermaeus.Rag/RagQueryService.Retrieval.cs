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
    private async IAsyncEnumerable<RagStreamEvent> StreamQueryCoreAsync(
        IReadOnlyList<string> datasetIds,
        string question,
        RagQueryOptions? opts = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        opts ??= new RagQueryOptions();
        var operationId = OperationCorrelation.NewId();
        _logs?.Add(new RuntimeLogEntry(
            DateTime.UtcNow,
            RuntimeLogLevel.Info,
            RuntimeLogCategory.Rag,
            $"RAG query started; datasets={string.Join(',', datasetIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal))}, configured_model={(string.IsNullOrWhiteSpace(opts.ModelId) ? _settings.Settings.Llm.DefaultModel : opts.ModelId)}.",
            operationId));
        var totalSw = Stopwatch.StartNew();
        var retrievalSw = Stopwatch.StartNew();

        var retrieval = await RetrieveManyAsync(datasetIds, question, opts, ct, operationId);
        var traceDatasetId = string.Join(",", datasetIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal));
        var semantic = retrieval.SemanticCandidates;
        var bm25 = retrieval.Bm25Candidates;
        var fused = retrieval.Selected;
        var expandedQuery = retrieval.ExpandedQuery;
        retrievalSw.Stop();

        var semanticById = semantic.GroupBy(s => ChunkKey(s.Chunk)).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var bm25ById = bm25.GroupBy(s => ChunkKey(s.Chunk)).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var queryTerms = Bm25Scorer.Tokenize(retrieval.ExpandedQuery);

        // ── 8. Build context + prompt ────────────────────────────────────
        var contextPack = BuildContext(fused, opts);
        var context = contextPack.Text;
        _logs?.Add(new RuntimeLogEntry(
            DateTime.UtcNow,
            RuntimeLogLevel.Info,
            RuntimeLogCategory.Rag,
            $"RAG context prepared; datasets={datasetIds.Count}, semantic={semantic.Count}, keyword={bm25.Count}, merged={fused.Count}, packed={contextPack.PackedChunks.Count}, dropped={Math.Max(0, fused.Count - contextPack.PackedChunks.Count)}, retrieval_ms={retrievalSw.ElapsedMilliseconds}.",
            operationId));
        var prompt  = BuildPrompt(question, context, retrieval.DatasetConfig);
        var modelId = string.IsNullOrEmpty(opts.ModelId)
            ? _settings.Settings.Llm.DefaultModel
            : opts.ModelId;

        // Yield a structured event so consumers can bind sources without
        // parsing the answer stream themselves; computed before the refusal
        // check too so a refusal still shows the closest sources instead of
        // a bare sentence (r10 02-rag-quality.md 2.2).
        var sourceChunks = fused.Select((r, i) => ToTraceChunk(r, i + 1, fused.Count, semanticById, bm25ById, queryTerms)).ToList();

        var bestSemanticScore = semantic.Count > 0 ? semantic.Max(s => s.Score) : 0f;
        var bestBm25Score = bm25.Count > 0 ? bm25.Max(s => s.Score) : 0f;
        var shouldRefuse = WouldRefuse(bestSemanticScore, bestBm25Score, opts.RefusalThreshold);

        if (shouldRefuse)
        {
            yield return RagStreamEvent.ForSources(sourceChunks);

            var reason = sourceChunks.Count == 0
                ? "the dataset has no retrievable chunks"
                : $"the best semantic score ({bestSemanticScore:F3}) was below the {opts.RefusalThreshold:F3} confidence threshold and no keyword matched either";
            var refusal = sourceChunks.Count > 0
                ? $"I do not have enough grounded context to answer that reliably. The closest sources are shown above, but I did not trust them: {reason}."
                : "I do not have enough grounded context to answer that reliably.";
            yield return RagStreamEvent.ForToken(refusal);

            totalSw.Stop();
            var refusalTrace = new RagQueryTrace
            {
                OperationId = operationId,
                DatasetId = traceDatasetId,
                Question = question,
                ExpandedQuestion = expandedQuery,
                QueryVariants = retrieval.QueryVariants,
                PlannerNotes = retrieval.PlannerNotes,
                ModelId = modelId,
                RetrievalLatencyMs = retrievalSw.ElapsedMilliseconds,
                TotalLatencyMs = totalSw.ElapsedMilliseconds,
                GroundingMode = opts.GroundingMode,
                GroundingScore = bestSemanticScore,
                Refused = true,
                RefusalReason = reason,
                ContextTokenBudget = opts.ContextTokenBudget,
                ContextPackingSummary = contextPack.Summary,
                RetrievedChunks = semantic.Select((r, i) => ToTraceChunk(r, i + 1, semantic.Count, semanticById, bm25ById, queryTerms)).ToList(),
                SelectedContext = sourceChunks
            };
            await PersistTraceAsync(refusalTrace, ct);
            _logs?.Add(new RuntimeLogEntry(DateTime.UtcNow, RuntimeLogLevel.Info, RuntimeLogCategory.Rag,
                "RAG query completed with a grounded-context refusal.", operationId));
            yield return RagStreamEvent.ForTrace(new RagTraceSummary(
                refusalTrace.Id,
                refusalTrace.RetrievalLatencyMs,
                refusalTrace.TotalLatencyMs,
                refusalTrace.GroundingScore,
                refusalTrace.GroundingMode.ToString(),
                ExpandedQuery: refusalTrace.ExpandedQuestion,
                QueryVariants: string.Join("\n", refusalTrace.QueryVariants),
                PlannerNotes: refusalTrace.PlannerNotes,
                ContextPackingSummary: refusalTrace.ContextPackingSummary,
                Refused: refusalTrace.Refused,
                RefusalReason: refusalTrace.RefusalReason,
                DatasetId: refusalTrace.DatasetId));
            yield break;
        }

        yield return RagStreamEvent.ForSources(sourceChunks);

        // ── 9. Stream LLM answer ─────────────────────────────────────────
        var answer = new StringBuilder();
        if (string.IsNullOrWhiteSpace(modelId))
        {
            // An empty model id used to be handed to the composite LLM service
            // anyway. It cannot resolve a provider for "", so the user got
            // "Could not determine which provider serves model ''. Refresh the
            // model list and try again." - which names the wrong problem and
            // gives advice that cannot fix it, because refreshing does not set
            // a default model. Reported against a fresh dataset on an install
            // where Llm.DefaultModel had never been set.
            //
            // Deliberately placed here rather than earlier: retrieval really
            // did run, the sources above are real, and the trace below is still
            // worth recording. Only the answer is missing.
            const string noModel =
                "No chat model is selected, so there is nothing to write the answer with. "
                + "The sources above are real, and the retrieval ran normally. Pick a model in Chat, "
                + "or set a default under Settings > LLM, then ask again.";
            answer.Append(noModel);
            yield return RagStreamEvent.ForToken(noModel);
        }
        else
        {
            await foreach (var token in _llm.StreamChatTextAsync(
                modelId,
                [new ChatMessage("user", prompt)],
                ct: ct))
            {
                answer.Append(token);
                yield return RagStreamEvent.ForToken(token);
            }
        }

        totalSw.Stop();
        var answerText = answer.ToString();
        var trace = new RagQueryTrace
        {
            OperationId = operationId,
            DatasetId = traceDatasetId,
            Question = question,
            ExpandedQuestion = expandedQuery,
            QueryVariants = retrieval.QueryVariants,
            PlannerNotes = retrieval.PlannerNotes,
            ModelId = modelId,
            RetrievalLatencyMs = retrievalSw.ElapsedMilliseconds,
            TotalLatencyMs = totalSw.ElapsedMilliseconds,
            GroundingMode = opts.GroundingMode,
            GroundingScore = ComputeGroundingScore(answerText, context, opts.GroundingMode),
            Refused = false,
            RefusalReason = string.Empty,
            ContextTokenBudget = opts.ContextTokenBudget,
            ContextPackingSummary = contextPack.Summary,
            RetrievedChunks = semantic.Select((r, i) => ToTraceChunk(r, i + 1, semantic.Count, semanticById, bm25ById, queryTerms)).ToList(),
            SelectedContext = fused.Select((r, i) => ToTraceChunk(r, i + 1, fused.Count, semanticById, bm25ById, queryTerms)).ToList()
        };
        await PersistTraceAsync(trace, ct);
        _logs?.Add(new RuntimeLogEntry(DateTime.UtcNow, RuntimeLogLevel.Info, RuntimeLogCategory.Rag,
            $"RAG query completed; refused=false, total_ms={totalSw.ElapsedMilliseconds}, citations={trace.SelectedContext.Count}.", operationId));
        yield return RagStreamEvent.ForTrace(new RagTraceSummary(
            trace.Id,
            trace.RetrievalLatencyMs,
            trace.TotalLatencyMs,
            trace.GroundingScore,
            trace.GroundingMode.ToString(),
            ExpandedQuery: trace.ExpandedQuestion,
            QueryVariants: string.Join("\n", trace.QueryVariants),
            PlannerNotes: trace.PlannerNotes,
            ContextPackingSummary: trace.ContextPackingSummary,
            DatasetId: trace.DatasetId));
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    /// <summary>
    /// r27 2.2: at most a few hundred chunk ids per query, matched by FTS5
    /// across every query variant, then read once with their content. This is
    /// the candidate set BM25 scores.
    /// </summary>
    private const int Bm25CandidateCap = 400;

    private async Task<List<RagChunk>> LoadBm25CandidatesAsync(
        string datasetId, IReadOnlyList<string> variants, CancellationToken ct)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var variant in variants.Where(v => !string.IsNullOrWhiteSpace(v)))
        {
            foreach (var id in await _store.SearchChunkIdsAsync(datasetId, variant, Bm25CandidateCap, ct))
            {
                if (ids.Count >= Bm25CandidateCap)
                    break;
                ids.Add(id);
            }
        }

        return ids.Count == 0 ? [] : await _store.GetChunksByIdsAsync(ids, ct);
    }

    /// <summary>
    /// r27 2.5: turns scored ids into scored chunks, reusing content already
    /// read for the BM25 candidate set and fetching only what is genuinely
    /// missing. An id whose row has since been deleted is dropped rather than
    /// carried forward as an empty chunk.
    /// </summary>
    private async Task<List<ScoredChunk>> AttachContentAsync(
        IReadOnlyList<ScoredChunkId> scored, IReadOnlyList<RagChunk> alreadyLoaded, CancellationToken ct)
    {
        if (scored.Count == 0)
            return [];

        var byId = alreadyLoaded.ToDictionary(c => c.Id, StringComparer.Ordinal);
        var missing = scored.Where(s => !byId.ContainsKey(s.ChunkId)).Select(s => s.ChunkId).ToHashSet(StringComparer.Ordinal);
        if (missing.Count > 0)
        {
            foreach (var chunk in await _store.GetChunksByIdsAsync(missing, ct))
                byId[chunk.Id] = chunk;
        }

        var result = new List<ScoredChunk>(scored.Count);
        foreach (var entry in scored)
        {
            if (byId.TryGetValue(entry.ChunkId, out var chunk))
                result.Add(new ScoredChunk(chunk, entry.Score, ScoreSource.Semantic));
        }

        return result;
    }

    /// <summary>Appends one planner note to the running list, keeping the existing "; " separator.</summary>
    private static string AppendNote(string notes, string note) =>
        string.IsNullOrWhiteSpace(notes) ? note : $"{notes}; {note}";

    private async Task PersistTraceAsync(RagQueryTrace trace, CancellationToken ct)
    {
        if (_traces is null)
            return;

        try
        {
            await _traces.AppendAsync(new TraceRecord
            {
                Id = trace.Id,
                Kind = TraceKind.Rag,
                CreatedAt = trace.CreatedAt,
                SourceId = trace.DatasetId,
                ModelId = trace.ModelId,
                Operation = $"{(trace.Refused ? "rag-refusal" : "rag-query")}:{trace.OperationId}",
                TotalLatencyMs = trace.TotalLatencyMs,
                Error = trace.RefusalReason,
                DetailJson = JsonSerializer.Serialize(trace)
            }, ct);
        }
        catch (Exception ex)
        {
            _logs?.Add(new RuntimeLogEntry(DateTime.UtcNow, RuntimeLogLevel.Warning, RuntimeLogCategory.Rag,
                $"RAG trace persistence failed: {ex.Message}", trace.OperationId));
        }
    }

    private async Task<QueryPlan> BuildQueryPlanAsync(string datasetId, string question, CancellationToken ct)
    {
        try
        {
            var ds = (await _store.GetDatasetsAsync(ct)).FirstOrDefault(d => d.Id == datasetId);
            var aliasPlan = await BuildAliasExpansionAsync(question, ds?.Config.AliasFilePath, ct);
            var variants = BuildQueryVariants(question, aliasPlan.ExpandedQuery, aliasPlan.AliasTerms);
            return new QueryPlan(aliasPlan.ExpandedQuery, variants, aliasPlan.Notes);
        }
        catch
        {
            var fallback = NormalizeQuery(question);
            return new QueryPlan(fallback, BuildQueryVariants(fallback, fallback, []), string.Empty);
        }
    }

    private async Task<AliasExpansionPlan> BuildAliasExpansionAsync(string question, string? aliasPath, CancellationToken ct)
    {
        var expanded = NormalizeQuery(question);
        var aliasTerms = new List<string>();
        var notes = new List<string>();

        try
        {
            if (aliasPath is { Length: > 0 } path && File.Exists(path))
            {
                var json = await File.ReadAllTextAsync(path, ct);
                var aliases = JsonSerializer.Deserialize<Dictionary<string, List<string>>>(json);
                if (aliases is not null)
                {
                    foreach (var (term, expansions) in aliases)
                    {
                        if (!question.Contains(term, StringComparison.OrdinalIgnoreCase))
                            continue;

                        var clean = expansions.Where(e => !string.IsNullOrWhiteSpace(e)).Select(e => e.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                        if (clean.Count == 0)
                            continue;

                        aliasTerms.Add(term);
                        expanded = string.Join(' ', new[] { expanded }.Concat(clean)).Trim();
                        notes.Add($"Alias {term} -> {string.Join(", ", clean)}");
                    }
                }
            }
        }
        catch
        {
            // best-effort only
        }

        return new AliasExpansionPlan(expanded, aliasTerms, notes.Count == 0 ? string.Empty : string.Join("; ", notes));
    }

    private static List<string> BuildQueryVariants(string original, string expanded, IReadOnlyCollection<string> aliasTerms)
    {
        var variants = new List<string>
        {
            NormalizeQuery(expanded),
            NormalizeQuery(original)
        };

        var keywordVariant = BuildKeywordQuery(original, aliasTerms);
        if (!string.IsNullOrWhiteSpace(keywordVariant))
            variants.Add(keywordVariant);

        return variants
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(5)
            .ToList();
    }

    private static string BuildKeywordQuery(string question, IReadOnlyCollection<string> aliasTerms)
    {
        var tokens = Bm25Scorer.Tokenize(question)
            .Where(t => t.Length >= 4)
            .Where(t => !aliasTerms.Contains(t, StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(10)
            .ToList();

        return tokens.Count == 0 ? string.Empty : string.Join(' ', tokens);
    }

    private static string NormalizeQuery(string query) => Regex.Replace(query ?? string.Empty, "\\s+", " ").Trim();

    private static List<ScoredChunk> ScoreQueryVariants(IEnumerable<string> variants, IReadOnlyList<RagChunk> chunks, Bm25Stats stats)
    {
        var scorer = new Bm25Scorer();
        var best = new Dictionary<string, ScoredChunk>(StringComparer.Ordinal);

        // r10 02-rag-quality.md 2.4: tokenize every candidate's content once
        // per query, not once per variant (up to 3x on the same corpus).
        var tfIndex = Bm25Scorer.BuildTfIndex(chunks);

        foreach (var variant in variants.Where(v => !string.IsNullOrWhiteSpace(v)))
        {
            foreach (var scored in scorer.Score(variant, chunks, stats, tfIndex))
            {
                if (best.TryGetValue(scored.Chunk.Id, out var existing))
                {
                    if (scored.Score > existing.Score)
                        best[scored.Chunk.Id] = scored;
                }
                else
                {
                    best[scored.Chunk.Id] = scored;
                }
            }
        }

        return best.Values.OrderByDescending(s => s.Score).ToList();
    }

    private async Task<List<ScoredChunk>> UpgradeToParentsAsync(
        List<ScoredChunk> fused, CancellationToken ct)
    {
        var upgraded = new List<ScoredChunk>();
        var seen = new HashSet<string>();

        foreach (var scored in fused)
        {
            var chunk = scored.Chunk;
            if (!string.IsNullOrWhiteSpace(chunk.ParentId))
                chunk = await _store.GetParentChunkAsync(chunk.ParentId, ct) ?? chunk;

            if (!seen.Add(chunk.Id)) continue;
            upgraded.Add(scored with { Chunk = chunk });
        }

        return upgraded;
    }

    private static RagContextPack BuildContext(IReadOnlyList<ScoredChunk> chunks, RagQueryOptions opts)
    {
        var candidates = chunks.Select(scored => new ContextPart(
            "rag-chunk",
            scored.Chunk.SourceTitle,
            scored.Chunk.Content,
            GroupKey: string.IsNullOrWhiteSpace(scored.Chunk.SourcePath) ? scored.Chunk.SourceFile : scored.Chunk.SourcePath,
            Tokens: Math.Max(scored.Chunk.TokenCount, 1),
            Data: scored.Chunk)).ToList();

        var packed = ContextPackBuilder.Pack(
            candidates,
            opts.ContextTokenBudget,
            maxParts: opts.MaxContextChunks,
            maxPerGroup: opts.MaxChunksPerSource);

        var sb = new StringBuilder();
        var rank = 0;
        var packedChunks = new List<RagContextPackedChunk>();
        foreach (var part in packed.Parts)
        {
            if (part.Data is RagChunk chunk)
            {
                AppendContextChunk(sb, ++rank, chunk, part.Content, part.Truncated);
                packedChunks.Add(new RagContextPackedChunk(chunk, part.Content, part.Truncated));
            }
        }

        return new RagContextPack(sb.ToString().Trim(), packed.Summary, packedChunks);
    }

    /// <summary>
    /// r21 1.4: public seam so chat's per-turn Knowledge injection reuses the
    /// exact same budget-aware, per-source-capped packing
    /// <see cref="StreamQueryAsync"/> uses instead of reimplementing it. The
    /// returned <see cref="RagContextPack.PackedChunks"/> is the list that
    /// actually survived packing (post budget cuts), so citation pills match
    /// what was truly injected, not the pre-pack candidate list.
    /// </summary>
    public RagContextPack BuildContextPack(IReadOnlyList<ScoredChunk> selected, RagQueryOptions opts) => BuildContext(selected, opts);

    private static void AppendContextChunk(StringBuilder sb, int rank, RagChunk chunk, string content, bool truncated)
    {
        if (sb.Length > 0)
            sb.AppendLine("\n---");

        sb.AppendLine($"[{rank}] Source: {chunk.SourceTitle}");
        if (!string.IsNullOrWhiteSpace(chunk.HeadingPath))
            sb.AppendLine($"Heading: {chunk.HeadingPath}");
        if (!string.IsNullOrWhiteSpace(chunk.CodeSymbolInfo))
            sb.AppendLine($"Symbol: {chunk.CodeSymbolInfo}");
        if (chunk.PageNumber.HasValue)
            sb.AppendLine($"Page: {chunk.PageNumber.Value}");
        if (!string.IsNullOrWhiteSpace(chunk.EventType))
            sb.AppendLine($"Event: {chunk.EventType}");
        if (truncated)
            sb.AppendLine("Note: truncated to respect context budget");
        sb.AppendLine(content.Trim());
    }

    private static string BuildPrompt(string question, string context, RagDatasetConfig? config)
    {
        var template = config?.PromptTemplate?.Trim();
        if (string.IsNullOrWhiteSpace(template))
            return BuildDefaultPrompt(question, context);

        var hasContext = template.Contains("{context}", StringComparison.OrdinalIgnoreCase);
        var hasQuestion = template.Contains("{question}", StringComparison.OrdinalIgnoreCase);
        if (!hasContext || !hasQuestion)
            return BuildDefaultPrompt(question, context);

        return template
            .Replace("{context}", context, StringComparison.OrdinalIgnoreCase)
            .Replace("{question}", question, StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildDefaultPrompt(string question, string context) =>
        $"You are a helpful assistant. Answer the question using ONLY the information " +
        $"in the provided context. If the context does not contain enough information " +
        $"to answer clearly, say so. Do not invent information not present in the context.\n\n" +
        $"Context:\n{context}\n\n" +
        $"Question: {question}\n\nAnswer:";

    /// <summary>
    /// r10 02-rag-quality.md 2.2/2.6: the refusal preflight gate, based on
    /// retrieval strength rather than question/context token overlap.
    /// Refuse only when nothing matched either way: the best semantic
    /// candidate's cosine score is below <paramref name="refusalThreshold"/>
    /// AND no BM25 candidate matched any term at all. Shared by
    /// StreamQueryAsync and RagEvalService's retrieval-only mode so both
    /// evaluate the exact same gate.
    /// </summary>
    public static bool WouldRefuse(float bestSemanticScore, float bestBm25Score, float refusalThreshold) =>
        bestSemanticScore < refusalThreshold && bestBm25Score <= 0f;

    public static bool WouldRefuse(IReadOnlyList<ScoredChunk> semantic, IReadOnlyList<ScoredChunk> bm25, float refusalThreshold) =>
        WouldRefuse(
            semantic.Count > 0 ? semantic.Max(s => s.Score) : 0f,
            bm25.Count > 0 ? bm25.Max(s => s.Score) : 0f,
            refusalThreshold);

    public static float GroundingScore(string answer, string context)
        => ComputeGroundingScore(answer, context, RagGroundingMode.TokenOverlap);

    /// <summary>
    /// Post-answer grounding (answer vs context token overlap) is a
    /// legitimate check regardless of mode; collapsed to one path since
    /// SemanticPlaceholder never had a distinct implementation
    /// (r10 02-rag-quality.md 2.2). Kept as a public single-path method so
    /// existing callers keep compiling.
    /// </summary>
    public static float ComputeGroundingScore(string answer, string context, RagGroundingMode mode)
        => ScoreTokenOverlap(answer, context);

    private static float ScoreTokenOverlap(string answer, string context)
    {
        if (string.IsNullOrWhiteSpace(answer)) return 0f;
        var answerTokens = Bm25Scorer.Tokenize(answer).ToHashSet();
        var contextTokens = Bm25Scorer.Tokenize(context).ToHashSet();
        if (answerTokens.Count == 0) return 0f;
        return (float)answerTokens.Count(t => contextTokens.Contains(t)) / answerTokens.Count;
    }
}
