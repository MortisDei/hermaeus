using System.Text;
using Hermaeus.Rag;
using Hermaeus.Rag.Eval;
using Hermaeus.Rag.Models;
using Hermaeus.Rag.Pipeline;
using Hermaeus.Core.Services;
using Hermaeus.Core.Models;
using Hermaeus.Services.ProcessManagement;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Hermaeus.ViewModels;

public partial class RagViewModel
{
    [RelayCommand(CanExecute = nameof(CanIngest))]
    private async Task IngestAsync()
    {
        if (IsIngesting || IsQuerying)
            return;
        if (string.IsNullOrWhiteSpace(NewDatasetName)) return;
        if (EnableWebLoader && string.IsNullOrWhiteSpace(WebUrlList)) return;
        if (!EnableWebLoader && string.IsNullOrWhiteSpace(IngestPath)) return;

        // r10 01-rag-correctness.md 1.4: adding documents to an existing
        // dataset under a different current embedding model would mix
        // incompatible vectors in one dataset (old chunks are never
        // re-embedded by a plain add). Reindex is the only sanctioned way
        // to change a dataset's embedding model.
        if (_targetDatasetForIngest is not null)
        {
            var datasetModel = _targetDatasetForIngest.Config.EmbeddingModel;
            var currentModel = _settings.Settings.Rag.EmbeddingModel;
            if (!string.IsNullOrWhiteSpace(datasetModel)
                && !string.IsNullOrWhiteSpace(currentModel)
                && !string.Equals(datasetModel, currentModel, StringComparison.OrdinalIgnoreCase))
            {
                SetError($"Cannot add documents: '{_targetDatasetForIngest.Name}' was embedded with '{datasetModel}', current model is '{currentModel}'. Reindex the dataset first.");
                return;
            }
        }

        IsIngesting = true;
        IsError = false;
        StatusMessage = string.Empty;
        _ingestCts = new CancellationTokenSource();

        var suspension = new RagIngestServiceSuspension(_services, _xtts, _kokoro, _settings);
        Func<Task<IReadOnlyList<string>>>? restoreServices = null;

        try
        {
            restoreServices = await suspension.SuspendAsync();

            _logs.Add(new RuntimeLogEntry(DateTime.UtcNow, RuntimeLogLevel.Info, RuntimeLogCategory.Rag,
                $"RAG ingest started for dataset {NewDatasetName}"));

            var ds = RagIngestRequestBuilder.PrepareDataset(
                _targetDatasetForIngest,
                NewDatasetName,
                EnableWebLoader,
                IngestPath,
                WebUrlList,
                WebMaxPages,
                UseParentChild,
                _settings.Settings.Rag.EmbeddingModel);

            var progress = new Progress<IngestProgress>(p =>
            {
                IngestStage = p.Stage;
                IngestStageDone = p.Done;
                IngestStageTotal = p.Total;
                IngestDone = p.OverallTotal > 0 ? p.OverallDone : p.Done;
                IngestTotal = p.OverallTotal > 0 ? p.OverallTotal : p.Total;
                IngestProgressLabel = BuildIngestProgressLabel(p);
                StatusMessage = p.Detail;
            });

            // Ingest runs on the thread pool, not the UI thread. The pipeline is
            // async but its expensive parts are synchronous and CPU-bound
            // (ParagraphChunker's regex work per file, and Bm25Scorer.BuildStats
            // tokenising every stored chunk at the end), and nothing in
            // Hermaeus.Rag uses ConfigureAwait(false), so every continuation
            // resumed on the UI thread and ran that work there. A 1,759 file
            // ingest producing 12,794 chunks froze the window for minutes,
            // worst around the final "Building BM25 stats" phase, which is why
            // it looked like it hung near the end rather than throughout.
            //
            // Progress<T> was constructed on the UI thread above, so its
            // callbacks still marshal back correctly on their own.
            var ingestOptions = new IngestOptions { DryRun = IngestDryRun, DuplicatePolicy = IngestPolicy };
            var report = EnableWebLoader
                ? await Task.Run(() => _pipeline.IngestWebAsync(ds, progress, _ingestCts.Token, ingestOptions), _ingestCts.Token)
                : await Task.Run(() => _pipeline.IngestDirectoryAsync(ds, IngestPath, progress, _ingestCts.Token, ingestOptions), _ingestCts.Token);

            // r10 01-rag-correctness.md 1.3: re-ingest into an already-queried
            // dataset must not keep serving the pre-ingest in-memory chunk
            // list until the app restarts.
            if (!IngestDryRun)
                _query.ClearCache(ds.Id);

            IngestReportItems.Clear();
            foreach (var document in report.Documents)
                IngestReportItems.Add(new RagIngestReportItemViewModel(document));

            // Prefer explicit health property on the report instead of sentinel documents.
            if (report.Health is not null)
            {
                var summary = RagIngestRequestBuilder.BuildHealthSummary(report.Health);
                IngestReportItems.Insert(0, new RagIngestReportItemViewModel(new DocumentIngestReport { Path = "Health summary", Status = DocumentIngestStatus.ReportOnly, Message = summary }));
            }

            await LoadDatasetsAsync();
            SelectedDataset = Datasets.FirstOrDefault(d => d.Name == ds.Name);
            await RefreshDatasetManagerAsync();
            NewDatasetName  = string.Empty;
            if (EnableWebLoader)
                WebUrlList = string.Empty;
            else
                IngestPath = string.Empty;
            _targetDatasetForIngest = null;
            StatusMessage   = "Ingestion complete.";
            _toasts.Show("RAG ingest complete", $"{report.Summary()}", ToastKind.Success);
            _logs.Add(new RuntimeLogEntry(DateTime.UtcNow, RuntimeLogLevel.Info, RuntimeLogCategory.Rag,
                $"RAG ingest complete for dataset {ds.Name}. {report.Summary()}"));
            if (!IngestDryRun)
            {
                var errorCount = report.Documents.Count(d => d.Status == Hermaeus.Rag.Models.DocumentIngestStatus.Error);
                _ = _activity?.RecordAsync("rag.ingest", ds.Id,
                    errorCount > 0 ? ActivityOutcome.Partial : ActivityOutcome.Succeeded,
                    $"Ingest into {ds.Name}", errorCount > 0 ? $"{errorCount} file(s) errored" : string.Empty, ds.ProjectId);
            }
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Ingest cancelled.";
            _toasts.Show("RAG ingest cancelled", "Ingest was cancelled before completion.", ToastKind.Info, 5000);
            _logs.Add(new RuntimeLogEntry(DateTime.UtcNow, RuntimeLogLevel.Warning, RuntimeLogCategory.Rag,
                "RAG ingest cancelled."));
            _ = _activity?.RecordAsync("rag.ingest", string.Empty, ActivityOutcome.Cancelled, "Ingest cancelled");
        }
        catch (Exception ex)
        {
            SetError(ex.Message);
            _logs.Add(new RuntimeLogEntry(DateTime.UtcNow, RuntimeLogLevel.Error, RuntimeLogCategory.Rag,
                $"RAG ingest failed: {ex.Message}"));
            _toasts.Show("RAG ingest failed", ex.Message, ToastKind.Error, 7000);
            _ = _activity?.RecordAsync("rag.ingest", string.Empty, ActivityOutcome.Failed, "Ingest failed", ex.Message);
        }
        finally
        {
            IsIngesting = false;
            IngestStage = string.Empty;
            IngestProgressLabel = string.Empty;
            _ingestCts?.Dispose();
            _ingestCts = null;
            if (restoreServices is not null)
            {
                var restoreErrors = await restoreServices();
                foreach (var error in restoreErrors)
                    _logs.Add(new RuntimeLogEntry(DateTime.UtcNow, RuntimeLogLevel.Warning, RuntimeLogCategory.Rag,
                        $"RAG service restore failed: {error}"));
            }
        }
    }

