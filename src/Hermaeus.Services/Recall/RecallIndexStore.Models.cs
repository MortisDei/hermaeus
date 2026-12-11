using System.Diagnostics;
using System.Globalization;
using Hermaeus.Core.Services;
using Hermaeus.Core.Models;
using Hermaeus.Rag.Embeddings;
using Hermaeus.Services;
using Microsoft.Data.Sqlite;

namespace Hermaeus.Services.Recall;

public sealed class RecallEntry
{
    public string Id { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty; // "message" | "task"
    public string SourceId { get; set; } = string.Empty;
    public string SubId { get; set; } = string.Empty;
    public string ProjectId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;
    public bool IsArchived { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime IndexedAt { get; set; } = DateTime.UtcNow;

    /// <summary>Query-time only; not persisted.</summary>
    public double RelevanceScore { get; set; }
}

public sealed record RecallEmbeddingBackfillStatus(
    string OperationId,
    int SelectedCount,
    int EmbeddedCount,
    int FailedCount,
    int DeferredCount,
    int ExhaustedCount,
    int PendingCount,
    string? LastFailure)
{
    public static RecallEmbeddingBackfillStatus None(string operationId) =>
        new(operationId, 0, 0, 0, 0, 0, 0, null);
}
