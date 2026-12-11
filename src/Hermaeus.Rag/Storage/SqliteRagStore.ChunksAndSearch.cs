using System.Text.Json;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Hermaeus.Rag.Models;
using Hermaeus.Rag.Retrieval;
using Microsoft.Data.Sqlite;

namespace Hermaeus.Rag.Storage;

public sealed partial class SqliteRagStore
{
    public async Task DeleteDatasetAsync(string datasetId, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var c = new SqliteConnection(Cs); await c.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);

        foreach (var table in new[] { "rag_generation_bm25_stats", "rag_dataset_generations", "rag_source_revisions", "rag_sources" })
        {
            await using var lineageCmd = c.CreateCommand();
            lineageCmd.Transaction = (SqliteTransaction)tx;
            lineageCmd.CommandText = table switch
            {
                "rag_generation_bm25_stats" => "DELETE FROM rag_generation_bm25_stats WHERE generation_id IN (SELECT generation_id FROM rag_dataset_generations WHERE dataset_id = $id)",
                "rag_dataset_generations" => "DELETE FROM rag_dataset_generations WHERE dataset_id = $id",
                "rag_source_revisions" => "DELETE FROM rag_source_revisions WHERE source_id IN (SELECT source_id FROM rag_sources WHERE dataset_id = $id)",
                _ => "DELETE FROM rag_sources WHERE dataset_id = $id"
            };
            lineageCmd.Parameters.AddWithValue("$id", datasetId);
            await lineageCmd.ExecuteNonQueryAsync(ct);
        }

        // Explicit deletes rather than relying on ON DELETE CASCADE: correctness
        // must not depend on every connection remembering to enable the
        // foreign_keys pragma (r10 01-rag-correctness.md 1.2).
        await using (var chunksCmd = c.CreateCommand())
        {
            chunksCmd.Transaction = (SqliteTransaction)tx;
            chunksCmd.CommandText = "DELETE FROM rag_chunks WHERE dataset_id = $id";
            chunksCmd.Parameters.AddWithValue("$id", datasetId);
            await chunksCmd.ExecuteNonQueryAsync(ct);
        }

        await using (var ftsCmd = c.CreateCommand())
        {
            ftsCmd.Transaction = (SqliteTransaction)tx;
            ftsCmd.CommandText = "DELETE FROM rag_chunks_fts WHERE dataset_id = $id";
            ftsCmd.Parameters.AddWithValue("$id", datasetId);
            await ftsCmd.ExecuteNonQueryAsync(ct);
        }

        await using (var statsCmd = c.CreateCommand())
        {
            statsCmd.Transaction = (SqliteTransaction)tx;
            statsCmd.CommandText = "DELETE FROM rag_bm25_stats WHERE dataset_id = $id";
            statsCmd.Parameters.AddWithValue("$id", datasetId);
            await statsCmd.ExecuteNonQueryAsync(ct);
        }

        await using (var datasetCmd = c.CreateCommand())
        {
            datasetCmd.Transaction = (SqliteTransaction)tx;
            datasetCmd.CommandText = "DELETE FROM rag_datasets WHERE id = $id";
            datasetCmd.Parameters.AddWithValue("$id", datasetId);
            await datasetCmd.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
    }

    // ── Chunks ────────────────────────────────────────────────────────────────

