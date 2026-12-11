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

public partial class ChatViewModel
{
    /// <summary>
    /// Updates the streaming assistant bubble's phase placeholder at most once
    /// per second while no visible content has arrived (r14 4.2). Exits when
    /// content arrives or the send ends; swallows cancellation/disposal.
    /// </summary>
    private static async Task RunStreamingPhaseAsync(
        MessageViewModel asst,
        Stopwatch clock,
        Func<bool> sawContent,
        CancellationToken ct)
    {
        // Field report follow-up to r19 6.4: a fixed starting word meant every
        // send showed the exact same rotation in the exact same order. Each
        // send now starts from a random point in the word list; it still
        // advances deterministically from there (elapsed/2.5s), so the same
        // 1s poll always picks the same word within one send, it just varies
        // send to send.
        var startOffset = Random.Shared.Next(ChatStreamingPhase.WhimsyWords.Count);
        try
        {
            while (!ct.IsCancellationRequested && !sawContent())
            {
                var elapsed = clock.ElapsedMilliseconds;
                // r19 6.4: rotate every 2.5s of elapsed time, deterministically
                // (not a separate timer) so the same whimsy word is picked
                // regardless of exactly when this 1s poll happens to land.
                var wordIndex = startOffset + (int)(elapsed / 2_500);
                asst.StreamingStatus = ChatStreamingPhase.Describe(elapsed, sawContent(), wordIndex);
                await Task.Delay(1_000, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        finally
        {
            if (sawContent())
                asst.StreamingStatus = string.Empty;
        }
    }

    /// <summary>
    /// True when the machine has a real GPU but the chat server offloads no
    /// layers (r14 4.5): the condition under which a slow prompt read is worth
    /// diagnosing as CPU-speed. Uses the cached hardware profile, so repeated
    /// calls are cheap; returns false when system info is unavailable.
    /// </summary>
    private async Task<bool> IsGpuPresentButCpuInferenceAsync(CancellationToken ct)
    {
        if (_systemInfo is null)
            return false;
        var chatServer = _settings.Settings.ManagedServers.FirstOrDefault(s => !s.EmbeddingsMode)
            ?? _settings.Settings.ManagedServers.FirstOrDefault();
        if (chatServer is null
            || !chatServer.TryGetGpuPlacement(out var placement, out _)
            || placement?.Kind != GpuPlacementKind.Cpu)
            return false;
        try
        {
            var profile = await _systemInfo.GetHardwareProfileAsync(ct);
            return profile.MaxGpuVramBytes > 0 || !string.IsNullOrWhiteSpace(profile.GpuName);
        }
        catch
        {
            return false;
        }
    }

    public static List<ChatMessage> TruncateHistoryToContextWindow(
        IReadOnlyList<MessageViewModel> messages,
        int contextWindow,
        int systemTokens = 0,
        int currentPromptTokens = 0,
        bool includeReasoning = false) =>
        ChatContextUsageCalculator.TruncateHistoryToContextWindow(
            messages.Select(m => new ChatMessage(m.Role, m.Content,
                ReasoningContent: includeReasoning ? m.ReasoningContent : null)).ToList(),
            contextWindow,
            systemTokens,
            currentPromptTokens);

    private bool ShouldReplayReasoning()
    {
        var server = _settings.Settings.ManagedServers.FirstOrDefault(s => !s.EmbeddingsMode);
        return ReasoningHistoryPolicy.CanReplay(
            SelectedModel?.ProviderTag ?? string.Empty,
            providerAccepts: SelectedModel?.DefaultPreserveReasoning is not null,
            templatePreserves: SelectedModel?.DefaultPreserveReasoning == true,
            preserveSetting: server?.PreserveReasoning == true,
            launchApplied: SelectedModel?.DefaultPreserveReasoning == true);
    }

    /// <summary>
    /// r21 3.3: "Open in chat" from the Dataset Manager attaches a dataset to
    /// a brand-new conversation and must persist that attachment immediately
    /// - <see cref="PersistAsync"/> itself is a no-op until the first message
    /// is sent (see its own guard below), but the attachment must survive
    /// navigating away or an app restart even before the user sends anything.
    /// </summary>
    public async Task AttachRagDatasetAndPersistAsync(RagDataset dataset)
    {
        SelectedRagDataset = dataset;

        if (string.IsNullOrEmpty(CurrentConversationId))
            CurrentConversationId = Guid.NewGuid().ToString();

        await _store.SaveAsync(new Conversation
        {
            Id = CurrentConversationId,
            Title = ConversationTitle,
            ModelId = SelectedModel?.Id ?? string.Empty,
            SystemPrompt = SystemPrompt,
            RagDatasetId = RagDatasetId,
            ProjectId = _currentProjectId,
            Messages = []
        });
        ConversationSaved?.Invoke(this, CurrentConversationId);
    }

    private async Task PersistAsync()
    {
        if (Messages.Count == 0) return;
        if (ConversationTitle == "New Conversation")
        {
            var first = Messages.FirstOrDefault(m => m.IsUser);
            if (first is not null)
                ConversationTitle = ChatConversationBuilder.AutoTitleFrom(first.Content);
        }
        if (string.IsNullOrEmpty(CurrentConversationId))
            CurrentConversationId = Guid.NewGuid().ToString();

        var existing = string.IsNullOrEmpty(CurrentConversationId)
            ? null
            : await _store.GetByIdAsync(CurrentConversationId);

        var conv = new Conversation
        {
            Id = CurrentConversationId,
            Title = ConversationTitle,
            ModelId = SelectedModel?.Id ?? string.Empty,
            SystemPrompt = SystemPrompt,
            Folder = existing?.Folder ?? string.Empty,
            Tags = existing?.Tags ?? [],
            IsPinned = existing?.IsPinned ?? false,
            IsArchived = existing?.IsArchived ?? false,
            RagDatasetId = RagDatasetId,
            ProjectId = existing?.ProjectId ?? _currentProjectId,
            RecallExcluded = existing?.RecallExcluded ?? false,
            CreatedAt = existing?.CreatedAt ?? DateTime.UtcNow,
            // r25 doc 01: every branch persists. A branch you navigated away from
            // is still your words, so it stays searchable and stays in Recall.
            ActiveLeafId = _activeLeafId,
            Messages = Messages.Where(m => !m.IsStreaming).Select(m => new Message
            {
                Id = m.Id, ConversationId = CurrentConversationId,
                ParentId = m.ParentId,
                CreatedAt = m.CreatedAt,
                Role = m.Role,
                Content = m.Content,
                ReasoningContent = m.ReasoningContent,
                OriginalContent = m.OriginalContent,
                IsError = m.IsError,
                ModelId = m.ModelId,
                DurationMs = m.DurationMs,
                WasTruncated = m.WasTruncated,
                AttachedFilePaths = m.AttachedFilePaths
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList()
            }).ToList()
        };
        await _store.SaveAsync(conv);
        ConversationSaved?.Invoke(this, CurrentConversationId);
        // r24 doc 02 2.2/06: never on the send path - fire and forget, off the
        // caller's await chain, so a slow embedding endpoint cannot slow a send.
        if (_recallIndexing is not null)
            _ = Task.Run(() => RunRecallIndexingAsync(conv));
        await RefreshMemoryStatusAsync();
    }

    private async Task RunRecallIndexingAsync(Conversation conversation)
    {
        try
        {
            await _recallIndexing!.IndexConversationAsync(conversation);
        }
        catch (OperationCanceledException)
        {
            // This background operation has no caller waiting on it. Cancellation
            // is expected during shutdown and is deliberately observed here.
        }
        catch (Exception ex)
        {
            _runtimeLogs.Add(new RuntimeLogEntry(
                DateTime.UtcNow,
                RuntimeLogLevel.Warning,
                RuntimeLogCategory.Service,
                $"Chat recall indexing deferred: {ex.GetType().Name}: {ex.Message}"));
        }
    }

    private async Task RunConversationMemoryAsync(string conversationId)
    {
        try
        {
            await _conversationMemory.RunAutoSummaryAsync(conversationId);
            await RefreshMemoryStatusAsync();
        }
        catch (Exception ex)
        {
            _runtimeLogs.Add(new RuntimeLogEntry(
                DateTime.UtcNow,
                RuntimeLogLevel.Warning,
                RuntimeLogCategory.Service,
                $"Chat auto-summary failed: {ex.Message}"));
        }
    }

    private async Task RefreshMemoryStatusAsync()
    {
        string status;
        if (!_settings.Settings.Memory.Enabled)
        {
            status = "Memory off";
        }
        else
        {
            try
            {
                var recent = await _memoryStore.GetRecentAsync(200);
                if (string.IsNullOrWhiteSpace(CurrentConversationId))
                {
                    status = $"Memory on · {recent.Count} recent";
                }
                else
                {
                    var inConversation = recent.Count(m => string.Equals(m.SourceConversationId, CurrentConversationId, StringComparison.Ordinal));
                    status = $"Memory on · {inConversation} in this chat · {recent.Count} recent";
                }
            }
            catch
            {
                status = "Memory on";
            }
        }

        RunOnUi(() => MemoryStatus = status);
    }

    partial void OnInputTextChanged(string value)
    {
        SendCommand.NotifyCanExecuteChanged();
        ScheduleContextUsageRefresh();
    }
    partial void OnSelectedModelChanged(LlmModel? value)
    {
        // r12 03-runtime-vm-correctness.md 3.3: only a genuine model switch
        // applies profile defaults; a same-id refresh (LoadModelsAsync
        // re-matching against fresh instances) must leave user-tuned
        // sampling params alone. On a genuine switch, every non-profiled
        // param resets to the settings default instead of keeping the
        // previous model's value, so tuning does not leak across models.
        if (!_refreshingModelSelection)
        {
            ApplyModelProfileDefaults(value);
            ScheduleContextUsageRefresh();
        }
        SendCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(HasSelectedModel));
        OnPropertyChanged(nameof(IsSelectedModelRemote));
        OnPropertyChanged(nameof(SelectedModelLocalityLabel));
    }

    /// <summary>The default-application fallback chain (per-model profile override, else the
    /// global Settings > LLM value): shared by a genuine model switch (OnSelectedModelChanged)
    /// and the sampling flyout's "Reset to model defaults" button so there is exactly one copy
    /// of this logic (r13 04-chat-sampling.md 4.1).</summary>
    private void ApplyModelProfileDefaults(LlmModel? value)
    {
        var defaults = _settings.Settings.Llm;
        Temperature = value?.DefaultTemperature ?? defaults.Temperature;
        MaxTokens = value?.DefaultMaxTokens is { } max && max > 0 ? max : defaults.MaxTokens;
        TopP = value?.DefaultTopP ?? defaults.TopP;
        TopK = value?.DefaultTopK ?? defaults.TopK;
        MinP = value?.DefaultMinP ?? defaults.MinP;
        RepeatPenalty = value?.DefaultRepeatPenalty ?? defaults.RepeatPenalty;
        FrequencyPenalty = value?.DefaultFrequencyPenalty ?? defaults.FrequencyPenalty;
        PresencePenalty = value?.DefaultPresencePenalty ?? defaults.PresencePenalty;
    }

    /// <summary>Re-applies model-profile/global sampling defaults exactly like a genuine model
    /// switch does, without touching ISettingsService.Settings (these are VM-local values, per
    /// the r12 1.x boundary - see the flyout's "Applies to this conversation only" note).</summary>
    [RelayCommand]
    private void ResetSamplingToModelDefaults() => ApplyModelProfileDefaults(SelectedModel);

    partial void OnIsGeneratingChanged(bool value)       => SendCommand.NotifyCanExecuteChanged();

    private void ScheduleContextUsageRefresh()
    {
        _contextUsageCts?.Cancel();
        _contextUsageCts?.Dispose();
        _contextUsageCts = new CancellationTokenSource();
        var token = _contextUsageCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(150, token);
                if (!token.IsCancellationRequested)
                    RunOnUi(() =>
                    {
                        if (!token.IsCancellationRequested)
                            RefreshEstimatedContextUsage();
                    });
            }
            catch (OperationCanceledException) { }
        }, token);
    }

    private sealed record ChatContextSnapshot(
        string PromptText,
        int EstimatedTokens,
        IReadOnlyList<ChatContextPartViewModel> Parts,
        int HistoryTokens);
}
