using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Hermaeus.Services;
using Hermaeus.Services.ProcessManagement;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Hermaeus.ViewModels;

public partial class ServerProcessViewModel
{
    [RelayCommand]
    private void BrowseModel()
    {
        RequestFilePicker?.Invoke(nameof(ModelPath));
    }

    [RelayCommand]
    private void BrowseMmproj()
    {
        RequestFilePicker?.Invoke(nameof(MmprojPath));
    }

    [RelayCommand]
    private void BrowseDraftModel()
    {
        RequestFilePicker?.Invoke(nameof(DraftModelPath));
    }

    [RelayCommand]
    private async Task AutoTuneAsync()
    {
        if (!CanEdit) return;

        _autoTuneCts = new CancellationTokenSource();
        IsAutoTuning = true;
        LogExpanded = true;
        AutoTuneStatus = "Testing llama.cpp GPU layer candidates...";
        _mgr.ClearLog();
        LogOutput = string.Empty;

        try
        {
            // r17 01-gguf-context-and-tuning.md 1.5: a fresh read (cheap - the reader is
            // process-lifetime-cached) rather than the field this VM keeps for the context-fit
            // note, so a tune started right after a model-path edit never races that note's
            // own background refresh.
            var cancellationToken = _autoTuneCts.Token;
            var ggufInfo = File.Exists(ModelPath)
                ? await Task.Run(() => GgufMetadataReader.TryRead(ModelPath), cancellationToken)
                : null;
            var previousContext = ContextSize;

            if (_runtimeTuning is null)
                throw new InvalidOperationException("Managed-runtime tuning is unavailable; no probe was started.");

            var result = await _runtimeTuning.RunAsync(
                BuildConfig(),
                new Progress<string>(line =>
                {
                    LogOutput = string.IsNullOrEmpty(LogOutput)
                        ? line
                        : $"{LogOutput}\n{line}";
                }),
                cancellationToken,
                ggufInfo: ggufInfo,
                hardware: _hardwareProfile);

            LlamaTuneProfileStore.ValidateAutoTuneResult(result, previousContext);
            GpuLayers = result.GpuLayers;
            Threads = result.Threads;
            if (result.TunedContextSize is int tunedContext)
                ContextSize = tunedContext;
            SyncToConfig();
            await PersistTuneProfileAsync(result);
            _saveInProgress = true;
            try
            {
                await _settings.SaveAsync();
            }
            finally
            {
                _saveInProgress = false;
            }

            _baseConfigurationValues = ConfigurationValues(_config);
            _dirtyConfigurationFields.Clear();
            BaseConfigurationRevision = ComputeConfigurationRevision(_baseConfigurationValues);
            OnPropertyChanged(nameof(DirtyConfigurationFields));
            OnPropertyChanged(nameof(BaseConfigurationRevision));
            OnPropertyChanged(nameof(HasUnsavedChanges));
            AutoTuneStatus = BuildAutoTuneStatus(result, previousContext);
        }
        catch (OperationCanceledException) when (_autoTuneCts?.IsCancellationRequested == true)
        {
            AutoTuneStatus = "Auto-tune cancelled; no configuration was saved.";
            ErrorMessage = string.Empty;
        }
        catch (Exception ex)
        {
            AutoTuneStatus = ex.Message;
            ErrorMessage = ex.Message;
            Status = ServerStatus.Error;
        }
        finally
        {
            IsAutoTuning = false;
            _autoTuneCts?.Dispose();
            _autoTuneCts = null;
        }
    }

    [RelayCommand]
    private void CancelAutoTune() => _autoTuneCts?.Cancel();