    public async Task SaveChunksBatchAsync(IEnumerable<RagChunk> chunks, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var c = new SqliteConnection(Cs); await c.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        var cmd = c.CreateCommand();
        cmd.Transaction = (SqliteTransaction)tx;
        cmd.CommandText = @"
            INSERT OR REPLACE INTO rag_chunks
                (id,dataset_id,source_file,source_path,source_hash,source_modified_utc,source_title,content,chunk_index,chunk_total,
                 parent_id,is_parent,token_count,embedding,created_at,chunk_kind,heading_path,code_symbol_info,page_number,event_type,source_url)
            VALUES ($id,$ds,$sf,$sp,$sh,$sm,$st,$ct,$ci,$ctot,$pid,$isp,$tc,$emb,$ca,$ck,$hp,$csi,$pn,$et,$su)";

        var pId   = cmd.Parameters.Add("$id",   SqliteType.Text);
        var pDs   = cmd.Parameters.Add("$ds",   SqliteType.Text);
        var pSf   = cmd.Parameters.Add("$sf",   SqliteType.Text);
        var pSp   = cmd.Parameters.Add("$sp",   SqliteType.Text);
        var pSh   = cmd.Parameters.Add("$sh",   SqliteType.Text);
        var pSm   = cmd.Parameters.Add("$sm",   SqliteType.Text);
        var pSt   = cmd.Parameters.Add("$st",   SqliteType.Text);
        var pCt   = cmd.Parameters.Add("$ct",   SqliteType.Text);
        var pCi   = cmd.Parameters.Add("$ci",   SqliteType.Integer);
        var pCtot = cmd.Parameters.Add("$ctot", SqliteType.Integer);
        var pPid  = cmd.Parameters.Add("$pid",  SqliteType.Text);
        var pIsp  = cmd.Parameters.Add("$isp",  SqliteType.Integer);
        var pTc   = cmd.Parameters.Add("$tc",   SqliteType.Integer);
        var pEmb  = cmd.Parameters.Add("$emb",  SqliteType.Blob);
        var pCa   = cmd.Parameters.Add("$ca",   SqliteType.Text);
        var pCk   = cmd.Parameters.Add("$ck",   SqliteType.Text);
        var pHp   = cmd.Parameters.Add("$hp",   SqliteType.Text);
        var pCsi  = cmd.Parameters.Add("$csi",  SqliteType.Text);
        var pPn   = cmd.Parameters.Add("$pn",   SqliteType.Integer);
        var pEt   = cmd.Parameters.Add("$et",   SqliteType.Text);
        var pSu   = cmd.Parameters.Add("$su",   SqliteType.Text);

        foreach (var chunk in chunks)
        {
            pId.Value   = chunk.Id;
            pDs.Value   = chunk.DatasetId;
            pSf.Value   = chunk.SourceFile;
            pSp.Value   = chunk.SourcePath;
            pSh.Value   = chunk.SourceHash;
            pSm.Value   = (object?)chunk.SourceModifiedUtc?.ToString("O") ?? DBNull.Value;
            pSt.Value   = chunk.SourceTitle;
            pCt.Value   = chunk.Content;
            pCi.Value   = chunk.ChunkIndex;
            pCtot.Value = chunk.ChunkTotal;
            pPid.Value  = (object?)chunk.ParentId ?? DBNull.Value;
            pIsp.Value  = chunk.IsParent ? 1 : 0;
            pTc.Value   = chunk.TokenCount;
            pEmb.Value  = EmbeddingToBytes(chunk.Embedding);
            pCa.Value   = chunk.CreatedAt.ToString("O");
            pCk.Value   = chunk.ChunkKind.ToString();
            pHp.Value   = (object?)chunk.HeadingPath ?? DBNull.Value;
            pCsi.Value  = (object?)chunk.CodeSymbolInfo ?? DBNull.Value;
            pPn.Value   = (object?)chunk.PageNumber ?? DBNull.Value;
            pEt.Value   = (object?)chunk.EventType ?? DBNull.Value;
            pSu.Value   = (object?)chunk.SourceUrl ?? DBNull.Value;
            await cmd.ExecuteNonQueryAsync(ct);
            // r27 2.2: the FTS mirror is written in the same transaction as the
            // row it mirrors, delete-then-insert so a re-ingest of the same
            // chunk id replaces rather than duplicates.
            if (!chunk.IsParent)
                await UpsertChunkFtsAsync(c, (SqliteTransaction)tx, chunk.Id, chunk.DatasetId, chunk.Content, ct);
        }
        await tx.CommitAsync(ct);
    }

    private static async Task UpsertChunkFtsAsync(
        SqliteConnection c, SqliteTransaction tx, string id, string datasetId, string content, CancellationToken ct)
    {
        await using (var del = c.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM rag_chunks_fts WHERE id = $id";
            del.Parameters.AddWithValue("$id", id);
            await del.ExecuteNonQueryAsync(ct);
        }

        await using var ins = c.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = "INSERT INTO rag_chunks_fts (id, dataset_id, content) VALUES ($id, $ds, $content)";
        ins.Parameters.AddWithValue("$id", id);
        ins.Parameters.AddWithValue("$ds", datasetId);
        ins.Parameters.AddWithValue("$content", content);
        await ins.ExecuteNonQueryAsync(ct);
    }

