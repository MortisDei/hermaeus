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

public partial class ModelManagementViewModel : ObservableObject
{
    private readonly ILlmService _llm;
    private readonly ModelProfileService _profiles;
    private readonly IToastService _toasts;
    private readonly ISettingsService _settings;
    private readonly ISystemInfoService _system;
    private readonly ServicesViewModel _services;
    private readonly ModelManifestStore _manifest;
    private readonly HuggingFaceClient _hf;
    private readonly HuggingFaceArtworkService _artwork;
    private readonly ModelDownloadService _downloader;
    private readonly ModelInventoryService _inventory;
    private readonly IManagedRuntimeTuningService? _runtimeTuning;
    private readonly IActivityRecorder? _activity;
    private readonly IRuntimeLogService? _runtimeLogs;
    private long _lastRefreshUtcTicks = DateTime.MinValue.Ticks;
    private readonly List<LlmModel> _modelCache = [];
    private readonly object _modelCacheLock = new();
    private readonly List<ModelProfileItemViewModel> _allModels = [];
    private readonly HashSet<string> _reportedArtworkOutcomes = new(StringComparer.Ordinal);
    private readonly object _artworkReportLock = new();
    private HardwareProfile? _hardwareProfile;
    private CancellationTokenSource? _hfSelectionCts;
    private long _hfSelectionGeneration;

    /// <summary>The (possibly filtered) rows shown in the list. Filtering narrows this
    /// from <see cref="_allModels"/> without a refetch (r13 02-model-library.md 2.1).</summary>
    public UiBoundCollection<ModelProfileItemViewModel> Models { get; } = [];

    /// <summary>
    /// The catalog is grouped by intended use. The flat <see cref="Models"/>
    /// collection remains for callers and tests, while the view binds to these
    /// sections so embedding and reranker assets are not mistaken for chat
    /// models.
    /// </summary>
    public UiBoundCollection<ModelCatalogSectionViewModel> ModelSections { get; } = [];

    [ObservableProperty] private bool   _isLoading;
    [ObservableProperty] private string _statusMessage = string.Empty;
    [ObservableProperty] private bool   _isError;
    [ObservableProperty] private bool   _forceRefresh;
    [ObservableProperty] private string _filterText = string.Empty;
    [ObservableProperty] private bool   _isAutoTuningAll;
    [ObservableProperty] private string _autoTuneAllStatus = string.Empty;
    [ObservableProperty] private bool   _isOrganizing;
    [ObservableProperty] private string _organizeStatus = string.Empty;
    [ObservableProperty] private ModelProfileItemViewModel? _selectedProfile;

    public bool HasSelectedProfile => SelectedProfile is not null;

    private volatile bool _isTuneInProgress;
    private CancellationTokenSource? _autoTuneCts;
    private CancellationTokenSource? _autoTuneAllCts;

    partial void OnFilterTextChanged(string value) => ApplyFilter();
    partial void OnSelectedProfileChanged(ModelProfileItemViewModel? value) => OnPropertyChanged(nameof(HasSelectedProfile));

    private void ApplyFilter()
    {
        var filter = FilterText.Trim();
        IEnumerable<ModelProfileItemViewModel> matches = string.IsNullOrEmpty(filter)
            ? _allModels
            : _allModels.Where(m =>
                m.EffectiveName.Contains(filter, StringComparison.OrdinalIgnoreCase)
                || m.RawName.Contains(filter, StringComparison.OrdinalIgnoreCase)
                || m.TagsDisplay.Contains(filter, StringComparison.OrdinalIgnoreCase)
                || m.RoleLabel.Contains(filter, StringComparison.OrdinalIgnoreCase)
                || m.CapabilityBadges.Contains(filter, StringComparison.OrdinalIgnoreCase)
                || m.CompanionSearchText.Contains(filter, StringComparison.OrdinalIgnoreCase));

        Models.Clear();
        foreach (var m in matches)
            Models.Add(m);

        ModelSections.Clear();
        AddSection("Chat & Generation", ModelCatalogRole.ChatGeneration, matches);
        AddSection("Embeddings", ModelCatalogRole.Embedding, matches);
        AddSection("Rerankers", ModelCatalogRole.Reranker, matches);
        AddSection("Other / Unknown", ModelCatalogRole.Unknown, matches);
        OnPropertyChanged(nameof(HasNoModels));
    }

