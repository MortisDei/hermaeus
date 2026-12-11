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
    public async Task<KnowledgeAssertionRevision?> GetCurrentRevisionAsync(
        string assertionId,
        CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var c = new SqliteConnection(Cs);
        await c.OpenAsync(ct);
        await EnsureLegacyAssertionsAsync(c, ct);
        var revisionId = await ScalarStringAsync(c, null,
            "SELECT current_revision_id FROM knowledge_assertions WHERE assertion_id = $id",
            ct, ("$id", assertionId));
        return revisionId is null ? null : (await LoadStoredRevisionAsync(c, null, revisionId, ct))?.Public;
    }

    public async Task<IReadOnlyList<KnowledgeAssertionRevision>> QueryAsync(
        KnowledgeTimeQuery query,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        await EnsureInitializedAsync(ct);
        await using var c = new SqliteConnection(Cs);
        await c.OpenAsync(ct);
        await EnsureLegacyAssertionsAsync(c, ct);

        var conditions = new List<string>();
        var cmd = c.CreateCommand();
        switch (query.Mode)
        {
            case KnowledgeTimeQueryMode.Current:
                conditions.Add("r.revision_id = a.current_revision_id");
                conditions.Add(query.IncludeDisputed
                    ? "r.status IN ('Current', 'Archived', 'Disputed')"
                    : "r.status IN ('Current', 'Archived')");
                break;
            case KnowledgeTimeQueryMode.AsOf:
                if (query.AsOfUtc is null)
                    throw new ArgumentException("As-of queries require AsOfUtc.", nameof(query));
                conditions.Add("r.effective_from IS NOT NULL");
                conditions.Add("r.effective_from <= $asOf");
                conditions.Add("(r.effective_to IS NULL OR r.effective_to > $asOf)");
                if (!query.IncludeDisputed)
                    conditions.Add("r.status <> 'Disputed'");
                cmd.Parameters.AddWithValue("$asOf", query.AsOfUtc.Value.ToUniversalTime().ToString("O"));
                break;
            case KnowledgeTimeQueryMode.History:
                if (!query.IncludeDisputed)
                    conditions.Add("r.status <> 'Disputed'");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(query.Mode));
        }

        if (query.Scope is not null)
        {
            conditions.Add("r.scope = $scope");
            cmd.Parameters.AddWithValue("$scope", query.Scope.Value.ToString());
        }
        if (query.ScopeId is not null)
        {
            conditions.Add("r.scope_id = $scopeId");
            cmd.Parameters.AddWithValue("$scopeId", query.ScopeId);
        }

        var where = conditions.Count == 0 ? "1 = 1" : string.Join(" AND ", conditions);
        cmd.CommandText = $"SELECT r.revision_id FROM knowledge_revisions r JOIN knowledge_assertions a ON a.assertion_id = r.assertion_id WHERE {where} ORDER BY r.recorded_at DESC LIMIT $limit";
        cmd.Parameters.AddWithValue("$limit", Math.Clamp(query.Limit, 1, 500));
        var ids = new List<string>();
        await using (var rd = await cmd.ExecuteReaderAsync(ct))
        {
            while (await rd.ReadAsync(ct))
                ids.Add(rd.GetString(0));
        }

        var result = new List<KnowledgeAssertionRevision>(ids.Count);
        foreach (var id in ids)
        {
            var revision = await LoadStoredRevisionAsync(c, null, id, ct);
            if (revision is not null)
                result.Add(revision.Public);
        }
        return result;
    }

    public async Task<IReadOnlyList<KnowledgeAssertionRevision>> GetHistoryAsync(
        string assertionId,
        CancellationToken ct = default) =>
        await QueryAsync(new KnowledgeTimeQuery(KnowledgeTimeQueryMode.History, IncludeDisputed: true, Limit: 500), assertionId, ct);

    public async Task<KnowledgeContradictionProposal> CreateContradictionProposalAsync(
        KnowledgeContradictionProposalDraft draft,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        if (string.IsNullOrWhiteSpace(draft.LeftAssertionId)
            || string.IsNullOrWhiteSpace(draft.LeftRevisionId)
            || string.IsNullOrWhiteSpace(draft.RightAssertionId)
            || string.IsNullOrWhiteSpace(draft.RightRevisionId))
            throw new ArgumentException("Both exact assertion and revision identities are required.", nameof(draft));
        if (string.Equals(draft.LeftRevisionId, draft.RightRevisionId, StringComparison.Ordinal))
            throw new ArgumentException("A contradiction proposal requires two different revisions.", nameof(draft));
        if (string.IsNullOrWhiteSpace(draft.Explanation))
            throw new ArgumentException("A contradiction proposal requires an explanation.", nameof(draft));

        await EnsureInitializedAsync(ct);
        await using var c = new SqliteConnection(Cs);
        await c.OpenAsync(ct);
        await EnsureLegacyAssertionsAsync(c, ct);
        await using var tx = (SqliteTransaction)await c.BeginTransactionAsync(ct);
        var left = await LoadStoredRevisionAsync(c, tx, draft.LeftRevisionId, ct)
            ?? throw new KeyNotFoundException($"Revision '{draft.LeftRevisionId}' was not found.");
        var right = await LoadStoredRevisionAsync(c, tx, draft.RightRevisionId, ct)
            ?? throw new KeyNotFoundException($"Revision '{draft.RightRevisionId}' was not found.");
        if (!string.Equals(left.Public.AssertionId, draft.LeftAssertionId, StringComparison.Ordinal)
            || !string.Equals(right.Public.AssertionId, draft.RightAssertionId, StringComparison.Ordinal))
            throw new ArgumentException("Each revision must belong to its named assertion.", nameof(draft));

        var proposalId = NewRevisionId();
        var created = _timeProvider.GetUtcNow().UtcDateTime;
        var origin = draft.Origin == KnowledgeTemporalOrigin.DeterministicRule
            ? KnowledgeTemporalOrigin.DeterministicRule
            : KnowledgeTemporalOrigin.ModelInference;
        await ExecuteAsync(c, tx, @"
            INSERT INTO knowledge_contradiction_proposals (
                proposal_id, left_assertion_id, left_revision_id, right_assertion_id,
                right_revision_id, explanation, origin, source_comparison,
                effective_time_comparison, proposed_disposition, missing_evidence,
                status, created_at)
            VALUES ($proposal, $leftAssertion, $leftRevision, $rightAssertion,
                $rightRevision, $explanation, $origin, $sourceComparison,
                $effectiveTimeComparison, $disposition, $missingEvidence,
                'Pending', $created)", ct,
            ("$proposal", proposalId),
            ("$leftAssertion", draft.LeftAssertionId),
            ("$leftRevision", draft.LeftRevisionId),
            ("$rightAssertion", draft.RightAssertionId),
            ("$rightRevision", draft.RightRevisionId),
            ("$explanation", Bound(draft.Explanation, 4096)),
            ("$origin", origin.ToString()),
            ("$sourceComparison", Bound(draft.SourceComparison, 2048)),
            ("$effectiveTimeComparison", Bound(draft.EffectiveTimeComparison, 2048)),
            ("$disposition", draft.ProposedDisposition.ToString()),
            ("$missingEvidence", Bound(draft.MissingEvidence, 2048)),
            ("$created", created.ToString("O")));
        await tx.CommitAsync(ct);

        return new KnowledgeContradictionProposal(
            proposalId,
            draft.LeftAssertionId,
            draft.LeftRevisionId,
            draft.RightAssertionId,
            draft.RightRevisionId,
            Bound(draft.Explanation, 4096),
            origin,
            Bound(draft.SourceComparison, 2048),
            Bound(draft.EffectiveTimeComparison, 2048),
            draft.ProposedDisposition,
            Bound(draft.MissingEvidence, 2048),
            KnowledgeContradictionProposalStatus.Pending,
            created,
            null);
    }

    public async Task<IReadOnlyList<KnowledgeContradictionProposal>> GetContradictionProposalsAsync(
        string? assertionId = null,
        bool includeReviewed = false,
        CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var c = new SqliteConnection(Cs);
        await c.OpenAsync(ct);
        await EnsureLegacyAssertionsAsync(c, ct);
        var command = c.CreateCommand();
        var conditions = new List<string>();
        if (!includeReviewed)
            conditions.Add("status = 'Pending'");
        if (!string.IsNullOrWhiteSpace(assertionId))
        {
            conditions.Add("(left_assertion_id = $assertion OR right_assertion_id = $assertion)");
            command.Parameters.AddWithValue("$assertion", assertionId);
        }
        var where = conditions.Count == 0 ? "1 = 1" : string.Join(" AND ", conditions);
        command.CommandText = $@"
            SELECT proposal_id, left_assertion_id, left_revision_id, right_assertion_id,
                   right_revision_id, explanation, origin, source_comparison,
                   effective_time_comparison, proposed_disposition, missing_evidence,
                   status, created_at
            FROM knowledge_contradiction_proposals
            WHERE {where}
            ORDER BY created_at DESC LIMIT 100";
        var proposals = new List<KnowledgeContradictionProposal>();
        var stored = new List<(string ProposalId, string LeftAssertionId, string LeftRevisionId,
            string RightAssertionId, string RightRevisionId, string Explanation, string Origin,
            string SourceComparison, string EffectiveTimeComparison, string Disposition,
            string MissingEvidence, string Status, string CreatedAt)>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            stored.Add((
                reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetString(7),
                reader.GetString(8), reader.GetString(9), reader.GetString(10), reader.GetString(11),
                reader.GetString(12)));
        }
        foreach (var row in stored)
        {
            var origin = Enum.TryParse<KnowledgeTemporalOrigin>(row.Origin, out var parsedOrigin)
                ? parsedOrigin : KnowledgeTemporalOrigin.ModelInference;
            var disposition = Enum.TryParse<KnowledgeContradictionDisposition>(row.Disposition, out var parsedDisposition)
                ? parsedDisposition : KnowledgeContradictionDisposition.NoRelationship;
            var status = Enum.TryParse<KnowledgeContradictionProposalStatus>(row.Status, out var parsedStatus)
                ? parsedStatus : KnowledgeContradictionProposalStatus.Pending;
            var decision = await LoadContradictionDecisionAsync(c, row.ProposalId, ct);
            proposals.Add(new KnowledgeContradictionProposal(
                row.ProposalId,
                row.LeftAssertionId,
                row.LeftRevisionId,
                row.RightAssertionId,
                row.RightRevisionId,
                row.Explanation,
                origin,
                row.SourceComparison,
                row.EffectiveTimeComparison,
                disposition,
                row.MissingEvidence,
                status,
                SqliteDateTime.Parse(row.CreatedAt),
                decision));
        }
        return proposals;
    }

    public async Task RejectContradictionProposalAsync(
        string proposalId,
        KnowledgeRevisionDecision decision,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(proposalId))
            throw new ArgumentException("Proposal id is required.", nameof(proposalId));
        var normalized = NormalizeDecision(decision, "reject-contradiction", _timeProvider.GetUtcNow().UtcDateTime);
        await EnsureInitializedAsync(ct);
        await using var c = new SqliteConnection(Cs);
        await c.OpenAsync(ct);
        await EnsureLegacyAssertionsAsync(c, ct);
        await using var tx = (SqliteTransaction)await c.BeginTransactionAsync(ct);
        var status = await ScalarStringAsync(c, tx,
            "SELECT status FROM knowledge_contradiction_proposals WHERE proposal_id = $id",
            ct, ("$id", proposalId));
        if (status is null)
            throw new KeyNotFoundException($"Contradiction proposal '{proposalId}' was not found.");
        if (!string.Equals(status, KnowledgeContradictionProposalStatus.Pending.ToString(), StringComparison.Ordinal))
            throw new InvalidOperationException("Only a pending contradiction proposal can be rejected.");

        await ExecuteAsync(c, tx,
            "UPDATE knowledge_contradiction_proposals SET status = 'Rejected' WHERE proposal_id = $id",
            ct, ("$id", proposalId));
        await ExecuteAsync(c, tx, @"
            INSERT INTO knowledge_contradiction_decisions (
                proposal_id, decision_id, kind, actor, reason, recorded_at)
            VALUES ($proposal, $decision, $kind, $actor, $reason, $recorded)", ct,
            ("$proposal", proposalId), ("$decision", normalized.DecisionId ?? NewRevisionId()),
            ("$kind", normalized.Kind), ("$actor", normalized.Actor),
            ("$reason", normalized.Reason), ("$recorded", normalized.RecordedAtUtc.ToString("O")));
        await tx.CommitAsync(ct);
    }

    private static async Task<KnowledgeRevisionDecision?> LoadContradictionDecisionAsync(
        SqliteConnection c,
        string proposalId,
        CancellationToken ct)
    {
        await using var command = c.CreateCommand();
        command.CommandText = @"
            SELECT decision_id, kind, actor, reason, recorded_at
            FROM knowledge_contradiction_decisions
            WHERE proposal_id = $proposal";
        command.Parameters.AddWithValue("$proposal", proposalId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new KnowledgeRevisionDecision(reader.GetString(1), reader.GetString(2), reader.GetString(3),
                SqliteDateTime.Parse(reader.GetString(4)), reader.GetString(0))
            : null;
    }

    private async Task<IReadOnlyList<KnowledgeAssertionRevision>> QueryAsync(
        KnowledgeTimeQuery query,
        string assertionId,
        CancellationToken ct)
    {
        await EnsureInitializedAsync(ct);
        await using var c = new SqliteConnection(Cs);
        await c.OpenAsync(ct);
        await EnsureLegacyAssertionsAsync(c, ct);
        var cmd = c.CreateCommand();
        var status = query.IncludeDisputed ? "" : " AND r.status <> 'Disputed'";
        cmd.CommandText = $"SELECT r.revision_id FROM knowledge_revisions r WHERE r.assertion_id = $id{status} ORDER BY r.recorded_at DESC LIMIT $limit";
        cmd.Parameters.AddWithValue("$id", assertionId);
        cmd.Parameters.AddWithValue("$limit", Math.Clamp(query.Limit, 1, 500));
        var ids = new List<string>();
        await using (var rd = await cmd.ExecuteReaderAsync(ct))
        {
            while (await rd.ReadAsync(ct)) ids.Add(rd.GetString(0));
        }
        var result = new List<KnowledgeAssertionRevision>(ids.Count);
        foreach (var id in ids)
        {
            var revision = await LoadStoredRevisionAsync(c, null, id, ct);
            if (revision is not null) result.Add(revision.Public);
        }
        return result;
    }

    private async Task<KnowledgeAssertionRevision> CreateSuccessorAsync(
        string assertionId,
        string expectedCurrentRevisionId,
        KnowledgeRevisionDraft draft,
        string decisionKind,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(draft.Memory);
        if (!string.Equals(assertionId, draft.Memory.Id, StringComparison.Ordinal))
            throw new ArgumentException("The draft memory id must match the assertion id.", nameof(draft));

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var memory = PrepareMemoryForWrite(draft.Memory, now);
        var (embedding, embeddingDim) = await TryEmbedAsync(memory.Content, ct);

        await EnsureInitializedAsync(ct);
        await using var c = new SqliteConnection(Cs);
        await c.OpenAsync(ct);
        await EnsureLegacyAssertionsAsync(c, ct);
        await using var tx = (SqliteTransaction)await c.BeginTransactionAsync(ct);
        var currentId = await RequireExpectedCurrentAsync(c, tx, assertionId, expectedCurrentRevisionId, ct);
        var previous = await LoadStoredRevisionAsync(c, tx, currentId, ct)
            ?? throw new InvalidOperationException($"Current revision '{currentId}' was not found.");
        var sources = NormalizeSources(ResolveSources(draft.SourceReferences, memory, previous.Public.SourceReferences));
        memory.Source = sources.FirstOrDefault();
        var revisionId = NewRevisionId();
        var decision = NormalizeDecision(draft.Decision, decisionKind, now);

        await UpdateRevisionStatusAsync(c, tx, currentId, KnowledgeRevisionStatus.Superseded, ct);
        await InsertRevisionAsync(c, tx, assertionId, revisionId, currentId, memory, now,
            draft.EffectiveFromUtc, draft.EffectiveToUtc, draft.TemporalOrigin, sources, decision,
            embedding, embeddingDim, KnowledgeRevisionStatus.Current, ct);
        await UpdateCurrentRevisionAsync(c, tx, assertionId, revisionId, ct);
        await UpsertMemoryProjectionAsync(c, tx, memory, embedding, embeddingDim, replaceEmbedding: true, ct);
        await tx.CommitAsync(ct);

        return ToPublicRevision(assertionId, revisionId, currentId, memory, now,
            draft.EffectiveFromUtc, draft.EffectiveToUtc, draft.TemporalOrigin, sources,
            KnowledgeRevisionStatus.Current, decision);
    }

    private async Task<string> RequireExpectedCurrentAsync(
        SqliteConnection c,
        SqliteTransaction tx,
        string assertionId,
        string expectedCurrentRevisionId,
        CancellationToken ct)
    {
        var actual = await ScalarStringAsync(c, tx,
            "SELECT current_revision_id FROM knowledge_assertions WHERE assertion_id = $id",
            ct, ("$id", assertionId));
        if (!string.Equals(actual, expectedCurrentRevisionId, StringComparison.Ordinal))
            throw new KnowledgeRevisionConflictException(assertionId, expectedCurrentRevisionId, actual);
        return actual!;
    }

    private static Memory PrepareMemoryForWrite(Memory memory, DateTime now)
    {
        if (string.IsNullOrWhiteSpace(memory.Id))
            throw new ArgumentException("Memory id is required.", nameof(memory));
        if (memory.CreatedAt == default)
            memory.CreatedAt = now;
        memory.UpdatedAt = now;
        memory.Tags = NormalizeTags(memory.Tags);
        var relationships = KnowledgeRelationshipSemantics.Normalize(memory.Relationships, memory.RelatedMemoryIds);
        memory.Relationships = relationships;
        memory.RelatedMemoryIds = relationships
            .Where(r => r.Kind == KnowledgeRelationshipKind.RelatedTo && r.Target.Kind == KnowledgeEntityKind.Memory)
            .Select(r => r.Target.Id)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return memory;
    }

    private static Memory ApplyPresentation(Memory existing, KnowledgePresentationMutation mutation, DateTime now)
    {
        existing.Title = mutation.Title;
        existing.Scope = mutation.Scope;
        existing.ScopeId = mutation.ScopeId;
        existing.Category = mutation.Category;
        existing.Tags = NormalizeTags(mutation.Tags);
        existing.ImportanceScore = mutation.ImportanceScore;
        existing.IsPinned = mutation.IsPinned;
        existing.IsArchived = mutation.IsArchived;
        existing.FrequencyCount = mutation.FrequencyCount;
        existing.LastMergeTime = mutation.LastMergeTime;
        existing.ExpirationDate = mutation.ExpirationDate;
        existing.Relationships = KnowledgeRelationshipSemantics.Normalize(mutation.Relationships, mutation.RelatedMemoryIds);
        existing.RelatedMemoryIds = existing.Relationships
            .Where(r => r.Kind == KnowledgeRelationshipKind.RelatedTo && r.Target.Kind == KnowledgeEntityKind.Memory)
            .Select(r => r.Target.Id)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        existing.IsEncrypted = mutation.IsEncrypted;
        existing.SourceConversationId = mutation.SourceConversationId;
        existing.UpdatedAt = now;
        return existing;
    }

    private async Task<(byte[]? Blob, int? Dimension)> TryEmbedAsync(string content, CancellationToken ct)
    {
        if (_embeddings is null || string.IsNullOrWhiteSpace(content))
            return (null, null);
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(_queryEmbedTimeout);
            var vector = await _embeddings.EmbedAsync(content, timeoutCts.Token);
            return (ToBlob(vector), vector.Length);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return (null, null);
        }
    }

    private static string CurrentProjectionSql(string tail) => $@"
        SELECT m.*, r.revision_id AS current_revision_id
        FROM memories m
        JOIN knowledge_assertions a ON a.assertion_id = m.id
        JOIN knowledge_revisions r ON r.revision_id = a.current_revision_id
        WHERE r.status IN ('Current', 'Archived')
          {tail}";

    private static string NewRevisionId() => Guid.NewGuid().ToString("N");

    private static IReadOnlyList<SourceReference> ResolveSources(
        IReadOnlyList<SourceReference>? sources,
        Memory memory,
        IReadOnlyList<SourceReference>? fallback = null)
    {
        if (sources is not null)
            return sources;
        if (memory.Source is not null)
            return [memory.Source];
        return fallback ?? [];
    }

    private static IReadOnlyList<SourceReference> NormalizeSources(IEnumerable<SourceReference> sources) =>
        sources.Select(source => new SourceReference(
            source.Kind,
            Bound(source.Title, 512),
            BoundNullable(source.Locator, 2048),
            BoundNullable(source.Snippet, 4096),
            source.Score is { } score && double.IsFinite(score) ? score : null,
            source.Timestamp?.ToUniversalTime(),
            source.EvidenceOrigin)).ToList();

    private static KnowledgeRevisionDecision NormalizeDecision(
        KnowledgeRevisionDecision? decision,
        string defaultKind,
        DateTime now)
    {
        if (decision is null)
            return new KnowledgeRevisionDecision(defaultKind, "system", "Accepted by the owning writer.", now, NewRevisionId());
        return decision with
        {
            Kind = Bound(decision.Kind, 128),
            Actor = Bound(decision.Actor, 128),
            Reason = Bound(decision.Reason, 2048),
            RecordedAtUtc = decision.RecordedAtUtc == default ? now : decision.RecordedAtUtc.ToUniversalTime(),
            DecisionId = string.IsNullOrWhiteSpace(decision.DecisionId) ? NewRevisionId() : Bound(decision.DecisionId, 128)
        };
    }

    private static KnowledgeAssertionRevision ToPublicRevision(
        string assertionId,
        string revisionId,
        string? previousRevisionId,
        Memory memory,
        DateTime recordedAt,
        DateTime? effectiveFrom,
        DateTime? effectiveTo,
        KnowledgeTemporalOrigin temporalOrigin,
        IReadOnlyList<SourceReference> sources,
        KnowledgeRevisionStatus status,
        KnowledgeRevisionDecision? decision) =>
        new(assertionId, revisionId, previousRevisionId, memory.Content, memory.Scope, memory.ScopeId,
            memory.Category, recordedAt, effectiveFrom, effectiveTo, temporalOrigin, sources, status, decision);

    private static async Task InsertAssertionAsync(
        SqliteConnection c,
        SqliteTransaction tx,
        string assertionId,
        string revisionId,
        DateTime createdAt,
        CancellationToken ct)
    {
        await ExecuteAsync(c, tx, @"
            INSERT INTO knowledge_assertions (assertion_id, current_revision_id, created_at)
            VALUES ($id, $revision, $created)", ct,
            ("$id", assertionId), ("$revision", revisionId), ("$created", createdAt.ToString("O")));
    }
}
