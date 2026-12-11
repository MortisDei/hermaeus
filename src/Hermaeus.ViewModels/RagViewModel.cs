using System.Text;
using Hermaeus.Rag;
using Hermaeus.Rag.Eval;
using Hermaeus.Rag.Models;
using Hermaeus.Rag.Pipeline;
using Hermaeus.Core.Services;
using Hermaeus.Core.Models;
using Hermaeus.Services.ProcessManagement;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Hermaeus.ViewModels;

public partial class RagViewModel : ObservableObject
{
    private readonly RagQueryService _query;
    private readonly RagPipeline     _pipeline;
    private readonly RagEvalService  _eval;
    private readonly IToastService   _toasts;
    private readonly IRuntimeLogService _logs;
    private readonly ISettingsService _settings;
    private readonly ServicesViewModel? _services;
    private readonly XttsProcessManager? _xtts;
    private readonly KokoroProcessManager? _kokoro;
    private readonly IActivityRecorder? _activity;
    private readonly WatchedSourceService? _watchedSources;
    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _ingestCts;
    private CancellationTokenSource? _evalCts;
    private RagDataset? _targetDatasetForIngest;

    public UiBoundCollection<RagDataset>       Datasets  { get; } = [];
    public UiBoundCollection<RagSourceViewModel> Sources  { get; } = [];
    public UiBoundCollection<RagSourceViewModel> VisibleCitationSources { get; } = [];
    public UiBoundCollection<RagEvalResultViewModel> EvalResults { get; } = [];
    public UiBoundCollection<RagIngestReportItemViewModel> IngestReportItems { get; } = [];
    public UiBoundCollection<RagDatasetManagerItemViewModel> DatasetManagerItems { get; } = [];
    public UiBoundCollection<RagDatasetQueryOptionViewModel> QueryDatasetOptions { get; } = [];

    public bool HasDatasets => Datasets.Count > 0;
    public const string QuerySubview = "query";
    public const string SourcesSubview = "sources";
    public const string DiagnosticsSubview = "diagnostics";
    public const string DatasetManagerSubview = "dataset-manager";

    [ObservableProperty] private string _activeSubview = QuerySubview;
    public bool IsQuerySubview => ActiveSubview == QuerySubview;
    public bool IsSourcesSubview => ActiveSubview == SourcesSubview;
    public bool IsDiagnosticsSubview => ActiveSubview == DiagnosticsSubview;
    public bool IsDatasetManagerSubview => ActiveSubview == DatasetManagerSubview;

    partial void OnActiveSubviewChanged(string value)
    {
        OnPropertyChanged(nameof(IsQuerySubview));
        OnPropertyChanged(nameof(IsSourcesSubview));
        OnPropertyChanged(nameof(IsDiagnosticsSubview));
        OnPropertyChanged(nameof(IsDatasetManagerSubview));
    }

    [RelayCommand]
    private void ShowQuerySubview() => ActiveSubview = QuerySubview;

    [RelayCommand]
    private void ShowSourcesSubview() => ActiveSubview = SourcesSubview;

    [RelayCommand]
    private void ShowDiagnosticsSubview() => ActiveSubview = DiagnosticsSubview;

    [RelayCommand]
    private void ShowDatasetManagerSubview() => ActiveSubview = DatasetManagerSubview;
    public bool ShowBundledHelpOnboarding => !HasDatasets && Directory.Exists(BundledHelpDirectory);
    public string BundledHelpDirectory => ResolveBundledHelpDirectory();
    public string BundledHelpStatus => ShowBundledHelpOnboarding
        ? "Create a searchable, version-local help dataset from the Hermaeus documentation bundled with this build."
        : string.Empty;

    /// <summary>The settings service is exposed for the desktop input handler,
    /// matching ChatView's shared Enter-to-send policy.</summary>
    public ISettingsService Settings => _settings;

    [ObservableProperty] private RagDataset? _selectedDataset;
    [ObservableProperty] private string      _questionText    = string.Empty;

