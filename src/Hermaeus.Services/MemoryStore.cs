using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Hermaeus.Rag.Embeddings;
using Microsoft.Data.Sqlite;

namespace Hermaeus.Services;

/// <summary>
/// SQLite-based implementation of memory persistence.
/// </summary>
public sealed partial class MemoryStore : IMemoryStore, IKnowledgeRevisionStore
{
    // A hybrid scan currently scores every embedded row so paraphrases can be
    // found. It must still refuse weak semantic matches before they reach the
    // prompt, otherwise an unrelated history row becomes context merely
    // because it has an embedding.
    private const double MinimumRecallRelevance = 0.40;
    private const int SchemaVersion = 6;
    private const int KnowledgeSchemaVersion = 2;
    private const int MaxBackfillAttemptsPerRow = 5;
    /// <summary>
    /// r9 01-send-path-latency.md 1.3: how long the query and save paths wait
    /// on the embedder before falling back, rather than inheriting the HTTP
    /// client's 60 s timeout.
    ///
    /// r29 doc 04 4.5: injectable, because the two tests that prove the fallback
    /// happens proved it by waiting out the real three seconds, on both CI legs,
    /// every run. Production behaviour is unchanged: the default is this value.
    /// </summary>
    private static readonly TimeSpan DefaultQueryEmbedTimeout = TimeSpan.FromSeconds(3);

    private readonly ISettingsService _settings;
    private readonly IEmbeddingService? _embeddings;
    private readonly IRuntimeLogService? _runtimeLogs;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _backfillCooldown;
    private readonly TimeSpan _queryEmbedTimeout;
    private readonly IResourceCoordinator? _resourceCoordinator;
    private string _initializedPath = string.Empty;
    private readonly SemaphoreSlim _initGate = new(1, 1);
    private readonly SemaphoreSlim _backfillGate = new(1, 1);
    private readonly ConcurrentDictionary<string, Lazy<SharedMemorySearch>> _inFlightSearches = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (DateTime NextAttemptUtc, int Attempts)> _backfillState = new(StringComparer.Ordinal);
    private bool _queryEmbedFallbackLogged;

