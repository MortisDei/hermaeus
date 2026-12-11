using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Hermaeus.Rag.Embeddings;
using Microsoft.Data.Sqlite;

namespace Hermaeus.Services;

public sealed partial class MemoryStore
{
    private static async Task UpdateCurrentRevisionAsync(
        SqliteConnection c,
        SqliteTransaction tx,
        string assertionId,
        string revisionId,
        CancellationToken ct) =>
        await ExecuteAsync(c, tx,
            "UPDATE knowledge_assertions SET current_revision_id = $revision WHERE assertion_id = $id",
            ct, ("$id", assertionId), ("$revision", revisionId));

    private static async Task UpdateRevisionStatusAsync(
        SqliteConnection c,
        SqliteTransaction tx,
        string revisionId,
        KnowledgeRevisionStatus status,
        CancellationToken ct) =>
        await ExecuteAsync(c, tx,
            "UPDATE knowledge_revisions SET status = $status WHERE revision_id = $revision",
            ct, ("$revision", revisionId), ("$status", status.ToString()));

    private static async Task InsertRevisionAsync(
        SqliteConnection c,
        SqliteTransaction tx,
        string assertionId,
        string revisionId,
        string? previousRevisionId,
        Memory memory,
        DateTime recordedAt,
        DateTime? effectiveFrom,
        DateTime? effectiveTo,
        KnowledgeTemporalOrigin temporalOrigin,
        IReadOnlyList<SourceReference> sources,
        KnowledgeRevisionDecision decision,
        byte[]? embedding,
        int? embeddingDim,
        KnowledgeRevisionStatus status,
        CancellationToken ct)
    {
        if (effectiveFrom is not null && effectiveTo is not null && effectiveTo <= effectiveFrom)
            throw new ArgumentException("EffectiveToUtc must be after EffectiveFromUtc.");

        await ExecuteAsync(c, tx, @"
            INSERT INTO knowledge_revisions (
                assertion_id, revision_id, previous_revision_id, content, scope,
                scope_id, category, recorded_at, effective_from, effective_to,
                temporal_origin, status, metadata_json, embedding, embedding_dim)
            VALUES ($assertion, $revision, $previous, $content, $scope, $scopeId,
                $category, $recorded, $effectiveFrom, $effectiveTo, $origin,
                $status, $metadata, $embedding, $embeddingDim)", ct,
            ("$assertion", assertionId), ("$revision", revisionId), ("$previous", previousRevisionId),
            ("$content", memory.Content), ("$scope", memory.Scope.ToString()), ("$scopeId", memory.ScopeId),
            ("$category", memory.Category), ("$recorded", recordedAt.ToString("O")),
            ("$effectiveFrom", effectiveFrom?.ToUniversalTime().ToString("O")),
            ("$effectiveTo", effectiveTo?.ToUniversalTime().ToString("O")),
            ("$origin", temporalOrigin.ToString()), ("$status", status.ToString()),
            ("$metadata", JsonSerializer.Serialize(MemoryRevisionMetadata.FromMemory(memory))),
            ("$embedding", embedding), ("$embeddingDim", embeddingDim));

        for (var i = 0; i < sources.Count; i++)
        {
            var source = sources[i];
            await ExecuteAsync(c, tx, @"
                INSERT INTO knowledge_revision_sources (
                    revision_id, ordinal, kind, title, locator, snippet, score,
                    timestamp, evidence_origin)
                VALUES ($revision, $ordinal, $kind, $title, $locator, $snippet,
                    $score, $timestamp, $origin)", ct,
                ("$revision", revisionId), ("$ordinal", i), ("$kind", source.Kind.ToString()),
                ("$title", Bound(source.Title, 512)), ("$locator", BoundNullable(source.Locator, 2048)),
                ("$snippet", BoundNullable(source.Snippet, 4096)), ("$score", source.Score),
                ("$timestamp", source.Timestamp?.ToUniversalTime().ToString("O")),
                ("$origin", source.EvidenceOrigin.ToString()));
        }

        await InsertDecisionAsync(c, tx, assertionId, revisionId, decision, ct);
    }

