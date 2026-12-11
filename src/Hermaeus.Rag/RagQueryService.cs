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

/// <summary>
/// Main entry point for RAG queries.
/// Embed query → semantic scan → BM25 → RRF fusion → parent upgrade
/// → prompt → LLM stream → grounding check.
/// </summary>
public sealed partial class RagQueryService
{
    private readonly SqliteRagStore    _store;
    private readonly IEmbeddingService _embed;
    private readonly ILlmService       _llm;
    private readonly ISettingsService  _settings;
    private readonly IReranker         _reranker;
    private readonly IRuntimeLogService? _logs;
    private readonly ITraceStore?      _traces;

    // In-memory chunk cache per dataset  (dataset_id → chunks)
    private const int MaxCachedDatasets = 8;
    public const long DefaultMaxCacheBytes = 128L * 1024L * 1024L;
    private readonly long _maxCacheBytes;
    // r27 2.3: the cache holds a scan index (ids + one contiguous embedding
    // block), not documents. Content, paths and titles stay in SQLite and are
    // read for the handful of chunks that survive ranking (2.5).
    private readonly Dictionary<string, RagScanIndex> _cache = [];
    private readonly Dictionary<string, long> _cacheSizes = [];
    private readonly LinkedList<string> _cacheOrder = new();
    private long _cacheBytes;
    private readonly object _cacheSync = new();

    public RagQueryService(
        SqliteRagStore store,
        IEmbeddingService embed,
        ILlmService llm,
        ISettingsService settings,
        IReranker reranker,
        IRuntimeLogService? logs = null,
        ITraceStore? traces = null,
        // r27 2.1: the cache budget is a policy of this service, not a constant
        // of the universe. Injectable so the over-budget path can be exercised
        // without a 128 MiB fixture; production always takes the default.
        long? maxCacheBytes = null)
    {
        _store = store; _embed = embed; _llm = llm; _settings = settings; _reranker = reranker; _logs = logs;
        _traces = traces;
        _maxCacheBytes = maxCacheBytes is > 0 ? maxCacheBytes.Value : DefaultMaxCacheBytes;
    }

    /// <summary>Warm the in-memory scan index for a dataset.</summary>
    public async Task WarmCacheAsync(string datasetId, CancellationToken ct = default)
        => await LoadScanIndexAsync(datasetId, ct);

    /// <summary>
    /// r27 02-retrieval-that-scales.md 2.1: reads a dataset's scan index and
    /// caches it when it fits. An index over the cache budget is still returned
    /// to the caller so the dataset can be queried; before this item,
    /// <see cref="StoreCache"/> dropped it and the query silently scanned an
    /// empty list and returned nothing, forever.
    /// </summary>
    private async Task<ScanLoad> LoadScanIndexAsync(string datasetId, CancellationToken ct)
    {
        var index = await _store.GetScanIndexAsync(datasetId, _settings.Settings.Rag.EmbeddingModel, ct);
        var cached = StoreCache(datasetId, index);
        _logs?.Add(new RuntimeLogEntry(DateTime.UtcNow, RuntimeLogLevel.Info, RuntimeLogCategory.Rag,
            cached
                ? $"RAG scan index warmed for {datasetId}: {index.Count} chunk(s), {index.ByteSize / 1024 / 1024} MiB."
                : $"RAG dataset {datasetId} is too large to cache ({index.Count} chunk(s), {index.ByteSize / 1024 / 1024} MiB over a {_maxCacheBytes / 1024 / 1024} MiB budget); queries scan from storage."));
        return new ScanLoad(index, cached);
    }

    /// <summary>A scan index, and whether it reached (or came from) the cache.</summary>
    private readonly record struct ScanLoad(RagScanIndex Index, bool Cached);

