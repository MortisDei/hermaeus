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
    private static List<string> NormalizeTags(IEnumerable<string> tags) =>
        tags
            .Select(t => t.Trim())
            .Where(t => t.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static string Bound(string value, int maximum) =>
        (value ?? string.Empty).Trim()[..Math.Min((value ?? string.Empty).Trim().Length, maximum)];

    private static string? BoundNullable(string? value, int maximum) =>
        string.IsNullOrWhiteSpace(value) ? null : Bound(value, maximum);

    private sealed record StoredRevision(
        KnowledgeAssertionRevision Public,
        MemoryRevisionMetadata Metadata);

    private sealed record MemoryRevisionMetadata(
        string Title,
        DateTime CreatedAt,
        DateTime UpdatedAt,
        string? SourceConversationId,
        double ImportanceScore,
        List<string> Tags,
        bool IsPinned,
        bool IsArchived,
        int FrequencyCount,
        DateTime? LastMergeTime,
        DateTime? ExpirationDate,
        List<string> RelatedMemoryIds,
        List<KnowledgeRelationship> Relationships,
        bool IsEncrypted,
        int RecallCount,
        DateTime? LastRecalledAt)
    {
        public static MemoryRevisionMetadata Empty => new(
            string.Empty, DateTime.UtcNow, DateTime.UtcNow, null, 0.5, [], false, false, 1,
            null, null, [], [], false, 0, null);

        public static MemoryRevisionMetadata FromMemory(Memory memory) => new(
            memory.Title,
            memory.CreatedAt,
            memory.UpdatedAt,
            memory.SourceConversationId,
            memory.ImportanceScore,
            NormalizeTags(memory.Tags),
            memory.IsPinned,
            memory.IsArchived,
            memory.FrequencyCount,
            memory.LastMergeTime,
            memory.ExpirationDate,
            memory.RelatedMemoryIds.ToList(),
            memory.Relationships.ToList(),
            memory.IsEncrypted,
            memory.RecallCount,
            memory.LastRecalledAt);

        public Memory ToMemory(
            string id,
            string content,
            MemoryScope scope,
            string scopeId,
            string category,
            DateTime createdAt,
            DateTime updatedAt)
        {
            var relationships = KnowledgeRelationshipSemantics.Normalize(Relationships, RelatedMemoryIds);
            return new Memory
            {
                Id = id,
                Scope = scope,
                ScopeId = scopeId,
                Title = Title,
                Category = category,
                Content = content,
                CreatedAt = createdAt,
                UpdatedAt = updatedAt,
                SourceConversationId = SourceConversationId,
                ImportanceScore = ImportanceScore,
                Tags = NormalizeTags(Tags),
                IsPinned = IsPinned,
                IsArchived = IsArchived,
                FrequencyCount = FrequencyCount,
                LastMergeTime = LastMergeTime,
                ExpirationDate = ExpirationDate,
                RelatedMemoryIds = relationships
                    .Where(r => r.Kind == KnowledgeRelationshipKind.RelatedTo && r.Target.Kind == KnowledgeEntityKind.Memory)
                    .Select(r => r.Target.Id)
                    .Distinct(StringComparer.Ordinal)
                    .ToList(),
                Relationships = relationships,
                IsEncrypted = IsEncrypted,
                RecallCount = RecallCount,
                LastRecalledAt = LastRecalledAt
            };
        }
    }

    private sealed class SharedMemorySearch : IDisposable
    {
        private readonly object _gate = new();
        private readonly CancellationTokenSource _requestCts = new();
        private int _waiters;
        private bool _completed;
        private bool _cancelled;

        public SharedMemorySearch(Func<CancellationToken, Task<List<Memory>>> factory) =>
            Completion = RunAsync(factory);

        public Task<List<Memory>> Completion { get; }

        public async Task<List<Memory>> WaitAsync(CancellationToken ct)
        {
            lock (_gate)
                _waiters++;

            try
            {
                return await Completion.WaitAsync(ct);
            }
            finally
            {
                var cancel = false;
                lock (_gate)
                {
                    _waiters--;
                    if (_waiters == 0 && !_completed && !_cancelled)
                    {
                        _cancelled = true;
                        cancel = true;
                    }
                }

                if (cancel)
                    _requestCts.Cancel();
            }
        }

        private async Task<List<Memory>> RunAsync(Func<CancellationToken, Task<List<Memory>>> factory)
        {
            try
            {
                return await factory(_requestCts.Token);
            }
            finally
            {
                lock (_gate)
                    _completed = true;
            }
        }

        public void Dispose() => _requestCts.Dispose();
    }
}