    private void AddSection(
        string title,
        ModelCatalogRole role,
        IEnumerable<ModelProfileItemViewModel> matches)
    {
        var section = new ModelCatalogSectionViewModel(title);
        foreach (var item in matches.Where(item => item.CatalogRole == role))
            section.Models.Add(item);
        if (section.Models.Count > 0)
            ModelSections.Add(section);
    }

    /// <summary>
    /// r29 doc 02 2.2: drives the shared MossEmptyState. True both when nothing
    /// was detected and when the filter matched nothing; the empty state's own
    /// copy covers the first case and the filter box is visible above it for
    /// the second.
    /// </summary>
    public bool HasNoModels => Models.Count == 0;

    /// <summary>Emitted before moving any file so the view can show a "from -> to" preview and
    /// require an explicit confirmation; returning false cancels the whole operation without
    /// touching disk (r13 02-model-library.md 2.6).</summary>
    public Func<ModelOrganizePlan, Task<bool>>? RequestOrganizeConfirmation { get; set; }

    /// <summary>Emitted after a successful move, only when leftover empty directories exist;
    /// a second, separate confirmation from the move itself, and declining leaves the
    /// directories in place (never deletes files, r13 02-model-library.md 2.6).</summary>
    public Func<int, Task<bool>>? RequestEmptyDirectoryCleanupConfirmation { get; set; }
    public Func<ModelDeletionPlan, Task<bool>>? RequestDeleteModelConfirmation { get; set; }
    public Func<ModelDeletionPlan, Task<CompanionDisableChoice>>? RequestCompanionDisableConfirmation { get; set; }
    public Func<ModelDeletionPlan, Task<bool>>? RequestCompanionRemovalConfirmation { get; set; }
    public Action<string>? RequestNavigate { get; set; }

    [RelayCommand]
    private void OpenServices() => RequestNavigate?.Invoke("services");

    [RelayCommand]
    private void OpenHuggingFaceWorkspace() => IsHfBrowserExpanded = true;

    [RelayCommand]
    private void CloseHuggingFaceWorkspace()
    {
        CancelHfSelection();
        IsHfBrowserExpanded = false;
    }

    [RelayCommand]
    private void OpenProfileEditor(ModelProfileItemViewModel? item) => SelectedProfile = item;

    [RelayCommand]
    private void CloseProfileEditor() => SelectedProfile = null;

    [RelayCommand]
    private async Task ClearCompanionAsync(ModelCompanionViewModel? item)
    {
        if (item is null || string.IsNullOrWhiteSpace(item.ModelId)
            || string.IsNullOrWhiteSpace(item.LocalFilePath)
            || RequestCompanionRemovalConfirmation is null)
            return;

        var assetsRoot = _settings.Settings.DataManagement.LocalAiAssetsRoot;
        if (!ModelPathSafety.TryResolveFileUnderRoot(assetsRoot, item.LocalFilePath, out var normalized, out var error))
        {
            _toasts.Show("Cannot clear companion", error, ToastKind.Warning, 7000);
            return;
        }

        var existing = await _manifest.FindAsync(item.ModelId);
        if (existing is null || !existing.Companions.Any(companion =>
                ModelPathSafety.AreSameLocalPath(companion.LocalFilePath, normalized)))
            return;

        var files = File.Exists(normalized) ? new[] { normalized } : Array.Empty<string>();
        var description = files.Length == 0
            ? $"Clear the stale companion mapping for {normalized}? No regular file is present, so no file will be deleted."
            : $"Delete the companion file {normalized} and clear its mapping from {Path.GetFileName(item.ModelId)}?";
        var plan = new ModelDeletionPlan(item.ModelId, files, description, Path.GetFullPath(assetsRoot));
        if (!await RequestCompanionRemovalConfirmation(plan))
            return;

        if (files.Length > 0)
        {
            var remaining = ModelDeletionService.DeleteExact(plan);
            if (remaining.Count > 0)
            {
                _toasts.Show("Companion removal incomplete", string.Join(", ", remaining), ToastKind.Warning, 7000);
                return;
            }
        }

        await _manifest.RemoveCompanionAsync(item.ModelId, normalized);
        InvalidateModelInventory();
        ForceRefresh = true;
        await RefreshAsync();
        _toasts.Show("Companion cleared", $"Removed {Path.GetFileName(normalized)} from the model's known companion mappings.", ToastKind.Info);
    }

