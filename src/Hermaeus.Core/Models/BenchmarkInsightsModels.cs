namespace Hermaeus.Core.Models;

public sealed record ModelAggregate(
    string ModelId,
    string ModelName,
    string Quantization,
    string RuntimeKind,
    int RunCount,
    int CaseCount,
    double QualityScore,
    double TokensPerSecond,
    double StabilityScore,
    double RankingScore,
    double QualityPerSecond,
    DateTime LastRunAt,
    bool IsStale,
    /// <summary>
    /// r25 doc 04: how many cases this aggregate was actually scored over. For
    /// the overall ranking this is the size of the common case set, not
    /// everything the model happened to run, so the number on screen is the
    /// number the comparison rests on.
    /// </summary>
    int ComparedCaseCount = 0,
    /// <summary>Per-case rows behind this aggregate, for the drill-down (r25 doc 04 4.2).</summary>
    IReadOnlyList<ModelCaseResult>? Cases = null)
{
    public IReadOnlyList<ModelCaseResult> CasesOrEmpty => Cases ?? [];
}

/// <summary>
/// One case's contribution to a <see cref="ModelAggregate"/> (r25 doc 04 4.2):
/// what the model scored on a specific case, so "best overall" can be checked
/// rather than taken on trust.
/// </summary>
public sealed record ModelCaseResult(
    string CaseId,
    string CaseName,
    string CaseVersion,
    IReadOnlyList<string> Tags,
    double QualityScore,
    double TokensPerSecond,
    bool Succeeded);

public sealed record TagLeaderboard(string Tag, IReadOnlyList<ModelAggregate> Ranked);

/// <summary>
/// One suite's own leaderboard, ranked by the same shared-case-set rule the
/// overall board uses: only cases every ranked model in this suite actually
/// ran, keyed on case id and case version. <see cref="ComparisonBasisCaseCount"/>
/// of 0 means the suite has no shared exam to rank on and is reported as such
/// rather than dropped silently.
/// </summary>
public sealed record SuiteLeaderboard(
    string SuiteId,
    string SuiteName,
    IReadOnlyList<ModelAggregate> Ranked,
    int ComparisonBasisCaseCount)
{
    public bool IsUsable => ComparisonBasisCaseCount > 0 && Ranked.Count > 0;
    public bool IsSingleModel => Ranked.Count == 1;
}

/// <summary>Where one model placed in one suite, and the numbers that put it there.</summary>
public sealed record CrossSuitePlacement(
    string SuiteId,
    string SuiteName,
    int Position,
    double QualityScore,
    double TokensPerSecond);

/// <summary>One model's cross-suite standing: its mean position over the suites every ranked model ran.</summary>
public sealed record CrossSuiteStanding(
    string ModelId,
    string ModelName,
    double MeanPosition,
    double MeanQualityPerSecond,
    IReadOnlyList<CrossSuitePlacement> Placements);

/// <summary>
/// Best across all suites, computed from the per-suite standings rather than
/// from a pool of every case. Pooling would let a 40 case suite outvote a 5
/// case suite eight to one, so "best across all suites" would silently mean
/// "best on the biggest suite"; ranking per suite and then averaging gives
/// each suite one vote, which is what the phrase means in English.
///
/// When there is no honest answer, <see cref="Ranked"/> is empty and
/// <see cref="Explanation"/> says which case it is and what would fix it.
/// </summary>
public sealed record CrossSuiteRanking(
    IReadOnlyList<CrossSuiteStanding> Ranked,
    int SuiteCount,
    string Explanation,
    IReadOnlyList<string> Caveats)
{
    public static readonly CrossSuiteRanking None =
        new([], 0, "No benchmark runs to compare across suites yet.", []);

    public bool HasAnswer => Ranked.Count > 0;
    public CrossSuiteStanding? Leader => Ranked.Count == 0 ? null : Ranked[0];
}

public sealed record ModelComparison(
    string ModelA,
    string ModelB,
    string Tag,
    double QualityDeltaPercent,
    double SpeedRatio,
    string Sentence);

public sealed record BenchmarkInsightsReport(
    int TotalRuns,
    int ComparableRuns,
    int ModelCount,
    DateTime? OldestComparableRun,
    IReadOnlyList<ModelAggregate> Models,
    IReadOnlyList<TagLeaderboard> TagLeaderboards,
    IReadOnlyList<ModelComparison> Comparisons,
    IReadOnlyList<string> Caveats,
    IReadOnlyList<UsageInsight>? UsageInsights = null,
    /// <summary>
    /// r25 doc 04 4.1: how many cases every ranked model actually ran. The
    /// overall ranking rests on exactly these cases, and 0 means there was no
    /// shared exam to rank on.
    /// </summary>
    int ComparisonBasisCaseCount = 0,
    /// <summary>One board per suite (r26 doc 04 4.1). Optional and trailing so every existing construction site keeps compiling.</summary>
    IReadOnlyList<SuiteLeaderboard>? SuiteLeaderboards = null,
    /// <summary>Best across all suites, by mean per-suite standing (r26 doc 04 4.2). Null on a report built before suite boards existed.</summary>
    CrossSuiteRanking? CrossSuite = null)
{
    public bool HasData => ComparableRuns > 0;

    public IReadOnlyList<SuiteLeaderboard> SuiteLeaderboardsOrEmpty => SuiteLeaderboards ?? [];
    public CrossSuiteRanking CrossSuiteOrNone => CrossSuite ?? CrossSuiteRanking.None;

    /// <summary>
    /// r25 doc 04 4.1: null when there is no shared case set big enough to name
    /// a winner honestly.
    ///
    /// Before r25 this was simply <c>Models[0]</c> over per-model averages taken
    /// across whatever cases each model happened to have run, with no
    /// requirement that two models sat the same exam: a model that ran one
    /// short, easy suite could outrank a model that ran everything. An honest
    /// "not enough shared results" is worth more than a confident wrong answer.
    /// </summary>
    public ModelAggregate? BestOverall =>
        Models.Count == 0 || ComparisonBasisCaseCount <= 0 ? null : Models[0];

    /// <summary>
    /// r25 doc 04 4.3: <see cref="ModelAggregate.QualityPerSecond"/> is a blend
    /// of quality and speed, so the overall leader can be second on quality.
    /// That is the most decision-relevant fact on the page and it was invisible
    /// before r25.
    /// </summary>
    public ModelAggregate? QualityLeader => Models.Count == 0
        ? null
        : Models.OrderByDescending(m => m.QualityScore)
            .ThenBy(m => m.ModelId, StringComparer.Ordinal)
            .First();

    public bool QualityLeaderDiffersFromBest =>
        BestOverall is not null && QualityLeader is not null &&
        !string.Equals(QualityLeader.ModelId, BestOverall.ModelId, StringComparison.OrdinalIgnoreCase);

    public IReadOnlyList<UsageInsight> UsageInsightsOrEmpty => UsageInsights ?? [];
}

/// <summary>
/// One activity kind's usage-aware insight (r6 02-usage-history-recommendations.md
/// 2.3): which model the user actually reaches for, and, when benchmark
/// data disagrees enough, a recommendation. Never a recommendation from
/// usage alone - only when a real leaderboard entry outranks the dominant
/// model by more than the same threshold as the r5 Doctor advisory.
/// </summary>
public sealed record UsageInsight(
    TraceKind Kind,
    string DominantModelId,
    string DominantModelName,
    double DominantShare,
    long TotalCalls,
    string? RecommendedModelName,
    double? RankingGapPoints,
    string Sentence);