    /// <summary>
    /// r27 2.7: per-dataset scan-index state for the RAG panel, so the cache
    /// ceiling is visible before a query runs into it.
    /// </summary>
    public RagScanIndexInfo GetScanIndexInfo(string datasetId)
    {
        lock (_cacheSync)
        {
            var cached = _cache.TryGetValue(datasetId, out var index);
            return new RagScanIndexInfo(
                datasetId,
                cached,
                cached ? _cacheSizes.GetValueOrDefault(datasetId) : 0,
                cached ? index!.Count : 0,
                _maxCacheBytes);
        }
    }

    /// <summary>r27 2.7: the budget a dataset's scan index is measured against.</summary>
    public long ScanIndexBudgetBytes => _maxCacheBytes;

    public void ClearCache(string datasetId)
    {
        lock (_cacheSync)
        {
            _cache.Remove(datasetId);
            if (_cacheSizes.Remove(datasetId, out var size))
                _cacheBytes -= size;
            var node = _cacheOrder.Find(datasetId);
            if (node is not null)
                _cacheOrder.Remove(node);
        }
    }

    /// <summary>Returns true when the index fitted the budget and is now cached.</summary>
    private bool StoreCache(string datasetId, RagScanIndex index)
    {
        lock (_cacheSync)
        {
            if (_cacheSizes.Remove(datasetId, out var oldSize))
                _cacheBytes -= oldSize;
            var size = index.ByteSize;
            if (size > _maxCacheBytes)
            {
                _cache.Remove(datasetId);
                var oldNode = _cacheOrder.Find(datasetId);
                if (oldNode is not null)
                    _cacheOrder.Remove(oldNode);
                return false;
            }

            _cache[datasetId] = index;
            _cacheSizes[datasetId] = size;
            _cacheBytes += size;
            TouchCacheUnsafe(datasetId);
            return _cache.ContainsKey(datasetId);
        }
    }

    private long GetCacheBytes()
    {
        lock (_cacheSync)
            return _cacheBytes;
    }

    private void TouchCacheUnsafe(string datasetId)
    {
        // Caller must hold _cacheSync because _cache and _cacheOrder are updated together.
        var existing = _cacheOrder.Find(datasetId);
        if (existing is not null)
            _cacheOrder.Remove(existing);
        _cacheOrder.AddLast(datasetId);

        while ((_cacheOrder.Count > MaxCachedDatasets || (_cacheBytes > _maxCacheBytes && _cacheOrder.Count > 1)) && _cacheOrder.First is not null)
        {
            var oldest = _cacheOrder.First.Value;
            _cache.Remove(oldest);
            if (_cacheSizes.Remove(oldest, out var size))
                _cacheBytes -= size;
            _cacheOrder.RemoveFirst();
        }
    }

    public async Task<List<RagDataset>> GetDatasetsAsync(CancellationToken ct = default)
        => await _store.GetDatasetsAsync(ct);

    /// <summary>
    /// r21 2.3: single-dataset read seam so callers that need one dataset's
    /// name/config (chat's per-send injection) do not have to duplicate
    /// <see cref="RetrieveAsync"/>'s own internal list read. Not cached; the
    /// dataset table is tiny.
    /// </summary>
    public async Task<RagDataset?> GetDatasetAsync(string datasetId, CancellationToken ct = default)
        => (await _store.GetDatasetsAsync(ct)).FirstOrDefault(d => d.Id == datasetId);

    public async Task<List<RagDatasetGeneration>> GetGenerationHistoryAsync(
        string datasetId, CancellationToken ct = default)
        => await _store.GetGenerationHistoryAsync(datasetId, ct);

    public async Task<List<RagChunk>> GetChunksForDatasetAsync(string datasetId, bool includeEmbeddings = false, CancellationToken ct = default)
        => await _store.GetChunksAsync(datasetId, includeEmbeddings, ct);

    /// <summary>doc 03 3.1: save seam for dataset-config-only edits (adding/removing a
    /// watched source) that do not go through the ingest pipeline.</summary>
    public async Task SaveDatasetAsync(RagDataset dataset, CancellationToken ct = default)
        => await _store.SaveDatasetAsync(dataset, ct);

