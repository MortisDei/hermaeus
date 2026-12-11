using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using Hermaeus.Agent.Models;
using Hermaeus.Agent.Services;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Hermaeus.Rag;
using Hermaeus.Rag.Models;
using Hermaeus.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Hermaeus.ViewModels;

public partial class ChatViewModel : ViewModelBase
{
    private readonly ILlmService _llm;
    private readonly IConversationStore _store;
    private readonly ISettingsService _settings;
    private readonly ISystemInfoService? _systemInfo;
    private readonly ITtsService _tts;
    private readonly IToastService _toasts;
    private readonly IMemoryStore _memoryStore;
    private readonly IRuntimeLogService _runtimeLogs;
    private readonly ModelProfileService _profiles;
    private readonly IConversationMemoryService _conversationMemory;
    private readonly ConversationExportService _exports;
    private readonly ChatTraceService? _chatTraces;
    private readonly EvalEngine _evalEngine;
    private readonly IWorkspaceActivationService? _workspaceActivation;
    private readonly MemoryInjectionService? _memoryInjection;
    private readonly ILessonStore? _lessons;
    private readonly IVoiceOrchestrator? _voice;
    private readonly ChatArtifactService? _artifacts;
    private readonly RagQueryService? _rag;
    private readonly Hermaeus.Services.Recall.RecallIndexingService? _recallIndexing;
    private readonly Hermaeus.Services.Recall.RecallService? _recallSearch;
    private readonly IProjectStateStore? _projectState;
    public LiveModelTelemetryViewModel? Telemetry { get; }
    public Func<string, CancellationToken, Task<RuntimeTelemetryRequest?>>? ManagedTelemetryRequestFactory { get; set; }
    private bool _suppressRagDatasetWrite;
    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _ttsCts;
    private CancellationTokenSource? _contextUsageCts;
    private DateTime _modelsLoadedAtUtc = DateTime.MinValue;
    private Task? _loadModelsTask;
    private bool _refreshingModelSelection;
    private ChatTokenUsage _contextUsage = new(0, 0, 0);

