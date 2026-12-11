using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Hermaeus.Services;
using System.Globalization;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Hermaeus.ViewModels;

public partial class BenchmarkViewModel : ObservableObject
{
    private readonly BenchmarkService _benchmarks;
    private readonly ILlmService _llm;
    private readonly ModelProfileService _profiles;
    private readonly ISettingsService _settings;
    private readonly IToastService _toasts;
    private readonly ServicesViewModel? _services;
    private readonly IBenchmarkInsightsService? _insights;
    private readonly IVoiceOrchestrator? _voice;
    private readonly IAudioFeedbackService? _audioFeedback;
    private readonly RecommendationDerivationService? _recommendationDerivation;
    private readonly RecommendationApplicationService? _recommendationApplication;
    private CancellationTokenSource? _runCts;
    private bool _isLoading;
    /// <summary>Set while the app reassigns SelectedRun itself, so a bookkeeping selection never moves the user's tab.</summary>
    private bool _suppressRunDetailJump;
    private Task? _loadTask;
    private bool _insightsLoaded;

    public UiBoundCollection<BenchmarkSuite> Suites { get; } = [];
    public UiBoundCollection<BenchmarkRunViewModel> Runs { get; } = [];
    public UiBoundCollection<BenchmarkRunViewModel> RankedRuns { get; } = [];
    public UiBoundCollection<LlmModel> Models { get; } = [];
    public UiBoundCollection<BenchmarkResultViewModel> SelectedResults { get; } = [];
    public UiBoundCollection<TagLeaderboardViewModel> InsightsLeaderboards { get; } = [];
    public UiBoundCollection<string> InsightsCaveats { get; } = [];
    /// <summary>"Based on your usage" card rows; empty when no activity kind has enough calls yet (r6 2.3).</summary>
    public UiBoundCollection<UsageInsightViewModel> InsightsUsage { get; } = [];
    public UiBoundCollection<RecommendationReviewViewModel> Recommendations { get; } = [];
    public bool HasRecommendations => Recommendations.Count > 0;

    [ObservableProperty] private bool _isLoadingInsights;
    [ObservableProperty] private string _insightsHeader = string.Empty;
    [ObservableProperty] private bool _insightsHasData;
    [ObservableProperty] private ModelAggregateViewModel? _insightsBestOverall;

    /// <summary>
    /// r25 doc 04 4.1: what the overall ranking actually rests on, e.g. "across
    /// 24 case(s) run by all 3 model(s)". A ranking whose basis is invisible is a
    /// ranking you cannot check.
    /// </summary>
    [ObservableProperty] private string _insightsComparisonBasis = string.Empty;

    /// <summary>
    /// Shown instead of the Best overall card when benchmark runs exist but no
    /// two models have run enough of the same cases. An honest "not enough
    /// shared results" beats a confident wrong winner.
    /// </summary>
    [ObservableProperty] private bool _insightsHasNoComparisonBasis;

    /// <summary>r25 doc 04 4.3: set when the quality leader is not the blend leader.</summary>
    [ObservableProperty] private string _insightsQualityLeaderNote = string.Empty;
    public bool HasInsightsQualityLeaderNote => !string.IsNullOrEmpty(InsightsQualityLeaderNote);
    partial void OnInsightsQualityLeaderNoteChanged(string value) =>
        OnPropertyChanged(nameof(HasInsightsQualityLeaderNote));

    /// <summary>r25 doc 04 4.2: per-case rows behind Best overall, with the runner-up
    /// beside it so the comparison is visible rather than asserted.</summary>
    public UiBoundCollection<ModelCaseComparisonViewModel> InsightsBestOverallCases { get; } = [];

    /// <summary>
    /// r26 doc 04: best across all suites, by mean per-suite standing. Distinct
    /// from Best overall, which ranks on one shared case set; this one gives
    /// each suite a single vote so a large suite cannot outvote a small one.
    /// </summary>
    [ObservableProperty] private string _crossSuiteLeaderName = string.Empty;
    [ObservableProperty] private string _crossSuiteBasis = string.Empty;
    [ObservableProperty] private string _crossSuiteExplanation = string.Empty;
    public bool HasCrossSuiteLeader => CrossSuiteLeaderName.Length > 0;
    partial void OnCrossSuiteLeaderNameChanged(string value) => OnPropertyChanged(nameof(HasCrossSuiteLeader));
    public UiBoundCollection<CrossSuitePlacementViewModel> CrossSuitePlacements { get; } = [];
    public UiBoundCollection<string> CrossSuiteCaveats { get; } = [];
    public bool HasCrossSuiteCaveats => CrossSuiteCaveats.Count > 0;

