using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Hermaeus.Services;
using System.Globalization;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Hermaeus.ViewModels;

public sealed class BenchmarkRunViewModel
{
    public BenchmarkRun Run { get; }
    public int RunCount { get; }
    /// <summary>1-based position in RankedRuns order (r19 6.6); 0 (unset) outside a ranked context.</summary>
    public int Rank { get; set; }
    public string Id => Run.Id;
    public string Title => $"{Run.SuiteName} · {Run.ModelName}";
    public string Model => string.IsNullOrWhiteSpace(Run.Provider) ? Run.ModelName : $"{Run.ModelName} [{Run.Provider}]";
    public string Status => Run.ComparisonEligible
        ? Run.Status
        : $"{Run.Status} · {(string.IsNullOrWhiteSpace(Run.Metadata.EvidenceStatus) ? "evidence unknown" : Run.Metadata.EvidenceStatus)}";
    public string Started => Run.StartedAt.ToLocalTime().ToString("g");
    public string Score => $"{Run.RankingScore:P0}";
    /// <summary>0-100 fill for the Rankings score bar (r19 6.6); RankingScore is a 0-1 fraction.</summary>
    public double ScorePercent => Math.Clamp(Run.RankingScore * 100, 0, 100);
    public string PassRate => $"{Run.PassRate:P0}";
    public string Speed => $"median {Run.MedianApproxTokensPerSecond:F1} tok/s";
    public string FirstToken => $"median {Run.MedianFirstTokenMs:F0} ms";
    public string RunCountLabel => RunCount == 1 ? "Best run" : $"Best of {RunCount} runs";
    public bool HasResults => Run.Results.Count > 0;
    public BenchmarkResultViewModel? FirstResult => Run.Results.FirstOrDefault() is { } result ? new BenchmarkResultViewModel(result) : null;
    public string Summary => Run.ComparisonEligible
        ? $"{Score} · pass {PassRate} · {Speed} · first {FirstToken} · failures {Run.FailureCount}"
        : $"unverified evidence · pass {PassRate} · {Speed} · first {FirstToken} · failures {Run.FailureCount}";
    public string EvidenceReasonSummary => Run.ComparisonEligible
        ? string.Empty
        : string.Join("; ", (Run.RuntimeEvidence?.Reasons ?? []).Take(4)) switch
        {
            { Length: > 0 } reasons => $"Excluded from rankings: {reasons}",
            _ => "Excluded from rankings: runtime reconciliation is not recorded."
        };
    public bool HasEvidenceReasonSummary => EvidenceReasonSummary.Length > 0;
    public BenchmarkRunViewModel(BenchmarkRun run, int runCount = 1)
    {
        Run = run;
        RunCount = Math.Max(1, runCount);
    }
}

public sealed class BenchmarkResultViewModel
{
    public BenchmarkResult Result { get; }
    public string Title => $"{Result.Phase} {Result.IterationIndex + 1} · {(Result.Passed ? "PASS" : "FAIL")} · {Result.CaseName}";
    public string Timings => $"{Result.FirstTokenMs} ms first · {Result.TotalMs} ms total · {Result.ApproxTokensPerSecond:F1} tok/s";

    /// <summary>
    /// Draft acceptance beside the speed (r28 doc 02 2.4), because tok/s alone
    /// cannot tell "drafting engaged and did not help" from "drafting never
    /// engaged". Empty when the server reported no draft counters, which is
    /// not the same fact as a measured zero and is never shown as one. No
    /// interpretation is attached: the number is the whole contribution.
    /// </summary>
    public string DraftAcceptance => Result.DraftTokens switch
    {
        null => string.Empty,
        0 => "0 drafted (drafting did not engage)",
        var drafted => $"{drafted:N0} drafted, {Result.DraftTokensAccepted ?? 0:N0} accepted ({(double)(Result.DraftTokensAccepted ?? 0) / drafted.Value:P0})"
    };
    public bool HasDraftAcceptance => Result.DraftTokens.HasValue;
    public string Quality => $"{Result.QualityScore:P0}";
    public string RefusalAssessment => string.IsNullOrWhiteSpace(Result.RefusalAssessment)
        ? "Unknown"
        : Result.RefusalAssessment;
    public string RefusalDetail => string.IsNullOrWhiteSpace(Result.RefusalDetail)
        ? "No refusal assessment detail was persisted."
        : Result.RefusalDetail;
    public string Checks => $"keyword {Result.KeywordHit} · regex {Result.RegexHit} · refusal {Result.RefusalCorrect} ({RefusalAssessment}) · failure {Result.FailureCategory}";
    public string Error => Result.Error;
    public string Output => Result.Output;
    public BenchmarkResultViewModel(BenchmarkResult result) => Result = result;
}

