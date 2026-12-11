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

public partial class ServerProcessViewModel : ViewModelBase, IDisposable
{
    private readonly ServerProcessManager  _mgr;
    private readonly ISettingsService      _settings;
    private readonly TrustService         _trust;
    private readonly IToastService         _toasts;
    private readonly IRuntimeLogService    _runtimeLogs;
    private readonly OrphanServerDetector  _orphanDetector;
    private readonly ModelProfileService?  _modelProfiles;
    private readonly IActivityRecorder?    _activity;
    private readonly LocalModelCapabilityService? _capabilityService;
    private readonly IResourceCoordinator? _resourceCoordinator;
    private readonly IManagedRuntimeTuningService? _runtimeTuning;
    private readonly AdaptiveInferenceExperienceService? _adaptiveExperience;
    private readonly RecommendationDerivationService? _recommendationDerivation;
    private readonly ManagedRuntimeRegistry? _runtimeRegistry;
    private readonly IAudioFeedbackService? _audioFeedback;
    private LocalModelCapabilities? _localCapabilities;
    private ServerStatus _lastRecordedStatus = ServerStatus.Stopped;
    private ServerConfig                   _config;
    private OrphanServerInfo? _orphanInfo;
    private string? _lastModelPathForDefaults;
    private string? _modelPathForMmproj;
    private readonly HashSet<string> _dirtyConfigurationFields = new(StringComparer.Ordinal);
    private IReadOnlyDictionary<string, string> _baseConfigurationValues =
        new Dictionary<string, string>(StringComparer.Ordinal);
    private bool _suppressConfigurationTracking;
    private bool _saveInProgress;
    private readonly Dictionary<string, ModelConfigurationDraft> _modelDrafts =
        new(ModelPathSafety.LocalPathComparer);

    /// <summary>
    /// Unsaved runtime settings belong to the selected model. Keeping this
    /// projection in memory prevents a model switch from carrying a
    /// companion, context, or llama-server option into a different model,
    /// while still allowing a deliberate switch back to restore the editor
    /// state the user was working on.
    /// </summary>
    private sealed record ModelConfigurationDraft
    {
        public int ContextSize { get; init; }
        public int GpuLayers { get; init; }
        public string GpuPlacementSelection { get; init; } = "CPU";
        public int Threads { get; init; }
        public int PromptThreads { get; init; }
        public int Slots { get; init; }
        public string ExtraArgs { get; init; } = string.Empty;
        public string MmprojPath { get; init; } = string.Empty;
        public bool UseProjector { get; init; }
        public bool PreserveReasoning { get; init; } = true;
        public string KvCacheTypeK { get; init; } = "f16";
        public string KvCacheTypeV { get; init; } = "f16";
        public string FlashAttention { get; init; } = "auto";
        public bool ContextShift { get; init; }
        public bool MemoryLock { get; init; }
        public bool NoMemoryMap { get; init; }
        public string CpuMoeLayersText { get; init; } = string.Empty;
        public string SpeculativeTypes { get; init; } = string.Empty;
        public string DraftModelPath { get; init; } = string.Empty;
        public string DraftGpuLayersText { get; init; } = string.Empty;
        public string SpeculativeNMaxText { get; init; } = string.Empty;
        public string SpeculativeNMinText { get; init; } = string.Empty;
        public string SpeculativePMinText { get; init; } = string.Empty;
        public AdaptiveInferenceEnvelope AdaptiveEnvelope { get; init; } = new();
        public string ContextSourceLabel { get; init; } = string.Empty;
    }
    private CancellationTokenSource? _autoTuneCts;

