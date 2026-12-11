using System.Text.Json;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hermaeus.Services;

namespace Hermaeus.ViewModels;

public partial class MemoriesViewModel
{
    [RelayCommand]
    public async Task TogglePinAsync(string memoryId)
    {
        try
        {
            var memory = await _store.GetByIdAsync(memoryId);
            if (memory is null) return;

            memory.IsPinned = !memory.IsPinned;
            var revision = await _knowledge.GetCurrentRevisionAsync(memoryId);
            if (revision is null) return;
            await _knowledge.MutatePresentationAsync(memoryId, revision.RevisionId,
                KnowledgePresentationMutation.FromMemory(memory));

            var item = Memories.FirstOrDefault(m => m.Id == memoryId);
            if (item is not null)
            {
                item.IsPinned = memory.IsPinned;
                if (memory.IsPinned)
                {
                    OtherMemories.Remove(item);
                    if (!PinnedMemories.Contains(item))
                        PinnedMemories.Add(item);
                }
                else
                {
                    PinnedMemories.Remove(item);
                    if (!OtherMemories.Contains(item))
                        OtherMemories.Add(item);
                }
            }

            _toasts.Show(memory.IsPinned ? "Memory pinned" : "Memory unpinned", "", ToastKind.Info);
        }
        catch (Exception ex)
        {
            _toasts.Show("Error", $"Failed to update memory: {ex.Message}", ToastKind.Error);
        }
    }

    [RelayCommand]
    public async Task ToggleArchiveAsync(string memoryId)
    {
        try
        {
            var memory = await _store.GetByIdAsync(memoryId);
            if (memory is null) return;

            memory.IsArchived = !memory.IsArchived;
            var revision = await _knowledge.GetCurrentRevisionAsync(memoryId);
            if (revision is null) return;
            await _knowledge.MutatePresentationAsync(memoryId, revision.RevisionId,
                KnowledgePresentationMutation.FromMemory(memory));

            var item = Memories.FirstOrDefault(m => m.Id == memoryId);
            if (item is not null)
            {
                Memories.Remove(item);
                PinnedMemories.Remove(item);
                OtherMemories.Remove(item);
            }

            _toasts.Show(memory.IsArchived ? "Memory archived" : "Memory restored", "", ToastKind.Info);
        }
        catch (Exception ex)
        {
            _toasts.Show("Error", $"Failed to update memory: {ex.Message}", ToastKind.Error);
        }
    }

    private async Task LoadMemoriesAsync()
    {
        IsLoading = true;
        try
        {
            var memories = await _store.GetAllAsync(includeArchived: false);
            ReplaceMemoryCollections(memories);
            TotalCount = Memories.Count;
        }
        finally
        {
            IsLoading = false;
        }
    }

    private void ReplaceMemoryCollections(IEnumerable<Memory> memories)
    {
        Memories.Clear();
        PinnedMemories.Clear();
        OtherMemories.Clear();
        foreach (var memory in memories
                     .Where(item => item.Scope != MemoryScope.Workspace)
                     .OrderByDescending(item => item.IsPinned)
                     .ThenByDescending(item => MemoryLifecycle.ComputeEffectiveImportance(item)))
        {
            var item = ToViewModel(memory);
            Memories.Add(item);
            (item.IsPinned ? PinnedMemories : OtherMemories).Add(item);
        }
    }

