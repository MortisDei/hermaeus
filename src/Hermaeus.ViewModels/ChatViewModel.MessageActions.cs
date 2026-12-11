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
    /// r12 03-runtime-vm-correctness.md 3.9: recomputes the "N files ready"
    /// label from the current attachment list instead of leaving whatever
    /// text was set by the last add/remove, which went stale (e.g. "2 files
    /// ready, 1 skipped" after removing the skipped one).
    /// </summary>
    private void RefreshAttachmentStatus()
    {
        if (ContextAttachments.Count == 0)
        {
            AttachmentStatus = string.Empty;
            return;
        }

        var ready = ContextAttachments.Count(a => a.IsReady);
        var skipped = ContextAttachments.Count - ready;
        AttachmentStatus = skipped == 0
            ? $"{ready} file(s) ready for direct chat context."
            : $"{ready} file(s) ready, {skipped} skipped.";
    }

    [RelayCommand]
    private void ClearContextAttachments()
    {
        ContextAttachments.Clear();
        AttachmentStatus = string.Empty;
    }

    [RelayCommand]
    private async Task CopyMessage(MessageViewModel? msg)
    {
        if (msg is not null)
            await CopyTextAsync(msg.Content, "Message");
    }

    [RelayCommand]
    private async Task CopyReasoning(MessageViewModel? msg)
    {
        if (msg is not null && !string.IsNullOrWhiteSpace(msg.ReasoningContent))
            await CopyTextAsync(msg.ReasoningContent, "Reasoning");
    }

    private async Task CopyTextAsync(string text, string label)
    {
        if (RequestCopyToClipboard is null)
            return;

        var copied = false;
        try { copied = await RequestCopyToClipboard(text); }
        catch { }
        _toasts.Show(copied ? $"{label} copied" : $"Could not copy {label.ToLowerInvariant()}",
            copied ? $"{label} text copied to the clipboard." : "The clipboard was unavailable.",
            copied ? ToastKind.Success : ToastKind.Warning, 3000);
    }

    [RelayCommand]
    private void OpenMemoryInMemories(SourceReference? source)
    {
        if (source is not null) RequestNavigateToMemory?.Invoke(source.Title);
    }

    [RelayCommand]
    private async Task SpeakMessageAsync(MessageViewModel? msg)
    {
        if (msg is null) return;

        var text = msg.Content;
        if (string.IsNullOrWhiteSpace(text))
            text = msg.OriginalContent;

        if (string.IsNullOrWhiteSpace(text))
        {
            _toasts.Show("Nothing to read aloud", "This message does not contain any text for playback.", ToastKind.Info, 5000);
            return;
        }

        var sanitized = ChatSpeechSanitizer.Sanitize(text);
        if (_voice is not null)
        {
            _voice.StopChannel(VoiceChannel.Chat);
            await _voice.EnqueueAsync(new VoiceUtterance(sanitized, VoiceChannel.Chat, VoicePriority.Normal));
            return;
        }

        _ttsCts?.Cancel();
        _ttsCts?.Dispose();
        _ttsCts = new CancellationTokenSource();

        try
        {
            await _tts.SpeakAsync(sanitized, _ttsCts.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            // Avoid inserting internal TTS errors into chat history; surface via toast and runtime logs instead
            _toasts.Show("TTS error", ex.Message, ToastKind.Error, 7000);
        }
    }

    /// <summary>
    /// r25 doc 01 1.3: regenerating produces a SIBLING of the current answer and
    /// moves the active leaf to it. Nothing is deleted.
    ///
    /// Before r25 this removed the assistant message and the user message, put
    /// the text back in the input box and re-sent: the previous answer was gone,
    /// including from disk on the next save. That is data loss on a button that
    /// reads as "try again", and it is not preserved behind a setting, because a
    /// preference whose off position destroys data is not a preference.
    /// </summary>
    [RelayCommand]
    private async Task RegenerateAsync()
    {
        if (IsGenerating) return;

        var path = ActivePath;
        var lastAsst = path.LastOrDefault(m => m.IsAssistant);
        var userMessage = lastAsst is not null
            ? Messages.FirstOrDefault(m => string.Equals(m.Id, lastAsst.ParentId, StringComparison.Ordinal))
            : path.LastOrDefault(m => m.IsUser);
        if (userMessage is null || !userMessage.IsUser) return;

        // Recover from structured fields rather than parsing the display-only
        // attachment summary, exactly as the pre-r25 path did.
        var userText = userMessage.OriginalContent ?? userMessage.Content ?? string.Empty;
        var paths = userMessage.AttachedFilePaths.ToList();

        _reuseUserMessage = userMessage;
        await ResendFromAsync(userMessage.ParentId, userText, paths);
    }

    /// <summary>
    /// r25 doc 01 1.4: send <paramref name="text"/> as a new child of
    /// <paramref name="parentId"/>, which makes it a sibling of whatever is
    /// already there. Shared by regenerate and edit-and-resend.
    ///
    /// Deliberately does not touch <see cref="InputText"/>: a half-typed next
    /// message survives a regenerate, which it did not before r25.
    /// </summary>
    private async Task ResendFromAsync(string parentId, string text, IReadOnlyList<string> attachmentPaths)
    {
        var savedInput = InputText;
        var savedAttachments = ContextAttachments.ToList();
        ClearContextAttachments();

        InputText = text;
        if (attachmentPaths.Count > 0)
        {
            try
            {
                await AddContextFilesAsync(attachmentPaths.ToList());
            }
            catch { }
        }

        _pendingParentIdOverride = parentId;
        await SendAsync();

        // SendAsync clears the input box as part of a normal send; put back what
        // the user had actually been typing.
        InputText = savedInput;
        foreach (var attachment in savedAttachments)
            ContextAttachments.Add(attachment);
        OnPropertyChanged(nameof(HasContextAttachments));
    }

    /// <summary>r25 doc 01 1.4: only user messages are editable. Editing an assistant
    /// message would mean the transcript no longer records what the model said.</summary>
    [RelayCommand]
    private void BeginEditMessage(MessageViewModel? message)
    {
        if (message is null || !message.IsUser || IsGenerating) return;
        foreach (var other in Messages)
            other.IsEditing = false;
        message.EditText = message.OriginalContent ?? message.Content ?? string.Empty;
        message.IsEditing = true;
    }

    [RelayCommand]
    private void CancelEditMessage(MessageViewModel? message)
    {
        if (message is null) return;
        message.IsEditing = false;
        message.EditText = string.Empty;
    }

    /// <summary>
    /// Sends the edited text as a sibling of the original. The original user
    /// message and its whole subtree are untouched and reachable through the
    /// branch switcher.
    /// </summary>
    [RelayCommand]
    private async Task SubmitEditMessageAsync(MessageViewModel? message)
    {
        if (message is null || !message.IsUser || IsGenerating) return;

        var edited = (message.EditText ?? string.Empty).Trim();
        message.IsEditing = false;
        message.EditText = string.Empty;
        if (edited.Length == 0) return;

        await ResendFromAsync(message.ParentId, edited, message.AttachedFilePaths.ToList());
    }

    /// <summary>r25 doc 01 1.5: move the active leaf into the previous or next sibling's
    /// subtree, landing on the newest leaf beneath it.</summary>
    [RelayCommand]
    private void PreviousBranch(MessageViewModel? message) => SwitchBranch(message, -1);

    [RelayCommand]
    private void NextBranch(MessageViewModel? message) => SwitchBranch(message, +1);

    private void SwitchBranch(MessageViewModel? message, int delta)
    {
        if (message is null || IsGenerating) return;

        var all = Messages.ToList();
        var siblings = ConversationTree.SiblingsOf(all, message);
        if (siblings.Count < 2) return;

        var current = siblings.ToList().FindIndex(s => string.Equals(s.Id, message.Id, StringComparison.Ordinal));
        if (current < 0) return;

        var next = current + delta;
        if (next < 0 || next >= siblings.Count) return;

        _activeLeafId = ConversationTree.NewestLeafUnder(all, siblings[next]);
        _revealedEarlierMessageCount = 0;
        RefreshVisibleMessageWindow();
        _ = PersistAsync();
    }

    /// <summary>
    /// r25 doc 01 1.5: removes the subtree rooted at this message. The one
    /// deliberately destructive branch operation, so it is confirmed by the
    /// caller and refuses to remove the last remaining path.
    /// </summary>
    public int CountBranchDeletion(MessageViewModel message) =>
        ConversationTree.Subtree(Messages.ToList(), message.Id).Count;

    [RelayCommand]
    private async Task DeleteBranchAsync(MessageViewModel? message)
    {
        if (message is null || IsGenerating) return;

        var all = Messages.ToList();
        var siblings = ConversationTree.SiblingsOf(all, message);
        if (siblings.Count < 2)
        {
            // Deleting the last branch is deleting the conversation, and there is
            // already a way to do that.
            _toasts.Show("Nothing to delete", "This is the only version of this message.", ToastKind.Info);
            return;
        }

        var doomed = ConversationTree.Subtree(all, message.Id).Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        var survivor = siblings.First(s => !string.Equals(s.Id, message.Id, StringComparison.Ordinal));

        foreach (var victim in Messages.Where(m => doomed.Contains(m.Id)).ToList())
            Messages.Remove(victim);

        _activeLeafId = ConversationTree.NewestLeafUnder(Messages, survivor);
        _revealedEarlierMessageCount = 0;
        RefreshVisibleMessageWindow();
        await PersistAsync();
    }

    /// <summary>
    /// Removes a message and re-anchors the active leaf on its parent, so an
    /// empty assistant bubble that failed or was cancelled does not leave the
    /// pointer dangling at a message that no longer exists.
    /// </summary>
    private void RemoveAndReanchor(MessageViewModel message)
    {
        var parentId = message.ParentId;
        Messages.Remove(message);
        if (string.Equals(_activeLeafId, message.Id, StringComparison.Ordinal))
            _activeLeafId = parentId;
    }

    /// <summary>
    /// r19 1.2: a response that hit the token cap offers this instead of
    /// requiring the user to notice and retype it. Rides the normal send
    /// path, so history/persistence/memory behave exactly as any other turn.
    /// </summary>
    [RelayCommand]
    private async Task ContinueTruncatedAsync()
    {
        if (IsGenerating) return;
        InputText = "Continue exactly where you left off.";
        await SendAsync();
    }

    [RelayCommand]
    private void ClearChat()
    {
        if (IsGenerating) return;
        _activeLeafId = string.Empty;
        Messages.Clear();
        CurrentConversationId = string.Empty;
        ConversationTitle = "New Conversation";
        SystemPrompt = _settings.Settings.Llm.DefaultSystemPrompt;
    }

    [RelayCommand]
    private void ToggleSystemPrompt()
    {
        ShowSystemPrompt = !ShowSystemPrompt;
        if (ShowSystemPrompt)
        {
            ShowContextInspector = false;
            ShowChatTraces = false;
            ShowCompareModels = false;
        }
    }

    [RelayCommand]
    private async Task ToggleContextInspectorAsync()
    {
        ShowContextInspector = !ShowContextInspector;
        if (ShowContextInspector)
        {
            ShowChatTraces = false;
            ShowCompareModels = false;
            ShowSystemPrompt = false;
        }
        if (ShowContextInspector)
        {
            RefreshContextInspector();
            await RefreshContextInspectorRagPartAsync();
        }
    }

    [RelayCommand]
    private void ToggleChatTraces()
    {
        ShowChatTraces = !ShowChatTraces;
        if (ShowChatTraces)
        {
            ShowContextInspector = false;
            ShowCompareModels = false;
            ShowSystemPrompt = false;
        }
    }

    [RelayCommand]
    private void ToggleCompareModels()
    {
        ShowCompareModels = !ShowCompareModels;
        if (ShowCompareModels)
        {
            ShowContextInspector = false;
            ShowChatTraces = false;
            ShowSystemPrompt = false;
        }
    }

    [RelayCommand]
    private async Task CompareSelectedModelsAsync()
    {
        var text = InputText.Trim();
        var attachments = ContextAttachments.ToList();
        if ((string.IsNullOrWhiteSpace(text) && !attachments.Any(a => a.IsReady)) || IsGenerating || IsComparingModels)
            return;

        var targets = ModelCompareOrchestrator.ResolveTargets(CompareModels, SelectedModel);
        if (targets.Count == 0)
            return;

        var snapshot = BuildContextSnapshot(text, attachments);
        var history = BuildHistory(snapshot.PromptText);
        var caseId = Guid.NewGuid().ToString("n");

        CompareResults.Clear();
        IsComparingModels = true;
        CompareStatus = $"Comparing {targets.Count} model(s)...";
        try
        {
            var runs = await _evalEngine.RunQuickCompareAsync(
                caseId,
                history,
                targets,
                BuildChatOptions());

            foreach (var run in runs)
                CompareResults.Add(ModelCompareOrchestrator.ToResult(run));

            CompareStatus = $"Compared {CompareResults.Count} model(s).";
        }
        finally
        {
            IsComparingModels = false;
        }
    }

    private bool CanSend() =>
        !IsGenerating
        // r27 01 1.4: sending while a server is warming is allowed, because the
        // send holds the message rather than dropping it.
        && (SelectedModel is not null || CanHoldMessage)
        && (!string.IsNullOrWhiteSpace(InputText) || ContextAttachments.Any(a => a.IsReady));

    private LlmChatOptions BuildChatOptions(string memoryContext = "", string ragContext = "") => new()
    {
        SystemPrompt = ComposeSystemPrompt(memoryContext, ragContext),
        Temperature = Temperature,
        MaxTokens = MaxTokens > 0 ? MaxTokens : null,
        TopP = TopP,
        TopK = TopK,
        MinP = MinP,
        RepeatPenalty = RepeatPenalty,
        FrequencyPenalty = FrequencyPenalty,
        PresencePenalty = PresencePenalty,
        IncludeReasoningHistory = ShouldReplayReasoning(),
        UseDeepseekReasoningFormat = string.Equals(SelectedModel?.ProviderTag, "llama.cpp", StringComparison.OrdinalIgnoreCase)
    };

    private string? ComposeSystemPrompt(string memoryContext, string ragContext = "")
    {
        var combined = BuildEnvironmentContext() + "\n\n" + SystemPrompt + memoryContext + ragContext;
        return string.IsNullOrWhiteSpace(combined) ? null : combined;
    }

    private string BuildEnvironmentContext()
    {
        var datasetName = !string.IsNullOrWhiteSpace(RagDatasetId) && SelectedRagDataset is { Id.Length: > 0 }
            ? SelectedRagDataset.Name
            : string.Empty;
        return ChatEnvironmentContext.Build(new ChatEnvironmentCapabilities(
            SelectedModel?.DisplayName ?? string.Empty,
            IsSelectedModelRemote,
            CurrentModelHasConfirmedVisionCapability(),
            ContextAttachments.Count(attachment => attachment.IsReady),
            datasetName,
            _settings.Settings.Memory.Enabled && _memoryInjection is not null,
            _settings.Settings.Memory.RecallInjectionEnabled && _recallSearch is not null));
    }

    private async Task<ProjectStateContext> BuildProjectStateInjectionAsync(CancellationToken ct)
    {
        if (_projectState is null || string.IsNullOrWhiteSpace(_currentProjectId))
            return ProjectStateContext.Empty;
        try
        {
            var state = await _projectState.GetStateAsync(_currentProjectId, ct);
            var context = ProjectStateContextBuilder.Build(state);
            return string.IsNullOrEmpty(context.Text)
                ? context
                : context with { Text = $"\n\n{context.Text}" };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _runtimeLogs.Add(new RuntimeLogEntry(DateTime.UtcNow, RuntimeLogLevel.Warning,
                RuntimeLogCategory.Service, $"Project State context unavailable: {ex.Message}"));
            return ProjectStateContext.Empty;
        }
    }

    private bool CurrentModelHasConfirmedVisionCapability()
    {
        // OpenAI-compatible transports accept image_url parts, but the model
        // record does not currently prove that a particular remote model can
        // interpret them. Only a configured local projector is affirmative
        // capability evidence suitable for the environment prompt.
        if (string.Equals(SelectedModel?.ProviderTag, "openai", StringComparison.OrdinalIgnoreCase))
            return false;
        return CurrentModelAcceptsVisionAttachments();
    }
}
