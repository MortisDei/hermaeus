using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Hermaeus.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Diagnostics;

namespace Hermaeus.ViewModels;

public partial class MainWindowViewModel
{
    private async Task ShutdownCoreAsync(CancellationToken ct)
    {
        lock (_backgroundTaskGate)
            _isShuttingDown = true;

        _backgroundShutdownCts.Cancel();
        _searchCts?.Cancel();
        _searchCts?.Dispose();
        _searchCts = null;
        _watchedRefreshCts?.Cancel();
        _watchedRefreshCts?.Dispose();
        _watchedRefreshCts = null;
        await Agent.ShutdownAsync(ct);
        await Lab.ShutdownAsync(ct);
        await Media.ShutdownAsync(ct);
        await Services.StopAllAsync(ct);
        await AwaitBackgroundTasksAsync(ct);
        _backgroundShutdownCts.Dispose();
        await Settings.ShutdownAsync();
    }

    private void RunBackgroundTaskAsync(string operation, Func<Task> action)
    {
        Task task;
        lock (_backgroundTaskGate)
        {
            if (_isShuttingDown)
                return;

            task = RunBackgroundTaskCoreAsync(operation, action);
            _backgroundTasks.Add(task);
        }

        _ = RemoveBackgroundTaskWhenCompleteAsync(task);
    }

    private void RunBackgroundTaskAsync(string operation, Func<CancellationToken, Task> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        Task task;
        lock (_backgroundTaskGate)
        {
            if (_isShuttingDown)
                return;

            task = RunBackgroundTaskCoreAsync(operation, action, _backgroundShutdownCts.Token);
            _backgroundTasks.Add(task);
        }

        _ = RemoveBackgroundTaskWhenCompleteAsync(task);
    }

    private async Task RemoveBackgroundTaskWhenCompleteAsync(Task task)
    {
        try { await task; }
        finally
        {
            lock (_backgroundTaskGate)
                _backgroundTasks.Remove(task);
        }
    }

    private async Task AwaitBackgroundTasksAsync(CancellationToken ct)
    {
        while (true)
        {
            Task[] tasks;
            lock (_backgroundTaskGate)
            {
                if (_backgroundTasks.Count == 0)
                    return;
                tasks = _backgroundTasks.ToArray();
            }

            await Task.WhenAll(tasks).WaitAsync(ct);
        }
    }

