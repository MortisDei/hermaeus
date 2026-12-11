using Hermaeus.Rag.Chunking;
using Hermaeus.Rag.Embeddings;
using Hermaeus.Rag.Models;
using Hermaeus.Rag.Retrieval;
using Hermaeus.Rag.Storage;
using Hermaeus.Core.Services;
using System.Security.Cryptography;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Hermaeus.Rag.Pipeline;

/// <summary>
/// Orchestrates the full ingest pipeline:
/// Load → Chunk → Embed (batched) → Store → BM25 stats
/// </summary>
public sealed partial class RagPipeline
{
    private static readonly HttpClient _defaultHttp = new() { Timeout = TimeSpan.FromSeconds(15) };
    private readonly SqliteRagStore   _store;
    private readonly IEmbeddingService _embed;
    private readonly ParagraphChunker  _chunker = new();
    private readonly HttpClient _http;
    private readonly RagIngestLimits _limits;

    private const int EmbedBatchSize = 10;
    private const int DirectoryFileBatchSize = 50;
    private const int MaxWebPageBytes = 2 * 1024 * 1024;

    // r10 02-rag-quality.md 2.1: raised from 192 so a default 1600-char chunk
    // (plus its metadata header) fits inside one embedding call; the retry
    // ladder still steps down for servers with small physical batches.
    private const int MaxEmbeddingInputTokens = 512;
    private static readonly int[] EmbeddingInputRetryTokenLimits = [MaxEmbeddingInputTokens, 256, 128];

    /// <summary>Header (title/path/heading/etc.) must not crowd out chunk content inside the embedding budget.</summary>
    private const int MaxHeaderTokens = 48;
    private static StringComparer PathComparer => OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    public RagPipeline(SqliteRagStore store, IEmbeddingService embed)
        : this(store, embed, null)
    {
    }

    public RagPipeline(SqliteRagStore store, IEmbeddingService embed, HttpClient? http)
        : this(store, embed, http, RagIngestLimits.Default)
    {
    }

    internal RagPipeline(SqliteRagStore store, IEmbeddingService embed, HttpClient? http, RagIngestLimits limits)
    {
        limits.Validate();
        _store = store;
        _embed = embed;
        _http = http ?? _defaultHttp;
        _limits = limits;
    }

