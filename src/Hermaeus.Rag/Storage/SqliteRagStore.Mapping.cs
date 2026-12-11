using System.Text.Json;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Hermaeus.Rag.Models;
using Hermaeus.Rag.Retrieval;
using Microsoft.Data.Sqlite;

namespace Hermaeus.Rag.Storage;

public sealed partial class SqliteRagStore
{
    public async Task<Dictionary<string,string>> GetSourceHashesAsync(string datasetId, IEnumerable<string> sourcePaths, CancellationToken ct = default)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var paths = sourcePaths.Select(p => p.Trim()).Where(p => p.Length > 0).Distinct(comparer).ToList();
        var result = new Dictionary<string,string>(comparer);
        if (paths.Count == 0) return result;

        await EnsureInitializedAsync(ct);
        await using var c = new SqliteConnection(Cs); await c.OpenAsync(ct);
        await EnsureDatasetLineageAsync(c, datasetId, ct);

        foreach (var path in paths)
        {
            var file = Path.GetFileName(path);
            var cmd = c.CreateCommand();
            cmd.CommandText = @"
                SELECT c.source_hash FROM rag_chunks c
                JOIN rag_datasets d ON d.id = c.dataset_id
                WHERE c.dataset_id=$ds AND c.generation_id = d.current_generation_id
                  AND (c.source_path=$path OR (c.source_path='' AND c.source_file=$file)) LIMIT 1";
            cmd.Parameters.AddWithValue("$ds", datasetId);
            cmd.Parameters.AddWithValue("$path", path);
            cmd.Parameters.AddWithValue("$file", file);
            var val = await cmd.ExecuteScalarAsync(ct);
            if (val is string s && !string.IsNullOrWhiteSpace(s))
                result[path] = s;
        }