    [RelayCommand]
    private async Task OpenTelemetryAsync(CancellationToken ct)
    {
        if (Telemetry is null)
            return;
        if (ManagedTelemetryRequestFactory is null)
        {
            Telemetry.Status = "Telemetry is unavailable until a managed local server is running.";
            return;
        }

        try
        {
            var request = await ManagedTelemetryRequestFactory(SelectedModel?.Id ?? string.Empty, ct);
            ct.ThrowIfCancellationRequested();
            if (request is null)
            {
                Telemetry.Status = "No matching managed local Chat process is running.";
                return;
            }
            await Telemetry.OpenAsync(request, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
                Telemetry.Status = $"Telemetry unavailable: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task CloseTelemetryAsync()
    {
        OpenTelemetryCommand.Cancel();
        if (Telemetry is null) return;
        try { await Telemetry.CloseAsync(); }
        catch (Exception ex) { Telemetry.Status = $"Telemetry stopped: {ex.Message}"; }
    }

    /// <summary>
    /// Every message across every branch, flat (r25 doc 01). The tree lives in
    /// <see cref="MessageViewModel.ParentId"/>. Persistence writes this whole
    /// list, so a branch you navigated away from is still saved, still
    /// searchable and still in Recall.
    /// </summary>
    public UiBoundCollection<MessageViewModel> Messages        { get; } = [];

    /// <summary>
    /// Windowed view over the ACTIVE PATH that the chat view actually renders
    /// (r8 03-performance.md 3.4, retargeted from the flat list by r25 doc 01):
    /// opening a long conversation only materializes the most recent
    /// <see cref="MessageWindowSize"/> message controls instead of every message
    /// ever sent. Persistence operates on the full <see cref="Messages"/> tree;
    /// prompt history, token accounting and memory extraction operate on the
    /// active path, never on this window.
    /// </summary>
    public UiBoundCollection<MessageViewModel> VisibleMessages { get; } = [];
    private const int MessageWindowSize = 100;
    private int _revealedEarlierMessageCount;

    /// <summary>
    /// r25 doc 01: which leaf of the tree is being shown. Empty means the last
    /// message in stored order, which is what an unbranched conversation means.
    /// </summary>
    private string _activeLeafIdStorage = string.Empty;

    /// <summary>Assigning through a property keeps <see cref="ActivePath"/>'s memo honest;
    /// a stale path here renders the wrong conversation.</summary>
    private string _activeLeafId
    {
        get => _activeLeafIdStorage;
        set
        {
            _activeLeafIdStorage = value;
            InvalidateActivePath();
        }
    }

    /// <summary>
    /// The root-to-leaf path currently being shown. Everything that reasons about
    /// "the conversation so far" uses this, not <see cref="Messages"/>.
    ///
    /// Memoized: this is read from a bound property (<see cref="HasEarlierMessages"/>),
    /// from the per-keystroke context estimate, and from the send path, and
    /// recomputing an O(n) walk plus a dictionary on every read would make a long
    /// conversation pay for the tree on every keypress.
    /// </summary>
    public IReadOnlyList<MessageViewModel> ActivePath
    {
        get
        {
            if (_cachedActivePath is not null)
                return _cachedActivePath;
            _cachedActivePath = ConversationTree.ActivePath(Messages, _activeLeafId);
            return _cachedActivePath;
        }
    }

    private IReadOnlyList<MessageViewModel>? _cachedActivePath;

    /// <summary>Invalidated whenever the tree or the active leaf changes.</summary>
    private void InvalidateActivePath() => _cachedActivePath = null;

    /// <summary>
    /// r25 doc 01 1.4: set for exactly one send, when edit-and-resend needs the
    /// new user message to become a SIBLING of the edited one rather than
    /// extending the active path. Cleared as soon as that send consumes it.
    /// </summary>
    private string? _pendingParentIdOverride;

    /// <summary>
    /// r25 doc 01 1.3: set for exactly one send, by regenerate, so the existing
    /// question is reused and only the answer branches. Without this a
    /// regenerate would duplicate the question as a sibling of itself.
    /// </summary>
    private MessageViewModel? _reuseUserMessage;

    /// <summary>The id the next message should hang off: the tail of the active path.</summary>
    private string CurrentLeafId()
    {
        var path = ActivePath;
        return path.Count == 0 ? string.Empty : path[^1].Id;
    }

    // Tracks the skip offset and total Messages count used to build the
    // current VisibleMessages, so a plain send (append at the tail) can add
    // just the new item(s) instead of Clear()-ing the whole collection. A
    // full Clear/rebuild collapses the ItemsControl's realized containers to
    // zero, which snaps the chat ScrollViewer back to the top before the
    // explicit scroll-to-bottom call catches up.
    private int _visibleWindowSkip = -1;
    private int _visibleWindowMessageCount;

    public bool HasEarlierMessages => ActivePath.Count > MessageWindowSize + _revealedEarlierMessageCount;
    public UiBoundCollection<LlmModel>         AvailableModels { get; } = [];

    /// <summary>r21 1.2: "Knowledge" dataset picker list, refreshed only when
    /// the flyout opens (doc 03.1: no event plumbing between RagViewModel
    /// and ChatViewModel).</summary>
    public UiBoundCollection<RagDataset> AvailableRagDatasets { get; } = [];

    /// <summary>Sentinel entry so the picker flyout has a real, clickable "detach" row.</summary>
    public static readonly RagDataset NoneRagDataset = new() { Id = string.Empty, Name = "None" };
    public UiBoundCollection<ChatContextAttachment> ContextAttachments { get; } = [];
    public UiBoundCollection<ChatContextPartViewModel> ContextPreviewParts { get; } = [];
    public UiBoundCollection<ChatTraceViewModel> ChatTraces { get; } = [];
    public UiBoundCollection<CompareModelOptionViewModel> CompareModels { get; } = [];
    public UiBoundCollection<ModelCompareResultViewModel> CompareResults { get; } = [];

    /// <summary>r19 5.4: files saved from this conversation's code blocks, under
    /// {DataRoot}/chat-artifacts/{conversationId}/. Populated on conversation switch.</summary>
    public UiBoundCollection<ChatArtifactViewModel> Artifacts { get; } = [];

    [ObservableProperty] private string    _inputText = string.Empty;
    [ObservableProperty] private bool      _isGenerating;
    [ObservableProperty] private LlmModel? _selectedModel;

    /// <summary>r19 4.4: true while any Chat-channel utterance is actively playing; drives the
    /// speak/stop icon swap (per-message and the one global stop for streamed auto-speech).</summary>
    [ObservableProperty] private bool      _isVoicePlaying;

    /// <summary>
    /// Whether the active chat model's provider sends prompts off this
    /// machine, from the shared <see cref="CompositeLlmService.Providers"/>
    /// registry keyed by <see cref="LlmModel.ProviderTag"/> - one source of
    /// truth shared with the Privacy Audit (r6 01-first-five-minutes.md 1.3).
    /// </summary>
    public bool HasSelectedModel => SelectedModel is not null;

    /// <summary>Drives the "no model configured" empty state (r8 02-onboarding-and-usability.md 2.6).</summary>
    public bool HasNoAvailableModels => AvailableModels.Count == 0;

    /// <summary>
    /// Shared Services-page owner for managed llama.cpp launch settings. Chat
    /// only projects this row in its compact flyout, so editing placement does
    /// not create a second configuration or launch authority.
    /// </summary>
    public ServicesViewModel? ManagedServices { get; private set; }

    internal void AttachManagedServices(ServicesViewModel services)
    {
        ManagedServices = services;
        OnPropertyChanged(nameof(ManagedServices));
    }

    /// <summary>
    /// First-run setup is a recovery path only while onboarding is incomplete.
    /// A completed user with no live model belongs in Services instead.
    /// </summary>
    public bool ShowSetupWizardFromEmptyState =>
        HasNoAvailableModels && !_settings.Settings.SetupWizardCompleted;

    public bool IsSelectedModelRemote =>
        SelectedModel is not null
        && CompositeLlmService.Providers.FirstOrDefault(p =>
            string.Equals(p.Tag, SelectedModel.ProviderTag, StringComparison.OrdinalIgnoreCase))?.IsRemote == true;

    public string SelectedModelLocalityLabel => SelectedModel is null ? string.Empty : IsSelectedModelRemote ? "Remote" : "Local";

    /// <summary>
    /// Per-model max-tokens override (r12 01-settings-lifecycle.md 1.3): a
    /// local field like <see cref="Temperature"/>/<see cref="TopP"/>, never
    /// written back into <c>Settings.Llm.MaxTokens</c>. Selecting a chat
    /// model with a profile default used to overwrite that global setting,
    /// silently changing what Benchmark/Agent/RAG sends saw as the cap.
    /// </summary>
    [ObservableProperty] private int       _maxTokens;
    [ObservableProperty] private string    _systemPrompt = string.Empty;
    [ObservableProperty] private string    _currentConversationId = string.Empty;

    /// <summary>r24 doc 01: the project this conversation was created under, if any.
    /// Set once by <see cref="NewConversation"/> or on load; switching the active
    /// project afterward never changes it.</summary>
    private string _currentProjectId = string.Empty;
    [ObservableProperty] private string    _conversationTitle = "New Conversation";
    [ObservableProperty] private bool      _showSystemPrompt;
    [ObservableProperty] private double    _temperature = 0.7;
    [ObservableProperty] private double?   _topP;
    [ObservableProperty] private int?      _topK;
    [ObservableProperty] private double?   _minP;
    [ObservableProperty] private double?   _repeatPenalty;
    [ObservableProperty] private double?   _frequencyPenalty;
    [ObservableProperty] private double?   _presencePenalty;
    [ObservableProperty] private bool      _hasMessages;
    [ObservableProperty] private string    _performanceLog = string.Empty;
    [ObservableProperty] private string    _attachmentStatus = string.Empty;
    [ObservableProperty] private bool      _isContextDragOver;
    [ObservableProperty] private string    _contextUsageLabel = string.Empty;
    [ObservableProperty] private string    _contextUsageTooltip = string.Empty;
    [ObservableProperty] private double    _contextUsagePercent;
    [ObservableProperty] private string    _contextUsageKind = "Estimated";
    [ObservableProperty] private string    _contextUsageWarningLevel = "None";
    [ObservableProperty] private bool      _isContextUsageWarning;
    [ObservableProperty] private bool      _isContextUsageCritical;
    [ObservableProperty] private string    _memoryStatus = string.Empty;
    [ObservableProperty] private bool      _showContextInspector;
    [ObservableProperty] private bool      _showChatTraces;
    [ObservableProperty] private bool      _showCompareModels;
    [ObservableProperty] private string    _contextPreviewSummary = string.Empty;
    [ObservableProperty] private string    _contextPreviewRaw = string.Empty;
    [ObservableProperty] private ChatTraceViewModel? _selectedChatTrace;
    [ObservableProperty] private bool      _isComparingModels;
    [ObservableProperty] private string    _compareStatus = string.Empty;
    [ObservableProperty] private string    _activeWorkspaceRoot = string.Empty;

    /// <summary>r21: the RAG dataset id attached to the current conversation.
    /// Empty means no dataset attached ("Knowledge" in the UI).</summary>
    [ObservableProperty] private string    _ragDatasetId = string.Empty;

    /// <summary>r21 1.2: the picker's current selection. Setting this writes
    /// <see cref="RagDatasetId"/> (unless <see cref="_suppressRagDatasetWrite"/>
    /// is set, e.g. while resolving the id after a conversation switch - doc
    /// 03.2 forbids ever auto-clearing a stored id that fails to resolve).</summary>
    [ObservableProperty] private RagDataset? _selectedRagDataset;

    /// <summary>doc 03.2: an attached dataset id that no longer resolves to a
    /// real dataset (deleted, or a temporarily unmounted data root) must
    /// degrade honestly in the picker button, never silently forget the id.</summary>
    public bool HasMissingRagDataset => !string.IsNullOrWhiteSpace(RagDatasetId) && SelectedRagDataset is null;

    public string RagDatasetButtonLabel =>
        string.IsNullOrWhiteSpace(RagDatasetId) ? "Knowledge"
        : HasMissingRagDataset ? "Knowledge: missing"
        : SelectedRagDataset!.Name;

    public event EventHandler?        ScrollToBottom;
    public event EventHandler<string>? ConversationSaved;
    public Func<string, Task<bool>>?   RequestCopyToClipboard { get; set; }
    public Action?                    RequestInputFocus { get; set; }
    public Action?                    RequestContextFilePicker { get; set; }
    public Func<ConversationExportFormat, Task<string?>>? RequestConversationExportPath { get; set; }
    public ISettingsService Settings => _settings;
    public bool HasContextAttachments => ContextAttachments.Count > 0;
    public Action<string>? RequestNavigate { get; set; }

    /// <summary>r19 6.1: "Open in Memories" from a memory pill's flyout - navigates to the
    /// Memories panel with the search box prefilled with the memory's title.</summary>
    public Action<string>? RequestNavigateToMemory { get; set; }

    /// <summary>r24 doc 01 1.6: returns the currently active project, if any, so a brand
    /// new conversation can inherit its default model/prompt/dataset and project id.
    /// Wired by MainWindowViewModel; never queried on an existing conversation.</summary>
    public Func<Project?>? ActiveProjectProvider { get; set; }

    // ── r27 01-startup-that-never-waits.md 1.3 / 1.4: warming, and the held message ──

    /// <summary>
    /// Supplies the managed non-embedding server Chat is waiting on, or null.
    /// Wired by MainWindowViewModel to <see cref="ServicesViewModel.GetWarmingChatServer"/>;
    /// a delegate rather than a reference so this view model keeps knowing
    /// nothing about Services.
    /// </summary>
    public Func<ChatWarmingServer?>? WarmingServerProvider { get; set; }

    /// <summary>True only while a non-embedding server is Starting and no models are listed.</summary>
    [ObservableProperty] private bool _isServerWarming;

    /// <summary>The one line shown above the composer while warming. See <see cref="ChatWarmingState"/>.</summary>
    [ObservableProperty] private string _warmingText = string.Empty;

    /// <summary>Past 90 seconds, the line says so and points at the Services log.</summary>
    [ObservableProperty] private bool _warmingIsSlow;

    /// <summary>The message the user submitted while warming, waiting for a model to list.</summary>
    [ObservableProperty] private bool _hasHeldMessage;

    /// <summary>How long a hold waits before giving the text back and sending nothing.</summary>
    public static readonly TimeSpan HeldMessageTimeout = TimeSpan.FromMinutes(5);

    private MessageViewModel? _heldMessage;
    private CancellationTokenSource? _heldMessageCts;
    private CancellationTokenSource? _warmingTickerCts;

    /// <summary>
    /// A send while warming holds the message instead of returning silently.
    /// Depth one: a second send while one is held is refused, because a queue of
    /// depth N is a scheduler with ordering, persistence and failure semantics
    /// this does not have.
    /// </summary>
    public bool CanHoldMessage => IsServerWarming && !HasHeldMessage;

    /// <summary>
    /// Recomputes the warming state. Called on every server availability change
    /// and whenever the model list changes; also ticked once a second while
    /// warming so the elapsed time on screen is the real one.
    /// </summary>
    public void RefreshWarmingState()
    {
        var warming = AvailableModels.Count == 0 ? WarmingServerProvider?.Invoke() : null;

        IsServerWarming = warming is not null;
        WarmingIsSlow = warming is not null && ChatWarmingState.IsSlow(warming.Elapsed);
        WarmingText = warming is null ? string.Empty : ChatWarmingState.Describe(warming.Name, warming.Elapsed);

        if (HasHeldMessage && AvailableModels.Count > 0 && SelectedModel is not null)
            _ = ReleaseHeldMessageAsync();
        else if (HasHeldMessage && warming is null)
            FailHeldMessage("the server stopped starting before a model was listed");
    }

    private bool TryHoldMessage(string text)
    {
        if (!IsServerWarming || string.IsNullOrEmpty(text))
            return false;

        if (HasHeldMessage)
        {
            _toasts.Show("Already waiting to send",
                "One message is already held until the server is ready. Cancel it first if you want to send something else.",
                ToastKind.Info, 6000);
            return true;
        }

        _heldMessage = new MessageViewModel
        {
            Role = "user",
            Content = text,
            OriginalContent = text,
            ParentId = _pendingParentIdOverride ?? CurrentLeafId(),
            IsHeld = true,
            HeldReason = "Waiting for the chat server"
        };
        Messages.Add(_heldMessage);
        HasHeldMessage = true;
        InputText = string.Empty;

        _heldMessageCts = new CancellationTokenSource();
        var token = _heldMessageCts.Token;
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(HeldMessageTimeout, token); }
            catch (OperationCanceledException) { return; }
            RunOnUi(() => FailHeldMessage($"no model listed within {(int)HeldMessageTimeout.TotalMinutes} minutes"));
        }, CancellationToken.None);

        return true;
    }