    private static string BuildIngestProgressLabel(IngestProgress progress)
    {
        var current = progress.Total > 0
            ? $"{progress.Done:N0} / {progress.Total:N0}"
            : $"{progress.Done:N0}";

        if (progress.OverallTotal <= 0)
            return current;

        var overallPercent = Math.Clamp(progress.OverallDone / (double)progress.OverallTotal, 0, 1);
        var overall = $"{overallPercent:P0}";
        return string.IsNullOrWhiteSpace(progress.OverallDetail)
            ? $"{overall} overall - {current}"
            : $"{overall} overall - {progress.OverallDetail} - {current}";
    }

    [RelayCommand]
    private void StopIngest()
    {
        _ingestCts?.Cancel();
    }

    [RelayCommand]
    private void AddToDataset(RagDatasetManagerItemViewModel item)
    {
        if (item?.Dataset is null)
            return;

        _targetDatasetForIngest = item.Dataset;
        NewDatasetName = item.Dataset.Name;
        IngestPath = item.Dataset.LastIngestPath;
        EnableWebLoader = item.Dataset.Config.EnableWebLoader;

        // Scroll to ingest section (could be done via UI event if needed)
        StatusMessage = $"Ready to add documents to '{item.Dataset.Name}'. Select a directory or configure URLs below.";
    }

