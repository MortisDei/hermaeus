using Hermaeus.Core.Models;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using Hermaeus.Core.Services;
using Hermaeus.Services;
using Hermaeus.Services.ProcessManagement;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Hermaeus.ViewModels;

public partial class ModelManagementViewModel
{
    [RelayCommand]
    private async Task AutoTuneModelAsync(ModelProfileItemViewModel? item)
    {
        if (item is null || !item.IsLocalGguf)
            return;

        if (item.IsRunning)
        {
            _toasts.Show("Cannot auto-tune", $"{item.EffectiveName} is currently running. Stop it first.", ToastKind.Warning);
            return;
        }

        if (_isTuneInProgress)
        {
            _toasts.Show("Auto-tune busy", "Another auto-tune is already in progress.", ToastKind.Warning);
            return;
        }

        var executable = ResolveManagedExecutable();
        if (executable is null)
        {
            _toasts.Show("No managed executable", "Set up a managed llama-server executable on the Services page first.", ToastKind.Warning, 7000);
            return;
        }

        _isTuneInProgress = true;
        item.IsTuning = true;
        using var tuneCts = new CancellationTokenSource();
        _autoTuneCts = tuneCts;
        try
        {
            var ct = tuneCts.Token;
            var tuned = await RunWithRunningServersSuspendedAsync(async () =>
            {
                var existing = LlamaTuneProfileStore.Find(_settings.Settings, item.ModelId);
                var contextSize = ResolveProbeContextSize(item, existing);
                var probe = BuildModelTuneProbe(item, executable, contextSize);
                var ggufInfo = File.Exists(item.ModelId)
                    ? await Task.Run(() => GgufMetadataReader.TryRead(item.ModelId), ct)
                    : null;
                var hardware = await GetHardwareProfileAsync(ct);

                if (_runtimeTuning is null)
                    throw new InvalidOperationException("Managed-runtime tuning is unavailable; no probe was started.");
                var result = await _runtimeTuning.RunAsync(probe, ct: ct, ggufInfo: ggufInfo, hardware: hardware);
                ct.ThrowIfCancellationRequested();
                return (Result: result, ContextSize: contextSize);
            }, ct);
            var effectiveContext = tuned.Result.TunedContextSize ?? tuned.ContextSize;
            LlamaTuneProfileStore.ValidateAutoTuneResult(tuned.Result, tuned.ContextSize);
            LlamaTuneProfileStore.Upsert(_settings.Settings, item.ModelId, effectiveContext, string.Empty, tuned.Result.GpuLayers, tuned.Result.Threads, tuned.Result);
            await _settings.SaveAsync();
            RefreshTuneSummary(item);
            item.RetuneRecommended = false;
            _toasts.Show("Auto-tune complete", $"{item.EffectiveName}: {item.TuneSummary}.", ToastKind.Success);
        }
        catch (OperationCanceledException) when (tuneCts.IsCancellationRequested)
        {
            _toasts.Show("Auto-tune cancelled", $"{item.EffectiveName}: no tune profile was saved.", ToastKind.Info, 5000);
        }
        catch (Exception ex)
        {
            _toasts.Show("Auto-tune failed", $"{item.EffectiveName}: {ex.Message}", ToastKind.Warning, 7000);
        }
        finally
        {
            if (ReferenceEquals(_autoTuneCts, tuneCts))
                _autoTuneCts = null;
            item.IsTuning = false;
            _isTuneInProgress = false;
        }
    }

    /// <summary>doc 04 4.1: registered next to the ViewModel that owns the action.</summary>
    public void RegisterCommands(ICommandRegistry registry)
    {
        registry.Register(new AppCommand(
            Id: "models.check-for-updates", Title: "Check for model updates", Area: "Models",
            Description: "Check installed models for available updates.",
            Keywords: ["models", "update", "check"], Shortcut: "",
            CanExecute: () => true,
            Execute: () => CheckForUpdatesCommand.ExecuteAsync(null)));

        registry.Register(new AppCommand(
            Id: "models.auto-tune-all", Title: "Auto-tune all models", Area: "Models",
            Description: "Run auto-tune against every installed model.",
            Keywords: ["models", "tune", "auto-tune"], Shortcut: "",
            CanExecute: () => !_isTuneInProgress,
            DisabledReason: () => "Auto-tune is already running.",
            Execute: () => AutoTuneAllCommand.ExecuteAsync(null)));
    }

