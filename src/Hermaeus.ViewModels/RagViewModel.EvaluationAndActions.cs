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
    /// <summary>
    /// r10 01-rag-correctness.md 1.4: re-embeds every chunk of a dataset
    /// with the current embedding model, from stored content only (no
    /// source files required). The only way a dataset's recorded embedding
    /// model changes; ingest refuses that mix instead.
    /// </summary>
    [RelayCommand]
    private async Task ReindexDatasetAsync(RagDatasetManagerItemViewModel item)
    {
        if (IsIngesting || IsQuerying || item?.Dataset is null || !item.ReindexRequired)
            return;

        IsIngesting = true;
        IsError = false;
        StatusMessage = string.Empty;
        _ingestCts = new CancellationTokenSource();
        var previousModel = string.IsNullOrWhiteSpace(item.Dataset.Config.EmbeddingModel) ? "unknown" : item.Dataset.Config.EmbeddingModel;
        var newModel = _settings.Settings.Rag.EmbeddingModel;

        // r12 03-runtime-vm-correctness.md 3.7: the pipeline needs
        // Config.EmbeddingModel set to the target model before it starts
        // embedding, but flipping it on the live, UI-bound dataset instance
        // would make ReindexRequired report false (defeating the r10 1.4
        // guard) the instant the run *starts*, not when it succeeds. Work
        // on a clone instead; the live instance is only ever replaced by a
        // fresh LoadDatasetsAsync reload, which only reflects what the
        // pipeline actually committed to disk.
        var workingDataset = item.Dataset.Clone();
        workingDataset.Config.EmbeddingModel = newModel;

        var suspension = new RagIngestServiceSuspension(_services, _xtts, _kokoro, _settings);
        Func<Task<IReadOnlyList<string>>>? restoreServices = null;

        try
        {
            restoreServices = await suspension.SuspendAsync();
            _logs.Add(new RuntimeLogEntry(DateTime.UtcNow, RuntimeLogLevel.Info, RuntimeLogCategory.Rag,
                $"RAG reindex started for dataset {workingDataset.Name}: {previousModel} -> {newModel}"));

            var progress = new Progress<IngestProgress>(p =>
            {
                IngestStage = p.Stage;
                IngestStageDone = p.Done;
                IngestStageTotal = p.Total;
                IngestDone = p.Done;
                IngestTotal = p.Total;
                IngestProgressLabel = BuildIngestProgressLabel(p);
                StatusMessage = p.Detail;
            });

            // Same reason as the ingest path above: re-embedding and the BM25
            // rebuild are CPU-bound and would otherwise run on the UI thread.
            var count = await Task.Run(() => _pipeline.ReindexDatasetAsync(workingDataset, progress, _ingestCts.Token), _ingestCts.Token);
            _query.ClearCache(workingDataset.Id);

            StatusMessage = $"Reindex complete: {count} chunk(s) re-embedded with {newModel}.";
            _toasts.Show("RAG reindex complete", $"{workingDataset.Name}: {count} chunk(s) re-embedded.", ToastKind.Success);
            _logs.Add(new RuntimeLogEntry(DateTime.UtcNow, RuntimeLogLevel.Info, RuntimeLogCategory.Rag,
                $"RAG reindex complete for dataset {workingDataset.Name}: {count} chunk(s), {previousModel} -> {newModel}."));
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Reindex cancelled.";
            _toasts.Show("RAG reindex cancelled", "Reindex was cancelled before completion.", ToastKind.Info, 5000);
            _logs.Add(new RuntimeLogEntry(DateTime.UtcNow, RuntimeLogLevel.Warning, RuntimeLogCategory.Rag,
                "RAG reindex cancelled."));
        }
        catch (Exception ex)
        {
            SetError($"Reindex failed: {ex.Message}");
            _logs.Add(new RuntimeLogEntry(DateTime.UtcNow, RuntimeLogLevel.Error, RuntimeLogCategory.Rag,
                $"RAG reindex failed: {ex.Message}"));
            _toasts.Show("RAG reindex failed", ex.Message, ToastKind.Error, 7000);
        }
        finally
        {
            IsIngesting = false;
            IngestStage = string.Empty;
            IngestProgressLabel = string.Empty;
            _ingestCts?.Dispose();
            _ingestCts = null;
            // Unconditional (success, cancellation, or failure): the working
            // copy above never touched the live dataset, so this is the only
            // thing that can bring the UI's view of the model/ReindexRequired
            // back in sync with whatever the pipeline actually committed.
            try
            {
                await LoadDatasetsAsync();
                await RefreshDatasetManagerAsync();
            }
            finally
            {
                if (restoreServices is not null)
                {
                    var restoreErrors = await restoreServices();
                    foreach (var error in restoreErrors)
                        _logs.Add(new RuntimeLogEntry(DateTime.UtcNow, RuntimeLogLevel.Warning, RuntimeLogCategory.Rag,
                            $"RAG service restore failed: {error}"));
                }
            }
        }
    }

    [RelayCommand]
    private async Task CopyAnswer()
    {
        if (!string.IsNullOrEmpty(AnswerText))
            await CopyTextAsync(AnswerText, "Answer");
    }

    [RelayCommand]
    private async Task CopySource()
    {
        if (SelectedSource is not null)
            await CopyTextAsync(SelectedSource.Content, "Source");
    }

    [RelayCommand]
    private async Task CopySourcePath()
    {
        var path = SelectedSource?.Path;
        if (!string.IsNullOrWhiteSpace(path))
            await CopyTextAsync(path, "Source path");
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

    /// <summary>doc 04 4.1: registered next to the ViewModel that owns the action.</summary>
    public void RegisterCommands(ICommandRegistry registry)
    {
        registry.Register(new AppCommand(
            Id: "rag.refresh-datasets", Title: "Refresh datasets", Area: "RAG",
            Description: "Reload the list of RAG datasets from disk.",
            Keywords: ["rag", "dataset", "refresh", "reload"], Shortcut: "",
            CanExecute: () => true,
            Execute: () => RefreshDatasetManagerCommand.ExecuteAsync(null)));

        registry.Register(new AppCommand(
            Id: "rag.warm-cache", Title: "Warm query cache", Area: "RAG",
            Description: "Pre-warm the selected dataset's query cache.",
            Keywords: ["rag", "cache", "warm"], Shortcut: "",
            CanExecute: () => SelectedDataset is not null,
            DisabledReason: () => "No dataset selected.",
            Execute: () => WarmCacheCommand.ExecuteAsync(null)));
    }

    [RelayCommand]
    private async Task WarmCacheAsync()
    {
        if (SelectedDataset is null) return;
        StatusMessage = "Warming cache...";
        try
        {
            await _query.WarmCacheAsync(SelectedDataset.Id);
            StatusMessage = "Cache ready.";
        }
        catch (Exception ex) { SetError(ex.Message); }
    }

    [RelayCommand(CanExecute = nameof(CanRunEval))]
    private async Task RunRetrievalEvalAsync()
    {
        await RunEvalAsync(fullAnswer: false);
    }

    [RelayCommand(CanExecute = nameof(CanRunEval))]
    private async Task RunFullEvalAsync()
    {
        await RunEvalAsync(fullAnswer: true);
    }

    private async Task RunEvalAsync(bool fullAnswer)
    {
        if (SelectedDataset is null || string.IsNullOrWhiteSpace(EvalPath)) return;

        IsEvaluating = true;
        EvalResults.Clear();
        EvalStatus = "Starting eval...";
        // r10 02-rag-quality.md 2.6: evals used to run with CancellationToken.None,
        // so a long eval set could not be stopped from the UI once started.
        _evalCts = new CancellationTokenSource();
        try
        {
            var run = await _eval.RunAsync(
                SelectedDataset.Id,
                EvalPath,
                fullAnswer,
                new Progress<string>(s => EvalStatus = s),
                _evalCts.Token);

            EvalPassed = run.Passed;
            EvalTotal = run.Total;
            EvalPassRate = run.PassRate;
            EvalResults.Clear();
            foreach (var result in run.Results)
                EvalResults.Add(new RagEvalResultViewModel(result));
            SelectedEvalResult = EvalResults.FirstOrDefault();
            EvalStatus = $"Eval exported to eval-runs/{run.Id}.";
            _toasts.Show("RAG eval complete", $"{run.Passed}/{run.Total} passed.", run.PassRate >= 0.8 ? ToastKind.Success : ToastKind.Warning);
        }
        catch (OperationCanceledException)
        {
            EvalStatus = "Eval cancelled.";
            _toasts.Show("RAG eval cancelled", "Eval was cancelled before completion; no partial export was written.", ToastKind.Info, 5000);
        }
        catch (Exception ex)
        {
            EvalStatus = ex.Message;
            _toasts.Show("RAG eval failed", ex.Message, ToastKind.Error, 7000);
        }
        finally
        {
            IsEvaluating = false;
            _evalCts?.Dispose();
            _evalCts = null;
        }
    }

    [RelayCommand]
    private void StopEval() => _evalCts?.Cancel();

    private bool CanQuery()  => !IsQuerying && !IsIngesting
                                && Datasets.Count > 0
                                && !string.IsNullOrWhiteSpace(QuestionText);
    private bool CanCreateBundledHelpDataset() => !IsIngesting && !IsQuerying && !HasDatasets
                                                  && Directory.Exists(BundledHelpDirectory);
    private bool CanIngest() => !IsIngesting && !IsQuerying
                                && !string.IsNullOrWhiteSpace(NewDatasetName)
                                && (EnableWebLoader
                                    ? !string.IsNullOrWhiteSpace(WebUrlList)
                                    : !string.IsNullOrWhiteSpace(IngestPath));
    private bool CanRunEval() => !IsEvaluating && SelectedDataset is not null && File.Exists(EvalPath);

    [RelayCommand]
    private async Task RefreshDatasetManagerAsync()
    {
        DatasetManagerItems.Clear();
        var datasets = await _query.GetDatasetsAsync();
        foreach (var dataset in datasets)
        {
            var item = new RagDatasetManagerItemViewModel(dataset, _settings.Settings.Rag.EmbeddingModel)
            {
                // r27 2.7: arithmetic over the chunk count and the embedding
                // dimension, so the number is available without loading
                // anything and moves while a corpus is being ingested.
                ScanIndexBytes = RagScanIndex.ByteSizeFor(dataset.ChunkCount, dataset.Config.EmbeddingDimensions),
                ScanIndexBudgetBytes = _query.ScanIndexBudgetBytes
            };
            try
            {
                // r10 02-rag-quality.md 2.5: this runs after every ingest,
                // delete, and app load; load only the columns health needs,
                // not full chunk content.
                var healthInfo = await _query.GetChunkHealthInfoForDatasetAsync(dataset.Id);
                var health = RagDatasetHealthService.Compute(healthInfo);
                item.SourceCount = health.SourceCount;
                item.DuplicateSources = health.DuplicateSources;
                item.MissingFiles = health.MissingFiles;
                item.StaleFiles = health.StaleFiles;
                item.MissingSourcePaths = health.MissingSourcePaths;
            }
            catch
            {
                item.SourceCount = 0;
            }

            try
            {
                item.GenerationHistory = await _query.GetGenerationHistoryAsync(dataset.Id);
            }
            catch
            {
                item.GenerationHistory = [];
            }

            DatasetManagerItems.Add(item);
        }

        DatasetManagerStatus = $"{DatasetManagerItems.Count} dataset(s), {DatasetManagerItems.Sum(i => i.SourceCount)} source(s).";
        SelectedDatasetManagerItem = DatasetManagerItems.FirstOrDefault(i => SelectedDataset is not null && i.Id == SelectedDataset.Id)
            ?? DatasetManagerItems.FirstOrDefault();
    }

    private void ApplySources(IReadOnlyList<RagTraceChunk> chunks)
    {
        Sources.Clear();
        SelectedSource = null;
        ShowSourceInspector = false;
        foreach (var chunk in chunks)
            Sources.Add(new RagSourceViewModel
            {
                Rank = chunk.Rank,
                Title = chunk.Title,
                File = chunk.File,
                Path = chunk.Path,
                SourceId = chunk.SourceId,
                SourceRevisionId = chunk.SourceRevisionId,
                ContentHash = chunk.ContentHash,
                GenerationId = chunk.GenerationId,
                Score = chunk.Score,
                Content = chunk.Content,
                OutOfCount = chunk.OutOfCount,
                VectorScore = chunk.VectorScore,
                KeywordScore = chunk.KeywordScore,
                RerankScore = chunk.RerankScore,
                MatchedTerm = chunk.MatchedTerm,
                MatchedTermCount = chunk.MatchedTermCount,
                PlainLanguageSummary = chunk.PlainLanguageSummary
            });
        SelectedSource = Sources.FirstOrDefault();
        if (SelectedSource is not null)
            SelectedSource.IsSelected = true;
        RefreshCitationOverflow();
        RefreshQueryPresentation();
    }

    private void ApplyTrace(RagTraceSummary trace)
    {
        LastTraceId = trace.Id;
        LastRetrievalLatencyMs = trace.RetrievalLatencyMs;
        LastTotalLatencyMs = trace.TotalLatencyMs;
        GroundingScore = trace.GroundingScore;
        if (trace.ExpandedQuery is not null)
            ExpandedQuery = trace.ExpandedQuery;
        if (trace.QueryVariants is not null)
            QueryVariants = trace.QueryVariants;
        if (trace.PlannerNotes is not null)
            PlannerNotes = trace.PlannerNotes;
        if (trace.ContextPackingSummary is not null)
            ContextPackingSummary = trace.ContextPackingSummary;
        if (trace.Refused is not null)
            TraceRefused = trace.Refused.Value;
        if (trace.RefusalReason is not null)
            RefusalReason = trace.RefusalReason;
        RefreshQueryPresentation();
    }

    private void SetError(string msg)
    {
        StatusMessage = msg;
        IsError = true;
        RefreshQueryPresentation();
    }

    private void RefreshQueryPresentation()
    {
        OnPropertyChanged(nameof(QueryStateLabel));
        OnPropertyChanged(nameof(QueryNextActionLabel));
        OnPropertyChanged(nameof(QueryEvidenceSummary));
        OnPropertyChanged(nameof(SelectedDatasetScopeLabel));
        OnPropertyChanged(nameof(IngestSourceKindLabel));
        OnPropertyChanged(nameof(IngestNextActionLabel));
    }

    [RelayCommand]
    private void SelectSource(RagSourceViewModel? source)
    {
        if (source is null) return;
        foreach (var s in Sources)
            s.IsSelected = false;

        source.IsSelected = true;
        SelectedSource = source;
        ShowSourceInspector = true;
    }

    [RelayCommand]
    private void ToggleSourceInspector()
    {
        ShowSourceInspector = !ShowSourceInspector;
        if (ShowSourceInspector && SelectedSource is null)
            SelectedSource = Sources.FirstOrDefault();
    }

    private void RefreshCitationOverflow()
    {
        VisibleCitationSources.Clear();
        foreach (var source in Sources.Take(3))
            VisibleCitationSources.Add(source);

        var overflow = Sources.Count - VisibleCitationSources.Count;
        HasSourceOverflow = overflow > 0;
        SourceOverflowLabel = overflow > 0 ? $"+{overflow}" : string.Empty;
    }

    partial void OnQuestionTextChanged(string value)
    {
        QueryCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(QueryNextActionLabel));
    }
    partial void OnSelectedDatasetChanged(RagDataset? value)
    {
        QueryCommand.NotifyCanExecuteChanged();
        RunRetrievalEvalCommand.NotifyCanExecuteChanged();
        RunFullEvalCommand.NotifyCanExecuteChanged();
        RefreshQueryPresentation();
    }
    partial void OnIsQueryingChanged(bool value)
    {
        QueryCommand.NotifyCanExecuteChanged();
        RefreshQueryPresentation();
    }

    partial void OnHasAnswerChanged(bool value) => RefreshQueryPresentation();
    partial void OnIsErrorChanged(bool value) => RefreshQueryPresentation();
    partial void OnTraceRefusedChanged(bool value) => RefreshQueryPresentation();

    private void SetQueryDatasetIncluded(string datasetId, bool included)
    {
        var option = QueryDatasetOptions.FirstOrDefault(candidate => candidate.Id == datasetId);
        if (option is not null)
            option.IsIncluded = included;
    }

    private void OnQueryDatasetSelectionChanged()
    {
        _settings.Settings.Rag.LastQueryDatasetIds = QueryDatasetOptions
            .Where(option => option.IsIncluded)
            .Select(option => option.Id)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        _ = PersistQueryDatasetSelectionAsync();
        OnPropertyChanged(nameof(QueryDatasetSelectionLabel));
        QueryCommand.NotifyCanExecuteChanged();
    }

    private async Task PersistQueryDatasetSelectionAsync()
    {
        try
        {
            await _settings.SaveAsync();
        }
        catch (Exception ex)
        {
            _logs.Add(new RuntimeLogEntry(
                DateTime.UtcNow,
                RuntimeLogLevel.Warning,
                RuntimeLogCategory.Rag,
                $"RAG dataset selection could not be persisted: {ex.Message}"));
        }
    }

    private static string ResolveBundledHelpDirectory()
    {
        var direct = Path.Combine(AppContext.BaseDirectory, "BundledHelp");
        if (Directory.Exists(direct))
            return direct;

        var packageDocs = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "docs"));
        return Directory.Exists(packageDocs) ? packageDocs : direct;
    }

    partial void OnIsIngestingChanged(bool value)
    {
        IngestCommand.NotifyCanExecuteChanged();
        QueryCommand.NotifyCanExecuteChanged();
        CreateBundledHelpDatasetCommand.NotifyCanExecuteChanged();
        RefreshQueryPresentation();
    }
    partial void OnIngestPathChanged(string value)
    {
        IngestCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(IngestNextActionLabel));
    }
    partial void OnWebUrlListChanged(string value)
    {
        IngestCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(IngestNextActionLabel));
    }
    partial void OnEnableWebLoaderChanged(bool value)
    {
        OnPropertyChanged(nameof(IsLocalIngest));
        IngestCommand.NotifyCanExecuteChanged();
        RefreshQueryPresentation();
    }
    partial void OnEvalPathChanged(string value)
    {
        RunRetrievalEvalCommand.NotifyCanExecuteChanged();
        RunFullEvalCommand.NotifyCanExecuteChanged();
    }
    partial void OnIsEvaluatingChanged(bool value)
    {
        RunRetrievalEvalCommand.NotifyCanExecuteChanged();
        RunFullEvalCommand.NotifyCanExecuteChanged();
    }
}
