using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Hermaeus.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Diagnostics;

namespace Hermaeus.ViewModels;

public partial class MainWindowViewModel : ViewModelBase
{
    private readonly IConversationStore _store;
    private readonly Hermaeus.Services.Recall.RecallIndexingService? _recallIndexing;
    private readonly IToastService _toasts;
    private readonly IRuntimeLogService _logs;
    private readonly ConversationExportService _exports;
    private CancellationTokenSource? _searchCts;
    private readonly ISettingsService _settingsService;
    private bool _refreshingFolderFilters;
    private bool _postSetupInitialized;
    private CancellationTokenSource? _watchedRefreshCts;
    private readonly Dictionary<string, CancellationTokenSource> _pendingMetadataSaves = new();
    private static readonly TimeSpan MetadataSaveDebounce = TimeSpan.FromMilliseconds(500);
    private readonly object _backgroundTaskGate = new();
    private readonly List<Task> _backgroundTasks = [];
    private readonly CancellationTokenSource _backgroundShutdownCts = new();
    private readonly object _shutdownGate = new();
    private Task? _shutdownTask;
    private bool _isShuttingDown;

    public ChatViewModel            Chat     { get; }
    public AgentViewModel           Agent    { get; }
    public SettingsViewModel        Settings { get; }
    public ModelManagementViewModel Models   { get; }
    public RagViewModel             Rag      { get; }
    public ServicesViewModel        Services { get; }
    public BenchmarkViewModel       Benchmarks { get; }
    public LabViewModel             Lab { get; }
    public MediaGenerationViewModel Media { get; }
    public SystemOverviewViewModel  SystemOverview { get; }
    public DoctorViewModel          Doctor { get; }
    public MemoriesViewModel        Memories { get; }
    public LogsViewModel            Logs { get; }
    public SetupWizardViewModel     Wizard { get; }
    public ProjectViewModel         Projects { get; }
    public PaletteViewModel         Palette { get; }
    public ActivityViewModel        Activity { get; }
    public DesktopPetViewModel      Pet { get; }

    public UiBoundCollection<ConversationItemViewModel> Conversations { get; } = [];
    public UiBoundCollection<ToastViewModel> Toasts { get; } = [];
    public UiBoundCollection<ToastViewModel> ToastHistory { get; } = [];
    public UiBoundCollection<string> FolderFilters { get; } = ["All"];
    public Func<string, Task<bool>>? RequestCopyToastDetails { get; set; }

    [ObservableProperty] private bool   _isSidebarOpen = true;
    [ObservableProperty] private string _searchQuery   = string.Empty;
    [ObservableProperty] private string _activePanel   = "chat";
    [ObservableProperty] private string _selectedFolderFilter = "All";
    [ObservableProperty] private bool   _showArchivedConversations;
    [ObservableProperty] private bool   _showQuickChat;
    [ObservableProperty] private bool   _showToastHistory;
    [ObservableProperty] private bool   _doctorHasErrors;
    [ObservableProperty] private bool   _doctorHasWarnings;
    [ObservableProperty] private bool   _doctorIsOk;
    [ObservableProperty] private DoctorActionTarget? _pendingDoctorTarget;

    public bool ShowChat     => ActivePanel == "chat";
    public bool ShowAgent    => ActivePanel == "agent";
    public bool ShowSettings => ActivePanel == "settings";
    public bool ShowModels   => ActivePanel == "models";
    public bool ShowRag      => ActivePanel == "rag";
    public bool ShowServices => ActivePanel == "services";
    public bool ShowBenchmarks => ActivePanel == "benchmarks";
    public bool ShowLab => ActivePanel == "lab";
    public bool ShowMedia => ActivePanel == "media";
    public bool ShowSystem => ActivePanel == "system";
    public bool ShowDoctor => ActivePanel == "doctor";
    public bool ShowMemories => ActivePanel == "memories";
    public bool ShowLogs => ActivePanel == "logs";
    public bool ShowActivity => ActivePanel == "activity";
    public bool ShowWizard => ActivePanel == "wizard";
    public bool SetupIncomplete => !_settingsService.Settings.SetupWizardCompleted;
    public bool ShowSetupResume => SetupIncomplete && !ShowWizard;
    public bool HasPendingAgentAction => Agent.HasDecisionWaiting && !ShowAgent;
    public object ActiveViewModel => ActivePanel switch
    {
        "settings" => Settings,
        "agent"    => Agent,
        "models"   => Models,
        "rag"      => Rag,
        "services" => Services,
        "benchmarks" => Benchmarks,
        "lab"       => Lab,
        "media"     => Media,
        "system"   => SystemOverview,
        "doctor"   => Doctor,
        "memories" => Memories,
        "logs"     => Logs,
        "activity" => Activity,
        "wizard"   => Wizard,
        _          => Chat
    };