    [ObservableProperty] private string       _name;
    [ObservableProperty] private string       _executablePath;
    [ObservableProperty] private string       _modelPath;
    /// <summary>r19 5.3: optional vision projector (--mmproj); empty means text-only.</summary>
    [ObservableProperty] private string       _mmprojPath = string.Empty;
    /// <summary>Retains the configured projector path while controlling whether this server uses it.</summary>
    [ObservableProperty] private bool         _useProjector = true;
    [ObservableProperty] private int          _port;
    [ObservableProperty] private int          _contextSize;
    [ObservableProperty] private int          _gpuLayers;
    [ObservableProperty] private string       _gpuPlacementSelection = "CPU";
    [ObservableProperty] private int          _threads;
    [ObservableProperty] private int          _promptThreads;
    [ObservableProperty] private int          _slots;
    [ObservableProperty] private bool         _embeddingsMode;
    [ObservableProperty] private bool         _autoStart;
    [ObservableProperty] private bool         _preserveReasoning;
    [ObservableProperty] private string       _extraArgs = string.Empty;
    [ObservableProperty] private AdaptiveInferenceMode _adaptiveMode = AdaptiveInferenceMode.Fixed;
    [ObservableProperty] private int          _adaptiveMinimumContext;
    [ObservableProperty] private long         _adaptiveMinimumGpuHeadroomBytes = ResourceHeadroomPolicy.DefaultDeviceStabilityBytes;

    /// <summary>
    /// User-facing MiB projection of the persisted byte headroom value. The
    /// settings contract stays in bytes so admission math does not lose
    /// precision, while the editor avoids asking users to enter raw bytes.
    /// </summary>
    public double AdaptiveMinimumGpuHeadroomMiB
    {
        get => AdaptiveMinimumGpuHeadroomBytes / (1024d * 1024d);
        set
        {
            if (double.IsNaN(value) || double.IsInfinity(value) || value < 0)
                value = 0;

            var bytes = value >= long.MaxValue / (1024d * 1024d)
                ? long.MaxValue
                : (long)Math.Round(value * 1024d * 1024d, MidpointRounding.AwayFromZero);
            AdaptiveMinimumGpuHeadroomBytes = bytes;
        }
    }
    [ObservableProperty] private bool         _adaptiveAllowGpuLayerReduction;
    [ObservableProperty] private bool         _adaptiveAllowContextReduction;
    [ObservableProperty] private bool         _adaptiveAllowKvPrecisionChange;
    [ObservableProperty] private bool         _adaptiveAllowCpuMoePlacement;
    [ObservableProperty] private bool         _adaptiveAllowMultiDevicePlacement;
    [ObservableProperty] private bool         _adaptivePreserveAcceleratedBackend = true;
    [ObservableProperty] private int          _adaptivePreferredEvidenceAgeDays = 7;
    public static IReadOnlyList<AdaptiveInferenceMode> AdaptiveModeOptions { get; } =
        [AdaptiveInferenceMode.Fixed, AdaptiveInferenceMode.Advise, AdaptiveInferenceMode.AdaptAtLaunch];