    /// <summary>r10 02-rag-quality.md 2.5: the lightweight projection RagDatasetHealthService actually needs.</summary>
    public async Task<List<RagChunkHealthInfo>> GetChunkHealthInfoForDatasetAsync(string datasetId, CancellationToken ct = default)
        => await _store.GetChunkHealthInfoAsync(datasetId, ct);

    public async Task DeleteDatasetAsync(string datasetId, CancellationToken ct = default)
    {
        ClearCache(datasetId);
        await _store.DeleteDatasetAsync(datasetId, ct);
        _logs?.Add(new RuntimeLogEntry(DateTime.UtcNow, RuntimeLogLevel.Info, RuntimeLogCategory.Rag,
            $"RAG dataset deleted: {datasetId}"));
    }

    /// <summary>
    /// Removes chunks belonging to source files that no longer exist on
    /// disk (r10 01-rag-correctness.md 1.5). User-clicked only: a
    /// temporarily unmounted drive must not silently shred a dataset, so
    /// this is never called from ingest or any background path.
    /// </summary>
    public async Task<int> RemoveMissingSourcesAsync(string datasetId, IReadOnlyList<string> sourcePaths, CancellationToken ct = default)
    {
        if (sourcePaths.Count == 0)
            return 0;

        var remainingCount = await _store.RemoveSourcesByPublishingGenerationAsync(datasetId, sourcePaths, ct);

        ClearCache(datasetId);
        _logs?.Add(new RuntimeLogEntry(DateTime.UtcNow, RuntimeLogLevel.Info, RuntimeLogCategory.Rag,
            $"RAG removed {sourcePaths.Count} missing source(s) from dataset {datasetId}; {remainingCount} chunk(s) remain."));

        return remainingCount;
    }

