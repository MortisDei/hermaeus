using System.Text.Json;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Hermaeus.Rag.Models;
using Hermaeus.Rag.Retrieval;
using Microsoft.Data.Sqlite;

namespace Hermaeus.Rag.Storage;

/// <summary>
/// Stores RAG datasets, chunks, embeddings and BM25 stats in SQLite.
/// Shares the same DB file as the conversation store (same data dir).
/// Embeddings are stored as raw float32 BLOBs for fast deserialisation.
/// </summary>
public sealed partial class SqliteRagStore
{
    private const int SchemaVersion = 4;
    private readonly ISettingsService _settings;
    private readonly IRuntimeLogService? _logs;
    private string _initializedPath = string.Empty;
    private readonly SemaphoreSlim _initGate = new(1, 1);
    private string _cachedConnectionString = string.Empty;
    private string _cachedConnectionPath = string.Empty;
    private string DbPath
    {
        get
        {
            var dir = ResolveDataRoot();
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "conversations.db");
        }
    }
    private string Cs
    {
        get
        {
            var path = DbPath;
            if (!string.Equals(_cachedConnectionPath, path, StringComparison.Ordinal))
            {
                var builder = new SqliteConnectionStringBuilder
                {
                    DataSource = path,
                    Pooling = true,
                    ForeignKeys = true
                };

                _cachedConnectionString = builder.ToString();
                _cachedConnectionPath = path;
            }

            return _cachedConnectionString;
        }
    }

    public SqliteRagStore(ISettingsService settings, IRuntimeLogService? logs = null)
    {
        _settings = settings;
        _logs = logs;
    }

    private string ResolveDataRoot()
    {
        var configured = _settings.Settings.DataManagement.DataRootDirectory?.Trim();
        if (!string.IsNullOrWhiteSpace(configured))
            return Path.GetFullPath(configured);

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Hermaeus");
    }

    // ── Init ─────────────────────────────────────────────────────────────────

    public async Task InitializeAsync() => await EnsureInitializedAsync();

    private async Task EnsureInitializedAsync(CancellationToken ct = default)
    {
        var dbPath = DbPath;
        if (_initializedPath == dbPath && File.Exists(dbPath)) return;

        await _initGate.WaitAsync(ct);
        var operationId = OperationCorrelation.NewId();
        try
        {
            if (_initializedPath == dbPath && File.Exists(dbPath)) return;

            await using var c = new SqliteConnection(Cs);
            await c.OpenAsync(ct);
            var cmd = c.CreateCommand();
            cmd.CommandText = @"
            PRAGMA journal_mode=WAL;

            CREATE TABLE IF NOT EXISTS rag_datasets (
                id           TEXT PRIMARY KEY,
                name         TEXT NOT NULL UNIQUE,
                description  TEXT NOT NULL DEFAULT '',
                chunk_count  INTEGER NOT NULL DEFAULT 0,
                created_at   TEXT NOT NULL,
                config_json  TEXT NOT NULL DEFAULT '{}',
                current_generation_id TEXT
            );

            CREATE TABLE IF NOT EXISTS rag_chunks (
                id           TEXT PRIMARY KEY,
                dataset_id   TEXT NOT NULL REFERENCES rag_datasets(id) ON DELETE CASCADE,
                source_file  TEXT NOT NULL,
                source_path  TEXT NOT NULL DEFAULT '',
                source_hash  TEXT NOT NULL DEFAULT '',
                source_modified_utc TEXT,
                source_title TEXT NOT NULL,
                content      TEXT NOT NULL,
                chunk_index  INTEGER NOT NULL DEFAULT 0,
                chunk_total  INTEGER NOT NULL DEFAULT 1,
                parent_id    TEXT,
                generation_id TEXT NOT NULL DEFAULT '',
                source_id    TEXT NOT NULL DEFAULT '',
                source_revision_id TEXT NOT NULL DEFAULT '',
                token_count  INTEGER NOT NULL DEFAULT 0,
                embedding    BLOB,
                created_at   TEXT NOT NULL
            );

            -- r27 02-retrieval-that-scales.md 2.2: candidate generation for BM25.
            -- Mirrors what ConversationStore already does for conversations.
            -- FTS5 finds the candidates; Bm25Scorer still scores them, so the
            -- ranking among chunks that matter does not move.
            CREATE VIRTUAL TABLE IF NOT EXISTS rag_chunks_fts USING fts5(
                id UNINDEXED,
                dataset_id UNINDEXED,
                content
            );

            CREATE INDEX IF NOT EXISTS idx_rag_chunks_ds     ON rag_chunks(dataset_id);
            CREATE INDEX IF NOT EXISTS idx_rag_chunks_parent ON rag_chunks(parent_id);
            CREATE INDEX IF NOT EXISTS idx_rag_chunks_source ON rag_chunks(dataset_id, source_path);

            CREATE TABLE IF NOT EXISTS rag_bm25_stats (
                dataset_id TEXT PRIMARY KEY REFERENCES rag_datasets(id) ON DELETE CASCADE,
                stats_json TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS rag_sources (
                source_id TEXT PRIMARY KEY,
                dataset_id TEXT NOT NULL,
                watch_root_id TEXT,
                relative_locator TEXT NOT NULL,
                kind TEXT NOT NULL,
                root_identity TEXT
            );

            CREATE TABLE IF NOT EXISTS rag_source_revisions (
                revision_id TEXT PRIMARY KEY,
                source_id TEXT NOT NULL,
                content_hash TEXT NOT NULL,
                source_evidence TEXT NOT NULL,
                embedding_identity TEXT NOT NULL,
                state TEXT NOT NULL,
                created_at TEXT NOT NULL,
                previous_revision_id TEXT,
                source_modified_utc TEXT
            );

            CREATE TABLE IF NOT EXISTS rag_dataset_generations (
                generation_id TEXT PRIMARY KEY,
                dataset_id TEXT NOT NULL,
                embedding_identity TEXT NOT NULL,
                embedding_dimensions INTEGER NOT NULL,
                state TEXT NOT NULL,
                created_at TEXT NOT NULL,
                published_at TEXT,
                chunk_count INTEGER NOT NULL,
                previous_generation_id TEXT
            );

            CREATE TABLE IF NOT EXISTS rag_generation_bm25_stats (
                generation_id TEXT PRIMARY KEY,
                stats_json TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_rag_source_revisions_source ON rag_source_revisions(source_id, created_at);
            CREATE INDEX IF NOT EXISTS idx_rag_generations_dataset ON rag_dataset_generations(dataset_id, created_at);

            CREATE TABLE IF NOT EXISTS rag_query_traces (
                id TEXT PRIMARY KEY,
                dataset_id TEXT NOT NULL,
                question TEXT NOT NULL,
                expanded_question TEXT NOT NULL,
                query_variants_json TEXT NOT NULL DEFAULT '[]',
                planner_notes TEXT NOT NULL DEFAULT '',
                context_token_budget INTEGER NOT NULL DEFAULT 0,
                context_packing_summary TEXT NOT NULL DEFAULT '',
                refused INTEGER NOT NULL DEFAULT 0,
                refusal_reason TEXT NOT NULL DEFAULT '',
                model_id TEXT NOT NULL,
                retrieval_latency_ms INTEGER NOT NULL DEFAULT 0,
                total_latency_ms INTEGER NOT NULL DEFAULT 0,
                grounding_score REAL NOT NULL DEFAULT 0,
                grounding_mode TEXT NOT NULL DEFAULT 'TokenOverlap',
                retrieved_chunks_json TEXT NOT NULL DEFAULT '[]',
                selected_context_json TEXT NOT NULL DEFAULT '[]',
                created_at TEXT NOT NULL
            );";
            await cmd.ExecuteNonQueryAsync(ct);
            await SqliteMigrationRunner.ApplyAsync(c, "rag", SchemaVersion,
            [
                new SqliteMigration(1, async (db, token) =>
                {
                    var changed = false;
                    changed |= await EnsureColumnAsync(db, "rag_chunks", "source_path", "TEXT NOT NULL DEFAULT ''", token);
                    changed |= await EnsureColumnAsync(db, "rag_chunks", "source_hash", "TEXT NOT NULL DEFAULT ''", token);
                    changed |= await EnsureColumnAsync(db, "rag_chunks", "source_modified_utc", "TEXT", token);
                    changed |= await EnsureColumnAsync(db, "rag_chunks", "chunk_kind", "TEXT NOT NULL DEFAULT 'PlainText'", token);
                    changed |= await EnsureColumnAsync(db, "rag_chunks", "heading_path", "TEXT", token);
                    changed |= await EnsureColumnAsync(db, "rag_chunks", "code_symbol_info", "TEXT", token);
                    changed |= await EnsureColumnAsync(db, "rag_chunks", "page_number", "INTEGER", token);
                    changed |= await EnsureColumnAsync(db, "rag_chunks", "event_type", "TEXT", token);
                    changed |= await EnsureColumnAsync(db, "rag_chunks", "source_url", "TEXT", token);
                    changed |= await EnsureColumnAsync(db, "rag_query_traces", "query_variants_json", "TEXT NOT NULL DEFAULT '[]'", token);
                    changed |= await EnsureColumnAsync(db, "rag_query_traces", "planner_notes", "TEXT NOT NULL DEFAULT ''", token);
                    changed |= await EnsureColumnAsync(db, "rag_query_traces", "context_token_budget", "INTEGER NOT NULL DEFAULT 0", token);
                    changed |= await EnsureColumnAsync(db, "rag_query_traces", "context_packing_summary", "TEXT NOT NULL DEFAULT ''", token);
                    changed |= await EnsureColumnAsync(db, "rag_query_traces", "refused", "INTEGER NOT NULL DEFAULT 0", token);
                    changed |= await EnsureColumnAsync(db, "rag_query_traces", "refusal_reason", "TEXT NOT NULL DEFAULT ''", token);

                    // r10 01-rag-correctness.md 1.1: parent-child retrieval filtered
                    // on parent_id IS NULL, which excludes every embedded child
                    // instead of the unembedded parent bodies. is_parent is an
                    // explicit flag so the filter's intent cannot invert again.
                    var addedIsParent = await EnsureColumnAsync(db, "rag_chunks", "is_parent", "INTEGER NOT NULL DEFAULT 0", token);
                    changed |= addedIsParent;
                    if (addedIsParent)
                    {
                        await using var backfill = db.CreateCommand();
                        backfill.CommandText =
                            "UPDATE rag_chunks SET is_parent = 1 WHERE id IN " +
                            "(SELECT parent_id FROM rag_chunks WHERE parent_id IS NOT NULL)";
                        await backfill.ExecuteNonQueryAsync(token);
                    }

                    // r10 01-rag-correctness.md 1.7: SaveDatasetAsync never
                    // wrote these, so the Add-to-dataset folder pre-fill only
                    // worked within one session.
                    changed |= await EnsureColumnAsync(db, "rag_datasets", "last_ingest_path", "TEXT NOT NULL DEFAULT ''", token);
                    changed |= await EnsureColumnAsync(db, "rag_datasets", "last_ingest_utc", "TEXT", token);

                    return changed;
                }),
                new SqliteMigration(2, async (db, token) =>
                    await EnsureColumnAsync(db, "rag_datasets", "project_id", "TEXT NOT NULL DEFAULT ''", token)),
                new SqliteMigration(3, async (db, token) =>
                {
                    var changed = false;
                    changed |= await EnsureColumnAsync(db, "rag_datasets", "current_generation_id", "TEXT", token);
                    changed |= await EnsureColumnAsync(db, "rag_chunks", "generation_id", "TEXT NOT NULL DEFAULT ''", token);
                    changed |= await EnsureColumnAsync(db, "rag_chunks", "source_id", "TEXT NOT NULL DEFAULT ''", token);
                    changed |= await EnsureColumnAsync(db, "rag_chunks", "source_revision_id", "TEXT NOT NULL DEFAULT ''", token);
                    await EnsureLineageTablesAsync(db, token);
                    return changed;
                }),
                new SqliteMigration(4, async (db, token) =>
                {
                    await ScavengeStagingRowsAsync(db, token);
                    return false;
                })
            ], ct);

            // r10 01-rag-correctness.md 1.2: DeleteDatasetAsync used to rely on
            // ON DELETE CASCADE, but no connection ever enabled foreign key
            // enforcement, so every deleted dataset left its chunks and BM25
            // stats behind forever. One-time sweep for rows already orphaned
            // by that bug; DeleteDatasetAsync now deletes explicitly so this
            // should find nothing on a healthy store going forward.
            await CleanupOrphanedRowsAsync(c, ct);

            _logs?.Add(new RuntimeLogEntry(
                DateTime.UtcNow,
                RuntimeLogLevel.Info,
                RuntimeLogCategory.Rag,
                $"RAG database opened with mode=read-write, pooling=enabled, foreign_keys=enabled, journal={await ReadJournalModeAsync(c, ct)}, schema_target={SchemaVersion}.",
                operationId));

            _initializedPath = dbPath;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logs?.Add(new RuntimeLogEntry(
                DateTime.UtcNow,
                RuntimeLogLevel.Error,
                RuntimeLogCategory.Rag,
                $"RAG database initialization failed: exception={ex.GetType().Name}.",
                operationId));
            throw;
        }
        finally
        {
            _initGate.Release();
        }
    }

    private static async Task<string> ReadJournalModeAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode";
        return Convert.ToString(await command.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture) ?? "Unknown";
    }

    private async Task CleanupOrphanedRowsAsync(SqliteConnection c, CancellationToken ct)
    {
        await using var tx = await c.BeginTransactionAsync(ct);

        await using var chunksCmd = c.CreateCommand();
        chunksCmd.Transaction = (SqliteTransaction)tx;
        chunksCmd.CommandText = "DELETE FROM rag_chunks WHERE dataset_id NOT IN (SELECT id FROM rag_datasets)";
        var orphanedChunks = await chunksCmd.ExecuteNonQueryAsync(ct);

        await using var ftsCmd = c.CreateCommand();
        ftsCmd.Transaction = (SqliteTransaction)tx;
        ftsCmd.CommandText = "DELETE FROM rag_chunks_fts WHERE id NOT IN (SELECT id FROM rag_chunks)";
        await ftsCmd.ExecuteNonQueryAsync(ct);

        await using var statsCmd = c.CreateCommand();
        statsCmd.Transaction = (SqliteTransaction)tx;
        statsCmd.CommandText = "DELETE FROM rag_bm25_stats WHERE dataset_id NOT IN (SELECT id FROM rag_datasets)";
        var orphanedStats = await statsCmd.ExecuteNonQueryAsync(ct);

        await tx.CommitAsync(ct);

        if (orphanedChunks > 0 || orphanedStats > 0)
            _logs?.Add(new RuntimeLogEntry(DateTime.UtcNow, RuntimeLogLevel.Info, RuntimeLogCategory.Rag,
                $"RAG store cleanup: removed {orphanedChunks} orphaned chunk row(s) and {orphanedStats} orphaned BM25 stats row(s) left behind by deleted datasets."));
    }

    private static async Task EnsureLineageTablesAsync(SqliteConnection c, CancellationToken ct)
    {
        await using var command = c.CreateCommand();
        command.CommandText = @"
            CREATE TABLE IF NOT EXISTS rag_sources (
                source_id TEXT PRIMARY KEY,
                dataset_id TEXT NOT NULL,
                watch_root_id TEXT,
                relative_locator TEXT NOT NULL,
                kind TEXT NOT NULL,
                root_identity TEXT
            );
            CREATE TABLE IF NOT EXISTS rag_source_revisions (
                revision_id TEXT PRIMARY KEY,
                source_id TEXT NOT NULL,
                content_hash TEXT NOT NULL,
                source_evidence TEXT NOT NULL,
                embedding_identity TEXT NOT NULL,
                state TEXT NOT NULL,
                created_at TEXT NOT NULL,
                previous_revision_id TEXT,
                source_modified_utc TEXT
            );
            CREATE TABLE IF NOT EXISTS rag_dataset_generations (
                generation_id TEXT PRIMARY KEY,
                dataset_id TEXT NOT NULL,
                embedding_identity TEXT NOT NULL,
                embedding_dimensions INTEGER NOT NULL,
                state TEXT NOT NULL,
                created_at TEXT NOT NULL,
                published_at TEXT,
                chunk_count INTEGER NOT NULL,
                previous_generation_id TEXT
            );
            CREATE TABLE IF NOT EXISTS rag_generation_bm25_stats (
                generation_id TEXT PRIMARY KEY,
                stats_json TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_rag_chunks_generation ON rag_chunks(dataset_id, generation_id, is_parent);
            CREATE INDEX IF NOT EXISTS idx_rag_source_revisions_source ON rag_source_revisions(source_id, created_at);
            CREATE INDEX IF NOT EXISTS idx_rag_generations_dataset ON rag_dataset_generations(dataset_id, created_at);";
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task ScavengeStagingRowsAsync(SqliteConnection c, CancellationToken ct)
    {
        var cutoff = DateTime.UtcNow.AddHours(-24).ToString("O");
        await using var command = c.CreateCommand();
        command.CommandText = @"
            DELETE FROM rag_chunks_fts
            WHERE id IN (
                SELECT c.id FROM rag_chunks c
                JOIN rag_dataset_generations g ON g.generation_id = c.generation_id
                WHERE g.state = 'Staged' AND g.created_at < $cutoff);
            DELETE FROM rag_chunks
            WHERE generation_id IN (
                SELECT generation_id FROM rag_dataset_generations
                WHERE state = 'Staged' AND created_at < $cutoff);
            DELETE FROM rag_generation_bm25_stats
            WHERE generation_id IN (
                SELECT generation_id FROM rag_dataset_generations
                WHERE state = 'Staged' AND created_at < $cutoff);
            DELETE FROM rag_dataset_generations
            WHERE state = 'Staged' AND created_at < $cutoff;
            DELETE FROM rag_source_revisions
            WHERE state = 'Staged' AND created_at < $cutoff
              AND revision_id NOT IN (SELECT source_revision_id FROM rag_chunks);";
        command.Parameters.AddWithValue("$cutoff", cutoff);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task<bool> EnsureColumnAsync(
        SqliteConnection c,
        string table,
        string column,
        string definition,
        CancellationToken ct)
    {
        await using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = $"PRAGMA table_info({table})";
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                if (string.Equals(r.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                    return false;
            }
        }

        await using var alter = c.CreateCommand();
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition}";
        await alter.ExecuteNonQueryAsync(ct);
        return true;
    }

    private static async Task ExecuteSqlAsync(
        SqliteConnection c,
        SqliteTransaction tx,
        string sql,
        CancellationToken ct,
        params (string Name, object Value)[] parameters)
    {
        await using var command = c.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task<string?> ScalarStringAsync(
        SqliteConnection c,
        SqliteTransaction? tx,
        string sql,
        CancellationToken ct,
        params (string Name, object Value)[] parameters)
    {
        await using var command = c.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        var result = await command.ExecuteScalarAsync(ct);
        return result is null or DBNull ? null : Convert.ToString(result);
    }

    private static async Task<List<RagSourceDescriptor>> LoadSourceDescriptorsAsync(
        SqliteConnection c, string datasetId, CancellationToken ct)
    {
        await using var command = c.CreateCommand();
        command.CommandText = @"
            SELECT source_id, dataset_id, watch_root_id, relative_locator, kind, root_identity
            FROM rag_sources WHERE dataset_id = $dataset ORDER BY source_id";
        command.Parameters.AddWithValue("$dataset", datasetId);
        var result = new List<RagSourceDescriptor>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var kind = Enum.TryParse<RagSourceKind>(reader.GetString(4), out var parsed)
                ? parsed : RagSourceKind.Legacy;
            result.Add(new RagSourceDescriptor(
                reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.GetString(3), kind, reader.IsDBNull(5) ? null : reader.GetString(5)));
        }

        return result;
    }

    private static async Task<List<RagSourceRevision>> LoadSourceRevisionsAsync(
        SqliteConnection c, CancellationToken ct)
    {
        await using var command = c.CreateCommand();
        command.CommandText = @"
            SELECT r.revision_id, r.source_id, r.content_hash, r.source_evidence,
                   r.embedding_identity, r.state, r.created_at, r.previous_revision_id,
                   r.source_modified_utc
            FROM rag_source_revisions r
            JOIN rag_sources s ON s.source_id = r.source_id
            ORDER BY r.created_at";
        var result = new List<RagSourceRevision>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var state = Enum.TryParse<RagSourceRevisionState>(reader.GetString(5), out var parsed)
                ? parsed : RagSourceRevisionState.Superseded;
            result.Add(new RagSourceRevision(
                reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetString(4), state, DateTime.Parse(reader.GetString(6)),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.IsDBNull(8) ? null : DateTime.Parse(reader.GetString(8))));
        }

        return result;
    }
}