    /// <summary>r24 doc 01 1.6: pre-selects the newly activated project's dataset for
    /// the next query or add-documents action, but only when nothing is already
    /// selected - never overrides a dataset the user is actively working in.</summary>
    public void SetDefaultDatasetFromProject(string datasetId)
    {
        if (SelectedDataset is not null || string.IsNullOrWhiteSpace(datasetId))
            return;

        var match = Datasets.FirstOrDefault(d => d.Id == datasetId);
        if (match is not null)
        {
            SelectedDataset = match;
            SetQueryDatasetIncluded(match.Id, true);
        }
    }

    public string QueryDatasetSelectionLabel
    {
        get
        {
            var selected = QueryDatasetOptions.Where(option => option.IsIncluded).Select(option => option.Name).ToList();
            if (selected.Count == 0 && QueryDatasetOptions.Count == 0 && SelectedDataset is not null)
                return $"Using 1 dataset: {SelectedDataset.Name}";
            return selected.Count == 0
                ? "Select at least one dataset before asking."
                : $"Using {selected.Count} dataset{(selected.Count == 1 ? "" : "s")}: {string.Join(", ", selected)}";
        }
    }

    public string QueryStateLabel
    {
        get
        {
            if (IsQuerying)
                return "Searching and generating";
            if (IsError)
                return "Question failed";
            if (TraceRefused)
                return "No answer: retrieval refused";
            if (HasAnswer)
                return "Answer ready";
            return HasDatasets ? "Ready to ask" : "No knowledge base";
        }
    }

    public string QueryNextActionLabel
    {
        get
        {
            if (IsQuerying)
                return "The answer is streaming. Stop if you need to cancel this question.";
            if (IsError)
                return "Edit the question below and ask again. The failed question stays available for retry.";
            if (!HasDatasets)
                return "Create Hermaeus Help or add a local folder below to make this workspace searchable.";
            if (TraceRefused)
                return "Open Diagnostics for the refusal reason, then adjust the question or indexed sources.";
            if (!HasAnswer)
                return "Ask a question below. Retrieved evidence and citations will appear with the answer.";
            return Sources.Count > 0
                ? "Select a citation when you want to inspect the supporting passage and source revision."
                : "The answer returned without citations. Open Diagnostics to inspect the query trace.";
        }
    }

    public string QueryEvidenceSummary => Sources.Count switch
    {
        0 when HasAnswer => "No citations returned",
        0 => "No citations yet",
        1 => "1 citation available",
        var count => $"{count} citations available"
    };

    public string SelectedDatasetScopeLabel => SelectedDataset is null
        ? "No dataset selected"
        : SelectedDataset.Config.EnableWebLoader ? "Remote web sources" : "Local folder sources";

    public string IngestSourceKindLabel => EnableWebLoader ? "Remote web pages" : "Local files";

    public string IngestNextActionLabel
    {
        get
        {
            if (IsIngesting)
                return string.IsNullOrWhiteSpace(IngestStage) ? "Building the search index..." : IngestStage;
            if (EnableWebLoader)
                return string.IsNullOrWhiteSpace(WebUrlList)
                    ? "Add one or more HTTP(S) URLs, then build the index."
                    : "Build the index from the listed pages.";
            return string.IsNullOrWhiteSpace(IngestPath)
                ? "Choose a local folder, then build the index."
                : "Build the index from this local folder.";
        }
    }

    [ObservableProperty] private string      _answerText      = string.Empty;

    /// <summary>
    /// The question this answer was given to. The box clears on send, so
    /// without this the panel would show an answer with nothing saying what was
    /// asked.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAskedQuestion))]
    private string _askedQuestion = string.Empty;