    public async Task<IngestReport> IngestDirectoryAsync(
        RagDataset dataset,
        string directory,
        IProgress<IngestProgress>? progress = null,
        CancellationToken ct = default,
        IngestOptions? options = null,
        IReadOnlyList<string>? explicitFiles = null)
    {
        options ??= new IngestOptions();
        ValidateIngestConfig(dataset.Config);
        if (dataset.Config.ExtractionMode is not RagExtractionMode.TextMarkdown)
            throw new NotSupportedException($"{dataset.Config.ExtractionMode} is configured but not yet implemented. The provider slot is ready; install a concrete extractor before ingesting this profile.");

        // r24 doc 03 3.3: a watched-source refresh passes its own computed
        // new+changed file list (already filtered by include/exclude globs)
        // instead of the directory-wide .txt/.md/.pdf scan below.
        var files = explicitFiles?.OrderBy(f => f).ToList() ?? Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Where(file => SupportedTextFileTypes.IsSupported(file)
                || Path.GetExtension(file).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f)
            .ToList();

        if (files.Count == 0)
            throw new InvalidOperationException($"No supported text, source, or PDF files found in {directory}");

        var fileBatchCount = (int)Math.Ceiling(files.Count / (double)DirectoryFileBatchSize);
        var overallTotal = Math.Max(1, fileBatchCount * 3 + 2);
        progress?.Report(new IngestProgress("Chunking", 0, files.Count, $"Found {files.Count} files", 0, overallTotal, $"File batch 0 of {fileBatchCount}"));

        var report = new IngestReport();

        var existingChunks = await _store.GetStoredChunksAsync(dataset.Id, includeEmbeddings: true, ct);
        var existingHashes = await _store.GetSourceHashesAsync(dataset.Id, files, ct);
        var budget = new RagIngestBudget(_limits.MaxStagingBytes);

        var health = new RagIngestHealth { FileCount = files.Count };
        AddChunkSizeGuardWarning(health, dataset.Config);
        var duplicateKeys = new HashSet<string>(StringComparer.Ordinal);
        var totalChunksSeen = 0;

        var newChunks = new List<RagChunk>();
        var changedSourcePaths = new HashSet<string>(PathComparer);
        var sourceDescriptors = new Dictionary<string, RagSourceDescriptor>(StringComparer.Ordinal);
        var sourceRevisions = new Dictionary<string, RagSourceRevision>(StringComparer.Ordinal);

        // ── 1. Chunk and embed in file batches, but do not publish yet ─────
        // Every database write waits for the complete generation. The old
        // current pointer therefore remains query-visible through failure or
        // cancellation during this whole phase.
        for (int batchStart = 0; batchStart < files.Count; batchStart += DirectoryFileBatchSize)
        {
            ct.ThrowIfCancellationRequested();
            var batchIndex = batchStart / DirectoryFileBatchSize;
            var batchNumber = batchIndex + 1;
            var batchStepBase = batchIndex * 3;
            var batchLabel = $"File batch {batchNumber} of {fileBatchCount}";
            var fileBatch = files.Skip(batchStart).Take(DirectoryFileBatchSize).ToList();
            var batchChunks = new List<RagChunk>();
            var batchParents = new List<RagChunk>();

            for (int fi = 0; fi < fileBatch.Count; fi++)
            {
                ct.ThrowIfCancellationRequested();
                var file = fileBatch[fi];
                var absoluteFileIndex = batchStart + fi;
                var document = await LoadLocalDocumentAsync(file, health, ct);
                if (document is null)
                {
                    progress?.Report(new IngestProgress("Chunking", absoluteFileIndex + 1, files.Count, $"Skipped {Path.GetFileName(file)}", batchStepBase, overallTotal, batchLabel));
                    continue;
                }

                // decide planned action for this source
                var existingHash = existingHashes.TryGetValue(file, out var h) ? h : null;
                if (!string.IsNullOrWhiteSpace(existingHash) && existingHash == document.SourceHash)
                {
                    if (options.DuplicatePolicy == IngestDuplicatePolicy.SkipIfUnchanged)
                    {
                        report.Documents.Add(new DocumentIngestReport { Path = document.SourcePath, Status = DocumentIngestStatus.SkippedUnchanged, Message = "Source unchanged, skipping" });
                        progress?.Report(new IngestProgress("Chunking", absoluteFileIndex + 1, files.Count, $"Skipped unchanged: {Path.GetFileName(file)}", batchStepBase, overallTotal, batchLabel));
                        continue;
                    }
                    else if (options.DuplicatePolicy == IngestDuplicatePolicy.ReportOnly)
                    {
                        report.Documents.Add(new DocumentIngestReport { Path = document.SourcePath, Status = DocumentIngestStatus.ReportOnly, Message = "Would replace (report-only)" });
                    }
                    else
                        report.Documents.Add(new DocumentIngestReport { Path = document.SourcePath, Status = DocumentIngestStatus.Replaced, Message = "Will replace existing source" });
                }
                else
                {
                    // new or changed
                    if (string.IsNullOrWhiteSpace(existingHash))
                        report.Documents.Add(new DocumentIngestReport { Path = document.SourcePath, Status = DocumentIngestStatus.Added, Message = "New source" });
                    else
                        report.Documents.Add(new DocumentIngestReport { Path = document.SourcePath, Status = DocumentIngestStatus.Replaced, Message = "Changed source - will replace" });
                }

                if (new FileInfo(file).Length > 50 * 1024 * 1024)
                {
                    health.OversizedFileCount++;
                    health.Warnings.Add($"Large file: {document.SourcePath}");
                }

                if (options.DuplicatePolicy == IngestDuplicatePolicy.ReportOnly)
                    continue;

                var watched = FindWatchedSource(dataset, document.SourcePath);
                var existingForSource = existingChunks.FirstOrDefault(c => PathsEqual(c.SourcePath, document.SourcePath));
                var sourceId = string.IsNullOrWhiteSpace(existingForSource?.SourceId)
                    ? RagSourceIdentity.ForSource(dataset.Id, watched, document.SourcePath)
                    : existingForSource.SourceId;
                var previousRevisionId = existingForSource?.SourceRevisionId;
                var revisionId = existingForSource is not null
                    && string.Equals(existingForSource.SourceHash, document.SourceHash, StringComparison.Ordinal)
                    && !string.IsNullOrWhiteSpace(existingForSource.SourceRevisionId)
                    ? existingForSource.SourceRevisionId
                    : $"revision:{Guid.NewGuid():N}";
                sourceDescriptors[sourceId] = new RagSourceDescriptor(
                    sourceId, dataset.Id, watched?.WatchRootId,
                    RagSourceIdentity.RelativeLocator(watched, document.SourcePath), RagSourceKind.LocalFile,
                    watched?.LastConfirmedRootIdentity);
                sourceRevisions[revisionId] = new RagSourceRevision(
                    revisionId, sourceId, document.SourceHash,
                    $"local file {RagSourceIdentity.RelativeLocator(watched, document.SourcePath)}",
                    EmbeddingIdentity(dataset), RagSourceRevisionState.Staged, DateTime.UtcNow,
                    string.Equals(revisionId, previousRevisionId, StringComparison.Ordinal) ? null : previousRevisionId,
                    document.ModifiedUtc);
                changedSourcePaths.Add(document.SourcePath);

                var textChunks = _chunker.Chunk(document.Text, file, document.Title, dataset.Config);

                foreach (var tc in textChunks)
                {
                    if (string.IsNullOrWhiteSpace(tc.Content))
                        health.EmptyChunkCount++;

                    var chunk = CreateChunk(dataset.Id, document.SourceFile, document.SourcePath, document.SourceHash, document.ModifiedUtc, document.Title, tc);
                    chunk.SourceId = sourceId;
                    chunk.SourceRevisionId = revisionId;

                    if (!duplicateKeys.Add($"{chunk.SourcePath}\n{chunk.Content}"))
                        health.DuplicateChunkCount++;

                    if (tc.ParentContent is not null)
                    {
                        // Parent chunk (stored but not embedded for indexing)
                        var parentId = Guid.NewGuid().ToString();
                        var parent = CreateChunk(dataset.Id, document.SourceFile, document.SourcePath, document.SourceHash, document.ModifiedUtc, document.Title, tc, tc.ParentContent, parentId, null);
                        parent.SourceId = sourceId;
                        parent.SourceRevisionId = revisionId;
                        parent.IsParent = true;
                        budget.AddText(parent.Content);
                        batchParents.Add(parent);
                        chunk.ParentId = parentId;
                    }

                    budget.AddText(chunk.Content);
                    batchChunks.Add(chunk);
                }

                totalChunksSeen += textChunks.Count;
                progress?.Report(new IngestProgress("Chunking", absoluteFileIndex + 1, files.Count, $"{document.Title} -> {textChunks.Count} chunks", batchStepBase, overallTotal, batchLabel));
            }

            if (options.DryRun || batchChunks.Count == 0)
                continue;

            await EmbedChunksAsync(dataset, batchChunks, progress, ct, budget, batchStepBase + 1, overallTotal, batchLabel);
            newChunks.AddRange(batchParents);
            newChunks.AddRange(batchChunks);
        }

        AddHealthWarnings(health);
        var retained = existingChunks.Where(c => !changedSourcePaths.Contains(c.SourcePath)).ToList();
        foreach (var chunk in retained)
            budget.AddChunk(chunk);

        // ── 2. If dry-run/report-only, skip embedding and storage ─────────
        if (options.DryRun || options.DuplicatePolicy == IngestDuplicatePolicy.ReportOnly)
        {
            report.Health = health;
            progress?.Report(new IngestProgress("Done", totalChunksSeen, totalChunksSeen, $"Dry-run complete. {report.Summary()}"));
            return report;
        }

        progress?.Report(new IngestProgress("Storing", files.Count, files.Count,
            "Publishing complete dataset generation...", overallTotal - 1, overallTotal, "Atomic publication"));
        await PublishSnapshotAsync(dataset, retained.Concat(newChunks).ToList(), sourceDescriptors, sourceRevisions, progress, overallTotal, ct);
        var indexedChunkCount = retained.Concat(newChunks).Count(c => !c.IsParent);

        progress?.Report(new IngestProgress("Done", indexedChunkCount, indexedChunkCount,
            $"{totalChunksSeen} chunks processed from {files.Count} files. Health: {BuildHealthSummary(health)}", overallTotal, overallTotal, "Complete"));

        report.Health = health;
        return report;
    }

