using System.Text.Json;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Hermaeus.Rag.Models;
using Hermaeus.Rag.Retrieval;
using Microsoft.Data.Sqlite;

namespace Hermaeus.Rag.Storage;

public sealed partial class SqliteRagStore
{
    private static List<RagChunk> CloneForGeneration(IReadOnlyList<RagChunk> chunks)
    {
        var ids = chunks.ToDictionary(chunk => chunk.Id, _ => Guid.NewGuid().ToString(), StringComparer.Ordinal);
        return chunks.Select(chunk => new RagChunk
        {
            Id = ids[chunk.Id],
            DatasetId = chunk.DatasetId,
            SourceFile = chunk.SourceFile,
            SourcePath = chunk.SourcePath,
            SourceHash = chunk.SourceHash,
            SourceId = chunk.SourceId,
            SourceRevisionId = chunk.SourceRevisionId,
            GenerationId = string.Empty,
            SourceModifiedUtc = chunk.SourceModifiedUtc,
            SourceTitle = chunk.SourceTitle,
            Content = chunk.Content,
            ChunkIndex = chunk.ChunkIndex,
            ChunkTotal = chunk.ChunkTotal,
            ParentId = chunk.ParentId is not null && ids.TryGetValue(chunk.ParentId, out var parentId) ? parentId : null,
            IsParent = chunk.IsParent,
            TokenCount = chunk.TokenCount,
            Embedding = [.. chunk.Embedding],
            CreatedAt = chunk.CreatedAt,
            ChunkKind = chunk.ChunkKind,
            HeadingPath = chunk.HeadingPath,
            CodeSymbolInfo = chunk.CodeSymbolInfo,
            PageNumber = chunk.PageNumber,
            EventType = chunk.EventType,
            SourceUrl = chunk.SourceUrl
        }).ToList();
    }

    private static string BuildCurrentChunkSelect(bool includeEmbeddings, bool includeParents)
    {
        var embedding = includeEmbeddings ? "c.embedding" : "NULL AS embedding";
        var parents = includeParents ? string.Empty : " AND c.is_parent = 0";
        return $@"
            SELECT c.id, c.dataset_id, c.source_file, c.source_path, c.source_hash,
                   c.source_modified_utc, c.source_title, c.content, c.chunk_index,
                   c.chunk_total, c.parent_id, c.generation_id, c.source_id,
                   c.source_revision_id, c.is_parent, c.token_count, {embedding},
                   c.created_at, c.chunk_kind, c.heading_path, c.code_symbol_info,
                   c.page_number, c.event_type, c.source_url
            FROM rag_chunks c
            JOIN rag_datasets d ON d.id = c.dataset_id
            WHERE c.dataset_id = $ds AND c.generation_id = d.current_generation_id{parents}
            ORDER BY c.source_file, c.chunk_index";
    }

