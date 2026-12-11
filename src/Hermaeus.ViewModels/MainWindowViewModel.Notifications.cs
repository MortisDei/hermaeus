using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Hermaeus.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Diagnostics;

namespace Hermaeus.ViewModels;

public partial class MainWindowViewModel
{
    private void OnConversationSaved(object? sender, string convId)
    {
        var existing = Conversations.FirstOrDefault(c => c.Id == convId);
        if (existing is not null)
        {
            existing.Title = Chat.ConversationTitle;
            existing.UpdatedAt = DateTime.UtcNow;
            existing.ModelId = Chat.SelectedModel?.Id ?? existing.ModelId;
            var idx = Conversations.IndexOf(existing);
            if (idx > 0) Conversations.Move(idx, 0);
        }
        else
        {
            var item = new ConversationItemViewModel
            {
                Id = convId, Title = Chat.ConversationTitle,
                ModelId = Chat.SelectedModel?.Id ?? string.Empty,
                UpdatedAt = DateTime.UtcNow, IsSelected = true,
                Folder = string.Empty
            };
            Conversations.Insert(0, item);
            foreach (var c in Conversations.Skip(1)) c.IsSelected = false;
        }
    }

    partial void OnActivePanelChanged(string value)
    {
        if (!string.Equals(value, "models", StringComparison.OrdinalIgnoreCase))
            Models.CancelHuggingFaceSelection();

        OnPropertyChanged(nameof(ShowChat));
        OnPropertyChanged(nameof(ShowAgent));
        OnPropertyChanged(nameof(ShowSettings));
        OnPropertyChanged(nameof(ShowModels));
        OnPropertyChanged(nameof(ShowRag));
        OnPropertyChanged(nameof(ShowServices));
        OnPropertyChanged(nameof(ShowBenchmarks));
        OnPropertyChanged(nameof(ShowLab));
        OnPropertyChanged(nameof(ShowMedia));
        OnPropertyChanged(nameof(ShowSystem));
        OnPropertyChanged(nameof(ShowDoctor));
        OnPropertyChanged(nameof(ShowMemories));
        OnPropertyChanged(nameof(ShowLogs));
        // ShowActivity was missing from this list since the property was added,
        // so anything binding to it never refreshed on navigation.
        OnPropertyChanged(nameof(ShowActivity));
        OnPropertyChanged(nameof(ShowWizard));
        OnPropertyChanged(nameof(ShowSetupResume));
        OnPropertyChanged(nameof(HasPendingAgentAction));
        OnPropertyChanged(nameof(ActiveViewModel));
        OnPropertyChanged(nameof(WindowTitle));
    }

