using System.Diagnostics;
using System.Globalization;
using Hermaeus.Core.Services;
using Hermaeus.Core.Models;
using Hermaeus.Rag.Embeddings;
using Hermaeus.Services;
using Microsoft.Data.Sqlite;

namespace Hermaeus.Services.Recall;

public sealed partial class RecallIndexStore
{
    /// <summary>
    /// Embeds a bounded batch of entries. Retry state is persisted with each
    /// row, so a transient endpoint failure is visible and restart does not
    /// erase the retry budget. A small delayed retry keeps a successful
    /// endpoint from requiring another conversation save or application
    /// restart.
    /// </summary>
    public async Task<RecallEmbeddingBackfillStatus> RunEmbeddingBackfillAsync(CancellationToken ct = default)
    {
        var operationId = OperationCorrelation.NewId();
        if (_embeddings is null)
        {
            LastBackfillStatus = RecallEmbeddingBackfillStatus.None(operationId);
            return LastBackfillStatus;
        }
        if (!await _backfillGate.WaitAsync(0, ct))
        {
            LastBackfillStatus = RecallEmbeddingBackfillStatus.None(operationId);
            return LastBackfillStatus;
        }

        IResourceAdmissionLease? lease = null;
        var retryNeeded = false;
        var status = RecallEmbeddingBackfillStatus.None(operationId);
        try
        {
            lease = await AcquireBackfillLeaseAsync(ct);
            await EnsureInitializedAsync(ct);
            await using var c = new SqliteConnection(Cs);
            await c.OpenAsync(ct);

            var now = _timeProvider.GetUtcNow().UtcDateTime;
            var pending = new List<(string Id, string Text, int Attempts, DateTime? NextAttemptUtc)>();
            var select = c.CreateCommand();
            select.CommandText = @"
                SELECT id, title || ' ' || body, embedding_attempts, embedding_next_attempt_at
                FROM recall_entries
                WHERE embedding IS NULL
                ORDER BY
                    CASE WHEN embedding_attempts >= $max_attempts THEN 1 ELSE 0 END,
                    CASE WHEN embedding_next_attempt_at IS NULL OR embedding_next_attempt_at <= $now THEN 0 ELSE 1 END,
                    COALESCE(embedding_next_attempt_at, '')
                LIMIT 200";
            select.Parameters.AddWithValue("$max_attempts", MaxBackfillAttemptsPerRow);
            select.Parameters.AddWithValue("$now", now.ToString("O"));
            await using (var rd = await select.ExecuteReaderAsync(ct))
            {
                while (await rd.ReadAsync(ct))
                {
                    var next = rd.IsDBNull(3) ? null : ParseNullableUtc(rd.GetString(3));
                    pending.Add((rd.GetString(0), rd.GetString(1), rd.GetInt32(2), next));
                }
            }

            var embedded = 0;
            var failed = 0;
            var deferred = 0;
            var exhausted = 0;
            string? lastFailure = null;
            foreach (var (id, text, attempts, nextAttemptUtc) in pending)
            {
                if (attempts >= MaxBackfillAttemptsPerRow)
                {
                    exhausted++;
                    continue;
                }
                if (nextAttemptUtc is { } next && now < next)
                {
                    deferred++;
                    continue;
                }

                try
                {
                    var vector = _embeddings is IBackgroundEmbeddingService backgroundEmbeddings
                        ? await backgroundEmbeddings.EmbedBackgroundAsync(text, ct)
                        : await _embeddings.EmbedAsync(text, ct);
                    await using var update = c.CreateCommand();
                    update.CommandText = "UPDATE recall_entries SET embedding = $emb, embedding_dim = $dim, embedding_attempts = 0, embedding_next_attempt_at = NULL, embedding_last_error = NULL WHERE id = $id";
                    update.Parameters.AddWithValue("$emb", ToBlob(vector));
                    update.Parameters.AddWithValue("$dim", vector.Length);
                    update.Parameters.AddWithValue("$id", id);
                    await update.ExecuteNonQueryAsync(ct);
                    embedded++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    var nextAttempts = attempts + 1;
                    var nextRetry = nextAttempts >= MaxBackfillAttemptsPerRow
                        ? (DateTime?)null
                        : now.Add(_backfillCooldown);
                    await using var failure = c.CreateCommand();
                    failure.CommandText = "UPDATE recall_entries SET embedding_attempts = $attempts, embedding_next_attempt_at = $next, embedding_last_error = $error WHERE id = $id";
                    failure.Parameters.AddWithValue("$attempts", nextAttempts);
                    failure.Parameters.AddWithValue("$next", (object?)nextRetry?.ToString("O") ?? DBNull.Value);
                    failure.Parameters.AddWithValue("$error", ex.GetType().Name);
                    failure.Parameters.AddWithValue("$id", id);
                    await failure.ExecuteNonQueryAsync(ct);
                    failed++;
                    lastFailure = ex.GetType().Name;
                    retryNeeded |= nextAttempts < MaxBackfillAttemptsPerRow;
                }
            }

            var pendingCount = Math.Max(0, pending.Count - embedded);
            status = new RecallEmbeddingBackfillStatus(
                operationId, pending.Count, embedded, failed, deferred, exhausted, pendingCount, lastFailure);
            LastBackfillStatus = status;
            if (pending.Count > 0)
            {
                _logs?.Add(new RuntimeLogEntry(
                    DateTime.UtcNow,
                    failed > 0 ? RuntimeLogLevel.Warning : RuntimeLogLevel.Debug,
                    RuntimeLogCategory.Rag,
                    $"Recall embedding backfill selected={pending.Count}, embedded={embedded}, failed={failed}, deferred={deferred}, exhausted={exhausted}, pending={pendingCount}.",
                    operationId));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logs?.Add(new RuntimeLogEntry(
                DateTime.UtcNow,
                RuntimeLogLevel.Error,
                RuntimeLogCategory.Rag,
                $"Recall embedding backfill failed during database or admission phase: {ex.GetType().Name}.",
                operationId));
            throw;
        }
        finally
        {
            if (lease is not null && !lease.IsReleased)
                await lease.ReleaseAsync("recall embedding backfill completed");
            _backfillGate.Release();
        }

        if (retryNeeded && _automaticRetry)
            ScheduleBackfillRetry();
        return status;
    }

    public async Task<RecallEmbeddingBackfillStatus> GetEmbeddingBackfillStatusAsync(CancellationToken ct = default)
    {
        var operationId = OperationCorrelation.NewId();
        await EnsureInitializedAsync(ct);
        await using var c = new SqliteConnection(Cs);
        await c.OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = @"
            SELECT
                SUM(CASE WHEN embedding IS NULL THEN 1 ELSE 0 END),
                SUM(CASE WHEN embedding IS NULL AND embedding_attempts >= $max THEN 1 ELSE 0 END),
                SUM(CASE WHEN embedding IS NULL AND embedding_attempts < $max AND embedding_next_attempt_at IS NOT NULL THEN 1 ELSE 0 END),
                MAX(embedding_last_error)
            FROM recall_entries";
        cmd.Parameters.AddWithValue("$max", MaxBackfillAttemptsPerRow);
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        if (!await rd.ReadAsync(ct))
            return RecallEmbeddingBackfillStatus.None(operationId);

        static int ReadCount(SqliteDataReader reader, int ordinal) =>
            reader.IsDBNull(ordinal) ? 0 : Convert.ToInt32(reader.GetValue(ordinal), CultureInfo.InvariantCulture);

        return new RecallEmbeddingBackfillStatus(
            operationId,
            0,
            0,
            0,
            ReadCount(rd, 2),
            ReadCount(rd, 1),
            ReadCount(rd, 0),
            rd.IsDBNull(3) ? null : rd.GetString(3));
    }

    private void ScheduleBackfillRetry()
    {
        if (Interlocked.CompareExchange(ref _retryScheduled, 1, 0) != 0)
            return;
        _ = RetryBackfillAsync();
    }

    private async Task RetryBackfillAsync()
    {
        try
        {
            await Task.Delay(_backfillCooldown, _timeProvider);
            var status = await RunEmbeddingBackfillAsync();
            if (status.FailedCount > 0 && status.PendingCount > status.ExhaustedCount)
            {
                Volatile.Write(ref _retryScheduled, 0);
                ScheduleBackfillRetry();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logs?.Add(new RuntimeLogEntry(
                DateTime.UtcNow,
                RuntimeLogLevel.Error,
                RuntimeLogCategory.Rag,
                $"Recall embedding retry failed during background recovery: {ex.GetType().Name}.",
                OperationCorrelation.NewId()));
        }
        finally
        {
            Volatile.Write(ref _retryScheduled, 0);
        }
    }

    private static DateTime? ParseNullableUtc(string value) =>
        DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed.ToUniversalTime()
            : null;

    private async Task<IResourceAdmissionLease?> AcquireBackfillLeaseAsync(CancellationToken ct)
    {
        if (_resourceCoordinator is null)
            return null;
        const string consumerId = "rag.recall-backfill";
        _resourceCoordinator.RegisterConsumer(
            ResourceAllocationFactory.EmbeddingBackfillConsumer(consumerId, nameof(RecallIndexStore)));
        return await _resourceCoordinator.AcquireAsync(
            new ResourceAdmissionRequest(
                consumerId,
                ResourceAllocationFactory.EmbeddingBackfillProposal(consumerId),
                callerId: "rag.recall-backfill.start",
                allowUnknown: true), ct);
    }

    private static RecallEntry Map(SqliteDataReader r) => new()
    {
        Id = r.GetString(r.GetOrdinal("id")),
        Kind = r.GetString(r.GetOrdinal("kind")),
        SourceId = r.GetString(r.GetOrdinal("source_id")),
        SubId = r.GetString(r.GetOrdinal("sub_id")),
        ProjectId = r.GetString(r.GetOrdinal("project_id")),
        Title = r.GetString(r.GetOrdinal("title")),
        Body = r.GetString(r.GetOrdinal("body")),
        IsArchived = r.GetInt32(r.GetOrdinal("is_archived")) != 0,
        CreatedAt = SqliteDateTime.Parse(r.GetString(r.GetOrdinal("created_at"))),
        IndexedAt = SqliteDateTime.Parse(r.GetString(r.GetOrdinal("indexed_at")))
    };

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

        return terms.Count == 0 ? string.Empty : string.Join(" AND ", terms.Select(t => $"\"{t}\"*"));
    }

    private const double MinimumRecallRelevance = 0.40;

    private static void AssignLexicalRelevance(IReadOnlyList<RecallEntry> results)
    {
        for (var i = 0; i < results.Count; i++)
            results[i].RelevanceScore = 1.0 - (0.5 * i / Math.Max(1, results.Count));
    }

    private static byte[] ToBlob(float[] vector)
    {
        var bytes = new byte[vector.Length * sizeof(float)];
        Buffer.BlockCopy(vector, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    private static float[] FromBlob(byte[] bytes)
    {
        var floats = new float[bytes.Length / sizeof(float)];
        Buffer.BlockCopy(bytes, 0, floats, 0, bytes.Length);
        return floats;
    }

    private static double CosineSimilarity(float[] a, float[] b)
    {
        if (a.Length != b.Length || a.Length == 0) return 0.0;
        double dot = 0, magA = 0, magB = 0;
        for (var i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
            magA += a[i] * a[i];
            magB += b[i] * b[i];
        }
        if (magA == 0 || magB == 0) return 0.0;
        return dot / (Math.Sqrt(magA) * Math.Sqrt(magB));
    }
}