    /// <summary>
    /// Re-embeds every stored chunk of a dataset with its current
    /// <see cref="RagDatasetConfig.EmbeddingModel"/> (caller sets that field
    /// to the new model before calling), rebuilds BM25 stats, and updates
    /// the dataset row (r10 01-rag-correctness.md 1.4). Works from stored
    /// chunk content only; the original source files are never touched.
    /// </summary>
    public async Task<int> ReindexDatasetAsync(
        RagDataset dataset,
        IProgress<IngestProgress>? progress = null,
        CancellationToken ct = default)
    {
        var chunks = await _store.GetStoredChunksAsync(dataset.Id, includeEmbeddings: false, ct);
        if (chunks.Count == 0)
        {
            progress?.Report(new IngestProgress("Done", 0, 0, "Nothing to reindex."));
            return 0;
        }

        progress?.Report(new IngestProgress("Embedding", 0, chunks.Count, $"Reindexing {chunks.Count} chunk(s)..."));

        var budget = new RagIngestBudget(_limits.MaxStagingBytes);
        foreach (var chunk in chunks)
            budget.AddText(chunk.Content);
        var workingChunks = chunks.Select(CloneChunkForWorking).ToList();
        var embeddedChunks = workingChunks.Where(c => !c.IsParent).ToList();
        dataset.Config.EmbeddingDimensions = 0;
        await EmbedChunksAsync(dataset, embeddedChunks, progress, ct, budget: budget);
        progress?.Report(new IngestProgress("Indexing", 0, 1, "Building BM25 stats..."));
        ct.ThrowIfCancellationRequested();
        await PublishSnapshotAsync(dataset, workingChunks,
            new Dictionary<string, RagSourceDescriptor>(),
            new Dictionary<string, RagSourceRevision>(), progress, 1, ct);

        progress?.Report(new IngestProgress("Done", embeddedChunks.Count, embeddedChunks.Count, $"Reindex complete: {embeddedChunks.Count} chunk(s)."));
        return embeddedChunks.Count;
    }

