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
    private static string? ConfigurationFieldForProperty(string? propertyName) => propertyName switch
    {
        nameof(Name) => "name",
        nameof(ExecutablePath) => "executablePath",
        nameof(ModelPath) => "modelPath",
        nameof(MmprojPath) => "mmprojPath",
        nameof(UseProjector) => "useProjector",
        nameof(Port) => "port",
        nameof(ContextSize) => "contextSize",
        nameof(GpuLayers) or nameof(GpuPlacementSelection) => "gpuPlacement",
        nameof(Threads) => "threads",
        nameof(PromptThreads) => "promptThreads",
        nameof(Slots) => "slots",
        nameof(EmbeddingsMode) => "embeddingsMode",
        nameof(AutoStart) => "autoStart",
        nameof(PreserveReasoning) => "preserveReasoning",
        nameof(ExtraArgs) => "extraArgs",
        nameof(KvCacheType) or nameof(KvCacheTypeK) => "kvCacheTypeK",
        nameof(KvCacheTypeV) => "kvCacheTypeV",
        nameof(FlashAttention) => "flashAttention",
        nameof(ContextShift) => "contextShift",
        nameof(MemoryLock) => "memoryLock",
        nameof(NoMemoryMap) => "noMemoryMap",
        nameof(CpuMoeLayersText) => "cpuMoeLayers",
        nameof(SpeculativeTypes) => "speculativeTypes",
        nameof(DraftModelPath) => "draftModelPath",
        nameof(DraftGpuLayersText) => "draftGpuLayers",
        nameof(SpeculativeNMaxText) => "speculativeNMax",
        nameof(SpeculativeNMinText) => "speculativeNMin",
        nameof(SpeculativePMinText) => "speculativePMin",
        nameof(AdaptiveMode) or nameof(AdaptiveMinimumContext)
            or nameof(AdaptiveMinimumGpuHeadroomBytes)
            or nameof(AdaptiveAllowGpuLayerReduction)
            or nameof(AdaptiveAllowContextReduction)
            or nameof(AdaptiveAllowKvPrecisionChange)
            or nameof(AdaptiveAllowCpuMoePlacement)
            or nameof(AdaptiveAllowMultiDevicePlacement)
            or nameof(AdaptivePreserveAcceleratedBackend)
            or nameof(AdaptivePreferredEvidenceAgeDays) => "adaptiveEnvelope",
        _ => null
    };

    private Dictionary<string, string> EditorConfigurationValues() => ConfigurationValues(BuildConfig());

    private static Dictionary<string, string> ConfigurationValues(ServerConfig config)
    {
        var speculative = config.Speculative ?? new SpeculativeDecodingConfig();
        var adaptive = config.AdaptiveEnvelope ?? new AdaptiveInferenceEnvelope();
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["name"] = config.Name ?? string.Empty,
            ["executablePath"] = config.ExecutablePath ?? string.Empty,
            ["modelPath"] = config.ModelPath ?? string.Empty,
            ["mmprojPath"] = config.MmprojPath ?? string.Empty,
            ["useProjector"] = config.UseProjector.ToString(),
            ["port"] = config.Port.ToString(CultureInfo.InvariantCulture),
            ["contextSize"] = config.ContextSize.ToString(CultureInfo.InvariantCulture),
            ["gpuPlacement"] = PlacementCanonical(config),
            ["threads"] = config.Threads.ToString(CultureInfo.InvariantCulture),
            ["promptThreads"] = config.PromptThreads.ToString(CultureInfo.InvariantCulture),
            ["slots"] = config.Slots.ToString(CultureInfo.InvariantCulture),
            ["embeddingsMode"] = config.EmbeddingsMode.ToString(),
            ["autoStart"] = config.AutoStart.ToString(),
            ["preserveReasoning"] = config.PreserveReasoning.ToString(),
            ["extraArgs"] = config.ExtraArgs ?? string.Empty,
            ["kvCacheTypeK"] = EffectiveKvCacheType(config),
            ["kvCacheTypeV"] = EffectiveKvCacheType(config),
            ["flashAttention"] = config.FlashAttention ?? string.Empty,
            ["contextShift"] = config.ContextShift.ToString(),
            ["memoryLock"] = config.MemoryLock.ToString(),
            ["noMemoryMap"] = config.NoMemoryMap.ToString(),
            ["cpuMoeLayers"] = config.CpuMoeLayers.ToString(CultureInfo.InvariantCulture),
            ["speculativeTypes"] = string.Join(",", speculative.Types),
            ["draftModelPath"] = speculative.DraftModelPath ?? string.Empty,
            ["draftGpuLayers"] = speculative.DraftGpuLayers?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            ["speculativeNMax"] = speculative.NMax?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            ["speculativeNMin"] = speculative.NMin?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            ["speculativePMin"] = speculative.PMin?.ToString("0.###", CultureInfo.InvariantCulture) ?? string.Empty,
            ["adaptiveEnvelope"] = adaptive.CanonicalValue
        };
    }

    private static string ComputeConfigurationRevision(IReadOnlyDictionary<string, string> values)
    {
        var canonical = string.Join("\n", values.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => $"{pair.Key}={pair.Value}"));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    private void ApplyConfigurationToEditor(ServerConfig config, IReadOnlySet<string> dirty)
    {
        if (!dirty.Contains("name")) Name = config.Name;
        if (!dirty.Contains("executablePath")) ExecutablePath = config.ExecutablePath;
        if (!dirty.Contains("modelPath")) ModelPath = config.ModelPath;
        if (!dirty.Contains("mmprojPath")) MmprojPath = config.MmprojPath;
        if (!dirty.Contains("useProjector")) UseProjector = config.UseProjector;
        if (!dirty.Contains("port")) Port = config.Port;
        if (!dirty.Contains("contextSize")) ContextSize = config.ContextSize;
        if (!dirty.Contains("gpuPlacement"))
        {
            GpuLayers = config.TryGetGpuPlacement(out var placement, out _)
                ? placement?.LegacyGpuLayers ?? 0
                : 0;
            GpuPlacementSelection = PlacementSelection(config);
        }
        if (!dirty.Contains("threads")) Threads = config.Threads;
        if (!dirty.Contains("promptThreads")) PromptThreads = config.PromptThreads;
        if (!dirty.Contains("slots")) Slots = config.Slots;
        if (!dirty.Contains("embeddingsMode")) EmbeddingsMode = config.EmbeddingsMode;
        if (!dirty.Contains("autoStart")) AutoStart = config.AutoStart;
        if (!dirty.Contains("preserveReasoning")) PreserveReasoning = config.PreserveReasoning;
        if (!dirty.Contains("extraArgs")) ExtraArgs = config.ExtraArgs;
        if (!dirty.Contains("kvCacheTypeK") && !dirty.Contains("kvCacheTypeV"))
            KvCacheType = EffectiveKvCacheType(config);
        else
        {
            if (!dirty.Contains("kvCacheTypeK")) KvCacheTypeK = EffectiveKvCacheType(config);
            if (!dirty.Contains("kvCacheTypeV")) KvCacheTypeV = EffectiveKvCacheType(config);
        }
        if (!dirty.Contains("flashAttention")) FlashAttention = config.FlashAttention;
        if (!dirty.Contains("contextShift")) ContextShift = config.ContextShift;
        if (!dirty.Contains("memoryLock")) MemoryLock = config.MemoryLock;
        if (!dirty.Contains("noMemoryMap")) NoMemoryMap = config.NoMemoryMap;
        if (!dirty.Contains("cpuMoeLayers")) CpuMoeLayersText = FormatCpuMoeLayers(config.CpuMoeLayers);

        var speculative = config.Speculative ?? new SpeculativeDecodingConfig();
        if (!dirty.Contains("speculativeTypes")) SpeculativeTypes = string.Join(",", speculative.Types);
        if (!dirty.Contains("draftModelPath")) DraftModelPath = speculative.DraftModelPath;
        if (!dirty.Contains("draftGpuLayers")) DraftGpuLayersText = speculative.DraftGpuLayers?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        if (!dirty.Contains("speculativeNMax")) SpeculativeNMaxText = speculative.NMax?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        if (!dirty.Contains("speculativeNMin")) SpeculativeNMinText = speculative.NMin?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        if (!dirty.Contains("speculativePMin")) SpeculativePMinText = speculative.PMin?.ToString("0.###", CultureInfo.InvariantCulture) ?? string.Empty;

        if (!dirty.Contains("adaptiveEnvelope"))
        {
            var adaptive = config.AdaptiveEnvelope ?? new AdaptiveInferenceEnvelope();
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
        }

        RefreshDetectedModels();
        RefreshDetectedMmprojPaths(ModelPath);
        RefreshDetectedDraftModelPaths(ModelPath);
        ScheduleContextFitRefresh();
    }

    public void RefreshDetectedModels()
    {
        var root = _settings.Settings.DataManagement.LocalAiAssetsRoot;
        var found = EmbeddingsMode
            ? Hermaeus.Services.LocalAiAssetLocator.FindEmbeddingModels(root)
            : Hermaeus.Services.LocalAiAssetLocator.FindGgufModels(root);
        var current = ModelPath;
        DetectedModelPaths.Clear();
        foreach (var path in found)
            DetectedModelPaths.Add(path);
        // r19 2.5: a model path browsed (or previously saved) from outside
        // the scanned assets root never appears in `found`; without the
        // manual free-text fallback box this round removed, the ComboBox
        // would otherwise render blank for it after every rescan.
        if (!string.IsNullOrWhiteSpace(current) && !DetectedModelPaths.Any(path => ModelPathSafety.AreSameLocalPath(path, current)))
            DetectedModelPaths.Insert(0, current);
        // DetectedModelPaths.Clear() fires a CollectionChanged Reset, which the
        // ComboBox bound to it (SelectedItem="{Binding ModelPath}", TwoWay by
        // default) reacts to by resetting its own selection to null - and because
        // the binding is TwoWay, that null immediately writes back into ModelPath,
        // before the foreach above ever repopulates the list. A bare
        // OnPropertyChanged(nameof(ModelPath)) only re-announces whatever ModelPath
        // holds *now* (already nulled by that point), so it cannot undo the loss.
        // Re-assigning the value captured before the refresh pushes the real path
        // back through the binding again, this time against the now-populated list.
        if (!string.IsNullOrWhiteSpace(current) && ModelPath != current)
            ModelPath = current;
    }

    /// <summary>Rescans for projector candidates beside the selected model. Candidates are
    /// displayed for explicit user selection only; a filename is not compatibility evidence
    /// and the sole candidate is never silently selected.</summary>
    private void RefreshDetectedMmprojPaths(string modelPath)
    {
        var modelChanged = !ModelPathSafety.AreSameLocalPath(_modelPathForMmproj, modelPath);
        var current = modelChanged ? string.Empty : MmprojPath;
        if (modelChanged && !string.IsNullOrWhiteSpace(MmprojPath))
        {
            _settingAutoMmproj = true;
            try { MmprojPath = string.Empty; }
            finally { _settingAutoMmproj = false; }
        }

        DetectedMmprojPaths.Clear();

        if (!string.IsNullOrWhiteSpace(modelPath))
        {
            var dir = Path.GetDirectoryName(modelPath);
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
            {
                foreach (var file in Directory.EnumerateFiles(dir, "mmproj-*.gguf").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                    DetectedMmprojPaths.Add(file);
            }
        }

        var hasCurrentCandidate = !string.IsNullOrWhiteSpace(current)
            && DetectedMmprojPaths.Any(path => ModelPathSafety.AreSameLocalPath(path, current));
        if (!string.IsNullOrWhiteSpace(current) && !hasCurrentCandidate)
            DetectedMmprojPaths.Insert(0, current);

        SetAutoMmprojPath(current, string.Empty);
        _modelPathForMmproj = string.IsNullOrWhiteSpace(modelPath) ? null : modelPath;
        OnPropertyChanged(nameof(HasMissingMmproj));
        OnPropertyChanged(nameof(MmprojHint));
    }

    /// <summary>
    /// Rescans for draft-head candidates whenever the model changes. Candidates
    /// are displayed for explicit user selection only. Filename and directory
    /// conventions are not compatibility evidence, so a sole candidate is not
    /// silently selected.
    /// unsloth ships the head in an `MTP/` subdirectory beside the model, so
    /// both that and the model's own directory are scanned.
    /// Populating this path does NOT enable speculative decoding. No flag is
    /// emitted until <see cref="UseDraftModelDecoding"/> is ticked, which is
    /// what keeps this discovery rather than the auto-selection r27 doc 03
    /// declined: nothing about the runtime configuration changes on its own.
    /// </summary>
    private void RefreshDetectedDraftModelPaths(string modelPath)
    {
        var current = DraftModelPath;
        DetectedDraftModelPaths.Clear();

        if (!string.IsNullOrWhiteSpace(modelPath))
        {
            var dir = Path.GetDirectoryName(modelPath);
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
            {
                foreach (var file in EnumerateDraftHeads(dir))
                    DetectedDraftModelPaths.Add(file);

                var mtpDir = Path.Combine(dir, "MTP");
                if (Directory.Exists(mtpDir))
                {
                    foreach (var file in EnumerateDraftHeads(mtpDir))
                        DetectedDraftModelPaths.Add(file);
                }
            }
        }

        var hasCurrentCandidate = !string.IsNullOrWhiteSpace(current)
            && DetectedDraftModelPaths.Any(path => ModelPathSafety.AreSameLocalPath(path, current));
        // A missing persisted path is not a candidate. Keeping it in the
        // dropdown made a deleted draft look like the only useful choice and
        // encouraged a launch with a dead companion. Preserve the path in the
        // editor so it can be explained and cleared, but list only files that
        // exist now.

        SetAutoDraftModelPath(current, string.Empty);

        OnPropertyChanged(nameof(HasDetectedDraftModel));
        OnPropertyChanged(nameof(DraftModelHint));
    }

    private void SetAutoMmprojPath(string path, string soleCandidate)
    {
        _settingAutoMmproj = true;
        try
        {
            if (!ModelPathSafety.AreSameLocalPath(MmprojPath, path))
                MmprojPath = path;
            _autoSelectedMmprojPath = ModelPathSafety.AreSameLocalPath(path, soleCandidate) ? path : null;
        }
        finally { _settingAutoMmproj = false; }
    }

    private void SetAutoDraftModelPath(string path, string soleCandidate)
    {
        _settingAutoDraftModel = true;
        try
        {
            if (!ModelPathSafety.AreSameLocalPath(DraftModelPath, path))
                DraftModelPath = path;
            _autoSelectedDraftModelPath = ModelPathSafety.AreSameLocalPath(path, soleCandidate) ? path : null;
        }
        finally { _settingAutoDraftModel = false; }
    }

    private static IEnumerable<string> EnumerateDraftHeads(string directory)
    {
        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(directory, "mtp-*.gguf").OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch
        {
            yield break;
        }

        foreach (var file in files)
            yield return file;
    }

    /// <summary>True when a draft head was found beside the model, so the draft checkbox is worth offering.</summary>
    public bool HasDetectedDraftModel => DetectedDraftModelPaths.Count > 0;

    public bool HasMissingDraftModel => !string.IsNullOrWhiteSpace(DraftModelPath) && !File.Exists(DraftModelPath);

    public bool HasDraftModelHint => HasMissingDraftModel || !HasDetectedDraftModel;

    /// <summary>Says why the draft checkbox is unavailable, rather than leaving it inert and unexplained.</summary>
    public string DraftModelHint => HasMissingDraftModel
        ? $"The saved draft-model path is stale: {DraftModelPath}. It is not a usable candidate. If this model has a trusted repository mapping, review its current known companions first; otherwise clear it or choose a manually verified companion. Hermaeus will not substitute another model."
        : HasDetectedDraftModel
            ? string.Empty
            : "No mtp-*.gguf draft head was found beside this model. Download one from the model's repository, or pick a file.";

    [RelayCommand]
    private void ClearDraftModel()
    {
        DraftModelPath = string.Empty;
        _autoSelectedDraftModelPath = null;
    }

    public ServerProcessViewModel(
        ServerConfig config,
        ISettingsService settings,
        RedactionService redactor,
        TrustService trust,
        IToastService toasts,
        IRuntimeLogService runtimeLogs,
        OrphanServerDetector? orphanDetector = null,
        HardwareProfile? hardwareProfile = null,
        ModelProfileService? modelProfiles = null,
        IActivityRecorder? activity = null,
        LocalModelCapabilityService? capabilityService = null,
        IResourceCoordinator? resourceCoordinator = null,
        IManagedRuntimeTuningService? runtimeTuning = null,
        AdaptiveInferenceExperienceService? adaptiveExperience = null,
        RecommendationDerivationService? recommendationDerivation = null,
        ManagedRuntimeRegistry? runtimeRegistry = null,
        IAudioFeedbackService? audioFeedback = null)
    {
        _runtimeRegistry = runtimeRegistry;
        _mgr = runtimeRegistry?.GetOrCreate(config.Id)
            ?? new ServerProcessManager(redactor, resourceCoordinator: resourceCoordinator);
        _config   = config;
        _settings = settings;
        _trust = trust;
        _toasts = toasts;
        _runtimeLogs = runtimeLogs;
        _orphanDetector = orphanDetector ?? new OrphanServerDetector();
        _hardwareProfile = hardwareProfile;
        _modelProfiles = modelProfiles;
        _activity = activity;
        _capabilityService = capabilityService;
        _resourceCoordinator = resourceCoordinator;
        _runtimeTuning = runtimeTuning;
        _adaptiveExperience = adaptiveExperience;
        _recommendationDerivation = recommendationDerivation;
        _audioFeedback = audioFeedback;

        _name           = config.Name;
        _executablePath = config.ExecutablePath;
        _modelPath      = config.ModelPath;
        _mmprojPath     = config.MmprojPath;
        _useProjector   = config.UseProjector;
        var adaptive = config.AdaptiveEnvelope ?? new AdaptiveInferenceEnvelope();
        _adaptiveMode = adaptive.Mode;
        _adaptiveMinimumContext = adaptive.MinimumContext;
        _adaptiveMinimumGpuHeadroomBytes = adaptive.MinimumGpuHeadroomBytes;
        _adaptiveAllowGpuLayerReduction = adaptive.AllowGpuLayerReduction;
        _adaptiveAllowContextReduction = adaptive.AllowContextReduction;
        _adaptiveAllowKvPrecisionChange = adaptive.AllowKvPrecisionChange;
        _adaptiveAllowCpuMoePlacement = adaptive.AllowCpuMoePlacement;
        _adaptiveAllowMultiDevicePlacement = adaptive.AllowMultiDevicePlacement;
        _adaptivePreserveAcceleratedBackend = adaptive.PreserveAcceleratedBackend;
        _adaptivePreferredEvidenceAgeDays = Math.Clamp((int)Math.Round(adaptive.PreferredEvidenceAge.TotalDays), 1, 30);
        _lastModelPathForDefaults = string.IsNullOrWhiteSpace(config.ModelPath) ? null : config.ModelPath;
        _modelPathForMmproj = string.IsNullOrWhiteSpace(config.ModelPath) ? null : config.ModelPath;
        _port           = config.Port;
        _contextSize    = config.ContextSize;
        _gpuLayers      = config.GpuLayers;
        _gpuPlacementSelection = PlacementSelection(config);
        _threads        = config.Threads;
        _promptThreads  = config.PromptThreads;
        _slots          = config.Slots;
        _embeddingsMode = config.EmbeddingsMode;
        _autoStart      = config.AutoStart;
        _preserveReasoning = config.PreserveReasoning;
        _extraArgs      = config.ExtraArgs;
        _kvCacheTypeK   = EffectiveKvCacheType(config);
        _kvCacheTypeV   = EffectiveKvCacheType(config);
        _flashAttention = config.FlashAttention;
        _contextShift   = config.ContextShift;
        _memoryLock     = config.MemoryLock;
        _noMemoryMap    = config.NoMemoryMap;
        _cpuMoeLayersText = FormatCpuMoeLayers(config.CpuMoeLayers);
        var speculative = config.Speculative ?? new SpeculativeDecodingConfig();
        _speculativeTypes     = string.Join(",", speculative.Types);
        _draftModelPath       = speculative.DraftModelPath;
        _draftGpuLayersText   = speculative.DraftGpuLayers?.ToString() ?? string.Empty;
        _speculativeNMaxText  = speculative.NMax?.ToString() ?? string.Empty;
        _speculativeNMinText  = speculative.NMin?.ToString() ?? string.Empty;
        _speculativePMinText  = speculative.PMin?.ToString("0.###") ?? string.Empty;

        _baseConfigurationValues = ConfigurationValues(config);
        BaseConfigurationRevision = ComputeConfigurationRevision(_baseConfigurationValues);
        PropertyChanged += TrackConfigurationPropertyChanged;

        _mgr.StatusChanged += s => RunOnUi(() =>
        {
            Status       = s;
            ErrorMessage = _mgr.ErrorMessage;
            if (s is ServerStatus.Starting or ServerStatus.Error)
                LogExpanded = true;
            _runtimeLogs.Add(new RuntimeLogEntry(
                DateTime.UtcNow,
                s == ServerStatus.Error ? RuntimeLogLevel.Error : RuntimeLogLevel.Info,
                RuntimeLogCategory.Service,
                $"{Name} status: {StatusLabel}"));
            NotifyStatusProps();
            RecordServerActivity(s);
        });

        _mgr.LogLine += line => RunOnUi(() =>
        {
            LogOutput = _mgr.GetLog();
            if (!string.IsNullOrWhiteSpace(line))
                _runtimeLogs.Add(MapLog(line));
        });

        RefreshDetectedModels();
        RefreshDetectedMmprojPaths(ModelPath);
        RefreshDetectedDraftModelPaths(ModelPath);
        ScheduleContextFitRefresh();
        _ = RefreshRuntimeCapabilitiesAsync(ExecutablePath);
    }

    /// <summary>doc 04 4.2: managed server start, stop, and crash all record through
    /// Activity, fire-and-forget, off any hot path. Only real transitions
    /// (not construction-time no-ops) are recorded.</summary>
    private void RecordServerActivity(ServerStatus s)
    {
        if (_activity is null || s == _lastRecordedStatus) return;
        var previous = _lastRecordedStatus;
        _lastRecordedStatus = s;

        switch (s)
        {
            case ServerStatus.Running:
                _ = _activity.RecordAsync("services.server-start", Id, ActivityOutcome.Succeeded, $"{Name} started");
                break;
            case ServerStatus.Error:
                _ = _activity.RecordAsync("services.server-crash", Id, ActivityOutcome.Failed, $"{Name} failed", ErrorMessage);
                break;
            case ServerStatus.Stopped when previous == ServerStatus.Running:
                _ = _activity.RecordAsync("services.server-stop", Id, ActivityOutcome.Succeeded, $"{Name} stopped");
                break;
        }
    }

    /// <summary>Called once by the parent <see cref="ServicesViewModel"/> when its
    /// process-lifetime hardware fetch completes (r17 01-gguf-context-and-tuning.md 1.4);
    /// a no-op constructor-time value means the very first render falls back to the flat
    /// threshold rule until this arrives.</summary>
    public void SetHardwareProfile(HardwareProfile profile)
    {
        _hardwareProfile = profile;
        ScheduleContextFitRefresh();
    }

    /// <summary>
    /// Kicks off (or re-kicks) the background GGUF header read backing
    /// <see cref="ContextFitNote"/>/<see cref="HasContextFitWarning"/>. A generation counter
    /// (r12 02-async-and-threading.md 2.3 pattern) discards a slower, older read that completes
    /// after a newer one was already scheduled, so a rapid second edit never gets overwritten
    /// by a stale result.
    /// </summary>
    private void ScheduleContextFitRefresh()
    {
        var generation = ++_contextFitGeneration;
        var modelPath = ModelPath;
        _ = RefreshContextFitAsync(generation, modelPath);
    }

    private async Task RefreshContextFitAsync(int generation, string modelPath)
    {
        GgufModelInfo? info = null;
        if (!string.IsNullOrWhiteSpace(modelPath)
            && modelPath.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)
            && File.Exists(modelPath))
        {
            info = await Task.Run(() => GgufMetadataReader.TryRead(modelPath));
        }

        RunOnUi(() =>
        {
            if (generation != _contextFitGeneration)
                return;
            _ggufInfo = info;
            ApplyContextFitNote();
        });
    }

    private void ApplyContextFitNote()
    {
        GpuFitBreakdown = ComputeGpuFitBreakdown();
        var note = ComputeContextFitNote();
        ContextFitNote = note;
        HasContextFitWarning = !string.IsNullOrEmpty(note);
    }
}