    public async Task<List<RagChunk>> GetChunksAsync(string datasetId, bool includeEmbeddings = true, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var c = new SqliteConnection(Cs); await c.OpenAsync(ct);
        await EnsureDatasetLineageAsync(c, datasetId, ct);
        var cmd = c.CreateCommand();
        cmd.CommandText = BuildCurrentChunkSelect(includeEmbeddings, includeParents: false);
        cmd.Parameters.AddWithValue("$ds", datasetId);
        var list = new List<RagChunk>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) list.Add(MapChunk(r));
        return list;
    }

    /// <summary>
    /// r10 02-rag-quality.md 2.5: RagDatasetHealthService only needs source
    /// path, chunk index, and modified timestamp. This runs after every
    /// ingest, delete, and app load, so loading full chunk content
    /// (GetChunksAsync) made the RAG tab slow to open on big corpora.
    /// </summary>
    public async Task<List<RagChunkHealthInfo>> GetChunkHealthInfoAsync(string datasetId, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var c = new SqliteConnection(Cs); await c.OpenAsync(ct);
        await EnsureDatasetLineageAsync(c, datasetId, ct);
        var cmd = c.CreateCommand();
        cmd.CommandText = @"
            SELECT c.source_path, c.chunk_index, c.source_modified_utc
            FROM rag_chunks c
            JOIN rag_datasets d ON d.id = c.dataset_id
            WHERE c.dataset_id=$ds AND c.generation_id = d.current_generation_id AND c.is_parent = 0";
        cmd.Parameters.AddWithValue("$ds", datasetId);
        var list = new List<RagChunkHealthInfo>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var sourcePath = r.IsDBNull(0) ? string.Empty : r.GetString(0);
            var chunkIndex = r.IsDBNull(1) ? 0 : r.GetInt32(1);
            var sourceModifiedUtc = r.IsDBNull(2) ? (DateTime?)null : TryParseDate(r.GetString(2));
            list.Add(new RagChunkHealthInfo(sourcePath, chunkIndex, sourceModifiedUtc));
        }
        return list;
    }

    /// <summary>
    /// r27 02-retrieval-that-scales.md 2.3: the semantic scan index for a
    /// dataset: chunk ids and one contiguous embedding block, without content.
    /// This is the only read the in-memory cache needs.
    /// </summary>
    public async Task<RagScanIndex> GetScanIndexAsync(string datasetId, string embeddingModel, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var c = new SqliteConnection(Cs); await c.OpenAsync(ct);
        await EnsureDatasetLineageAsync(c, datasetId, ct);
        var generationId = await ScalarStringAsync(c, null,
            "SELECT current_generation_id FROM rag_datasets WHERE id = $id", ct, ("$id", datasetId)) ?? string.Empty;
        var cmd = c.CreateCommand();
        cmd.CommandText = @"
            SELECT c.id, c.embedding
            FROM rag_chunks c
            JOIN rag_datasets d ON d.id = c.dataset_id
            WHERE c.dataset_id=$ds AND c.generation_id = d.current_generation_id AND c.is_parent = 0
            ORDER BY c.source_file, c.chunk_index";
        cmd.Parameters.AddWithValue("$ds", datasetId);

        var ids = new List<string>();
        var vectors = new List<float[]>();
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                if (r.IsDBNull(1))
                    continue;
                var vector = BytesToEmbedding((byte[])r[1]);
                if (vector.Length == 0)
                    continue;
                ids.Add(r.GetString(0));
                vectors.Add(vector);
            }
        }

        return BuildScanIndex(ids, vectors, embeddingModel, generationId);
    }

    private static RagScanIndex BuildScanIndex(
        List<string> ids, List<float[]> vectors, string embeddingModel, string generationId)
    {
        if (vectors.Count == 0)
            return new RagScanIndex([], [], 0, embeddingModel, generationId);

        // One contiguous block means one dimension per dataset by construction,
        // which is what lets the mismatch check move from the chunk to the block.
        var dimension = vectors
            .GroupBy(v => v.Length)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key)
            .First().Key;

        var keptIds = new List<string>(ids.Count);
        var kept = new List<float[]>(vectors.Count);
        for (var i = 0; i < vectors.Count; i++)
        {
            if (vectors[i].Length != dimension)
                continue;
            keptIds.Add(ids[i]);
            kept.Add(vectors[i]);
        }

        var block = new float[(long)kept.Count * dimension];
        for (var i = 0; i < kept.Count; i++)
            kept[i].CopyTo(block, i * dimension);

        return new RagScanIndex([.. keptIds], block, dimension, embeddingModel, generationId);
    }

    /// <summary>
    /// r27 2.5: content for the handful of chunks that survived ranking, read by
    /// id in one query. Same shape as GetChunksAsync's includeEmbeddings: false
    /// projection: everything except the embedding blob.
    /// </summary>
    public async Task<List<RagChunk>> GetChunksByIdsAsync(IReadOnlyCollection<string> ids, CancellationToken ct = default)
    {
        if (ids.Count == 0)
            return [];

        await EnsureInitializedAsync(ct);
        await using var c = new SqliteConnection(Cs); await c.OpenAsync(ct);
        await EnsureAllLegacyLineageAsync(c, ct);
        var cmd = c.CreateCommand();
        var names = new List<string>(ids.Count);
        var index = 0;
        foreach (var id in ids)
        {
            var name = $"$id{index++}";
            names.Add(name);
            cmd.Parameters.AddWithValue(name, id);
        }

        cmd.CommandText =
            "SELECT c.id,c.dataset_id,c.source_file,c.source_path,c.source_hash,c.source_modified_utc,c.source_title,c.content,c.chunk_index,c.chunk_total," +
            "c.parent_id,c.generation_id,c.source_id,c.source_revision_id,c.is_parent,c.token_count,NULL AS embedding,c.created_at,c.chunk_kind,c.heading_path,c.code_symbol_info,c.page_number,c.event_type,c.source_url " +
            $"FROM rag_chunks c JOIN rag_datasets d ON d.id = c.dataset_id WHERE c.id IN ({string.Join(",", names)}) AND c.generation_id = d.current_generation_id";

        var list = new List<RagChunk>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) list.Add(MapChunk(reader));
        return list;
    }

    /// <summary>
    /// r27 2.2: BM25 candidate ids from the FTS index rather than by tokenising
    /// the whole corpus once per query variant. Falls back to LIKE for malformed
    /// user input or unsupported MATCH syntax, exactly as ConversationStore does.
    /// </summary>
    public async Task<List<string>> SearchChunkIdsAsync(string datasetId, string query, int limit, CancellationToken ct = default)
    {
        var terms = query?.Trim() ?? string.Empty;
        if (terms.Length == 0 || limit <= 0)
            return [];

        await EnsureInitializedAsync(ct);
        await using (var lineageConnection = new SqliteConnection(Cs))
        {
            await lineageConnection.OpenAsync(ct);
            await EnsureDatasetLineageAsync(lineageConnection, datasetId, ct);
        }
        await EnsureFtsBackfilledAsync(datasetId, ct);

        await using var c = new SqliteConnection(Cs); await c.OpenAsync(ct);
        var cmd = c.CreateCommand();
        cmd.CommandText = @"
            SELECT f.id
            FROM rag_chunks_fts f
            JOIN rag_chunks c ON c.id = f.id
            JOIN rag_datasets d ON d.id = c.dataset_id
            WHERE f.dataset_id = $ds AND c.generation_id = d.current_generation_id
              AND c.is_parent = 0 AND rag_chunks_fts MATCH $q
            ORDER BY bm25(rag_chunks_fts), f.rowid LIMIT $limit";
        cmd.Parameters.AddWithValue("$ds", datasetId);
        cmd.Parameters.AddWithValue("$q", BuildMatchQuery(terms));
        cmd.Parameters.AddWithValue("$limit", limit);

        try
        {
            var ids = new List<string>();
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) ids.Add(r.GetString(0));
            return ids;
        }
        catch (SqliteException)
        {
            return await SearchChunkIdsLikeAsync(c, datasetId, terms, limit, ct);
        }
    }

    /// <summary>
    /// Each token as its own OR term, quoted so punctuation cannot be read as
    /// FTS5 syntax. Candidate generation wants recall; Bm25Scorer does the
    /// final ranking. FTS relevance is applied before the cap so common-term
    /// matches stored earlier cannot crowd out rare, relevant matches.
    /// </summary>
    private static string BuildMatchQuery(string query)
    {
        var tokens = Bm25Scorer.Tokenize(query)
            .Where(t => t.Length > 1)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(24)
            .Select(t => $"\"{t}\"")
            .ToList();

        return tokens.Count == 0 ? $"\"{query.Replace("\"", string.Empty)}\"" : string.Join(" OR ", tokens);
    }

    private static async Task<List<string>> SearchChunkIdsLikeAsync(
        SqliteConnection c, string datasetId, string query, int limit, CancellationToken ct)
    {
        var cmd = c.CreateCommand();
        cmd.CommandText = @"
            SELECT c.id FROM rag_chunks c
            JOIN rag_datasets d ON d.id = c.dataset_id
            WHERE c.dataset_id = $ds AND c.generation_id = d.current_generation_id
              AND c.is_parent = 0 AND c.content LIKE $like LIMIT $limit";
        cmd.Parameters.AddWithValue("$ds", datasetId);
        cmd.Parameters.AddWithValue("$like", $"%{query}%");
        cmd.Parameters.AddWithValue("$limit", limit);

        var ids = new List<string>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) ids.Add(r.GetString(0));
        return ids;
    }

    /// <summary>
    /// r27 2.2: existing datasets predate the FTS table. Backfilled lazily on
    /// first search of a dataset rather than at startup, so an install that
    /// never opens the RAG panel never pays for it. Idempotent: rows are keyed
    /// by chunk id and deleted before insert, so running it twice cannot
    /// duplicate anything.
    /// </summary>
    private async Task EnsureFtsBackfilledAsync(string datasetId, CancellationToken ct)
    {
        if (_ftsBackfilled.ContainsKey(datasetId))
            return;

        await using var c = new SqliteConnection(Cs); await c.OpenAsync(ct);

        await using (var check = c.CreateCommand())
        {
            check.CommandText =
                "SELECT (SELECT COUNT(*) FROM rag_chunks c JOIN rag_datasets d ON d.id = c.dataset_id " +
                "WHERE c.dataset_id=$ds AND c.generation_id = d.current_generation_id AND c.is_parent = 0) - " +
                "(SELECT COUNT(*) FROM rag_chunks_fts f JOIN rag_chunks c ON c.id = f.id JOIN rag_datasets d ON d.id = c.dataset_id " +
                "WHERE f.dataset_id=$ds AND c.generation_id = d.current_generation_id AND c.is_parent = 0)";
            check.Parameters.AddWithValue("$ds", datasetId);
            var missing = Convert.ToInt64(await check.ExecuteScalarAsync(ct) ?? 0L);
            if (missing <= 0)
            {
                _ftsBackfilled[datasetId] = true;
                return;
            }
        }

        await using (var tx = await c.BeginTransactionAsync(ct))
        {
            await using var backfill = c.CreateCommand();
            backfill.Transaction = (SqliteTransaction)tx;
            backfill.CommandText =
                "DELETE FROM rag_chunks_fts WHERE dataset_id = $ds;" +
                "INSERT INTO rag_chunks_fts (id, dataset_id, content) " +
                "SELECT c.id, c.dataset_id, c.content FROM rag_chunks c JOIN rag_datasets d ON d.id = c.dataset_id " +
                "WHERE c.dataset_id = $ds AND c.generation_id = d.current_generation_id AND c.is_parent = 0;";
            backfill.Parameters.AddWithValue("$ds", datasetId);
            await backfill.ExecuteNonQueryAsync(ct);
            await tx.CommitAsync(ct);
        }

        _ftsBackfilled[datasetId] = true;
        _logs?.Add(new RuntimeLogEntry(DateTime.UtcNow, RuntimeLogLevel.Info, RuntimeLogCategory.Rag,
            $"RAG search index backfilled for dataset {datasetId}."));
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _ftsBackfilled = new();

    public async Task<RagChunk?> GetParentChunkAsync(string parentId, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var c = new SqliteConnection(Cs); await c.OpenAsync(ct);
        await EnsureAllLegacyLineageAsync(c, ct);
        var cmd = c.CreateCommand();
        cmd.CommandText = @"
            SELECT c.id, c.dataset_id, c.source_file, c.source_path, c.source_hash,
                   c.source_modified_utc, c.source_title, c.content, c.chunk_index,
                   c.chunk_total, c.parent_id, c.generation_id, c.source_id,
                   c.source_revision_id, c.is_parent, c.token_count, c.embedding,
                   c.created_at, c.chunk_kind, c.heading_path, c.code_symbol_info,
                   c.page_number, c.event_type, c.source_url
            FROM rag_chunks c JOIN rag_datasets d ON d.id = c.dataset_id
            WHERE c.id=$id AND c.generation_id = d.current_generation_id";
        cmd.Parameters.AddWithValue("$id", parentId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? MapChunk(r) : null;
    }

    public async Task DeleteChunksForDatasetAsync(string datasetId, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var c = new SqliteConnection(Cs); await c.OpenAsync(ct);
        var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM rag_chunks WHERE dataset_id=$ds; DELETE FROM rag_chunks_fts WHERE dataset_id=$ds;";
        cmd.Parameters.AddWithValue("$ds", datasetId);
        await cmd.ExecuteNonQueryAsync(ct);
        _ftsBackfilled.TryRemove(datasetId, out _);
    }

    public async Task DeleteChunksForSourcesAsync(string datasetId, IEnumerable<string> sourcePaths, CancellationToken ct = default)
    {
        await RemoveSourcesByPublishingGenerationAsync(datasetId, sourcePaths, ct);
    }

    /// <summary>
    /// Removes sources by publishing a new complete generation. The previous
    /// generation remains query-visible until the new pointer commits.
    /// </summary>
    public async Task<int> RemoveSourcesByPublishingGenerationAsync(
        string datasetId, IEnumerable<string> sourcePaths, CancellationToken ct = default)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var paths = sourcePaths.Select(p => p.Trim()).Where(p => p.Length > 0).Distinct(comparer).ToHashSet(comparer);
        if (paths.Count == 0)
            return (await GetChunksAsync(datasetId, includeEmbeddings: false, ct)).Count;

        var existing = await GetStoredChunksAsync(datasetId, includeEmbeddings: true, ct);
        var removed = existing.Where(chunk => paths.Contains(chunk.SourcePath)
            || (string.IsNullOrWhiteSpace(chunk.SourcePath) && paths.Contains(chunk.SourceFile))).ToList();
        if (removed.Count == 0)
            return existing.Count(chunk => !chunk.IsParent);

        var dataset = (await GetDatasetsAsync(ct)).FirstOrDefault(item => item.Id == datasetId)
            ?? throw new InvalidOperationException($"RAG dataset '{datasetId}' was not found.");
        var retained = existing.Except(removed).ToList();
        var cloned = CloneForGeneration(retained);
        var embedded = cloned.Where(chunk => !chunk.IsParent).ToList();
        var stats = Bm25Scorer.BuildStats(embedded);
        var embeddingDimensions = embedded.Count == 0 ? 0 : embedded[0].Embedding.Length;
        dataset.Config.EmbeddingDimensions = embeddingDimensions;

        await using var c = new SqliteConnection(Cs);
        await c.OpenAsync(ct);
        await EnsureDatasetLineageAsync(c, datasetId, ct);
        var sources = await LoadSourceDescriptorsAsync(c, datasetId, ct);
        var revisions = await LoadSourceRevisionsAsync(c, ct);
        await PublishGenerationAsync(dataset, cloned, stats, sources, revisions,
            string.IsNullOrWhiteSpace(dataset.Config.EmbeddingModel) ? "Unknown" : dataset.Config.EmbeddingModel.Trim(),
            embeddingDimensions, ct);
        return cloned.Count(chunk => !chunk.IsParent);
    }
}
