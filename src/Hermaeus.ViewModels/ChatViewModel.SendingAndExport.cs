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
    /// r21 3.2: resolves the current conversation's attached dataset id
    /// against the store for an authoritative name/existence check,
    /// independent of whether the picker flyout has ever been opened. Never
    /// writes back to <see cref="RagDatasetId"/> - a resolve failure must
    /// show "Knowledge: missing", not silently clear the stored id.
    /// </summary>
    private async Task ResolveSelectedRagDatasetAsync()
    {
        if (_rag is null || string.IsNullOrWhiteSpace(RagDatasetId))
        {
            SetSelectedRagDatasetWithoutWriting(NoneRagDataset);
            return;
        }

        RagDataset? resolved = null;
        try
        {
            resolved = await _rag.GetDatasetAsync(RagDatasetId);
        }
        catch (Exception ex)
        {
            _runtimeLogs.Add(new RuntimeLogEntry(DateTime.UtcNow, RuntimeLogLevel.Warning, RuntimeLogCategory.Rag,
                $"Resolving the attached Knowledge dataset failed: {ex.Message}"));
        }
        SetSelectedRagDatasetWithoutWriting(resolved);
    }

    private void SetSelectedRagDatasetWithoutWriting(RagDataset? dataset)
    {
        _suppressRagDatasetWrite = true;
        SelectedRagDataset = dataset;
        _suppressRagDatasetWrite = false;
    }

    partial void OnRagDatasetIdChanged(string value)
    {
        OnPropertyChanged(nameof(RagDatasetButtonLabel));
        OnPropertyChanged(nameof(HasMissingRagDataset));
    }

    partial void OnSelectedRagDatasetChanged(RagDataset? value)
    {
        OnPropertyChanged(nameof(RagDatasetButtonLabel));
        OnPropertyChanged(nameof(HasMissingRagDataset));
        if (_suppressRagDatasetWrite)
            return;

        // r21 1.2: matches how ModelId/SystemPrompt changes persist today -
        // they land in the Conversation object PersistAsync builds on the
        // next save, not an immediate write-through.
        RagDatasetId = value is null || value.Id.Length == 0 ? string.Empty : value.Id;
    }

    [RelayCommand(CanExecute = nameof(CanSend))]
    private async Task SendAsync()
    {
        var text = InputText.Trim();
        var attachments = ContextAttachments.ToList();
        if (string.IsNullOrEmpty(text) && !attachments.Any(a => a.IsReady)) return;

        // r27 01 1.4: SelectedModel is null at launch because a server is still
        // loading a model. This used to return silently, so a question the user
        // typed and pressed send on simply vanished. Hold it, show it as held,
        // and release it when a model lists. Every other reason for a null model
        // (nothing configured, no server, a broken runtime) still returns: those
        // are not warming and holding against them would wait forever.
        if (SelectedModel is null)
        {
            TryHoldMessage(text);
            return;
        }

        var snapshot = BuildContextSnapshot(text, attachments);
        var promptText = snapshot.PromptText;
        var displayText = ChatContextAttachment.BuildDisplayMessage(text, attachments);
        UpdateContextUsage(new ChatTokenUsage(snapshot.EstimatedTokens, 0, snapshot.EstimatedTokens), "Estimated");

        // r25 doc 01: a plain send extends the active path, so the new user
        // message hangs off whichever leaf is currently being shown. Regenerate
        // instead reuses the question that is already there and only branches
        // the answer, so a regenerate does not duplicate the question.
        MessageViewModel userMessage;
        if (_reuseUserMessage is not null)
        {
            userMessage = _reuseUserMessage;
            _reuseUserMessage = null;
        }
        else
        {
            userMessage = new MessageViewModel
            {
                Role = "user",
                Content = displayText,
                OriginalContent = text,
                ParentId = _pendingParentIdOverride ?? CurrentLeafId()
            };
            // Store attachment paths for regeneration; only include ready attachments
            foreach (var attachment in attachments.Where(a => a.IsReady))
                userMessage.AttachedFilePaths.Add(attachment.FullPath);
            // The leaf moves BEFORE the add, because the add is what triggers the
            // window and branch-state refresh; moving it after would leave the
            // switcher showing the previous path's sibling counts.
            _activeLeafId = userMessage.Id;
            Messages.Add(userMessage);
        }
        _pendingParentIdOverride = null;
        _activeLeafId = userMessage.Id;

        InputText = string.Empty;
        ClearContextAttachments();

        var selectedModelId = SelectedModel.Id;
        var operationId = OperationCorrelation.NewId();
        _runtimeLogs.Add(new RuntimeLogEntry(
            DateTime.UtcNow,
            RuntimeLogLevel.Info,
            RuntimeLogCategory.Service,
            $"Chat turn started; model={selectedModelId}, provider={SelectedModel.ProviderTag}.",
            operationId));
        var asst = new MessageViewModel
        {
            Role = "assistant",
            Content = "",
            IsStreaming = true,
            ModelId = selectedModelId,
            ParentId = userMessage.Id
        };
        _activeLeafId = asst.Id;
        Messages.Add(asst);
        ScrollToBottom?.Invoke(this, EventArgs.Empty);

        IsGenerating = true;
        _cts = new CancellationTokenSource();
        var accumulator = new ChatStreamAccumulator();
        var traceError = string.Empty;
        var autoSpeak = _voice is not null && _settings.Settings.Tts.AutoSpeakChatReplies;
        var streamingSpeech = autoSpeak && _settings.Settings.Tts.StreamingChatSpeech;
        var chunker = streamingSpeech ? new SentenceChunker() : null;
        try
        {
            // r27 02-retrieval-that-scales.md 2.6: the four injections are
            // independent, and r21 1.3's reason for keeping them sequential (a
            // legible trace breakdown) survives concurrency untouched, because
            // each already carries its own stopwatch and each timer still
            // measures only its own task. The pre-stream wait becomes the
            // slowest of the four rather than their sum.
            var preparationClock = Stopwatch.StartNew();
            var memoryTask = BuildMemoryInjectionAsync(text, _cts.Token);
            var ragTask = BuildRagInjectionAsync(text, _cts.Token, operationId);
            var recallTask = BuildRecallInjectionAsync(text, _cts.Token);
            var projectStateTask = BuildProjectStateInjectionAsync(_cts.Token);

            // Let all three settle before observing any of them: one throwing
            // must not leave the other two unobserved or cancelled. The awaits
            // below then surface a failure in exactly the order it surfaced when
            // this was a sequence.
            try { await Task.WhenAll(memoryTask, ragTask, recallTask, projectStateTask); }
            catch { /* observed individually below, in the original order */ }

            var (memoryContext, memorySources, injectedMemoryIds, recallMs, selectMs, lessonMs) = await memoryTask;
            var (ragContext, ragSources, ragMs, ragContextItems, ragNote) = await ragTask;
            var (recallContext, recallSources, recallInjectionMs, recallItems, recallNote) = await recallTask;
            var projectStateContext = await projectStateTask;

            // The order sources appear in is memory, then RAG, then recall,
            // regardless of which finished first. Concurrency is an
            // implementation detail; the user sees a stable ordering.
            foreach (var source in memorySources)
                asst.Sources.Add(source);
            foreach (var source in ragSources)
                asst.Sources.Add(source);
            foreach (var source in recallSources)
                asst.Sources.Add(source);
            foreach (var source in projectStateContext.Sources)
                asst.Sources.Add(source);
            var ragAndRecallContext = ragContext + recallContext + projectStateContext.Text;

            var promptBuildSw = Stopwatch.StartNew();
            var composedSystemPrompt = ComposeSystemPrompt(memoryContext, ragAndRecallContext) ?? string.Empty;
            var systemPromptTokens = EstimateTokens(composedSystemPrompt);
            var history = TruncateHistoryToContextWindow(
                // r25 doc 01 1.6: the prompt is the conversation the user is
                // actually having, not every branch they ever abandoned.
                ActivePath.Where(m => !m.IsStreaming).ToList(),
                ResolveContextWindowLimit(),
                systemPromptTokens,
                Math.Max(0, snapshot.EstimatedTokens - snapshot.HistoryTokens - systemPromptTokens),
                ShouldReplayReasoning());
            if (history.Count > 0 && history[^1].Role == "user")
            {
                var images = attachments.Where(a => a.IsReady && a.IsImage)
                    .Select(a => new ChatMessageImage(a.FileName, a.ImageDataUri))
                    .ToList();
                history[^1] = history[^1] with
                {
                    Content = promptText,
                    Images = images.Count > 0 ? images : null
                };
            }
            var promptBuildMs = promptBuildSw.ElapsedMilliseconds;

            // r14 4.2: drive a lightweight "reading prompt / thinking" placeholder
            // from elapsed time while no visible content exists yet, so a long
            // prompt eval no longer renders as a frozen empty bubble.
            var sendClock = Stopwatch.StartNew();
            var sawContent = 0;
            using var phaseCts = new CancellationTokenSource();
            var phaseLoop = RunStreamingPhaseAsync(asst, sendClock,
                () => Volatile.Read(ref sawContent) == 1,
                phaseCts.Token);

            var sendOptions = BuildChatOptions(memoryContext, ragAndRecallContext);
            var preparationMs = preparationClock.ElapsedMilliseconds;
            var result = await ChatSendOrchestrator.StreamAsync(
                _llm, selectedModelId, history,
                sendOptions,
                onToken: token =>
                {
                    if (Interlocked.Exchange(ref sawContent, 1) == 0)
                        asst.StreamingStatus = string.Empty;

                    if (accumulator.TryAppend(token, force: false, out var flushed))
                    {
                        asst.Content += flushed;
                    }

                    if (chunker is not null)
                        foreach (var chunk in chunker.Append(token))
                            SpeakStreamingChunk(chunk);
                },
                onUsage: usage => UpdateContextUsage(usage, "Reported by provider"),
                _cts.Token,
                onReasoning: reasoning =>
                {
                    asst.ReasoningContent += reasoning;
                    asst.IsReasoningStreaming = true;
                });

            phaseCts.Cancel();
            try { await phaseLoop; } catch (OperationCanceledException) { }
            asst.StreamingStatus = string.Empty;

            if (accumulator.TryAppend(string.Empty, force: true, out var remainder))
            {
                asst.Content += remainder;
            }

            var providerTag = SelectedModel.ProviderTag;
            var timing = new ChatSendTiming(recallMs, selectMs, lessonMs, promptBuildMs, result.FirstTokenMs, result.TotalLatencyMs,
                result.ServerTimings, result.FirstEventMs, ragMs, recallInjectionMs,
                result.ReasoningEventCount, result.ReasoningCharacterCount, providerTag, operationId, preparationMs);
            _runtimeLogs.Add(new RuntimeLogEntry(
                DateTime.UtcNow,
                RuntimeLogLevel.Info,
                RuntimeLogCategory.Service,
                $"Chat turn completed; {timing.Format()}.",
                operationId));
            Telemetry?.RecordRequest(selectedModelId, providerTag, result.ServerTimings, result.Usage, result.FirstTokenMs, result.TotalLatencyMs);
            asst.DurationMs = result.TotalLatencyMs;
            PerformanceLog = result.Cancelled
                ? $"cancelled after {result.TotalLatencyMs} ms"
                : $"{timing.Format()} · render batches {accumulator.RenderBatches}";
            asst.IsStreaming = false;
            asst.IsReasoningStreaming = false;

            if (!result.Cancelled && timing.IsSlow)
            {
                var hint = ChatSendTiming.SlowSendBottleneckHint(
                    timing.PromptTokensPerSecond,
                    await IsGpuPresentButCpuInferenceAsync(_cts.Token));
                var warning = $"Slow chat send ({timing.PreFirstTokenMs} ms before first content): {timing.Format()}";
                if (hint is not null)
                    warning += $" - {hint}";
                _runtimeLogs.Add(new RuntimeLogEntry(DateTime.UtcNow, RuntimeLogLevel.Warning, RuntimeLogCategory.Service, warning, operationId));
            }

            if (result.Cancelled)
            {
                if (string.IsNullOrWhiteSpace(asst.Content) && string.IsNullOrWhiteSpace(asst.ReasoningContent))
                {
                    RemoveAndReanchor(asst);
                }
                else
                {
                    asst.IsError = true;
                    asst.Content = $"{asst.Content.TrimEnd()}\n\n[Generation stopped before completion.]";
                    await PersistAsync();
                }
            }
            else if (result.Error is not null)
            {
                traceError = result.Error;
                asst.Content = $"Error: {result.Error}";
                asst.IsError = true;
            }
            else
            {
                asst.WasTruncated = result.FinishReason == "length";
                if (asst.WasTruncated && MaxTokens > 0)
                    asst.TruncatedAtTokens = MaxTokens;

                // Always runs when memory is enabled, not just when memories
                // were injected (r16 02-memory-integrity.md 2.2): a model can
                // save a NEW [MEMORY: ...] fact on a turn with zero recall
                // hits, and marker syntax must never reach the persisted
                // transcript regardless of what ran this turn.
                if (_settings.Settings.Memory.Enabled)
                {
                    try
                    {
                        asst.Content = await _conversationMemory.ApplyMemoryMarkersAsync(
                            asst.Content, injectedMemoryIds, CurrentConversationId, ct: _cts.Token);
                        await RefreshMemoryStatusAsync();
                    }
                    catch (Exception ex)
                    {
                        _runtimeLogs.Add(new RuntimeLogEntry(DateTime.UtcNow, RuntimeLogLevel.Warning, RuntimeLogCategory.Service,
                            $"Applying memory markers failed: {ex.Message}"));
                    }
                }

                if (result.Usage is null)
                    RefreshEstimatedContextUsage();
                await PersistAsync();
                _ = Task.Run(() => RunConversationMemoryAsync(CurrentConversationId));

                if (chunker is not null)
                    SpeakStreamingChunk(chunker.Flush());
                else if (autoSpeak)
                    SpeakStreamingChunk(asst.Content);
            }

            AddChatTrace(snapshot, selectedModelId, result.Usage, result.FirstTokenMs, result.TotalLatencyMs, traceError, timing.Format(), ragContextItems, ragMs, ragNote, recallItems, recallInjectionMs, recallNote, sendOptions.OutputConstraint);
        }
        catch (Exception ex)
        {
            // r12 02-async-and-threading.md 2.2: any throw after streaming
            // started (a locked conversation DB on PersistAsync, an
            // unexpected re-throw from memory-marker handling) used to leave
            // the assistant bubble stuck at IsStreaming=true forever with no
            // error surfaced anywhere; the exception disappeared into the
            // AsyncRelayCommand.
            asst.IsStreaming = false;
            asst.StreamingStatus = string.Empty;
            if (string.IsNullOrWhiteSpace(asst.Content))
            {
                RemoveAndReanchor(asst);
            }
            else
            {
                asst.IsError = true;
                asst.Content = $"{asst.Content.TrimEnd()}\n\n[Error: {ex.Message}]";
            }
            _runtimeLogs.Add(new RuntimeLogEntry(DateTime.UtcNow, RuntimeLogLevel.Error, RuntimeLogCategory.Service,
                $"Chat send failed: {ex.Message}", operationId));
            _toasts.Show("Send failed", ex.Message, ToastKind.Error, 7000);
        }
        finally
        {
            IsGenerating = false; _cts?.Dispose(); _cts = null;
        }
    }

    private void SpeakStreamingChunk(string? chunk)
    {
        if (_voice is null || string.IsNullOrWhiteSpace(chunk))
            return;
        var sanitized = ChatSpeechSanitizer.Sanitize(chunk);
        if (string.IsNullOrWhiteSpace(sanitized))
            return;
        _ = _voice.EnqueueAsync(new VoiceUtterance(sanitized, VoiceChannel.Chat, VoicePriority.Normal));
    }

    [RelayCommand]
    private void Stop()
    {
        _cts?.Cancel();
        _voice?.StopChannel(VoiceChannel.Chat);
    }

    /// <summary>r19 4.4: stops voice playback only, without cancelling generation - the
    /// speak/stop icon toggle and the header's global stop both use this.</summary>
    [RelayCommand]
    private void StopSpeaking() => _voice?.StopChannel(VoiceChannel.Chat);

    [RelayCommand]
    private void AttachContextFiles() => RequestContextFilePicker?.Invoke();

    [RelayCommand]
    private async Task ExportMarkdownAsync() => await ExportConversationAsync(ConversationExportFormat.Markdown);

    [RelayCommand]
    private async Task ExportJsonAsync() => await ExportConversationAsync(ConversationExportFormat.Json);

    private async Task ExportConversationAsync(ConversationExportFormat format)
    {
        try
        {
            var conversation = await BuildExportConversationAsync();
            var path = RequestConversationExportPath is null
                ? DefaultExportPath(conversation, format)
                : await RequestConversationExportPath(format);
            if (string.IsNullOrWhiteSpace(path))
                return;

            await _exports.ExportAsync(conversation, path, format);
            _toasts.Show("Conversation exported", path, ToastKind.Success, 7000);
        }
        catch (Exception ex)
        {
            _toasts.Show("Export failed", ex.Message, ToastKind.Error, 7000);
        }
    }

    /// <summary>
    /// r25 doc 01 1.6: exports the ACTIVE PATH. A transcript that silently
    /// interleaves three abandoned drafts is not a transcript.
    /// </summary>
    private async Task<Conversation> BuildExportConversationAsync()
    {
        if (!string.IsNullOrWhiteSpace(CurrentConversationId)
            && await _store.GetByIdAsync(CurrentConversationId) is { } stored)
        {
            stored.Messages = ConversationTree
                .ActivePath(stored.Messages, stored.ActiveLeafId)
                .ToList();
            return stored;
        }

        return new Conversation
        {
            Id = string.IsNullOrWhiteSpace(CurrentConversationId) ? Guid.NewGuid().ToString() : CurrentConversationId,
            Title = ConversationTitle,
            ModelId = SelectedModel?.Id ?? string.Empty,
            SystemPrompt = SystemPrompt,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            Messages = Messages.Where(m => !m.IsStreaming).Select(m => new Message
            {
                Id = m.Id,
                ConversationId = CurrentConversationId,
                Role = m.Role,
                Content = m.Content,
                ReasoningContent = m.ReasoningContent,
                OriginalContent = m.OriginalContent,
                CreatedAt = m.CreatedAt,
                IsError = m.IsError,
                ModelId = m.ModelId,
                DurationMs = m.DurationMs,
                WasTruncated = m.WasTruncated,
                AttachedFilePaths = m.AttachedFilePaths.ToList()
            }).ToList()
        };
    }

    private static string DefaultExportPath(Conversation conversation, ConversationExportFormat format)
    {
        var ext = format == ConversationExportFormat.Json ? "json" : "md";
        var safeTitle = string.Join("-", conversation.Title.Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries)).Trim();
        if (string.IsNullOrWhiteSpace(safeTitle))
            safeTitle = "conversation";
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            $"hermaeus-{safeTitle}-{DateTime.UtcNow:yyyyMMddHHmmss}.{ext}");
    }

    public async Task AddContextFilesAsync(IEnumerable<string> paths, CancellationToken ct = default)
    {
        var loaded = await ChatContextAttachment.LoadFilesAsync(paths, CurrentModelAcceptsVisionAttachments(), ct);
        foreach (var item in loaded)
            ContextAttachments.Add(item);

        RefreshAttachmentStatus();
    }

    /// <summary>r19 5.3/5.3-followup: an image attachment is only usable when something on
    /// the receiving end can actually see it - either the local chat server's own
    /// <c>--mmproj</c> configuration (a model that merely supports vision upstream does
    /// nothing if the running llama-server process was not launched with a projector), or
    /// the selected model routing through the OpenAI provider, which accepts the same
    /// <c>image_url</c> content-part shape natively with no local projector involved
    /// (<see cref="OpenAiCompatibleToolWire.BuildMessages"/> is the same builder either
    /// way). Picking a non-vision OpenAI model is the user's own explicit choice, same as
    /// picking an mmproj path - Hermaeus does not second-guess either.</summary>
    private bool CurrentModelAcceptsVisionAttachments()
    {
        if (string.Equals(SelectedModel?.ProviderTag, "openai", StringComparison.OrdinalIgnoreCase))
            return true;

        var chatServer = _settings.Settings.ManagedServers.FirstOrDefault(s => !s.EmbeddingsMode)
            ?? _settings.Settings.ManagedServers.FirstOrDefault();
        return chatServer?.UseProjector == true && !string.IsNullOrWhiteSpace(chatServer.MmprojPath);
    }

    [RelayCommand]
    private void RemoveContextAttachment(ChatContextAttachment? attachment)
    {
        if (attachment is not null)
            ContextAttachments.Remove(attachment);
        RefreshAttachmentStatus();
    }
}
