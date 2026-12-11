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
    private void NotifyStatusProps()
    {
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(IsStopped));
        OnPropertyChanged(nameof(IsStarting));
        OnPropertyChanged(nameof(IsError));
        OnPropertyChanged(nameof(CanEdit));
        OnPropertyChanged(nameof(CanEditNgramDecoding));
        OnPropertyChanged(nameof(CanEditDraftModelDecoding));
        OnPropertyChanged(nameof(StatusLabel));
    }

    partial void OnStatusChanged(ServerStatus value)
    {
        // r27 01 1.3: stamped on the transition into Starting and cleared on the
        // way out, so a server that has been starting for two minutes can say so.
        StartingSinceUtc = value == ServerStatus.Starting ? DateTime.UtcNow : null;
        NotifyStatusProps();
        if (_audioFeedback is not null)
        {
            var kind = value switch
            {
                ServerStatus.Running => AudioFeedbackEventKind.ManagedRuntimeReady,
                ServerStatus.Error => AudioFeedbackEventKind.ManagedRuntimeFailed,
                _ => (AudioFeedbackEventKind?)null
            };
            if (kind is { } audioKind)
                _ = _audioFeedback.PublishAsync(audioKind);
        }
    }
    partial void OnIsAutoTuningChanged(bool value)
    {
        OnPropertyChanged(nameof(CanEdit));
        AutoTuneCommand.NotifyCanExecuteChanged();
    }
    partial void OnNameChanged(string value) => OnPropertyChanged(nameof(HasUnsavedChanges));
    partial void OnExecutablePathChanged(string value)
    {
        OnPropertyChanged(nameof(HasUnsavedChanges));
        _ = RefreshRuntimeCapabilitiesAsync(value);
    }
    partial void OnModelPathChanged(string value)
    {
        OnPropertyChanged(nameof(HasUnsavedChanges));
        OnPropertyChanged(nameof(HasMissingModel));
        OnPropertyChanged(nameof(ModelPathHint));
        OnPropertyChanged(nameof(ReasoningPreserveAvailable));
        OnPropertyChanged(nameof(ReasoningPreserveStatus));
        ScheduleContextFitRefresh();
        RepairDetectedModelPathsIfBrowsedOutsideRoot(value);
        ApplyModelDefaultsIfPathActuallyChanged(value);
        RefreshDetectedMmprojPaths(value);
        RefreshDetectedDraftModelPaths(value);
    }
    partial void OnMmprojPathChanged(string value)
    {
        if (!_settingAutoMmproj)
            _autoSelectedMmprojPath = null;
        OnPropertyChanged(nameof(HasUnsavedChanges));
        OnPropertyChanged(nameof(HasMissingMmproj));
        OnPropertyChanged(nameof(MmprojHint));
    }
    partial void OnUseProjectorChanged(bool value)
    {
        OnPropertyChanged(nameof(HasUnsavedChanges));
        OnPropertyChanged(nameof(MmprojHint));
        ApplyContextFitNote();
    }
    partial void OnPreserveReasoningChanged(bool value) => OnPropertyChanged(nameof(HasUnsavedChanges));

    /// <summary>
    /// r19 2.5: the ComboBox's SelectedItem binding can only display a value
    /// present in its ItemsSource. A path browsed (or previously saved) from
    /// outside the detected-models scan would otherwise render blank once
    /// the free-text fallback TextBox was removed.
    /// </summary>
    private void RepairDetectedModelPathsIfBrowsedOutsideRoot(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        if (!DetectedModelPaths.Any(path => ModelPathSafety.AreSameLocalPath(path, value)))
            DetectedModelPaths.Insert(0, value);
    }

    private void ApplyModelDefaultsIfPathActuallyChanged(string value)
    {
        if (string.IsNullOrWhiteSpace(value) && string.IsNullOrWhiteSpace(_lastModelPathForDefaults))
            return;

        if (ModelPathSafety.AreSameLocalPath(value, _lastModelPathForDefaults))
        {
            if (string.IsNullOrWhiteSpace(value))
                _lastModelPathForDefaults = value;
            return;
        }

        var previousPath = _lastModelPathForDefaults;
        if (!string.IsNullOrWhiteSpace(previousPath))
            _modelDrafts[ModelDraftKey(previousPath)] = CaptureModelDraft();

        _lastModelPathForDefaults = value;
        if (string.IsNullOrWhiteSpace(value))
        {
            ApplyModelDraft(new ModelConfigurationDraft
            {
                ContextSize = 4096,
                GpuLayers = 0,
                GpuPlacementSelection = "CPU",
                Threads = 0,
                PromptThreads = 0,
                Slots = 1,
                ContextSourceLabel = "Context default; no model is selected."
            }, value);
            return;
        }

        if (_modelDrafts.TryGetValue(ModelDraftKey(value), out var draft))
        {
            ApplyModelDraft(draft, value);
            return;
        }

        var card = FindModelProfile(value);
        var tune = LlamaTuneProfileStore.Find(_settings.Settings, value);
        var context = card?.DefaultContextSize is > 0
            ? card.DefaultContextSize.Value
            : tune?.ContextSize is > 0
                ? tune.ContextSize
                : 4096;
        var contextSource = card?.DefaultContextSize is > 0
            ? "Context from model card"
            : tune?.ContextSize is > 0
                ? "Context from target tune profile"
                : "Context default; no target profile";
        var placement = tune?.GpuPlacement;
        if (placement is null && tune is not null
            && GpuPlacementIntent.TryFromLegacy(tune.GpuLayers, out var legacyPlacement, out _))
            placement = legacyPlacement;

        ApplyModelDraft(new ModelConfigurationDraft
        {
            ContextSize = context,
            GpuLayers = placement?.LegacyGpuLayers ?? 0,
            GpuPlacementSelection = placement is null ? "CPU" : PlacementSelection(placement),
            Threads = tune?.Threads > 0 ? tune.Threads : 0,
            PromptThreads = 0,
            Slots = 1,
            ExtraArgs = tune?.ExtraArgs ?? string.Empty,
            PreserveReasoning = card?.DefaultPreserveReasoning ?? true,
            KvCacheTypeK = NormalizeKvCacheType(card?.DefaultKvCacheType),
            KvCacheTypeV = NormalizeKvCacheType(card?.DefaultKvCacheType),
            FlashAttention = "auto",
            ContextSourceLabel = contextSource
        }, value);
    }

    private ModelProfile? FindModelProfile(string modelPath) =>
        _modelProfiles?.Get(modelPath)
        ?? _modelProfiles?.Profiles.FirstOrDefault(profile =>
            string.Equals(Path.GetFileName(profile.ModelId), Path.GetFileName(modelPath),
                StringComparison.OrdinalIgnoreCase));

    private static string NormalizeKvCacheType(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "f16" : value.Trim();

    private static string ModelDraftKey(string path)
    {
        try { return Path.GetFullPath(path.Trim()); }
        catch (Exception) { return path.Trim(); }
    }

    private ModelConfigurationDraft CaptureModelDraft() => new()
    {
        ContextSize = ContextSize,
        GpuLayers = GpuLayers,
        GpuPlacementSelection = GpuPlacementSelection,
        Threads = Threads,
        PromptThreads = PromptThreads,
        Slots = Slots,
        ExtraArgs = ExtraArgs,
        MmprojPath = MmprojPath,
        UseProjector = UseProjector,
        PreserveReasoning = PreserveReasoning,
        KvCacheTypeK = KvCacheTypeK,
        KvCacheTypeV = KvCacheTypeV,
        FlashAttention = FlashAttention,
        ContextShift = ContextShift,
        MemoryLock = MemoryLock,
        NoMemoryMap = NoMemoryMap,
        CpuMoeLayersText = CpuMoeLayersText,
        SpeculativeTypes = SpeculativeTypes,
        DraftModelPath = DraftModelPath,
        DraftGpuLayersText = DraftGpuLayersText,
        SpeculativeNMaxText = SpeculativeNMaxText,
        SpeculativeNMinText = SpeculativeNMinText,
        SpeculativePMinText = SpeculativePMinText,
        AdaptiveEnvelope = BuildAdaptiveEnvelope().Clone(),
        ContextSourceLabel = ContextSourceLabel
    };

    private void ApplyModelDraft(ModelConfigurationDraft draft, string modelPath)
    {
        _modelPathForMmproj = string.IsNullOrWhiteSpace(modelPath) ? null : modelPath;
        MmprojPath = draft.MmprojPath;
        UseProjector = draft.UseProjector;
        ContextSize = draft.ContextSize;
        GpuLayers = draft.GpuLayers;
        GpuPlacementSelection = draft.GpuPlacementSelection;
        Threads = draft.Threads;
        PromptThreads = draft.PromptThreads;
        Slots = draft.Slots;
        ExtraArgs = draft.ExtraArgs;
        PreserveReasoning = draft.PreserveReasoning;
        KvCacheTypeK = NormalizeKvCacheType(draft.KvCacheTypeK);
        KvCacheTypeV = NormalizeKvCacheType(draft.KvCacheTypeV);
        FlashAttention = NormalizeFlashAttention(draft.FlashAttention);
        ContextShift = draft.ContextShift;
        MemoryLock = draft.MemoryLock;
        NoMemoryMap = draft.NoMemoryMap;
        CpuMoeLayersText = draft.CpuMoeLayersText;
        SpeculativeTypes = draft.SpeculativeTypes;
        DraftModelPath = draft.DraftModelPath;
        DraftGpuLayersText = draft.DraftGpuLayersText;
        SpeculativeNMaxText = draft.SpeculativeNMaxText;
        SpeculativeNMinText = draft.SpeculativeNMinText;
        SpeculativePMinText = draft.SpeculativePMinText;
        var adaptive = draft.AdaptiveEnvelope;
        AdaptiveMode = adaptive.Mode;
        AdaptiveMinimumContext = adaptive.MinimumContext;
        AdaptiveMinimumGpuHeadroomBytes = adaptive.MinimumGpuHeadroomBytes;
        AdaptiveAllowGpuLayerReduction = adaptive.AllowGpuLayerReduction;
        AdaptiveAllowContextReduction = adaptive.AllowContextReduction;
        AdaptiveAllowKvPrecisionChange = adaptive.AllowKvPrecisionChange;
        AdaptiveAllowCpuMoePlacement = adaptive.AllowCpuMoePlacement;
        AdaptiveAllowMultiDevicePlacement = adaptive.AllowMultiDevicePlacement;
        AdaptivePreserveAcceleratedBackend = adaptive.PreserveAcceleratedBackend;
        AdaptivePreferredEvidenceAgeDays = Math.Clamp((int)Math.Round(adaptive.PreferredEvidenceAge.TotalDays), 1, 30);
        ContextSourceLabel = draft.ContextSourceLabel;
        _autoSelectedMmprojPath = null;
        _autoSelectedDraftModelPath = null;
    }

    private static string NormalizeFlashAttention(string? value) =>
        string.Equals(value, "on", StringComparison.OrdinalIgnoreCase) ? "on"
        : string.Equals(value, "off", StringComparison.OrdinalIgnoreCase) ? "off"
        : "auto";
    partial void OnPortChanged(int value)
    {
        OnPropertyChanged(nameof(HasUnsavedChanges));
        OnPropertyChanged(nameof(EmbedUrlLabel));
    }
    partial void OnContextSizeChanged(int value)
    {
        OnPropertyChanged(nameof(HasUnsavedChanges));
        ApplyContextFitNote();
    }
    partial void OnGpuLayersChanged(int value)
    {
        if (value == -1)
            GpuPlacementSelection = "All";
        else if (value == 0 && string.Equals(GpuPlacementSelection, "Exact", StringComparison.Ordinal))
            GpuPlacementSelection = "CPU";
        else if (value > 0)
            GpuPlacementSelection = "Exact";
        OnPropertyChanged(nameof(HasUnsavedChanges));
        OnPropertyChanged(nameof(EffectiveOffloadLabel));
        OnPropertyChanged(nameof(IsExactGpuPlacement));
        ApplyContextFitNote();
    }
    partial void OnGpuPlacementSelectionChanged(string value)
    {
        switch (value)
        {
            case "CPU":
            case "Auto":
                GpuLayers = 0;
                break;
            case "All":
                GpuLayers = -1;
                break;
            case "Exact":
                if (GpuLayers <= 0)
                    GpuLayers = 1;
                break;
        }

        OnPropertyChanged(nameof(HasUnsavedChanges));
        OnPropertyChanged(nameof(EffectiveOffloadLabel));
        OnPropertyChanged(nameof(IsExactGpuPlacement));
        ApplyContextFitNote();
    }
    partial void OnThreadsChanged(int value) => OnPropertyChanged(nameof(HasUnsavedChanges));
    partial void OnPromptThreadsChanged(int value)
    {
        OnPropertyChanged(nameof(HasUnsavedChanges));
        OnPropertyChanged(nameof(HasPromptThreadsControl));
    }
    partial void OnSlotsChanged(int value)
    {
        OnPropertyChanged(nameof(HasUnsavedChanges));
        OnPropertyChanged(nameof(HasMissingMmproj));
        OnPropertyChanged(nameof(MmprojHint));
        ApplyContextFitNote();
    }
    partial void OnEmbeddingsModeChanged(bool value) => OnPropertyChanged(nameof(HasUnsavedChanges));
    partial void OnAutoStartChanged(bool value) => OnPropertyChanged(nameof(HasUnsavedChanges));
    partial void OnExtraArgsChanged(string value)
    {
        OnPropertyChanged(nameof(HasUnsavedChanges));
        OnPropertyChanged(nameof(ExtraArgsTrustWarning));
        ApplyContextFitNote();
    }

    // r18 04-llama-server-engine-options.md 4.2: KV cache type changes the fit-math answer, so
    // the context-fit note must recompute when either dropdown changes, same as ExtraArgs above.
    partial void OnKvCacheTypeKChanged(string value)
    {
        OnPropertyChanged(nameof(KvCacheType));
        OnPropertyChanged(nameof(HasUnsavedChanges));
        ApplyContextFitNote();
    }
    partial void OnKvCacheTypeVChanged(string value)
    {
        OnPropertyChanged(nameof(HasUnsavedChanges));
        OnPropertyChanged(nameof(NeedsFlashAttentionForQuantizedV));
        ApplyContextFitNote();
    }
    partial void OnFlashAttentionChanged(string value)
    {
        OnPropertyChanged(nameof(HasUnsavedChanges));
        OnPropertyChanged(nameof(NeedsFlashAttentionForQuantizedV));
        ApplyContextFitNote();
    }
    partial void OnContextShiftChanged(bool value) => OnPropertyChanged(nameof(HasUnsavedChanges));
    partial void OnMemoryLockChanged(bool value) => OnPropertyChanged(nameof(HasUnsavedChanges));
    partial void OnNoMemoryMapChanged(bool value) => OnPropertyChanged(nameof(HasUnsavedChanges));
    partial void OnCpuMoeLayersTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasUnsavedChanges));
        ApplyContextFitNote();
    }
    partial void OnAdaptiveModeChanged(AdaptiveInferenceMode value) => OnPropertyChanged(nameof(HasUnsavedChanges));
    partial void OnAdaptiveMinimumContextChanged(int value) => OnPropertyChanged(nameof(HasUnsavedChanges));
    partial void OnAdaptiveMinimumGpuHeadroomBytesChanged(long value)
    {
        OnPropertyChanged(nameof(AdaptiveMinimumGpuHeadroomMiB));
        OnPropertyChanged(nameof(HasUnsavedChanges));
    }
    partial void OnAdaptiveAllowGpuLayerReductionChanged(bool value) => OnPropertyChanged(nameof(HasUnsavedChanges));
    partial void OnAdaptiveAllowContextReductionChanged(bool value) => OnPropertyChanged(nameof(HasUnsavedChanges));
    partial void OnAdaptiveAllowKvPrecisionChangeChanged(bool value) => OnPropertyChanged(nameof(HasUnsavedChanges));
    partial void OnAdaptiveAllowCpuMoePlacementChanged(bool value) => OnPropertyChanged(nameof(HasUnsavedChanges));
    partial void OnAdaptiveAllowMultiDevicePlacementChanged(bool value) => OnPropertyChanged(nameof(HasUnsavedChanges));
    partial void OnAdaptivePreserveAcceleratedBackendChanged(bool value) => OnPropertyChanged(nameof(HasUnsavedChanges));
    partial void OnAdaptivePreferredEvidenceAgeDaysChanged(int value) => OnPropertyChanged(nameof(HasUnsavedChanges));

    /// <summary>
    /// Empty/0 off, "all" (or any negative) all layers, otherwise N. Public
    /// rather than internal only because Hermaeus.ViewModels does not grant
    /// InternalsVisibleTo and these are pure functions worth testing directly.
    /// </summary>
    public static int ParseCpuMoeLayers(string? text)
    {
        var trimmed = text?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
            return 0;
        if (string.Equals(trimmed, "all", StringComparison.OrdinalIgnoreCase))
            return -1;
        if (!int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            return 0;
        return parsed < 0 ? -1 : parsed;
    }

    public static string FormatCpuMoeLayers(int layers) => layers switch
    {
        0 => string.Empty,
        < 0 => "all",
        _ => layers.ToString(CultureInfo.InvariantCulture)
    };
    partial void OnSpeculativeTypesChanged(string value)
    {
        OnPropertyChanged(nameof(HasUnsavedChanges));
        OnPropertyChanged(nameof(UseNgramDecoding));
        OnPropertyChanged(nameof(UseDraftModelDecoding));
        ApplyDraftFitNote();
    }
    partial void OnDraftModelPathChanged(string value)
    {
        if (!_settingAutoDraftModel)
            _autoSelectedDraftModelPath = null;
        OnPropertyChanged(nameof(HasUnsavedChanges));
        OnPropertyChanged(nameof(HasDetectedDraftModel));
        OnPropertyChanged(nameof(HasMissingDraftModel));
        OnPropertyChanged(nameof(DraftModelHint));
        OnPropertyChanged(nameof(HasDraftModelHint));
        ApplyDraftFitNote();
    }
    partial void OnDraftGpuLayersTextChanged(string value) => OnPropertyChanged(nameof(HasUnsavedChanges));
    partial void OnSpeculativeNMaxTextChanged(string value) => OnPropertyChanged(nameof(HasUnsavedChanges));
    partial void OnSpeculativeNMinTextChanged(string value) => OnPropertyChanged(nameof(HasUnsavedChanges));
    partial void OnSpeculativePMinTextChanged(string value) => OnPropertyChanged(nameof(HasUnsavedChanges));

    private async Task RefreshRuntimeCapabilitiesAsync(string executablePath)
    {
        var generation = ++_runtimeCapabilityGeneration;
        var facts = await LocalModelCapabilityService.ProbeRuntimeAsync(executablePath);
        IReadOnlyList<CapabilityDrift> drift = [];
        LocalModelCapabilities? capabilities = null;
        CapabilityCacheWriteResult? cacheWrite = null;
        if (_capabilityService is not null && File.Exists(ModelPath))
        {
            var probe = await _capabilityService.ProbeWithDriftAsync(ModelPath, executablePath);
            drift = probe.Drift;
            capabilities = probe.Capabilities;
            cacheWrite = probe.CacheWrite;
        }
        RunOnUi(() =>
        {
            if (generation != _runtimeCapabilityGeneration)
                return;

            _runtimeSpeculativeTypes.Clear();
            _localCapabilities = capabilities;
            foreach (var type in facts.SpeculativeTypes)
                _runtimeSpeculativeTypes.Add(type);
            SupportsPromptThreads = facts.SupportsPromptThreads;
            RuntimeCapabilitiesKnown = facts.HelpProbeSucceeded;
            var capabilityStatus = facts.HelpProbeSucceeded
                ? facts.SpeculativeTypes.Count == 0
                    ? "This llama-server advertises no speculative types."
                    : $"Runtime speculative types: {string.Join(", ", facts.SpeculativeTypes)}."
                : "Could not read selected llama-server help. Runtime-only options stay unavailable.";
            RuntimeCapabilityStatus = cacheWrite?.State == CapabilityCacheWriteState.Failed
                ? $"{capabilityStatus} Capability cache persistence failed at '{cacheWrite.Path}': {cacheWrite.Error}"
                : capabilityStatus;
            OnPropertyChanged(nameof(SupportsNgramDecoding));
            OnPropertyChanged(nameof(SupportsDraftModelDecoding));
            OnPropertyChanged(nameof(SupportsPromptThreads));
            OnPropertyChanged(nameof(CanEditNgramDecoding));
            OnPropertyChanged(nameof(CanEditDraftModelDecoding));
            OnPropertyChanged(nameof(HasPromptThreadsControl));
            ApplyContextFitNote();
            ShowCapabilityDrift(drift);
        });
    }

    private void ShowCapabilityDrift(IReadOnlyList<CapabilityDrift> drift)
    {
        if (drift.Count == 0)
            return;

        var affected = drift.Where(change => change.AffectsConfiguredCapability).ToArray();
        if (affected.Length > 0)
        {
            _toasts.ShowDetails("Moss: runtime capability changed", string.Join(" ", affected.Select(change => change.Detail)) + " Check Services before starting.", ToastKind.Warning, 8000);
            return;
        }

        _toasts.ShowDetails("Moss: llama.cpp learned something", string.Join(" ", drift.Select(change => change.Detail)), ToastKind.Info, 7000);
    }

    /// <summary>
    /// r27 03-drafting-and-proof.md 3.4: a draft model is a second allocation.
    /// The combined estimate is shown before the server starts, as information
    /// and never a block: the user may have reasons, and llama.cpp spills to
    /// system memory rather than failing.
    /// Also carries 3.3's refusal and warning, so an incompatible pair is named
    /// here rather than discovered by pressing Start.
    /// </summary>
    private void ApplyDraftFitNote()
    {
        var config = BuildConfig();
        if (config.Speculative is not { RequiresDraftModel: true })
        {
            DraftFitNote = string.Empty;
            return;
        }

        var validation = SpeculativeDecodingValidator.Validate(config);
        if (validation.HasMessage)
        {
            DraftFitNote = validation.Message;
            return;
        }

        var draftPath = config.Speculative.DraftModelPath;
        if (draftPath.Length == 0 || !File.Exists(draftPath))
        {
            DraftFitNote = string.Empty;
            return;
        }

        var draftBytes = new FileInfo(draftPath).Length;
        var targetBytes = TryGetModelFileSizeBytes();
        var vram = _hardwareProfile?.MaxGpuVramBytes ?? 0;
        if (!targetBytes.HasValue || draftBytes <= 0)
        {
            DraftFitNote = !targetBytes.HasValue
                ? "Target model size is Unknown; the combined draft fit cannot be estimated."
                : "Draft model size is Unknown; the combined draft fit cannot be estimated.";
            return;
        }

        var combined = targetBytes.Value + draftBytes;

        DraftFitNote = vram > 0
            ? $"Target plus draft is roughly {FormatGb(combined)} of weights against {FormatGb(vram)} of VRAM."
            : $"Target plus draft is roughly {FormatGb(combined)} of weights.";
    }
}