    [RelayCommand]
    private Task ClearStaleCompanionsAsync(ModelProfileItemViewModel? item) =>
        ClearCompanionsAsync(item, CompanionClearScope.Stale);

    [RelayCommand]
    private Task ClearUnknownCompanionsAsync(ModelProfileItemViewModel? item) =>
        ClearCompanionsAsync(item, CompanionClearScope.Unknown);

    [RelayCommand]
    private Task ClearReviewableCompanionsAsync(ModelProfileItemViewModel? item) =>
        ClearCompanionsAsync(item, CompanionClearScope.Reviewable);

    private enum CompanionClearScope
    {
        Stale,
        Unknown,
        Reviewable
    }

    private async Task ClearCompanionsAsync(ModelProfileItemViewModel? item, CompanionClearScope scope)
    {
        if (item is null || RequestCompanionRemovalConfirmation is null)
            return;

        var candidates = item.Companions
            .Where(companion => scope switch
            {
                CompanionClearScope.Stale => companion.StateLabel == "Stale",
                CompanionClearScope.Unknown => companion.StateLabel == "Unknown",
                _ => companion.StateLabel is "Missing" or "Stale" or "Unknown"
            })
            .ToList();
        if (candidates.Count == 0)
            return;

        var assetsRoot = _settings.Settings.DataManagement.LocalAiAssetsRoot;
        var normalizedPaths = new List<string>(candidates.Count);
        foreach (var candidate in candidates)
        {
            if (!ModelPathSafety.TryResolveFileUnderRoot(assetsRoot, candidate.LocalFilePath, out var normalized, out var error))
            {
                _toasts.Show("Cannot clear companions", error, ToastKind.Warning, 7000);
                return;
            }

            normalizedPaths.Add(normalized);
        }

        var files = normalizedPaths.Where(File.Exists).Distinct(ModelPathSafety.LocalPathComparer).ToArray();
        var description = files.Length == 0
            ? $"Clear {candidates.Count} companion mapping(s) from {Path.GetFileName(item.ModelId)}? No regular companion file will be deleted. Present companions remain unchanged."
            : $"Delete {files.Length} reviewable companion file(s) and clear {candidates.Count} mapping(s) from {Path.GetFileName(item.ModelId)}? Present companions remain unchanged.";
        var plan = new ModelDeletionPlan(item.ModelId, files, description, Path.GetFullPath(assetsRoot));
        if (!await RequestCompanionRemovalConfirmation(plan))
            return;

        if (files.Length > 0)
        {
            var remaining = ModelDeletionService.DeleteExact(plan);
            if (remaining.Count > 0)
            {
                _toasts.Show("Companion removal incomplete", string.Join(", ", remaining), ToastKind.Warning, 7000);
                return;
            }
        }

        foreach (var path in normalizedPaths.Distinct(ModelPathSafety.LocalPathComparer))
            await _manifest.RemoveCompanionAsync(item.ModelId, path);

        InvalidateModelInventory();
        ForceRefresh = true;
        await RefreshAsync();
        var receipt = $"Cleared {candidates.Count} reviewable companion mapping(s); deleted {files.Length} file(s). Present companions were preserved.";
        _activity.RecordSafe("models.companions.clear", item.ModelId, ActivityOutcome.Succeeded,
            "Companion cleanup completed", receipt);
        _toasts.Show("Companion cleanup complete", receipt, ToastKind.Info, 8000);
    }

