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

public partial class RagSourceViewModel : ObservableObject
{
    [ObservableProperty] private bool _isSelected;

    public int    Rank    { get; init; }
    public string Title   { get; init; } = string.Empty;
    public string File    { get; init; } = string.Empty;
    public string Path    { get; init; } = string.Empty;
    public string SourceId { get; init; } = string.Empty;
    public string SourceRevisionId { get; init; } = string.Empty;
    public string ContentHash { get; init; } = string.Empty;
    public string GenerationId { get; init; } = string.Empty;
    public string Content { get; init; } = string.Empty;
    public float  Score   { get; init; }
    public string ScoreDisplay => $"{Score:F3}";

    /// <summary>Per-signal breakdown for "why did retrieval choose this chunk" (r6 1.6).</summary>
    public int    OutOfCount       { get; init; }
    public float? VectorScore      { get; init; }
    public float? KeywordScore     { get; init; }
    public float? RerankScore      { get; init; }
    public string MatchedTerm      { get; init; } = string.Empty;
    public int    MatchedTermCount { get; init; }
    public string PlainLanguageSummary { get; init; } = string.Empty;
    public string VectorScoreDisplay  => VectorScore is { } v ? v.ToString("F3") : string.Empty;
    public string KeywordScoreDisplay => KeywordScore is { } k ? k.ToString("F3") : string.Empty;
    public string RerankScoreDisplay  => RerankScore is { } r ? r.ToString("F3") : string.Empty;
    public bool   HasVectorScore  => VectorScore.HasValue;
    public bool   HasKeywordScore => KeywordScore.HasValue;
    public bool   HasRerankScore  => RerankScore.HasValue;

    public string CitationLabel => $"[{Rank}] {Title}";
    public string ShortCitationLabel => $"[{Rank}]";
    public string CitationIdentity => string.IsNullOrWhiteSpace(SourceRevisionId)
        ? "Legacy or unversioned source"
        : $"Revision {SourceRevisionId} · {ContentHash[..Math.Min(ContentHash.Length, 12)]}";
    public string Snippet
    {
        get
        {
            var flat = Content.Replace('\n', ' ').Trim();
            return flat.Length > 220 ? flat[..217] + "..." : flat;
        }
    }
}

public sealed class RagIngestReportItemViewModel
{
    public RagIngestReportItemViewModel(DocumentIngestReport report)
    {
        Path = report.Path;
        Status = report.Status;
        Message = report.Message;
    }

    public string Path { get; }
    public DocumentIngestStatus Status { get; }
    public string Message { get; }
    public string StatusLabel => Status switch
    {
        DocumentIngestStatus.Added => "Added",
        DocumentIngestStatus.Replaced => "Replaced",
        DocumentIngestStatus.SkippedUnchanged => "Unchanged",
        DocumentIngestStatus.ReportOnly => "Info",
        DocumentIngestStatus.Error => "Error",
        _ => Status.ToString()
    };
}

public sealed class RagDatasetManagerItemViewModel
{
    public RagDatasetManagerItemViewModel(RagDataset dataset, string currentEmbeddingModel)
    {
        Dataset = dataset;
        Id = dataset.Id;
        Name = dataset.Name;
        Description = dataset.Description;
        ChunkCount = dataset.ChunkCount;
        CreatedAt = dataset.CreatedAt;
        EmbeddingModel = string.IsNullOrWhiteSpace(dataset.Config.EmbeddingModel) ? "unknown" : dataset.Config.EmbeddingModel;
        EmbeddingDimensions = dataset.Config.EmbeddingDimensions;
        CurrentEmbeddingModel = currentEmbeddingModel;
    }

    public RagDataset Dataset { get; }
    public string Id { get; }
    public string Name { get; }
    public string Description { get; }
    public int ChunkCount { get; }
    public DateTime CreatedAt { get; }
    public string EmbeddingModel { get; }
    public int EmbeddingDimensions { get; }
    public string CurrentEmbeddingModel { get; }
    public int SourceCount { get; set; }
    public int MissingFiles { get; set; }
    public int StaleFiles { get; set; }
    public int DuplicateSources { get; set; }
    public IReadOnlyList<string> MissingSourcePaths { get; set; } = [];
    public IReadOnlyList<RagDatasetGeneration> GenerationHistory { get; set; } = [];
    public string LastIngestLabel => CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    public string GenerationHistoryLabel => GenerationHistory.Count switch
    {
        0 => "Generations: none",
        1 => "Generations: 1 published",
        var count => $"Generations: {count} published, latest is current"
    };

    /// <summary>doc 03 3.5: watched-source surfacing on the Dataset Manager card.</summary>
    public int WatchedSourceCount => Dataset.Config.WatchedSources.Count;
    public RagRefreshPlan? DriftPlan { get; set; }
    public string WatchedLastRefreshLabel
    {
        get
        {
            var last = Dataset.Config.WatchedSources.Where(w => w.LastRefreshUtc.HasValue).Select(w => w.LastRefreshUtc!.Value).DefaultIfEmpty().Max();
            return last == default ? "never refreshed" : $"checked {last.ToLocalTime():yyyy-MM-dd HH:mm}";
        }
    }
    public string WatchedDriftSummary => DriftPlan is null
        ? string.Empty
        : DriftPlan.HasDrift
            ? $"{DriftPlan.ChangedFiles.Count} changed, {DriftPlan.NewFiles.Count} new, {DriftPlan.MissingFiles.Count} missing"
            : "up to date";
    public string DimensionsLabel => EmbeddingDimensions <= 0 ? "unknown dimensions" : $"{EmbeddingDimensions:N0} dimensions";