    private static void ValidateGeneration(
        RagDataset dataset,
        IReadOnlyList<RagChunk> chunks,
        Bm25Stats stats,
        IReadOnlyList<RagSourceDescriptor> sources,
        IReadOnlyList<RagSourceRevision> revisions,
        string embeddingIdentity,
        int embeddingDimensions)
    {
        if (string.IsNullOrWhiteSpace(dataset.Id) || string.IsNullOrWhiteSpace(dataset.Name))
            throw new ArgumentException("A dataset id and name are required.", nameof(dataset));
        if (string.IsNullOrWhiteSpace(embeddingIdentity))
            throw new ArgumentException("Embedding identity is required.", nameof(embeddingIdentity));
        if (embeddingDimensions < 0)
            throw new ArgumentOutOfRangeException(nameof(embeddingDimensions));
        if (sources.Any(s => string.IsNullOrWhiteSpace(s.SourceId) || s.DatasetId != dataset.Id)
            || sources.Select(s => s.SourceId).Distinct(StringComparer.Ordinal).Count() != sources.Count)
            throw new ArgumentException("Source descriptors must be unique and belong to the dataset.", nameof(sources));

        var sourceIds = sources.Select(s => s.SourceId).ToHashSet(StringComparer.Ordinal);
        if (revisions.Any(r => string.IsNullOrWhiteSpace(r.RevisionId) || !sourceIds.Contains(r.SourceId))
            || revisions.Select(r => r.RevisionId).Distinct(StringComparer.Ordinal).Count() != revisions.Count)
            throw new ArgumentException("Source revisions must reference known unique sources.", nameof(revisions));
        var revisionIds = revisions.Select(r => r.RevisionId).ToHashSet(StringComparer.Ordinal);
        var chunkIds = chunks.Select(c => c.Id).ToList();
        if (chunkIds.Any(string.IsNullOrWhiteSpace)
            || chunkIds.Distinct(StringComparer.Ordinal).Count() != chunkIds.Count)
            throw new ArgumentException("Generation chunks must have unique ids.", nameof(chunks));
        if (chunks.Any(c => c.DatasetId != dataset.Id || !sourceIds.Contains(c.SourceId) || !revisionIds.Contains(c.SourceRevisionId)))
            throw new ArgumentException("Every chunk must belong to the dataset and reference its source lineage.", nameof(chunks));

        var parentIds = chunks.Where(c => c.IsParent).Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        if (chunks.Any(c => c.ParentId is not null && !parentIds.Contains(c.ParentId)))
            throw new ArgumentException("Every child chunk must reference a parent in the same generation.", nameof(chunks));

        var revisionsById = revisions.ToDictionary(r => r.RevisionId, StringComparer.Ordinal);
        foreach (var chunk in chunks)
        {
            var revision = revisionsById[chunk.SourceRevisionId];
            if (!string.Equals(revision.SourceId, chunk.SourceId, StringComparison.Ordinal)
                || !string.Equals(revision.ContentHash, chunk.SourceHash, StringComparison.Ordinal))
            {
                throw new ArgumentException("Every chunk must match its source revision identity and content hash.", nameof(chunks));
            }
        }

        var embedded = chunks.Where(c => !c.IsParent).ToList();
        if (embedded.Any(c => c.Embedding.Length == 0
            || c.Embedding.Any(value => !float.IsFinite(value))))
            throw new ArgumentException("Every non-parent chunk requires one non-empty finite embedding.", nameof(chunks));
        var dimensions = embedded.Select(c => c.Embedding.Length).Distinct().ToList();
        if (dimensions.Count > 1 || dimensions.Count == 1 && dimensions[0] != embeddingDimensions)
            throw new ArgumentException("All non-parent embeddings must have the selected identical dimension.", nameof(chunks));
        if (embedded.Count == 0 && embeddingDimensions != 0)
            throw new ArgumentException("An empty generation cannot claim an embedding dimension.", nameof(embeddingDimensions));
        if (embedded.Count != 0 && embedded.Any(c => c.Embedding.Length != embeddingDimensions))
            throw new ArgumentException("Embedding cardinality or dimensions do not match the generation.", nameof(chunks));
        if (embedded.Count != stats.TotalDocuments)
            throw new ArgumentException("BM25 statistics must cover every non-parent chunk in the generation.", nameof(stats));

        var usedRevisionIds = chunks.Select(c => c.SourceRevisionId).ToHashSet(StringComparer.Ordinal);
        if (revisions.Any(revision => usedRevisionIds.Contains(revision.RevisionId)
                && !string.Equals(revision.EmbeddingIdentity, embeddingIdentity, StringComparison.Ordinal)))
        {
            throw new ArgumentException("Every source revision in the generation must use the selected embedding identity.", nameof(revisions));
        }
    }

    private static void NormalizeWatchedSources(RagDataset dataset)
    {
        foreach (var watched in dataset.Config.WatchedSources)
        {
            if (string.IsNullOrWhiteSpace(watched.WatchRootId))
                watched.WatchRootId = RagSourceIdentity.ForWatchedRoot(dataset.Id, watched.Root);
            var identity = RagSourceIdentity.TryGetRootIdentity(watched.Root);
            if (string.IsNullOrWhiteSpace(watched.LastConfirmedRootIdentity) && identity is not null)
                watched.LastConfirmedRootIdentity = identity;
        }
    }