    [RelayCommand]
    private async Task AutoTuneAllAsync()
    {
        if (_isTuneInProgress)
            return;

        var eligible = _allModels.Where(m => m.IsLocalGguf && !m.IsRunning).ToList();
        var candidates = eligible.Where(IsTuneStale).ToList();
        if (candidates.Count == 0)
        {
            _toasts.Show("Auto-tune all", "Every local model already has a fresh tune profile.", ToastKind.Info);
            return;
        }

        var executable = ResolveManagedExecutable();
        if (executable is null)
        {
            _toasts.Show("No managed executable", "Set up a managed llama-server executable on the Services page first.", ToastKind.Warning, 7000);
            return;
        }

        _autoTuneAllCts = new CancellationTokenSource();
        _isTuneInProgress = true;
        IsAutoTuningAll = true;
        var tuned = 0;
        var failed = 0;
        var cancelled = false;
        string? firstFailure = null;
        try
        {
            for (var i = 0; i < candidates.Count; i++)
            {
                if (_autoTuneAllCts.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }

                var item = candidates[i];
                AutoTuneAllStatus = $"Tuning {i + 1}/{candidates.Count}: {item.EffectiveName}";
                item.IsTuning = true;
                try
                {
                    var tunedResult = await RunWithRunningServersSuspendedAsync(async () =>
                    {
                        var existing = LlamaTuneProfileStore.Find(_settings.Settings, item.ModelId);
                        var contextSize = ResolveProbeContextSize(item, existing);
                        var probe = BuildModelTuneProbe(item, executable, contextSize);
                        var ggufInfo = File.Exists(item.ModelId)
                            ? await Task.Run(() => GgufMetadataReader.TryRead(item.ModelId), _autoTuneAllCts.Token)
                            : null;
                        var hardware = await GetHardwareProfileAsync(_autoTuneAllCts.Token);

                        if (_runtimeTuning is null)
                            throw new InvalidOperationException("Managed-runtime tuning is unavailable; no probe was started.");
                        var result = await _runtimeTuning.RunAsync(probe, ct: _autoTuneAllCts.Token, ggufInfo: ggufInfo, hardware: hardware);
                        _autoTuneAllCts.Token.ThrowIfCancellationRequested();
                        return (Result: result, ContextSize: contextSize);
                    }, _autoTuneAllCts.Token);
                    var effectiveContext = tunedResult.Result.TunedContextSize ?? tunedResult.ContextSize;
                    LlamaTuneProfileStore.ValidateAutoTuneResult(tunedResult.Result, tunedResult.ContextSize);
                    LlamaTuneProfileStore.Upsert(_settings.Settings, item.ModelId, effectiveContext, string.Empty, tunedResult.Result.GpuLayers, tunedResult.Result.Threads, tunedResult.Result);
                    await _settings.SaveAsync();
                    RefreshTuneSummary(item);
                    tuned++;
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                    break;
                }
                catch (Exception ex)
                {
                    failed++;
                    firstFailure ??= $"{item.EffectiveName}: {ex.Message}";
                }
                finally
                {
                    item.IsTuning = false;
                }
            }

            var skipped = eligible.Count - candidates.Count;
            cancelled |= _autoTuneAllCts.IsCancellationRequested;
            AutoTuneAllStatus = cancelled
                ? $"Auto-tune all cancelled after tuning {tuned}, skipped {skipped}, failed {failed}"
                : $"Tuned {tuned}, skipped {skipped}, failed {failed}";
            if (firstFailure is not null)
                AutoTuneAllStatus += $" (first failure: {firstFailure})";
            _toasts.Show(
                cancelled ? "Auto-tune all cancelled" : "Auto-tune all complete",
                AutoTuneAllStatus,
                cancelled ? ToastKind.Info : failed > 0 ? ToastKind.Warning : ToastKind.Success,
                7000);
        }
        finally
        {
            IsAutoTuningAll = false;
            _isTuneInProgress = false;
            _autoTuneAllCts.Dispose();
            _autoTuneAllCts = null;
        }
    }