    public ModelManagementViewModel(ILlmService llm, ModelProfileService profiles, IToastService toasts, ISettingsService settings, ISystemInfoService system, ServicesViewModel services,
        ModelManifestStore manifest, HuggingFaceClient hf, ModelDownloadService downloader, IActivityRecorder? activity = null,
        ModelInventoryService? inventory = null, HuggingFaceArtworkService? artwork = null,
        IRuntimeLogService? runtimeLogs = null, IManagedRuntimeTuningService? runtimeTuning = null)
    {
        _activity = activity;
        _runtimeLogs = runtimeLogs;
        _runtimeTuning = runtimeTuning;
        _llm = llm;
        _profiles = profiles;
        _toasts = toasts;
        _settings = settings;
        _system = system;
        _services = services;
        _manifest = manifest;
        _hf = hf;
        _artwork = artwork ?? new HuggingFaceArtworkService(runtimeLogs: runtimeLogs);
        _downloader = downloader;
        _inventory = inventory ?? new ModelInventoryService(manifest);
    }

    private static List<LlmModel> DiscoverLocalGgufModels(
        IReadOnlyList<LlmModel> existingModels,
        ModelInventorySnapshot inventory)
    {
        var manifestCompanionPaths = inventory.ManifestEntries
            .SelectMany(entry => entry.Companions)
            .Select(companion => companion.LocalFilePath)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(NormalizeModelPath)
            .ToHashSet(ModelPathSafety.LocalPathComparer);

        return inventory.Entries
            .Where(entry => !manifestCompanionPaths.Contains(NormalizeModelPath(entry.Path)))
            .Where(entry => !IsCatalogCompanion(entry))
            .Where(entry => !existingModels.Any(model => SameLocalModelIdentity(model.Id, entry.Path)))
            .Select(entry => new LlmModel
            {
                Id = entry.Path,
                Name = Path.GetFileNameWithoutExtension(entry.Path),
                Provider = "local GGUF",
                ProviderTag = "llama.cpp",
                SizeBytes = entry.SizeBytes,
                ModifiedAt = entry.ModifiedAtUtc
            })
            .ToList();
    }

    private static string NormalizeModelPath(string path)
    {
        try { return Path.GetFullPath(path.Trim()); }
        catch (ArgumentException) { return string.Empty; }
    }

    /// <summary>
    /// A catalog row is hidden as a companion only when existing trusted
    /// provenance or unambiguous GGUF metadata proves that role. Filename
    /// spelling is intentionally not consulted here. The primary manifest's
    /// companion paths are handled before this predicate, so downloaded
    /// companions remain grouped even when an older manifest did not write a
    /// reciprocal ParentModelPath on the child entry.
    /// </summary>
    private static bool IsCatalogCompanion(ModelInventoryEntry entry) =>
        !string.IsNullOrWhiteSpace(entry.Manifest?.ParentModelPath)
        || IsMetadataProjector(entry.GgufInfo)
        || IsMetadataDraftCompanion(entry.GgufInfo);

    private static bool IsMetadataProjector(GgufModelInfo? info) =>
        info is not null
        && (string.Equals(info.GeneralType, "clip", StringComparison.OrdinalIgnoreCase)
            || string.Equals(info.GeneralType, "mmproj", StringComparison.OrdinalIgnoreCase)
            || string.Equals(info.Architecture, "clip", StringComparison.OrdinalIgnoreCase));