    private async Task EnsureAllLegacyLineageAsync(SqliteConnection c, CancellationToken ct)
    {
        var ids = new List<string>();
        await using (var command = c.CreateCommand())
        {
            command.CommandText = "SELECT id FROM rag_datasets WHERE current_generation_id IS NULL";
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) ids.Add(reader.GetString(0));
        }

        foreach (var id in ids)
            await EnsureDatasetLineageAsync(c, id, ct);
    }

    private async Task EnsureDatasetLineageAsync(SqliteConnection c, string datasetId, CancellationToken ct)
    {
        var current = await ScalarStringAsync(c, null,
            "SELECT current_generation_id FROM rag_datasets WHERE id = $id", ct, ("$id", datasetId));
        if (current is not null)
            return;

        var dataset = new RagDataset();
        await using (var command = c.CreateCommand())
        {
            command.CommandText = "SELECT name, description, chunk_count, created_at, config_json, last_ingest_path, last_ingest_utc, project_id FROM rag_datasets WHERE id = $id";
            command.Parameters.AddWithValue("$id", datasetId);
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return;
            dataset.Id = datasetId;
            dataset.Name = reader.GetString(0);
            dataset.Description = reader.GetString(1);
            dataset.ChunkCount = reader.GetInt32(2);
            dataset.CreatedAt = DateTime.Parse(reader.GetString(3));
            dataset.Config = JsonSerializer.Deserialize<RagDatasetConfig>(reader.GetString(4)) ?? new();
            dataset.LastIngestPath = reader.GetString(5);
            dataset.LastIngestUtc = reader.IsDBNull(6) ? null : DateTime.Parse(reader.GetString(6));
            dataset.ProjectId = reader.GetString(7);
        }

        var rows = new List<(string Id, string SourcePath, string SourceFile, string Hash, string? Modified, bool IsParent)>();
        await using (var command = c.CreateCommand())
        {
            command.CommandText = "SELECT id, source_path, source_file, source_hash, source_modified_utc, is_parent FROM rag_chunks WHERE dataset_id = $id";
            command.Parameters.AddWithValue("$id", datasetId);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                rows.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetInt32(5) != 0));
            }
        }

        var created = dataset.CreatedAt;
        var generationId = $"legacy-generation:{HashIdentity(datasetId)}";
        await using var tx = (SqliteTransaction)await c.BeginTransactionAsync(ct);
        await ExecuteSqlAsync(c, tx, @"
            INSERT OR IGNORE INTO rag_dataset_generations
                (generation_id, dataset_id, embedding_identity, embedding_dimensions, state, created_at, published_at, chunk_count, previous_generation_id)
            VALUES ($generation, $dataset, $embedding, $dimensions, 'Current', $created, $published, $count, NULL)", ct,
            ("$generation", generationId), ("$dataset", datasetId),
            ("$embedding", string.IsNullOrWhiteSpace(dataset.Config.EmbeddingModel) ? "Unknown" : dataset.Config.EmbeddingModel),
            ("$dimensions", Math.Max(0, dataset.Config.EmbeddingDimensions)), ("$created", created.ToString("O")),
            ("$published", created.ToString("O")), ("$count", rows.Count(r => !r.IsParent)));

        var sourceIds = new Dictionary<string, (string SourceId, string RevisionId, string Hash, string? Modified)>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var sourcePath = string.IsNullOrWhiteSpace(row.SourcePath) ? row.SourceFile : row.SourcePath;
            if (!sourceIds.TryGetValue(sourcePath, out var lineage))
            {
                var identity = RagSourceIdentity.ForSource(datasetId, null, sourcePath);
                lineage = ($"legacy-source:{HashIdentity(identity)}", $"legacy-revision:{HashIdentity(identity)}", row.Hash, row.Modified);
                sourceIds[sourcePath] = lineage;
                await ExecuteSqlAsync(c, tx, @"
                    INSERT OR IGNORE INTO rag_sources
                        (source_id, dataset_id, watch_root_id, relative_locator, kind, root_identity)
                    VALUES ($source, $dataset, NULL, $locator, 'Legacy', NULL)", ct,
                    ("$source", lineage.SourceId), ("$dataset", datasetId), ("$locator", sourcePath));
                await ExecuteSqlAsync(c, tx, @"
                    INSERT OR IGNORE INTO rag_source_revisions
                        (revision_id, source_id, content_hash, source_evidence, embedding_identity, state, created_at, previous_revision_id, source_modified_utc)
                    VALUES ($revision, $source, $hash, 'Legacy source identity is Unknown.', $embedding, 'Current', $created, NULL, $modified)", ct,
                    ("$revision", lineage.RevisionId), ("$source", lineage.SourceId), ("$hash", lineage.Hash),
                    ("$embedding", string.IsNullOrWhiteSpace(dataset.Config.EmbeddingModel) ? "Unknown" : dataset.Config.EmbeddingModel),
                    ("$created", created.ToString("O")), ("$modified", (object?)lineage.Modified ?? DBNull.Value));
            }

            await ExecuteSqlAsync(c, tx,
                "UPDATE rag_chunks SET generation_id = $generation, source_id = $source, source_revision_id = $revision WHERE id = $id",
                ct, ("$generation", generationId), ("$source", lineage.SourceId),
                ("$revision", lineage.RevisionId), ("$id", row.Id));
        }

        await ExecuteSqlAsync(c, tx,
            "UPDATE rag_datasets SET current_generation_id = $generation WHERE id = $dataset AND current_generation_id IS NULL",
            ct, ("$generation", generationId), ("$dataset", datasetId));
        await tx.CommitAsync(ct);
    }

    private static string HashIdentity(string value) => Convert.ToHexString(
        System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)))[..32];

    // ── Datasets ─────────────────────────────────────────────────────────────

    public async Task<List<RagDataset>> GetDatasetsAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var c = new SqliteConnection(Cs); await c.OpenAsync(ct);
        await EnsureAllLegacyLineageAsync(c, ct);
        var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT * FROM rag_datasets ORDER BY name";
        var list = new List<RagDataset>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) list.Add(MapDataset(r));
        return list;
    }

    public async Task SaveDatasetAsync(RagDataset ds, CancellationToken ct = default)
    {
        NormalizeWatchedSources(ds);
        await EnsureInitializedAsync(ct);
        await using var c = new SqliteConnection(Cs); await c.OpenAsync(ct);
        var cmd = c.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO rag_datasets (id,name,description,chunk_count,created_at,config_json,last_ingest_path,last_ingest_utc,project_id,current_generation_id)
            VALUES ($id,$name,$desc,$cc,$ca,$cfg,$lip,$liu,$pid,$generation)
            ON CONFLICT(id) DO UPDATE SET
                name=excluded.name, description=excluded.description,
                chunk_count=excluded.chunk_count, config_json=excluded.config_json,
                last_ingest_path=excluded.last_ingest_path, last_ingest_utc=excluded.last_ingest_utc,
                project_id=excluded.project_id,
                current_generation_id=COALESCE(excluded.current_generation_id, rag_datasets.current_generation_id)";
        cmd.Parameters.AddWithValue("$id",   ds.Id);
        cmd.Parameters.AddWithValue("$name", ds.Name);
        cmd.Parameters.AddWithValue("$desc", ds.Description);
        cmd.Parameters.AddWithValue("$cc",   ds.ChunkCount);
        cmd.Parameters.AddWithValue("$ca",   ds.CreatedAt.ToString("O"));
        cmd.Parameters.AddWithValue("$cfg",  JsonSerializer.Serialize(ds.Config));
        cmd.Parameters.AddWithValue("$lip",  ds.LastIngestPath);
        cmd.Parameters.AddWithValue("$liu",  (object?)ds.LastIngestUtc?.ToString("O") ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$pid",  ds.ProjectId.Trim());
        cmd.Parameters.AddWithValue("$generation", (object?)ds.CurrentGenerationId ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Publishes one complete dataset generation. All staged rows and the
    /// current pointer are committed together, so a failed or cancelled
    /// publication leaves the prior generation query-visible.
    /// </summary>
    public async Task<RagDatasetGeneration> PublishGenerationAsync(
        RagDataset dataset,
        IReadOnlyList<RagChunk> chunks,
        Bm25Stats stats,
        IReadOnlyList<RagSourceDescriptor> sources,
        IReadOnlyList<RagSourceRevision> revisions,
        string embeddingIdentity,
        int embeddingDimensions,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(dataset);
        ArgumentNullException.ThrowIfNull(chunks);
        ArgumentNullException.ThrowIfNull(stats);
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(revisions);

        ValidateGeneration(dataset, chunks, stats, sources, revisions, embeddingIdentity, embeddingDimensions);
        NormalizeWatchedSources(dataset);
        await EnsureInitializedAsync(ct);
        await using var c = new SqliteConnection(Cs);
        await c.OpenAsync(ct);
        await EnsureDatasetLineageAsync(c, dataset.Id, ct);
        await using var tx = (SqliteTransaction)await c.BeginTransactionAsync(ct);

        var created = DateTime.UtcNow;
        var generationId = $"generation:{Guid.NewGuid():N}";
        await ExecuteSqlAsync(c, tx, @"
            INSERT OR IGNORE INTO rag_datasets
                (id, name, description, chunk_count, created_at, config_json, last_ingest_path, last_ingest_utc, project_id, current_generation_id)
            VALUES ($id, $name, $description, 0, $created, $config, $path, $ingest, $project, NULL)", ct,
            ("$id", dataset.Id), ("$name", dataset.Name), ("$description", dataset.Description),
            ("$created", dataset.CreatedAt.ToString("O")), ("$config", JsonSerializer.Serialize(dataset.Config)),
            ("$path", dataset.LastIngestPath), ("$ingest", (object?)dataset.LastIngestUtc?.ToString("O") ?? DBNull.Value),
            ("$project", dataset.ProjectId.Trim()));
        var previousGenerationId = await ScalarStringAsync(c, tx,
            "SELECT current_generation_id FROM rag_datasets WHERE id = $id", ct, ("$id", dataset.Id));
        await ExecuteSqlAsync(c, tx, @"
            INSERT INTO rag_dataset_generations
                (generation_id, dataset_id, embedding_identity, embedding_dimensions, state, created_at, published_at, chunk_count, previous_generation_id)
            VALUES ($generation, $dataset, $embedding, $dimensions, 'Staged', $created, NULL, $count, $previous)", ct,
            ("$generation", generationId), ("$dataset", dataset.Id), ("$embedding", embeddingIdentity),
            ("$dimensions", embeddingDimensions), ("$created", created.ToString("O")),
            ("$count", chunks.Count(c => !c.IsParent)), ("$previous", (object?)previousGenerationId ?? DBNull.Value));

        foreach (var source in sources)
        {
            await ExecuteSqlAsync(c, tx, @"
                INSERT INTO rag_sources (source_id, dataset_id, watch_root_id, relative_locator, kind, root_identity)
                VALUES ($source, $dataset, $watch, $locator, $kind, $identity)
                ON CONFLICT(source_id) DO UPDATE SET
                    dataset_id = excluded.dataset_id,
                    watch_root_id = excluded.watch_root_id,
                    relative_locator = excluded.relative_locator,
                    kind = excluded.kind,
                    root_identity = excluded.root_identity", ct,
                ("$source", source.SourceId), ("$dataset", source.DatasetId),
                ("$watch", (object?)source.WatchRootId ?? DBNull.Value),
                ("$locator", source.RelativeLocator), ("$kind", source.Kind.ToString()),
                ("$identity", (object?)source.RootIdentity ?? DBNull.Value));
        }

        foreach (var revision in revisions)
        {
            await ExecuteSqlAsync(c, tx, @"
                INSERT INTO rag_source_revisions
                    (revision_id, source_id, content_hash, source_evidence, embedding_identity, state, created_at, previous_revision_id, source_modified_utc)
                VALUES ($revision, $source, $hash, $evidence, $embedding, 'Staged', $created, $previous, $modified)
                ON CONFLICT(revision_id) DO UPDATE SET
                    content_hash = excluded.content_hash,
                    source_evidence = excluded.source_evidence,
                    embedding_identity = excluded.embedding_identity,
                    source_modified_utc = excluded.source_modified_utc", ct,
                ("$revision", revision.RevisionId), ("$source", revision.SourceId),
                ("$hash", revision.ContentHash), ("$evidence", revision.SourceEvidence),
                ("$embedding", revision.EmbeddingIdentity), ("$created", revision.CreatedAtUtc.ToString("O")),
                ("$previous", (object?)revision.PreviousRevisionId ?? DBNull.Value),
                ("$modified", (object?)revision.SourceModifiedUtc?.ToString("O") ?? DBNull.Value));
        }

        foreach (var chunk in chunks)
        {
            await ExecuteSqlAsync(c, tx, @"
                INSERT INTO rag_chunks
                    (id, dataset_id, source_file, source_path, source_hash, source_modified_utc, source_title, content,
                     chunk_index, chunk_total, parent_id, generation_id, source_id, source_revision_id, is_parent,
                     token_count, embedding, created_at, chunk_kind, heading_path, code_symbol_info, page_number, event_type, source_url)
                VALUES ($id, $dataset, $file, $path, $hash, $modified, $title, $content,
                        $index, $total, $parent, $generation, $source, $revision, $isParent,
                        $tokens, $embedding, $created, $kind, $heading, $symbol, $page, $event, $url)", ct,
                ("$id", chunk.Id), ("$dataset", dataset.Id), ("$file", chunk.SourceFile),
                ("$path", chunk.SourcePath), ("$hash", chunk.SourceHash),
                ("$modified", (object?)chunk.SourceModifiedUtc?.ToString("O") ?? DBNull.Value),
                ("$title", chunk.SourceTitle), ("$content", chunk.Content), ("$index", chunk.ChunkIndex),
                ("$total", chunk.ChunkTotal), ("$parent", (object?)chunk.ParentId ?? DBNull.Value),
                ("$generation", generationId), ("$source", chunk.SourceId), ("$revision", chunk.SourceRevisionId),
                ("$isParent", chunk.IsParent ? 1 : 0), ("$tokens", chunk.TokenCount),
                ("$embedding", EmbeddingToBytes(chunk.Embedding)), ("$created", chunk.CreatedAt.ToString("O")),
                ("$kind", chunk.ChunkKind.ToString()), ("$heading", (object?)chunk.HeadingPath ?? DBNull.Value),
                ("$symbol", (object?)chunk.CodeSymbolInfo ?? DBNull.Value), ("$page", (object?)chunk.PageNumber ?? DBNull.Value),
                ("$event", (object?)chunk.EventType ?? DBNull.Value), ("$url", (object?)chunk.SourceUrl ?? DBNull.Value));

            if (!chunk.IsParent)
            {
                await ExecuteSqlAsync(c, tx,
                    "INSERT INTO rag_chunks_fts (id, dataset_id, content) VALUES ($id, $dataset, $content)", ct,
                    ("$id", chunk.Id), ("$dataset", dataset.Id), ("$content", chunk.Content));
            }
        }

        await ExecuteSqlAsync(c, tx,
            "INSERT INTO rag_generation_bm25_stats (generation_id, stats_json, updated_at) VALUES ($generation, $stats, $updated)", ct,
            ("$generation", generationId), ("$stats", JsonSerializer.Serialize(stats)), ("$updated", created.ToString("O")));

        if (previousGenerationId is not null)
        {
            await ExecuteSqlAsync(c, tx,
                "UPDATE rag_dataset_generations SET state = 'Superseded' WHERE generation_id = $generation", ct,
                ("$generation", previousGenerationId));
        }

        foreach (var source in sources)
        {
            await ExecuteSqlAsync(c, tx, @"
                UPDATE rag_source_revisions SET state = 'Superseded'
                WHERE source_id = $source AND revision_id NOT IN (
                    SELECT source_revision_id FROM rag_chunks WHERE generation_id = $generation)", ct,
                ("$source", source.SourceId), ("$generation", generationId));
        }

        await ExecuteSqlAsync(c, tx, @"
            UPDATE rag_source_revisions SET state = 'Current'
            WHERE revision_id IN (SELECT source_revision_id FROM rag_chunks WHERE generation_id = $generation)", ct,
            ("$generation", generationId));
        await ExecuteSqlAsync(c, tx, @"
            UPDATE rag_dataset_generations
            SET state = 'Current', published_at = $published
            WHERE generation_id = $generation", ct,
            ("$generation", generationId), ("$published", DateTime.UtcNow.ToString("O")));

        await ExecuteSqlAsync(c, tx, @"
            INSERT INTO rag_datasets
                (id, name, description, chunk_count, created_at, config_json, last_ingest_path, last_ingest_utc, project_id, current_generation_id)
            VALUES ($id, $name, $description, $count, $created, $config, $path, $ingest, $project, $generation)
            ON CONFLICT(id) DO UPDATE SET
                name = excluded.name, description = excluded.description, chunk_count = excluded.chunk_count,
                config_json = excluded.config_json, last_ingest_path = excluded.last_ingest_path,
                last_ingest_utc = excluded.last_ingest_utc, project_id = excluded.project_id,
                current_generation_id = excluded.current_generation_id", ct,
            ("$id", dataset.Id), ("$name", dataset.Name), ("$description", dataset.Description),
            ("$count", chunks.Count(c => !c.IsParent)), ("$created", dataset.CreatedAt.ToString("O")),
            ("$config", JsonSerializer.Serialize(dataset.Config)), ("$path", dataset.LastIngestPath),
            ("$ingest", (object?)dataset.LastIngestUtc?.ToString("O") ?? DBNull.Value),
            ("$project", dataset.ProjectId.Trim()), ("$generation", generationId));

        await ExecuteSqlAsync(c, tx, @"
            INSERT INTO rag_bm25_stats (dataset_id, stats_json, updated_at) VALUES ($dataset, $stats, $updated)
            ON CONFLICT(dataset_id) DO UPDATE SET stats_json = excluded.stats_json, updated_at = excluded.updated_at", ct,
            ("$dataset", dataset.Id), ("$stats", JsonSerializer.Serialize(stats)), ("$updated", created.ToString("O")));

        await tx.CommitAsync(ct);
        dataset.CurrentGenerationId = generationId;
        dataset.ChunkCount = chunks.Count(c => !c.IsParent);
        return new RagDatasetGeneration(generationId, dataset.Id, embeddingIdentity, embeddingDimensions,
            RagDatasetGenerationState.Current, created, DateTime.UtcNow, dataset.ChunkCount, previousGenerationId);
    }

    public async Task<List<RagChunk>> GetStoredChunksAsync(
        string datasetId, bool includeEmbeddings = true, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var c = new SqliteConnection(Cs);
        await c.OpenAsync(ct);
        await EnsureDatasetLineageAsync(c, datasetId, ct);
        var cmd = c.CreateCommand();
        cmd.CommandText = BuildCurrentChunkSelect(includeEmbeddings, includeParents: true);
        cmd.Parameters.AddWithValue("$ds", datasetId);
        var list = new List<RagChunk>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) list.Add(MapChunk(reader));
        return list;
    }

    public async Task<List<RagDatasetGeneration>> GetGenerationHistoryAsync(
        string datasetId, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var c = new SqliteConnection(Cs);
        await c.OpenAsync(ct);
        await EnsureDatasetLineageAsync(c, datasetId, ct);
        await using var command = c.CreateCommand();
        command.CommandText = @"
            SELECT generation_id, dataset_id, embedding_identity, embedding_dimensions,
                   state, created_at, published_at, chunk_count, previous_generation_id
            FROM rag_dataset_generations
            WHERE dataset_id = $dataset
            ORDER BY created_at DESC";
        command.Parameters.AddWithValue("$dataset", datasetId);
        var result = new List<RagDatasetGeneration>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) result.Add(MapGeneration(reader));
        return result;
    }
}