        return result;
    }

    // ── BM25 stats ────────────────────────────────────────────────────────────

    public async Task SaveBm25StatsAsync(string datasetId, Bm25Stats stats, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var c = new SqliteConnection(Cs); await c.OpenAsync(ct);
        var cmd = c.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO rag_bm25_stats (dataset_id,stats_json,updated_at)
            VALUES ($ds,$json,$ua)
            ON CONFLICT(dataset_id) DO UPDATE SET stats_json=excluded.stats_json, updated_at=excluded.updated_at";
        cmd.Parameters.AddWithValue("$ds",   datasetId);
        cmd.Parameters.AddWithValue("$json", JsonSerializer.Serialize(stats));
        cmd.Parameters.AddWithValue("$ua",   DateTime.UtcNow.ToString("O"));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<Bm25Stats?> GetBm25StatsAsync(string datasetId, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var c = new SqliteConnection(Cs); await c.OpenAsync(ct);
        await EnsureDatasetLineageAsync(c, datasetId, ct);
        var cmd = c.CreateCommand();
        cmd.CommandText = @"
            SELECT s.stats_json
            FROM rag_generation_bm25_stats s
            JOIN rag_datasets d ON d.current_generation_id = s.generation_id
            WHERE d.id = $ds
            UNION ALL
            SELECT legacy.stats_json FROM rag_bm25_stats legacy
            WHERE legacy.dataset_id = $ds
            LIMIT 1";
        cmd.Parameters.AddWithValue("$ds", datasetId);
        var val = await cmd.ExecuteScalarAsync(ct);
        return val is string json ? JsonSerializer.Deserialize<Bm25Stats>(json) : null;
    }

    // ── Serialisation helpers ─────────────────────────────────────────────────

    internal static byte[] EmbeddingToBytes(float[] emb)
    {
        var bytes = new byte[emb.Length * sizeof(float)];
        Buffer.BlockCopy(emb, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    internal static float[] BytesToEmbedding(byte[] bytes)
    {
        var floats = new float[bytes.Length / sizeof(float)];
        Buffer.BlockCopy(bytes, 0, floats, 0, bytes.Length);
        return floats;
    }

    // ── Mappers ──────────────────────────────────────────────────────────────

    private static RagDataset MapDataset(SqliteDataReader r) => new()
    {
        Id             = r.GetString(0),
        Name           = r.GetString(1),
        Description    = r.GetString(2),
        ChunkCount     = r.GetInt32(3),
        CreatedAt      = DateTime.Parse(r.GetString(4)),
        Config         = JsonSerializer.Deserialize<RagDatasetConfig>(r.GetString(5)) ?? new(),
        LastIngestPath = GetString(r, "last_ingest_path"),
        LastIngestUtc  = TryParseDate(GetString(r, "last_ingest_utc")),
        ProjectId      = GetString(r, "project_id"),
        CurrentGenerationId = GetNullableString(r, "current_generation_id")
    };

    private static RagChunk MapChunk(SqliteDataReader r) => new()
    {
        Id          = r.GetString(0),
        DatasetId   = r.GetString(1),
        SourceFile  = r.GetString(2),
        SourcePath  = GetString(r, "source_path"),
        SourceHash  = GetString(r, "source_hash"),
        SourceId    = GetString(r, "source_id"),
        SourceRevisionId = GetString(r, "source_revision_id"),
        GenerationId = GetString(r, "generation_id"),
        SourceModifiedUtc = TryParseDate(GetString(r, "source_modified_utc")),
        SourceTitle = GetString(r, "source_title"),
        Content     = GetString(r, "content"),
        ChunkIndex  = GetInt(r, "chunk_index"),
        ChunkTotal  = GetInt(r, "chunk_total"),
        ParentId    = r.IsDBNull(r.GetOrdinal("parent_id")) ? null : r.GetString(r.GetOrdinal("parent_id")),
        IsParent    = GetInt(r, "is_parent") != 0,
        TokenCount  = GetInt(r, "token_count"),
        Embedding   = r.IsDBNull(r.GetOrdinal("embedding")) ? [] : BytesToEmbedding((byte[])r.GetValue(r.GetOrdinal("embedding"))),
        CreatedAt   = DateTime.Parse(GetString(r, "created_at")),
        ChunkKind   = Enum.TryParse<RagChunkKind>(GetString(r, "chunk_kind"), out var ck) ? ck : RagChunkKind.PlainText,
        HeadingPath = GetNullableString(r, "heading_path"),
        CodeSymbolInfo = GetNullableString(r, "code_symbol_info"),
        PageNumber  = GetNullableInt(r, "page_number"),
        EventType   = GetNullableString(r, "event_type"),
        SourceUrl   = GetNullableString(r, "source_url")
    };

    private static RagDatasetGeneration MapGeneration(SqliteDataReader r)
    {
        var state = Enum.TryParse<RagDatasetGenerationState>(r.GetString(4), out var parsed)
            ? parsed : RagDatasetGenerationState.Superseded;
        return new RagDatasetGeneration(
            r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt32(3), state,
            DateTime.Parse(r.GetString(5)), r.IsDBNull(6) ? null : DateTime.Parse(r.GetString(6)),
            r.GetInt32(7), r.IsDBNull(8) ? null : r.GetString(8));
    }

    private static string GetString(SqliteDataReader r, string name)
    {
        if (!TryGetOrdinal(r, name, out var ordinal))
            return string.Empty;

        return r.IsDBNull(ordinal) ? string.Empty : r.GetString(ordinal);
    }

    private static int GetInt(SqliteDataReader r, string name)
    {
        if (!TryGetOrdinal(r, name, out var ordinal))
            return 0;

        return r.IsDBNull(ordinal) ? 0 : r.GetInt32(ordinal);
    }

    private static string? GetNullableString(SqliteDataReader r, string name)
    {
        if (!TryGetOrdinal(r, name, out var ordinal))
            return null;

        return r.IsDBNull(ordinal) ? null : r.GetString(ordinal);
    }

    private static int? GetNullableInt(SqliteDataReader r, string name)
    {
        if (!TryGetOrdinal(r, name, out var ordinal))
            return null;

        return r.IsDBNull(ordinal) ? null : r.GetInt32(ordinal);
    }

    private static bool TryGetOrdinal(SqliteDataReader r, string name, out int ordinal)
    {
        try
        {
            ordinal = r.GetOrdinal(name);
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            ordinal = -1;
            return false;
        }
    }

    private static DateTime? TryParseDate(string value) =>
        DateTime.TryParse(value, out var parsed) ? parsed : null;
}
