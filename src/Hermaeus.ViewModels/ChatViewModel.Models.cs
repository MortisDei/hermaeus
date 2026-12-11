using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using Hermaeus.Agent.Models;
using Hermaeus.Agent.Services;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Hermaeus.Rag;
using Hermaeus.Rag.Models;
using Hermaeus.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Hermaeus.ViewModels;

/// <summary>r19 5.4: one file saved from a chat code block, shown in the Artifacts strip.</summary>
public sealed class ChatArtifactViewModel
{
    public ChatArtifactViewModel(ChatArtifact artifact)
    {
        FileName = artifact.FileName;
        FullPath = artifact.FullPath;
        SizeBytes = artifact.SizeBytes;
        SavedAtUtc = artifact.SavedAtUtc;
    }

    public string FileName { get; }
    public string FullPath { get; }
    public long SizeBytes { get; }
    public DateTime SavedAtUtc { get; }
    public string SizeLabel => SizeBytes < 1024 ? $"{SizeBytes} B" : $"{SizeBytes / 1024.0:F1} KB";
}

public sealed class ChatContextPartViewModel
{
    public string Kind { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Content { get; init; } = string.Empty;
    public int EstimatedTokens { get; init; }
    public string TokenLabel => $"{EstimatedTokens:N0} tokens";
}

public sealed record ChatEnvironmentCapabilities(
    string ModelName,
    bool IsRemote,
    bool AcceptsImages,
    int ReadyAttachmentCount,
    string KnowledgeDatasetName,
    bool MemoryContextEnabled,
    bool RecallContextEnabled);

public static class ChatEnvironmentContext
{
    public static string Build(ChatEnvironmentCapabilities capabilities)
    {
        var hasModel = !string.IsNullOrWhiteSpace(capabilities.ModelName);
        var modelName = !hasModel
            ? "the model selected for this conversation"
            : $"the selected model \"{capabilities.ModelName.Trim()}\"";
        var location = !hasModel
            ? "the configured runtime route"
            : capabilities.IsRemote ? "a remote provider" : "a local runtime";
        var exposed = new List<string>
        {
            "text conversation",
            "text, code, and document attachments"
        };
        if (capabilities.AcceptsImages)
            exposed.Add("image attachments");
        if (!string.IsNullOrWhiteSpace(capabilities.KnowledgeDatasetName))
            exposed.Add($"retrieval from the attached Knowledge dataset \"{capabilities.KnowledgeDatasetName.Trim()}\"");
        if (capabilities.MemoryContextEnabled)
            exposed.Add("relevant saved-memory context when retrieval finds it");
        if (capabilities.RecallContextEnabled)
            exposed.Add("relevant Recall context when retrieval finds it");

        var current = capabilities.ReadyAttachmentCount > 0
            ? $" This turn includes {capabilities.ReadyAttachmentCount} ready attachment(s)."
            : string.Empty;

        return
            "## Hermaeus Chat environment\n" +
            $"You are {modelName}, running through {location} in Hermaeus normal Chat. " +
            "Keep your intrinsic model abilities separate from features Hermaeus exposes.\n" +
            $"Available here: {string.Join("; ", exposed)}.{current}\n" +
            "Unavailable here: web access, shell commands, tool calls, and Agent workspace actions. " +
            "Do not claim an unavailable capability.";
    }
}

public sealed class ChatTraceViewModel
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public DateTime Timestamp { get; init; } = DateTime.UtcNow;
    public string ModelId { get; init; } = string.Empty;
    public string Provider { get; init; } = string.Empty;
    public string Runtime { get; init; } = string.Empty;
    public string SystemPrompt { get; init; } = string.Empty;
    public int MemoryItems { get; init; }
    public int AttachmentCount { get; init; }
    public int RagContextItems { get; init; }
    public long RagMs { get; init; }
    public string RagNote { get; init; } = string.Empty;
    public bool HasRagNote => !string.IsNullOrWhiteSpace(RagNote);
    public bool HasRagContext => RagContextItems > 0;
    public int RecallContextItems { get; init; }
    public long RecallInjectionMs { get; init; }
    public string RecallNote { get; init; } = string.Empty;
    public bool HasRecallNote => !string.IsNullOrWhiteSpace(RecallNote);
    public bool HasRecallContext => RecallContextItems > 0;
    public int EstimatedTokens { get; init; }
    public ChatTokenUsage? ProviderUsage { get; init; }
    public long FirstTokenMs { get; init; }
    public long TotalLatencyMs { get; init; }
    public string ErrorDetails { get; init; } = string.Empty;

    /// <summary>
    /// The <see cref="LlmOutputConstraint.Description"/> the send enforced, or
    /// empty when the send was unconstrained (r28 doc 01 1.6). The chat path
    /// does not constrain its own sends, so this reads "unconstrained" for an
    /// ordinary turn; it is the receipt that says so rather than leaving the
    /// question open.
    /// </summary>
    public string OutputConstraint { get; init; } = string.Empty;
    public string OutputConstraintLabel =>
        string.IsNullOrWhiteSpace(OutputConstraint) ? "unconstrained" : OutputConstraint;

    /// <summary>Pre-stream stage timing (r9 01-send-path-latency.md 1.1), e.g. "recall 240 ms, select 3 ms, ...".</summary>
    public string PreStreamBreakdown { get; init; } = string.Empty;
    public string Summary => $"{Timestamp:HH:mm:ss} {ModelId} · {TotalLatencyMs} ms · {EstimatedTokens:N0} est tokens";
    public string UsageLabel => ProviderUsage is null
        ? "provider usage unavailable"
        : $"prompt {ProviderUsage.PromptTokens:N0}, completion {ProviderUsage.CompletionTokens:N0}, total {ProviderUsage.TotalTokens:N0}";
}

public partial class CompareModelOptionViewModel : ObservableObject
{
    public CompareModelOptionViewModel(LlmModel model)
    {
        Model = model;
        IsSelected = false;
    }

    public LlmModel Model { get; }
    public string DisplayName => Model.DisplayName;
    [ObservableProperty] private bool _isSelected;
}

public sealed class ModelCompareResultViewModel
{
    public string ModelId { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string Answer { get; init; } = string.Empty;
    public long FirstTokenMs { get; init; }
    public long TotalLatencyMs { get; init; }
    public ChatTokenUsage? Usage { get; init; }
    public string Error { get; init; } = string.Empty;
    public string LatencyLabel => string.IsNullOrWhiteSpace(Error)
        ? $"first {FirstTokenMs} ms · total {TotalLatencyMs} ms"
        : $"failed after {TotalLatencyMs} ms";
    public string UsageLabel => Usage is null
        ? "usage unavailable"
        : $"prompt {Usage.PromptTokens:N0}, completion {Usage.CompletionTokens:N0}, total {Usage.TotalTokens:N0}";
    public string QualityNotes => string.IsNullOrWhiteSpace(Error)
        ? $"{Answer.Length:N0} chars · {ChatViewModel.EstimateTokens(Answer):N0} estimated answer tokens"
        : Error;
}
