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

public partial class ServicesViewModel : ViewModelBase
{
    private readonly ISettingsService _settings;
    private readonly RuntimeProfileService _runtimeProfiles;
    private readonly IToastService _toasts;
    private readonly RedactionService _redactor;
    /// <summary>r27 01 1.5: records elapsed-to-healthy per server, since auto-start is no longer inside the startup total.</summary>
    private readonly IStartupTimingService? _startupTiming;
    private readonly TrustService _trust;
    private readonly IRuntimeLogService _runtimeLogs;
    private readonly LocalModelCapabilityService? _capabilityService;
    private readonly OrphanServerDetector _orphanDetector;
    private readonly ISystemInfoService? _systemInfo;
    private readonly IActivityRecorder? _activity;
    private readonly ModelProfileService _modelProfiles;
    private readonly IResourceCoordinator? _resourceCoordinator;
    private readonly IManagedRuntimeTuningService? _runtimeTuning;
    private readonly AdaptiveInferenceExperienceService? _adaptiveExperience;
    private readonly RecommendationDerivationService? _recommendationDerivation;
    private readonly IRecommendationStore? _recommendationStore;
    private readonly RecommendationApplicationService? _recommendationApplication;
    private readonly ManagedRuntimeRegistry? _runtimeRegistry;
    private readonly IAudioFeedbackService? _audioFeedback;
    private HardwareProfile? _hardwareProfile;

    /// <summary>Shared (DI singleton) with <see cref="SettingsViewModel.Tts"/> - voice
    /// provider/process management now lives here; per-channel routing and profiles
    /// stay in Settings, reading the same live instance.</summary>
    public TtsSettingsViewModel Tts { get; }

    /// <summary>r24 doc 05 5.7: speech recognition process/model/device config.</summary>
    public SttSettingsViewModel? Stt { get; }

    /// <summary>
    /// r29 doc 01 1.1: set by the DI root to the single settings save flow
    /// (<see cref="SettingsViewModel.SaveWithResultAsync"/>). The Voice and STT cards on
    /// this page mutate DI singletons shared with Settings, and only that flow
    /// persists them. Null in tests that do not exercise saving.
    /// </summary>
    public Func<Task<bool>>? SaveAllSettings { get; set; }

    /// <summary>Shared provider configuration, persisted only by the existing settings save flow.</summary>
    public LlmDefaultsSettingsViewModel? MediaSettings { get; set; }

    /// <summary>Transient "Saved" confirmation, mirroring the Settings page.</summary>
    [ObservableProperty] private bool _isSaved;

    [RelayCommand]
    private async Task SaveSettingsAsync()
    {
        if (SaveAllSettings is null)
            return;
        IsSaved = false;
        IsSaved = await SaveAllSettings();
        if (IsSaved)
            _ = ResetIsSavedAfterDelayAsync();
    }

    private async Task ResetIsSavedAfterDelayAsync()
    {
        await Task.Delay(2000);
        IsSaved = false;
    }

    public UiBoundCollection<ServerProcessViewModel> Servers { get; } = [];
    public UiBoundCollection<RuntimeProfileViewModel> RuntimeProfiles { get; } = [];
    public UiBoundCollection<RecommendationReviewViewModel> Recommendations { get; } = [];
    [ObservableProperty] private ServerProcessViewModel? _selectedServer;
    [ObservableProperty] private DoctorActionTarget? _pendingDoctorTarget;
    [ObservableProperty] private string _doctorNavigationStatus = string.Empty;
    public bool HasRecommendations => Recommendations.Count > 0;
    public Action<string>? RequestNavigate { get; set; }

    /// <summary>
    /// Resolves a Doctor target against the live Services rows. The stable
    /// server id is the only acceptable item identity; display names and row
    /// order are not remediation authorities. The view consumes the pending
    /// target to scroll to and focus the named editor control.
    /// </summary>
    public bool NavigateToDoctorTarget(DoctorActionTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!string.Equals(target.Area, "services", StringComparison.OrdinalIgnoreCase))
            return false;

        PendingDoctorTarget = target;
        DoctorNavigationStatus = string.Empty;
        if (string.IsNullOrWhiteSpace(target.ItemId)
            || !target.Section.StartsWith("managed-server", StringComparison.Ordinal))
            return true;

