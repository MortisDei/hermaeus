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
    public async Task<List<Memory>> SearchAsync(string q, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        // Chat memory injection and the generic recall source can ask for the
        // same query concurrently. Share the complete FTS, dense-score, and
        // relationship search, not only the embedding request inside it.
        var lazySearch = _inFlightSearches.GetOrAdd(
            q,
            _ => new Lazy<SharedMemorySearch>(
                () => new SharedMemorySearch(token => SearchCoreAsync(q, token)),
                LazyThreadSafetyMode.ExecutionAndPublication));
        var search = lazySearch.Value;

        try
        {
            var results = await search.WaitAsync(ct);
            return [.. results];
        }
        finally
        {
            if (search.Completion.IsCompleted
                && _inFlightSearches.TryRemove(new KeyValuePair<string, Lazy<SharedMemorySearch>>(q, lazySearch)))
            {
                search.Dispose();
            }
        }
    }

    private async Task<List<Memory>> SearchCoreAsync(string q, CancellationToken ct)
    {
        var searchClock = Stopwatch.StartNew();
        await EnsureInitializedAsync(ct);
        await using var c = new SqliteConnection(Cs);
        await c.OpenAsync(ct);
        await EnsureLegacyAssertionsAsync(c, ct);

        List<Memory> ftsResults;
        var ftsQuery = BuildFtsQuery(q);
        if (string.IsNullOrWhiteSpace(ftsQuery))
        {
            ftsResults = await SearchLikeAsync(c, q, ct);
        }
        else
        {
            var cmd = c.CreateCommand();
            // r11 3.3: ordering by is_pinned/importance_score/updated_at made
            // the "FTS rank" half of hybrid scoring (HybridRerankAsync's
            // ftsRank[id] = 1/(i+1)) measure importance, not how well the
            // text matched - FTS5's own bm25-backed rank column was never
            // consulted. Pinned/importance influence still applies, just
            // downstream (MemoryInjectionService.EffectiveScore and its
            // pinned-first ordering), where it belongs.
            cmd.CommandText = @"
                SELECT m.*, kr.revision_id AS current_revision_id
                FROM memories m
                JOIN memories_fts f ON f.id = m.id
                JOIN knowledge_assertions a ON a.assertion_id = m.id
                JOIN knowledge_revisions kr ON kr.revision_id = a.current_revision_id
                WHERE memories_fts MATCH $q AND m.is_archived = 0
                  AND kr.status = 'Current'
                ORDER BY f.rank
                LIMIT 100";
            cmd.Parameters.AddWithValue("$q", ftsQuery);

            try
            {
                var r = new List<Memory>();
                await using var rd = await cmd.ExecuteReaderAsync(ct);
                while (await rd.ReadAsync(ct)) r.Add(Map(rd));
                ftsResults = r;
            }
            catch (SqliteException)
            {
                ftsResults = await SearchLikeAsync(c, q, ct);
            }
        }

        // Belt and braces alongside the archive sweep (r16
        // 02-memory-integrity.md 2.3): a row whose ExpirationDate has
        // already passed but has not yet been swept by
        // ArchiveStaleMemoriesAsync must not inject either.
        var now = DateTime.UtcNow;
        ftsResults.RemoveAll(m => !m.IsPinned && m.ExpirationDate is { } expiration && expiration <= now);

        if (_embeddings is null || string.IsNullOrWhiteSpace(q))
        {
            // No embedding model configured: keep pure-FTS/LIKE ordering, but
            // still attach a rank-based relevance score so downstream memory
            // injection selection always has a real score to weigh, whether
            // or not hybrid recall is available.
            AssignLexicalRelevance(ftsResults);
            var lexicalPrimary = ApplyRelevanceFloor(ftsResults);
            var lexicalFinal = await ExpandOneHopRelationshipsAsync(c, lexicalPrimary, ct);
            LogMemorySearch(ftsResults.Count, lexicalPrimary.Count, lexicalFinal.Count, embedding: false, searchClock.ElapsedMilliseconds);
            return lexicalFinal;
        }

        var hybridResults = await HybridRerankAsync(c, q, ftsResults, ct);
        var hybridPrimary = ApplyRelevanceFloor(hybridResults);
        var hybridFinal = await ExpandOneHopRelationshipsAsync(c, hybridPrimary, ct);
        LogMemorySearch(ftsResults.Count, hybridPrimary.Count, hybridFinal.Count, embedding: true, searchClock.ElapsedMilliseconds);
        return hybridFinal;
    }

    private void LogMemorySearch(int candidates, int relevant, int returned, bool embedding, long totalMs)
    {
        _runtimeLogs?.Add(new RuntimeLogEntry(
            DateTime.UtcNow,
            RuntimeLogLevel.Debug,
            RuntimeLogCategory.Rag,
            $"Memory search completed; embedding={embedding}, candidates={candidates}, relevance_survivors={relevant}, relationship_returned={returned}, total_ms={totalMs}."));
    }

    private static List<Memory> ApplyRelevanceFloor(IEnumerable<Memory> candidates) =>
        candidates
            .Where(memory => !MemoryExtractionService.IsUnsupportedAbsenceConclusion(memory.Content)
                && memory.RelevanceScore is >= MinimumRecallRelevance)
            .ToList();

    /// <summary>
    /// Adds direct relationship targets after the normal lexical/vector search
    /// has ranked its candidates. It does not discover paths, re-query the
    /// index, or let relationship information replace the primary retrieval
    /// score. A superseded assertion is hidden from ordinary recall while its
    /// direct replacement can be considered with a discounted source score.
    /// </summary>
    private static async Task<List<Memory>> ExpandOneHopRelationshipsAsync(
        SqliteConnection c,
        List<Memory> primaryResults,
        CancellationToken ct)
    {
        if (primaryResults.Count == 0)
            return primaryResults;

        var primaryById = primaryResults.ToDictionary(m => m.Id, StringComparer.Ordinal);
        var expansions = new Dictionary<string, (Memory Source, KnowledgeRelationship Relationship)>(StringComparer.Ordinal);
        foreach (var memory in primaryResults)
        {
            foreach (var relationship in memory.Relationships.Where(KnowledgeRelationshipSemantics.IsOneHopExpandable))
            {
                if (string.Equals(memory.Id, relationship.Target.Id, StringComparison.Ordinal)
                    || primaryById.ContainsKey(relationship.Target.Id)
                    || expansions.ContainsKey(relationship.Target.Id))
                    continue;

                expansions.Add(relationship.Target.Id, (memory, relationship));
            }
        }

        var now = DateTime.UtcNow;
        var expanded = new List<Memory>();
        if (expansions.Count > 0)
        {
            var ids = expansions.Keys.ToList();
            var parameterNames = ids.Select((_, i) => $"$related{i}").ToList();
            var cmd = c.CreateCommand();
            cmd.CommandText = $@"
                SELECT m.*, r.revision_id AS current_revision_id
                FROM memories m
                JOIN knowledge_assertions a ON a.assertion_id = m.id
                JOIN knowledge_revisions r ON r.revision_id = a.current_revision_id
                WHERE m.id IN ({string.Join(",", parameterNames)})
                  AND m.is_archived = 0
                  AND r.status = 'Current'
                  AND (m.is_pinned = 1 OR m.expiration_date IS NULL OR m.expiration_date > $now)";
            cmd.Parameters.AddWithValue("$now", now.ToString("O"));
            for (var i = 0; i < ids.Count; i++)
                cmd.Parameters.AddWithValue(parameterNames[i], ids[i]);

            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var related = Map(reader);
                var (source, relationship) = expansions[related.Id];
                related.RelevanceScore = Math.Max(0.0, (source.RelevanceScore ?? 0.0) * 0.5);
                related.RetrievedViaRelationship = new RelationshipRetrieval(
                    source.Id,
                    string.IsNullOrWhiteSpace(source.Title) ? source.Content : source.Title,
                    relationship.Kind,
                    relationship.Evidence);
                expanded.Add(related);
            }
        }

        var currentPrimary = primaryResults.Where(m => !KnowledgeRelationshipSemantics.IsSuperseded(m));
        return ApplyRelevanceFloor(currentPrimary
            .Concat(expanded)
            .OrderByDescending(m => m.IsPinned)
            .ThenByDescending(m => m.RelevanceScore)
            .Take(100)
            .ToList());
    }

    /// <summary>
    /// Blends the FTS rank with cosine similarity against a query embedding
    /// so a paraphrase with no lexical overlap can still surface. Small
    /// memory counts (hundreds, not millions) make an in-process scan over
    /// every embedded row cheap enough that no vector index is needed.
    /// </summary>
    private async Task<List<Memory>> HybridRerankAsync(SqliteConnection c, string q, List<Memory> ftsResults, CancellationToken ct)
    {
        float[] queryVector;
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(_queryEmbedTimeout);
            queryVector = await _embeddings!.EmbedAsync(q, timeoutCts.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogQueryEmbedFallbackOnce(ex);
            AssignLexicalRelevance(ftsResults);
            return ftsResults;
        }

        var ftsRank = new Dictionary<string, double>(StringComparer.Ordinal);
        var lexicalScore = new Dictionary<string, double>(StringComparer.Ordinal);
        for (var i = 0; i < ftsResults.Count; i++)
        {
            ftsRank[ftsResults[i].Id] = 1.0 / (i + 1);
            lexicalScore[ftsResults[i].Id] = 1.0 - (0.5 * i / Math.Max(1, ftsResults.Count));
        }

        var candidates = new Dictionary<string, Memory>(StringComparer.Ordinal);
        foreach (var m in ftsResults) candidates[m.Id] = m;

        const int resultLimit = 100;

        // First pass stays a lightweight id+embedding projection (the aea2326
        // optimization was sound); every embedded row is scored here, not
        // just ones above an arbitrary cosine cutoff, so a paraphrase with no
        // keyword overlap can still surface (that is the entire point of
        // hybrid recall).
        var nonFtsScores = new List<(string Id, double Score)>();
            var cmd = c.CreateCommand();
            // Excludes an expired-but-not-yet-archived row too (r16
        // 02-memory-integrity.md 2.3), pinned rows exempt like everywhere
        // else in the lifecycle.
        cmd.CommandText = @"
            SELECT m.id, m.embedding
            FROM memories m
            JOIN knowledge_assertions a ON a.assertion_id = m.id
            JOIN knowledge_revisions r ON r.revision_id = a.current_revision_id
            WHERE m.is_archived = 0 AND r.status = 'Current'
              AND m.embedding IS NOT NULL
              AND (m.is_pinned = 1 OR m.expiration_date IS NULL OR m.expiration_date > $now)";
        cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        var mismatchCount = 0;
        await using (var rd = await cmd.ExecuteReaderAsync(ct))
        {
            while (await rd.ReadAsync(ct))
            {
                var id = rd.GetString(0);
                var vector = FromBlob((byte[])rd[1]);
                // A dimension mismatch (r16 02-memory-integrity.md 2.4,
                // usually a switched embedding model) makes CosineSimilarity
                // silently return 0.0 - indistinguishable from "no semantic
                // match" unless tracked separately.
                if (vector.Length != queryVector.Length)
                {
                    mismatchCount++;
                    if (candidates.TryGetValue(id, out var mismatched))
                        mismatched.RelevanceScore = lexicalScore.GetValueOrDefault(id);
                    continue;
                }
                var cosine = Math.Max(0.0, CosineSimilarity(queryVector, vector));

                if (candidates.TryGetValue(id, out var m))
                {
                    var ftsScore = ftsRank.GetValueOrDefault(id, 0.0);
                    m.RelevanceScore = (0.5 * ftsScore) + (0.5 * cosine);
                }
                else
                {
                    nonFtsScores.Add((id, 0.5 * cosine));
                }
            }
        }

        if (mismatchCount > 0)
            LogEmbeddingMismatchOnce(mismatchCount);

        // Only the ids that could plausibly make the final cut are hydrated,
        // and in a single batched query rather than one round trip per row.
        var idsToHydrate = nonFtsScores
            .OrderByDescending(s => s.Score)
            .Take(resultLimit)
            .Select(s => s.Id)
            .ToList();
        if (idsToHydrate.Count > 0)
        {
            var scoreById = nonFtsScores.ToDictionary(s => s.Id, s => s.Score, StringComparer.Ordinal);
            var hydrateCmd = c.CreateCommand();
            var paramNames = idsToHydrate.Select((_, i) => $"$p{i}").ToList();
            hydrateCmd.CommandText = $@"
                SELECT m.*, r.revision_id AS current_revision_id
                FROM memories m
                JOIN knowledge_assertions a ON a.assertion_id = m.id
                JOIN knowledge_revisions r ON r.revision_id = a.current_revision_id
                WHERE r.status = 'Current' AND m.id IN ({string.Join(",", paramNames)})";
            for (var i = 0; i < idsToHydrate.Count; i++)
                hydrateCmd.Parameters.AddWithValue(paramNames[i], idsToHydrate[i]);

            await using var hydrateRd = await hydrateCmd.ExecuteReaderAsync(ct);
            while (await hydrateRd.ReadAsync(ct))
            {
                var hydrated = Map(hydrateRd);
                hydrated.RelevanceScore = scoreById.GetValueOrDefault(hydrated.Id, 0.0);
                candidates[hydrated.Id] = hydrated;
            }
        }

        // An FTS hit whose row has no embedding yet (not backfilled, or the
        // embed call failed) keeps its rank-only score instead of dropping out.
        foreach (var m in candidates.Values.Where(m => m.RelevanceScore is null))
            m.RelevanceScore = lexicalScore.GetValueOrDefault(m.Id, 0.0);

        return candidates.Values
            .OrderByDescending(m => m.IsPinned)
            .ThenByDescending(m => m.RelevanceScore)
            .Take(resultLimit)
            .ToList();
    }

    /// <summary>
    /// Embeds up to 200 rows without a vector, off the send path (r9
    /// 01-send-path-latency.md 1.2). Called once shortly after startup (after
    /// the embedding model warm-up) and after memory writes. Rows that fail
    /// to embed are not retried more than once per <see cref="_backfillCooldown"/>
    /// and are dropped entirely after <see cref="MaxBackfillAttemptsPerRow"/>
    /// failures for the rest of the process's life, so a down or
    /// misconfigured embedding endpoint cannot tax every write forever.
    /// </summary>
    public async Task RunEmbeddingBackfillAsync(CancellationToken ct = default)
    {
        if (_embeddings is null) return;
        if (!await _backfillGate.WaitAsync(0, ct)) return;

        IResourceAdmissionLease? lease = null;
        try
        {
            lease = await AcquireBackfillLeaseAsync("rag.memory-backfill", nameof(MemoryStore), ct);
            await EnsureInitializedAsync(ct);
            await using var c = new SqliteConnection(Cs);
            await c.OpenAsync(ct);
            await EnsureLegacyAssertionsAsync(c, ct);

            var pending = new List<(string Id, string Content)>();
            var select = c.CreateCommand();
            select.CommandText = @"
                SELECT m.id, m.content
                FROM memories m
                JOIN knowledge_assertions a ON a.assertion_id = m.id
                JOIN knowledge_revisions r ON r.revision_id = a.current_revision_id
                WHERE m.embedding IS NULL AND m.is_archived = 0 AND r.status = 'Current'
                  AND length(m.content) > 0 LIMIT 200";
            await using (var rd = await select.ExecuteReaderAsync(ct))
            {
                while (await rd.ReadAsync(ct))
                    pending.Add((rd.GetString(0), rd.GetString(1)));
            }

            var now = _timeProvider.GetUtcNow().UtcDateTime;
            var failures = 0;
            foreach (var (id, content) in pending)
            {
                if (_backfillState.TryGetValue(id, out var state))
                {
                    if (state.Attempts >= MaxBackfillAttemptsPerRow) continue;
                    if (now < state.NextAttemptUtc) continue;
                }

                try
                {
                    var vector = _embeddings is IBackgroundEmbeddingService backgroundEmbeddings
                        ? await backgroundEmbeddings.EmbedBackgroundAsync(content, ct)
                        : await _embeddings.EmbedAsync(content, ct);
                    var update = c.CreateCommand();
                    update.CommandText = "UPDATE memories SET embedding = $embedding, embedding_dim = $dim WHERE id = $id";
                    update.Parameters.AddWithValue("$embedding", ToBlob(vector));
                    update.Parameters.AddWithValue("$dim", vector.Length);
                    update.Parameters.AddWithValue("$id", id);
                    await update.ExecuteNonQueryAsync(ct);
                    _backfillState.Remove(id);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    var attempts = (_backfillState.TryGetValue(id, out var previous) ? previous.Attempts : 0) + 1;
                    _backfillState[id] = (now.Add(_backfillCooldown), attempts);
                    failures++;
                }
            }

            if (failures > 0)
                _runtimeLogs?.Add(new RuntimeLogEntry(DateTime.UtcNow, RuntimeLogLevel.Warning, RuntimeLogCategory.Rag,
                    $"Embedding backfill: {failures} row(s) failed to embed; will retry after a cooldown."));
        }
        finally
        {
            if (lease is not null && !lease.IsReleased)
                await lease.ReleaseAsync("memory embedding backfill completed");
            _backfillGate.Release();
        }
    }

    // FTS rank gives an ordering, not a calibrated semantic probability.  Do
    // not feed reciprocal rank into MinimumRecallRelevance: with a 0.40 floor
    // that silently discarded every genuine lexical match after the second.
    private static void AssignLexicalRelevance(IEnumerable<Memory> results)
    {
        var ordered = results as IReadOnlyList<Memory> ?? results.ToList();
        for (var i = 0; i < ordered.Count; i++)
        {
            // Keep the FTS ordering meaningful for downstream selection while
            // keeping every actual lexical candidate above the semantic floor.
            ordered[i].RelevanceScore = 1.0 - (0.5 * i / Math.Max(1, ordered.Count));
        }
    }

    private async Task RunEmbeddingBackfillObservedAsync()
    {
        try
        {
            await RunEmbeddingBackfillAsync(CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _runtimeLogs?.Add(new RuntimeLogEntry(
                DateTime.UtcNow,
                RuntimeLogLevel.Warning,
                RuntimeLogCategory.Rag,
                $"Embedding backfill deferred: {ex.GetType().Name}: {ex.Message}"));
        }
    }

    private async Task<IResourceAdmissionLease?> AcquireBackfillLeaseAsync(
        string consumerId,
        string lifecycleService,
        CancellationToken ct)
    {
        if (_resourceCoordinator is null)
            return null;
        _resourceCoordinator.RegisterConsumer(
            ResourceAllocationFactory.EmbeddingBackfillConsumer(consumerId, lifecycleService));
        return await _resourceCoordinator.AcquireAsync(
            new ResourceAdmissionRequest(
                consumerId,
                ResourceAllocationFactory.EmbeddingBackfillProposal(consumerId),
                callerId: $"{consumerId}.start",
                allowUnknown: true), ct);
    }

    private void LogQueryEmbedFallbackOnce(Exception ex)
    {
        if (_queryEmbedFallbackLogged) return;
        _queryEmbedFallbackLogged = true;
        _runtimeLogs?.Add(new RuntimeLogEntry(DateTime.UtcNow, RuntimeLogLevel.Warning, RuntimeLogCategory.Rag,
            $"Query embedding at {ResolveEmbeddingEndpoint()} did not complete in time; memory recall falls back to FTS-ranked results ({ex.GetType().Name}: {ex.Message})."));
    }

    private bool _embeddingMismatchLogged;

    /// <summary>
    /// One warning per process (r16 02-memory-integrity.md 2.4), same
    /// pattern as <see cref="LogQueryEmbedFallbackOnce"/>: an embedding
    /// model switch leaves every old row's vector at the wrong
    /// dimensionality, silently zeroing its semantic score forever unless
    /// surfaced somewhere.
    /// </summary>
    private void LogEmbeddingMismatchOnce(int mismatchCount)
    {
        if (_embeddingMismatchLogged) return;
        _embeddingMismatchLogged = true;
        _runtimeLogs?.Add(new RuntimeLogEntry(DateTime.UtcNow, RuntimeLogLevel.Warning, RuntimeLogCategory.Rag,
            $"{mismatchCount} memory embedding(s) have a different dimensionality than the current embedding model; their semantic recall score is 0 until re-embedded from the Memories page."));
    }

    /// <summary>
    /// Counts memory rows whose stored embedding no longer matches the
    /// currently configured embedding model's dimensionality (r16
    /// 02-memory-integrity.md 2.4) - the signal that a model switch has
    /// silently zeroed hybrid recall for those rows. A live probe embed
    /// determines the current dimensionality; 0 when no embedding service
    /// is configured or the probe fails.
    /// </summary>
    public async Task<int> GetEmbeddingMismatchCountAsync(CancellationToken ct = default)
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
            SELECT COUNT(1)
            FROM memories m
            JOIN knowledge_assertions a ON a.assertion_id = m.id
            JOIN knowledge_revisions r ON r.revision_id = a.current_revision_id
            WHERE r.status = 'Current' AND m.embedding IS NOT NULL
              AND length(m.embedding) != $bytes";
        cmd.Parameters.AddWithValue("$bytes", currentDim.Value * sizeof(float));
        var count = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct) ?? 0);
        if (count > 0)
            LogEmbeddingMismatchOnce(count);
        return count;
    }
}