    /// <summary>
    /// r18 04-llama-server-engine-options.md 4.3: hardware-tier recommendation for Context Size,
    /// KV cache type, and Flash Attention. Same contract as <see cref="AutoTuneAsync"/>'s result:
    /// fills the editable form only, describes what changed, and saves nothing until the user
    /// clicks Save Config.
    /// </summary>
    [RelayCommand]
    private void SuggestEngineSettings()
    {
        if (!CanEdit) return;

        var hw = _hardwareProfile;
        if (hw is null || hw.MaxGpuVramBytes <= 0)
        {
            SuggestEngineSettingsPreview = "No GPU VRAM detected; nothing to suggest.";
            return;
        }

        var preset = EngineOptionPresets.Recommend(hw.MaxGpuVramBytes, _ggufInfo?.TrainingContextLength);

        var changes = new List<string>();
        if (ContextSize != preset.ContextSize)
            changes.Add($"Context Size {ContextSize:N0} -> {preset.ContextSize:N0}");
        if (!string.Equals(KvCacheTypeK, preset.KvCacheType, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(KvCacheTypeV, preset.KvCacheType, StringComparison.OrdinalIgnoreCase))
            changes.Add($"KV cache {KvCacheTypeK}/{KvCacheTypeV} -> {preset.KvCacheType}");
        if (!string.Equals(FlashAttention, "auto", StringComparison.OrdinalIgnoreCase))
            changes.Add($"Flash Attention {FlashAttention} -> auto");

        if (changes.Count == 0)
        {
            SuggestEngineSettingsPreview = $"Already at the suggested settings for {FormatGb(hw.MaxGpuVramBytes)} VRAM.";
            return;
        }

        ContextSize = preset.ContextSize;
        KvCacheTypeK = preset.KvCacheType;
        KvCacheTypeV = preset.KvCacheType;
        FlashAttention = "auto";

        var kvNote = string.Equals(preset.KvCacheType, "f16", StringComparison.OrdinalIgnoreCase)
            ? string.Empty
            : $" {preset.KvCacheType.ToUpperInvariant()} KV cache halves-to-quarters context memory, near-lossless; keep f16 if you prefer.";
        SuggestEngineSettingsPreview = $"Suggested for {FormatGb(hw.MaxGpuVramBytes)} VRAM: {string.Join("; ", changes)}. Not saved until you click Save Config.{kvNote}";
    }

    private string BuildAutoTuneStatus(ServerTuneResult result, int previousContext)
    {
        if (result.TunedContextSize is int tunedContext)
        {
            var layers = result.TotalLayers is int total ? $"all {total} GPU layers" : "all GPU layers";
            var vram = _hardwareProfile is { MaxGpuVramBytes: > 0 } hw ? $" in {FormatGb(hw.MaxGpuVramBytes)} VRAM" : string.Empty;
            // r18 01-finish-the-open-work.md 1.3: SuggestContextSize can now suggest raising
            // context, not just downshifting it, so the status must read correctly either way.
            return tunedContext > previousContext
                ? $"Auto-tune found headroom for a larger context: raised to {tunedContext:N0}{vram} (configured was {previousContext:N0}). Save and start the service."
                : $"Auto-tune verified {layers} at {tunedContext:N0} context (configured {previousContext:N0} does not fit{vram} with this model). Save and start the service.";
        }

        return result.TotalLayers is int totalLayers
            ? $"Auto-tune verified {result.GpuLayers}/{totalLayers} GPU layers with {result.Threads} thread(s). Save and start the service."
            : $"Auto-tune verified {result.GpuLayers} GPU layers with {result.Threads} thread(s). Save and start the service.";
    }

    [RelayCommand]
    private void ToggleLog() => LogExpanded = !LogExpanded;

    /// <summary>
    /// r27 01 1.2: the auto-start predicate, exposed so
    /// <see cref="ServicesViewModel.SelectAutoStartTargets"/> can group by port
    /// without restating the condition in a second place.
    /// </summary>
    public bool WillAutoStart => AutoStart && !string.IsNullOrWhiteSpace(ModelPath);

    public async Task AutoStartIfConfiguredAsync(CancellationToken ct = default)
    {
        if (WillAutoStart)
            await StartCoreAsync(ct);
    }

    public async Task StartIfStoppedAsync()
    {
        if (!IsStopped)
            return;

        await StartCoreAsync(CancellationToken.None);
    }

    public void StopIfRunning() => _mgr.Stop();

    /// <summary>
    /// Stops this managed runtime at an awaited process boundary. Exclusive
    /// workloads such as Lab must not begin loading a second model until the
    /// source process has actually released its model memory.
    /// </summary>
    public Task StopAndWaitAsync(CancellationToken ct = default) => _mgr.StopAsync(ct);

    /// <summary>Synchronizes the bound status after a programmatic start has
    /// completed. The manager is authoritative, while its UI event is queued
    /// through the dispatcher and can otherwise arrive after Lab checks it.</summary>
    public void RefreshStatusFromManager()
    {
        Status = _mgr.Status;
        ErrorMessage = _mgr.ErrorMessage;
        NotifyStatusProps();
    }

    /// <summary>
    /// r19 2.2: after an llama.cpp update rewrites <c>ExecutablePath</c>
    /// directly on the underlying <see cref="ServerConfig"/> (a live
    /// in-place mutation, not a settings reload), this VM's own bound
    /// property is stale until re-synced - and <see cref="StartCoreAsync"/>
    /// would otherwise overwrite the fresh config value right back to the
    /// stale one via <c>SyncToConfig()</c> before ever starting. Call this
    /// before restarting a server programmatically after such a mutation.
    /// </summary>
    public void SyncExecutablePathFromConfig() => ExecutablePath = _config.ExecutablePath;

    /// <summary>Refreshes the displayed model path after another service has
    /// changed the live server configuration, before a programmatic restart.
    /// </summary>
    public void SyncModelPathFromConfig() => ModelPath = _config.ModelPath;

    public async Task SelectModelAndRestartAsync(string modelPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(modelPath))
            return;

        var normalized = Path.GetFullPath(modelPath);
        var current = string.IsNullOrWhiteSpace(ModelPath) ? string.Empty : Path.GetFullPath(ModelPath);
        var modelChanged = !ModelPathSafety.AreSameLocalPath(current, normalized);

        if (Status is ServerStatus.Running or ServerStatus.Starting && modelChanged)
            StopIfRunning();

        if (modelChanged)
        {
            ModelPath = normalized;
            SyncToConfig();
            await SaveConfigAsync();
        }

        if (IsStarting)
            await WaitUntilStartedAsync(ct);

        if (IsStopped)
            await StartCoreAsync(ct);
        else if (IsError)
            throw new InvalidOperationException(ErrorMessage);
    }