    public async Task<RagRetrievalResult> RetrieveAsync(
        string datasetId,
        string question,
        RagQueryOptions? opts = null,
        CancellationToken ct = default,
        string? operationId = null)
    {
        opts ??= new RagQueryOptions();
        operationId ??= OperationCorrelation.NewId();
        var sw = Stopwatch.StartNew();
        var ds = (await _store.GetDatasetsAsync(ct)).FirstOrDefault(d => d.Id == datasetId);
        var currentGenerationId = ds?.CurrentGenerationId ?? string.Empty;

        // r27 2.1: "absent from the cache" and "cached and genuinely empty" are
        // different states. Only the first one needs a load, and a dataset that
        // does not fit the budget is scanned from the loaded list rather than
        // from a cache entry that was never written.
        RagScanIndex scanIndex;
        bool cacheHit;
        lock (_cacheSync)
        {
            cacheHit = _cache.TryGetValue(datasetId, out scanIndex!)
                && string.Equals(scanIndex.GenerationId, currentGenerationId, StringComparison.Ordinal);
            if (!cacheHit)
            {
                _cache.Remove(datasetId);
                if (_cacheSizes.Remove(datasetId, out var staleSize))
                    _cacheBytes -= staleSize;
                var staleNode = _cacheOrder.Find(datasetId);
                if (staleNode is not null)
                    _cacheOrder.Remove(staleNode);
            }
            if (cacheHit)
                TouchCacheUnsafe(datasetId);
        }

        var scannedUncached = false;
        if (!cacheHit)
        {
            var loaded = await LoadScanIndexAsync(datasetId, ct);
            scanIndex = loaded.Index;
            scannedUncached = !loaded.Cached;
        }

        var plan = await BuildQueryPlanAsync(datasetId, question, ct);

        // read dataset config to obtain hybrid retriever weights and check the embedding model
        // r10 01-rag-correctness.md 1.4: a dataset embedded with one model
        // queried under a different current model produces either a raw
        // exception (mismatched dimensions) or silent garbage rankings
        // (same dimensions, different model). Skip the semantic scan
        // entirely and fall back to BM25-only rather than either.
        var currentEmbeddingModel = _settings.Settings.Rag.EmbeddingModel;
        var embeddingModelMismatch = !string.IsNullOrWhiteSpace(ds?.Config.EmbeddingModel)
            && !string.IsNullOrWhiteSpace(currentEmbeddingModel)
            && !string.Equals(ds!.Config.EmbeddingModel, currentEmbeddingModel, StringComparison.OrdinalIgnoreCase);

        var semanticK = Math.Max(opts.TopK * 10, 50);
        List<ScoredChunkId> semanticIds = [];
        var plannerNotes = plan.PlannerNotes;
        if (scannedUncached)
        {
            plannerNotes = AppendNote(plannerNotes,
                $"dataset too large to cache ({scanIndex.Count} chunk(s), budget {_maxCacheBytes / 1024 / 1024} MiB); queries scan from storage and will be slower");
        }

        if (embeddingModelMismatch)
        {
            var note = $"semantic search skipped: dataset embedded with {ds!.Config.EmbeddingModel}, current model is {currentEmbeddingModel}; reindex to re-enable";
            plannerNotes = AppendNote(plannerNotes, note);
        }
        else
        {
            try
            {
                var qEmbed = await _embed.EmbedAsync(plan.PrimaryQuery, ct);
                // r27 2.4: one pass over the contiguous block with a bounded
                // min-heap, instead of allocating a ScoredChunk per chunk and
                // sorting the whole corpus to select fifty of them.
                semanticIds = HybridRetriever.CosineScan(qEmbed, scanIndex, semanticK);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // r21 2.1: an unreachable/stopped embedding server must degrade
                // to keyword-only search, not kill the query. Never cached -
                // the next query probes again in case the server came back.
                var oneLine = ex.Message.Replace('\r', ' ').Replace('\n', ' ');
                var note = $"semantic search unavailable: {oneLine}; used keyword search only";
                plannerNotes = AppendNote(plannerNotes, note);
                _logs?.Add(new RuntimeLogEntry(DateTime.UtcNow, RuntimeLogLevel.Warning, RuntimeLogCategory.Rag,
                    $"RAG semantic search failed for dataset {datasetId}: {ex.GetType().Name}; keyword fallback selected.", operationId));
            }
        }

        // r27 2.2: BM25 candidates come from the FTS index rather than from
        // tokenising every chunk in the dataset once per query variant. FTS5
        // generates candidates; Bm25Scorer still scores them, so ranking among
        // the chunks that matter does not move. The only chunks that stop being
        // scored are ones FTS5 did not match at all, which share no query term
        // and therefore scored essentially zero.
        var bm25Stats = await _store.GetBm25StatsAsync(datasetId, ct);
        var candidates = await LoadBm25CandidatesAsync(datasetId, plan.QueryVariants, ct);
        List<ScoredChunk> bm25 = [];
        if (bm25Stats is not null && candidates.Count > 0)
        {
            bm25 = ScoreQueryVariants(plan.QueryVariants, candidates, bm25Stats)
                .Take(semanticK)
                .ToList();
        }

        // r27 2.5: content is loaded for the ids that survived scanning, in one
        // query, not for the corpus. Everything downstream of fusion (parent
        // upgrade, the reranker, the context packer, citations, the trace) still
        // reads Chunk.Content and is untouched by this.
        var semantic = await AttachContentAsync(semanticIds, candidates, ct);

        var topFuse = Math.Max(opts.TopK * 2, opts.TopK);
        var fused = HybridRetriever.Fuse(
            plan.PrimaryQuery,
            semantic,
            bm25,
            topFuse,
            ds?.Config.HybridSemanticWeight ?? 0.7f,
            ds?.Config.HybridBm25Weight ?? 0.3f,
            ds?.Config.HybridRrfK ?? 60f);
        var preRerankCount = fused.Count;
        fused = await _reranker.RerankAsync(plan.PrimaryQuery, fused, opts.TopK, ct);
        if (opts.UseParentChild)
            fused = await UpgradeToParentsAsync(fused, ct);

        sw.Stop();
        _logs?.Add(new RuntimeLogEntry(
            DateTime.UtcNow,
            RuntimeLogLevel.Info,
            RuntimeLogCategory.Rag,
            $"RAG retrieval completed; dataset={datasetId}, semantic={semantic.Count}, keyword={bm25.Count}, pre_rerank={preRerankCount}, selected={fused.Count}, cache_hit={cacheHit}, latency_ms={sw.ElapsedMilliseconds}.",
            operationId));
        return new RagRetrievalResult(question, plan.PrimaryQuery, plan.QueryVariants, plannerNotes, semantic, bm25, fused, sw.ElapsedMilliseconds, ds?.Config);
    }