    public async Task<IngestReport> IngestWebAsync(
        RagDataset dataset,
        IProgress<IngestProgress>? progress = null,
        CancellationToken ct = default,
        IngestOptions? options = null)
    {
        options ??= new IngestOptions();
        ValidateIngestConfig(dataset.Config);
        if (!dataset.Config.EnableWebLoader)
            throw new InvalidOperationException("Web loader is disabled for this dataset.");
        if (dataset.Config.ExtractionMode is not RagExtractionMode.WebUrl)
            throw new InvalidOperationException("Web ingest requires WebUrl extraction mode.");

        var urls = ParseWebUrls(dataset.Config);
        if (urls.Count == 0)
            throw new InvalidOperationException("Add at least one http:// or https:// URL before running web ingest.");

        progress?.Report(new IngestProgress("Fetching", 0, urls.Count, $"Fetching {urls.Count} web page(s)"));
        var documents = new List<WebDocument>();
        for (var i = 0; i < urls.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var doc = await FetchWebDocumentAsync(urls[i], ct);
            documents.Add(doc);
            progress?.Report(new IngestProgress("Fetching", i + 1, urls.Count, doc.Title));
        }

        var allChunks = new List<RagChunk>();
        var parentChunks = new List<RagChunk>();
        var sourcePaths = new HashSet<string>(PathComparer);
        var health = new RagIngestHealth { FileCount = documents.Count };
        var budget = new RagIngestBudget(_limits.MaxStagingBytes);
        AddChunkSizeGuardWarning(health, dataset.Config);
        progress?.Report(new IngestProgress("Chunking", 0, documents.Count, $"Chunking {documents.Count} web page(s)"));

        for (var i = 0; i < documents.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var doc = documents[i];
            var sourceHash = ComputeHash(doc.Content);
            var textChunks = _chunker.Chunk(doc.Content, doc.Url.ToString(), doc.Title, dataset.Config);
            sourcePaths.Add(doc.Url.ToString());

            foreach (var tc in textChunks)
            {
                if (string.IsNullOrWhiteSpace(tc.Content))
                    health.EmptyChunkCount++;

                var chunk = CreateChunk(dataset.Id, doc.Url.Host, doc.Url.ToString(), sourceHash, DateTime.UtcNow, doc.Title, tc);

                if (tc.ParentContent is not null)
                {
                    var parentId = Guid.NewGuid().ToString();
                    var parent = CreateChunk(dataset.Id, doc.Url.Host, doc.Url.ToString(), sourceHash, DateTime.UtcNow, doc.Title, tc, tc.ParentContent, parentId, null);
                    parent.IsParent = true;
                    budget.AddText(parent.Content);
                    parentChunks.Add(parent);
                    chunk.ParentId = parentId;
                }

                budget.AddText(chunk.Content);
                allChunks.Add(chunk);
            }

            progress?.Report(new IngestProgress("Chunking", i + 1, documents.Count, $"{doc.Title} -> {textChunks.Count} chunks"));
        }

        health.DuplicateChunkCount = allChunks
            .GroupBy(c => $"{c.SourcePath}\n{c.Content}", StringComparer.Ordinal)
            .Sum(g => Math.Max(0, g.Count() - 1));
        if (health.DuplicateChunkCount > 0)
            health.Warnings.Add($"{health.DuplicateChunkCount} duplicate chunks detected.");
        if (health.EmptyChunkCount > 0)
            health.Warnings.Add($"{health.EmptyChunkCount} empty chunks detected.");

        if (options.DryRun)
        {
            var existing = await _store.GetStoredChunksAsync(dataset.Id, includeEmbeddings: true, ct);
            foreach (var chunk in existing.Where(c => !sourcePaths.Contains(c.SourcePath)))
                budget.AddChunk(chunk);
            var report = new IngestReport();
            report.Health = health;
            progress?.Report(new IngestProgress("Done", allChunks.Count, allChunks.Count, $"Dry-run complete. {report.Summary()}"));
            return report;
        }

        await EmbedAndStoreAsync(dataset, allChunks, parentChunks, sourcePaths, budget, progress, ct);
        progress?.Report(new IngestProgress("Done", allChunks.Count, allChunks.Count,
            $"{allChunks.Count} chunks indexed from {documents.Count} web page(s)."));

        var finalReport = new IngestReport { Health = health };
        return finalReport;
    }