    private static bool IsMetadataDraftCompanion(GgufModelInfo? info) =>
        info is not null
        && (info.NextnPredictLayers is > 0
            && info.Architecture.Trim().ToLowerInvariant() is "eagle" or "eagle2" or "eagle3"
            || (string.Equals(info.GeneralType, "model", StringComparison.OrdinalIgnoreCase)
                && info.Architecture.Trim().EndsWith("-assistant", StringComparison.OrdinalIgnoreCase)));

    [RelayCommand]
    public async Task RefreshAsync()
    {
        IsLoading = true; StatusMessage = string.Empty; IsError = false;
        try
        {
            List<LlmModel>? cachedModels;
            lock (_modelCacheLock)
            {
                var lastTicks = Interlocked.Read(ref _lastRefreshUtcTicks);
                var lastRefresh = new DateTime(lastTicks, DateTimeKind.Utc);
                var useCache = !ForceRefresh
                               && _modelCache.Count > 0
                               && DateTime.UtcNow - lastRefresh < TimeSpan.FromMinutes(2);
                cachedModels = useCache ? _modelCache.ToList() : null;
            }

            if (cachedModels is null && ForceRefresh)
            {
                _llm.InvalidateModelCache();
                _inventory.Invalidate(_settings.Settings.DataManagement.LocalAiAssetsRoot);
            }

            var reportedModels = cachedModels ?? await _llm.GetModelsAsync();
            if (cachedModels is null)
            {
                lock (_modelCacheLock)
                {
                    _modelCache.Clear();
                    _modelCache.AddRange(reportedModels);
                    Interlocked.Exchange(ref _lastRefreshUtcTicks, DateTime.UtcNow.Ticks);
                }
            }

            var runningIds = new HashSet<string>(reportedModels.Select(m => m.Id), StringComparer.OrdinalIgnoreCase);
            var models = new List<LlmModel>(reportedModels);
            var inventory = await _inventory.ScanAsync(_settings.Settings.DataManagement.LocalAiAssetsRoot);
            models.AddRange(DiscoverLocalGgufModels(models, inventory));
            AddConfiguredEmbeddingModels(models);
            AddDiscoveredRerankerModels(models);
            AddConfiguredRerankerModel(models);

            _profiles.ApplyProfiles(models);
            var hardware = await _system.GetHardwareProfileAsync();
            var manifestEntries = inventory.ManifestEntries;
            var embeddingPaths = ConfiguredEmbeddingPaths();
            foreach (var entry in inventory.Entries.Where(entry =>
                         LocalAiAssetLocator.IsUnderEmbeddingDirectory(inventory.Root, entry.Path)))
            {
                try { embeddingPaths.Add(Path.GetFullPath(entry.Path)); }
                catch (ArgumentException) { }
            }
            var rerankerPath = _settings.Settings.Rag.RerankerModelPath.Trim();
            _allModels.Clear();
            foreach (var m in models)
            {
                var profile = _profiles.GetOrCreate(m.Id, m.Provider);
                var item = new ModelProfileItemViewModel(m, profile, runningIds.Contains(m.Id));
                RefreshTuneSummary(item);
                var existingTune = LlamaTuneProfileStore.Find(_settings.Settings, item.ModelId);
                var inventoryEntry = inventory.Find(item.ModelId);
                var ggufInfo = item.IsLocalGguf ? inventoryEntry?.GgufInfo : null;
                var manifestEntry = inventoryEntry?.Manifest ?? FindManifestEntry(manifestEntries, item.ModelId);
                item.ApplyCatalogClassification(
                    ClassifyCatalogRole(m, ggufInfo, embeddingPaths, rerankerPath),
                    ggufInfo,
                    manifestEntry);
                ApplyFit(item, m.SizeBytes, hardware, ggufInfo, ResolveProbeContextSize(item, existingTune), profile.DefaultKvCacheType);
                ApplyManifestState(item, manifestEntries);
                if (string.IsNullOrWhiteSpace(item.Avatar)
                    && manifestEntry is { } verifiedManifest
                    && IsVerifiedManifest(verifiedManifest))
                {
                    var cachedArtwork = await _artwork.TryGetCachedAsync(
                        verifiedManifest.RepoId,
                        verifiedManifest.RevisionSha,
                        HuggingFaceArtworkCache.ResolveRoot(SettingsService.ResolveDataRoot(_settings.Settings)));
                    item.ApplyArtwork(cachedArtwork?.CachePath, cachedArtwork?.State ?? HfArtworkState.Unavailable,
                        cachedArtwork?.FailureCode ?? "not_cached", verifiedManifest.RevisionSha,
                        cachedArtwork?.EffectiveSourceKind ?? HfArtworkSourceKind.None);
                }
                _allModels.Add(item);
            }
            ApplyFilter();

            var inventoryLimitMessage = inventory.IsTruncated
                ? $" (local inventory capped at {_inventory.MaximumEntries:N0} models)"
                : string.Empty;
            StatusMessage = models.Count == 0
                ? "No models detected. Add GGUF files to your AI assets root or start a runtime."
                : $"{models.Count} model(s) detected, {runningIds.Count} currently running{(cachedModels is not null ? " (from cache)" : "")}{inventoryLimitMessage}";
            ForceRefresh = false;
        }
        catch (Exception ex) { StatusMessage = ex.Message; IsError = true; }
        finally { IsLoading = false; }
    }