    [RelayCommand]
    private void CancelAutoTuneAll() => _autoTuneAllCts?.Cancel();

    [RelayCommand]
    private void CancelAutoTuneModel(ModelProfileItemViewModel? item)
    {
        if (item is null || !item.IsTuning)
            return;

        _autoTuneCts?.Cancel();
        _autoTuneAllCts?.Cancel();
    }

    private bool IsTuneStale(ModelProfileItemViewModel item)
    {
        var file = new FileInfo(item.ModelId);
        if (!file.Exists)
            return false;

        var profile = LlamaTuneProfileStore.Find(_settings.Settings, item.ModelId);
        return LlamaTuneProfileStore.IsStale(profile, file.Length, file.LastWriteTimeUtc);
    }

    [RelayCommand]
    private async Task OrganizeModelsFolderAsync()
    {
        if (_services.Servers.Any(s => s.IsRunning))
        {
            _toasts.Show("Cannot organize folder", "Stop all managed servers first; Windows locks files that are in use.", ToastKind.Warning, 7000);
            return;
        }

        var assetsRoot = _settings.Settings.DataManagement.LocalAiAssetsRoot;
        var layout = LocalAiAssetLocator.Detect(assetsRoot);
        if (string.IsNullOrWhiteSpace(layout.ModelsDirectory))
        {
            _toasts.Show("Cannot organize folder", "No models folder was detected under the local AI assets root.", ToastKind.Warning);
            return;
        }

        var ggufPaths = LocalAiAssetLocator.FindGgufModels(assetsRoot);
        // r27 04-models-arrive-complete.md 4.4: files whose repository is known
        // from the manifest move into that repository's folder; the rest fall
        // back to their own base name, which is at least stable.
        var provenance = (await _manifest.LoadAsync())
            .Where(e => !string.IsNullOrWhiteSpace(e.FilePath) && !string.IsNullOrWhiteSpace(e.RepoId))
            .GroupBy(e => Path.GetFullPath(e.FilePath), ModelPathSafety.LocalPathComparer)
            .ToDictionary(g => g.Key, g => g.First().RepoId, ModelPathSafety.LocalPathComparer);
        var plan = ModelFolderOrganizer.Plan(layout.ModelsDirectory, ggufPaths, repoIdsByPath: provenance);
        if (plan.Moves.Count == 0)
        {
            _toasts.Show("Organize folder", "Every model is already in its own folder under the LLM folder.", ToastKind.Info);
            return;
        }

        if (RequestOrganizeConfirmation is null || !await RequestOrganizeConfirmation(plan))
            return;

        IsOrganizing = true;
        OrganizeStatus = "Moving files...";
        try
        {
            var result = await ModelFolderOrganizer.ExecuteAsync(plan, _settings, _manifest);
            OrganizeStatus = result.Failed.Count == 0
                ? $"Moved {result.Moved.Count} model(s)."
                : $"Moved {result.Moved.Count} model(s), {result.Failed.Count} failed (first: {result.Failed[0].Error}).";
            _toasts.Show("Organize folder complete", OrganizeStatus, result.Failed.Count > 0 ? ToastKind.Warning : ToastKind.Success, 7000);

            var emptyDirs = ModelFolderOrganizer.FindEmptyDirectories(layout.ModelsDirectory);
            if (emptyDirs.Count > 0 && RequestEmptyDirectoryCleanupConfirmation is not null && await RequestEmptyDirectoryCleanupConfirmation(emptyDirs.Count))
                ModelFolderOrganizer.RemoveEmptyDirectories(emptyDirs);

            ForceRefresh = true;
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            OrganizeStatus = ex.Message;
            _toasts.Show("Organize folder failed", ex.Message, ToastKind.Warning, 7000);
        }
        finally
        {
            IsOrganizing = false;
        }
    }