    /// <summary>
    /// r10 02-rag-quality.md 2.1: the metadata header used to be prepended
    /// inside the same token budget as the content with no cap of its own,
    /// so a long source path could crowd out most of a chunk. The header is
    /// capped at <see cref="MaxHeaderTokens"/>; if it doesn't fit, the path
    /// (the most variable, least front-loaded-informative line) is
    /// truncated from the head, keeping the distinctive tail. Content is
    /// never truncated here.
    /// </summary>
    private static string BuildEmbeddingText(RagChunk chunk, RagDatasetConfig cfg)
    {
        var header = ComposeEmbeddingHeader(chunk, cfg, chunk.SourcePath);
        if (header.Length > 0 && ParagraphChunker.EstimateTokens(header) > MaxHeaderTokens && !string.IsNullOrWhiteSpace(chunk.SourcePath))
        {
            var withoutPathTokens = ParagraphChunker.EstimateTokens(ComposeEmbeddingHeader(chunk, cfg, string.Empty));
            var pathBudgetChars = Math.Max(16, (MaxHeaderTokens - withoutPathTokens) * 4);
            var truncatedPath = chunk.SourcePath.Length > pathBudgetChars
                ? chunk.SourcePath[^pathBudgetChars..]
                : chunk.SourcePath;
            header = ComposeEmbeddingHeader(chunk, cfg, truncatedPath);
        }

        return header.Length == 0 ? chunk.Content : header + "\n\n" + chunk.Content;
    }

    private static string ComposeEmbeddingHeader(RagChunk chunk, RagDatasetConfig cfg, string sourcePath)
    {
        var builder = new StringBuilder();

        if (cfg.PrependTitleToEmbedding && !string.IsNullOrWhiteSpace(chunk.SourceTitle))
            builder.AppendLine($"Title: {chunk.SourceTitle}");

        if (!string.IsNullOrWhiteSpace(sourcePath))
            builder.AppendLine($"Source: {sourcePath}");

        if (chunk.ChunkKind != RagChunkKind.PlainText)
            builder.AppendLine($"Chunk kind: {chunk.ChunkKind}");

        if (!string.IsNullOrWhiteSpace(chunk.HeadingPath))
            builder.AppendLine($"Heading: {chunk.HeadingPath}");

        if (!string.IsNullOrWhiteSpace(chunk.CodeSymbolInfo))
            builder.AppendLine($"Symbol: {chunk.CodeSymbolInfo}");

        if (chunk.PageNumber.HasValue)
            builder.AppendLine($"Page: {chunk.PageNumber}");

        if (!string.IsNullOrWhiteSpace(chunk.EventType))
            builder.AppendLine($"Event: {chunk.EventType}");

        if (!string.IsNullOrWhiteSpace(chunk.SourceUrl))
            builder.AppendLine($"Url: {chunk.SourceUrl}");

        return builder.ToString().TrimEnd('\r', '\n');
    }