    /// <summary>r21 3.3: navigates to Chat and starts a new conversation with this
    /// dataset pre-attached. No reverse affordance ("open dataset" from chat) this round.</summary>
    [RelayCommand]
    private void OpenInChat(RagDatasetManagerItemViewModel item)
    {
        if (item?.Dataset is null)
            return;

        RequestOpenInChat?.Invoke(item.Dataset);
    }

    /// <summary>
    /// r12 03-runtime-vm-correctness.md 3.6: <see cref="RagIngestRequestBuilder.PrepareDataset"/>
    /// ignores <see cref="NewDatasetName"/> entirely once a target dataset is
    /// set, so a user who clicked "Add to dataset" and then edited the name
    /// box intending a *different* dataset silently ingested into the
    /// original one. Clear the target as soon as the box no longer matches
    /// it; the next ingest then creates a new dataset under the edited name.
    /// </summary>
    partial void OnNewDatasetNameChanged(string value)
    {
        if (_targetDatasetForIngest is not null
            && !string.Equals(value.Trim(), _targetDatasetForIngest.Name, StringComparison.Ordinal))
        {
            var previousTarget = _targetDatasetForIngest.Name;
            _targetDatasetForIngest = null;
            StatusMessage = string.IsNullOrWhiteSpace(value.Trim())
                ? string.Empty
                : $"Will create a new dataset named '{value.Trim()}' (no longer adding to '{previousTarget}').";
        }

        IngestCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private async Task DeleteDatasetAsync(RagDatasetManagerItemViewModel item)
    {
        if (item?.Dataset is null)
            return;

        var confirmed = RequestDeleteDatasetConfirmation is not null
            ? await RequestDeleteDatasetConfirmation(item)
            : false;
        
        if (!confirmed)
            return;

        try
        {
            await _query.DeleteDatasetAsync(item.Dataset.Id);

            // Update UI state
            if (SelectedDataset?.Id == item.Dataset.Id)
                SelectedDataset = null;
            if (_targetDatasetForIngest?.Id == item.Dataset.Id)
                _targetDatasetForIngest = null;

            await LoadDatasetsAsync();
            await RefreshDatasetManagerAsync();
            
            StatusMessage = $"Dataset '{item.Dataset.Name}' deleted.";
            _toasts.Show("Dataset deleted", $"'{item.Dataset.Name}' has been removed.", ToastKind.Info, 5000);
            _logs.Add(new RuntimeLogEntry(DateTime.UtcNow, RuntimeLogLevel.Info, RuntimeLogCategory.Rag,
                $"RAG dataset deleted by user: {item.Dataset.Name} ({item.Dataset.Id})"));
        }
        catch (Exception ex)
        {
            SetError($"Failed to delete dataset: {ex.Message}");
            _logs.Add(new RuntimeLogEntry(DateTime.UtcNow, RuntimeLogLevel.Error, RuntimeLogCategory.Rag,
                $"Failed to delete dataset: {ex.Message}"));
        }
    }

    /// <summary>
    /// r10 01-rag-correctness.md 1.5: a source file removed from the ingest
    /// folder stays in the dataset forever unless explicitly removed here.
    /// Never automatic (a temporarily unmounted drive must not silently
    /// shred a dataset), and always user-confirmed with the list of paths
    /// that will be dropped.
    /// </summary>
    [RelayCommand]
    private async Task RemoveMissingSourcesAsync(RagDatasetManagerItemViewModel item)
    {
        if (item?.Dataset is null || item.MissingSourcePaths.Count == 0)
            return;

        var confirmed = RequestRemoveMissingSourcesConfirmation is not null
            && await RequestRemoveMissingSourcesConfirmation(item);

        if (!confirmed)
            return;

        try
        {
            var remaining = await _query.RemoveMissingSourcesAsync(item.Dataset.Id, item.MissingSourcePaths);

            await LoadDatasetsAsync();
            await RefreshDatasetManagerAsync();

            StatusMessage = $"Removed {item.MissingSourcePaths.Count} missing source(s) from '{item.Dataset.Name}'; {remaining} chunk(s) remain.";
            _toasts.Show("Missing sources removed", StatusMessage, ToastKind.Info, 5000);
            _logs.Add(new RuntimeLogEntry(DateTime.UtcNow, RuntimeLogLevel.Info, RuntimeLogCategory.Rag,
                $"RAG missing sources removed by user from dataset {item.Dataset.Name} ({item.Dataset.Id}): {item.MissingSourcePaths.Count} source(s)."));
        }
        catch (Exception ex)
        {
            SetError($"Failed to remove missing sources: {ex.Message}");
            _logs.Add(new RuntimeLogEntry(DateTime.UtcNow, RuntimeLogLevel.Error, RuntimeLogCategory.Rag,
                $"Failed to remove missing sources: {ex.Message}"));
        }
    }

    /// <summary>doc 03 3.1/1.5: quick-add a watched folder using the same folder
    /// picker/validation as everywhere else a root is chosen.</summary>
    [RelayCommand]
    private async Task AddWatchedSourceAsync(RagDatasetManagerItemViewModel? item)
    {
        if (item?.Dataset is null || RequestWatchedFolderPicker is null) return;
        var picked = await RequestWatchedFolderPicker();
        if (string.IsNullOrWhiteSpace(picked)) return;

        if (!PathRootValidator.TryValidate(picked, out var root, out var error))
        {
            SetError($"Cannot watch that folder: {error}");
            return;
        }

        item.Dataset.Config.WatchedSources.Add(new RagWatchedSource { Root = root });
        await _query.SaveDatasetAsync(item.Dataset);
        await RefreshDatasetManagerAsync();
    }

    [RelayCommand]
    private async Task RemoveWatchedSourceAsync((RagDatasetManagerItemViewModel Item, RagWatchedSource Source) args)
    {
        if (args.Item?.Dataset is null) return;
        args.Item.Dataset.Config.WatchedSources.Remove(args.Source);
        await _query.SaveDatasetAsync(args.Item.Dataset);
        await RefreshDatasetManagerAsync();
    }

    /// <summary>doc 03 3.2: walks watched roots and classifies drift. Changes nothing.</summary>
    [RelayCommand]
    private async Task ScanWatchedSourcesAsync(RagDatasetManagerItemViewModel? item)
    {
        if (item?.Dataset is null || _watchedSources is null || item.WatchedSourceCount == 0) return;

        try
        {
            item.DriftPlan = await _watchedSources.ScanAsync(item.Dataset, _ingestCts?.Token ?? CancellationToken.None);
            // RagDatasetManagerItemViewModel is a plain, non-reactive class
            // (matching MissingFiles/StaleFiles's existing pattern) - a
            // same-reference re-set still raises CollectionChanged.Replace,
            // which is enough to make the ItemsControl re-bind this row.
            var index = DatasetManagerItems.IndexOf(item);
            if (index >= 0) DatasetManagerItems[index] = item;
        }
        catch (Exception ex)
        {
            SetError($"Watched-source scan failed: {ex.Message}");
        }
    }

    /// <summary>doc 03 3.3: applies new and changed files only, through the ingest
    /// pipeline, after confirmation. Missing files are never touched here - that is
    /// RemoveMissingSourcesAsync's job, a second, separate confirmation.</summary>
    [RelayCommand]
    private async Task RefreshWatchedSourcesAsync(RagDatasetManagerItemViewModel? item)
    {
        if (item?.Dataset is null || _watchedSources is null) return;
        if (_watchedSources.IsRefreshing(item.Dataset.Id))
        {
            _toasts.Show("Refresh already running", $"A refresh for '{item.Dataset.Name}' is already in progress.", ToastKind.Warning);
            return;
        }

        var plan = item.DriftPlan ?? await _watchedSources.ScanAsync(item.Dataset);
        item.DriftPlan = plan;
        if (!plan.HasDrift)
        {
            _toasts.Show("Up to date", $"'{item.Dataset.Name}' has no drift to refresh.", ToastKind.Info);
            return;
        }

        var confirmed = RequestConfirmWatchedRefresh is null || await RequestConfirmWatchedRefresh(item, plan);
        if (!confirmed) return;

        try
        {
            var report = await _watchedSources.ApplyNewAndChangedAsync(item.Dataset, plan);
            _query.ClearCache(item.Dataset.Id);
            await LoadDatasetsAsync();
            await RefreshDatasetManagerAsync();

            var errorCount = report.Documents.Count(d => d.Status == DocumentIngestStatus.Error);
            _ = _activity?.RecordAsync("rag.watched-refresh", item.Dataset.Id,
                errorCount > 0 ? ActivityOutcome.Partial : ActivityOutcome.Succeeded,
                $"Watched refresh for {item.Dataset.Name}",
                errorCount > 0 ? $"{errorCount} file(s) errored" : string.Empty, item.Dataset.ProjectId);

            _toasts.Show("Watched sources refreshed", $"{plan.NewFiles.Count} new, {plan.ChangedFiles.Count} changed.", ToastKind.Success);
        }
        catch (Exception ex)
        {
            SetError($"Watched-source refresh failed: {ex.Message}");
            _ = _activity?.RecordAsync("rag.watched-refresh", item.Dataset.Id, ActivityOutcome.Failed, $"Watched refresh for {item.Dataset.Name} failed", ex.Message, item.Dataset.ProjectId);
        }
    }

    /// <summary>doc 03 3.4: unattended refresh triggered by the app (on start, or on
    /// an interval). Ingests new and changed files only - it never deletes, under any
    /// configuration - and skips datasets a manual refresh is already running against
    /// or ones whose embedding model has drifted, so it can never bypass that guard.
    /// Per-dataset failures are recorded and swallowed so one bad dataset does not stop
    /// the rest from refreshing.</summary>
    public async Task RunAutomaticWatchedRefreshAsync(CancellationToken ct = default)
    {
        if (_watchedSources is null) return;

        var datasets = await _query.GetDatasetsAsync();
        foreach (var dataset in datasets)
        {
            ct.ThrowIfCancellationRequested();
            if (dataset.Config.WatchedSources.Count == 0) continue;
            if (_watchedSources.IsRefreshing(dataset.Id)) continue;
            var mismatched = !string.IsNullOrWhiteSpace(dataset.Config.EmbeddingModel)
                && !string.Equals(dataset.Config.EmbeddingModel, _settings.Settings.Rag.EmbeddingModel, StringComparison.OrdinalIgnoreCase);
            if (mismatched) continue;

            try
            {
                var plan = await _watchedSources.ScanAsync(dataset, ct);
                if (plan.NewFiles.Count == 0 && plan.ChangedFiles.Count == 0) continue;

                var report = await _watchedSources.ApplyNewAndChangedAsync(dataset, plan, ct);
                _query.ClearCache(dataset.Id);

                var errorCount = report.Documents.Count(d => d.Status == DocumentIngestStatus.Error);
                _ = _activity?.RecordAsync("rag.watched-refresh", dataset.Id,
                    errorCount > 0 ? ActivityOutcome.Partial : ActivityOutcome.Succeeded,
                    $"Automatic watched refresh for {dataset.Name}",
                    $"{plan.NewFiles.Count} new, {plan.ChangedFiles.Count} changed" + (errorCount > 0 ? $", {errorCount} errored" : string.Empty),
                    dataset.ProjectId);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                _ = _activity?.RecordAsync("rag.watched-refresh", dataset.Id, ActivityOutcome.Failed,
                    $"Automatic watched refresh for {dataset.Name} failed", ex.Message, dataset.ProjectId);
            }
        }

        await LoadDatasetsAsync();
        await RefreshDatasetManagerAsync();
    }
}