    partial void OnSearchQueryChanged(string value)
    {
        // Debounce search to reduce DB hits when typing
        try
        {
            _searchCts?.Cancel();
            _searchCts?.Dispose();
            _searchCts = new CancellationTokenSource();
            var token = _searchCts.Token;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(300, token);
                    if (token.IsCancellationRequested) return;
                    await RunOnUiAsync(() => LoadConversationsAsync());
                }
                catch (TaskCanceledException) { }
            }, token);
        }
        catch
        {
            _ = LoadConversationsAsync();
        }
    }

    partial void OnSelectedFolderFilterChanged(string value)
    {
        if (!_refreshingFolderFilters)
            _ = LoadConversationsAsync();
    }

    partial void OnShowArchivedConversationsChanged(bool value)
    {
        _ = LoadConversationsAsync();
    }

    private void OnToastRaised(ToastMessage toast)
    {
        if (toast.Kind == ToastKind.Error)
        {
            _logs.Add(new RuntimeLogEntry(
                DateTime.UtcNow,
                RuntimeLogLevel.Error,
                RuntimeLogCategory.Service,
                $"{toast.Title}: {toast.Message}"));
        }

        var vm = new ToastViewModel
        {
            Title = toast.Title,
            Message = toast.Message,
            Timestamp = DateTime.UtcNow,
            Kind = toast.Kind,
            DurationMs = toast.DurationMs,
            CanCopyDetails = toast.CanCopyDetails
        };
        const int MaxVisibleToasts = 5;
        RunOnUi(() =>
        {
            if (Toasts.Count >= MaxVisibleToasts)
            {
                // drop the oldest visible toast to keep the UI capped
                Toasts.RemoveAt(0);
            }
            Toasts.Add(vm);
        });
        _ = RemoveToastLaterAsync(vm);
        // Add to persistent history and save from inside the same posted
        // block (r12 02-async-and-threading.md 2.1): a toast raised from a
        // background thread must not let the save's enumeration of
        // ToastHistory race the posted Insert, and the save must see this
        // toast, not the pre-mutation list.
        _ = MutateAndSaveHistoryAsync(() => ToastHistory.Insert(0, vm));
    }

    /// <summary>
    /// Runs <paramref name="mutate"/> and the resulting history save as one
    /// unit on the UI thread (inline if already there, otherwise posted): the
    /// mutation and the snapshot the save serializes can never be split
    /// across a scheduling gap (r12 02-async-and-threading.md 2.1).
    /// </summary>
    private Task MutateAndSaveHistoryAsync(Action mutate) => RunOnUiAsync(() =>
    {
        mutate();
        return SaveToastHistoryAsync();
    });

    private async Task LoadToastHistoryAsync()
    {
        try
        {
            var root = Hermaeus.Services.SettingsService.ResolveDataRoot(_settingsService.Settings);
            var path = Path.Combine(root, "toasts.json");
            if (!File.Exists(path)) return;
            var json = await File.ReadAllTextAsync(path);
            var opts = new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var list = System.Text.Json.JsonSerializer.Deserialize<List<ToastHistoryEntry>>(json, opts);
            if (list is null) return;
            RunOnUi(() =>
            {
                ToastHistory.Clear();
                foreach (var e in list.OrderByDescending(t => t.Timestamp))
                    ToastHistory.Add(new ToastViewModel { Title = e.Title, Message = e.Message, Kind = e.Kind, DurationMs = e.DurationMs, Timestamp = e.Timestamp, CanCopyDetails = e.CanCopyDetails });
                // cap size
                TrimToastHistory();
            });
        }
        catch (Exception ex)
        {
            _logs.Add(new RuntimeLogEntry(DateTime.UtcNow, RuntimeLogLevel.Warning, RuntimeLogCategory.Service,
                $"Could not load toast history: {ex.Message}"));
        }
    }

    private async Task SaveToastHistoryAsync()
    {
        try
        {
            var root = Hermaeus.Services.SettingsService.ResolveDataRoot(_settingsService.Settings);
            Directory.CreateDirectory(root);
            var path = Path.Combine(root, "toasts.json");
            var list = ToastHistory.Select(t => new ToastHistoryEntry { Title = t.Title, Message = t.Message, Kind = t.Kind, DurationMs = t.DurationMs, Timestamp = t.Timestamp, CanCopyDetails = t.CanCopyDetails }).ToList();
            var opts = new System.Text.Json.JsonSerializerOptions { WriteIndented = true };
            var json = System.Text.Json.JsonSerializer.Serialize(list, opts);
            await WriteTextAtomicAsync(path, json);
        }
        catch (Exception ex)
        {
            _logs.Add(new RuntimeLogEntry(DateTime.UtcNow, RuntimeLogLevel.Warning, RuntimeLogCategory.Service,
                $"Could not save toast history: {ex.Message}"));
        }
    }

    private void TrimToastHistory()
    {
        const int MaxHistory = 200;
        while (ToastHistory.Count > MaxHistory)
            ToastHistory.RemoveAt(ToastHistory.Count - 1);
    }

    private static async Task WriteTextAtomicAsync(string path, string content)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
            Directory.CreateDirectory(directory);

        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(temp, content);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }
            catch
            {
            }
        }
    }

    [RelayCommand]
    private async Task DismissToastAsync(ToastViewModel? item)
    {
        if (item is null) return;
        await MutateAndSaveHistoryAsync(() =>
        {
            ToastHistory.Remove(item);
            TrimToastHistory();
        });
    }

    [RelayCommand]
    private async Task ClearToastHistoryAsync() => await MutateAndSaveHistoryAsync(() => ToastHistory.Clear());

    [RelayCommand]
    private async Task CopyToastDetails(ToastViewModel? item)
    {
        if (item is { CanCopyDetails: true })
        {
            var copied = false;
            try
            {
                if (RequestCopyToastDetails is not null)
                    copied = await RequestCopyToastDetails(item.Message);
            }
            catch { }
            _toasts.Show(copied ? "Details copied" : "Could not copy details",
                copied ? "The diagnostic detail was copied to the clipboard." : "The clipboard was unavailable.",
                copied ? ToastKind.Success : ToastKind.Warning, 3000);
        }
    }

    private sealed class ToastHistoryEntry
    {
        public string Title { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public ToastKind Kind { get; set; }
        public int DurationMs { get; set; }
        public DateTime Timestamp { get; set; }
        public bool CanCopyDetails { get; set; }
    }

    private async Task RemoveToastLaterAsync(ToastViewModel toast)
    {
        await Task.Delay(toast.DurationMs);
        RunOnUi(() => Toasts.Remove(toast));
    }

    private async Task RefreshModelsAfterServerChangeAsync()
    {
        lock (_backgroundTaskGate)
        {
            if (_isShuttingDown)
                return;
        }

        try
        {
            await RunOnUiAsync(() =>
            {
                lock (_backgroundTaskGate)
                {
                    if (_isShuttingDown)
                        return Task.CompletedTask;
                }

                return RefreshChatAndAgentModelsAsync();
            });
        }
        catch (Exception ex)
        {
            _logs.Add(new RuntimeLogEntry(DateTime.UtcNow, RuntimeLogLevel.Error, RuntimeLogCategory.Service,
                $"Model refresh failed: {ex.Message}"));
            _toasts.Show("Model refresh failed", ex.Message, ToastKind.Warning, 7000);
        }
    }

    private async Task RefreshChatAndAgentModelsAsync()
    {
        await Chat.LoadModelsAsync(force: true);
        await Agent.LoadAsync();
    }

    /// <summary>
    /// One concurrent startup step: same isolation and same log line as every
    /// other step (r12 3.2), with its own wall-clock duration recorded for 1.5.
    /// </summary>
    private async Task TimedStepAsync(List<StartupPhase> into, string name, Func<Task> action)
    {
        var sw = Stopwatch.StartNew();
        await RunBackgroundTaskCoreAsync($"load {name}", action);
        var elapsed = sw.ElapsedMilliseconds;
        lock (into)
            into.Add(new StartupPhase(name, elapsed));
    }

    private async Task RunBackgroundTaskCoreAsync(string operation, Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            _logs.Add(new RuntimeLogEntry(DateTime.UtcNow, RuntimeLogLevel.Error, RuntimeLogCategory.Service,
                $"{operation} failed: {ex.Message}"));
            _toasts.Show("Background task failed", $"{operation}: {ex.Message}", ToastKind.Warning, 7000);
        }
    }

    private async Task RunBackgroundTaskCoreAsync(
        string operation,
        Func<CancellationToken, Task> action,
        CancellationToken ct)
    {
        try
        {
            await action(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _logs.Add(new RuntimeLogEntry(DateTime.UtcNow, RuntimeLogLevel.Info, RuntimeLogCategory.Service,
                $"{operation} cancelled during application shutdown."));
        }
        catch (Exception ex)
        {
            _logs.Add(new RuntimeLogEntry(DateTime.UtcNow, RuntimeLogLevel.Error, RuntimeLogCategory.Service,
                $"{operation} failed: {ex.Message}"));
            _toasts.Show("Background task failed", $"{operation}: {ex.Message}", ToastKind.Warning, 7000);
        }
    }
}