    public bool HasAskedQuestion => !string.IsNullOrWhiteSpace(AskedQuestion);
    [ObservableProperty] private bool        _isQuerying;
    [ObservableProperty] private bool        _isIngesting;
    [ObservableProperty] private string      _ingestPath      = string.Empty;
    [ObservableProperty] private bool        _ingestDryRun;
    [ObservableProperty] private IngestDuplicatePolicy _ingestPolicy = IngestDuplicatePolicy.Replace;
    [ObservableProperty] private string      _newDatasetName  = string.Empty;
    [ObservableProperty] private bool        _enableWebLoader;
    [ObservableProperty] private string      _webUrlList      = string.Empty;
    [ObservableProperty] private int         _webMaxPages     = 5;
    [ObservableProperty] private string      _statusMessage   = string.Empty;
    [ObservableProperty] private bool        _isError;
    [ObservableProperty] private int         _ingestDone;
    [ObservableProperty] private int         _ingestTotal;
    [ObservableProperty] private int         _ingestStageDone;
    [ObservableProperty] private int         _ingestStageTotal;
    [ObservableProperty] private string      _ingestStage     = string.Empty;
    [ObservableProperty] private string      _ingestProgressLabel = string.Empty;
    [ObservableProperty] private bool        _useParentChild;
    [ObservableProperty] private float       _groundingScore;
    [ObservableProperty] private bool        _hasAnswer;
    [ObservableProperty] private RagSourceViewModel? _selectedSource;
    [ObservableProperty] private bool        _showSourceInspector;
    [ObservableProperty] private string      _expandedQuery = string.Empty;
    [ObservableProperty] private string      _queryVariants = string.Empty;
    [ObservableProperty] private string      _plannerNotes = string.Empty;
    [ObservableProperty] private string      _contextPackingSummary = string.Empty;
    [ObservableProperty] private bool        _traceRefused;
    [ObservableProperty] private string      _refusalReason = string.Empty;
    [ObservableProperty] private string      _sourceOverflowLabel = string.Empty;
    [ObservableProperty] private bool        _hasSourceOverflow;
    [ObservableProperty] private string      _lastTraceId = string.Empty;
    [ObservableProperty] private long        _lastRetrievalLatencyMs;
    [ObservableProperty] private long        _lastTotalLatencyMs;
    [ObservableProperty] private string      _evalPath = string.Empty;
    [ObservableProperty] private bool        _isEvaluating;
    [ObservableProperty] private string      _evalStatus = string.Empty;
    [ObservableProperty] private int         _evalPassed;
    [ObservableProperty] private int         _evalTotal;
    [ObservableProperty] private double      _evalPassRate;
    [ObservableProperty] private RagEvalResultViewModel? _selectedEvalResult;
    [ObservableProperty] private RagDatasetManagerItemViewModel? _selectedDatasetManagerItem;
    [ObservableProperty] private string      _datasetManagerStatus = string.Empty;

    public event EventHandler? ScrollToBottom;
    public Func<string, Task<bool>>? RequestCopyToClipboard { get; set; }
    public Func<RagDatasetManagerItemViewModel, Task<bool>>? RequestDeleteDatasetConfirmation { get; set; }
    public Func<RagDatasetManagerItemViewModel, Task<bool>>? RequestRemoveMissingSourcesConfirmation { get; set; }

    /// <summary>doc 03 3.3: a separate confirmation from RequestRemoveMissingSourcesConfirmation
    /// - confirming new/changed ingest is not confirming a deletion.</summary>
    public Func<RagDatasetManagerItemViewModel, RagRefreshPlan, Task<bool>>? RequestConfirmWatchedRefresh { get; set; }
    public Func<Task<string?>>? RequestWatchedFolderPicker { get; set; }

    /// <summary>r21 3.3: "Open in chat" handoff, wired by MainWindowViewModel (which owns
    /// view switching and ChatViewModel access) - RagViewModel has no direct chat reference.</summary>
    public Action<RagDataset>? RequestOpenInChat { get; set; }
    public bool IsLocalIngest => !EnableWebLoader;

    /// <summary>
    /// Set by the DI root to the model Chat currently has selected. The RAG
    /// panel has no model picker of its own, and the settings default is often
    /// unset, so without this Ask had no model to write an answer with.
    /// </summary>
    public Func<string>? ChatModelProvider { get; set; }