    [ObservableProperty] private bool _isInsightsBreakdownExpanded;
    [ObservableProperty] private string _insightsRunnerUpName = string.Empty;

    public Func<Task<bool>>? RequestClearRunHistoryConfirmation { get; set; }
    public Func<BenchmarkResultViewModel, Task>? RequestShowCaseInfo { get; set; }
    public Func<BenchmarkRunViewModel, Task>? RequestShowRunInfo { get; set; }
    public Action<string>? RequestNavigate { get; set; }

    [ObservableProperty] private BenchmarkSuite? _selectedSuite;
    [ObservableProperty] private BenchmarkRunViewModel? _selectedRun;
    [ObservableProperty] private BenchmarkResultViewModel? _selectedResult;
    [ObservableProperty] private LlmModel? _selectedModel;
    [ObservableProperty] private string _status = "Ready.";
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private int _timeoutSeconds = 120;
    [ObservableProperty] private int _maxCases;
    [ObservableProperty] private double _temperature = 0.7;
    [ObservableProperty] private bool _runAllSuites = true;

    /// <summary>Index into the right-pane TabControl (Rankings, All Results, Insights, Run Detail).
    /// Selecting or completing a run jumps here (<see cref="OnSelectedRunChanged"/>) so results land
    /// next to where the user was looking instead of a separate, disconnected panel.</summary>
    [ObservableProperty] private int _selectedTabIndex;