/// <summary>
/// r25 doc 04 4.2: one case, with the leader's score and the runner-up's score
/// for the same case side by side, so "best overall" can be checked instead of
/// taken on trust.
/// </summary>
public sealed class ModelCaseComparisonViewModel
{
    public ModelCaseComparisonViewModel(ModelCaseResult best, ModelCaseResult? runnerUp)
    {
        Best = best;
        RunnerUp = runnerUp;
    }

    public ModelCaseResult Best { get; }
    public ModelCaseResult? RunnerUp { get; }

    public string CaseName => Best.CaseName;
    public string TagsLabel => Best.Tags.Count == 0 ? string.Empty : string.Join(", ", Best.Tags);
    public string BestLabel => Describe(Best);
    public string RunnerUpLabel => RunnerUp is null ? "not run" : Describe(RunnerUp);
    public bool HasRunnerUp => RunnerUp is not null;

    /// <summary>True when the runner-up actually beat the leader on this case, which
    /// is exactly the kind of detail a single headline number hides.</summary>
    public bool RunnerUpWonThisCase =>
        RunnerUp is not null && RunnerUp.QualityScore > Best.QualityScore;

    private static string Describe(ModelCaseResult result) => result.Succeeded
        ? $"{result.QualityScore:P0} - {result.TokensPerSecond:F1} tok/s"
        : $"{result.QualityScore:P0} - failed";
}

public sealed class ModelAggregateViewModel
{
    public ModelAggregate Aggregate { get; }
    public string ModelId => Aggregate.ModelId;
    public string DisplayName => string.IsNullOrWhiteSpace(Aggregate.Quantization)
        ? Aggregate.ModelName
        : $"{Aggregate.ModelName} ({Aggregate.Quantization})";
    public string QualityLabel => $"{Aggregate.QualityScore:P0}";
    public string SpeedLabel => $"{Aggregate.TokensPerSecond:F1} tok/s";
    /// <summary>r25 doc 04 4.1: reports the cases the ranking was scored over, not just
    /// everything the model happened to run, when the two differ.</summary>
    public string EvidenceLabel => Aggregate.ComparedCaseCount > 0
        ? $"{Aggregate.RunCount} run(s), {Aggregate.ComparedCaseCount} shared case(s) compared of {Aggregate.CaseCount} result(s) recorded"
        : $"{Aggregate.RunCount} run(s), {Aggregate.CaseCount} case(s)";
    public string StaleLabel => Aggregate.IsStale ? "Stale - consider re-running" : string.Empty;
    public bool IsStale => Aggregate.IsStale;
    public ModelAggregateViewModel(ModelAggregate aggregate) => Aggregate = aggregate;
}

/// <summary>
/// One suite row under the cross-suite card (r26 doc 04 4.3): where the
/// cross-suite leader placed in that suite, expandable to the suite's own full
/// leaderboard.
/// </summary>
public sealed class CrossSuitePlacementViewModel
{
    public CrossSuitePlacementViewModel(CrossSuitePlacement placement, SuiteLeaderboard? board)
    {
        Placement = placement;
        Ranked = board is null ? [] : [.. board.Ranked.Select(a => new ModelAggregateViewModel(a))];
        BasisLabel = board is null || board.ComparisonBasisCaseCount <= 0
            ? string.Empty
            : $"ranked on {board.ComparisonBasisCaseCount} case(s) every model here ran";
    }

    public CrossSuitePlacement Placement { get; }
    public string SuiteName => Placement.SuiteName;
    public string PositionLabel => $"#{Placement.Position}";
    public string ScoreLabel => $"{Placement.QualityScore:P0} quality, {Placement.TokensPerSecond:F1} tok/s";
    public string BasisLabel { get; }
    public IReadOnlyList<ModelAggregateViewModel> Ranked { get; }
    public bool HasRanked => Ranked.Count > 0;
}

public sealed class TagLeaderboardViewModel
{
    public string Tag { get; }
    public IReadOnlyList<ModelAggregateViewModel> Ranked { get; }
    public IReadOnlyList<string> ComparisonSentences { get; }

    public TagLeaderboardViewModel(TagLeaderboard board, IReadOnlyList<ModelComparison> allComparisons)
    {
        Tag = board.Tag;
        Ranked = board.Ranked.Select(a => new ModelAggregateViewModel(a)).ToList();
        ComparisonSentences = allComparisons.Where(c => c.Tag == board.Tag).Select(c => c.Sentence).ToList();
    }
}

/// <summary>One row of the Insights tab's "Based on your usage" card (r6 02-usage-history-recommendations.md 2.3).</summary>
public sealed class UsageInsightViewModel
{
    public UsageInsightViewModel(UsageInsight insight) => Insight = insight;

    public UsageInsight Insight { get; }
    public string KindLabel => Insight.Kind.ToString();
    public string Sentence => Insight.Sentence;
    public bool HasRecommendation => Insight.RecommendedModelName is not null;
}