    private Task PersistTuneProfileAsync(ServerTuneResult? result = null)
    {
        LlamaTuneProfileStore.Upsert(_settings.Settings, ModelPath, ContextSize, ExtraArgs, GpuLayers, Threads, result, BuildGpuPlacement());
        return Task.CompletedTask;
    }

    private async Task WaitUntilStartedAsync(CancellationToken ct)
    {
        if (!IsStarting)
            return;

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Handler(ServerStatus status)
        {
            if (status is ServerStatus.Running or ServerStatus.Error or ServerStatus.Stopped)
                tcs.TrySetResult();
        }

        _mgr.StatusChanged += Handler;
        try
        {
            if (!IsStarting)
                tcs.TrySetResult();
            using var registration = ct.Register(() => tcs.TrySetCanceled(ct));
            await tcs.Task;
        }
        finally
        {
            _mgr.StatusChanged -= Handler;
        }
    }

    private void SyncToConfig()
    {
        var edited = BuildConfig();
        var currentValues = EditorConfigurationValues();
        var configValues = ConfigurationValues(_config);
        var fieldsToSync = ConfigurationFieldNames
            .Where(field => _dirtyConfigurationFields.Contains(field)
                || !string.Equals(currentValues[field], configValues[field], StringComparison.Ordinal))
            .ToHashSet(StringComparer.Ordinal);

        if (fieldsToSync.Contains("name")) _config.Name = edited.Name;
        if (fieldsToSync.Contains("executablePath")) _config.ExecutablePath = edited.ExecutablePath;
        if (fieldsToSync.Contains("modelPath")) _config.ModelPath = edited.ModelPath;
        if (fieldsToSync.Contains("mmprojPath")) _config.MmprojPath = edited.MmprojPath;
        if (fieldsToSync.Contains("useProjector")) _config.UseProjector = edited.UseProjector;
        if (fieldsToSync.Contains("port")) _config.Port = edited.Port;
        if (fieldsToSync.Contains("contextSize")) _config.ContextSize = edited.ContextSize;
        if (fieldsToSync.Contains("gpuPlacement"))
        {
            _config.GpuPlacement = edited.GpuPlacement;
            _config.GpuLayers = edited.GpuLayers;
        }
        if (fieldsToSync.Contains("threads")) _config.Threads = edited.Threads;
        if (fieldsToSync.Contains("promptThreads")) _config.PromptThreads = edited.PromptThreads;
        if (fieldsToSync.Contains("slots")) _config.Slots = edited.Slots;
        if (fieldsToSync.Contains("embeddingsMode")) _config.EmbeddingsMode = edited.EmbeddingsMode;
        if (fieldsToSync.Contains("autoStart")) _config.AutoStart = edited.AutoStart;
        if (fieldsToSync.Contains("preserveReasoning"))
        {
            _config.PreserveReasoning = edited.PreserveReasoning;
            _config.ReasoningPreserveSupported = ReasoningPreserveAvailable;
        }
        if (fieldsToSync.Contains("extraArgs")) _config.ExtraArgs = edited.ExtraArgs;
        if (fieldsToSync.Contains("kvCacheTypeK") || fieldsToSync.Contains("kvCacheTypeV"))
        {
            _config.KvCacheType = edited.KvCacheType;
            _config.KvCacheTypeK = edited.KvCacheType;
            _config.KvCacheTypeV = edited.KvCacheType;
        }
        if (fieldsToSync.Contains("flashAttention")) _config.FlashAttention = edited.FlashAttention;
        if (fieldsToSync.Contains("contextShift")) _config.ContextShift = edited.ContextShift;
        if (fieldsToSync.Contains("memoryLock")) _config.MemoryLock = edited.MemoryLock;
        if (fieldsToSync.Contains("noMemoryMap")) _config.NoMemoryMap = edited.NoMemoryMap;
        if (fieldsToSync.Contains("cpuMoeLayers")) _config.CpuMoeLayers = edited.CpuMoeLayers;

        var speculative = edited.Speculative ?? new SpeculativeDecodingConfig();
        var savedSpeculative = _config.Speculative ?? new SpeculativeDecodingConfig();
        if (fieldsToSync.Contains("speculativeTypes")) savedSpeculative.Types = speculative.Types.ToList();
        if (fieldsToSync.Contains("draftModelPath")) savedSpeculative.DraftModelPath = speculative.DraftModelPath;
        if (fieldsToSync.Contains("draftGpuLayers")) savedSpeculative.DraftGpuLayers = speculative.DraftGpuLayers;
        if (fieldsToSync.Contains("speculativeNMax")) savedSpeculative.NMax = speculative.NMax;
        if (fieldsToSync.Contains("speculativeNMin")) savedSpeculative.NMin = speculative.NMin;
        if (fieldsToSync.Contains("speculativePMin")) savedSpeculative.PMin = speculative.PMin;
        if (fieldsToSync.Any(field => field is "speculativeTypes" or "draftModelPath" or "draftGpuLayers"
            or "speculativeNMax" or "speculativeNMin" or "speculativePMin"))
            _config.Speculative = savedSpeculative;

        if (fieldsToSync.Contains("adaptiveEnvelope"))
            _config.AdaptiveEnvelope = edited.AdaptiveEnvelope ?? new AdaptiveInferenceEnvelope();

        OnPropertyChanged(nameof(HasUnsavedChanges));
        OnPropertyChanged(nameof(EffectiveOffloadLabel));
        OnPropertyChanged(nameof(ExtraArgsTrustWarning));

        // Managed servers are always local processes, so their configured port is the
        // single source of truth. Without this, changing the port here left
        // Llm.LlamaCppBaseUrl / Rag.EmbeddingBaseUrl (what chat/benchmark/RAG actually
        // connect to) pointing at the old port, silently breaking model listing,
        // generation, and embedding health checks.
        if (fieldsToSync.Contains("port") || fieldsToSync.Contains("embeddingsMode") || fieldsToSync.Contains("modelPath"))
        {
            if (EmbeddingsMode)
            {
                _settings.Settings.Rag.EmbeddingBaseUrl = $"http://localhost:{Port}";

                // Settings > RAG used to have its own "Embed model" picker that pushed a
                // name down to this card's ModelPath; that duplicated this card, so this
                // card is now the only place the model is chosen and pushes the name the
                // other direction instead - RagViewModel's dataset/reindex tracking reads
                // Rag.EmbeddingModel by name, not by file path.
                if (!string.IsNullOrWhiteSpace(ModelPath))
                    _settings.Settings.Rag.EmbeddingModel = Path.GetFileNameWithoutExtension(ModelPath);
            }
            else
                SyncChatBaseUrlToPort();
        }
    }