    public RagViewModel(RagQueryService query, RagPipeline pipeline, RagEvalService eval, IToastService toasts, IRuntimeLogService logs, ISettingsService settings, ServicesViewModel? services = null, XttsProcessManager? xtts = null, KokoroProcessManager? kokoro = null, IActivityRecorder? activity = null, WatchedSourceService? watchedSources = null)
    {
        _query    = query;
        _pipeline = pipeline;
        _eval     = eval;
        _toasts   = toasts;
        _logs     = logs;
        _settings  = settings;
        _services = services;
        _xtts = xtts;
        _kokoro = kokoro;
        _activity = activity;
        _watchedSources = watchedSources;
    }

    public IEnumerable<IngestDuplicatePolicy> IngestPolicyOptions => Enum.GetValues<IngestDuplicatePolicy>();

    public async Task LoadDatasetsAsync()
    {
        try
        {
            var previousSelectedId = SelectedDataset?.Id;
            var all = await _query.GetDatasetsAsync();
            Datasets.Clear();
            foreach (var d in all) Datasets.Add(d);
            OnPropertyChanged(nameof(HasDatasets));
            OnPropertyChanged(nameof(ShowBundledHelpOnboarding));
            OnPropertyChanged(nameof(BundledHelpStatus));
            SelectedDataset = Datasets.FirstOrDefault(d => d.Id == previousSelectedId)
                ?? Datasets.FirstOrDefault();
            QueryDatasetOptions.Clear();
            var savedIncludedIds = _settings.Settings.Rag.LastQueryDatasetIds;
            var includedIds = savedIncludedIds is null
                ? new HashSet<string>(StringComparer.Ordinal)
                : savedIncludedIds
                    .Where(id => Datasets.Any(dataset => dataset.Id == id))
                    .ToHashSet(StringComparer.Ordinal);
            foreach (var dataset in Datasets)
            {
                var option = new RagDatasetQueryOptionViewModel(dataset, includedIds.Contains(dataset.Id))
                {
                    SelectionChanged = OnQueryDatasetSelectionChanged
                };
                QueryDatasetOptions.Add(option);
            }
            OnPropertyChanged(nameof(QueryDatasetSelectionLabel));
            RefreshQueryPresentation();
            QueryCommand.NotifyCanExecuteChanged();
            await RefreshDatasetManagerAsync();
        }
        catch (Exception ex) { SetError(ex.Message); }
    }