    public string WindowTitle
        => ShowChat ? $"Hermaeus - {Chat.ConversationTitle}" : $"Hermaeus - {ActivePanel?.ToUpperInvariant() ?? string.Empty}";

    public MainWindowViewModel(
        IConversationStore store,
        ChatViewModel chat,
        AgentViewModel agent,
        SettingsViewModel settings,
        ModelManagementViewModel models,
        RagViewModel rag,
        ServicesViewModel services,
        BenchmarkViewModel benchmarks,
        LabViewModel lab,
        SystemOverviewViewModel systemOverview,
        DoctorViewModel doctor,
        MemoriesViewModel memories,
        LogsViewModel logs,
        SetupWizardViewModel wizard,
        ProjectViewModel projects,
        ICommandRegistry commands,
        PaletteViewModel palette,
        ActivityViewModel activity,
        ISettingsService settingsService,
        IToastService toasts,
        IRuntimeLogService runtimeLogs,
        ConversationExportService exports,
        MediaGenerationViewModel media,
        Hermaeus.Services.Recall.RecallIndexingService? recallIndexing = null,
        LlamaCppService? llamaCpp = null,
        DesktopPetViewModel? pet = null)
    {
        _recallIndexing = recallIndexing;
        Palette = palette;
        Activity = activity;
        _toasts = toasts;
        _logs = runtimeLogs;
        _exports = exports;
        _settingsService = settingsService;
        _store = store; Chat = chat; Agent = agent; Settings = settings;
        Models = models; Rag = rag; Services = services;
        Chat.AttachManagedServices(services);
        Benchmarks = benchmarks; Lab = lab; SystemOverview = systemOverview; Doctor = doctor; Memories = memories; Logs = logs; Wizard = wizard;
        Projects = projects;
        Media = media;
        Media.RequestServices = () => ShowServicesPanel();
        Pet = pet ?? new DesktopPetViewModel();
        Pet.BindSettings(Settings.Ui);
        // r24 doc 01 1.6: switching a project only ever changes what NEW work
        // inherits. Existing conversations/tasks/datasets are never rewritten.
        Chat.ActiveProjectProvider = () => Projects.ActiveProject;
        Projects.ChatContextProvider = () => (Chat.ConversationTitle, Chat.RagDatasetId, Chat.SelectedModel?.Id ?? string.Empty);
        Projects.AgentWorkspaceProvider = () => Agent.WorkspaceRoot;
        Projects.ProjectSwitched += project =>
        {
            Agent.ActiveProjectId = project?.Id ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(project?.FolderRoot))
                Agent.PrefillWorkspaceRootFromProject(project.FolderRoot);
            Rag.SetDefaultDatasetFromProject(project?.DatasetId ?? string.Empty);
            Palette.SetActiveProject(project?.Id ?? string.Empty, project?.Name ?? string.Empty);
        };
        Palette.RequestNavigate = NavigateToRecallHitAsync;
        // r28 doc 03 3.2: Activity rows reuse the same navigator the palette
        // uses, so there is one answer to "where does a task live".
        Activity.RequestNavigate = NavigateToRecallHitAsync;
        Doctor.RequestNavigate = panel => ActivePanel = panel;
        Doctor.RequestNavigateToTarget = NavigateToDoctorTarget;
        Doctor.RequestOpenUrl = url =>
        {
            try
            {
                Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
            }
            catch (Exception ex)
            {
                _toasts.Show("Could not open browser", ex.Message, ToastKind.Error, 5000);
            }
        };
        Chat.RequestNavigate = panel => ActivePanel = panel;
        Models.RequestNavigate = panel => ActivePanel = panel;
        Services.RequestNavigate = panel => ActivePanel = panel;
        Benchmarks.RequestNavigate = panel => ActivePanel = panel;
        // r25 follow-up: Services reports whether the speech model is installed and
        // sends the user to Doctor to install it, rather than carrying a second,
        // independent install button that never learned it had succeeded.
        if (Services.Stt is { } stt)
            stt.RequestNavigate = panel => ActivePanel = panel;
        if (Settings.Tts is { } tts)
            tts.RequestNavigate = panel => ActivePanel = panel;
        // r19 6.1: memory pill flyout's "Open in Memories" navigates and prefills search.
        Chat.RequestNavigateToMemory = title =>
        {
            ActivePanel = "memories";
            Memories.SearchText = title;
        };
        // r21 3.3: Dataset Manager's "Open in chat" - reuses the exact NewConversation
        // path (Ctrl+N), then attaches and persists the dataset.
        Rag.RequestOpenInChat = dataset => RunBackgroundTaskAsync("open dataset in chat", () => OpenDatasetInChatAsync(dataset));
        // r19 2.2: Doctor has no server-process knowledge of its own; bridge
        // the llama.cpp update flow's stop-before/restart-after to Services.
        Doctor.RequestStopRunningLlamaServersForUpdate = Services.StopRunningLlamaServersForUpdate;
        Doctor.RequestStopRunningEmbeddingServersForModelChange = Services.StopRunningEmbeddingServersForModelChangeAsync;
        Doctor.RequestRestartServers = Services.RestartServersAsync;
        Doctor.RequestSyncServerExecutablePaths = Services.SyncAllExecutablePathsFromConfig;
        // Keep toolbar doctor badge in sync with doctor checks
        Doctor.Checks.CollectionChanged += (_, _) => UpdateDoctorStatus();
        Agent.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(AgentViewModel.HasDecisionWaiting)
                or nameof(AgentViewModel.CurrentTask))
                OnPropertyChanged(nameof(HasPendingAgentAction));
        };
        UpdateDoctorStatus();
        Wizard.WizardCompleted += () =>
        {
            ActivePanel = "chat";
            Chat.RefreshSetupState();
            OnPropertyChanged(nameof(SetupIncomplete));
            OnPropertyChanged(nameof(ShowSetupResume));
            Settings.Reload();
            Services.RefreshAllDetectedModels();
            // r12 03-runtime-vm-correctness.md 3.1: finishing (or skipping)
            // the wizard on first run used to leave the app on a dead chat
            // panel - InitializeAsync had already returned early to show the
            // wizard, so nothing here ever auto-started servers, listed
            // models, or loaded datasets/agent/benchmarks until a restart.
            RunBackgroundTaskAsync("complete post-setup initialization", CompletePostSetupInitializationAsync);
            RunBackgroundTaskAsync("refresh models after setup", async () =>
            {
                Models.ForceRefresh = true;
                await RunOnUiAsync(() => Models.RefreshAsync());
            });
        };
        // allow settings view to request re-running the setup wizard
        Settings.RequestShowSetupWizard = () =>
        {
            Wizard.LoadFromSettings(resetStep: true);
            ActivePanel = "wizard";
        };
        // r29 doc 01 1.1: the Services page hosts the Voice and STT cards, which
        // are the same DI singletons Settings edits. Nothing on Services wrote
        // them to disk, so every edit made there was lost on restart. Route its
        // Save through the one existing save flow rather than adding a second.
        Services.SaveAllSettings = Settings.SaveWithResultAsync;
        Services.MediaSettings = Settings.Llm;
        // Stopped and still-starting managed servers are expected local states.
        // Give the provider the live Services status gate so model refreshes do
        // not turn them into connection warnings. Running, Error, and unmanaged
        // endpoints remain probeable.
        if (llamaCpp is not null)
            llamaCpp.IsBaseUrlExpectedUnavailable = Services.IsManagedServerExpectedUnavailable;
        Chat.PropertyChanged += (s, e) => { if (e.PropertyName == "ConversationTitle") OnPropertyChanged(nameof(WindowTitle)); };
        Chat.ConversationSaved += OnConversationSaved;
        // r27 01 1.3: Chat asks Services what it is waiting on, through a
        // delegate, so the chat view model keeps knowing nothing about Services.
        Chat.WarmingServerProvider = Services.GetWarmingChatServer;
        Chat.ManagedTelemetryRequestFactory = Services.CreateManagedTelemetryRequestAsync;
        // The RAG panel's Ask has no model picker of its own; it uses whatever
        // Chat has selected rather than an often-unset settings default.
        Rag.ChatModelProvider = () => Chat.SelectedModel?.Id ?? string.Empty;
        Services.ServerAvailabilityChanged += (_, _) =>
        {
            RunOnUi(Chat.RefreshWarmingState);
            RunBackgroundTaskAsync("refresh models after server availability change", RefreshModelsAfterServerChangeAsync);
        };
        _toasts.ToastRaised += OnToastRaised;

        Commands = commands;
        RegisterNavigationCommands(commands);
        Chat.RegisterCommands(commands);
        Agent.RegisterCommands(commands);
        Rag.RegisterCommands(commands);
        Services.RegisterCommands(commands);
        Doctor.RegisterCommands(commands);
        Memories.RegisterCommands(commands);
        Models.RegisterCommands(commands);
        Benchmarks.RegisterCommands(commands);
        SystemOverview.RegisterCommands(commands);
        Logs.RegisterCommands(commands);
        Projects.RegisterCommands(commands);
        Activity.RegisterCommands(commands);
    }

    private void NavigateToDoctorTarget(DoctorActionTarget target)
    {
        PendingDoctorTarget = target;
        var resolved = target.Area switch
        {
            "services" => Services.NavigateToDoctorTarget(target),
            _ => true
        };
        ActivePanel = target.Area;
        if (!resolved)
            _toasts.Show("Doctor target unavailable", Services.DoctorNavigationStatus, ToastKind.Warning, 5000);
    }

    public ICommandRegistry Commands { get; }

    /// <summary>doc 04 4.1: navigation is a user action like any other, so it lives in
    /// the registry too. MainWindowViewModel owns ActivePanel, so these register here
    /// rather than on each panel's own ViewModel.</summary>
    private void RegisterNavigationCommands(ICommandRegistry registry)
    {
        void Nav(string id, string title, string area, string shortcut, string panel) => registry.Register(new AppCommand(
            Id: id, Title: title, Area: area, Description: $"Open {title}.",
            Keywords: [area.ToLowerInvariant(), panel],
            Shortcut: shortcut,
            CanExecute: () => true,
            Execute: () => { ActivePanel = panel; return Task.CompletedTask; }));

        Nav("nav.chat", "Chat", "Chat", "Ctrl+1", "chat");
        Nav("nav.agent", "Agent", "Agent", "Ctrl+2", "agent");
        Nav("nav.rag", "RAG", "RAG", "Ctrl+3", "rag");
        Nav("nav.models", "Models", "Models", "Ctrl+4", "models");
        Nav("nav.services", "Services", "Services", "Ctrl+5", "services");
        Nav("nav.benchmarks", "Benchmarks", "Benchmarks", "", "benchmarks");
        Nav("nav.lab", "Lab", "Lab", "", "lab");
        Nav("nav.media", "Media generation", "Media", "", "media");
        Nav("nav.system", "System overview", "System", "", "system");
        Nav("nav.doctor", "Doctor", "Doctor", "", "doctor");
        Nav("nav.memories", "Memories", "Memory", "", "memories");
        Nav("nav.logs", "Logs", "System", "", "logs");
        registry.Register(new AppCommand(
            Id: "nav.activity", Title: "Activity", Area: "Memory",
            Description: "Open Memories with background activity expanded.",
            Keywords: ["activity", "history", "memory"], Shortcut: "",
            CanExecute: () => true,
            Execute: () => { ShowActivityPanel(); return Task.CompletedTask; }));
        Nav("nav.settings", "Settings", "Settings", "", "settings");

        registry.Register(new AppCommand(
            Id: "chat.new-conversation", Title: "New conversation", Area: "Chat",
            Description: "Start a new chat conversation.",
            Keywords: ["new", "chat", "clear"], Shortcut: "Ctrl+N",
            CanExecute: () => true,
            Execute: () => { ActivePanel = "chat"; Chat.NewConversation(); return Task.CompletedTask; }));

        registry.Register(new AppCommand(
            Id: "system.toggle-sidebar", Title: "Toggle sidebar", Area: "Chat",
            Description: "Show or hide the conversation list.",
            Keywords: ["sidebar", "conversations", "toggle"], Shortcut: "",
            CanExecute: () => true,
            Execute: () => { IsSidebarOpen = !IsSidebarOpen; return Task.CompletedTask; }));
    }

    /// <summary>doc 02 2.4: every RecallHit.Target kind must land somewhere real.</summary>
    private async Task NavigateToRecallHitAsync(RecallHit hit)
    {
        var target = hit.Target;
        if (!string.IsNullOrWhiteSpace(target.ConversationId))
        {
            ActivePanel = "chat";
            await Chat.LoadConversationAsync(target.ConversationId);
        }
        else if (!string.IsNullOrWhiteSpace(target.TaskId))
        {
            ActivePanel = "agent";
            await Agent.LoadTaskCommand.ExecuteAsync(target.TaskId);
        }
        else if (!string.IsNullOrWhiteSpace(target.MemoryId))
        {
            ActivePanel = "memories";
            Memories.SearchText = hit.Title;
            await Memories.SearchAsync();
        }
        else if (!string.IsNullOrWhiteSpace(target.DatasetId))
        {
            ActivePanel = "rag";
            var dataset = Rag.Datasets.FirstOrDefault(d => d.Id == target.DatasetId);
            if (dataset is not null) Rag.SelectedDataset = dataset;
        }
    }

    private void UpdateDoctorStatus()
    {
        var errs = Doctor.Checks.Count(c => c.Status == Hermaeus.Core.Models.DoctorCheckStatus.Error);
        var warns = Doctor.Checks.Count(c => c.Status == Hermaeus.Core.Models.DoctorCheckStatus.Warning);
        DoctorHasErrors = errs > 0;
        DoctorHasWarnings = errs == 0 && warns > 0;
        DoctorIsOk = errs == 0 && warns == 0 && Doctor.Checks.Count > 0;
    }

    /// <summary>
    /// r27 01 1.5: the phase breakdown of this view model's own startup work,
    /// so "viewmodels" stops being one opaque number that used to absorb a
    /// five-minute-capable server wait. Empty until <see cref="InitializeAsync"/>
    /// has run.
    /// </summary>
    public IReadOnlyList<StartupPhase> StartupPhases => _startupPhases;
    private readonly List<StartupPhase> _startupPhases = [];

    public async Task InitializeAsync()
    {
        _startupPhases.Clear();
        var phase = Stopwatch.StartNew();

        await LoadConversationsAsync();
        Settings.Reload();
        OnPropertyChanged(nameof(SetupIncomplete));
        OnPropertyChanged(nameof(ShowSetupResume));
        ShowQuickChat = Settings.ShowQuickChat;
        await LoadToastHistoryAsync();
        await Projects.EnsureLoadedAsync();
        Agent.ActiveProjectId = Projects.ActiveProject?.Id ?? string.Empty;
        Palette.SetActiveProject(Projects.ActiveProject?.Id ?? string.Empty, Projects.ActiveProject?.Name ?? string.Empty);
        _startupPhases.Add(new StartupPhase("conversations and projects", phase.ElapsedMilliseconds));

        if (!_settingsService.Settings.SetupWizardCompleted)
        {
            Wizard.LoadFromSettings(resetStep: true);
            ActivePanel = "wizard";
            return;
        }

        await CompletePostSetupInitializationAsync();
    }

    /// <summary>
    /// Everything that only makes sense once setup is complete: RAG/agent/
    /// benchmark data, auto-starting managed servers, and listing chat
    /// models. Called from the normal <see cref="InitializeAsync"/> path and
    /// from the <see cref="SetupWizardViewModel.WizardCompleted"/> handler
    /// (first-run path, r12 03-runtime-vm-correctness.md 3.1); the guard
    /// keeps a startup race between the two from double-running it.
    /// Each step is isolated (r12 3.2) so one failing store (a locked or
    /// corrupt RAG/benchmark database) cannot silently skip every later
    /// step.
    /// r27 01-startup-that-never-waits.md 1.1: the three store loads are
    /// independent and run concurrently, and auto-starting managed servers
    /// has left the awaited chain entirely. Listing models never depended on
    /// auto-start finishing: a server reaching Running raises
    /// <see cref="ServicesViewModel.ServerAvailabilityChanged"/>, which
    /// re-lists with force: true. The one direct call below covers a server
    /// that is ALREADY running (started externally, or while the app was
    /// closed) and will therefore never raise a status transition.
    /// </summary>
    private async Task CompletePostSetupInitializationAsync()
    {
        if (_postSetupInitialized) return;
        _postSetupInitialized = true;

        // Each concurrent step keeps its own RunBackgroundTaskCoreAsync wrapper
        // so every failure still names its own operation in the log, instead of
        // three steps collapsing into one WhenAll exception (r12 3.2).
        // r27 05 5.3: the block is timed as one wall-clock number with its parts
        // underneath, because three overlapping durations printed as a sequence
        // would not add up to anything.
        var block = Stopwatch.StartNew();
        var children = new List<StartupPhase>();
        await Task.WhenAll(
            TimedStepAsync(children, "RAG datasets", () => Rag.LoadDatasetsAsync()),
            TimedStepAsync(children, "agent", () => Agent.LoadAsync()),
            TimedStepAsync(children, "benchmarks", () => Benchmarks.LoadAsync()));
        await Services.RefreshRecommendationsAsync();
        await Doctor.RefreshRecommendationsAsync();
        _startupPhases.Add(new StartupPhase("stores", block.ElapsedMilliseconds,
            children.OrderBy(c => c.Name, StringComparer.Ordinal).ToList(), ChildrenRanConcurrently: true));

        var step = Stopwatch.StartNew();
        await RunBackgroundTaskCoreAsync("ensure Local API running state", () => Settings.EnsureLocalApiRunningStateAsync());
        _startupPhases.Add(new StartupPhase("local API state", step.ElapsedMilliseconds));

        step.Restart();
        await RunBackgroundTaskCoreAsync("load chat and agent models", async () =>
        {
            await Chat.LoadModelsAsync();
            await Agent.LoadAsync();
        });
        _startupPhases.Add(new StartupPhase("chat models", step.ElapsedMilliseconds));
        // Fire and forget: the same isolation and the same log line, without the
        // await. A model load behind a five-minute health deadline is no longer
        // between the user and the model dropdown.
        RunBackgroundTaskAsync("auto-start managed servers", ct => Services.AutoStartAllAsync(ct));
        RunBackgroundTaskAsync("run startup doctor scan", ct => Doctor.RunStartupScanAsync(ct));
        // r24 doc 02 2.1: shortly after startup, bounded, never on the send path.
        if (_recallIndexing is not null)
            RunBackgroundTaskAsync("recall startup backfill", RunRecallStartupBackfillAsync);
        // r24 doc 03 3.4: only if the user opted in; well after startup, never on the send path.
        if (_settingsService.Settings.Rag.RefreshWatchedSourcesOnStart || _settingsService.Settings.Rag.RefreshWatchedSourcesEveryHours > 0)
            RunBackgroundTaskAsync("watched sources automatic refresh", RunWatchedSourceAutomationAsync);
    }

    private async Task RunRecallStartupBackfillAsync(CancellationToken ct)
    {
        // r27 05 5.1: the backfill takes the projection and reads full
        // conversations only for the ids it is actually going to index, rather
        // than deserialising every message of every conversation to discover
        // that most of them are already indexed.
        var summaries = await _store.GetSummariesAsync(includeArchived: true, ct);
        var tasks = await Agent.BuildRecallTaskInputsAsync();
        await _recallIndexing!.RunStartupBackfillAsync(summaries, tasks, _store.GetByIdAsync, ct);
    }

    /// <summary>doc 03 3.4: optional, off by default. Runs one on-start pass after a
    /// delay (well after startup, never on the send path) and then, if configured,
    /// repeats on an interval until shutdown. Never deletes - see
    /// RagViewModel.RunAutomaticWatchedRefreshAsync.</summary>
    private async Task RunWatchedSourceAutomationAsync()
    {
        _watchedRefreshCts = new CancellationTokenSource();
        var ct = _watchedRefreshCts.Token;

        if (_settingsService.Settings.Rag.RefreshWatchedSourcesOnStart)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(30), ct); }
            catch (OperationCanceledException) { return; }
            await Rag.RunAutomaticWatchedRefreshAsync(ct);
        }

        var hours = _settingsService.Settings.Rag.RefreshWatchedSourcesEveryHours;
        while (hours > 0 && !ct.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromHours(hours), ct); }
            catch (OperationCanceledException) { return; }
            await Rag.RunAutomaticWatchedRefreshAsync(ct);
            hours = _settingsService.Settings.Rag.RefreshWatchedSourcesEveryHours;
        }
    }

    public void Shutdown() => _ = ShutdownAsync();

    public Task ShutdownAsync(CancellationToken ct = default)
    {
        lock (_shutdownGate)
            return _shutdownTask ??= ShutdownCoreAsync(ct);
    }
}