    private async Task LoadConversationsAsync()
    {
        // r27 05 5.1: the sidebar shows titles, folders, tags and flags. It has
        // no business deserialising every message of every conversation, nor
        // walking them again to backfill parent links, to draw that.
        var convs = string.IsNullOrWhiteSpace(SearchQuery)
            ? await _store.GetSummariesAsync(ShowArchivedConversations)
            : await _store.SearchSummariesAsync(SearchQuery);

        RefreshFolderFilters(convs);
        if (SelectedFolderFilter != "All")
        {
            convs = convs
                .Where(c => string.Equals(c.Folder, SelectedFolderFilter, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        if (!ShowArchivedConversations)
            convs = convs.Where(c => !c.IsArchived).ToList();

        Conversations.Clear();
        foreach (var c in convs)
        {
            var item = ToItem(c);
            item.MetadataChanged += OnConversationMetadataChanged;
            Conversations.Add(item);
        }
    }

    /// <summary>
    /// Debounces per-keystroke edits in the conversation details flyout (title/folder/tags
    /// text boxes are TwoWay/PropertyChanged) so the store is written once after a pause in
    /// typing, not on every character (r18 01-finish-the-open-work.md 1.1).
    /// </summary>
    private void OnConversationMetadataChanged(ConversationItemViewModel item)
    {
        if (_pendingMetadataSaves.Remove(item.Id, out var existing))
            existing.Cancel();

        var cts = new CancellationTokenSource();
        _pendingMetadataSaves[item.Id] = cts;
        _ = DebouncedSaveMetadataAsync(item, cts.Token);
    }

    private async Task DebouncedSaveMetadataAsync(ConversationItemViewModel item, CancellationToken token)
    {
        try
        {
            await Task.Delay(MetadataSaveDebounce, token);
        }
        catch (TaskCanceledException)
        {
            return;
        }

        if (token.IsCancellationRequested)
            return;

        await SaveConversationMetadataAsync(item, showToast: false);
    }

    private void RefreshFolderFilters(IEnumerable<Hermaeus.Core.Models.ConversationSummary> convs)
    {
        var selected = SelectedFolderFilter;
        _refreshingFolderFilters = true;
        try
        {
            FolderFilters.Clear();
            FolderFilters.Add("All");
            foreach (var folder in convs.Select(c => c.Folder.Trim())
                         .Where(f => f.Length > 0)
                         .Distinct(StringComparer.OrdinalIgnoreCase)
                         .Order(StringComparer.OrdinalIgnoreCase))
            {
                FolderFilters.Add(folder);
            }

            SelectedFolderFilter = FolderFilters.Contains(selected) ? selected : "All";
        }
        finally
        {
            _refreshingFolderFilters = false;
        }
    }

    private static ConversationItemViewModel ToItem(Hermaeus.Core.Models.ConversationSummary c) => new()
    {
        Id = c.Id,
        Title = c.Title,
        ModelId = c.ModelId,
        UpdatedAt = c.UpdatedAt,
        Folder = c.Folder,
        TagsText = string.Join(", ", c.Tags),
        IsPinned = c.IsPinned,
        IsArchived = c.IsArchived,
        IsRecallExcluded = c.RecallExcluded
    };

    [RelayCommand]
    private void NewConversation()
    {
        foreach (var c in Conversations) c.IsSelected = false;
        Chat.NewConversation();
        ActivePanel = "chat";
    }

    /// <summary>r21 3.3: reuses NewConversation (same path as Ctrl+N) so any unsent draft in
    /// the input box is handled exactly as that path already handles it, then attaches and
    /// immediately persists the dataset - a brand-new conversation has no messages yet, so
    /// nothing else would save the attachment until the user actually sends something.</summary>
    private async Task OpenDatasetInChatAsync(Hermaeus.Rag.Models.RagDataset dataset)
    {
        NewConversation();
        await Chat.AttachRagDatasetAndPersistAsync(dataset);
    }

    [RelayCommand]
    private async Task SelectConversationAsync(ConversationItemViewModel item)
    {
        foreach (var c in Conversations) c.IsSelected = false;
        item.IsSelected = true;
        ActivePanel = "chat";
        await Chat.LoadConversationAsync(item.Id);
    }

    /// <summary>
    /// Set by the view: shows <c>ConfirmActionDialog</c> with the
    /// conversation's title (r16 03-workbench-and-desktop.md 3.3). Every
    /// other destructive action of this weight (RAG dataset delete, reindex,
    /// benchmark history clear, backup restore) is confirm-gated; a raw
    /// context-menu click was the one exception.
    /// </summary>
    public Func<ConversationItemViewModel, Task<bool>>? RequestDeleteConversationConfirmation { get; set; }

    [RelayCommand]
    private Task DeleteConversationAsync(ConversationItemViewModel item) =>
        DeleteConversationCoreAsync(item, alreadyConfirmed: false);

    /// <summary>
    /// Completes the explicit confirmation rendered in the conversation
    /// details flyout. Context-menu deletion continues through the modal
    /// confirmation delegate above because it has no anchored details surface.
    /// </summary>
    public async Task DeleteConversationAfterInlineConfirmationAsync(ConversationItemViewModel item)
    {
        if (!item.IsDeleteConfirmationVisible)
            return;

        await DeleteConversationCoreAsync(item, alreadyConfirmed: true);
        item.IsDeleteConfirmationVisible = false;
    }

    private async Task DeleteConversationCoreAsync(ConversationItemViewModel item, bool alreadyConfirmed)
    {
        var confirmed = alreadyConfirmed || RequestDeleteConversationConfirmation is not null
            && await RequestDeleteConversationConfirmation(item);
        if (!confirmed)
            return;

        await _store.DeleteAsync(item.Id);
        Conversations.Remove(item);
        if (Chat.CurrentConversationId == item.Id) Chat.NewConversation();
        // r24 doc 02 2.0: deletion propagates, always - a record that survives
        // its own source is treated as a bug of the highest severity in that doc.
        if (_recallIndexing is not null)
            _ = Task.Run(() => ObserveRecallOperationAsync(
                () => _recallIndexing.RemoveConversationAsync(item.Id),
                $"remove conversation {item.Id} from Recall"));
        _toasts.Show("Conversation deleted", $"\"{item.Title}\" was removed.", ToastKind.Info);
    }

    [RelayCommand]
    private async Task ToggleRecallExclusionAsync(ConversationItemViewModel item)
    {
        item.IsRecallExcluded = !item.IsRecallExcluded;
        await SaveConversationMetadataAsync(item, showToast: false);
        _toasts.Show(item.IsRecallExcluded ? "Excluded from Recall" : "Included in Recall",
            $"\"{item.Title}\" was {(item.IsRecallExcluded ? "excluded from" : "re-included in")} Recall.",
            ToastKind.Info);
    }

    [RelayCommand]
    private async Task RenameConversationAsync(ConversationItemViewModel item)
    {
        var title = string.IsNullOrWhiteSpace(item.Title)
            ? "New Conversation"
            : item.Title.Trim();
        item.Title = title;

        var conv = await _store.GetByIdAsync(item.Id);
        if (conv is null) return;

        conv.Title = title;
        await _store.SaveAsync(conv);
        item.UpdatedAt = conv.UpdatedAt;

        if (Chat.CurrentConversationId == item.Id)
            Chat.ConversationTitle = title;

        _toasts.Show("Conversation renamed", $"Saved as \"{title}\".", ToastKind.Success);
    }

    [RelayCommand]
    private async Task SaveConversationMetadataAsync(ConversationItemViewModel item)
    {
        await SaveConversationMetadataAsync(item, showToast: true);
    }

    private async Task SaveConversationMetadataAsync(ConversationItemViewModel item, bool showToast)
    {
        if (_pendingMetadataSaves.Remove(item.Id, out var pending))
            pending.Cancel();

        var conv = await _store.GetByIdAsync(item.Id);
        if (conv is null) return;

        conv.Title = string.IsNullOrWhiteSpace(item.Title) ? "New Conversation" : item.Title.Trim();
        conv.Folder = item.Folder.Trim();
        conv.Tags = item.Tags;
        conv.IsPinned = item.IsPinned;
        conv.IsArchived = item.IsArchived;
        conv.RecallExcluded = item.IsRecallExcluded;
        await _store.SaveAsync(conv);
        if (_recallIndexing is not null)
            _ = Task.Run(() => ObserveRecallOperationAsync(
                () => _recallIndexing.IndexConversationAsync(conv),
                $"index conversation {conv.Id} in Recall"));

        // In-place update only: a full LoadConversationsAsync() reload here would replace every
        // ConversationItemViewModel instance out from under the open details flyout on each save
        // (r18 01-finish-the-open-work.md 1.1). Reserve the full reload for actions that change
        // list membership or ordering (delete, new conversation, search/filter changes).
        item.Title = conv.Title;
        item.Folder = conv.Folder;
        item.TagsText = string.Join(", ", conv.Tags);
        item.IsPinned = conv.IsPinned;
        item.IsArchived = conv.IsArchived;
        item.UpdatedAt = conv.UpdatedAt;

        if (showToast)
            _toasts.Show("Conversation details saved", $"Updated \"{conv.Title}\".", ToastKind.Success);
    }

    [RelayCommand]
    private async Task TogglePinConversationAsync(ConversationItemViewModel item)
    {
        item.IsPinned = !item.IsPinned;
        await SaveConversationMetadataAsync(item, showToast: false);
        // Pinning changes ordering, so this is one of the membership/ordering actions that
        // still warrants a full reload (r18 01-finish-the-open-work.md 1.1).
        await LoadConversationsAsync();
        _toasts.Show(item.IsPinned ? "Conversation pinned" : "Conversation unpinned",
            $"\"{item.Title}\" was {(item.IsPinned ? "pinned" : "unpinned")}.",
            ToastKind.Info);
    }

    [RelayCommand]
    private async Task ToggleArchiveConversationAsync(ConversationItemViewModel item)
    {
        item.IsArchived = !item.IsArchived;
        if (item.IsArchived)
            item.IsPinned = false;
        await SaveConversationMetadataAsync(item, showToast: false);
        // Archiving changes list membership when archived conversations are hidden, so this
        // still warrants a full reload (r18 01-finish-the-open-work.md 1.1).
        await LoadConversationsAsync();
        _toasts.Show(item.IsArchived ? "Conversation archived" : "Conversation restored",
            $"\"{item.Title}\" was {(item.IsArchived ? "archived" : "restored")}.",
            ToastKind.Info);
    }

    [RelayCommand]
    private async Task ExportConversationMarkdownAsync(ConversationItemViewModel? item) =>
        await ExportConversationAsync(item, ConversationExportFormat.Markdown);

    [RelayCommand]
    private async Task ExportConversationJsonAsync(ConversationItemViewModel? item) =>
        await ExportConversationAsync(item, ConversationExportFormat.Json);

    private async Task ExportConversationAsync(ConversationItemViewModel? item, ConversationExportFormat format)
    {
        if (item is null) return;
        try
        {
            var conversation = await _store.GetByIdAsync(item.Id);
            if (conversation is null)
            {
                _toasts.Show("Export failed", "Conversation was not found.", ToastKind.Error);
                return;
            }

            var ext = format == ConversationExportFormat.Json ? "json" : "md";
            var dir = Path.Combine(SettingsService.ResolveDataRoot(_settingsService.Settings), "exports", "conversations");
            var path = Path.Combine(dir, $"conversation-{SanitizeFileName(conversation.Title)}-{DateTime.UtcNow:yyyyMMddHHmmss}.{ext}");
            await _exports.ExportAsync(conversation, path, format);
            _toasts.Show("Conversation exported", path, ToastKind.Success, 7000);
        }
        catch (Exception ex)
        {
            _toasts.Show("Export failed", ex.Message, ToastKind.Error, 7000);
        }
    }

    private static string SanitizeFileName(string value)
    {
        var clean = string.Join("-", value.Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries)).Trim('-', ' ');
        return string.IsNullOrWhiteSpace(clean) ? "conversation" : clean;
    }

    [RelayCommand] private void ToggleSidebar()       => IsSidebarOpen = !IsSidebarOpen;
    [RelayCommand] private void ToggleQuickChat()     => ShowQuickChat = !ShowQuickChat;
    public void HideQuickChat() => ShowQuickChat = false;
    public void ToggleQuickChatSurface() => ShowQuickChat = !ShowQuickChat;
    public void OpenNewConversation() => NewConversation();
    public void OpenServicesPanel() => ShowServicesPanel();
    [RelayCommand] private void ShowChatPanel()
    {
        ActivePanel = "chat";
        RunBackgroundTaskAsync("load chat models", () => Chat.LoadModelsAsync());
    }
    [RelayCommand] private void ShowAgentPanel()
    {
        ActivePanel = "agent";
        RunBackgroundTaskAsync("load agent", () => Agent.LoadAsync());
    }
    [RelayCommand] private void ShowRagPanel()         => ActivePanel = "rag";
    [RelayCommand] private void ShowModelsPanel()      { ActivePanel = "models"; RunBackgroundTaskAsync("refresh models panel", () => Models.RefreshCommand.ExecuteAsync(null)); }
    // r29 doc 01 1.1: Services can now persist the whole settings object, so it
    // needs the same guarantee the Settings page has - every section view model
    // holds current state when Save is pressed. Without this, a section left
    // stale by another panel's direct save (model profiles, projects, the setup
    // wizard) would be written back over the real value.
    [RelayCommand] private void ShowServicesPanel()    { ActivePanel = "services"; Settings.Reload(); }
    [RelayCommand] private void ShowBenchmarksPanel()  { ActivePanel = "benchmarks"; RunBackgroundTaskAsync("load benchmarks panel", () => Benchmarks.LoadCommand.ExecuteAsync(null)); }
    [RelayCommand] private void ShowLabPanel()         { ActivePanel = "lab"; RunBackgroundTaskAsync("load lab evidence", Lab.RefreshAsync); }
    [RelayCommand] private void ShowMediaPanel()       { ActivePanel = "media"; }
    [RelayCommand] private void ShowSystemPanel()      { ActivePanel = "system"; RunBackgroundTaskAsync("refresh system panel", () => SystemOverview.RefreshCommand.ExecuteAsync(null)); }
    [RelayCommand] private void ShowDoctorPanel()
    {
        ActivePanel = "doctor";
        RunBackgroundTaskAsync("run doctor scan", () => Doctor.ScanCommand.ExecuteAsync(null));
    }
    [RelayCommand] private void ShowMemoriesPanel()
    {
        ActivePanel = "memories";
        RunBackgroundTaskAsync("load memories", () => Memories.InitializeCommand.ExecuteAsync(null));
    }
    [RelayCommand] private void ShowLogsPanel()        => ActivePanel = "logs";
    [RelayCommand]
    private void ShowActivityPanel()
    {
        Memories.IsActivityExpanded = true;
        ActivePanel = "memories";
        RunBackgroundTaskAsync("load memories and activity", () => Memories.InitializeCommand.ExecuteAsync(null));
    }

    private async Task ObserveRecallOperationAsync(Func<Task> operation, string description)
    {
        try
        {
            await operation();
        }
        catch (OperationCanceledException)
        {
            // Background recall work is cancelled during shutdown; observe it.
        }
        catch (Exception ex)
        {
            _logs.Add(new RuntimeLogEntry(
                DateTime.UtcNow,
                RuntimeLogLevel.Warning,
                RuntimeLogCategory.Service,
                $"Recall operation deferred ({description}): {ex.GetType().Name}: {ex.Message}"));
        }
    }
    [RelayCommand] private void ResumeSetup()           => ActivePanel = "wizard";
    [RelayCommand]
    private void ShowWizardPanel()
    {
        if (!SetupIncomplete)
            Wizard.LoadFromSettings(resetStep: true);
        ActivePanel = "wizard";
    }
    [RelayCommand] private void ShowSettingsPanel()    { ActivePanel = "settings"; Settings.Reload(); }

    [RelayCommand]
    private void ToggleToastHistory()
    {
        ShowToastHistory = !ShowToastHistory;
    }

    [RelayCommand]
    private async Task SearchAsync()
    {
        await LoadConversationsAsync();
    }
}