    // ── r27 02-retrieval-that-scales.md 2.7: the ceiling, before you hit it ──

    /// <summary>Bytes this dataset's semantic scan index occupies in memory, exact arithmetic over chunk count and dimension.</summary>
    public long ScanIndexBytes { get; set; }

    /// <summary>The in-memory budget every dataset's scan index shares.</summary>
    public long ScanIndexBudgetBytes { get; set; }

    /// <summary>True when this dataset's index currently fits, and is therefore scanned from memory rather than from storage.</summary>
    public bool ScanIndexCached => ScanIndexBudgetBytes > 0 && ScanIndexBytes > 0 && ScanIndexBytes <= ScanIndexBudgetBytes;

    /// <summary>
    /// The same factual register as the rest of the dataset health line: a size
    /// against a budget, and what happens above it. Not a warning and not a
    /// recommendation.
    /// </summary>
    public string ScanIndexLabel
    {
        get
        {
            if (ScanIndexBudgetBytes <= 0 || EmbeddingDimensions <= 0)
                return "Search index: size unknown until this dataset is indexed";

            var used = FormatMib(ScanIndexBytes);
            var budget = FormatMib(ScanIndexBudgetBytes);
            return ScanIndexCached
                ? $"Search index: {used} of {budget} in memory"
                : $"Search index: {used}, over the {budget} memory budget; queries read from storage and are slower";
        }
    }

    private static string FormatMib(long bytes) =>
        bytes >= 1024L * 1024L ? $"{bytes / 1024d / 1024d:0.#} MiB" : $"{Math.Max(bytes / 1024d, 0):0.#} KiB";
    public bool ReindexRequired => !string.IsNullOrWhiteSpace(CurrentEmbeddingModel)
        && !string.Equals(EmbeddingModel, "unknown", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(EmbeddingModel, CurrentEmbeddingModel, StringComparison.OrdinalIgnoreCase);
    public string ReindexStatus => ReindexRequired
        ? $"Reindex required: dataset uses {EmbeddingModel}, current provider is {CurrentEmbeddingModel}."
        : $"Embedding model: {EmbeddingModel}";
}

/// <summary>
/// One dataset that can be included in the next RAG question. This is kept
/// separate from the manager's SelectedDataset because ingest, reindex and
/// evaluation still operate on exactly one dataset at a time.
/// </summary>
public sealed class RagDatasetQueryOptionViewModel : ObservableObject
{
    private bool _isIncluded;

    public RagDatasetQueryOptionViewModel(RagDataset dataset, bool isIncluded)
    {
        Dataset = dataset;
        _isIncluded = isIncluded;
    }

    public RagDataset Dataset { get; }
    public string Id => Dataset.Id;
    public string Name => Dataset.Name;
    public int ChunkCount => Dataset.ChunkCount;
    public string ChunkLabel => $"{ChunkCount} chunk{(ChunkCount == 1 ? "" : "s")}";
    public string ScopeLabel => Dataset.Config.EnableWebLoader ? "Remote web" : "Local files";

    public bool IsIncluded
    {
        get => _isIncluded;
        set
        {
            if (_isIncluded == value)
                return;
            _isIncluded = value;
            OnPropertyChanged();
            SelectionChanged?.Invoke();
        }
    }

    internal Action? SelectionChanged { get; set; }
}

public sealed class RagEvalResultViewModel
{
    public RagEvalResultViewModel(RagEvalResult result)
    {
        CaseId = result.CaseId;
        Question = result.Question;
        RetrievalHit = result.RetrievalHit;
        KeywordHit = result.KeywordHit;
        RefusalCorrect = result.RefusalCorrect;
        RefusalAssessment = string.IsNullOrWhiteSpace(result.RefusalAssessment) ? "Unknown" : result.RefusalAssessment;
        RefusalEvaluatorVersion = string.IsNullOrWhiteSpace(result.RefusalEvaluatorVersion) ? "Unknown" : result.RefusalEvaluatorVersion;
        Passed = result.Passed;
        LatencyMs = result.LatencyMs;
        GroundingScore = result.GroundingScore;
        Answer = result.Answer;
        Notes = result.Notes;
        RetrievedSummary = string.Join("  ", result.Retrieved.Take(3).Select(r => $"[{r.Rank}] {r.Title}"));
    }

    public string CaseId { get; }
    public string Question { get; }
    public bool RetrievalHit { get; }
    public bool KeywordHit { get; }
    public bool RefusalCorrect { get; }
    public string RefusalAssessment { get; }
    public string RefusalEvaluatorVersion { get; }
    public bool Passed { get; }
    public double LatencyMs { get; }
    public float GroundingScore { get; }
    public string Answer { get; }
    public string Notes { get; }
    public string RetrievedSummary { get; }
    public string StatusLabel => Passed ? "PASS" : "FAIL";
    public string LatencyDisplay => $"{LatencyMs:F0} ms";
}
