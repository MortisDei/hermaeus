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
    private void LogNetwork(string message, RuntimeLogLevel level = RuntimeLogLevel.Info) =>
        _runtimeLogs?.Add(new RuntimeLogEntry(DateTime.UtcNow, level, RuntimeLogCategory.Network, message));

    private void RecordArtworkOutcome(string repoId, string revision, HfArtworkResult result)
    {
        if (result.State == HfArtworkState.Available)
            return;

        var key = $"{repoId}\n{revision}\n{result.State}\n{result.FailureCode}";
        lock (_artworkReportLock)
        {
            if (!_reportedArtworkOutcomes.Add(key))
                return;
        }

        var outcome = result.State == HfArtworkState.NoDeclaredArtwork
            ? ActivityOutcome.Partial
            : ActivityOutcome.Failed;
        var title = result.EffectiveSourceKind == HfArtworkSourceKind.HuggingFaceAuthorAvatar
            ? "Publisher avatar fallback unavailable"
            : result.State == HfArtworkState.NoDeclaredArtwork
                ? "No artwork available"
                : "Repository-declared artwork unavailable";
        _activity.RecordSafe("models.artwork", repoId, outcome, title,
            $"source={result.EffectiveSourceKind} state={result.State}:{result.FailureCode} rev={revision}");
    }

    private void RecordArtworkFailure(string repoId, string revision, Exception exception)
    {
        var key = $"{repoId}\n{revision}\nexception\n{exception.GetType().Name}";
        lock (_artworkReportLock)
        {
            if (!_reportedArtworkOutcomes.Add(key))
                return;
        }

        _activity.RecordSafe("models.artwork", repoId, ActivityOutcome.Failed,
            "Repository artwork unavailable", $"Unavailable:{exception.GetType().Name} rev={revision}");
    }

    private static async Task<string> ComputeSha256Async(string path)
    {
        await using var stream = File.OpenRead(path);
        var hash = await System.Security.Cryptography.SHA256.HashDataAsync(stream);
        return Convert.ToHexStringLower(hash);
    }

    private bool IsModelInUseByRunningServer(string modelPath)
    {
        var normalized = Path.GetFullPath(modelPath);
        return _services.Servers.Any(s => s.IsRunning && ModelPathSafety.AreSameLocalPath(s.ModelPath, normalized));
    }

    private string ModelsDirectory()
    {
        var layout = LocalAiAssetLocator.Detect(_settings.Settings.DataManagement.LocalAiAssetsRoot);
        return string.IsNullOrWhiteSpace(layout.ModelsDirectory)
            ? Path.Combine(_settings.Settings.DataManagement.LocalAiAssetsRoot, "Models")
            : layout.ModelsDirectory;
    }

    private void InvalidateModelInventory() =>
        _inventory.Invalidate(_settings.Settings.DataManagement.LocalAiAssetsRoot);

    private static string CompanionRole(ModelFileRole role) => role switch
    {
        ModelFileRole.Projector => "projector",
        ModelFileRole.DraftHead => "draft_head",
        _ => string.Empty
    };

    private static List<ModelCompanionManifestEntry> BuildCompanionManifest(
        ModelFileSet fileSet,
        string modelsDirectory,
        string repoId,
        string revision,
        IReadOnlyList<ModelCompanionManifestEntry>? previous = null)
    {
        return fileSet.Entries
            .Where(e => e.Role is ModelFileRole.Projector or ModelFileRole.DraftHead)
            .Select(e => new ModelCompanionManifestEntry
            {
                LocalFilePath = HuggingFaceBrowserSupport.PlanDestination(modelsDirectory, e.RepoPath, repoId).DestinationPath,
                RepoFile = e.RepoPath,
                RevisionSha = revision,
                Role = CompanionRole(e.Role),
                Sha256 = e.LfsSha256 ?? string.Empty,
                SizeBytes = e.SizeBytes,
                RequiresUserConfirmation = !e.SelectedByDefault
                    && (previous?.FirstOrDefault(old => string.Equals(old.RepoFile, e.RepoPath, StringComparison.OrdinalIgnoreCase))
                        ?.RequiresUserConfirmation ?? true)
            })
            .ToList();
    }

    private async Task<(bool Success, string Message)> DownloadOrUpdateCompanionAsync(
        ModelFileSetEntry source,
        string destination,
        string repoId,
        string revision,
        bool replaceExisting,
        CancellationToken ct = default)
    {
        if (!ModelPathSafety.TryResolveFileUnderRoot(_settings.Settings.DataManagement.LocalAiAssetsRoot, destination, out var safeDestination, out var error))
            return (false, error);

        var exists = File.Exists(safeDestination);
        if (exists && !replaceExisting)
            return (false, $"{Path.GetFileName(safeDestination)} exists but its provenance is not known; it was left unchanged.");

        var downloadPath = exists ? safeDestination + ".update.tmp" : safeDestination;
        var installed = false;
        try
        {
            var download = await _downloader.DownloadAsync(
                HuggingFaceClient.ResolveDownloadUrl(repoId, source.RepoPath, revision), downloadPath, ct: ct);
            if (!download.Success)
                return (false, download.Message);

            if (!await _downloader.VerifyHashAsync(downloadPath, source.LfsSha256, ct: ct))
                return (false, "The companion hash did not match the repository metadata; the replacement was discarded.");

            if (exists)
            {
                var swap = ModelUpdateApplier.Swap(safeDestination, downloadPath);
                installed = swap.Success;
                return swap.Success
                    ? (true, string.Empty)
                    : (false, swap.Error ?? "The companion replacement could not be applied.");
            }

            installed = true;
            return (true, string.Empty);
        }
        finally
        {
            if (!installed)
            {
                try { File.Delete(downloadPath); } catch { }
                try { File.Delete(downloadPath + ".tmp"); } catch { }
                if (!exists)
                {
                    try { File.Delete(safeDestination); } catch { }
                }
            }
        }
    }

    private async Task<(int Updated, int Missing, string? Message)> SyncKnownCompanionsAsync(
        ModelManifestEntry primary, bool allowReplaceExisting, bool onlyMissing, CancellationToken ct = default)
    {
        var card = await _hf.GetModelCardAsync(primary.RepoId, ct);
        var revision = !string.IsNullOrWhiteSpace(card?.Sha) ? card.Sha
            : !string.IsNullOrWhiteSpace(primary.RevisionSha) ? primary.RevisionSha
            : "main";
        var tree = await _hf.GetTreeAsync(primary.RepoId, revision, ct);
        if (tree is null)
            return (0, 0, "The linked repository could not be read, so known companions were not changed.");

        var modelMetadata = await Task.Run(() => GgufMetadataReader.TryRead(primary.FilePath), ct);
        var declarations = await _hf.ResolveCompanionDeclarationsAsync(
            primary.RepoId, tree, primary.RepoFile, modelMetadata, revision, ct);
        var fileSet = ModelFileSetResolver.Resolve(primary.RepoId, tree, primary.RepoFile, declarations);
        var known = BuildCompanionManifest(fileSet, ModelsDirectory(), primary.RepoId, revision, primary.Companions);
        if (known.Count == 0)
            return (0, 0, "No hash-verified compatible companions were found in the linked repository.");

        primary.Companions = known;
        primary.RevisionSha = revision;
        await _manifest.UpsertAsync(primary, ct);
        InvalidateModelInventory();

        var updated = 0;
        var missing = 0;
        var messages = new List<string>();
        foreach (var companion in known)
        {
            var exists = File.Exists(companion.LocalFilePath);
            if (onlyMissing && exists)
                continue;
            if (companion.RequiresUserConfirmation)
            {
                missing++;
                messages.Add($"{Path.GetFileName(companion.LocalFilePath)} has no verified compatibility evidence; browse or clear the {CompanionRoleLabelForDisplay(companion.Role)} in Services.");
                continue;
            }

            var current = await _manifest.FindAsync(companion.LocalFilePath, ct);
            var alreadyCurrent = exists && current is not null
                && string.Equals(current.RepoId, primary.RepoId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(current.RepoFile, companion.RepoFile, StringComparison.OrdinalIgnoreCase)
                && string.Equals(current.Sha256, companion.Sha256, StringComparison.OrdinalIgnoreCase);
            if (alreadyCurrent)
                continue;

            var replace = exists && allowReplaceExisting && current is not null
                && string.Equals(current.RepoId, primary.RepoId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(current.RepoFile, companion.RepoFile, StringComparison.OrdinalIgnoreCase);
            var source = fileSet.Entries.First(e => string.Equals(e.RepoPath, companion.RepoFile, StringComparison.OrdinalIgnoreCase));
            var result = await DownloadOrUpdateCompanionAsync(source, companion.LocalFilePath, primary.RepoId, revision, replace, ct);
            if (!result.Success)
            {
                missing++;
                messages.Add($"{Path.GetFileName(companion.LocalFilePath)}: {result.Message}");
                continue;
            }

            await _manifest.UpsertAsync(new ModelManifestEntry
            {
                FilePath = companion.LocalFilePath,
                RepoId = primary.RepoId,
                RepoFile = companion.RepoFile,
                RevisionSha = revision,
                Sha256 = companion.Sha256,
                SizeBytes = companion.SizeBytes ?? new FileInfo(companion.LocalFilePath).Length,
                Source = "hf-browser",
                ParentModelPath = primary.FilePath,
                CompanionRole = companion.Role
            }, ct);
            updated++;
        }

        InvalidateModelInventory();
        return (updated, missing, messages.Count == 0 ? null : string.Join("; ", messages));
    }

    [RelayCommand]
    private async Task ReacquireCompanionsAsync(ModelProfileItemViewModel? item)
    {
        if (item is null || !item.HasCompanionRepair)
            return;

        if (!item.CanReacquireCompanions)
        {
            var action = string.IsNullOrWhiteSpace(item.ManualCompanionRepairLabel)
                ? "Review the companion paths in Services."
                : item.ManualCompanionRepairLabel + ".";
            _toasts.Show("Cannot reacquire companions", "No verified compatible replacement is available. " + action, ToastKind.Warning, 8000);
            return;
        }

        var primary = await _manifest.FindAsync(item.ModelId);
        if (primary is null || string.IsNullOrWhiteSpace(primary.RepoId) || string.IsNullOrWhiteSpace(primary.RepoFile))
        {
            _toasts.Show("Cannot reacquire companions", "The model's trusted repository mapping is unavailable. Browse for a model or clear the stale path.", ToastKind.Warning, 7000);
            return;
        }

        var result = await SyncKnownCompanionsAsync(primary, allowReplaceExisting: false, onlyMissing: true);
        ForceRefresh = true;
        await RefreshAsync();
        _toasts.Show(result.Missing == 0 && result.Updated > 0 ? "Companions reacquired" : "Companion recovery incomplete",
            result.Message ?? $"{result.Updated} known companion asset(s) restored.",
            result.Missing == 0 ? ToastKind.Success : ToastKind.Warning, 8000);
    }

    /// <summary>Per-card "Update": downloads to &lt;file&gt;.update.tmp, verifies against the
    /// tree's lfs.oid captured at check time, then atomically swaps
    /// (r13 03-hugging-face.md 3.3). Refuses while the model is running or while any managed
    /// server currently running points its ModelPath at this file.</summary>
    [RelayCommand]
    private async Task UpdateModelAsync(ModelProfileItemViewModel? item)
    {
        if (item is null || item.UpdateStatus != ModelUpdateStatus.UpdateAvailable)
            return;

        if (item.IsRunning || IsModelInUseByRunningServer(item.ModelId))
        {
            _toasts.Show("Cannot update", $"{item.EffectiveName} is currently running. Stop it first.", ToastKind.Warning);
            return;
        }

        var entry = await _manifest.FindAsync(item.ModelId);
        if (entry is null || string.IsNullOrWhiteSpace(entry.PendingSha256))
        {
            _toasts.Show("Cannot update", "No pending update recorded; run \"Check for updates\" again.", ToastKind.Warning);
            return;
        }

        item.IsUpdating = true;
        var tmpPath = item.ModelId + ".update.tmp";
        try
        {
            var revision = !string.IsNullOrWhiteSpace(entry.PendingRevisionSha) ? entry.PendingRevisionSha
                : !string.IsNullOrWhiteSpace(entry.RevisionSha) ? entry.RevisionSha
                : "main";
            var url = HuggingFaceClient.ResolveDownloadUrl(entry.RepoId, entry.RepoFile, revision);
            var progress = new Progress<DownloadProgress>(p => UpdateCheckStatus = $"Downloading {item.EffectiveName}: {p.PercentComplete:0}%");
            var download = await _downloader.DownloadAsync(url, tmpPath, progress);
            if (!download.Success)
            {
                // r28 doc 03 3.3: an update is a download that also replaces a
                // file on disk, so "did that actually work" applies twice over.
                _activity.RecordSafe("models.update", entry.RepoId, ActivityOutcome.Failed,
                    $"{item.EffectiveName} update failed", download.Message);
                _toasts.Show("Update failed", download.Message, ToastKind.Warning, 7000);
                return;
            }

            var verified = await _downloader.VerifyHashAsync(tmpPath, entry.PendingSha256);
            if (!verified)
            {
                const string mismatch = "Downloaded file hash did not match the repo's recorded hash; nothing was changed.";
                _activity.RecordSafe("models.update", entry.RepoId, ActivityOutcome.Failed,
                    $"{item.EffectiveName} update failed", mismatch);
                _toasts.Show("Update failed", mismatch, ToastKind.Warning, 7000);
                return;
            }

            var swap = ModelUpdateApplier.Swap(item.ModelId, tmpPath);
            if (!swap.Success)
            {
                _activity.RecordSafe("models.update", entry.RepoId, ActivityOutcome.Failed,
                    $"{item.EffectiveName} update failed", swap.Error ?? "Unknown error during swap.");
                _toasts.Show("Update failed", swap.Error ?? "Unknown error during swap.", ToastKind.Warning, 7000);
                return;
            }

            var file = new FileInfo(item.ModelId);
            entry.Sha256 = entry.PendingSha256!;
            entry.RevisionSha = revision;
            entry.SizeBytes = entry.PendingSizeBytes ?? file.Length;
            entry.PendingSha256 = null;
            entry.PendingRevisionSha = null;
            entry.PendingSizeBytes = null;
            entry.RecordedAtUtc = DateTime.UtcNow;
            await _manifest.UpsertAsync(entry);
            InvalidateModelInventory();

            (int Updated, int Missing, string? Message)? companionResult = null;
            if (item.AutoManageCompanionAssets)
                companionResult = await SyncKnownCompanionsAsync(entry, allowReplaceExisting: true, onlyMissing: false);

            item.UpdateStatus = ModelUpdateStatus.UpToDate;
            item.RetuneRecommended = true;
            _activity.RecordSafe("models.update", entry.RepoId, ActivityOutcome.Succeeded,
                $"Updated {item.EffectiveName}",
                companionResult is { } c
                    ? $"Re-tune recommended; {c.Updated} companion asset(s) updated or restored."
                    : "Re-tune recommended; automatic companion handling is disabled.");
            var companionText = companionResult is { } result && result.Message is not null
                ? $" Companion status: {result.Message}"
                : string.Empty;
            _toasts.Show(
                companionResult is { Missing: > 0 } ? "Model updated, companions incomplete" : "Model updated",
                $"{item.EffectiveName} was updated. Re-tune recommended (the file changed size/mtime).{companionText}",
                companionResult is { Missing: > 0 } ? ToastKind.Warning : ToastKind.Success, 7000);
        }
        catch (Exception ex)
        {
            _activity.RecordSafe("models.update", entry.RepoId, ActivityOutcome.Failed,
                $"{item.EffectiveName} update failed", ex.Message);
            _toasts.Show("Update failed", ex.Message, ToastKind.Warning, 7000);
        }
        finally
        {
            if (File.Exists(tmpPath))
            {
                try { File.Delete(tmpPath); } catch { }
            }
            item.IsUpdating = false;
        }
    }

    // ── r13 03-hugging-face.md 3.4: "Get models" browser ──────────────────────────────────
    [ObservableProperty] private bool _isHfBrowserExpanded;
    [ObservableProperty] private string _hfSearchQuery = string.Empty;
    [ObservableProperty] private bool _isSearchingHf;
    [ObservableProperty] private bool _isLoadingHfFiles;
    [ObservableProperty] private string _hfBrowserStatus = string.Empty;
    [ObservableProperty] private HfRepoResultViewModel? _selectedHfRepo;

    public UiBoundCollection<HfRepoResultViewModel> HfSearchResults { get; } = [];
    public UiBoundCollection<HfFileResultViewModel> HfFiles { get; } = [];

    [RelayCommand]
    private async Task SearchHuggingFaceAsync()
    {
        if (string.IsNullOrWhiteSpace(HfSearchQuery))
            return;

        CancelHfSelection();
        IsSearchingHf = true;
        HfBrowserStatus = string.Empty;
        HfFiles.Clear();
        SelectedHfRepo = null;
        try
        {
            var results = await _hf.SearchAsync(HfSearchQuery.Trim());
            HfSearchResults.Clear();
            foreach (var r in results)
                HfSearchResults.Add(new HfRepoResultViewModel(r.RepoId, r.Downloads));
            HfBrowserStatus = results.Count == 0 ? "No GGUF repos matched that search." : $"{results.Count} repo(s) found.";
        }
        catch (Exception ex)
        {
            HfBrowserStatus = ex.Message;
        }
        finally
        {
            IsSearchingHf = false;
        }
    }

    [RelayCommand]
    private async Task SelectHfRepoAsync(HfRepoResultViewModel? repo)
    {
        if (repo is null)
            return;

        var selectionCts = new CancellationTokenSource();
        var previousCts = Interlocked.Exchange(ref _hfSelectionCts, selectionCts);
        try { previousCts?.Cancel(); }
        catch (ObjectDisposedException) { }
        previousCts?.Dispose();
        var generation = Interlocked.Increment(ref _hfSelectionGeneration);
        try
        {
            await SelectHfRepoCoreAsync(repo, selectionCts.Token, generation);
        }
        catch (OperationCanceledException) when (
            selectionCts.IsCancellationRequested
            || generation != Interlocked.Read(ref _hfSelectionGeneration))
        {
            // Selection cancellation is an expected replacement/navigation
            // event. AsyncRelayCommand must not surface it as an unhandled UI
            // failure, while an unrelated OperationCanceledException still
            // propagates for diagnosis.
        }
        finally
        {
            if (ReferenceEquals(Interlocked.CompareExchange(ref _hfSelectionCts, null, selectionCts), selectionCts))
                selectionCts.Dispose();
        }
    }

    private void CancelHfSelection()
    {
        Interlocked.Increment(ref _hfSelectionGeneration);
        try { _hfSelectionCts?.Cancel(); }
        catch (ObjectDisposedException) { }
        IsLoadingHfFiles = false;
    }

    /// <summary>
    /// Stops repository inspection when the Models panel is no longer visible.
    /// The generation increment also makes late metadata/artwork results stale.
    /// </summary>
    public void CancelHuggingFaceSelection() => CancelHfSelection();
}