    private AdaptiveInferenceEnvelope BuildAdaptiveEnvelope() => new()
    {
        Mode = AdaptiveMode,
        MinimumContext = AdaptiveMinimumContext,
        MinimumGpuHeadroomBytes = AdaptiveMinimumGpuHeadroomBytes,
        AllowGpuLayerReduction = AdaptiveAllowGpuLayerReduction,
        AllowContextReduction = AdaptiveAllowContextReduction,
        AllowKvPrecisionChange = AdaptiveAllowKvPrecisionChange,
        AllowCpuMoePlacement = AdaptiveAllowCpuMoePlacement,
        AllowMultiDevicePlacement = AdaptiveAllowMultiDevicePlacement,
        PreserveAcceleratedBackend = AdaptivePreserveAcceleratedBackend,
        PreferredEvidenceAge = TimeSpan.FromDays(Math.Clamp(AdaptivePreferredEvidenceAgeDays, 1, 30))
    };

    private void SyncChatBaseUrlToPort()
    {
        var url = $"http://localhost:{Port}";
        _settings.Settings.Llm.LlamaCppBaseUrl = url;

        var linked = _settings.Settings.RuntimeProfiles
            .FirstOrDefault(p => p.Kind == RuntimeKind.LlamaCpp && p.LinkedServerId == _config.Id);
        if (linked is not null)
            linked.BaseUrl = url;
    }

