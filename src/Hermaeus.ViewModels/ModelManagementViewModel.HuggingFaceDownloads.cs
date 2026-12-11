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
    private async Task SelectHfRepoCoreAsync(HfRepoResultViewModel repo, CancellationToken ct, long generation)
    {
        SelectedHfRepo = repo;
        repo.SetArtworkLoading();
        HfFiles.Clear();
        IsLoadingHfFiles = true;
        HfBrowserStatus = $"Checking {repo.RepoId} and calculating fit...";
        try
        {
            ct.ThrowIfCancellationRequested();
            var card = await _hf.GetModelCardAsync(repo.RepoId, ct);
            ct.ThrowIfCancellationRequested();
            repo.RevisionSha = card?.Sha ?? string.Empty;
            var revision = string.IsNullOrWhiteSpace(repo.RevisionSha) ? "main" : repo.RevisionSha;
            var tree = await _hf.GetTreeAsync(repo.RepoId, revision, ct);
            ct.ThrowIfCancellationRequested();
            repo.License = card?.License ?? "unknown";
            var authorAvatarUrl = card is null
                ? null
                : await _hf.GetAuthorAvatarUrlAsync(ResolveHfPublisher(repo.RepoId, card.Author), ct);
            ct.ThrowIfCancellationRequested();

            if (tree is null)
            {
                HfBrowserStatus = $"Could not load the file list for {repo.RepoId}.";
                return;
            }

            var artworkTask = card is null
                ? Task.FromResult(new HfArtworkResult(
                    HfArtworkState.Invalid, null, null, null, 0, 0, 0, null,
                    "card_unavailable", string.Empty))
                : _artwork.FetchAsync(
                    repo.RepoId,
                    card,
                    tree,
                    HuggingFaceArtworkCache.ResolveRoot(SettingsService.ResolveDataRoot(_settings.Settings)),
                    authorAvatarUrl,
                    ct);
            _ = PublishHfArtworkAsync(repo, generation, artworkTask, ct);

            var hardware = await _system.GetHardwareProfileAsync();
            ct.ThrowIfCancellationRequested();
            var layout = LocalAiAssetLocator.Detect(_settings.Settings.DataManagement.LocalAiAssetsRoot);
            var modelsDir = string.IsNullOrWhiteSpace(layout.ModelsDirectory)
                ? Path.Combine(_settings.Settings.DataManagement.LocalAiAssetsRoot, "Models")
                : layout.ModelsDirectory;
            var ggufEntries = tree.Where(e => e.Path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)).ToList();

            // r27 04 4.1: a sharded model is listed once, as its first shard,
            // and downloads as a set. It used to be hidden outright, because a
            // single shard is a model that will not load.
            var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var shardedSets = 0;
            var manifestEntries = await _manifest.LoadAsync();
            ct.ThrowIfCancellationRequested();
            var modelEntries = ggufEntries
                .Where(entry =>
                {
                    var name = System.IO.Path.GetFileName(entry.Path);
                    return !name.StartsWith("mmproj-", StringComparison.OrdinalIgnoreCase)
                        && !name.StartsWith("mtp-", StringComparison.OrdinalIgnoreCase);
                })
                .ToList();

            // Show every known model variant immediately. Metadata and
            // companion checks are independent network work, so one slow or
            // unavailable variant must not hold the rest of the repo hostage.
            var rows = new Dictionary<string, HfFileResultViewModel>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in modelEntries)
            {
                var row = new HfFileResultViewModel(
                    repo.RepoId,
                    entry.Path,
                    entry.SizeBytes,
                    entry.LfsSha256,
                    ModelFitTier.Unknown,
                    "Compatibility check pending.",
                    revisionSha: revision)
                {
                    IsChecking = true
                };
                rows[entry.Path] = row;
                HfFiles.Add(row);
            }
            if (repo.HasArtwork)
            {
                foreach (var row in HfFiles)
                    row.ApplyArtwork(repo.ArtworkPath, repo.ArtworkState, repo.ArtworkSource);
            }

            var enrichments = modelEntries.Select(async entry =>
            {
                try
                {
                    var modelMetadata = await _hf.GetGgufMetadataAsync(repo.RepoId, entry.Path, entry.LfsSha256, revision, ct);
                    ct.ThrowIfCancellationRequested();
                    var companionDeclarations = await _hf.ResolveCompanionDeclarationsAsync(
                        repo.RepoId, tree, entry.Path, modelMetadata, revision, ct);
                    ct.ThrowIfCancellationRequested();
                    var fileSet = ModelFileSetResolver.Resolve(repo.RepoId, tree, entry.Path, companionDeclarations);
                    var setBytes = fileSet.Entries
                        .Where(e => e.Role is ModelFileRole.Model or ModelFileRole.Shard)
                        .Sum(e => e.SizeBytes ?? 0);
                    var fit = ModelFitPredictor.EstimatePreDownload(setBytes, hardware);
                    fit = fit with { Reason = $"Pre-download estimate: {fit.Reason}" };
                    return (entry.Path, FileSet: (ModelFileSet?)fileSet, Fit: (ModelFitResult?)fit, Error: (string?)null);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    return (entry.Path, FileSet: (ModelFileSet?)null, Fit: (ModelFitResult?)null, Error: ex.Message);
                }
            }).ToList();

            while (enrichments.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var completed = await Task.WhenAny(enrichments);
                enrichments.Remove(completed);
                var result = await completed;
                var row = rows[result.Path];
                if (result.FileSet is { } fileSet && result.Fit is { } fit)
                    row.ApplyResolvedDetails(fileSet, fit.Tier, fit.Reason, revision, modelsDir, manifestEntries);
                else
                    row.MarkCheckUnavailable(result.Error);
            }

            foreach (var entry in modelEntries)
            {
                ct.ThrowIfCancellationRequested();
                var row = rows[entry.Path];
                var modelMembers = row.FileSet.Entries
                    .Where(e => e.Role is ModelFileRole.Model or ModelFileRole.Shard)
                    .Select(e => e.RepoPath)
                    .ToList();
                if (modelMembers.Any(listed.Contains))
                {
                    HfFiles.Remove(row);
                    continue;
                }

                foreach (var member in modelMembers)
                    listed.Add(member);
                if (row.IsSharded)
                    shardedSets++;
            }

            HfBrowserStatus = shardedSets > 0
                ? $"{HfFiles.Count} GGUF model(s) found, {shardedSets} of them sharded; each downloads as a complete set."
                : $"{HfFiles.Count} GGUF file(s) found.";
        }
        finally
        {
            if (IsCurrentHfSelection(repo, generation))
                IsLoadingHfFiles = false;
        }
    }

    private async Task PublishHfArtworkAsync(
        HfRepoResultViewModel repo,
        long generation,
        Task<HfArtworkResult> artworkTask,
        CancellationToken ct)
    {
        try
        {
            await Task.Yield();
            var result = await artworkTask;
            ct.ThrowIfCancellationRequested();
            if (!IsCurrentHfSelection(repo, generation))
                return;
            repo.ApplyArtwork(result);
            foreach (var file in HfFiles)
                file.ApplyArtwork(result);
            RecordArtworkOutcome(repo.RepoId, repo.RevisionSha, result);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (IsCurrentHfSelection(repo, generation))
            {
                repo.ApplyArtwork(new HfArtworkResult(
                    HfArtworkState.Unavailable, null, null, null, 0, 0, 0, null,
                    "artwork_error", string.Empty));
                RecordArtworkFailure(repo.RepoId, repo.RevisionSha, ex);
            }
        }
    }

    private bool IsCurrentHfSelection(HfRepoResultViewModel repo, long generation) =>
        ReferenceEquals(SelectedHfRepo, repo) && Interlocked.Read(ref _hfSelectionGeneration) == generation;

    [RelayCommand]
    private async Task DownloadHfFileAsync(HfFileResultViewModel? file)
    {
        if (file is null)
            return;

        var layout = LocalAiAssetLocator.Detect(_settings.Settings.DataManagement.LocalAiAssetsRoot);
        var modelsDir = string.IsNullOrWhiteSpace(layout.ModelsDirectory)
            ? Path.Combine(_settings.Settings.DataManagement.LocalAiAssetsRoot, "Models")
            : layout.ModelsDirectory;

        // The whole explicitly mapped file set, not only the file that was
        // clicked. Shards are required; trusted companion mappings are optional.
        var entries = file.SelectedEntries();
        var planned = new List<(ModelFileSetEntry Entry, string Destination)>();
        foreach (var entry in entries)
        {
            var (destination, collides) = HuggingFaceBrowserSupport.PlanDestination(modelsDir, entry.RepoPath, file.RepoId);
            if (collides)
            {
                _toasts.Show("Cannot download",
                    $"{entry.FileName} already exists at the destination. Nothing was overwritten.", ToastKind.Warning, 7000);
                return;
            }

            planned.Add((entry, destination));
        }

        if (planned.Count == 0)
            return;

        file.IsDownloading = true;
        file.DownloadState = HfDownloadState.Downloading;
        // r28 doc 03 3.3: a download is one of the four sources r24 named and
        // never wired. r27 made it a file set, so a partial set is Partial and
        // the reason names what is missing.
        _activity.RecordSafe("models.download", file.RepoId, ActivityOutcome.Running,
            $"Downloading {file.FileName}", planned.Count == 1 ? string.Empty : $"{planned.Count} files");
        try
        {
            // Progress is reported across the set, so a three-shard download
            // does not appear to finish three times.
            var totalBytes = planned.Sum(p => p.Entry.SizeBytes ?? 0);
            long completedBytes = 0;
            var missing = new List<string>();
            var savedCount = 0;
            var primaryDestination = planned.First(p => p.Entry.Role == ModelFileRole.Model).Destination;
            var downloadRevision = string.IsNullOrWhiteSpace(file.RevisionSha) ? "main" : file.RevisionSha;

            foreach (var (entry, destination) in planned)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                var entryBytes = entry.SizeBytes ?? 0;
                var carried = completedBytes;
                var url = HuggingFaceClient.ResolveDownloadUrl(file.RepoId, entry.RepoPath, downloadRevision);
                var progress = new Progress<DownloadProgress>(p =>
                    file.DownloadPercent = totalBytes > 0
                        ? Math.Clamp((carried + (entryBytes * p.PercentComplete / 100d)) / totalBytes * 100d, 0, 100)
                        : p.PercentComplete);

                var download = await _downloader.DownloadAsync(url, destination, progress);
                if (!download.Success)
                {
                    // A partial failure leaves what succeeded on disk: a 4 GB
                    // shard that downloaded correctly should not be deleted
                    // because a 60 MB companion failed.
                    missing.Add($"{entry.FileName} ({download.Message})");
                    completedBytes += entryBytes;
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(entry.LfsSha256))
                {
                    var verified = await _downloader.VerifyHashAsync(destination, entry.LfsSha256);
                    if (!verified)
                    {
                        // Deletes only the file that failed, never the set.
                        try { File.Delete(destination); } catch { }
                        missing.Add($"{entry.FileName} (hash verification failed; the file was removed)");
                        completedBytes += entryBytes;
                        continue;
                    }
                }

                await _manifest.UpsertAsync(new ModelManifestEntry
                {
                    FilePath = destination,
                    RepoId = file.RepoId,
                    RepoFile = entry.RepoPath,
                    RevisionSha = downloadRevision,
                    Sha256 = entry.LfsSha256 ?? string.Empty,
                    SizeBytes = new FileInfo(destination).Length,
                    Source = "hf-browser",
                    ParentModelPath = entry.Role is ModelFileRole.Projector or ModelFileRole.DraftHead ? primaryDestination : string.Empty,
                    CompanionRole = entry.Role switch
                    {
                        ModelFileRole.Projector => "projector",
                        ModelFileRole.DraftHead => "draft_head",
                        _ => string.Empty
                    }
                });

                savedCount++;
                completedBytes += entryBytes;
            }

            var primaryEntry = await _manifest.FindAsync(primaryDestination);
            if (primaryEntry is not null)
            {
                primaryEntry.Companions = file.FileSet.Entries
                    .Where(e => e.Role is ModelFileRole.Projector or ModelFileRole.DraftHead)
                    .Select(e => new ModelCompanionManifestEntry
                    {
                        LocalFilePath = HuggingFaceBrowserSupport.PlanDestination(modelsDir, e.RepoPath, file.RepoId).DestinationPath,
                        RepoFile = e.RepoPath,
                        RevisionSha = downloadRevision,
                        Role = e.Role == ModelFileRole.Projector ? "projector" : "draft_head",
                        Sha256 = e.LfsSha256 ?? string.Empty,
                        SizeBytes = e.SizeBytes,
                        RequiresUserConfirmation = !file.SelectedEntries().Any(selected =>
                            string.Equals(selected.RepoPath, e.RepoPath, StringComparison.OrdinalIgnoreCase))
                    })
                    .ToList();
                await _manifest.UpsertAsync(primaryEntry);

                var profile = _profiles.GetOrCreate(primaryDestination, "local GGUF");
                profile.AutoManageCompanionAssets = file.FileSet.Optional.Count == 0
                    || file.SelectedEntries().Count(e => e.Role is ModelFileRole.Projector or ModelFileRole.DraftHead)
                       == file.FileSet.Optional.Count;
                await _profiles.SaveAsync(profile);
            }

            if (missing.Count > 0)
            {
                _toasts.Show(savedCount > 0 ? "Download incomplete" : "Download failed",
                    $"{savedCount} of {planned.Count} file(s) saved. Missing: {string.Join("; ", missing)}",
                    ToastKind.Warning, 9000);
                _activity.RecordSafe("models.download", file.RepoId,
                    savedCount > 0 ? ActivityOutcome.Partial : ActivityOutcome.Failed,
                    $"{file.FileName} download {(savedCount > 0 ? "incomplete" : "failed")}",
                    $"{savedCount} of {planned.Count} file(s) saved. Missing: {string.Join("; ", missing)}");
            }
            else
            {
                var folder = Path.GetDirectoryName(planned[0].Destination);
                _activity.RecordSafe("models.download", file.RepoId, ActivityOutcome.Succeeded,
                    $"Downloaded {file.FileName}",
                    planned.Count == 1 ? string.Empty : $"{planned.Count} files");
                _toasts.Show("Download complete",
                    planned.Count == 1
                        ? $"{file.FileName} saved to {planned[0].Destination}."
                        : $"{planned.Count} files saved to {folder}.",
                    ToastKind.Success);
            }

            ForceRefresh = true;
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            _activity.RecordSafe("models.download", file.RepoId, ActivityOutcome.Failed,
                $"{file.FileName} download failed", ex.Message);
            _toasts.Show("Download failed", ex.Message, ToastKind.Warning, 7000);
        }
        finally
        {
            file.IsDownloading = false;
            file.UpdateDownloadState(modelsDir, await _manifest.LoadAsync());
        }
    }
}