    private void AddConfiguredEmbeddingModels(List<LlmModel> models)
    {
        foreach (var server in _settings.Settings.ManagedServers.Where(server => server.EmbeddingsMode))
        {
            var path = server.ModelPath.Trim();
            if (path.Length == 0 || models.Any(model => SameLocalModelIdentity(model.Id, path)))
                continue;

            try
            {
                var file = new FileInfo(path);
                models.Add(new LlmModel
                {
                    Id = path,
                    Name = Path.GetFileNameWithoutExtension(path),
                    Provider = "Managed embeddings",
                    ProviderTag = "llama.cpp",
                    SizeBytes = file.Exists ? file.Length : 0,
                    ModifiedAt = file.Exists ? file.LastWriteTimeUtc : null
                });
            }
            catch (ArgumentException) { }
            catch (IOException) { }
        }
    }

    private void AddConfiguredRerankerModel(List<LlmModel> models)
    {
        var path = _settings.Settings.Rag.RerankerModelPath.Trim();
        if (path.Length == 0 || models.Any(model => string.Equals(model.Id, path, StringComparison.OrdinalIgnoreCase)))
            return;

        var name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (name.Length == 0)
            name = "Configured reranker";
        models.Add(new LlmModel
        {
            Id = path,
            Name = name,
            Provider = "ONNX reranker",
            ProviderTag = "reranker"
        });
    }

    private void AddDiscoveredRerankerModels(List<LlmModel> models)
    {
        foreach (var path in LocalAiAssetLocator.FindRerankerDirectories(_settings.Settings.DataManagement.LocalAiAssetsRoot))
        {
            if (models.Any(model => ModelPathSafety.AreSameLocalPath(model.Id, path)))
                continue;

            models.Add(new LlmModel
            {
                Id = path,
                Name = Path.GetFileName(path),
                Provider = "ONNX reranker",
                ProviderTag = "reranker",
                SizeBytes = DirectorySize(path)
            });
        }
    }

    private static long DirectorySize(string path)
    {
        try
        {
            long total = 0;
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.TopDirectoryOnly))
            {
                try { total = checked(total + new FileInfo(file).Length); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return total;
        }
        catch (IOException) { return 0; }
        catch (UnauthorizedAccessException) { return 0; }
    }
}