        var server = Servers.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, target.ItemId, StringComparison.Ordinal));
        if (server is null)
        {
            DoctorNavigationStatus = $"Doctor target unavailable: managed server '{target.ItemId}' is no longer configured.";
            return false;
        }

        SelectedServer = server;
        return true;
    }

    /// <summary>
    /// Loads current and accepted managed-server recommendations after startup
    /// has selected the settings data root. Other recommendation kinds remain
    /// owned by their source page and are not shown as Services actions.
    /// </summary>
    public async Task RefreshRecommendationsAsync(CancellationToken ct = default)
    {
        if (_recommendationStore is null || _recommendationApplication is null)
            return;
        try
        {
            var rows = await _recommendationStore.QueryAsync(new RecommendationQuery { Limit = 32 }, ct);
            var servers = _settings.Settings.ManagedServers.ToDictionary(server => server.Id, StringComparer.Ordinal);
            var cards = rows
                .Where(row => row.Status is RecommendationStatus.Current or RecommendationStatus.Accepted
                    && string.Equals(row.ProposedPatch.TargetDomain, ManagedServerRecommendationPatch.TargetDomain, StringComparison.Ordinal))
                .Select(row => new RecommendationReviewViewModel(
                    row,
                    _recommendationApplication,
                    servers.GetValueOrDefault(row.TargetIdentity),
                    () => RefreshRecommendationsAsync(),
                    RequestNavigate))
                .ToList();
            RunOnUi(() =>
            {
                Recommendations.Clear();
                foreach (var card in cards)
                    Recommendations.Add(card);
                OnPropertyChanged(nameof(HasRecommendations));
            });
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // A store timeout is not a reason to make the Services page fail.
        }
    }

    public void RefreshAllDetectedModels()
    {
        foreach (var server in Servers)
            server.RefreshDetectedModels();
    }

    public event EventHandler? ServerAvailabilityChanged;
    private string? _lastAvailabilityFingerprint;

    /// <summary>
    /// Live "any managed server running" flag (r16 03-workbench-and-desktop.md
    /// 3.2), replacing the nav dot's old <c>AnyRunningConverter</c> binding.
    /// That converter only re-ran when the <see cref="Servers"/> PROPERTY
    /// changed (a full rebuild), not on a per-item <c>Status</c> transition
    /// or in-place collection mutation, so Start/Stop/crash left the dot
    /// showing a stale snapshot - a window r12's rebuild-storm fingerprint
    /// fix made longer, not shorter. Raised in the same places per-server
    /// Status changes already flow through.
    /// </summary>
    public bool AnyServerRunning => Servers.Any(s => s.Status == ServerStatus.Running);

    /// <summary>
    /// The non-embedding managed server is the owner of Chat launch settings.
    /// Chat can expose a compact projection of this row without creating a
    /// second settings owner or a second launch path.
    /// </summary>
    public ServerProcessViewModel? ChatServer => Servers.FirstOrDefault(server => !server.EmbeddingsMode);

    /// <summary>
    /// Identifies a loopback llama.cpp endpoint that belongs to a managed
    /// server currently known to be stopped. Remote endpoints and servers in
    /// Starting remain probeable because this view model cannot establish that
    /// they are intentionally unavailable.
    /// </summary>
    public bool IsManagedServerStopped(string baseUrl)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var endpoint) || !endpoint.IsLoopback)
            return false;

        return Servers.Any(server =>
            !server.EmbeddingsMode &&
            server.Port == endpoint.Port &&
            server.Status == ServerStatus.Stopped);
    }

    /// <summary>
    /// Identifies a loopback llama.cpp endpoint whose unavailable model list is
    /// expected because the managed server is stopped or is still in its
    /// health-wait startup phase. Error is deliberately excluded so a genuine
    /// startup failure remains visible.
    /// </summary>
    public bool IsManagedServerExpectedUnavailable(string baseUrl)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var endpoint) || !endpoint.IsLoopback)
            return false;

        return Servers.Any(server =>
            !server.EmbeddingsMode &&
            server.Port == endpoint.Port &&
            server.Status is ServerStatus.Stopped or ServerStatus.Starting);
    }

    public RuntimeKind[] RuntimeKinds { get; } =
    [
        RuntimeKind.LlamaCpp,
        RuntimeKind.Ollama,
        RuntimeKind.OpenAiCompatible
    ];

    public ServicesViewModel(
        ISettingsService settings,
        RuntimeProfileService runtimeProfiles,
        IToastService toasts,
        RedactionService redactor,
        TrustService trust,
        IRuntimeLogService runtimeLogs,
        TtsSettingsViewModel tts,
        OrphanServerDetector? orphanDetector = null,
        ISystemInfoService? systemInfo = null,
        ModelProfileService? modelProfiles = null,
        IActivityRecorder? activity = null,
        SttSettingsViewModel? stt = null,
        IStartupTimingService? startupTiming = null,
        LocalModelCapabilityService? capabilityService = null,
        IResourceCoordinator? resourceCoordinator = null,
        IManagedRuntimeTuningService? runtimeTuning = null,
        AdaptiveInferenceExperienceService? adaptiveExperience = null,
        RecommendationDerivationService? recommendationDerivation = null,
        IRecommendationStore? recommendationStore = null,
        RecommendationApplicationService? recommendationApplication = null,
        ManagedRuntimeRegistry? runtimeRegistry = null,
        IAudioFeedbackService? audioFeedback = null)
    {
        _startupTiming = startupTiming;
        _settings = settings;
        _runtimeProfiles = runtimeProfiles;
        _toasts = toasts;
        _redactor = redactor;
        _trust = trust;
        _runtimeLogs = runtimeLogs;
        Tts = tts;
        Stt = stt;
        _orphanDetector = orphanDetector ?? new OrphanServerDetector();
        _systemInfo = systemInfo;
        _activity = activity;
        _capabilityService = capabilityService;
        _resourceCoordinator = resourceCoordinator;
        _runtimeTuning = runtimeTuning;
        _adaptiveExperience = adaptiveExperience;
        _recommendationDerivation = recommendationDerivation;
        _recommendationStore = recommendationStore;
        _recommendationApplication = recommendationApplication;
        _runtimeRegistry = runtimeRegistry;
        _audioFeedback = audioFeedback;
        _modelProfiles = modelProfiles ?? new ModelProfileService(settings);
        Rebuild();
        _settings.SettingsChanged += (_, _) =>
        {
            RunOnUi(Rebuild);
            _ = RefreshRecommendationsAsync();
        };
        if (_systemInfo is not null)
            _ = LoadHardwareProfileAsync();
    }

    /// <summary>Fetches the process-lifetime <see cref="HardwareProfile"/> once (r13 1.5 cache,
    /// reused here) and hands it to every server row so each can compute a KV-cache-aware
    /// context-fit warning (r17 01-gguf-context-and-tuning.md 1.4) instead of the flat
    /// threshold fallback.</summary>
    private async Task LoadHardwareProfileAsync()
    {
        var profile = await _systemInfo!.GetHardwareProfileAsync();
        RunOnUi(() =>
        {
            _hardwareProfile = profile;
            foreach (var server in Servers)
                server.SetHardwareProfile(profile);
        });
    }

    /// <summary>
    /// Builds live Chat telemetry from the managed server row that owns the
    /// serving process. Process identity comes from the child process itself,
    /// never from a port lookup. Incomplete configuration or hardware facts
    /// remain incomplete rather than being guessed.
    /// </summary>
    public async Task<RuntimeTelemetryRequest?> CreateManagedTelemetryRequestAsync(
        string modelId,
        CancellationToken ct = default)
    {
        var server = Servers.FirstOrDefault(item =>
            item.IsRunning
            && !item.EmbeddingsMode
            && (string.IsNullOrWhiteSpace(modelId)
                || string.Equals(item.ModelPath, modelId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(Path.GetFileName(item.ModelPath), modelId, StringComparison.OrdinalIgnoreCase)));
        if (server is null || server.CurrentProcessIdentity is not { } process)
            return null;

        var config = server.BuildConfig();
        var runtime = await RuntimeIdentityFactory.CreateRuntimeIdentityAsync(config.ExecutablePath, null, ct);
        var gguf = File.Exists(config.ModelPath)
            ? await Task.Run(() => GgufMetadataReader.TryRead(config.ModelPath), ct)
            : null;
        var model = RuntimeIdentityFactory.CreateModelIdentity(config.ModelPath, gguf);
        var hardware = new HardwareIdentityV2(
            Environment.OSVersion.Platform.ToString(),
            RuntimeInformation.ProcessArchitecture.ToString(),
            string.IsNullOrWhiteSpace(_hardwareProfile?.GpuName) ? string.Empty : "unknown",
            _hardwareProfile?.GpuName ?? string.Empty,
            _hardwareProfile is { MaxGpuVramBytes: > 0 } profile ? profile.MaxGpuVramBytes : null,
            _hardwareProfile is { TotalRamBytes: > 0 } ram ? ram.TotalRamBytes : null,
            string.Empty,
            "single",
            IdentityCompleteness.Incomplete);
        var speculative = config.Speculative ?? new SpeculativeDecodingConfig();
        var companionIdentity = string.IsNullOrWhiteSpace(speculative.DraftModelPath)
            ? string.Empty
            : RuntimeIdentityFactory.CreateModelIdentity(speculative.DraftModelPath, null).StableId;
        var configuration = ConfigurationIdentityFactory.Create(config, companionIdentity);
        var fingerprint = new EmpiricalProfileFingerprintV2(runtime, model, hardware, configuration);
        return new RuntimeTelemetryRequest(
            $"chat-{server.Id}", process.ProcessId, process.StartedAtUtc,
            runtime, fingerprint, IncludeDeviceTotals: true);
    }

    /// <summary>Re-checks every non-Running server's port for a leftover process (r9 02-server-lifecycle.md 2.3). Startup and Services-view-refresh entry point.</summary>
    [RelayCommand]
    public async Task RefreshOrphanDetectionAsync()
    {
        foreach (var server in Servers.ToList())
            await server.RefreshOrphanStatusAsync();
    }

    /// <summary>doc 04 4.1: registered next to the ViewModel that owns the action.</summary>
    public void RegisterCommands(ICommandRegistry registry)
    {
        registry.Register(new AppCommand(
            Id: "services.refresh-orphan-detection", Title: "Check for leftover server processes", Area: "Services",
            Description: "Re-check every stopped managed server's port for a leftover process.",
            Keywords: ["services", "orphan", "port", "refresh"], Shortcut: "",
            CanExecute: () => true,
            Execute: () => RefreshOrphanDetectionCommand.ExecuteAsync(null)));
    }

    /// <summary>
    /// r12 01-settings-lifecycle.md 1.4: <see cref="ISettingsService.SettingsChanged"/>
    /// fires after every save, so this used to run on every settings save of
    /// anything (a UI font-size tweak included): Clear/re-add churned every
    /// <see cref="ServerProcessViewModel"/> (losing UI state like expanded
    /// logs, leaking the <see cref="ServerProcessManager"/> of any row whose
    /// config was removed), and unconditionally fired
    /// <see cref="ServerAvailabilityChanged"/> plus a full orphan port scan.
    /// Now it diffs by config id (reusing unchanged rows, disposing dropped
    /// ones) and only fires the availability event/orphan scan when the
    /// server set, ports, or paths actually changed.
    /// </summary>
    private void Rebuild()
    {
        Hermaeus.Services.SettingsService.NormalizeManagedServers(_settings.Settings.ManagedServers);
        var configs = _settings.Settings.ManagedServers;
        var selectedId = SelectedServer?.Id;

        // Ensure we always have the two default slots
        while (configs.Count < 2)
            configs.Add(new ServerConfig
            {
                Name = configs.Count == 0 ? "Chat" : "Embeddings",
                Port = configs.Count == 0 ? 8080 : 8081,
                EmbeddingsMode = configs.Count == 1
            });

        ResolveInstalledManagedExecutables(configs);

        var configIds = new HashSet<string>(configs.Select(c => c.Id));
        var existing = Servers.ToDictionary(s => s.Id);

        foreach (var stale in Servers.Where(s => !configIds.Contains(s.Id)).ToList())
        {
            if (ReferenceEquals(stale, SelectedServer))
                SelectedServer = null;
            stale.PropertyChanged -= OnServerPropertyChanged;
            Servers.Remove(stale);
            stale.Dispose();
        }

        for (var index = 0; index < configs.Count; index++)
        {
            var cfg = configs[index];
            if (existing.TryGetValue(cfg.Id, out var current))
            {
                var currentIndex = Servers.IndexOf(current);
                if (currentIndex != index)
                    Servers.Move(currentIndex, index);
                current.RebindConfig(cfg);
                current.RefreshDetectedModels();
            }
            else
            {
                var vm = new ServerProcessViewModel(cfg, _settings, _redactor, _trust, _toasts, _runtimeLogs, _orphanDetector, _hardwareProfile, _modelProfiles, _activity, _capabilityService, _resourceCoordinator, _runtimeTuning, _adaptiveExperience, _recommendationDerivation, _runtimeRegistry, _audioFeedback)
                {
                    BeforeStartAsync = StopSamePortPeersBeforeStartAsync
                };
                vm.PropertyChanged += OnServerPropertyChanged;
                Servers.Insert(index, vm);
            }
        }

        if (selectedId is not null)
            SelectedServer = Servers.FirstOrDefault(server =>
                string.Equals(server.Id, selectedId, StringComparison.Ordinal));

        RuntimeProfiles.Clear();
        foreach (var profile in _runtimeProfiles.Profiles)
            RuntimeProfiles.Add(new RuntimeProfileViewModel(profile));

        OnPropertyChanged(nameof(AnyServerRunning));
        OnPropertyChanged(nameof(ChatServer));

        var fingerprint = BuildAvailabilityFingerprint(configs);
        if (!string.Equals(_lastAvailabilityFingerprint, fingerprint, StringComparison.Ordinal))
        {
            _lastAvailabilityFingerprint = fingerprint;
            ServerAvailabilityChanged?.Invoke(this, EventArgs.Empty);
            _ = RefreshOrphanDetectionAsync();
        }
    }

    private static string BuildAvailabilityFingerprint(IEnumerable<ServerConfig> configs) =>
        string.Join("|", configs.Select(c => $"{c.Id}:{c.Port}:{c.ExecutablePath}:{c.ModelPath}"));

    private void ResolveInstalledManagedExecutables(IEnumerable<ServerConfig> configs)
    {
        var assetsRoot = _settings.Settings.DataManagement.LocalAiAssetsRoot?.Trim();
        if (string.IsNullOrWhiteSpace(assetsRoot))
            return;

        string installPath;
        try
        {
            installPath = Path.Combine(Path.GetFullPath(assetsRoot), "llama-server");
        }
        catch (ArgumentException)
        {
            return;
        }

        var resolved = LlamaServerSetupService.ResolveInstalledExecutable(installPath);
        if (string.IsNullOrWhiteSpace(resolved))
            return;

        foreach (var config in configs)
        {
            var configured = config.ExecutablePath?.Trim() ?? string.Empty;
            if (IsDefaultLlamaServerPath(configured) || IsMissingPathUnderInstall(configured, installPath))
                config.ExecutablePath = resolved;
        }
    }

    private static bool IsDefaultLlamaServerPath(string path)
    {
        var fileName = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        return string.Equals(fileName, "llama-server", StringComparison.OrdinalIgnoreCase)
            || string.Equals(fileName, "llama-server.exe", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsMissingPathUnderInstall(string path, string installPath)
    {
        if (string.IsNullOrWhiteSpace(path) || File.Exists(path))
            return false;

        try
        {
            var fullPath = Path.GetFullPath(path);
            var fullRoot = Path.GetFullPath(installPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            return fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase)
                && Path.GetFileName(fullPath).StartsWith("llama-server", StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// r19 2.2: stops every currently-Running managed server whose executable
    /// looks like a llama-server binary, ahead of an in-place llama.cpp
    /// update, so the update flow can restart precisely that set afterward
    /// (and so a superseded version directory becomes prunable immediately
    /// instead of staying locked until the next app restart). Returns the
    /// stopped servers' ids.
    /// </summary>
    public IReadOnlyList<string> StopRunningLlamaServersForUpdate()
    {
        var stopped = new List<string>();
        foreach (var server in Servers)
        {
            if (server.Status == ServerStatus.Running && LooksLikeLlamaServerExecutable(server.ExecutablePath))
            {
                server.StopIfRunning();
                stopped.Add(server.Id);
            }
        }
        return stopped;
    }
}