    private static async Task InsertDecisionAsync(
        SqliteConnection c,
        SqliteTransaction tx,
        string assertionId,
        string revisionId,
        KnowledgeRevisionDecision? decision,
        CancellationToken ct)
    {
        if (decision is null) return;
        await ExecuteAsync(c, tx, @"
            INSERT INTO knowledge_revision_decisions (
                decision_id, assertion_id, revision_id, kind, actor, reason, recorded_at)
            VALUES ($decision, $assertion, $revision, $kind, $actor, $reason, $recorded)", ct,
            ("$decision", decision.DecisionId ?? NewRevisionId()), ("$assertion", assertionId),
            ("$revision", revisionId), ("$kind", Bound(decision.Kind, 128)),
            ("$actor", Bound(decision.Actor, 128)), ("$reason", Bound(decision.Reason, 2048)),
            ("$recorded", decision.RecordedAtUtc.ToUniversalTime().ToString("O")));
    }

    private async Task EnsureLegacyAssertionsAsync(SqliteConnection c, CancellationToken ct)
    {
        var legacy = new List<(Memory Memory, byte[]? Embedding, int? EmbeddingDimension)>();
        await using (var select = c.CreateCommand())
        {
            select.CommandText = @"
                SELECT m.*, a.current_revision_id AS current_revision_id
                FROM memories m
                LEFT JOIN knowledge_assertions a ON a.assertion_id = m.id
                WHERE a.assertion_id IS NULL";
            await using var reader = await select.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var embeddingOrdinal = reader.GetOrdinal("embedding");
                var embedding = reader.IsDBNull(embeddingOrdinal) ? null : (byte[])reader[embeddingOrdinal];
                var dimensionOrdinal = reader.GetOrdinal("embedding_dim");
                var dimension = reader.IsDBNull(dimensionOrdinal) ? (int?)null : reader.GetInt32(dimensionOrdinal);
                legacy.Add((Map(reader), embedding, dimension));
            }
        }