    private GpuPlacementIntent BuildGpuPlacement() => GpuPlacementSelection switch
    {
        "CPU" => GpuPlacementIntent.Cpu(),
        "Auto" => GpuPlacementIntent.Auto(),
        "All" => GpuPlacementIntent.All(),
        "Exact" => GpuPlacementIntent.Exact(GpuLayers),
        _ => GpuPlacementIntent.Cpu()
    };

    private string CurrentPlacementCanonical() => BuildGpuPlacement().CanonicalValue;

    private static string PlacementCanonical(ServerConfig config) =>
        config.TryGetGpuPlacement(out var placement, out _)
            ? placement!.CanonicalValue
            : "invalid";

    private static string PlacementSelection(ServerConfig config)
    {
        if (!config.TryGetGpuPlacement(out var placement, out _))
            return "CPU";

        return PlacementSelection(placement!);
    }

    private static string PlacementSelection(GpuPlacementIntent placement) =>
        placement.Kind switch
        {
            GpuPlacementKind.Cpu => "CPU",
            GpuPlacementKind.Auto => "Auto",
            GpuPlacementKind.All => "All",
            GpuPlacementKind.Exact => "Exact",
            _ => "CPU"
        };

    /// <summary>
    /// The editor's current state as a <see cref="ServerConfig"/>, without
    /// touching the saved one. Public because it is the honest way to ask
    /// "what would this server launch with right now".
    /// </summary>
    public ServerConfig BuildConfig() => new()
    {
        Id             = Id,
        Name           = Name,
        ExecutablePath = ExecutablePath,
        ModelPath      = ModelPath,
        MmprojPath     = MmprojPath,
        UseProjector   = UseProjector,
        Port           = Port,
        ContextSize    = ContextSize,
        GpuLayers      = GpuLayers,
        GpuPlacement   = BuildGpuPlacement(),
        Threads        = Threads,
        PromptThreads  = PromptThreads,
        Slots          = Slots,
        EmbeddingsMode = EmbeddingsMode,
        AutoStart      = AutoStart,
        PreserveReasoning = PreserveReasoning,
        ReasoningPreserveSupported = ReasoningPreserveAvailable,
        ExtraArgs      = ExtraArgs,
        KvCacheType    = KvCacheType,
        KvCacheTypeK   = KvCacheType,
        KvCacheTypeV   = KvCacheType,
        FlashAttention = FlashAttention,
        ContextShift   = ContextShift,
        MemoryLock     = MemoryLock,
        NoMemoryMap    = NoMemoryMap,
        CpuMoeLayers   = ParseCpuMoeLayers(CpuMoeLayersText),
        Speculative    = BuildSpeculative(),
        AdaptiveEnvelope = BuildAdaptiveEnvelope()
    };

    /// <summary>
    /// r27 3.1: the edited section, parsed back into config shape. Text boxes
    /// rather than numeric spinners because every one of these is optional:
    /// blank means "leave the server's own default alone" and emits no flag.
    /// </summary>
    private SpeculativeDecodingConfig BuildSpeculative() => new()
    {
        Types = ParseTypes(SpeculativeTypes),
        DraftModelPath = DraftModelPath?.Trim() ?? string.Empty,
        DraftGpuLayers = ParseOptionalInt(DraftGpuLayersText),
        NMax = ParseOptionalInt(SpeculativeNMaxText),
        NMin = ParseOptionalInt(SpeculativeNMinText),
        PMin = ParseOptionalDouble(SpeculativePMinText)
    };

    public static List<string> ParseTypes(string? text) =>
        (text ?? string.Empty)
            .Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static int? ParseOptionalInt(string? text) =>
        int.TryParse((text ?? string.Empty).Trim(), out var value) ? value : null;

    private static double? ParseOptionalDouble(string? text) =>
        double.TryParse((text ?? string.Empty).Trim(), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : null;

    private bool SpeculativeMatchesConfig()
    {
        var saved = _config.Speculative ?? new SpeculativeDecodingConfig();
        var edited = BuildSpeculative();
        return saved.Types.SequenceEqual(edited.Types, StringComparer.OrdinalIgnoreCase)
            && string.Equals(saved.DraftModelPath, edited.DraftModelPath, StringComparison.Ordinal)
            && saved.DraftGpuLayers == edited.DraftGpuLayers
            && saved.NMax == edited.NMax
            && saved.NMin == edited.NMin
            && saved.PMin == edited.PMin;
    }
}