    /// <summary>
    /// Takes the hold down and gives the text back to the composer. Shared by
    /// cancel, timeout and failure: in every one of those cases nothing was sent
    /// and the user's words are still theirs.
    /// </summary>
    private string? TakeHeldMessage()
    {
        _heldMessageCts?.Cancel();
        _heldMessageCts?.Dispose();
        _heldMessageCts = null;

        if (_heldMessage is null)
            return null;

        var text = _heldMessage.OriginalContent;
        Messages.Remove(_heldMessage);
        _heldMessage = null;
        HasHeldMessage = false;
        return text;
    }

    [RelayCommand]
    private void CancelHeldMessage()
    {
        var text = TakeHeldMessage();
        if (text is not null)
            InputText = text;
    }

    private void FailHeldMessage(string reason)
    {
        var text = TakeHeldMessage();
        if (text is null)
            return;

        InputText = text;
        _toasts.Show("Message not sent", $"Nothing was sent: {reason}. Your text is back in the box.", ToastKind.Warning, 8000);
    }

    /// <summary>
    /// Releases the hold through the ordinary <see cref="SendAsync"/> path, once.
    /// The placeholder is removed first so the send builds the real message,
    /// its attachments and its parent link exactly as an ordinary send does.
    /// </summary>
    private async Task ReleaseHeldMessageAsync()
    {
        var text = TakeHeldMessage();
        if (string.IsNullOrEmpty(text))
            return;

        InputText = text;
        await SendAsync();
    }