    /// <summary>
    /// r12 02-async-and-threading.md 2.3: debounces per-keystroke search
    /// (one DB search per character otherwise, with unordered completion
    /// interleaving Clear/Add on the bound <see cref="Memories"/>
    /// collection) using the same 300 ms + CTS shape as
    /// <see cref="MainWindowViewModel.OnSearchQueryChanged"/>.
    /// </summary>
    partial void OnSearchTextChanged(string value)
    {
        _searchTextCts?.Cancel();
        _searchTextCts?.Dispose();
        _searchTextCts = new CancellationTokenSource();
        var token = _searchTextCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(300, token);
                if (token.IsCancellationRequested) return;
                await RunOnUiAsync(SearchAsync);
            }
            catch (OperationCanceledException) { }
        }, token);
    }

    partial void OnSelectedCategoryChanged(string value)
    {
        SearchCommand.Execute(null);
    }

    partial void OnSelectedConversationFilterChanged(ConversationFilterItemViewModel? value)
    {
        ExportConversationCsvCommand.NotifyCanExecuteChanged();
        SearchCommand.Execute(null);
    }

    private static MemoryItemViewModel ToViewModel(Memory memory) => new()
    {
        Id = memory.Id,
        Category = memory.Category,
        Content = memory.Content,
        CreatedAt = memory.CreatedAt,
        UpdatedAt = memory.UpdatedAt,
        IsPinned = memory.IsPinned,
        IsArchived = memory.IsArchived,
        ImportanceScore = memory.ImportanceScore,
        EffectiveImportance = MemoryLifecycle.ComputeEffectiveImportance(memory),
        RecallCount = memory.RecallCount,
        LastRecalledAt = memory.LastRecalledAt,
        Tags = string.Join(", ", memory.Tags),
        FrequencyCount = memory.FrequencyCount
    };

    private static MemoryRevisionItemViewModel ToRevisionViewModel(
        KnowledgeAssertionRevision revision,
        KnowledgeAssertionRevision? previous) => new()
    {
        RevisionId = revision.RevisionId,
        PreviousRevisionId = revision.PreviousRevisionId,
        Content = revision.Content,
        Status = revision.Status,
        RecordedAt = revision.RecordedAtUtc,
        EffectiveFrom = revision.EffectiveFromUtc,
        EffectiveTo = revision.EffectiveToUtc,
        DiffDisplay = BuildRevisionDiff(revision.Content, previous?.Content),
        Decision = revision.Decision is null
            ? "No decision recorded"
            : $"{revision.Decision.Kind} by {revision.Decision.Actor}: {revision.Decision.Reason}",
        Sources = revision.SourceReferences.Count == 0
            ? "No source references"
            : string.Join(", ", revision.SourceReferences.Select(source => source.Title))
    };

    private static string BuildRevisionDiff(string current, string? previous)
    {
        if (previous is null)
            return "Diff: initial revision";
        if (string.Equals(current, previous, StringComparison.Ordinal))
            return "Diff: content unchanged";

        static string Preview(string value)
        {
            var compact = value.ReplaceLineEndings(" ").Trim();
            return compact.Length <= 180 ? compact : $"{compact[..180]}...";
        }

        return $"Diff: - {Preview(previous)} + {Preview(current)}";
    }

    private static VersionedMemoryRevisionExport ToVersionedMemoryRevisionExport(KnowledgeAssertionRevision revision) =>
        new(
            revision.RevisionId,
            revision.PreviousRevisionId,
            RedactAndBound(revision.Content, 65536),
            revision.Scope,
            RedactAndBound(revision.ScopeId, 2048),
            RedactAndBound(revision.Category, 128),
            revision.RecordedAtUtc,
            revision.EffectiveFromUtc,
            revision.EffectiveToUtc,
            revision.TemporalOrigin,
            revision.SourceReferences.Select(source => new VersionedMemorySourceExport(
                source.Kind,
                RedactAndBound(source.Title, 512),
                RedactAndBound(source.Locator, 2048),
                RedactAndBound(source.Snippet, 4096),
                source.Score,
                source.Timestamp,
                source.EvidenceOrigin)).ToList(),
            revision.Status,
            revision.Decision is null
                ? null
                : new VersionedMemoryDecisionExport(
                    RedactAndBound(revision.Decision.Kind, 128),
                    RedactAndBound(revision.Decision.Actor, 128),
                    RedactAndBound(revision.Decision.Reason, 2048),
                    revision.Decision.RecordedAtUtc,
                    revision.Decision.DecisionId));

    private static KnowledgeContradictionProposalViewModel ToContradictionProposalViewModel(
        KnowledgeContradictionProposal proposal) => new()
        {
            ProposalId = proposal.ProposalId,
            LeftRevision = $"{proposal.LeftAssertionId} / {proposal.LeftRevisionId}",
            RightRevision = $"{proposal.RightAssertionId} / {proposal.RightRevisionId}",
            Explanation = proposal.Explanation,
            SourceComparison = proposal.SourceComparison,
            EffectiveTimeComparison = proposal.EffectiveTimeComparison,
            MissingEvidence = proposal.MissingEvidence,
            Status = proposal.Status,
            Decision = proposal.Decision is null
                ? "Pending owner review"
                : $"{proposal.Decision.Kind} by {proposal.Decision.Actor}: {proposal.Decision.Reason}"
        };

    private static string? RedactAndBound(string? value, int maximum)
    {
        if (value is null) return null;
        var redacted = ExportRedactor.Redact(value);
        return redacted[..Math.Min(redacted.Length, maximum)];
    }

    private sealed record VersionedMemoryExport(
        int Version,
        DateTime ExportedAtUtc,
        IReadOnlyList<VersionedMemoryAssertionExport> Assertions);

    private sealed record VersionedMemoryAssertionExport(
        string AssertionId,
        IReadOnlyList<VersionedMemoryRevisionExport> Revisions);

    private sealed record VersionedMemoryRevisionExport(
        string RevisionId,
        string? PreviousRevisionId,
        string? Content,
        MemoryScope Scope,
        string? ScopeId,
        string? Category,
        DateTime RecordedAtUtc,
        DateTime? EffectiveFromUtc,
        DateTime? EffectiveToUtc,
        KnowledgeTemporalOrigin TemporalOrigin,
        IReadOnlyList<VersionedMemorySourceExport> Sources,
        KnowledgeRevisionStatus Status,
        VersionedMemoryDecisionExport? Decision);

    private sealed record VersionedMemorySourceExport(
        ProvenanceKind Kind,
        string? Title,
        string? Locator,
        string? Snippet,
        double? Score,
        DateTime? Timestamp,
        EvidenceOrigin EvidenceOrigin);

    private sealed record VersionedMemoryDecisionExport(
        string? Kind,
        string? Actor,
        string? Reason,
        DateTime RecordedAtUtc,
        string? DecisionId);
}
