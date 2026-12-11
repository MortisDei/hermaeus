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
    /// <summary>
    /// Clears the embedding (and its dimension) on every row that mismatches
    /// the current embedding model, then kicks off a background re-embed.
    /// User-clicked only from the Memories page (r16 02-memory-integrity.md
    /// 2.4 explicit rejection: a settings/model change must never trigger
    /// this automatically). Returns how many rows were cleared.
    /// </summary>
    public async Task<int> ClearMismatchedEmbeddingsAsync(CancellationToken ct = default)
    {
        if (_embeddings is null) return 0;
        await EnsureInitializedAsync(ct);

        var currentDim = await ProbeCurrentDimensionAsync(ct);
        if (currentDim is null) return 0;

        await using var c = new SqliteConnection(Cs);
        await c.OpenAsync(ct);
        await EnsureLegacyAssertionsAsync(c, ct);
        var cmd = c.CreateCommand();
        cmd.CommandText = @"
            UPDATE memories
            SET embedding = NULL, embedding_dim = NULL
            WHERE id IN (
                SELECT m.id
                FROM memories m
                JOIN knowledge_assertions a ON a.assertion_id = m.id
                JOIN knowledge_revisions r ON r.revision_id = a.current_revision_id
                WHERE r.status = 'Current' AND m.embedding IS NOT NULL
                  AND length(m.embedding) != $bytes)";
        cmd.Parameters.AddWithValue("$bytes", currentDim.Value * sizeof(float));
        var cleared = await cmd.ExecuteNonQueryAsync(ct);

        if (cleared > 0)
            _ = Task.Run(RunEmbeddingBackfillObservedAsync);

        return cleared;
    }

    private async Task<int?> ProbeCurrentDimensionAsync(CancellationToken ct)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(_queryEmbedTimeout);
            var probe = await _embeddings!.EmbedAsync("hermaeus-memory-dimension-probe", timeoutCts.Token);
            return probe.Length;
        }
        catch
        {
            return null;
        }
    }

    private string ResolveEmbeddingEndpoint()
    {
        var configured = _settings.Settings.Rag.EmbeddingBaseUrl?.Trim();
        return !string.IsNullOrWhiteSpace(configured)
            ? configured.TrimEnd('/')
            : _settings.Settings.Llm.LlamaCppBaseUrl.TrimEnd('/');
    }

    public async Task MarkRecalledAsync(IEnumerable<string> ids, CancellationToken ct = default)
    {
        var idList = ids?.Where(i => !string.IsNullOrWhiteSpace(i)).Distinct(StringComparer.Ordinal).ToList() ?? [];
        if (idList.Count == 0) return;

        await EnsureInitializedAsync(ct);
        await using var c = new SqliteConnection(Cs);
        await c.OpenAsync(ct);
        await EnsureLegacyAssertionsAsync(c, ct);
        var now = DateTime.UtcNow.ToString("O");
        foreach (var id in idList)
        {
            var cmd = c.CreateCommand();
            cmd.CommandText = @"
                UPDATE memories
                SET recall_count = recall_count + 1, last_recalled_at = $now
                WHERE id IN (
                    SELECT m.id
                    FROM memories m
                    JOIN knowledge_assertions a ON a.assertion_id = m.id
                    JOIN knowledge_revisions r ON r.revision_id = a.current_revision_id
                    WHERE r.status = 'Current' AND m.id = $id)";
            cmd.Parameters.AddWithValue("$now", now);
            cmd.Parameters.AddWithValue("$id", id);
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }

    public async Task<int> ArchiveStaleMemoriesAsync(double importanceFloor = 0.05, int unrecalledForDays = 180, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        var candidates = await GetAllAsync(includeArchived: false, ct);
        var now = DateTime.UtcNow;
        var archived = 0;

        await using var c = new SqliteConnection(Cs);
        await c.OpenAsync(ct);
        await EnsureLegacyAssertionsAsync(c, ct);

        foreach (var memory in candidates)
        {
            if (memory.IsPinned) continue;

            // ExpirationDate (r16 02-memory-integrity.md 2.3): set by
            // auto-summary when Memory.AutoArchiveAfterDays > 0, but never
            // enforced anywhere before this - a placebo setting. A past
            // expiry archives regardless of the staleness/importance rule
            // below, same as every other lifecycle rule pinning overrides.
            var expired = memory.ExpirationDate is { } expiration && expiration <= now;
            if (!expired)
            {
                var reference = memory.LastRecalledAt ?? memory.UpdatedAt;
                if ((now - reference).TotalDays < unrecalledForDays) continue;
                if (MemoryLifecycle.ComputeEffectiveImportance(memory, now) >= importanceFloor) continue;
            }

            // Narrow update (r11 3.5): the full SaveAsync re-embeds unchanged
            // content (one HTTP call per archived row) purely to flip a
            // status flag. Archiving touches only is_archived/updated_at;
            // content/tags/title are unchanged, so the FTS index needs no
            // rewrite either.
            var cmd = c.CreateCommand();
            cmd.CommandText = @"
                UPDATE memories SET is_archived = 1, updated_at = $ua WHERE id = $id;
                UPDATE knowledge_revisions
                SET status = 'Archived'
                WHERE revision_id = (SELECT current_revision_id FROM knowledge_assertions WHERE assertion_id = $id)";
            cmd.Parameters.AddWithValue("$ua", now.ToString("O"));
            cmd.Parameters.AddWithValue("$id", memory.Id);
            await cmd.ExecuteNonQueryAsync(ct);
            archived++;
        }

        return archived;
    }

    private static byte[] ToBlob(float[] vector)
    {
        var bytes = new byte[vector.Length * sizeof(float)];
        Buffer.BlockCopy(vector, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    private static float[] FromBlob(byte[] blob)
    {
        var vector = new float[blob.Length / sizeof(float)];
        Buffer.BlockCopy(blob, 0, vector, 0, blob.Length);
        return vector;
    }

    private static double CosineSimilarity(float[] a, float[] b)
    {
        if (a.Length != b.Length || a.Length == 0) return 0.0;
        double dot = 0, na = 0, nb = 0;
        for (var i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
            na += a[i] * a[i];
            nb += b[i] * b[i];
        }

        return na <= 0 || nb <= 0 ? 0.0 : dot / (Math.Sqrt(na) * Math.Sqrt(nb));
    }

    public async Task<List<Memory>> GetByImportanceAsync(double minScore, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var c = new SqliteConnection(Cs);
        await c.OpenAsync(ct);
        await EnsureLegacyAssertionsAsync(c, ct);
        var cmd = c.CreateCommand();
        cmd.CommandText = CurrentProjectionSql("AND m.importance_score >= $score AND m.is_archived = 0 ORDER BY m.importance_score DESC, m.updated_at DESC");
        cmd.Parameters.AddWithValue("$score", minScore);
        var r = new List<Memory>();
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct)) r.Add(Map(rd));
        return r;
    }

    public async Task<List<Memory>> GetRecentAsync(int limit = 10, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var c = new SqliteConnection(Cs);
        await c.OpenAsync(ct);
        await EnsureLegacyAssertionsAsync(c, ct);
        var cmd = c.CreateCommand();
        cmd.CommandText = CurrentProjectionSql("AND m.is_archived = 0 ORDER BY m.updated_at DESC LIMIT $limit");
        cmd.Parameters.AddWithValue("$limit", Math.Max(1, limit));
        var r = new List<Memory>();
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct)) r.Add(Map(rd));
        return r;
    }

    public async Task<List<Memory>> GetRecentByConversationAsync(string conversationId, int limit = 10, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var c = new SqliteConnection(Cs);
        await c.OpenAsync(ct);
        await EnsureLegacyAssertionsAsync(c, ct);
        var cmd = c.CreateCommand();
        cmd.CommandText = CurrentProjectionSql("AND m.source_conversation_id = $src AND m.is_archived = 0 ORDER BY m.updated_at DESC LIMIT $limit");
        cmd.Parameters.AddWithValue("$src", conversationId);
        cmd.Parameters.AddWithValue("$limit", Math.Max(1, limit));
        var r = new List<Memory>();
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct)) r.Add(Map(rd));
        return r;
    }

    public async Task<int> GetCountByConversationAsync(string conversationId, bool includeArchived = false, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var c = new SqliteConnection(Cs);
        await c.OpenAsync(ct);
        await EnsureLegacyAssertionsAsync(c, ct);
        var cmd = c.CreateCommand();
        cmd.CommandText = includeArchived
            ? "SELECT COUNT(1) FROM memories m JOIN knowledge_assertions a ON a.assertion_id = m.id JOIN knowledge_revisions r ON r.revision_id = a.current_revision_id WHERE r.status IN ('Current', 'Archived') AND m.source_conversation_id = $src"
            : "SELECT COUNT(1) FROM memories m JOIN knowledge_assertions a ON a.assertion_id = m.id JOIN knowledge_revisions r ON r.revision_id = a.current_revision_id WHERE r.status = 'Current' AND m.source_conversation_id = $src AND m.is_archived = 0";
        cmd.Parameters.AddWithValue("$src", conversationId ?? (object)DBNull.Value);
        var scalar = await cmd.ExecuteScalarAsync(ct);
        return Convert.ToInt32(scalar ?? 0);
    }

    public async Task<Dictionary<string,int>> GetCountsByConversationAsync(IEnumerable<string> conversationIds, bool includeArchived = false, CancellationToken ct = default)
    {
        var ids = conversationIds?.Where(i => !string.IsNullOrWhiteSpace(i)).Distinct().ToList() ?? new List<string>();
        var result = new Dictionary<string,int>(StringComparer.Ordinal);
        if (ids.Count == 0) return result;

        await EnsureInitializedAsync(ct);
        await using var c = new SqliteConnection(Cs);
        await c.OpenAsync(ct);
        await EnsureLegacyAssertionsAsync(c, ct);
        var cmd = c.CreateCommand();

        // build parameter list: $p0, $p1, ...
        var paramNames = ids.Select((id, idx) => "$p" + idx).ToList();
        var inClause = string.Join(',', paramNames);
        cmd.CommandText = includeArchived
            ? $"SELECT m.source_conversation_id, COUNT(1) as cnt FROM memories m JOIN knowledge_assertions a ON a.assertion_id = m.id JOIN knowledge_revisions r ON r.revision_id = a.current_revision_id WHERE r.status IN ('Current', 'Archived') AND m.source_conversation_id IN ({inClause}) GROUP BY m.source_conversation_id"
            : $"SELECT m.source_conversation_id, COUNT(1) as cnt FROM memories m JOIN knowledge_assertions a ON a.assertion_id = m.id JOIN knowledge_revisions r ON r.revision_id = a.current_revision_id WHERE r.status = 'Current' AND m.source_conversation_id IN ({inClause}) AND m.is_archived = 0 GROUP BY m.source_conversation_id";

        for (var i = 0; i < ids.Count; i++)
            cmd.Parameters.AddWithValue(paramNames[i], ids[i]);

        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct))
        {
            var id = GetString(rd, "source_conversation_id", "");
            var cnt = GetInt(rd, "cnt", 0);
            if (!string.IsNullOrEmpty(id)) result[id] = cnt;
        }

        // ensure all requested ids have an entry (0 if missing)
        foreach (var id in ids)
            if (!result.ContainsKey(id)) result[id] = 0;

        return result;
    }

    private static async Task UpsertFtsAsync(
        SqliteConnection c,
        Memory memory,
        string tagsJson,
        CancellationToken ct,
        SqliteTransaction? tx = null)
    {
        await using var delete = c.CreateCommand();
        delete.Transaction = tx;
        delete.CommandText = "DELETE FROM memories_fts WHERE id = $id";
        delete.Parameters.AddWithValue("$id", memory.Id);
        await delete.ExecuteNonQueryAsync(ct);

        await using var insert = c.CreateCommand();
        insert.Transaction = tx;
        insert.CommandText = @"
            INSERT INTO memories_fts (id, category, content, tags)
            VALUES ($id, $cat, $content, $tags)";
        insert.Parameters.AddWithValue("$id", memory.Id);
        insert.Parameters.AddWithValue("$cat", memory.Category);
        insert.Parameters.AddWithValue("$content", memory.Content);
        insert.Parameters.AddWithValue("$tags", tagsJson);
        await insert.ExecuteNonQueryAsync(ct);
    }

    private static async Task<bool> TableExistsAsync(SqliteConnection c, string table, CancellationToken ct)
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $table";
        cmd.Parameters.AddWithValue("$table", table);
        var value = await cmd.ExecuteScalarAsync(ct);
        return value is not null;
    }

    private static async Task<List<Memory>> SearchLikeAsync(SqliteConnection c, string q, CancellationToken ct)
    {
        var cmd = c.CreateCommand();
        cmd.CommandText = CurrentProjectionSql("AND (m.content LIKE $q OR m.category LIKE $q OR m.tags_json LIKE $q) AND m.is_archived = 0 ORDER BY m.is_pinned DESC, m.importance_score DESC, m.updated_at DESC LIMIT 100");
        cmd.Parameters.AddWithValue("$q", $"%{q}%");
        var r = new List<Memory>();
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct)) r.Add(Map(rd));
        return r;
    }

    private static string BuildFtsQuery(string query)
    {
        var terms = query
            .Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(t => t.Trim())
            .Where(t => t.Length >= 2)
            .Select(t => t.Replace("\"", "\"\"", StringComparison.Ordinal))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(8)
            .ToList();

        if (terms.Count == 0)
            return string.Empty;

        return string.Join(" AND ", terms.Select(t => $"\"{t}\"*"));
    }

    private static Memory Map(SqliteDataReader r)
    {
        var sourceConversationId = GetStringNullable(r, "source_conversation_id");
        var legacyRelatedIds = DeserializeRelationships(GetString(r, "relationships_json", "[]"));
        var relationships = KnowledgeRelationshipSemantics.Normalize(
            DeserializeTypedRelationships(GetString(r, "typed_relationships_json", "[]")),
            legacyRelatedIds);
        return new Memory
        {
            Id = GetString(r, "id"),
            RevisionId = GetStringNullable(r, "current_revision_id"),
            Category = GetString(r, "category", "facts"),
            Content = GetString(r, "content"),
            CreatedAt = SqliteDateTime.Parse(GetString(r, "created_at")),
            UpdatedAt = SqliteDateTime.Parse(GetString(r, "updated_at")),
            SourceConversationId = sourceConversationId,
            Source = ResolveSource(GetStringNullable(r, "source_json"), sourceConversationId),
            ImportanceScore = GetDouble(r, "importance_score", 0.5),
            Tags = JsonSerializer.Deserialize<List<string>>(GetString(r, "tags_json", "[]")) ?? [],
            IsPinned = GetInt(r, "is_pinned") != 0,
            IsArchived = GetInt(r, "is_archived") != 0,
            FrequencyCount = GetInt(r, "frequency_count", 1),
            LastMergeTime = GetDateTimeNullable(r, "last_merge_time"),
            ExpirationDate = GetDateTimeNullable(r, "expiration_date"),
            RelatedMemoryIds = legacyRelatedIds,
            Relationships = relationships,
            IsEncrypted = GetInt(r, "is_encrypted") != 0,
            Scope = Enum.TryParse<MemoryScope>(GetString(r, "scope", "Global"), out var scope) ? scope : MemoryScope.Global,
            ScopeId = GetString(r, "scope_id"),
            Title = GetString(r, "title"),
            RecallCount = GetInt(r, "recall_count"),
            LastRecalledAt = GetDateTimeNullable(r, "last_recalled_at")
        };
    }

    private static List<string> DeserializeRelationships(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<string>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static List<KnowledgeRelationship> DeserializeTypedRelationships(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<KnowledgeRelationship>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>
    /// Rows written before <c>source_json</c> existed (or written by a path
    /// that only ever set <c>SourceConversationId</c>) backfill a
    /// <see cref="SourceReference"/> from that conversation id at read time
    /// instead of a data rewrite migration (docs/review/03-next-level-roadmap.md
    /// Phase 1).
    /// </summary>
    private static SourceReference? ResolveSource(string? sourceJson, string? sourceConversationId)
    {
        if (!string.IsNullOrWhiteSpace(sourceJson))
        {
            try
            {
                var deserialized = JsonSerializer.Deserialize<SourceReference>(sourceJson);
                if (deserialized is not null)
                    return deserialized;
            }
            catch (JsonException) { }
        }

        return string.IsNullOrWhiteSpace(sourceConversationId)
            ? null
            : new SourceReference(ProvenanceKind.Memory, "Conversation", Locator: sourceConversationId);
    }

    private static string GetString(SqliteDataReader r, string name, string fallback = "")
    {
        var ordinal = r.GetOrdinal(name);
        return r.IsDBNull(ordinal) ? fallback : r.GetString(ordinal);
    }

    private static string? GetStringNullable(SqliteDataReader r, string name)
    {
        var ordinal = r.GetOrdinal(name);
        return r.IsDBNull(ordinal) ? null : r.GetString(ordinal);
    }

    private static int GetInt(SqliteDataReader r, string name, int fallback = 0)
    {
        var ordinal = r.GetOrdinal(name);
        return r.IsDBNull(ordinal) ? fallback : r.GetInt32(ordinal);
    }

    private static double GetDouble(SqliteDataReader r, string name, double fallback = 0.0)
    {
        var ordinal = r.GetOrdinal(name);
        return r.IsDBNull(ordinal) ? fallback : r.GetDouble(ordinal);
    }

    private static double? GetDoubleNullable(SqliteDataReader r, string name)
    {
        var ordinal = r.GetOrdinal(name);
        return r.IsDBNull(ordinal) ? null : r.GetDouble(ordinal);
    }

    private static DateTime? GetDateTimeNullable(SqliteDataReader r, string name)
    {
        var ordinal = r.GetOrdinal(name);
        return r.IsDBNull(ordinal) ? null : SqliteDateTime.ParseNullable(r.GetString(ordinal));
    }
}
