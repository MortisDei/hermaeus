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
    private HashSet<string> ConfiguredEmbeddingPaths()
    {
        var paths = new HashSet<string>(ModelPathSafety.LocalPathComparer);
        foreach (var server in _settings.Settings.ManagedServers.Where(server =>
                     server.EmbeddingsMode && !string.IsNullOrWhiteSpace(server.ModelPath)))
        {
            try { paths.Add(Path.GetFullPath(server.ModelPath.Trim())); }
            catch (ArgumentException) { }
            catch (NotSupportedException) { }
        }
        return paths;
    }

    private static ModelManifestEntry? FindManifestEntry(
        IReadOnlyList<ModelManifestEntry> entries,
        string modelPath)
    {
        try
        {
            var normalized = Path.GetFullPath(modelPath);
            return entries.FirstOrDefault(e => ModelPathSafety.AreSameLocalPath(e.FilePath, normalized));
        }
        catch (ArgumentException) { return null; }
        catch (NotSupportedException) { return null; }
    }

    private ModelCatalogRole ClassifyCatalogRole(
        LlmModel model,
        GgufModelInfo? info,
        HashSet<string> embeddingPaths,
        string rerankerPath)
    {
        if (string.Equals(model.ProviderTag, "reranker", StringComparison.OrdinalIgnoreCase)
            || string.Equals(model.Id, rerankerPath, StringComparison.OrdinalIgnoreCase))
            return ModelCatalogRole.Reranker;

        if (IsConfiguredEmbeddingModel(model, embeddingPaths))
            return ModelCatalogRole.Embedding;

        if (IsKnownEmbeddingArchitecture(info?.Architecture))
            return ModelCatalogRole.Embedding;

        if (string.Equals(model.ProviderTag, "llama.cpp", StringComparison.OrdinalIgnoreCase)
            || string.Equals(model.ProviderTag, "ollama", StringComparison.OrdinalIgnoreCase)
            || string.Equals(model.ProviderTag, "openai", StringComparison.OrdinalIgnoreCase))
            return ModelCatalogRole.ChatGeneration;

        return info is null ? ModelCatalogRole.Unknown : ModelCatalogRole.ChatGeneration;
    }

    private bool IsConfiguredEmbeddingModel(LlmModel model, HashSet<string> embeddingPaths)
    {
        try
        {
            if (embeddingPaths.Contains(Path.GetFullPath(model.Id)))
                return true;
        }
        catch (ArgumentException) { }

        var configuredName = _settings.Settings.Rag.EmbeddingModel.Trim();
        return configuredName.Length > 0
            && (string.Equals(model.Id, configuredName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(model.Name, configuredName, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsKnownEmbeddingArchitecture(string? architecture) =>
        architecture?.Trim().ToLowerInvariant() is
            "bert" or "nomic-bert" or "jina-bert-v2" or "roberta" or "xlm-roberta";

    [RelayCommand]
    private async Task SaveProfileAsync(ModelProfileItemViewModel? item)
    {
        if (item is null) return;

        var wasAutoManagingCompanions = _profiles.Get(item.ModelId)?.AutoManageCompanionAssets ?? true;
        if (wasAutoManagingCompanions && !item.AutoManageCompanionAssets)
        {
            var existing = await _manifest.FindAsync(item.ModelId);
            var companionFiles = existing?.Companions
                .Select(c => c.LocalFilePath)
                .Where(File.Exists)
                .ToList() ?? [];
            ModelDeletionPlan? removalPlan = null;
            var removalError = string.Empty;
            var removalPlanValid = companionFiles.Count > 0
                && ModelDeletionService.TryPlanFiles(
                    item.ModelId,
                    companionFiles,
                    _settings.Settings.DataManagement.LocalAiAssetsRoot,
                    $"Companion files for {item.EffectiveName}:\n{string.Join("\n", companionFiles)}",
                    out removalPlan,
                    out removalError);
            if (removalPlanValid)
            {
                var choice = RequestCompanionDisableConfirmation is null
                    ? CompanionDisableChoice.KeepFiles
                    : await RequestCompanionDisableConfirmation(removalPlan!);
                if (choice == CompanionDisableChoice.Cancel)
                {
                    item.AutoManageCompanionAssets = true;
                    return;
                }

                if (choice == CompanionDisableChoice.RemoveFiles)
                {
                    var remaining = ModelDeletionService.DeleteExact(removalPlan!);
                    if (remaining.Count > 0)
                    {
                        _toasts.Show("Companion removal incomplete", string.Join(", ", remaining), ToastKind.Warning, 7000);
                        return;
                    }

                    foreach (var file in companionFiles)
                        await _manifest.RemoveAsync(file);
                    InvalidateModelInventory();
                }
            }
            else if (companionFiles.Count > 0 && !string.IsNullOrWhiteSpace(removalError))
            {
                _toasts.Show("Cannot change companion policy", removalError, ToastKind.Warning, 7000);
                return;
            }
        }

        item.ApplyTuneProfileChanges();
        await _profiles.SaveAsync(item.ToProfile());
        item.ApplySavedState();
        lock (_modelCacheLock)
            _profiles.ApplyProfiles(_modelCache);
        _toasts.Show("Model profile saved", $"Updated metadata for {item.EffectiveName}.", ToastKind.Success);
    }

    [RelayCommand]
    private async Task ResetProfileAsync(ModelProfileItemViewModel? item)
    {
        if (item is null) return;

        await _profiles.ResetAsync(item.ModelId);
        item.Reset();
        lock (_modelCacheLock)
            _profiles.ApplyProfiles(_modelCache);
        _toasts.Show("Model profile reset", $"Hermaeus metadata for {item.RawName} was cleared.", ToastKind.Info);
    }

    [RelayCommand]
    private async Task DeleteModelAsync(ModelProfileItemViewModel? item)
    {
        if (item is null || !item.IsLocalGguf) return;
        var running = _services.Servers.Any(s => s.IsRunning && ModelPathSafety.AreSameLocalPath(s.ModelPath, item.ModelId));
        if (!ModelDeletionService.TryPlan(item.ModelId, _settings.Settings.DataManagement.LocalAiAssetsRoot, running, out var plan, out var error))
        {
            _toasts.Show("Cannot delete model", error, ToastKind.Warning, 7000);
            return;
        }
        if (RequestDeleteModelConfirmation is null || !await RequestDeleteModelConfirmation(plan!)) return;
        var remaining = ModelDeletionService.DeleteExact(plan!);
        if (remaining.Count > 0)
        {
            _toasts.Show("Delete incomplete", $"Some files remain: {string.Join(", ", remaining)}", ToastKind.Warning, 8000);
            return;
        }
        await _manifest.RemoveAsync(item.ModelId);
        InvalidateModelInventory();
        _settings.Settings.ModelProfiles.RemoveAll(p => ModelPathSafety.AreSameLocalPath(p.ModelId, item.ModelId));
        foreach (var server in _settings.Settings.ManagedServers.Where(s => ModelPathSafety.AreSameLocalPath(s.ModelPath, item.ModelId)))
            server.ModelPath = string.Empty;
        await _settings.SaveAsync();
        ForceRefresh = true;
        await RefreshAsync();
        _toasts.Show("Model deleted", $"Removed {item.RawName}.", ToastKind.Info);
    }

    private static void ApplyFit(ModelProfileItemViewModel item, long sizeBytes, HardwareProfile hardware, GgufModelInfo? info, int contextSize, string? kvCacheType = null)
    {
        if (info is null)
        {
            var estimate = ModelFitPredictor.EstimatePreDownload(sizeBytes, hardware);
            item.FitTier = estimate.Tier;
            item.FitReason = $"Pre-download estimate: {estimate.Reason}";
            return;
        }

        var cacheType = string.IsNullOrWhiteSpace(kvCacheType) ? "f16" : kvCacheType;
        var prediction = ModelFitPredictor.Predict(new ModelFitPredictionRequest(
            Fingerprint: null,
            ModelFileBytes: sizeBytes,
            ContextSize: Math.Max(1, contextSize),
            GpuLayers: -1,
            Slots: 1,
            KvCacheTypeK: cacheType,
            KvCacheTypeV: cacheType,
            KvCacheTypeKState: CapabilityState.Available,
            KvCacheTypeVState: CapabilityState.Available,
            SwaFull: false,
            CpuMoeLayers: 0,
            Hardware: hardware,
            Companions: []), info);
        item.FitTier = prediction.Tier;
        item.FitReason = $"Detailed prediction: {ModelFitPredictor.FormatBreakdown(prediction)}";
    }

    private static bool SameLocalModelIdentity(string reportedId, string localPath)
    {
        if (string.Equals(reportedId, localPath, ModelPathSafety.LocalPathComparison))
            return true;

        if (!reportedId.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
            return false;

        return ModelPathSafety.AreSameLocalPath(reportedId, localPath);
    }

    /// <summary>Restores the update chip's last-known state from the manifest across a
    /// refresh; only models with a manifest entry carrying a RepoId participate at all -
    /// everything else shows nothing (r13 03-hugging-face.md 3.2).</summary>
    private static bool IsVerifiedManifest(ModelManifestEntry? entry)
    {
        if (entry is null
            || string.IsNullOrWhiteSpace(entry.FilePath)
            || string.IsNullOrWhiteSpace(entry.RepoId)
            || string.IsNullOrWhiteSpace(entry.RevisionSha)
            || !HuggingFaceArtworkService.IsRepoId(entry.RepoId)
            || !HuggingFaceArtworkService.IsImmutableRevision(entry.RevisionSha)
            || string.IsNullOrWhiteSpace(entry.Sha256)
            || entry.Sha256.Length != 64
            || !entry.Sha256.All(Uri.IsHexDigit))
            return false;
        try
        {
            return File.Exists(entry.FilePath)
                && new FileInfo(entry.FilePath).Length == entry.SizeBytes;
        }
        catch
        {
            return false;
        }
    }

    private static string? ResolveHfPublisher(string repoId, string? author)
    {
        if (!string.IsNullOrWhiteSpace(author)
            && !author.Contains('/', StringComparison.Ordinal)
            && !author.Any(char.IsControl)
            && !string.Equals(author, ".", StringComparison.Ordinal)
            && !string.Equals(author, "..", StringComparison.Ordinal))
            return author.Trim();

        var owner = repoId.Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return string.IsNullOrWhiteSpace(owner) ? null : owner;
    }

    private static void ApplyManifestState(ModelProfileItemViewModel item, IReadOnlyList<ModelManifestEntry> manifestEntries)
    {
        var entry = FindManifestEntry(manifestEntries, item.ModelId);
        if (entry is null || string.IsNullOrWhiteSpace(entry.RepoId))
        {
            item.RepoId = string.Empty;
            item.UpdateStatus = ModelUpdateStatus.NotLinked;
            item.HasMissingCompanions = false;
            item.HasStaleCompanions = false;
            item.HasVerifiedCompanionReplacement = false;
            item.CompanionStatus = string.Empty;
            item.ManualCompanionRepairLabel = string.Empty;
            item.ApplyCompanionDetails(null);
            return;
        }

        item.RepoId = entry.RepoId;
        item.UpdateStatus = entry.NoLongerPublished
            ? ModelUpdateStatus.NoLongerPublished
            : entry.HasPendingUpdate
                ? ModelUpdateStatus.UpdateAvailable
                : entry.LastCheckedAtUtc is not null
                    ? ModelUpdateStatus.UpToDate
                    : ModelUpdateStatus.NotLinked; // linked but never checked yet

        item.ApplyCompanionDetails(entry);
        ApplyCompanionState(item, entry);
    }

    private static void ApplyCompanionState(ModelProfileItemViewModel item, ModelManifestEntry entry)
    {
        var missing = new List<string>();
        var stale = new List<string>();
        var repairable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var manualRoles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var companion in entry.Companions.Where(c => !string.IsNullOrWhiteSpace(c.LocalFilePath)))
        {
            var localPath = companion.LocalFilePath;
            if (!File.Exists(localPath))
            {
                missing.Add(Path.GetFileName(localPath));
            }
            else if (companion.SizeBytes is > 0)
            {
                try
                {
                    if (new FileInfo(localPath).Length != companion.SizeBytes.Value)
                        stale.Add(Path.GetFileName(localPath));
                }
                catch (IOException)
                {
                    stale.Add(Path.GetFileName(localPath));
                }
                catch (UnauthorizedAccessException)
                {
                    stale.Add(Path.GetFileName(localPath));
                }
            }

            if (missing.Contains(Path.GetFileName(localPath), StringComparer.OrdinalIgnoreCase)
                || stale.Contains(Path.GetFileName(localPath), StringComparer.OrdinalIgnoreCase))
            {
                if (HasVerifiedCompanionMetadata(entry, companion))
                    repairable.Add(companion.LocalFilePath);
                else
                    manualRoles.Add(CompanionRoleLabelForDisplay(companion.Role));
            }
        }

        item.HasMissingCompanions = missing.Count > 0;
        item.HasStaleCompanions = stale.Count > 0;
        item.HasVerifiedCompanionReplacement = repairable.Count > 0;
        item.ManualCompanionRepairLabel = manualRoles.Count == 0
            ? string.Empty
            : $"Open Services to browse or clear {string.Join(" and ", manualRoles)}";

        var repairDetails = missing
            .Select(name => $"{name} (missing)")
            .Concat(stale.Select(name => $"{name} (changed)"))
            .ToList();
        if (repairDetails.Count == 0)
        {
            item.CompanionStatus = entry.Companions.Count > 0 ? "Known companions present" : string.Empty;
        }
        else if (item.HasVerifiedCompanionReplacement)
        {
            item.CompanionStatus = $"Companion repair needed: {string.Join(", ", repairDetails)}. Verified compatible replacement available; choose Reacquire known companions."
                + (manualRoles.Count == 0 ? string.Empty : $" Remaining manual repair: browse or clear {string.Join(" and ", manualRoles)} in Services.");
        }
        else
        {
            item.CompanionStatus = $"Companion repair needed: {string.Join(", ", repairDetails)}. No verified replacement is available for {string.Join(" and ", manualRoles)}; browse or clear it in Services.";
        }
    }

    internal static string CompanionRoleLabelForDisplay(string role) => role.Trim().ToLowerInvariant() switch
    {
        "projector" => "projector",
        "draft_head" => "MTP draft head",
        _ => string.IsNullOrWhiteSpace(role) ? "companion" : role.Trim()
    };

    private static bool HasVerifiedCompanionMetadata(ModelManifestEntry primary, ModelCompanionManifestEntry companion) =>
        !companion.RequiresUserConfirmation
        && !string.IsNullOrWhiteSpace(primary.RepoId)
        && !string.IsNullOrWhiteSpace(companion.RepoFile)
        && IsSha256(companion.Sha256)
        && (!string.IsNullOrWhiteSpace(companion.RevisionSha) || !string.IsNullOrWhiteSpace(primary.RevisionSha));

    private static bool IsSha256(string? value) =>
        value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private void RefreshTuneSummary(ModelProfileItemViewModel item)
    {
        var profile = LlamaTuneProfileStore.Find(_settings.Settings, item.ModelId);
        item.SetTuneProfile(profile);
        item.TuneSummary = profile is null
            ? string.Empty
            : profile.TotalLayers is int total
                ? $"{profile.GpuLayers}/{total} GPU layers, {profile.Threads} threads, context {profile.ContextSize:N0}"
                : $"{profile.GpuLayers} GPU layers, {profile.Threads} threads, context {profile.ContextSize:N0}";
    }

    /// <summary>The first managed llama-server entry whose ExecutablePath actually resolves
    /// (r11 ExecutableResolver), used to probe local GGUFs that aren't attached to any server
    /// row yet. Null when nothing is configured, so callers can ask the user to set one up
    /// on the Services page (r13 02-model-library.md 2.3).</summary>
    private string? ResolveManagedExecutable()
    {
        foreach (var server in _settings.Settings.ManagedServers)
        {
            if (string.IsNullOrWhiteSpace(server.ExecutablePath))
                continue;
            var resolution = ExecutableResolver.Resolve(server.ExecutablePath, "llama-server");
            if (resolution.Success)
                return resolution.Path;
        }
        return null;
    }

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private int ResolveProbeContextSize(ModelProfileItemViewModel item, LlamaTuneProfile? existing) =>
        existing?.ContextSize > 0
            ? existing.ContextSize
            : item.DefaultContextSize ?? (_settings.Settings.ManagedServers.FirstOrDefault()?.ContextSize ?? 4096);

    private async Task<HardwareProfile> GetHardwareProfileAsync(CancellationToken ct)
    {
        _hardwareProfile ??= await _system.GetHardwareProfileAsync(ct);
        return _hardwareProfile;
    }

    private ServerConfig BuildModelTuneProbe(
        ModelProfileItemViewModel item,
        string executable,
        int contextSize)
    {
        var draft = item.Companions.FirstOrDefault(companion => companion.IsVerifiedDraftHead);
        var projector = item.Companions.FirstOrDefault(companion => companion.IsVerifiedProjector);
        return new ServerConfig
        {
            Id = $"model-tune-{Guid.NewGuid():N}",
            Name = $"Auto-tune {item.EffectiveName}",
            ExecutablePath = executable,
            ModelPath = item.ModelId,
            MmprojPath = projector?.LocalFilePath ?? string.Empty,
            UseProjector = projector is not null,
            Port = GetFreePort(),
            ContextSize = contextSize,
            EmbeddingsMode = false,
            AutoStart = false,
            Speculative = draft is null
                ? new SpeculativeDecodingConfig()
                : new SpeculativeDecodingConfig
                {
                    Types = ["draft-mtp"],
                    DraftModelPath = draft.LocalFilePath
                }
        };
    }

    private async Task<T> RunWithRunningServersSuspendedAsync<T>(
        Func<Task<T>> operation,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(operation);

        var serverIds = _services.Servers.Select(server => server.Id).ToArray();
        var suspended = await _services.SuspendRunningServersAsync(serverIds);
        Exception? operationFailure = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            return await operation();
        }
        catch (Exception ex)
        {
            operationFailure = ex;
            throw;
        }
        finally
        {
            try
            {
                await _services.RestartServersAsync(suspended);
            }
            catch (Exception restoreFailure)
            {
                if (operationFailure is null)
                    throw;

                throw new AggregateException(
                    "Auto-tune failed and the previously running managed servers could not all be restored.",
                    operationFailure,
                    restoreFailure);
            }
        }
    }
}