    /// <summary>Prompts (via the view) for an "org/repo" string for a model that was copied in
    /// by hand rather than downloaded through Hermaeus, validates it resolves before saving
    /// (r13 03-hugging-face.md 3.1's manual writer).</summary>
    public Func<ModelProfileItemViewModel, Task<string?>>? RequestRepoIdInput { get; set; }

    [RelayCommand]
    private async Task LinkToHuggingFaceRepoAsync(ModelProfileItemViewModel? item)
    {
        if (item is null || !item.IsLocalGguf || RequestRepoIdInput is null)
            return;

        var repoId = await RequestRepoIdInput(item);
        if (string.IsNullOrWhiteSpace(repoId))
            return;

        repoId = repoId.Trim();
        var card = await _hf.GetModelCardAsync(repoId);
        if (card is null)
        {
            _toasts.Show("Link failed", $"Could not resolve '{repoId}' on Hugging Face. Check the org/repo spelling.", ToastKind.Warning, 7000);
            return;
        }

        var fullPath = Path.GetFullPath(item.ModelId);
        await _manifest.UpsertAsync(new ModelManifestEntry
        {
            FilePath = fullPath,
            RepoId = repoId,
            RepoFile = Path.GetFileName(fullPath),
            RevisionSha = card.Sha,
            Sha256 = string.Empty,
            SizeBytes = new FileInfo(fullPath).Length,
            Source = "manual"
        });
        InvalidateModelInventory();

        item.RepoId = repoId;
        item.UpdateStatus = ModelUpdateStatus.NotLinked; // linked but not checked yet; "Check for updates" picks it up
        _toasts.Show("Linked to Hugging Face", $"{item.EffectiveName} is now linked to {repoId}.", ToastKind.Success);
    }

    [ObservableProperty] private bool _isCheckingUpdates;
    [ObservableProperty] private string _updateCheckStatus = string.Empty;