    // r18 04-llama-server-engine-options.md 4.1: first-class engine options, editable-form
    // fields on the server editor next to Context Size/GPU Layers/Threads/Slots.
    [ObservableProperty] private string       _kvCacheTypeK = "f16";
    [ObservableProperty] private string       _kvCacheTypeV = "f16";
    public string KvCacheType
    {
        get => KvCacheTypeK;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? "f16" : value.Trim();
            KvCacheTypeK = normalized;
            KvCacheTypeV = normalized;
            OnPropertyChanged();
            OnPropertyChanged(nameof(NeedsFlashAttentionForQuantizedV));
            OnPropertyChanged(nameof(HasUnsavedChanges));
            ApplyContextFitNote();
        }
    }
    [ObservableProperty] private string       _flashAttention = "auto";
    [ObservableProperty] private bool         _contextShift;
    [ObservableProperty] private bool         _memoryLock;
    [ObservableProperty] private bool         _noMemoryMap;

    /// <summary>
    /// Mixture-of-Experts CPU offload, as text so the box can be left empty for
    /// "off". Empty or 0 means off; a positive N is --n-cpu-moe N; "all" is
    /// --cpu-moe. See ServerConfig.CpuMoeLayers for why this is not the same
    /// knob as GPU layers.
    /// </summary>
    [ObservableProperty] private string       _cpuMoeLayersText = string.Empty;
    // ── r27 03-drafting-and-proof.md 3.1: speculative decoding, as one section ──
    // The r18 4.4 bool owned a flag that is a list. A second bool beside it
    // would have given two knobs that both own --spec-type and can contradict
    // each other, which is how this area acquires a bug that only shows up in
    // one configuration.

    /// <summary>
    /// The underlying comma-separated `--spec-type` list. Still the stored
    /// shape, because the flag genuinely is a list and the two techniques
    /// compose; the checkboxes below are a view onto it, and each one only ever
    /// adds or removes its own token, so an exotic list set by hand in
    /// settings.json survives being toggled.
    /// </summary>
    [ObservableProperty] private string       _speculativeTypes = string.Empty;

    /// <summary>r27 follow-up: zero extra VRAM, drafts from the prompt and history itself (`ngram-mod`).</summary>
    public bool UseNgramDecoding
    {
        get => HasType(NgramType);
        set => SetType(NgramType, value);
    }

    /// <summary>r27 follow-up: drafts from the MTP head beside the model (`draft-mtp`).</summary>
    public bool UseDraftModelDecoding
    {
        get => HasType(DraftType);
        set => SetType(DraftType, value);
    }

    private const string NgramType = "ngram-mod";
    private const string DraftType = "draft-mtp";
    private readonly HashSet<string> _runtimeSpeculativeTypes = new(StringComparer.OrdinalIgnoreCase);
    private int _runtimeCapabilityGeneration;
    [ObservableProperty] private bool _runtimeCapabilitiesKnown;
    [ObservableProperty] private string _runtimeCapabilityStatus = "Checking selected llama-server capabilities.";

    public bool SupportsNgramDecoding => _runtimeSpeculativeTypes.Contains(NgramType);
    public bool SupportsDraftModelDecoding => _runtimeSpeculativeTypes.Contains(DraftType);
    public bool SupportsPromptThreads { get; private set; }
    public bool CanEditNgramDecoding => CanEdit && (SupportsNgramDecoding || UseNgramDecoding);
    public bool CanEditDraftModelDecoding => CanEdit && (SupportsDraftModelDecoding || UseDraftModelDecoding);
    public bool HasPromptThreadsControl => SupportsPromptThreads || PromptThreads > 0;
    public static IReadOnlyList<string> GpuPlacementOptions { get; } = ["CPU", "Auto", "All", "Exact"];
    public bool IsExactGpuPlacement => string.Equals(GpuPlacementSelection, "Exact", StringComparison.Ordinal);

    private bool HasType(string type) =>
        ParseTypes(SpeculativeTypes).Any(t => string.Equals(t, type, StringComparison.OrdinalIgnoreCase));

    private void SetType(string type, bool enabled)
    {
        var types = ParseTypes(SpeculativeTypes);
        var present = types.Any(t => string.Equals(t, type, StringComparison.OrdinalIgnoreCase));
        if (present == enabled)
            return;

        if (enabled)
            types.Add(type);
        else
            types.RemoveAll(t => string.Equals(t, type, StringComparison.OrdinalIgnoreCase));

        SpeculativeTypes = string.Join(",", types);
        OnPropertyChanged(nameof(UseNgramDecoding));
        OnPropertyChanged(nameof(UseDraftModelDecoding));
    }
    [ObservableProperty] private string       _draftModelPath = string.Empty;
    [ObservableProperty] private string       _draftGpuLayersText = string.Empty;
    [ObservableProperty] private string       _speculativeNMaxText = string.Empty;
    [ObservableProperty] private string       _speculativeNMinText = string.Empty;
    [ObservableProperty] private string       _speculativePMinText = string.Empty;

    /// <summary>r27 3.4: the combined target-plus-draft VRAM estimate, information rather than a block.</summary>
    [ObservableProperty] private string       _draftFitNote = string.Empty;
    public bool HasDraftFitNote => !string.IsNullOrEmpty(DraftFitNote);
    partial void OnDraftFitNoteChanged(string value) => OnPropertyChanged(nameof(HasDraftFitNote));
    [ObservableProperty] private string       _suggestEngineSettingsPreview = string.Empty;

    /// <summary>Verified accepted value set minus f32 (r18 04-llama-server-engine-options.md
    /// 4.0/4.1): f32 only wastes VRAM relative to f16/bf16 for the same precision class, so it
    /// is not offered as a first-class recommendation.</summary>
    public static IReadOnlyList<string> KvCacheTypeOptions { get; } =
        ["f16", "bf16", "q8_0", "q5_1", "q5_0", "q4_1", "q4_0", "iq4_nl"];

    public static IReadOnlyList<string> FlashAttentionOptions { get; } = ["auto", "on", "off"];

    [ObservableProperty] private ServerStatus _status    = ServerStatus.Stopped;
    [ObservableProperty] private string       _logOutput = string.Empty;
    [ObservableProperty] private string       _errorMessage = string.Empty;
    [ObservableProperty] private bool         _logExpanded  = false;
    [ObservableProperty] private bool         _isAutoTuning;
    [ObservableProperty] private string       _autoTuneStatus = string.Empty;
    [ObservableProperty] private bool         _hasOrphan;
    [ObservableProperty] private bool         _canStopOrphan;
    [ObservableProperty] private string       _orphanBannerText = string.Empty;
    [ObservableProperty] private string       _contextFitNote = string.Empty;
    [ObservableProperty] private bool         _hasContextFitWarning;
    [ObservableProperty] private string       _gpuFitBreakdown = string.Empty;
    [ObservableProperty] private string       _admissionReceipt = string.Empty;
    public bool HasAdmissionReceipt => !string.IsNullOrWhiteSpace(AdmissionReceipt);
    public bool HasGpuFitBreakdown => !string.IsNullOrWhiteSpace(GpuFitBreakdown);
    partial void OnGpuFitBreakdownChanged(string value) => OnPropertyChanged(nameof(HasGpuFitBreakdown));

    /// <summary>Names where the current Context Size value came from, empty when the user set it directly.</summary>
    [ObservableProperty] private string       _contextSourceLabel = string.Empty;
    public bool HasContextSourceLabel => !string.IsNullOrEmpty(ContextSourceLabel);
    partial void OnContextSourceLabelChanged(string value) => OnPropertyChanged(nameof(HasContextSourceLabel));

    public string Id => _config.Id;
    public bool ReasoningPreserveAvailable => _modelProfiles?.Get(ModelPath)?.DefaultPreserveReasoning == true;
    public string ReasoningPreserveStatus => ReasoningPreserveAvailable
        ? "Template support is confirmed for this model."
        : "Waiting for a successful model capability probe.";
    public bool IsRunning  => Status == ServerStatus.Running;
    public ManagedRuntimeProcessIdentity? CurrentProcessIdentity => _mgr.CurrentProcessIdentity;
    public bool IsStopped  => Status is ServerStatus.Stopped or ServerStatus.Error;
    public bool IsStarting => Status == ServerStatus.Starting;
    public bool IsError    => Status == ServerStatus.Error;

    /// <summary>
    /// Revision of the complete editable server projection from which this
    /// editor was last merged. Runtime identity is intentionally not used as
    /// a settings revision because it omits fields such as the display name,
    /// paths, and start policy.
    /// </summary>
    public string BaseConfigurationRevision { get; private set; } = string.Empty;

    /// <summary>Fields changed locally since <see cref="BaseConfigurationRevision"/>.</summary>
    public IReadOnlyList<string> DirtyConfigurationFields =>
        _dirtyConfigurationFields.OrderBy(item => item, StringComparer.Ordinal).ToArray();

    /// <summary>
    /// r27 01 1.3: when this server entered <see cref="ServerStatus.Starting"/>,
    /// so Chat can say how long it has been waiting. Null whenever the server is
    /// not starting. Settable so tests can drive an elapsed time without a clock.
    /// </summary>
    public DateTime? StartingSinceUtc { get; set; }
    public bool CanEdit => IsStopped && !IsAutoTuning;
    public bool HasUnsavedChanges =>
        _dirtyConfigurationFields.Count > 0 ||
        _config.Name != Name ||
        _config.ExecutablePath != ExecutablePath ||
        _config.ModelPath != ModelPath ||
        _config.MmprojPath != MmprojPath ||
        _config.UseProjector != UseProjector ||
        _config.Port != Port ||
        _config.ContextSize != ContextSize ||
        PlacementCanonical(_config) != CurrentPlacementCanonical() ||
        _config.Threads != Threads ||
        _config.PromptThreads != PromptThreads ||
        _config.Slots != Slots ||
        _config.EmbeddingsMode != EmbeddingsMode ||
        _config.AutoStart != AutoStart ||
        _config.PreserveReasoning != PreserveReasoning ||
        _config.ExtraArgs != ExtraArgs ||
        EffectiveKvCacheType(_config) != KvCacheType ||
        _config.FlashAttention != FlashAttention ||
        _config.ContextShift != ContextShift ||
        _config.MemoryLock != MemoryLock ||
        _config.NoMemoryMap != NoMemoryMap ||
        _config.CpuMoeLayers != ParseCpuMoeLayers(CpuMoeLayersText) ||
        _config.AdaptiveEnvelope?.CanonicalValue != BuildAdaptiveEnvelope().CanonicalValue ||
        !SpeculativeMatchesConfig();

    /// <summary>
    /// Human-readable configured GPU placement for the Services card. Effective
    /// placement remains a runtime observation and is not guessed here.
    /// </summary>
    public string EffectiveOffloadLabel => GpuPlacementSelection switch
    {
        "CPU" => "0 (CPU)",
        "Auto" => "automatic placement",
        "All" => "all layers",
        "Exact" => $"{GpuLayers} layers (exact)",
        _ => "Unknown placement"
    };

    /// <summary>
    /// The URL RAG/chat actually reach this server at (Settings > RAG used to
    /// duplicate this as an editable "Embed URL" text field; it was always
    /// overwritten by this server's Port on save, so the port here is the
    /// single source of truth - this label just surfaces the result).
    /// </summary>
    public string EmbedUrlLabel => $"http://localhost:{Port}";
    public string ExtraArgsTrustWarning
    {
        get
        {
            var warning = _trust.AnalyzeServerExtraArgs(BuildConfig(), DateTime.UtcNow).FirstOrDefault();
            return warning?.Recommendation ?? string.Empty;
        }
    }

    public string StatusLabel => Status switch
    {
        ServerStatus.Running  => "Running",
        ServerStatus.Starting => "Starting…",
        ServerStatus.Error    => "Error",
        _                     => "Stopped, click Start to launch"
    };

    public string StatusTooltip => Status switch
    {
        ServerStatus.Running  => "The server process is running and passed its health check.",
        ServerStatus.Starting => "Launching the server process and waiting for it to become healthy.",
        ServerStatus.Error    => "The server process failed to start or exited unexpectedly. See the log below.",
        _                     => "The executable is configured but the server process has not been started. This is separate from Doctor's \"found on disk\" check."
    };

    public Action<string>? RequestFilePicker  { get; set; }
    public Action<string>? RequestFolderPicker { get; set; }
    public Func<ServerProcessViewModel, Task>? BeforeStartAsync { get; set; }

    private const int LargeContextSizeThreshold = 16384;
    private const long RamHeadroomBytes = 2_147_483_648; // 2 GiB, matches ModelFitEstimator's RAM headroom

    private HardwareProfile? _hardwareProfile;
    private GgufModelInfo? _ggufInfo;
    private int _contextFitGeneration;
    private string? _autoSelectedMmprojPath;
    private string? _autoSelectedDraftModelPath;
    private bool _settingAutoMmproj;
    private bool _settingAutoDraftModel;

    public UiBoundCollection<string> DetectedModelPaths { get; } = [];
    public UiBoundCollection<string> DetectedMmprojPaths { get; } = [];

    public bool HasMissingModel => !string.IsNullOrWhiteSpace(ModelPath) && !File.Exists(ModelPath);
    public string ModelPathHint => HasMissingModel
        ? $"Configured model is missing: {ModelPath}. Browse for it or choose a verified model; Hermaeus will not substitute another file."
        : string.Empty;

    public bool HasMissingMmproj => !string.IsNullOrWhiteSpace(MmprojPath) && !File.Exists(MmprojPath);
    public string MmprojHint => HasMissingMmproj
        ? $"Configured projector is missing: {MmprojPath}. It is {(UseProjector ? "enabled" : "disabled")} for this server. Browse for it or clear it; the saved path and provenance stay visible until you repair or explicitly clear it."
        : string.Empty;

    [RelayCommand]
    private void ClearMmproj()
    {
        MmprojPath = string.Empty;
        _autoSelectedMmprojPath = null;
    }

    /// <summary>
    /// Local `mtp-*.gguf` files found beside the selected model are listed as
    /// candidates, exactly as <see cref="DetectedMmprojPaths"/> lists projector
    /// candidates. Their filenames do not establish compatibility.
    /// </summary>
    public UiBoundCollection<string> DetectedDraftModelPaths { get; } = [];

    /// <summary>Folder a model-path file picker should open in: the embeddings subfolder for the embeddings server, otherwise the models folder.</summary>
    public string SuggestedModelBrowseDirectory
    {
        get
        {
            var root = _settings.Settings.DataManagement.LocalAiAssetsRoot;
            if (string.IsNullOrWhiteSpace(root)) return string.Empty;
            return EmbeddingsMode
                ? Hermaeus.Services.LocalAiAssetLocator.GetPreferredEmbeddingsDirectory(root)
                : Hermaeus.Services.LocalAiAssetLocator.Detect(root).ModelsDirectory;
        }
    }

    /// <summary>
    /// An unrelated settings save from anywhere else in the app (the Settings
    /// tab's SaveAsync(AppSettings, ...) overload swaps ISettingsService.Settings
    /// wholesale) otherwise leaves this row's _config pointing at the pre-swap
    /// object: still readable, but no longer part of the live settings tree. The
    /// next Start/Save on this row would silently mutate that orphaned object
    /// via SyncToConfig() and then serialize the *live* tree, discarding the
    /// edit with no error. Re-pointing _config at the fresh same-id instance
    /// (called from Rebuild for every already-known server) fixes that. Clean
    /// fields are refreshed from the new object, while dirty fields stay in
    /// the editor and are merged back only when the owner explicitly saves.
    /// </summary>
    public void RebindConfig(ServerConfig cfg)
    {
        ArgumentNullException.ThrowIfNull(cfg);

        // SaveAsync raises SettingsChanged synchronously while the same live
        // object is still in the settings service. The row already copied its
        // editor into that object, so do not treat that event as an external
        // merge and churn the form before the save has completed.
        if (_saveInProgress && ReferenceEquals(_config, cfg))
            return;

        var localValues = EditorConfigurationValues();
        var externalValues = ConfigurationValues(cfg);
        var localDirty = _dirtyConfigurationFields.ToHashSet(StringComparer.Ordinal);
        _config = cfg;

        _suppressConfigurationTracking = true;
        try
        {
            ApplyConfigurationToEditor(cfg, localDirty);
        }
        finally
        {
            _suppressConfigurationTracking = false;
        }

        _baseConfigurationValues = externalValues;
        _dirtyConfigurationFields.Clear();
        foreach (var field in ConfigurationFieldNames)
        {
            if (localDirty.Contains(field)
                && localValues.TryGetValue(field, out var local)
                && externalValues.TryGetValue(field, out var external)
                && !string.Equals(local, external, StringComparison.Ordinal))
                _dirtyConfigurationFields.Add(field);
        }

        BaseConfigurationRevision = ComputeConfigurationRevision(_baseConfigurationValues);
        OnPropertyChanged(nameof(DirtyConfigurationFields));
        OnPropertyChanged(nameof(BaseConfigurationRevision));
        OnPropertyChanged(nameof(HasUnsavedChanges));
    }

    private static readonly string[] ConfigurationFieldNames =
    [
        "name", "executablePath", "modelPath", "mmprojPath", "useProjector", "port",
        "contextSize", "gpuPlacement", "threads", "promptThreads", "slots", "embeddingsMode",
        "autoStart", "preserveReasoning", "extraArgs", "kvCacheTypeK", "kvCacheTypeV",
        "flashAttention", "contextShift", "memoryLock", "noMemoryMap", "cpuMoeLayers",
        "speculativeTypes", "draftModelPath", "draftGpuLayers", "speculativeNMax",
        "speculativeNMin", "speculativePMin", "adaptiveEnvelope"
    ];

    private void TrackConfigurationPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (_suppressConfigurationTracking)
            return;

        var field = ConfigurationFieldForProperty(args.PropertyName);
        if (field is null)
            return;

        var current = EditorConfigurationValues();
        var isBaseValue = _baseConfigurationValues.TryGetValue(field, out var baseValue)
            && current.TryGetValue(field, out var currentValue)
            && string.Equals(baseValue, currentValue, StringComparison.Ordinal);
        if (isBaseValue)
            _dirtyConfigurationFields.Remove(field);
        else
            _dirtyConfigurationFields.Add(field);

        OnPropertyChanged(nameof(DirtyConfigurationFields));
        OnPropertyChanged(nameof(HasUnsavedChanges));
    }
}