    public BenchmarkViewModel(
        BenchmarkService benchmarks,
        ILlmService llm,
        ModelProfileService profiles,
        ISettingsService settings,
        IToastService toasts,
        ServicesViewModel? services = null,
        IBenchmarkInsightsService? insights = null,
        IVoiceOrchestrator? voice = null,
        RecommendationDerivationService? recommendationDerivation = null,
        RecommendationApplicationService? recommendationApplication = null,
        IAudioFeedbackService? audioFeedback = null)
    {
        _benchmarks = benchmarks;
        _llm = llm;
        _profiles = profiles;
        _settings = settings;
        _toasts = toasts;
        _services = services;
        _insights = insights;
        _voice = voice;
        _audioFeedback = audioFeedback;
        _recommendationDerivation = recommendationDerivation;
        _recommendationApplication = recommendationApplication;
        InsightsUsage.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasInsightsUsage));
        Runs.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasRuns));
        RankedRuns.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasComparableRankings));
    }

    public bool HasInsightsUsage => InsightsUsage.Count > 0;
    private bool _hasLoaded;
    public bool HasLoaded
    {
        get => _hasLoaded;
        private set => SetProperty(ref _hasLoaded, value);
    }

    /// <summary>Drives the "no runs yet" empty state (r8 02-onboarding-and-usability.md 2.6).</summary>
    public bool HasRuns => Runs.Count > 0;

    /// <summary>r19 6.6: a lonely ranked row reveals nothing by comparison; the Rankings tab
    /// asks for a second model instead of rendering a table of one.</summary>
    public bool HasComparableRankings => RankedRuns.Count >= 2;

    /// <summary>Explains the current per-suite ranking shortage, including why recorded but unverified runs are excluded.</summary>
    [ObservableProperty] private string _rankingEmptyState = "Run the same suite against two or more models to compare them.";

    /// <summary>
    /// Re-entrancy-safe (r12 02-async-and-threading.md 2.5): overlapping
    /// callers (panel navigation, startup) share the one in-flight load
    /// instead of each running their own Clear/re-add pass.
    /// </summary>
    [RelayCommand]
    public Task LoadAsync()
    {
        if (_loadTask is { IsCompleted: false } inFlight)
            return inFlight;

        var task = LoadCoreAsync();
        _loadTask = task;
        return task;
    }

    private async Task LoadCoreAsync()
    {
        _isLoading = true;
        HasLoaded = false;
        try
        {
            await _benchmarks.InitializeAsync();
            Suites.Clear();
            foreach (var suite in await _benchmarks.GetSuitesAsync())
                Suites.Add(suite);
            SelectedSuite = Suites.FirstOrDefault();
            ApplySuiteDefaults();

            Models.Clear();
            var models = await _llm.GetModelsAsync();
            _profiles.ApplyProfiles(models);
            foreach (var model in models.Where(m => m.IsVisible))
                Models.Add(model);
            foreach (var model in DiscoverLocalGgufModels(models.Select(m => m.Id)))
                Models.Add(model);
            SelectedModel = Models.FirstOrDefault(m => m.Id == _settings.Settings.Llm.DefaultModel) ?? Models.FirstOrDefault();

            await ReloadRunsAsync();
            Status = $"Loaded {Suites.Count} suite(s), {Runs.Count} run(s).";
            await RefreshInsightsIfLoadedAsync();
            HasLoaded = true;
        }
        finally
        {
            _isLoading = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task RunAsync()
    {
        if (SelectedSuite is null || SelectedModel is null) return;
        IsRunning = true;
        _runCts?.Cancel();
        _runCts?.Dispose();
        _runCts = new CancellationTokenSource();
        try
        {
            var suites = RunAllSuites ? Suites.ToList() : [SelectedSuite];
            BenchmarkRun? run = null;
            for (var i = 0; i < suites.Count; i++)
            {
                var suite = ConfigureSuite(suites[i]);
                Status = $"Running suite {i + 1}/{suites.Count}: {suite.Name}";
                run = await _benchmarks.RunAsync(
                    suite,
                    SelectedModel,
                    new Progress<string>(s => Status = $"{suite.Name}: {s}"),
                    _runCts.Token,
                    preparation: PrepareSelectedModelAsync);
                if (run.Status == "Cancelled")
                    break;
            }

            await ReloadRunsAsync();
            await RefreshInsightsIfLoadedAsync();
            if (run is not null)
                SelectedRun = Runs.FirstOrDefault(r => r.Id == run.Id);
            if (run?.Status == "Completed" && run.ComparisonEligible)
            {
                _toasts.Show("Benchmark complete", $"{suites.Count} suite(s) on {SelectedModel.Name}", ToastKind.Success, 7000);
            }
            else if (run?.Status == "Completed")
            {
                _toasts.Show("Benchmark complete, evidence unverified",
                    "The workload finished, but runtime authority was not proven, so it is excluded from rankings. "
                    + EvidenceReasonSummary(run),
                    ToastKind.Warning, 9000);
            }
            else if (run?.Status == "Cancelled")
            {
                _toasts.Show("Benchmark cancelled", "The partial run was saved.", ToastKind.Info, 7000);
            }
            else if (run?.Status == "Failed")
            {
                _toasts.Show("Benchmark failed", run.Error, ToastKind.Error, 7000);
            }
            NarrateCompletion(run, SelectedModel.Name);
        }
        finally
        {
            IsRunning = false;
            _runCts?.Dispose();
            _runCts = null;
            Status = "Ready.";
        }
    }

    private void NarrateCompletion(BenchmarkRun? run, string modelName)
    {
        if (run is null)
            return;

        if (_audioFeedback is not null)
            _ = _audioFeedback.PublishAsync(AudioFeedbackEventKind.LongOperationCompleted);

        if (_voice is null)
            return;

        var text = run.Status == "Cancelled"
            ? $"Benchmark {run.SuiteName} on {modelName} cancelled."
            : $"Benchmark {run.SuiteName} on {modelName} complete: {run.Passed} of {run.Total} passed.";
        _ = _voice.EnqueueAsync(new VoiceUtterance(text, VoiceChannel.Benchmark, VoicePriority.Normal, DedupeKey: $"benchmark:{run.Id}"));
    }

    private static string EvidenceReasonSummary(BenchmarkRun run)
    {
        var reasons = run.RuntimeEvidence?.Reasons
            .Where(reason => !string.IsNullOrWhiteSpace(reason))
            .Take(4)
            .ToArray() ?? [];
        return reasons.Length == 0
            ? "Open Run Detail for the reconciliation state."
            : $"Reasons: {string.Join(", ", reasons)}.";
    }

    [RelayCommand]
    private void Cancel()
    {
        _runCts?.Cancel();
        Status = "Cancelling benchmark...";
    }

    /// <summary>
    /// r12 03-runtime-vm-correctness.md 3.8: previously had no IsRunning
    /// guard, so clicking Rerun during an active run overwrote <see cref="_runCts"/>
    /// (Cancel then stopped only the newer run, leaking the older CTS) and
    /// interleaved status updates. Shares <see cref="CanRun"/> with the main
    /// Run command so a second Rerun mid-run is simply disabled.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task RerunAsync(BenchmarkRunViewModel? run)
    {
        if (run is null) return;
        IsRunning = true;
        _runCts?.Cancel();
        _runCts?.Dispose();
        _runCts = new CancellationTokenSource();
        try
        {
            var rerun = await _benchmarks.RerunAsync(run.Id, new Progress<string>(s => Status = s), _runCts.Token);
            await ReloadRunsAsync();
            await RefreshInsightsIfLoadedAsync();
            SelectedRun = Runs.FirstOrDefault(r => r.Id == rerun.Id);
        }
        finally
        {
            IsRunning = false;
            _runCts?.Dispose();
            _runCts = null;
            Status = "Ready.";
        }
    }

    [RelayCommand]
    private async Task DeleteRunAsync(BenchmarkRunViewModel? run)
    {
        if (run is null) return;
        await _benchmarks.DeleteRunAsync(run.Id);
        await ReloadRunsAsync();
        await RefreshInsightsIfLoadedAsync();
        _toasts.Show("Benchmark deleted", run.Title, ToastKind.Info);
    }

    [RelayCommand(CanExecute = nameof(CanExportAll))]
    private async Task ExportAllRunsAsync()
    {
        var root = Hermaeus.Services.SettingsService.ResolveDataRoot(_settings.Settings);
        var path = await _benchmarks.ExportAllAsync(Path.Combine(root, "benchmark-exports"));
        _toasts.Show("All benchmarks exported", path, ToastKind.Success, 7000);
    }

    [RelayCommand]
    private async Task ClearRunHistoryAsync()
    {
        if (Runs.Count == 0)
            return;

        if (RequestClearRunHistoryConfirmation is not null
            && !await RequestClearRunHistoryConfirmation())
            return;

        await _benchmarks.ClearRunsAsync();
        SelectedRun = null;
        SelectedResult = null;
        SelectedResults.Clear();
        await ReloadRunsAsync();
        await RefreshInsightsIfLoadedAsync();
        _toasts.Show("Benchmark history cleared", "Saved benchmark runs were removed.", ToastKind.Info);
    }

    [RelayCommand]
    public async Task ExportRunAsync(BenchmarkRunViewModel? run)
    {
        if (run is null) return;
        var root = Hermaeus.Services.SettingsService.ResolveDataRoot(_settings.Settings);
        var path = await _benchmarks.ExportAsync(run.Id, Path.Combine(root, "benchmark-exports"));
        _toasts.Show("Benchmark exported", path, ToastKind.Success, 7000);
    }

    [RelayCommand]
    private async Task ShowRunInfoAsync(BenchmarkRunViewModel? run)
    {
        if (run is null) return;
        // Prefer delegate-based dialog from view layer
        if (RequestShowRunInfo is not null)
        {
            await RequestShowRunInfo(run);
            return;
        }

        var result = run.FirstResult;
        if (result is not null && RequestShowCaseInfo is not null)
        {
            await RequestShowCaseInfo(result);
            return;
        }

        var md = $"{run.Title}\n{run.Summary}\nStarted: {run.Started}\nStatus: {run.Status}";
        _toasts.Show("Run info", md, ToastKind.Info, 8000);
    }

    /// <summary>doc 04 4.1: registered next to the ViewModel that owns the action.</summary>
    public void RegisterCommands(ICommandRegistry registry)
    {
        registry.Register(new AppCommand(
            Id: "benchmarks.refresh", Title: "Refresh benchmark runs", Area: "Benchmarks",
            Description: "Reload benchmark run history.",
            Keywords: ["benchmark", "refresh", "runs"], Shortcut: "",
            CanExecute: () => true,
            Execute: () => RefreshCommand.ExecuteAsync(null)));
    }

    [RelayCommand]
    private async Task RefreshAsync() => await LoadAsync();

    /// <summary>
    /// Loaded on demand (button/tab), never on page open: deserializing every
    /// stored run for aggregation should not tax normal page navigation.
    /// </summary>
    [RelayCommand]
    public async Task LoadInsightsAsync()
    {
        if (_insights is null || IsLoadingInsights) return;
        IsLoadingInsights = true;
        try
        {
            var report = await _insights.LoadReportAsync();
            _insightsLoaded = true;
            InsightsHasData = report.HasData;
            InsightsHeader = report.HasData
                ? $"You've run {report.TotalRuns} benchmark run(s) across {report.ModelCount} model(s) on this hardware."
                : $"No comparable benchmark data yet ({report.TotalRuns} run(s) recorded). Run a starter suite to get recommendations.";
            InsightsBestOverall = report.BestOverall is null ? null : new ModelAggregateViewModel(report.BestOverall);
            InsightsHasNoComparisonBasis = report.HasData && report.ComparisonBasisCaseCount <= 0;
            InsightsComparisonBasis = report.ComparisonBasisCaseCount <= 0
                ? string.Empty
                : $"across {report.ComparisonBasisCaseCount} case(s) run by all {report.Models.Count} ranked model(s)";
            InsightsQualityLeaderNote = report.QualityLeaderDiffersFromBest
                ? $"{report.QualityLeader!.ModelName} scores higher on quality alone; " +
                  "this ranking blends quality with speed."
                : string.Empty;
            BuildInsightsBreakdown(report);
            BuildCrossSuiteCard(report);

            InsightsLeaderboards.Clear();
            foreach (var board in report.TagLeaderboards)
                InsightsLeaderboards.Add(new TagLeaderboardViewModel(board, report.Comparisons));

            InsightsCaveats.Clear();
            foreach (var caveat in report.Caveats)
                InsightsCaveats.Add(caveat);

            InsightsUsage.Clear();
            foreach (var usage in report.UsageInsightsOrEmpty)
                InsightsUsage.Add(new UsageInsightViewModel(usage));
            await RefreshModelRecommendationsAsync(report, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _toasts.Show("Benchmark insights unavailable", ex.Message, ToastKind.Warning, 6000);
        }
        finally
        {
            IsLoadingInsights = false;
        }
    }

    private async Task RefreshModelRecommendationsAsync(BenchmarkInsightsReport report, CancellationToken ct)
    {
        Recommendations.Clear();
        if (_recommendationDerivation is null || _recommendationApplication is null)
            return;

        foreach (var usage in report.UsageInsightsOrEmpty.Where(value => value.RecommendedModelName is not null))
        {
            ct.ThrowIfCancellationRequested();
            var dominantIdentity = ExperienceJson.Hash($"model|{usage.DominantModelId}");
            var recommendedIdentity = ExperienceJson.Hash($"model|{usage.RecommendedModelName}");
            var targetIdentity = $"default-model-{usage.Kind}";
            var now = DateTime.UtcNow;
            var patch = RecommendationPatch.Create(
                "model-guidance",
                JsonSerializer.Serialize(new
                {
                    activity = usage.Kind.ToString(),
                    currentModelIdentity = dominantIdentity,
                    recommendedModelIdentity = recommendedIdentity
                }));
            var recommendation = await _recommendationDerivation.DeriveAsync(new RecommendationProposal(
                RecommendationKind.DefaultModel,
                targetIdentity,
                ExperienceJson.Hash($"default-model|{usage.Kind}|{dominantIdentity}"),
                patch,
                [new RecommendationEvidenceReference(
                    $"benchmark-insights-{usage.Kind}",
                    "benchmark-leaderboard",
                    Required: true,
                    CapabilityState.Available,
                    now,
                    TimeSpan.FromDays(30))],
                [new RecommendationCondition("activity", usage.Kind.ToString()),
                    new RecommendationCondition("benchmark-gap-points", usage.RankingGapPoints?.ToString("0.##", CultureInfo.InvariantCulture) ?? "0"),
                    new RecommendationCondition("usage-calls", usage.TotalCalls.ToString(CultureInfo.InvariantCulture))],
                [new RecommendationTradeoff("selection", "explicit-model-selection-only")],
                "review-default-model",
                1,
                "benchmark-guidance",
                now,
                TargetIdentityComplete: true,
                TargetExists: true,
                RequiredEvidenceRevoked: false,
                Contradicted: false,
                RequiredEvidenceExpired: false,
                MinimumFactsComplete: report.HasData,
                Actionable: false,
                ExpiresAtUtc: now.AddDays(30)));
            Recommendations.Add(new RecommendationReviewViewModel(
                recommendation,
                _recommendationApplication,
                currentServer: null,
                refresh: () => LoadInsightsAsync(),
                navigate: RequestNavigate));
        }
        OnPropertyChanged(nameof(HasRecommendations));
    }

    private async Task RefreshInsightsIfLoadedAsync()
    {
        if (_insightsLoaded)
            await LoadInsightsAsync();
    }
}