    /// <summary>"Check for updates": batches every local GGUF with a manifest repo link by
    /// repo (one tree call per distinct repo, sequential, ~10s timeout each), hashing
    /// migration-sourced entries that have no stored hash yet along the way
    /// (r13 03-hugging-face.md 3.2). Never runs automatically - only from this command.</summary>
    [RelayCommand]
    private async Task CheckForUpdatesAsync()
    {
        var manifestEntries = await _manifest.LoadAsync();
        var candidates = new List<(ModelProfileItemViewModel Item, ModelManifestEntry Entry)>();
        foreach (var item in _allModels.Where(m => m.IsLocalGguf))
        {
            var normalized = Path.GetFullPath(item.ModelId);
            var entry = manifestEntries.FirstOrDefault(e => ModelPathSafety.AreSameLocalPath(e.FilePath, normalized) && !string.IsNullOrWhiteSpace(e.RepoId));
            if (entry is not null)
                candidates.Add((item, entry));
        }

        if (candidates.Count == 0)
        {
            _toasts.Show("Check for updates", "No models are linked to a Hugging Face repo yet. Use \"Link to Hugging Face repo...\" on a card first.", ToastKind.Info);
            return;
        }

        LogNetwork($"Hugging Face update check started: linked models={candidates.Count}");
        IsCheckingUpdates = true;
        try
        {
            var groups = candidates.GroupBy(c => c.Entry.RepoId, StringComparer.OrdinalIgnoreCase).ToList();
            for (var i = 0; i < groups.Count; i++)
            {
                var group = groups[i];
                UpdateCheckStatus = $"Checking {i + 1}/{groups.Count}: {group.Key}";
                foreach (var (item, _) in group)
                    item.IsCheckingUpdate = true;

                foreach (var (item, entry) in group)
                {
                    if (string.IsNullOrWhiteSpace(entry.Sha256) && File.Exists(item.ModelId))
                    {
                        UpdateCheckStatus = $"Hashing {item.EffectiveName} (first check after linking)...";
                        entry.Sha256 = await ComputeSha256Async(item.ModelId);
                        // Hashing a multi-GB model is expensive. Persist it before the
                        // network call so a timeout, cancellation, or failed repo lookup
                        // cannot make the next check hash the exact same bytes again.
                        await _manifest.UpsertAsync(entry);
                        InvalidateModelInventory();
                    }
                }

                IReadOnlyList<HfTreeEntry>? tree;
                var revision = "main";
                HfModelCard? card = null;
                string? authorAvatarUrl = null;
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    LogNetwork($"Hugging Face repository and revision resolution started: repo={group.Key}");
                    card = await _hf.GetModelCardAsync(group.Key, cts.Token);
                    revision = !string.IsNullOrWhiteSpace(card?.Sha) ? card.Sha : "main";
                    tree = await _hf.GetTreeAsync(group.Key, revision, cts.Token);
                    if (card is not null)
                        authorAvatarUrl = await _hf.GetAuthorAvatarUrlAsync(ResolveHfPublisher(group.Key, card.Author), cts.Token);
                    LogNetwork($"Hugging Face repository and revision resolution completed: repo={group.Key} revision={revision} card={(card is not null ? "available" : "unavailable")} tree={(tree is not null ? "available" : "unavailable")} avatar={(authorAvatarUrl is not null ? "available" : "unavailable")}");
                }
                catch (Exception ex)
                {
                    tree = null;
                    LogNetwork($"Hugging Face repository and revision resolution failed: repo={group.Key} error={ex.GetType().Name}", RuntimeLogLevel.Warning);
                }

                foreach (var (item, entry) in group)
                {
                    var result = ModelUpdateChecker.Evaluate(entry, tree);
                    item.UpdateStatus = result.Status;
                    entry.LastCheckedAtUtc = DateTime.UtcNow;
                    entry.NoLongerPublished = result.Status == ModelUpdateStatus.NoLongerPublished;
                    if (result.Status == ModelUpdateStatus.UpToDate
                        && HuggingFaceArtworkService.IsImmutableRevision(revision))
                    {
                        // Older manifest entries may have a verified file hash but
                        // no immutable revision. A successful tree comparison is
                        // the evidence that closes that provenance gap and lets the
                        // decoration cache use the same revision safely.
                        entry.RevisionSha = revision;
                    }
                    if (result.Status == ModelUpdateStatus.UpdateAvailable && result.MatchedEntry is not null)
                    {
                        entry.PendingSha256 = result.MatchedEntry.LfsSha256;
                        entry.PendingSizeBytes = result.MatchedEntry.SizeBytes;
                        entry.PendingRevisionSha = revision;
                    }
                    else
                    {
                        entry.PendingSha256 = null;
                        entry.PendingRevisionSha = null;
                        entry.PendingSizeBytes = null;
                    }
                    ApplyCompanionState(item, entry);
                    await _manifest.UpsertAsync(entry);
                    InvalidateModelInventory();
                    item.IsCheckingUpdate = false;
                }

                // Update Check already has the exact repository card and tree
                // for this group. Backfill optional artwork only when the
                // installed file's manifest pins that same immutable revision;
                // never use the current branch to decorate an older model.
                if (card is not null && tree is not null)
                {
                    var artworkItems = group
                        .Where(candidate => string.Equals(candidate.Entry.RevisionSha, revision, StringComparison.OrdinalIgnoreCase)
                            && IsVerifiedManifest(candidate.Entry)
                            && !candidate.Item.HasCustomAvatar
                            && !candidate.Item.HasArtworkForDisplay)
                        .Select(candidate => candidate.Item)
                        .ToList();
                    var revisionMatches = group.Count(candidate => string.Equals(candidate.Entry.RevisionSha, revision, StringComparison.OrdinalIgnoreCase));
                    var verifiedManifests = group.Count(candidate => IsVerifiedManifest(candidate.Entry));
                    var withoutCustomAvatars = group.Count(candidate => !candidate.Item.HasCustomAvatar);
                    var withoutDisplayedArtwork = group.Count(candidate => !candidate.Item.HasArtworkForDisplay);
                    LogNetwork($"Hugging Face artwork declaration gate evaluated: repo={group.Key} revision={revision} card=available tree=available eligible-models={artworkItems.Count} candidates={group.Count()} revision-matches={revisionMatches} verified-manifests={verifiedManifests} without-custom-avatar={withoutCustomAvatars} without-displayed-artwork={withoutDisplayedArtwork}");
                    if (artworkItems.Count > 0)
                        await BackfillArtworkAsync(group.Key, card, tree, revision, artworkItems, authorAvatarUrl);
                }
                else
                {
                    LogNetwork($"Hugging Face artwork declaration gate stopped: repo={group.Key} revision={revision} card={(card is null ? "unavailable" : "available")} tree={(tree is null ? "unavailable" : "available")}", RuntimeLogLevel.Warning);
                }
            }

            var upToDate = candidates.Count(c => c.Item.UpdateStatus == ModelUpdateStatus.UpToDate);
            var available = candidates.Count(c => c.Item.UpdateStatus == ModelUpdateStatus.UpdateAvailable);
            var gone = candidates.Count(c => c.Item.UpdateStatus == ModelUpdateStatus.NoLongerPublished);
            var failed = candidates.Count(c => c.Item.UpdateStatus == ModelUpdateStatus.CheckFailed);
            var repairableCompanions = candidates.Count(c => c.Item.CanReacquireCompanions);
            var manualCompanions = candidates.Count(c => c.Item.RequiresManualCompanionRepair);
            UpdateCheckStatus = $"{upToDate} up to date, {available} update(s) available, {gone} no longer published on the repo, {failed} check(s) failed."
                + (repairableCompanions == 0 ? string.Empty : $" {repairableCompanions} model(s) have a verified companion repair available: open Configure and choose Reacquire known companions.")
                + (manualCompanions == 0 ? string.Empty : $" {manualCompanions} model(s) need manual companion repair: no verified replacement is available, so browse or clear the affected companion in Services.");
        }
        finally
        {
            IsCheckingUpdates = false;
        }
    }

    private async Task BackfillArtworkAsync(
        string repoId,
        HfModelCard card,
        IReadOnlyList<HfTreeEntry> tree,
        string revision,
        IReadOnlyList<ModelProfileItemViewModel> items,
        string? authorAvatarUrl)
    {
        try
        {
            LogNetwork($"Hugging Face artwork backfill started: repo={repoId} revision={revision} models={items.Count}");
            var result = await _artwork.FetchAsync(
                repoId,
                card,
                tree,
                HuggingFaceArtworkCache.ResolveRoot(SettingsService.ResolveDataRoot(_settings.Settings)),
                authorAvatarUrl);
            foreach (var item in items)
            {
                if (!item.HasCustomAvatar && !item.HasArtworkForDisplay)
                    item.ApplyArtwork(result.CachePath, result.State, result.FailureCode, revision,
                        result.EffectiveSourceKind);
            }

            RecordArtworkOutcome(repoId, revision, result);
            LogNetwork($"Hugging Face artwork model-card binding completed: repo={repoId} revision={revision} source={result.EffectiveSourceKind} state={result.State} path={(result.CachePath is null ? "none" : "available")}");
        }
        catch (Exception ex)
        {
            // Artwork is decoration. A failed backfill must never turn a
            // completed update check into a failed model-management action.
            RecordArtworkFailure(repoId, revision, ex);
            LogNetwork($"Hugging Face artwork backfill failed after acquisition attempt: repo={repoId} revision={revision} error={ex.GetType().Name}", RuntimeLogLevel.Warning);
        }
    }
}
