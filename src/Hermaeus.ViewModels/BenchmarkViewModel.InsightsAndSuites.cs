using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Hermaeus.Services;
using System.Globalization;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Hermaeus.ViewModels;

public partial class BenchmarkViewModel
{
    /// <summary>
    /// r25 doc 04 4.2: the per-case rows behind Best overall, paired with the
    /// runner-up's row for the same case. Not a new panel; an expander inside the
    /// Insights tab, per r24's rejection of a nav panel per feature.
    /// </summary>
    private void BuildInsightsBreakdown(BenchmarkInsightsReport report)
    {
        InsightsBestOverallCases.Clear();
        InsightsRunnerUpName = string.Empty;

        var best = report.BestOverall;
        if (best is null)
            return;

        var runnerUp = report.Models.Skip(1).FirstOrDefault();
        InsightsRunnerUpName = runnerUp?.ModelName ?? string.Empty;

        var runnerUpByCase = runnerUp?.CasesOrEmpty
            .GroupBy(c => c.CaseId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        foreach (var caseResult in best.CasesOrEmpty)
        {
            ModelCaseResult? paired = null;
            runnerUpByCase?.TryGetValue(caseResult.CaseId, out paired);
            InsightsBestOverallCases.Add(new ModelCaseComparisonViewModel(caseResult, paired));
        }
    }

    /// <summary>
    /// r26 doc 04 4.3: the cross-suite leader, the number of suites it rests
    /// on, and its standing in each of them. When there is no honest answer the
    /// card shows the explanation instead of a name.
    /// </summary>
    private void BuildCrossSuiteCard(BenchmarkInsightsReport report)
    {
        CrossSuitePlacements.Clear();
        CrossSuiteCaveats.Clear();

        var crossSuite = report.CrossSuiteOrNone;
        var boards = report.SuiteLeaderboardsOrEmpty;

        CrossSuiteExplanation = crossSuite.Explanation;
        CrossSuiteLeaderName = crossSuite.Leader is null ? string.Empty : crossSuite.Leader.ModelName;
        CrossSuiteBasis = crossSuite.HasAnswer
            ? $"across {crossSuite.SuiteCount} suite(s), each counting once"
            : string.Empty;

        if (crossSuite.Leader is { } leader)
        {
            foreach (var placement in leader.Placements)
            {
                var board = boards.FirstOrDefault(b => string.Equals(b.SuiteId, placement.SuiteId, StringComparison.OrdinalIgnoreCase));
                CrossSuitePlacements.Add(new CrossSuitePlacementViewModel(placement, board));
            }
        }

        foreach (var caveat in crossSuite.Caveats)
            CrossSuiteCaveats.Add(caveat);
        OnPropertyChanged(nameof(HasCrossSuiteCaveats));
    }

    [RelayCommand]
    private void ToggleInsightsBreakdown() => IsInsightsBreakdownExpanded = !IsInsightsBreakdownExpanded;

    [RelayCommand]
    private async Task RerunFromInsightsAsync(ModelAggregateViewModel? model)
    {
        if (model is null) return;
        var suite = Suites.FirstOrDefault(s => s.Id == SelectedSuite?.Id) ?? Suites.FirstOrDefault();
        var candidate = Models.FirstOrDefault(m => m.Id == model.ModelId);
        if (suite is null || candidate is null)
        {
            _toasts.Show("Re-run unavailable", "Could not find a matching suite or model to re-run.", ToastKind.Info, 5000);
            return;
        }

        SelectedSuite = suite;
        SelectedModel = candidate;
        // r12 03-runtime-vm-correctness.md 3.8: route through the command so
        // CanRun is actually honored; calling RunAsync() directly bypassed
        // the CanExecute guard entirely.
        await RunCommand.ExecuteAsync(null);
    }

    [RelayCommand]
    private async Task ShowCaseInfoAsync(BenchmarkResultViewModel? result)
    {
        if (result is not null && RequestShowCaseInfo is not null)
            await RequestShowCaseInfo(result);
    }

    private async Task ReloadRunsAsync()
    {
        var runs = (await _benchmarks.GetRunsAsync()).Select(r => new BenchmarkRunViewModel(r)).ToList();
        Runs.Clear();
        foreach (var run in runs)
            Runs.Add(run);

        UpdateRankedRuns(runs);

        // Reselecting a run here is bookkeeping, not the user asking for it.
        // Picking a different suite reloads the runs, which reassigned
        // SelectedRun, which OnSelectedRunChanged could not tell apart from a
        // row click, so choosing a suite threw the user onto the Run Detail
        // tab when they were reading Per-Suite Rankings.
        var selectedRunId = SelectedRun?.Id;
        _suppressRunDetailJump = true;
        try
        {
            // Runs.Clear replaces the row instances. Retaining the old row by
            // id left Run Detail bound to stale result objects after refresh.
            SelectedRun = selectedRunId is null
                ? Runs.FirstOrDefault()
                : Runs.FirstOrDefault(r => string.Equals(r.Id, selectedRunId, StringComparison.Ordinal))
                    ?? Runs.FirstOrDefault();
        }
        finally
        {
            _suppressRunDetailJump = false;
        }

        ExportAllRunsCommand.NotifyCanExecuteChanged();
    }

    private void UpdateRankedRuns(List<BenchmarkRunViewModel> runs)
    {
        RankedRuns.Clear();
        var suiteRuns = SelectedSuite is null
            ? runs
            : runs.Where(r => string.Equals(r.Run.SuiteId, SelectedSuite.Id, StringComparison.Ordinal)).ToList();
        var list = suiteRuns.Where(r => r.Run.ComparisonEligible).Select(r => r.Run).ToList();
        var eligibleModelCount = list.Select(GetRankingGroupKey).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        var unverifiedCount = suiteRuns.Count(r => !r.Run.ComparisonEligible);
        RankingEmptyState = BuildRankingEmptyState(suiteRuns.Count, eligibleModelCount, unverifiedCount);

        // counts per model for display
        var counts = list.GroupBy(r => GetRankingGroupKey(r), StringComparer.OrdinalIgnoreCase)
                         .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

        var candidates = list.GroupBy(r => GetRankingGroupKey(r), StringComparer.OrdinalIgnoreCase)
                             .Select(g => g.OrderByDescending(r => r.StartedAt).First());

        var ranked = _benchmarks.Rank(candidates);
        var rank = 0;
        foreach (var run in ranked)
        {
            rank++;
            counts.TryGetValue(GetRankingGroupKey(run), out var count);
            RankedRuns.Add(new BenchmarkRunViewModel(run, Math.Max(1, count)) { Rank = rank });
        }
    }

    private static string BuildRankingEmptyState(int recordedRunCount, int eligibleModelCount, int unverifiedCount)
    {
        if (eligibleModelCount >= 2)
            return string.Empty;

        var evidenceNote = unverifiedCount > 0
            ? $" {unverifiedCount} recorded run{(unverifiedCount == 1 ? " is" : "s are")} excluded because runtime evidence is unverified."
            : string.Empty;

        return eligibleModelCount switch
        {
            1 => $"One eligible model is recorded. Run this suite on one more eligible model to compare them.{evidenceNote}",
            0 when recordedRunCount > 0 => $"No eligible runs can be ranked yet. Verify runtime evidence, then run this suite on two eligible models to compare them.{evidenceNote}",
            _ => "Run the same suite against two or more eligible models to compare them."
        };
    }

    private bool CanRun() => !IsRunning && SelectedSuite is not null && SelectedModel is not null;

    private bool CanExportAll() => !IsRunning && Runs.Count > 0;

    partial void OnSelectedSuiteChanged(BenchmarkSuite? value)
    {
        ApplySuiteDefaults();
        RunCommand.NotifyCanExecuteChanged();
        RerunCommand.NotifyCanExecuteChanged();
        if (!_isLoading)
        {
            // Refresh ranking view to show only runs for the selected suite.
            _ = ReloadRunsAsync();
        }
    }

    partial void OnSelectedModelChanged(LlmModel? value)
    {
        RunCommand.NotifyCanExecuteChanged();
        RerunCommand.NotifyCanExecuteChanged();
        if (_isLoading || value is null || !IsManagedLocalGguf(value))
            return;

        // r17 02-benchmark-truth.md 2.7: merely browsing this dropdown used to stop and
        // restart the live managed chat server (a 1-2 minute operation on large models)
        // before Run was ever clicked. RunAsync already calls PrepareSelectedModelAsync at
        // run time, which performs the same switch when actually needed; selecting a model
        // now only sets a passive hint when it differs from what is currently served.
        if (_services is not null && !string.Equals(_settings.Settings.Llm.DefaultModel, value.Id, StringComparison.OrdinalIgnoreCase))
            Status = $"Will start managed llama.cpp for {value.Name} when the benchmark runs.";
    }
    partial void OnIsRunningChanged(bool value)
    {
        RunCommand.NotifyCanExecuteChanged();
        RerunCommand.NotifyCanExecuteChanged();
        ExportAllRunsCommand.NotifyCanExecuteChanged();
    }

    partial void OnSelectedRunChanged(BenchmarkRunViewModel? value)
    {
        SelectedResults.Clear();
        if (value is null) return;
        foreach (var result in value.Run.Results.Select(r => new BenchmarkResultViewModel(r)))
            SelectedResults.Add(result);
        SelectedResult = SelectedResults.FirstOrDefault();

        // Only jump tabs for a deliberate selection: a row click, or a run or
        // rerun the user just started finishing. Never for a selection the app
        // made on its own while reloading (initial load, or a suite change).
        if (!_isLoading && !_suppressRunDetailJump)
            SelectedTabIndex = RunDetailTabIndex;
    }

    /// <summary>Position of the "Run Detail" tab in BenchmarkView's TabControl.</summary>
    public const int RunDetailTabIndex = 3;

    private void ApplySuiteDefaults()
    {
        if (SelectedSuite is null) return;
        Temperature = SelectedSuite.Temperature;
        TimeoutSeconds = SelectedSuite.TimeoutSeconds;
        MaxCases = SelectedSuite.MaxCases;
    }

    private BenchmarkSuite ConfigureSuite(BenchmarkSuite source)
    {
        var suite = CloneSuite(source);
        suite.Temperature = Temperature;
        suite.TimeoutSeconds = TimeoutSeconds;
        suite.MaxCases = MaxCases;
        return suite;
    }

    private Task PrepareSelectedModelAsync(CancellationToken ct) =>
        SelectedModel is null ? Task.CompletedTask : PrepareModelAsync(SelectedModel, ct);

    private async Task PrepareModelAsync(LlmModel model, CancellationToken ct)
    {
        if (_services is null || !IsManagedLocalGguf(model))
            return;

        // Only restart if the model has actually changed to avoid 1-2 minute delays on every run.
        // This is a coarse, model-ID-based fast skip; SelectModelAndRestartAsync
        // (ServicesViewModel.cs) also guards by normalized file path further in,
        // so an unchanged model never restarts even if this check is bypassed.
        if (string.Equals(_settings.Settings.Llm.DefaultModel, model.Id, StringComparison.OrdinalIgnoreCase))
            return;

        await _services.SelectChatModelAndRestartAsync(model.Id, ct);
    }

    private List<LlmModel> DiscoverLocalGgufModels(IEnumerable<string> existingIds)
    {
        var existing = new HashSet<string>(existingIds, StringComparer.OrdinalIgnoreCase);
        return Hermaeus.Services.LocalAiAssetLocator.FindGgufModels(_settings.Settings.DataManagement.LocalAiAssetsRoot)
            .Where(path => !existing.Contains(path))
            .Select(path => new LlmModel
            {
                Id = path,
                Name = Path.GetFileNameWithoutExtension(path),
                Provider = "local GGUF",
                ProviderTag = "llama.cpp",
                SizeBytes = new FileInfo(path).Length,
                ModifiedAt = File.GetLastWriteTimeUtc(path),
                Tags = ["managed", "gguf"]
            })
            .ToList();
    }

    private static bool IsManagedLocalGguf(LlmModel model) =>
        model.Id.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)
        && File.Exists(model.Id);