    private string DbPath
    {
        get
        {
            var dir = SettingsService.ResolveDataRoot(_settings.Settings);
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "memories.db");
        }
    }

    private string Cs => $"Data Source={DbPath}";

    public MemoryStore(
        ISettingsService settings,
        IEmbeddingService? embeddings = null,
        IRuntimeLogService? runtimeLogs = null,
        TimeProvider? timeProvider = null,
        TimeSpan? backfillCooldown = null,
        TimeSpan? queryEmbedTimeout = null,
        IResourceCoordinator? resourceCoordinator = null)
    {
        _settings = settings;
        _embeddings = embeddings;
        _runtimeLogs = runtimeLogs;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _backfillCooldown = backfillCooldown ?? TimeSpan.FromMinutes(10);
        _queryEmbedTimeout = queryEmbedTimeout ?? DefaultQueryEmbedTimeout;
        _resourceCoordinator = resourceCoordinator;
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
    }

    private async Task EnsureInitializedAsync(CancellationToken ct = default)
    {
        var dbPath = DbPath;
        if (_initializedPath == dbPath && File.Exists(dbPath)) return;

        await _initGate.WaitAsync(ct);
        try
        {
            if (_initializedPath == dbPath && File.Exists(dbPath)) return;

            await using var c = new SqliteConnection(Cs);
            await c.OpenAsync(ct);
            var ftsExisted = await TableExistsAsync(c, "memories_fts", ct);
            var cmd = c.CreateCommand();
            cmd.CommandText = @"
            CREATE TABLE IF NOT EXISTS memories (
                id TEXT PRIMARY KEY,
                category TEXT NOT NULL,
                content TEXT NOT NULL,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                source_conversation_id TEXT,
                importance_score REAL DEFAULT 0.5,
                tags_json TEXT DEFAULT '[]',
                is_pinned INTEGER DEFAULT 0,
                is_archived INTEGER DEFAULT 0,
                frequency_count INTEGER DEFAULT 1,
                last_merge_time TEXT,
                expiration_date TEXT,
                relationships_json TEXT DEFAULT '[]',
                typed_relationships_json TEXT DEFAULT '[]',
                is_encrypted INTEGER DEFAULT 0,
                scope TEXT NOT NULL DEFAULT 'Global',
                scope_id TEXT NOT NULL DEFAULT '',
                title TEXT NOT NULL DEFAULT ''
            );
            CREATE VIRTUAL TABLE IF NOT EXISTS memories_fts USING fts5(
                id UNINDEXED,
                category,
                content,
                tags
            );
            CREATE INDEX IF NOT EXISTS idx_category ON memories(category);
            CREATE INDEX IF NOT EXISTS idx_importance ON memories(importance_score DESC);
            CREATE INDEX IF NOT EXISTS idx_updated ON memories(updated_at DESC);
            CREATE INDEX IF NOT EXISTS idx_source_conversation ON memories(source_conversation_id);";
            await cmd.ExecuteNonQueryAsync(ct);
            await SqliteMigrationRunner.ApplyAsync(c, "memories", SchemaVersion,
            [
                new SqliteMigration(1, (_, _) => Task.FromResult(false)),
                new SqliteMigration(2, async (db, token) =>
                {
                    var changed = false;
                    changed |= await EnsureColumnAsync(db, "scope", "TEXT NOT NULL DEFAULT 'Global'", token);
                    changed |= await EnsureColumnAsync(db, "scope_id", "TEXT NOT NULL DEFAULT ''", token);
                    changed |= await EnsureColumnAsync(db, "title", "TEXT NOT NULL DEFAULT ''", token);
                    return changed;
                }),
                new SqliteMigration(3, (db, token) => EnsureColumnAsync(db, "source_json", "TEXT", token)),
                new SqliteMigration(4, async (db, token) =>
                {
                    var changed = false;
                    changed |= await EnsureColumnAsync(db, "embedding", "BLOB", token);
                    changed |= await EnsureColumnAsync(db, "recall_count", "INTEGER DEFAULT 0", token);
                    changed |= await EnsureColumnAsync(db, "last_recalled_at", "TEXT", token);
                    return changed;
                }),
                new SqliteMigration(5, (db, token) => EnsureColumnAsync(db, "embedding_dim", "INTEGER", token)),
                new SqliteMigration(6, (db, token) => EnsureColumnAsync(db, "typed_relationships_json", "TEXT DEFAULT '[]'", token))
            ], ct);
            await SqliteMigrationRunner.ApplyAsync(c, "knowledge-revisions", KnowledgeSchemaVersion,
            [
                new SqliteMigration(1, async (db, token) =>
                {
                    await using var knowledge = db.CreateCommand();
                    knowledge.CommandText = @"
                        CREATE TABLE IF NOT EXISTS knowledge_assertions (
                            assertion_id TEXT PRIMARY KEY,
                            current_revision_id TEXT,
                            created_at TEXT NOT NULL
                        );
                        CREATE TABLE IF NOT EXISTS knowledge_revisions (
                            assertion_id TEXT NOT NULL,
                            revision_id TEXT PRIMARY KEY,
                            previous_revision_id TEXT,
                            content TEXT NOT NULL,
                            scope TEXT NOT NULL,
                            scope_id TEXT NOT NULL,
                            category TEXT NOT NULL,
                            recorded_at TEXT NOT NULL,
                            effective_from TEXT,
                            effective_to TEXT,
                            temporal_origin TEXT NOT NULL,
                            status TEXT NOT NULL,
                            metadata_json TEXT NOT NULL,
                            embedding BLOB,
                            embedding_dim INTEGER
                        );
                        CREATE INDEX IF NOT EXISTS idx_knowledge_current
                            ON knowledge_assertions(current_revision_id);
                        CREATE INDEX IF NOT EXISTS idx_knowledge_revision_assertion
                            ON knowledge_revisions(assertion_id, recorded_at DESC);
                        CREATE TABLE IF NOT EXISTS knowledge_revision_sources (
                            revision_id TEXT NOT NULL,
                            ordinal INTEGER NOT NULL,
                            kind TEXT NOT NULL,
                            title TEXT NOT NULL,
                            locator TEXT,
                            snippet TEXT,
                            score REAL,
                            timestamp TEXT,
                            evidence_origin TEXT NOT NULL,
                            PRIMARY KEY (revision_id, ordinal)
                        );
                        CREATE TABLE IF NOT EXISTS knowledge_revision_decisions (
                            decision_id TEXT PRIMARY KEY,
                            assertion_id TEXT NOT NULL,
                            revision_id TEXT NOT NULL,
                            kind TEXT NOT NULL,
                            actor TEXT NOT NULL,
                            reason TEXT NOT NULL,
                            recorded_at TEXT NOT NULL
                        );";
                    await knowledge.ExecuteNonQueryAsync(token);
                    return true;
                }),
                new SqliteMigration(2, async (db, token) =>
                {
                    await using var proposals = db.CreateCommand();
                    proposals.CommandText = @"
                        CREATE TABLE IF NOT EXISTS knowledge_contradiction_proposals (
                            proposal_id TEXT PRIMARY KEY,
                            left_assertion_id TEXT NOT NULL,
                            left_revision_id TEXT NOT NULL,
                            right_assertion_id TEXT NOT NULL,
                            right_revision_id TEXT NOT NULL,
                            explanation TEXT NOT NULL,
                            origin TEXT NOT NULL,
                            source_comparison TEXT NOT NULL,
                            effective_time_comparison TEXT NOT NULL,
                            proposed_disposition TEXT NOT NULL,
                            missing_evidence TEXT NOT NULL,
                            status TEXT NOT NULL,
                            created_at TEXT NOT NULL
                        );
                        CREATE INDEX IF NOT EXISTS idx_knowledge_contradiction_status
                            ON knowledge_contradiction_proposals(status, created_at DESC);
                        CREATE INDEX IF NOT EXISTS idx_knowledge_contradiction_assertions
                            ON knowledge_contradiction_proposals(left_assertion_id, right_assertion_id);
                        CREATE TABLE IF NOT EXISTS knowledge_contradiction_decisions (
                            proposal_id TEXT PRIMARY KEY,
                            decision_id TEXT NOT NULL,
                            kind TEXT NOT NULL,
                            actor TEXT NOT NULL,
                            reason TEXT NOT NULL,
                            recorded_at TEXT NOT NULL
                        );";
                    await proposals.ExecuteNonQueryAsync(token);
                    return true;
                })
            ], ct);
            if (!ftsExisted)
                await RebuildFtsAsync(c, ct);
            _initializedPath = dbPath;
        }
        finally
        {
            _initGate.Release();
        }
    }

    private static async Task<bool> EnsureColumnAsync(SqliteConnection c, string column, string definition, CancellationToken ct)
    {
        await using var check = c.CreateCommand();
        check.CommandText = "SELECT COUNT(1) FROM pragma_table_info('memories') WHERE name = $name";
        check.Parameters.AddWithValue("$name", column);
        if (Convert.ToInt32(await check.ExecuteScalarAsync(ct)) > 0)
            return false;

        await using var alter = c.CreateCommand();
        alter.CommandText = $"ALTER TABLE memories ADD COLUMN {column} {definition}";
        await alter.ExecuteNonQueryAsync(ct);
        return true;
    }

    private static async Task RebuildFtsAsync(SqliteConnection c, CancellationToken ct)
    {
        await using var clear = c.CreateCommand();
        clear.CommandText = "DELETE FROM memories_fts";
        await clear.ExecuteNonQueryAsync(ct);

        await using var fill = c.CreateCommand();
        fill.CommandText = @"
            INSERT INTO memories_fts (id, category, content, tags)
            SELECT id, category, content, tags_json
            FROM memories";
        await fill.ExecuteNonQueryAsync(ct);
    }

    public async Task<List<Memory>> GetAllAsync(bool includeArchived = false, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var c = new SqliteConnection(Cs);
        await c.OpenAsync(ct);
        await EnsureLegacyAssertionsAsync(c, ct);
        var cmd = c.CreateCommand();
        cmd.CommandText = includeArchived
            ? CurrentProjectionSql("ORDER BY m.is_pinned DESC, m.importance_score DESC, m.updated_at DESC")
            : CurrentProjectionSql("AND m.is_archived = 0 ORDER BY m.is_pinned DESC, m.importance_score DESC, m.updated_at DESC");
        var r = new List<Memory>();
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct)) r.Add(Map(rd));
        return r;
    }

    public async Task<Memory?> GetByIdAsync(string id, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var c = new SqliteConnection(Cs);
        await c.OpenAsync(ct);
        await EnsureLegacyAssertionsAsync(c, ct);
        var cmd = c.CreateCommand();
        cmd.CommandText = @"
            SELECT m.*, r.revision_id AS current_revision_id
            FROM memories m
            JOIN knowledge_assertions a ON a.assertion_id = m.id
            JOIN knowledge_revisions r ON r.revision_id = a.current_revision_id
            WHERE r.status IN ('Current', 'Archived', 'Disputed') AND m.id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        return await rd.ReadAsync(ct) ? Map(rd) : null;
    }

    public async Task<List<Memory>> GetByCategoryAsync(string category, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var c = new SqliteConnection(Cs);
        await c.OpenAsync(ct);
        await EnsureLegacyAssertionsAsync(c, ct);
        var cmd = c.CreateCommand();
        cmd.CommandText = CurrentProjectionSql("AND m.category = $cat AND m.is_archived = 0 ORDER BY m.is_pinned DESC, m.importance_score DESC, m.updated_at DESC");
        cmd.Parameters.AddWithValue("$cat", category);
        var r = new List<Memory>();
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct)) r.Add(Map(rd));
        return r;
    }

    public async Task<List<Memory>> GetByScopeAsync(MemoryScope scope, string? scopeId = null, bool includeArchived = false, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var c = new SqliteConnection(Cs);
        await c.OpenAsync(ct);
        await EnsureLegacyAssertionsAsync(c, ct);
        var cmd = c.CreateCommand();
        var archived = includeArchived ? "" : " AND m.is_archived = 0";
        cmd.CommandText = scopeId is null
            ? CurrentProjectionSql($"AND m.scope = $scope{archived} ORDER BY m.is_pinned DESC, m.updated_at DESC")
            : CurrentProjectionSql($"AND m.scope = $scope AND m.scope_id = $scopeId{archived} ORDER BY m.is_pinned DESC, m.updated_at DESC");
        cmd.Parameters.AddWithValue("$scope", scope.ToString());
        if (scopeId is not null)
            cmd.Parameters.AddWithValue("$scopeId", scopeId);
        var r = new List<Memory>();
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct)) r.Add(Map(rd));
        return r;
    }

    public async Task<KnowledgeAssertionRevision> CreateAssertionAsync(
        KnowledgeRevisionDraft draft,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(draft.Memory);
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var memory = PrepareMemoryForWrite(draft.Memory, now);
        var sources = NormalizeSources(ResolveSources(draft.SourceReferences, memory));
        memory.Source = sources.FirstOrDefault();
        var (embedding, embeddingDim) = await TryEmbedAsync(memory.Content, ct);

        await EnsureInitializedAsync(ct);
        await using var c = new SqliteConnection(Cs);
        await c.OpenAsync(ct);
        await EnsureLegacyAssertionsAsync(c, ct);
        await using var tx = (SqliteTransaction)await c.BeginTransactionAsync(ct);

        var existing = await ScalarStringAsync(c, tx,
            "SELECT current_revision_id FROM knowledge_assertions WHERE assertion_id = $id",
            ct, ("$id", memory.Id));
        if (existing is not null)
            throw new InvalidOperationException($"Knowledge assertion '{memory.Id}' already exists.");

        var revisionId = NewRevisionId();
        var decision = NormalizeDecision(draft.Decision, "create", now);
        await InsertRevisionAsync(c, tx, memory.Id, revisionId, null, memory,
            now, draft.EffectiveFromUtc, draft.EffectiveToUtc,
            draft.TemporalOrigin, sources, decision, embedding, embeddingDim, KnowledgeRevisionStatus.Current, ct);
        await InsertAssertionAsync(c, tx, memory.Id, revisionId, memory.CreatedAt, ct);
        await UpsertMemoryProjectionAsync(c, tx, memory, embedding, embeddingDim, replaceEmbedding: true, ct);
        await tx.CommitAsync(ct);

        return ToPublicRevision(memory.Id, revisionId, null, memory, now,
            draft.EffectiveFromUtc, draft.EffectiveToUtc, draft.TemporalOrigin, sources,
            KnowledgeRevisionStatus.Current, decision);
    }

    public Task<KnowledgeAssertionRevision> ReviseAssertionAsync(
        string assertionId,
        string expectedCurrentRevisionId,
        KnowledgeRevisionDraft draft,
        CancellationToken ct = default) =>
        CreateSuccessorAsync(assertionId, expectedCurrentRevisionId, draft, "revise", ct);

    public Task<KnowledgeAssertionRevision> CorrectAssertionAsync(
        string assertionId,
        string expectedCurrentRevisionId,
        KnowledgeRevisionDraft draft,
        CancellationToken ct = default) =>
        CreateSuccessorAsync(assertionId, expectedCurrentRevisionId, draft, "correct", ct);

    public async Task<KnowledgeAssertionRevision> SetDisputeAsync(
        string assertionId,
        string expectedCurrentRevisionId,
        bool disputed,
        KnowledgeRevisionDecision decision,
        CancellationToken ct = default)
    {
        var normalizedDecision = NormalizeDecision(decision, disputed ? "mark-disputed" : "clear-dispute",
            _timeProvider.GetUtcNow().UtcDateTime);
        await EnsureInitializedAsync(ct);
        await using var c = new SqliteConnection(Cs);
        await c.OpenAsync(ct);
        await EnsureLegacyAssertionsAsync(c, ct);
        await using var tx = (SqliteTransaction)await c.BeginTransactionAsync(ct);
        var currentId = await RequireExpectedCurrentAsync(c, tx, assertionId, expectedCurrentRevisionId, ct);
        var memory = await LoadMemoryAsync(c, tx, assertionId, ct)
            ?? throw new InvalidOperationException($"Knowledge assertion '{assertionId}' has no projection.");
        var status = disputed
            ? KnowledgeRevisionStatus.Disputed
            : memory.IsArchived ? KnowledgeRevisionStatus.Archived : KnowledgeRevisionStatus.Current;
        await UpdateRevisionStatusAsync(c, tx, currentId, status, ct);
        await InsertDecisionAsync(c, tx, assertionId, currentId, normalizedDecision, ct);
        await tx.CommitAsync(ct);

        return await GetCurrentRevisionAsync(assertionId, ct)
            ?? throw new InvalidOperationException($"Knowledge assertion '{assertionId}' disappeared after dispute update.");
    }

    public async Task<KnowledgeAssertionRevision> MutatePresentationAsync(
        string assertionId,
        string expectedCurrentRevisionId,
        KnowledgePresentationMutation mutation,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(mutation);
        await EnsureInitializedAsync(ct);
        await using var c = new SqliteConnection(Cs);
        await c.OpenAsync(ct);
        await EnsureLegacyAssertionsAsync(c, ct);
        await using var tx = (SqliteTransaction)await c.BeginTransactionAsync(ct);
        var currentId = await RequireExpectedCurrentAsync(c, tx, assertionId, expectedCurrentRevisionId, ct);
        var existing = await LoadMemoryAsync(c, tx, assertionId, ct)
            ?? throw new InvalidOperationException($"Knowledge assertion '{assertionId}' has no projection.");
        var updated = ApplyPresentation(existing, mutation, _timeProvider.GetUtcNow().UtcDateTime);
        await UpsertMemoryProjectionAsync(c, tx, updated, null, null, replaceEmbedding: false, ct);

        var currentRevision = await LoadStoredRevisionAsync(c, tx, currentId, ct)
            ?? throw new InvalidOperationException($"Current revision '{currentId}' was not found.");
        var status = currentRevision.Public.Status == KnowledgeRevisionStatus.Disputed
            ? KnowledgeRevisionStatus.Disputed
            : updated.IsArchived ? KnowledgeRevisionStatus.Archived : KnowledgeRevisionStatus.Current;
        if (status != currentRevision.Public.Status)
            await UpdateRevisionStatusAsync(c, tx, currentId, status, ct);
        await tx.CommitAsync(ct);

        return (await GetCurrentRevisionAsync(assertionId, ct))!;
    }

    public async Task<KnowledgeAssertionRevision> RestoreRevisionAsync(
        string assertionId,
        string expectedCurrentRevisionId,
        string revisionId,
        KnowledgeRevisionDecision decision,
        CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var c = new SqliteConnection(Cs);
        await c.OpenAsync(ct);
        await EnsureLegacyAssertionsAsync(c, ct);
        await using var tx = (SqliteTransaction)await c.BeginTransactionAsync(ct);
        var currentId = await RequireExpectedCurrentAsync(c, tx, assertionId, expectedCurrentRevisionId, ct);
        var source = await LoadStoredRevisionAsync(c, tx, revisionId, ct)
            ?? throw new InvalidOperationException($"Revision '{revisionId}' was not found.");
        if (!string.Equals(source.Public.AssertionId, assertionId, StringComparison.Ordinal))
            throw new InvalidOperationException("A revision can only be restored into its own assertion.");

        var currentMemory = await LoadMemoryAsync(c, tx, assertionId, ct)
            ?? throw new InvalidOperationException($"Knowledge assertion '{assertionId}' has no projection.");
        var restored = source.Metadata.ToMemory(assertionId, source.Public.Content, source.Public.Scope,
            source.Public.ScopeId, source.Public.Category, currentMemory.CreatedAt,
            _timeProvider.GetUtcNow().UtcDateTime);
        var sources = NormalizeSources(source.Public.SourceReferences);
        restored.Source ??= sources.FirstOrDefault();
        var (embedding, embeddingDim) = await TryEmbedAsync(restored.Content, ct);
        var normalizedDecision = NormalizeDecision(decision, "restore", _timeProvider.GetUtcNow().UtcDateTime);
        var newRevisionId = NewRevisionId();
        await UpdateRevisionStatusAsync(c, tx, currentId, KnowledgeRevisionStatus.Superseded, ct);
        await InsertRevisionAsync(c, tx, assertionId, newRevisionId, currentId, restored,
            _timeProvider.GetUtcNow().UtcDateTime, source.Public.EffectiveFromUtc, source.Public.EffectiveToUtc,
            source.Public.TemporalOrigin, sources, normalizedDecision, embedding, embeddingDim,
            KnowledgeRevisionStatus.Current, ct);
        await UpdateCurrentRevisionAsync(c, tx, assertionId, newRevisionId, ct);
        await UpsertMemoryProjectionAsync(c, tx, restored, embedding, embeddingDim, replaceEmbedding: true, ct);
        await tx.CommitAsync(ct);

        return ToPublicRevision(assertionId, newRevisionId, currentId, restored,
            _timeProvider.GetUtcNow().UtcDateTime, source.Public.EffectiveFromUtc, source.Public.EffectiveToUtc,
            source.Public.TemporalOrigin, sources, KnowledgeRevisionStatus.Current, normalizedDecision);
    }

    public async Task HardDeleteAsync(
        string assertionId,
        string expectedCurrentRevisionId,
        CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var c = new SqliteConnection(Cs);
        await c.OpenAsync(ct);
        await EnsureLegacyAssertionsAsync(c, ct);
        await using var tx = (SqliteTransaction)await c.BeginTransactionAsync(ct);
        _ = await RequireExpectedCurrentAsync(c, tx, assertionId, expectedCurrentRevisionId, ct);
        foreach (var sql in new[]
        {
            "DELETE FROM knowledge_contradiction_decisions WHERE proposal_id IN (SELECT proposal_id FROM knowledge_contradiction_proposals WHERE left_assertion_id = $id OR right_assertion_id = $id)",
            "DELETE FROM knowledge_contradiction_proposals WHERE left_assertion_id = $id OR right_assertion_id = $id",
            "DELETE FROM knowledge_revision_sources WHERE revision_id IN (SELECT revision_id FROM knowledge_revisions WHERE assertion_id = $id)",
            "DELETE FROM knowledge_revision_decisions WHERE assertion_id = $id",
            "DELETE FROM knowledge_revisions WHERE assertion_id = $id",
            "DELETE FROM knowledge_assertions WHERE assertion_id = $id",
            "DELETE FROM memories_fts WHERE id = $id",
            "DELETE FROM memories WHERE id = $id"
        })
        {
            await ExecuteAsync(c, tx, sql, ct, ("$id", assertionId));
        }

        await tx.CommitAsync(ct);
    }
}