        if (legacy.Count == 0) return;
        await using var tx = (SqliteTransaction)await c.BeginTransactionAsync(ct);
        foreach (var (memory, embedding, embeddingDimension) in legacy)
        {
            var revisionId = LegacyRevisionId(memory.Id);
            var source = memory.Source is null ? Array.Empty<SourceReference>() : new[] { memory.Source };
            var decision = new KnowledgeRevisionDecision(
                "legacy-import", "migration", "Existing memory row represented without synthetic history.",
                memory.UpdatedAt, $"legacy:{memory.Id}:decision");
            await ExecuteAsync(c, tx, @"
                INSERT OR IGNORE INTO knowledge_assertions (assertion_id, current_revision_id, created_at)
                VALUES ($id, $revision, $created)", ct,
                ("$id", memory.Id), ("$revision", revisionId), ("$created", memory.CreatedAt.ToString("O")));
            await ExecuteAsync(c, tx, @"
                INSERT OR IGNORE INTO knowledge_revisions (
                    assertion_id, revision_id, previous_revision_id, content, scope,
                    scope_id, category, recorded_at, effective_from, effective_to,
                    temporal_origin, status, metadata_json, embedding, embedding_dim)
                VALUES ($assertion, $revision, NULL, $content, $scope, $scopeId,
                    $category, $recorded, NULL, NULL, 'Unknown', $status, $metadata,
                    $embedding, $embeddingDim)", ct,
                ("$assertion", memory.Id), ("$revision", revisionId), ("$content", memory.Content),
                ("$scope", memory.Scope.ToString()), ("$scopeId", memory.ScopeId),
                ("$category", memory.Category), ("$recorded", memory.UpdatedAt.ToString("O")),
                ("$status", memory.IsArchived ? KnowledgeRevisionStatus.Archived.ToString() : KnowledgeRevisionStatus.Current.ToString()),
                ("$metadata", JsonSerializer.Serialize(MemoryRevisionMetadata.FromMemory(memory))),
                ("$embedding", embedding), ("$embeddingDim", embeddingDimension));
            for (var i = 0; i < source.Length; i++)
                await InsertSourceAsync(c, tx, revisionId, i, source[i], ct);
            await InsertDecisionAsync(c, tx, memory.Id, revisionId, decision, ct);
        }
        await tx.CommitAsync(ct);
    }

    private static string LegacyRevisionId(string assertionId) => $"legacy:{assertionId}";

    private static async Task UpsertMemoryProjectionAsync(
        SqliteConnection c,
        SqliteTransaction tx,
        Memory memory,
        byte[]? embedding,
        int? embeddingDim,
        bool replaceEmbedding,
        CancellationToken ct)
    {
        var tagsJson = JsonSerializer.Serialize(NormalizeTags(memory.Tags));
        var relationships = KnowledgeRelationshipSemantics.Normalize(memory.Relationships, memory.RelatedMemoryIds);
        var relationshipsJson = JsonSerializer.Serialize(relationships
            .Where(r => r.Kind == KnowledgeRelationshipKind.RelatedTo && r.Target.Kind == KnowledgeEntityKind.Memory)
            .Select(r => r.Target.Id)
            .Distinct(StringComparer.Ordinal)
            .ToList());
        var typedRelationshipsJson = JsonSerializer.Serialize(relationships);
        var sourceJson = memory.Source is null ? null : JsonSerializer.Serialize(memory.Source);
        await ExecuteAsync(c, tx, @"
            INSERT INTO memories (
                id, category, content, created_at, updated_at, source_conversation_id,
                importance_score, tags_json, is_pinned, is_archived, frequency_count,
                last_merge_time, expiration_date, relationships_json,
                typed_relationships_json, is_encrypted, scope, scope_id, title,
                source_json, embedding, embedding_dim)
            VALUES ($id, $category, $content, $created, $updated, $sourceConversation,
                $importance, $tags, $pinned, $archived, $frequency, $merge, $expiration,
                $relationships, $typedRelationships, $encrypted, $scope, $scopeId,
                $title, $sourceJson, $embedding, $embeddingDim)
            ON CONFLICT(id) DO UPDATE SET
                category = excluded.category,
                content = excluded.content,
                created_at = excluded.created_at,
                updated_at = excluded.updated_at,
                source_conversation_id = excluded.source_conversation_id,
                importance_score = excluded.importance_score,
                tags_json = excluded.tags_json,
                is_pinned = excluded.is_pinned,
                is_archived = excluded.is_archived,
                frequency_count = excluded.frequency_count,
                last_merge_time = excluded.last_merge_time,
                expiration_date = excluded.expiration_date,
                relationships_json = excluded.relationships_json,
                typed_relationships_json = excluded.typed_relationships_json,
                is_encrypted = excluded.is_encrypted,
                scope = excluded.scope,
                scope_id = excluded.scope_id,
                title = excluded.title,
                source_json = excluded.source_json,
                embedding = CASE WHEN $replaceEmbedding = 1 THEN excluded.embedding ELSE memories.embedding END,
                embedding_dim = CASE WHEN $replaceEmbedding = 1 THEN excluded.embedding_dim ELSE memories.embedding_dim END", ct,
            ("$id", memory.Id), ("$category", memory.Category), ("$content", memory.Content),
            ("$created", memory.CreatedAt.ToString("O")), ("$updated", memory.UpdatedAt.ToString("O")),
            ("$sourceConversation", memory.SourceConversationId), ("$importance", memory.ImportanceScore),
            ("$tags", tagsJson), ("$pinned", memory.IsPinned ? 1 : 0), ("$archived", memory.IsArchived ? 1 : 0),
            ("$frequency", memory.FrequencyCount), ("$merge", memory.LastMergeTime?.ToString("O")),
            ("$expiration", memory.ExpirationDate?.ToString("O")), ("$relationships", relationshipsJson),
            ("$typedRelationships", typedRelationshipsJson), ("$encrypted", memory.IsEncrypted ? 1 : 0),
            ("$scope", memory.Scope.ToString()), ("$scopeId", memory.ScopeId), ("$title", memory.Title),
            ("$sourceJson", sourceJson), ("$embedding", embedding), ("$embeddingDim", embeddingDim),
            ("$replaceEmbedding", replaceEmbedding ? 1 : 0));
        await UpsertFtsAsync(c, memory, tagsJson, ct, tx);
    }

    private static async Task InsertSourceAsync(
        SqliteConnection c,
        SqliteTransaction tx,
        string revisionId,
        int ordinal,
        SourceReference source,
        CancellationToken ct) =>
        await ExecuteAsync(c, tx, @"
            INSERT OR IGNORE INTO knowledge_revision_sources (
                revision_id, ordinal, kind, title, locator, snippet, score,
                timestamp, evidence_origin)
            VALUES ($revision, $ordinal, $kind, $title, $locator, $snippet,
                $score, $timestamp, $origin)", ct,
            ("$revision", revisionId), ("$ordinal", ordinal), ("$kind", source.Kind.ToString()),
            ("$title", Bound(source.Title, 512)), ("$locator", BoundNullable(source.Locator, 2048)),
            ("$snippet", BoundNullable(source.Snippet, 4096)), ("$score", source.Score),
            ("$timestamp", source.Timestamp?.ToUniversalTime().ToString("O")),
            ("$origin", source.EvidenceOrigin.ToString()));

    private static async Task<Memory?> LoadMemoryAsync(
        SqliteConnection c,
        SqliteTransaction? tx,
        string id,
        CancellationToken ct)
    {
        await using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"
            SELECT m.*, a.current_revision_id AS current_revision_id
            FROM memories m
            JOIN knowledge_assertions a ON a.assertion_id = m.id
            WHERE m.id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Map(reader) : null;
    }

    private static async Task<string?> ScalarStringAsync(
        SqliteConnection c,
        SqliteTransaction? tx,
        string sql,
        CancellationToken ct,
        params (string Name, string? Value)[] parameters)
    {
        await using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, (object?)value ?? DBNull.Value);
        var valueResult = await cmd.ExecuteScalarAsync(ct);
        return valueResult is null or DBNull ? null : Convert.ToString(valueResult, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task ExecuteAsync(
        SqliteConnection c,
        SqliteTransaction? tx,
        string sql,
        CancellationToken ct,
        params (string Name, object? Value)[] parameters)
    {
        await using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static Task ExecuteAsync(
        SqliteConnection c,
        SqliteTransaction? tx,
        string sql,
        CancellationToken ct,
        params (string Name, string? Value)[] parameters) =>
        ExecuteAsync(c, tx, sql, ct,
            parameters.Select(parameter => (parameter.Name, (object?)parameter.Value)).ToArray());

    private static async Task<StoredRevision?> LoadStoredRevisionAsync(
        SqliteConnection c,
        SqliteTransaction? tx,
        string revisionId,
        CancellationToken ct)
    {
        StoredRevision? stored = null;
        await using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT * FROM knowledge_revisions WHERE revision_id = $revision";
            cmd.Parameters.AddWithValue("$revision", revisionId);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                var scope = Enum.TryParse<MemoryScope>(GetString(reader, "scope", "Global"), out var parsedScope)
                    ? parsedScope : MemoryScope.Global;
                var status = Enum.TryParse<KnowledgeRevisionStatus>(GetString(reader, "status"), out var parsedStatus)
                    ? parsedStatus : KnowledgeRevisionStatus.Superseded;
                var origin = Enum.TryParse<KnowledgeTemporalOrigin>(GetString(reader, "temporal_origin"), out var parsedOrigin)
                    ? parsedOrigin : KnowledgeTemporalOrigin.Unknown;
                var metadataJson = GetString(reader, "metadata_json", "{}");
                var metadata = JsonSerializer.Deserialize<MemoryRevisionMetadata>(metadataJson)
                    ?? MemoryRevisionMetadata.Empty;
                stored = new StoredRevision(
                    new KnowledgeAssertionRevision(
                        GetString(reader, "assertion_id"),
                        GetString(reader, "revision_id"),
                        GetStringNullable(reader, "previous_revision_id"),
                        GetString(reader, "content"),
                        scope,
                        GetString(reader, "scope_id"),
                        GetString(reader, "category", "facts"),
                        SqliteDateTime.Parse(GetString(reader, "recorded_at")),
                        GetDateTimeNullable(reader, "effective_from"),
                        GetDateTimeNullable(reader, "effective_to"),
                        origin,
                        [],
                        status,
                        null),
                    metadata);
            }
        }

        if (stored is null) return null;
        var sources = new List<SourceReference>();
        await using (var sourceCommand = c.CreateCommand())
        {
            sourceCommand.Transaction = tx;
            sourceCommand.CommandText = "SELECT * FROM knowledge_revision_sources WHERE revision_id = $revision ORDER BY ordinal";
            sourceCommand.Parameters.AddWithValue("$revision", revisionId);
            await using var reader = await sourceCommand.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var kind = Enum.TryParse<ProvenanceKind>(GetString(reader, "kind"), out var parsedKind)
                    ? parsedKind : ProvenanceKind.Memory;
                var evidence = Enum.TryParse<EvidenceOrigin>(GetString(reader, "evidence_origin"), out var parsedEvidence)
                    ? parsedEvidence : EvidenceOrigin.Extracted;
                sources.Add(new SourceReference(
                    kind,
                    GetString(reader, "title"),
                    GetStringNullable(reader, "locator"),
                    GetStringNullable(reader, "snippet"),
                    GetDoubleNullable(reader, "score"),
                    GetDateTimeNullable(reader, "timestamp"),
                    evidence));
            }
        }

        KnowledgeRevisionDecision? decision = null;
        await using (var decisionCommand = c.CreateCommand())
        {
            decisionCommand.Transaction = tx;
            decisionCommand.CommandText = @"
                SELECT * FROM knowledge_revision_decisions
                WHERE revision_id = $revision
                ORDER BY recorded_at DESC LIMIT 1";
            decisionCommand.Parameters.AddWithValue("$revision", revisionId);
            await using var reader = await decisionCommand.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                decision = new KnowledgeRevisionDecision(
                    GetString(reader, "kind"), GetString(reader, "actor"), GetString(reader, "reason"),
                    SqliteDateTime.Parse(GetString(reader, "recorded_at")), GetString(reader, "decision_id"));
            }
        }

        return stored with
        {
            Public = stored.Public with { SourceReferences = sources, Decision = decision }
        };
    }

    /// <summary>
    /// Legacy fixture adapter. Production composition exposes the read
    /// projection and <see cref="IKnowledgeRevisionStore"/> separately; this
    /// upsert remains internal so old database fixtures can be exercised while
    /// they are lazily assigned one initial revision.
    /// </summary>
    internal async Task SaveAsync(Memory memory, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        memory.UpdatedAt = DateTime.UtcNow;
        var tagsJson = JsonSerializer.Serialize(NormalizeTags(memory.Tags));
        var relationships = KnowledgeRelationshipSemantics.Normalize(memory.Relationships, memory.RelatedMemoryIds);
        memory.Relationships = relationships;
        memory.RelatedMemoryIds = relationships
            .Where(r => r.Kind == KnowledgeRelationshipKind.RelatedTo && r.Target.Kind == KnowledgeEntityKind.Memory)
            .Select(r => r.Target.Id)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var relationshipsJson = JsonSerializer.Serialize(memory.RelatedMemoryIds);
        var typedRelationshipsJson = JsonSerializer.Serialize(relationships);
        var sourceJson = memory.Source is null ? null : JsonSerializer.Serialize(memory.Source);

        // Embedding is a recall-quality enhancement, not a correctness
        // requirement: if no embedding model is configured or the call
        // fails, save proceeds with a null blob and COALESCE below keeps
        // whatever embedding (if any) the row already had rather than
        // clobbering it. Bounded by the same query-embed timeout the query path
        // uses (r11 3.2): this save runs on the post-response path
        // (ConversationMemoryService.ApplyInjectedMemoryMarkersAsync /
        // MergeAndSaveAsync), so a hung embedding endpoint must not stall it
        // for the full HTTP timeout; the backfill path already handles rows
        // saved without an embedding.
        byte[]? embeddingBlob = null;
        int? embeddingDim = null;
        if (_embeddings is not null && !string.IsNullOrWhiteSpace(memory.Content))
        {
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(_queryEmbedTimeout);
                var vector = await _embeddings.EmbedAsync(memory.Content, timeoutCts.Token);
                embeddingBlob = ToBlob(vector);
                embeddingDim = vector.Length;
            }
            catch { }
        }

        await using var c = new SqliteConnection(Cs);
        await c.OpenAsync(ct);
        var cmd = c.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO memories (id,category,content,created_at,updated_at,source_conversation_id,importance_score,tags_json,is_pinned,is_archived,frequency_count,last_merge_time,expiration_date,relationships_json,typed_relationships_json,is_encrypted,scope,scope_id,title,source_json,embedding,embedding_dim)
            VALUES ($id,$cat,$content,$ca,$ua,$src,$imp,$tags,$pin,$arch,$freq,$merge,$exp,$rel,$typedRel,$enc,$scope,$scopeId,$title,$sourceJson,$embedding,$embeddingDim)
            ON CONFLICT(id) DO UPDATE SET
                category=excluded.category,
                content=excluded.content,
                scope=excluded.scope,
                scope_id=excluded.scope_id,
                title=excluded.title,
                updated_at=excluded.updated_at,
                importance_score=excluded.importance_score,
                tags_json=excluded.tags_json,
                is_pinned=excluded.is_pinned,
                is_archived=excluded.is_archived,
                frequency_count=excluded.frequency_count,
                last_merge_time=excluded.last_merge_time,
                expiration_date=excluded.expiration_date,
                relationships_json=excluded.relationships_json,
                typed_relationships_json=excluded.typed_relationships_json,
                is_encrypted=excluded.is_encrypted,
                source_json=excluded.source_json,
                embedding=COALESCE(excluded.embedding, memories.embedding),
                embedding_dim=COALESCE(excluded.embedding_dim, memories.embedding_dim)";

        cmd.Parameters.AddWithValue("$id", memory.Id);
        cmd.Parameters.AddWithValue("$cat", memory.Category);
        cmd.Parameters.AddWithValue("$content", memory.Content);
        cmd.Parameters.AddWithValue("$ca", memory.CreatedAt.ToString("O"));
        cmd.Parameters.AddWithValue("$ua", memory.UpdatedAt.ToString("O"));
        cmd.Parameters.AddWithValue("$src", memory.SourceConversationId ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("$imp", memory.ImportanceScore);
        cmd.Parameters.AddWithValue("$tags", tagsJson);
        cmd.Parameters.AddWithValue("$pin", memory.IsPinned ? 1 : 0);
        cmd.Parameters.AddWithValue("$arch", memory.IsArchived ? 1 : 0);
        cmd.Parameters.AddWithValue("$freq", memory.FrequencyCount);
        cmd.Parameters.AddWithValue("$merge", memory.LastMergeTime?.ToString("O") ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("$exp", memory.ExpirationDate?.ToString("O") ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("$rel", relationshipsJson);
        cmd.Parameters.AddWithValue("$typedRel", typedRelationshipsJson);
        cmd.Parameters.AddWithValue("$enc", memory.IsEncrypted ? 1 : 0);
        cmd.Parameters.AddWithValue("$scope", memory.Scope.ToString());
        cmd.Parameters.AddWithValue("$scopeId", memory.ScopeId);
        cmd.Parameters.AddWithValue("$title", memory.Title);
        cmd.Parameters.AddWithValue("$sourceJson", sourceJson ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("$embedding", (object?)embeddingBlob ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$embeddingDim", (object?)embeddingDim ?? DBNull.Value);

        await cmd.ExecuteNonQueryAsync(ct);
        await UpsertFtsAsync(c, memory, tagsJson, ct);
        await EnsureLegacyAssertionsAsync(c, ct);
        await ExecuteAsync(c, null, @"
            UPDATE knowledge_revisions
            SET status = CASE WHEN $archived = 1 THEN 'Archived' ELSE 'Current' END
            WHERE revision_id = (
                SELECT current_revision_id FROM knowledge_assertions WHERE assertion_id = $id)
              AND status <> 'Disputed'", ct,
            ("$id", memory.Id), ("$archived", memory.IsArchived ? 1 : 0));

        // Backfill runs off the send path (r9 01-send-path-latency.md 1.2): a
        // write is the other trigger point besides the startup pass, so a
        // freshly-created row without its own embedding (e.g. no embedding
        // service configured at save time) still becomes vector-recallable
        // once one is available, without taxing the next chat send.
        if (embeddingBlob is null && _embeddings is not null)
            _ = Task.Run(RunEmbeddingBackfillObservedAsync);
    }

    /// <summary>Legacy fixture adapter for permanent deletion.</summary>
    internal async Task DeleteAsync(string id, CancellationToken ct = default)
    {
        var current = await GetCurrentRevisionAsync(id, ct);
        if (current is not null)
            await HardDeleteAsync(id, current.RevisionId, ct);
    }
}