    public IAsyncEnumerable<RagStreamEvent> StreamQueryAsync(
        string datasetId,
        string question,
        RagQueryOptions? opts = null,
        CancellationToken ct = default) =>
        StreamQueryCoreAsync([datasetId], question, opts, ct);

    /// <summary>
    /// Queries several explicitly selected datasets as one grounded context.
    /// Retrieval remains isolated per dataset, then the bounded results are
    /// merged using their retrieval ranking. This preserves each dataset's
    /// embedding/configuration checks and avoids silently querying datasets
    /// the user did not select.
    /// </summary>
    public IAsyncEnumerable<RagStreamEvent> StreamQueryAsync(
        IReadOnlyList<string> datasetIds,
        string question,
        RagQueryOptions? opts = null,
        CancellationToken ct = default) =>
        StreamQueryCoreAsync(datasetIds, question, opts, ct);

    private async Task<RagRetrievalResult> RetrieveManyAsync(
        IReadOnlyList<string> datasetIds,
        string question,
        RagQueryOptions opts,
        CancellationToken ct,
        string operationId)
    {
        var ids = datasetIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (ids.Length == 0)
            throw new InvalidOperationException("At least one RAG dataset must be selected.");
        if (ids.Length == 1)
            return await RetrieveAsync(ids[0], question, opts, ct, operationId);

        var retrievals = new List<RagRetrievalResult>(ids.Length);
        foreach (var id in ids)
            retrievals.Add(await RetrieveAsync(id, question, opts, ct, operationId));

        var semantic = retrievals.SelectMany(result => result.SemanticCandidates)
            .GroupBy(scored => ChunkKey(scored.Chunk), StringComparer.Ordinal)
            .Select(group => group.OrderByDescending(scored => scored.Score).First())
            .OrderByDescending(scored => scored.Score)
            .Take(Math.Max(opts.TopK * 10, 50))
            .ToList();
        var bm25 = retrievals.SelectMany(result => result.Bm25Candidates)
            .GroupBy(scored => ChunkKey(scored.Chunk), StringComparer.Ordinal)
            .Select(group => group.OrderByDescending(scored => scored.Score).First())
            .OrderByDescending(scored => scored.Score)
            .Take(Math.Max(opts.TopK * 10, 50))
            .ToList();
        var selected = retrievals.SelectMany(result => result.Selected)
            .GroupBy(scored => ChunkKey(scored.Chunk), StringComparer.Ordinal)
            .Select(group => group.OrderByDescending(scored => scored.Score).First())
            .OrderByDescending(scored => scored.Score)
            .Take(opts.TopK)
            .ToList();

        return new RagRetrievalResult(
            question,
            retrievals[0].ExpandedQuery,
            retrievals.SelectMany(result => result.QueryVariants).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            string.Join("; ", retrievals.Where(result => !string.IsNullOrWhiteSpace(result.PlannerNotes)).Select(result => result.PlannerNotes)),
            semantic,
            bm25,
            selected,
            retrievals.Sum(result => result.LatencyMs),
            DatasetConfig: null);
    }
}