    /// <summary>
    /// One second while warming, nothing otherwise. Elapsed time on screen has to
    /// move or it is not elapsed time.
    /// </summary>
    partial void OnIsServerWarmingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanHoldMessage));
        SendCommand.NotifyCanExecuteChanged();

        _warmingTickerCts?.Cancel();
        _warmingTickerCts?.Dispose();
        _warmingTickerCts = null;
        if (!value)
            return;

        _warmingTickerCts = new CancellationTokenSource();
        var token = _warmingTickerCts.Token;
        _ = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            try
            {
                while (await timer.WaitForNextTickAsync(token))
                    RunOnUi(RefreshWarmingState);
            }
            catch (OperationCanceledException)
            {
            }
        }, CancellationToken.None);
    }

    partial void OnHasHeldMessageChanged(bool value)
    {
        OnPropertyChanged(nameof(CanHoldMessage));
        SendCommand.NotifyCanExecuteChanged();
    }

    // ── r19 5.4: chat artifacts (saving a code block to a real file) ────────

    /// <summary>Bound to MarkdownViewer.RequestSaveCodeBlock; a plain delegate (not a
    /// RelayCommand) since MarkdownViewer's code-built Save button invokes it directly.</summary>
    public Action<string?, string, string> SaveCodeBlockAction { get; }
    public Action<string>? RequestOpenFile { get; set; }
    public Action<string>? RequestRevealInFolder { get; set; }
    public Action<string>? RequestOpenArtifactsFolder { get; set; }

    /// <summary>r24 doc 05 5.4: dictation for the chat input. The View wires this into a
    /// MicButton control and, on TranscriptReady, inserts the text at InputBox's cursor.</summary>
    public MicButtonViewModel ChatMic { get; }

    [ObservableProperty] private bool _isArtifactsExpanded;
    public bool HasArtifacts => Artifacts.Count > 0;
    public string ArtifactsSummary => $"Artifacts: {Artifacts.Count}";
}