    [RelayCommand(CanExecute = nameof(CanQuery))]
    private async Task QueryAsync()
    {
        var selectedDatasets = QueryDatasetOptions.Where(option => option.IsIncluded).ToList();
        var datasetIds = selectedDatasets.Count > 0
            ? selectedDatasets.Select(option => option.Id).ToArray()
            : SelectedDataset is not null && QueryDatasetOptions.Count == 0
                ? [SelectedDataset.Id]
                : [];
        var datasetNames = selectedDatasets.Count > 0
            ? selectedDatasets.Select(option => option.Name).ToArray()
            : SelectedDataset is not null && QueryDatasetOptions.Count == 0
                ? [SelectedDataset.Name]
                : [];
        if (string.IsNullOrWhiteSpace(QuestionText)) return;
        if (datasetIds.Length == 0)
        {
            StatusMessage = "Choose at least one dataset before asking a question.";
            IsError = false;
            return;
        }

        // The box empties on send, the way the chat composer does, so a sent
        // question never looks like an unsent one. The text is not lost: it is
        // shown above the answer it produced, and put back in the box if the
        // query failed, because then there is something to edit and retry.
        var question = QuestionText.Trim();
        QuestionText = string.Empty;
        AskedQuestion = question;

        _cts = new CancellationTokenSource();
        IsQuerying = true;
        AnswerText = string.Empty;
        Sources.Clear();
        HasAnswer = false;
        GroundingScore = 0;
        ExpandedQuery = string.Empty;
        QueryVariants = string.Empty;
        PlannerNotes = string.Empty;
        ContextPackingSummary = string.Empty;
        TraceRefused = false;
        RefusalReason = string.Empty;
        LastTraceId = string.Empty;
        LastRetrievalLatencyMs = 0;
        LastTotalLatencyMs = 0;
        RefreshQueryPresentation();
        IsError = false;
        StatusMessage = string.Empty;

        try
        {
            _logs.Add(new RuntimeLogEntry(DateTime.UtcNow, RuntimeLogLevel.Info, RuntimeLogCategory.Rag,
                $"RAG query started for dataset(s) {string.Join(", ", datasetNames)}"));
            // Ask used to pass an empty model id unconditionally and let the
            // query service fall back to Llm.DefaultModel. That setting is
            // empty on any install where the user only ever picked a model from
            // the Chat dropdown, so Ask failed with a routing error naming an
            // empty model. Use whatever Chat is actually using; the query
            // service still falls back to the configured default, and now says
            // so plainly when there is no model at all.
            var opts = new RagQueryOptions(
                TopK: 5,
                UseParentChild: UseParentChild,
                ModelId: ChatModelProvider?.Invoke() ?? string.Empty);

            var answerBuilder = new StringBuilder();

            await foreach (var evt in _query.StreamQueryAsync(
                datasetIds, question, opts, _cts.Token))
            {
                switch (evt.Kind)
                {
                    case RagStreamEventKind.Sources:
                        ApplySources(evt.Sources!);
                        break;
                    case RagStreamEventKind.Trace:
                        ApplyTrace(evt.Trace!);
                        break;
                    default:
                        answerBuilder.Append(evt.Text);
                        AnswerText = answerBuilder.ToString();
                        ScrollToBottom?.Invoke(this, EventArgs.Empty);
                        break;
                }
            }

            HasAnswer = !string.IsNullOrWhiteSpace(AnswerText);
            GroundingScore = RagQueryService.GroundingScore(
                AnswerText,
                string.Join(" ", Sources.Select(s => s.Content)));
            _logs.Add(new RuntimeLogEntry(DateTime.UtcNow, RuntimeLogLevel.Info, RuntimeLogCategory.Rag,
                $"RAG query completed for dataset(s) {string.Join(", ", datasetNames)}"));
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Question cancelled. Edit it and ask again.";
            RestoreQuestion(question);
        }
        catch (Exception ex) { SetError(ex.Message); RestoreQuestion(question); }
        finally { IsQuerying = false; _cts?.Dispose(); _cts = null; }
    }

    /// <summary>
    /// Puts a question back in the box after a failed or cancelled query, so the
    /// user can edit and retry instead of retyping. Never overwrites something
    /// they have started typing in the meantime.
    /// </summary>
    private void RestoreQuestion(string question)
    {
        if (string.IsNullOrWhiteSpace(QuestionText))
        {
            QuestionText = question;
        }

        AskedQuestion = string.Empty;
    }

    [RelayCommand]
    private void StopQuery() => _cts?.Cancel();

    [RelayCommand(CanExecute = nameof(CanCreateBundledHelpDataset))]
    private async Task CreateBundledHelpDatasetAsync()
    {
        if (!CanCreateBundledHelpDataset())
            return;

        var previousName = NewDatasetName;
        var previousPath = IngestPath;
        var previousWebLoader = EnableWebLoader;
        var previousPolicy = IngestPolicy;
        try
        {
            NewDatasetName = "Hermaeus Help";
            IngestPath = BundledHelpDirectory;
            EnableWebLoader = false;
            IngestPolicy = IngestDuplicatePolicy.Replace;
            await IngestAsync();
        }
        finally
        {
            NewDatasetName = previousName;
            IngestPath = previousPath;
            EnableWebLoader = previousWebLoader;
            IngestPolicy = previousPolicy;
        }
    }
}
