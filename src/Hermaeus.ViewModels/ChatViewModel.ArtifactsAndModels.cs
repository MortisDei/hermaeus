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

public partial class ChatViewModel
{
    private static readonly System.Text.RegularExpressions.Regex FirstHeadingPattern =
        new(@"(?m)^#{1,6}[ \t]+(.+?)\s*$", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>Matches a trailing file-extension-shaped suffix (e.g. the ".cs" in a
    /// heading the model wrote as the literal filename, "# calculator.cs") so
    /// DeriveArtifactStem doesn't hand back a stem that already has one; otherwise
    /// SaveCodeBlockAsync appends the language extension on top and produces
    /// "calculator.cs.cs".</summary>
    private static readonly System.Text.RegularExpressions.Regex TrailingExtensionPattern =
        new(@"\.[A-Za-z0-9]{1,6}$", System.Text.RegularExpressions.RegexOptions.Compiled);

    private async Task SaveCodeBlockAsync(string? language, string code, string messageMarkdown)
    {
        if (_artifacts is null || string.IsNullOrWhiteSpace(code)) return;

        // r24: must not fall back to a separate literal "unsaved" bucket - a code
        // block saved before the conversation's first persist used to land there,
        // then silently vanish from the panel once PersistAsync later assigned a
        // real id and RefreshArtifactsAsync started looking in that folder instead.
        // Assigning the real id immediately (mirroring AttachRagDatasetAndPersistAsync's
        // identical early-attachment problem) means PersistAsync reuses this same id
        // rather than generating a different one, so every future lookup agrees.
        if (string.IsNullOrEmpty(CurrentConversationId))
            CurrentConversationId = Guid.NewGuid().ToString();
        var conversationId = CurrentConversationId;
        var fileName = DeriveArtifactStem(messageMarkdown) + ChatArtifactService.ExtensionForLanguage(language);

        try
        {
            var artifact = await _artifacts.SaveAsync(conversationId, fileName, code, conversationTitle: ConversationTitle);
            RunOnUi(() =>
            {
                Artifacts.Insert(0, new ChatArtifactViewModel(artifact));
                OnPropertyChanged(nameof(HasArtifacts));
                OnPropertyChanged(nameof(ArtifactsSummary));
            });
            _toasts.Show("Artifact saved", artifact.FullPath, ToastKind.Success, 6000);
        }
        catch (Exception ex)
        {
            _toasts.Show("Save failed", ex.Message, ToastKind.Error, 7000);
        }
    }

    /// <summary>Filename stem for a saved artifact: the code block's message's first
    /// markdown heading, else the conversation title, else a plain fallback.</summary>
    public static string DeriveArtifactStem(string messageMarkdown, string conversationTitle = "")
    {
        var heading = FirstHeadingPattern.Match(messageMarkdown ?? string.Empty);
        var raw = heading.Success ? heading.Groups[1].Value : conversationTitle;
        if (string.IsNullOrWhiteSpace(raw))
            return "artifact";

        // A heading that is just an inline-code-wrapped filename (e.g. "# `calculator.cs`")
        // must have its backticks stripped before the trailing-extension check below, or
        // the check misses (the extension is not actually at the string's end) and the
        // saved file ends up literally named "`calculator.cs`.cs".
        raw = raw.Trim('`');

        raw = TrailingExtensionPattern.Replace(raw, string.Empty);
        if (string.IsNullOrWhiteSpace(raw))
            return "artifact";

        var invalid = Path.GetInvalidFileNameChars();
        var stem = new string(raw.Select(c => invalid.Contains(c) || c == ' ' ? '-' : c).ToArray());
        while (stem.Contains("--", StringComparison.Ordinal))
            stem = stem.Replace("--", "-");
        stem = stem.Trim('-');
        if (stem.Length > 60)
            stem = stem[..60].Trim('-');
        return string.IsNullOrWhiteSpace(stem) ? "artifact" : stem;
    }

    [RelayCommand]
    private void OpenArtifact(ChatArtifactViewModel? artifact)
    {
        if (artifact is not null) RequestOpenFile?.Invoke(artifact.FullPath);
    }

    [RelayCommand]
    private void RevealArtifact(ChatArtifactViewModel? artifact)
    {
        if (artifact is not null) RequestRevealInFolder?.Invoke(artifact.FullPath);
    }

    [RelayCommand]
    private void OpenArtifactsFolder()
    {
        if (_artifacts is null) return;
        var dir = _artifacts.GetConversationDirectory(string.IsNullOrWhiteSpace(CurrentConversationId) ? "unsaved" : CurrentConversationId, ConversationTitle);
        RequestOpenArtifactsFolder?.Invoke(dir);
    }

    private async Task RefreshArtifactsAsync()
    {
        Artifacts.Clear();
        if (_artifacts is not null && !string.IsNullOrWhiteSpace(CurrentConversationId))
        {
            foreach (var artifact in await _artifacts.ListAsync(CurrentConversationId))
                Artifacts.Add(new ChatArtifactViewModel(artifact));
        }
        OnPropertyChanged(nameof(HasArtifacts));
        OnPropertyChanged(nameof(ArtifactsSummary));
    }

    public ChatViewModel(
        ILlmService llm,
        IConversationStore store,
        IMemoryStore memoryStore,
        ISettingsService settings,
        ITtsService tts,
        ModelProfileService profiles,
        IToastService toasts,
        IConversationMemoryService conversationMemory,
        IRuntimeLogService runtimeLogs,
        ConversationExportService exports,
        ChatTraceService? chatTraces = null,
        EvalEngine? evalEngine = null,
        IWorkspaceActivationService? workspaceActivation = null,
        MemoryInjectionService? memoryInjection = null,
        ILessonStore? lessons = null,
        IVoiceOrchestrator? voice = null,
        ISystemInfoService? systemInfo = null,
        ChatArtifactService? artifacts = null,
        RagQueryService? rag = null,
        Hermaeus.Services.Recall.RecallIndexingService? recallIndexing = null,
        Hermaeus.Services.Recall.RecallService? recallSearch = null,
        IAudioCapture? audioCapture = null,
        ISpeechRecognitionProviderRegistry? sttProviders = null,
         IProjectStateStore? projectState = null,
         LiveModelTelemetryViewModel? telemetry = null)
    {
        _artifacts = artifacts;
        _rag = rag;
        _recallIndexing = recallIndexing;
        _recallSearch = recallSearch;
        _projectState = projectState;
        Telemetry = telemetry;
        ChatMic = new MicButtonViewModel(audioCapture, sttProviders, settings);
        SaveCodeBlockAction = (lang, code, markdown) => _ = SaveCodeBlockAsync(lang, code, markdown);
        _llm = llm; _store = store; _settings = settings; _tts = tts; _profiles = profiles; _toasts = toasts;
        _systemInfo = systemInfo;
        _memoryStore = memoryStore;
        _conversationMemory = conversationMemory;
        _runtimeLogs = runtimeLogs;
        _exports = exports;
        _chatTraces = chatTraces;
        _memoryInjection = memoryInjection;
        _lessons = lessons;
        _voice = voice;
        if (_voice is not null)
        {
            // r19 4.4: the speak icon becomes a stop icon while playing, both
            // per-message and as one global stop for streamed auto-speech.
            _voice.UtteranceStarted += (channel, _) =>
            {
                if (channel == VoiceChannel.Chat) RunOnUi(() => IsVoicePlaying = true);
            };
            _voice.UtteranceCompleted += channel =>
            {
                if (channel == VoiceChannel.Chat) RunOnUi(() => IsVoicePlaying = false);
            };
        }
        _evalEngine = evalEngine ?? new EvalEngine(llm);
        _workspaceActivation = workspaceActivation;
        _temperature  = settings.Settings.Llm.Temperature;
        _maxTokens = settings.Settings.Llm.MaxTokens;
        _topP = settings.Settings.Llm.TopP;
        _topK = settings.Settings.Llm.TopK;
        _minP = settings.Settings.Llm.MinP;
        _repeatPenalty = settings.Settings.Llm.RepeatPenalty;
        _frequencyPenalty = settings.Settings.Llm.FrequencyPenalty;
        _presencePenalty = settings.Settings.Llm.PresencePenalty;
        _systemPrompt = settings.Settings.Llm.DefaultSystemPrompt;
        Messages.CollectionChanged += (_, e) =>
        {
            HasMessages = Messages.Count > 0;
            // r25 doc 01: the tree changed, so the memoized active path is stale.
            // This runs before anything else here, because ScheduleContextUsageRefresh
            // and RefreshVisibleMessageWindow both read ActivePath.
            InvalidateActivePath();
            ScheduleContextUsageRefresh();
            if (e.Action == NotifyCollectionChangedAction.Reset)
                _revealedEarlierMessageCount = 0;
            RefreshVisibleMessageWindow();
        };
        ContextAttachments.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasContextAttachments));
            SendCommand.NotifyCanExecuteChanged();
            ScheduleContextUsageRefresh();
        };
        AvailableModels.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasNoAvailableModels));
            OnPropertyChanged(nameof(ShowSetupWizardFromEmptyState));
        };
        RefreshEstimatedContextUsage();
        _ = Task.Run(RefreshMemoryStatusAsync);
        _ = Task.Run(LoadPersistedChatTracesAsync);
    }

    /// <summary>
    /// Re-entrancy-safe (r12 02-async-and-threading.md 2.5): overlapping
    /// callers (panel navigation, server-availability events, startup) share
    /// the one in-flight load instead of each running their own
    /// Clear/re-add pass, which used to duplicate every model.
    /// </summary>
    public Task LoadModelsAsync(bool force = false)
    {
        if (_loadModelsTask is { IsCompleted: false } inFlight)
            return inFlight;

        var task = LoadModelsCoreAsync(force);
        _loadModelsTask = task;
        return task;
    }

    private async Task LoadModelsCoreAsync(bool force)
    {
        if (!force && AvailableModels.Count > 0 && DateTime.UtcNow - _modelsLoadedAtUtc < TimeSpan.FromSeconds(30))
            return;

        if (force)
            _llm.InvalidateModelCache();

        var models = await _llm.GetModelsAsync();
        _profiles.ApplyProfiles(models);
        // Preserve a choice made while asynchronous discovery was pending.
        var current = SelectedModel?.Id;
        // Clearing a bound picker can write a transient null selection back
        // into this VM. Suppress side effects for the whole publication, then
        // apply defaults only if the final logical model actually changed.
        _refreshingModelSelection = true;
        try
        {
            AvailableModels.Clear();
            CompareModels.Clear();
            foreach (var m in models.Where(m => m.IsVisible))
            {
                AvailableModels.Add(m);
                CompareModels.Add(new CompareModelOptionViewModel(m));
            }
            var def = _settings.Settings.Llm.DefaultModel;
            SelectedModel = AvailableModels.FirstOrDefault(m => m.Id == current)
                ?? AvailableModels.FirstOrDefault(m => m.Id == def)
                ?? AvailableModels.FirstOrDefault();
        }
        finally { _refreshingModelSelection = false; }

        if (SelectedModel?.Id != current)
        {
            ApplyModelProfileDefaults(SelectedModel);
            ScheduleContextUsageRefresh();
        }
        else
            UpdateContextUsage(_contextUsage, ContextUsageKind);
        _modelsLoadedAtUtc = DateTime.UtcNow;
        // r27 01 1.3/1.4: the warming line clears the moment a model lists, and
        // that is also what releases a held message.
        RefreshWarmingState();
    }

    [RelayCommand]
    private void ShowEarlierMessages()
    {
        _revealedEarlierMessageCount += MessageWindowSize;
        RefreshVisibleMessageWindow();
    }

    private void RefreshVisibleMessageWindow()
    {
        // r25 doc 01: the window is over the active path, not the flat tree. An
        // unbranched conversation has exactly one path, so this is byte-identical
        // to the pre-r25 behaviour for every conversation that never branches.
        var path = ActivePath;
        RefreshBranchState(path);

        var windowSize = MessageWindowSize + _revealedEarlierMessageCount;
        var skip = Math.Max(0, path.Count - windowSize);

        var canAppendInPlace = skip == _visibleWindowSkip
            && path.Count > _visibleWindowMessageCount
            && VisibleMessages.Count == _visibleWindowMessageCount - _visibleWindowSkip
            && VisibleMessages.Count > 0
            && ReferenceEquals(VisibleMessages[^1], path[_visibleWindowMessageCount - 1]);

        if (canAppendInPlace)
        {
            for (var i = _visibleWindowMessageCount; i < path.Count; i++)
                VisibleMessages.Add(path[i]);
        }
        else
        {
            VisibleMessages.Clear();
            for (var i = skip; i < path.Count; i++)
                VisibleMessages.Add(path[i]);
        }

        _visibleWindowSkip = skip;
        _visibleWindowMessageCount = path.Count;

        OnPropertyChanged(nameof(HasEarlierMessages));
    }

    /// <summary>
    /// r25 doc 01 1.5: a message cannot see its own siblings, so the switcher's
    /// "2/3" is computed here whenever the tree or the active path changes.
    /// </summary>
    private void RefreshBranchState(IReadOnlyList<MessageViewModel> path)
    {
        if (path.Count == 0)
            return;

        // Index children once rather than scanning and sorting the whole message
        // list per message in the path: that inner scan turned a refresh into
        // O(n^2), and a refresh runs on every message added.
        var childrenByParent = new Dictionary<string, List<MessageViewModel>>(StringComparer.Ordinal);
        foreach (var message in Messages)
        {
            if (!childrenByParent.TryGetValue(message.ParentId, out var bucket))
                childrenByParent[message.ParentId] = bucket = [];
            bucket.Add(message);
        }

        foreach (var bucket in childrenByParent.Values)
            bucket.Sort(static (a, b) =>
            {
                var byTime = a.CreatedAt.CompareTo(b.CreatedAt);
                return byTime != 0 ? byTime : string.CompareOrdinal(a.Id, b.Id);
            });

        foreach (var message in path)
        {
            if (!childrenByParent.TryGetValue(message.ParentId, out var siblings))
            {
                message.BranchCount = 1;
                message.BranchIndex = 1;
                continue;
            }

            message.BranchCount = siblings.Count;
            message.BranchIndex = Math.Max(1, siblings.FindIndex(
                s => string.Equals(s.Id, message.Id, StringComparison.Ordinal)) + 1);
        }
    }

    [RelayCommand]
    private void OpenSetupWizardFromEmptyState() =>
        RequestNavigate?.Invoke(_settings.Settings.SetupWizardCompleted ? "services" : "wizard");

    public void RefreshSetupState() =>
        OnPropertyChanged(nameof(ShowSetupWizardFromEmptyState));

    [RelayCommand]
    private void OpenServicesFromEmptyState() => RequestNavigate?.Invoke("services");

    [RelayCommand]
    public async Task ActivateWorkspaceAsync()
    {
        if (_workspaceActivation is null || string.IsNullOrWhiteSpace(ActiveWorkspaceRoot) || !Directory.Exists(ActiveWorkspaceRoot))
            return;

        var activation = await _workspaceActivation.ActivateAsync(ActiveWorkspaceRoot);
        if (string.IsNullOrWhiteSpace(activation.PreferredModelId))
            return;

        if (AvailableModels.Count == 0)
            await LoadModelsAsync();

        var model = activation.ResolvePreferredModel(AvailableModels, m => m.Id);
        if (model is not null)
            SelectedModel = model;
    }

    public async Task LoadConversationAsync(string id)
    {
        var conv = await _store.GetByIdAsync(id);
        if (conv is null) return;
        CurrentConversationId = conv.Id;
        ConversationTitle     = conv.Title;
        SystemPrompt          = conv.SystemPrompt;
        if (!string.IsNullOrEmpty(conv.ModelId))
            SelectedModel = AvailableModels.FirstOrDefault(m => m.Id == conv.ModelId) ?? SelectedModel;
        RagDatasetId = conv.RagDatasetId;
        _currentProjectId = conv.ProjectId;
        // r25 doc 01: give a conversation with no parent chain the one its stored
        // order implies. ConversationStore does this on load too, but the backfill
        // must not depend on which IConversationStore implementation supplied the
        // conversation: a chainless list would otherwise resolve to a single-message
        // active path and render as though the history had vanished. Idempotent, so
        // doing it in both places is free.
        ConversationTree.BackfillLinearChain(conv.Messages);
        _activeLeafId = conv.ActiveLeafId;
        Messages.Clear();
        foreach (var msg in conv.Messages)
        {
            var viewModel = new MessageViewModel
            {
                Role = msg.Role,
                Id = msg.Id,
                ParentId = msg.ParentId,
                CreatedAt = msg.CreatedAt,
                Content = msg.Content,
                ReasoningContent = msg.ReasoningContent,
                OriginalContent = msg.OriginalContent,
                IsError = msg.IsError,
                ModelId = msg.ModelId,
                DurationMs = msg.DurationMs,
                WasTruncated = msg.WasTruncated
            };

            foreach (var path in msg.AttachedFilePaths.Where(p => !string.IsNullOrWhiteSpace(p)))
                viewModel.AttachedFilePaths.Add(path);

            Messages.Add(viewModel);
        }
        ScrollToBottom?.Invoke(this, EventArgs.Empty);
        await RefreshMemoryStatusAsync();
        await RefreshArtifactsAsync();
        await ResolveSelectedRagDatasetAsync();
    }

    /// <summary>doc 04 4.1: registered next to the ViewModel that owns the action.</summary>
    public void RegisterCommands(ICommandRegistry registry)
    {
        registry.Register(new AppCommand(
            Id: "chat.export-conversation", Title: "Export conversation", Area: "Chat",
            Description: "Export the current conversation to a file.",
            Keywords: ["export", "save", "markdown", "json"], Shortcut: "",
            CanExecute: () => !string.IsNullOrWhiteSpace(CurrentConversationId),
            DisabledReason: () => "No conversation to export yet.",
            Execute: () => ExportMarkdownCommand.ExecuteAsync(null)));

        registry.Register(new AppCommand(
            Id: "chat.toggle-system-prompt", Title: "Toggle system prompt", Area: "Chat",
            Description: "Show or hide the system prompt editor for this conversation.",
            Keywords: ["system", "prompt", "persona"], Shortcut: "",
            CanExecute: () => true,
            Execute: () => { ShowSystemPrompt = !ShowSystemPrompt; return Task.CompletedTask; }));
    }

    public void NewConversation()
    {
        CurrentConversationId = string.Empty;
        ConversationTitle     = "New Conversation";
        _activeLeafId = string.Empty;
        Messages.Clear();
        Artifacts.Clear();
        OnPropertyChanged(nameof(HasArtifacts));
        OnPropertyChanged(nameof(ArtifactsSummary));

        // r24 doc 01 1.6: a new conversation inherits the active project's
        // defaults and id. No project active behaves exactly as before.
        var project = ActiveProjectProvider?.Invoke();
        _currentProjectId = project?.Id ?? string.Empty;
        SystemPrompt = !string.IsNullOrWhiteSpace(project?.DefaultSystemPrompt)
            ? project!.DefaultSystemPrompt
            : _settings.Settings.Llm.DefaultSystemPrompt;
        if (!string.IsNullOrWhiteSpace(project?.DefaultModelId))
            SelectedModel = AvailableModels.FirstOrDefault(m => m.Id == project!.DefaultModelId) ?? SelectedModel;
        RagDatasetId = project?.DatasetId ?? string.Empty;
        _ = Task.Run(RefreshMemoryStatusAsync);
        _ = ResolveSelectedRagDatasetAsync();
        RequestInputFocus?.Invoke();
    }

    /// <summary>r21 1.2: picking an entry from the Knowledge flyout list (including the "None" sentinel).</summary>
    [RelayCommand]
    private void SelectRagDataset(RagDataset? dataset) => SelectedRagDataset = dataset;

    /// <summary>
    /// r21 1.2: refreshes the Knowledge picker's dataset list. Called only
    /// when the flyout opens (doc 03.1) - there is no event bus between
    /// RagViewModel and ChatViewModel by design, so a dataset created or
    /// deleted elsewhere is picked up on the picker's next open, not live.
    /// </summary>
    [RelayCommand]
    private async Task RefreshRagDatasetsAsync()
    {
        if (_rag is null) return;
        try
        {
            var datasets = await _rag.GetDatasetsAsync();
            AvailableRagDatasets.Clear();
            AvailableRagDatasets.Add(NoneRagDataset);
            foreach (var ds in datasets)
                AvailableRagDatasets.Add(ds);
        }
        catch (Exception ex)
        {
            _runtimeLogs.Add(new RuntimeLogEntry(DateTime.UtcNow, RuntimeLogLevel.Warning, RuntimeLogCategory.Rag,
                $"Refreshing Knowledge datasets failed: {ex.Message}"));
        }
    }
}