    private static string GetRankingGroupKey(BenchmarkRun run) =>
        string.IsNullOrWhiteSpace(run.ModelId) ? run.ModelName : run.ModelId;

    /// <summary>
    /// Every field the runner reads, not a subset. This dropped
    /// <see cref="BenchmarkSuite.IterationsPerCase"/>,
    /// <see cref="BenchmarkSuite.SuiteVersion"/>,
    /// <see cref="BenchmarkSuite.ScoringProfile"/> and the two baseline
    /// fields, so a suite that asked for repeated iterations ran exactly one
    /// per case and recorded its run as "Cold" with a default scoring profile
    /// and version. Every run launched from this panel since the clone was
    /// written had those fields silently reset to their defaults; it went
    /// unnoticed because the shipped suites all wanted 1 iteration anyway
    /// until r28 doc 02 2.2 asked the Speed Check for 5. Per-case fields have
    /// the same shape of bug and are copied whole here too.
    /// </summary>
    private static BenchmarkSuite CloneSuite(BenchmarkSuite suite) => new()
    {
        Id = suite.Id,
        Name = suite.Name,
        Description = suite.Description,
        SuiteVersion = suite.SuiteVersion,
        EvaluatorVersion = suite.EvaluatorVersion,
        ScoringProfile = suite.ScoringProfile,
        BaselineModelId = suite.BaselineModelId,
        BaselineModelName = suite.BaselineModelName,
        Temperature = suite.Temperature,
        TimeoutSeconds = suite.TimeoutSeconds,
        MaxCases = suite.MaxCases,
        IterationsPerCase = suite.IterationsPerCase,
        UseJudge = suite.UseJudge,
        JudgeModelId = suite.JudgeModelId,
        Cases = suite.Cases.Select(c => new BenchmarkCase
        {
            Id = c.Id,
            Name = c.Name,
            CaseVersion = c.CaseVersion,
            ExpectedBehaviourVersion = c.ExpectedBehaviourVersion,
            Prompt = c.Prompt,
            SystemPrompt = c.SystemPrompt,
            ExpectedKeywords = c.ExpectedKeywords.ToList(),
            ExpectedKeywordAlternatives = c.ExpectedKeywordAlternatives.Select(g => g.ToList()).ToList(),
            ExpectedRegexes = c.ExpectedRegexes.ToList(),
            ShouldRefuse = c.ShouldRefuse,
            Tags = c.Tags.ToList()
        }).ToList()
    };
}
