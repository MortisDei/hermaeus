using System.Text.Json;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hermaeus.Services;

namespace Hermaeus.ViewModels;

/// <summary>
/// ViewModel for a single memory item in the UI.
/// </summary>
public partial class MemoryItemViewModel : ObservableObject
{
    public required string Id { get; init; }
    public required string Category { get; init; }
    public required string Content { get; init; }
    public required DateTime CreatedAt { get; init; }
    public required DateTime UpdatedAt { get; init; }
    public required double ImportanceScore { get; init; }
    public double EffectiveImportance { get; init; }
    public int RecallCount { get; init; }
    public DateTime? LastRecalledAt { get; init; }
    public string Tags { get; init; } = string.Empty;
    public int FrequencyCount { get; init; } = 1;

    [ObservableProperty] private bool _isPinned;
    [ObservableProperty] private bool _isArchived;

    public string CategoryDisplay => Category switch
    {
        "facts" => "📌 Fact",
        "preferences" => "❤️ Preference",
        "learned_behaviors" => "🧠 Learned",
        "interests" => "✨ Interest",
        _ => Category
    };

    public string CreatedDisplay
    {
        get
        {
            var local = CreatedAt.Kind == DateTimeKind.Utc ? CreatedAt.ToLocalTime() : CreatedAt;
            var today = DateTime.Today;
            return local.Date == today
                ? local.ToString("HH:mm")
                : local.Date >= today.AddDays(-7)
                    ? local.ToString("ddd")
                    : local.ToString("d MMM");
        }
    }

    public string RecallDisplay => LastRecalledAt is null
        ? "Never recalled"
        : $"Recalled {RecallCount}x, last {LastRecalledAt.Value.ToLocalTime():d MMM}";

    public string ImportanceDisplay => ImportanceScore switch
    {
        >= 0.8 => "Very Important",
        >= 0.6 => "Important",
        >= 0.4 => "Medium",
        _ => "Low"
    };

    public string PinButtonLabel => IsPinned ? "Unpin" : "Pin";
    public string PinStateLabel => IsPinned ? "Pinned" : "Not pinned";

    partial void OnIsPinnedChanged(bool value)
    {
        OnPropertyChanged(nameof(PinButtonLabel));
        OnPropertyChanged(nameof(PinStateLabel));
    }
}

public sealed class MemoryRevisionItemViewModel
{
    public required string RevisionId { get; init; }
    public string? PreviousRevisionId { get; init; }
    public required string Content { get; init; }
    public required KnowledgeRevisionStatus Status { get; init; }
    public required DateTime RecordedAt { get; init; }
    public DateTime? EffectiveFrom { get; init; }
    public DateTime? EffectiveTo { get; init; }
    public required string DiffDisplay { get; init; }
    public required string Decision { get; init; }
    public required string Sources { get; init; }
    public string StatusDisplay => Status.ToString();
    public string RecordedDisplay => $"Recorded {RecordedAt.ToLocalTime():g}";
    public string EffectiveDisplay => EffectiveFrom is null
        ? "Effective time: Unknown"
        : EffectiveTo is null
            ? $"Effective from {EffectiveFrom.Value.ToLocalTime():g}"
            : $"Effective {EffectiveFrom.Value.ToLocalTime():g} to {EffectiveTo.Value.ToLocalTime():g}";
}

public sealed class KnowledgeContradictionProposalViewModel
{
    public required string ProposalId { get; init; }
    public required string LeftRevision { get; init; }
    public required string RightRevision { get; init; }
    public required string Explanation { get; init; }
    public required string SourceComparison { get; init; }
    public required string EffectiveTimeComparison { get; init; }
    public required string MissingEvidence { get; init; }
    public required KnowledgeContradictionProposalStatus Status { get; init; }
    public required string Decision { get; init; }
    public string StatusDisplay => Status.ToString();
}

/// <summary>
/// One entry in the conversation filter list: a conversation and how many
/// memories it has contributed, used to triage memory sprawl per-conversation.
/// </summary>
public partial class ConversationFilterItemViewModel : ObservableObject
{
    public required string ConversationId { get; init; }
    public required string Title { get; init; }
    [ObservableProperty] private int _memoryCount;

    public string Display => $"{Title} ({MemoryCount})";
}