    private static void AddHealthWarnings(RagIngestHealth health)
    {
        if (health.DuplicateChunkCount > 0)
            health.Warnings.Add($"{health.DuplicateChunkCount} duplicate chunks detected.");
        if (health.EmptyChunkCount > 0)
            health.Warnings.Add($"{health.EmptyChunkCount} empty chunks detected.");
    }

    /// <summary>r10 02-rag-quality.md 2.1: an oversized custom chunk config should be visible, not silently truncated.</summary>
    private static void AddChunkSizeGuardWarning(RagIngestHealth health, RagDatasetConfig cfg)
    {
        var maxChunkCharsForClamp = MaxEmbeddingInputTokens * 4;
        if (cfg.TargetChunkChars > maxChunkCharsForClamp)
            health.Warnings.Add(
                $"Chunk size ({cfg.TargetChunkChars} chars) exceeds the embedding input clamp " +
                $"({MaxEmbeddingInputTokens} tokens, ~{maxChunkCharsForClamp} chars); the end of oversized chunks may not be embedded.");
    }

    private static RagChunk CreateChunk(
        string datasetId,
        string sourceFile,
        string sourcePath,
        string sourceHash,
        DateTime modifiedUtc,
        string sourceTitle,
        TextChunk textChunk,
        string? contentOverride = null,
        string? chunkId = null,
        string? parentId = null)
    {
        return new RagChunk
        {
            Id = chunkId ?? Guid.NewGuid().ToString(),
            DatasetId = datasetId,
            SourceFile = sourceFile,
            SourcePath = sourcePath,
            SourceHash = sourceHash,
            SourceModifiedUtc = modifiedUtc,
            SourceTitle = sourceTitle,
            Content = contentOverride ?? textChunk.Content,
            ChunkIndex = textChunk.Index,
            ChunkTotal = textChunk.Total,
            ParentId = parentId,
            TokenCount = ParagraphChunker.EstimateTokens(contentOverride ?? textChunk.Content),
            ChunkKind = textChunk.ChunkKind,
            HeadingPath = textChunk.HeadingPath,
            CodeSymbolInfo = textChunk.CodeSymbolInfo,
            PageNumber = textChunk.PageNumber,
            EventType = textChunk.EventType,
            SourceUrl = textChunk.SourceUrl
        };
    }

    private static void ValidateIngestConfig(RagDatasetConfig config)
    {
        var template = config.PromptTemplate ?? string.Empty;
        if (!template.Contains("{context}", StringComparison.OrdinalIgnoreCase)
            || !template.Contains("{question}", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("RAG prompt template must include both {context} and {question}.");
        }

        if (template.Split("{context}", StringSplitOptions.None).Length > 2)
            throw new InvalidOperationException("RAG prompt template includes {context} more than once.");
    }

    public static IReadOnlyList<Uri> ParseWebUrls(RagDatasetConfig config)
    {
        if (!config.EnableWebLoader)
            return [];

        var max = Math.Clamp(config.WebMaxPages <= 0 ? 5 : config.WebMaxPages, 1, 20);
        var urls = new List<Uri>();
        foreach (var line in (config.WebUrlList ?? string.Empty)
            .Split(['\r', '\n', ',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!Uri.TryCreate(line, UriKind.Absolute, out var uri))
                throw new InvalidOperationException($"Invalid web URL: {line}");
            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Unsupported web URL scheme: {uri.Scheme}");
            if (!urls.Any(u => Uri.Compare(u, uri, UriComponents.AbsoluteUri, UriFormat.SafeUnescaped, StringComparison.OrdinalIgnoreCase) == 0))
                urls.Add(uri);
            if (urls.Count >= max)
                break;
        }

        return urls;
    }
}
