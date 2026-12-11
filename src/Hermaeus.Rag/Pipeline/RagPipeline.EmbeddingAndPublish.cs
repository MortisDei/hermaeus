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

public sealed partial class RagPipeline
{
    public static string ExtractTextFromHtml(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return string.Empty;
        var text = Regex.Replace(html, @"<script\b[^>]*>.*?</script>", " ", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        text = Regex.Replace(text, @"<style\b[^>]*>.*?</style>", " ", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        text = Regex.Replace(text, @"<[^>]+>", " ");
        text = WebUtility.HtmlDecode(text);
        return Regex.Replace(text, @"\s+", " ").Trim();
    }

    private async Task<WebDocument> FetchWebDocumentAsync(Uri url, CancellationToken ct)
    {
        using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        var mediaType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(mediaType)
            && !mediaType.Contains("html", StringComparison.OrdinalIgnoreCase)
            && !mediaType.Contains("text", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Unsupported content type for {url}: {mediaType}");
        }

        if (response.Content.Headers.ContentLength is > MaxWebPageBytes)
            throw new InvalidOperationException($"Web page is too large: {url}");

        await using var body = await response.Content.ReadAsStreamAsync(ct);
        using var bytes = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            // Headers may be absent or inaccurate. Read one extra byte to detect
            // overflow, without buffering the entire response or silently truncating.
            var remaining = MaxWebPageBytes - (int)bytes.Length;
            var read = await body.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining + 1)), ct);
            if (read == 0)
                break;
            if (read > remaining)
                throw new InvalidOperationException($"Web page is too large: {url}");
            bytes.Write(buffer, 0, read);
        }

        var raw = Encoding.UTF8.GetString(bytes.GetBuffer(), 0, (int)bytes.Length);
        var text = mediaType.Contains("html", StringComparison.OrdinalIgnoreCase)
            ? ExtractTextFromHtml(raw)
            : raw.Trim();
        if (text.Length > _limits.MaxExtractedCharacters)
            throw new InvalidOperationException($"Extracted web text exceeds the {_limits.MaxExtractedCharacters} character ingest limit: {url}");
        if (string.IsNullOrWhiteSpace(text))
            throw new InvalidOperationException($"No readable text found at {url}");

        var title = ExtractTitle(raw) ?? url.Host;
        return new WebDocument(url, title, text);
    }

    private static string? ExtractTitle(string html)
    {
        var match = Regex.Match(html, @"<title\b[^>]*>(.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        if (!match.Success) return null;
        var title = WebUtility.HtmlDecode(Regex.Replace(match.Groups[1].Value, @"\s+", " ").Trim());
        return string.IsNullOrWhiteSpace(title) ? null : title;
    }

    private async Task EmbedAndStoreAsync(
        RagDataset dataset,
        List<RagChunk> allChunks,
        List<RagChunk> parentChunks,
        HashSet<string> changedSourcePaths,
        RagIngestBudget budget,
        IProgress<IngestProgress>? progress,
        CancellationToken ct)
    {
        var existing = await _store.GetStoredChunksAsync(dataset.Id, includeEmbeddings: true, ct);
        AssignLineage(dataset, allChunks, existing, sourceKind: RagSourceKind.WebUrl);
        AssignLineage(dataset, parentChunks, existing, sourceKind: RagSourceKind.WebUrl);
        foreach (var chunk in existing.Where(c => !changedSourcePaths.Contains(c.SourcePath)))
            budget.AddChunk(chunk);
        await EmbedChunksAsync(dataset, allChunks, progress, ct, budget: budget);
        await PublishSnapshotAsync(
            dataset,
            existing.Where(c => !changedSourcePaths.Contains(c.SourcePath)).Concat(parentChunks).Concat(allChunks).ToList(),
            new Dictionary<string, RagSourceDescriptor>(),
            new Dictionary<string, RagSourceRevision>(), progress, 1, ct);
    }

    private async Task EmbedChunksAsync(
        RagDataset dataset,
        List<RagChunk> allChunks,
        IProgress<IngestProgress>? progress,
        CancellationToken ct,
        RagIngestBudget budget,
        int overallDone = 0,
        int overallTotal = 0,
        string overallDetail = "")
    {
        int total = allChunks.Count;
        var embeddingBatchTotal = (int)Math.Ceiling(total / (double)EmbedBatchSize);
        progress?.Report(new IngestProgress("Embedding", 0, total, $"Embedding {total} chunks...", overallDone, overallTotal, overallDetail));

        for (int i = 0; i < allChunks.Count; i += EmbedBatchSize)
        {
            ct.ThrowIfCancellationRequested();
            var batch = allChunks.Skip(i).Take(EmbedBatchSize).ToList();
            var embeddings = await EmbedBatchWithRetryAsync(batch, dataset.Config, ct);
            foreach (var vector in embeddings)
                budget.AddVector(vector);
            if (embeddings.Count > 0)
                dataset.Config.EmbeddingDimensions = embeddings[0].Length;

            for (int j = 0; j < batch.Count; j++)
                batch[j].Embedding = embeddings[j];

            var embeddingBatchNumber = i / EmbedBatchSize + 1;
            progress?.Report(new IngestProgress("Embedding", Math.Min(i + EmbedBatchSize, total), total,
                string.IsNullOrWhiteSpace(overallDetail)
                    ? $"Embedding batch {embeddingBatchNumber} of {embeddingBatchTotal}"
                    : $"{overallDetail}: embedding batch {embeddingBatchNumber} of {embeddingBatchTotal}",
                overallDone,
                overallTotal,
                overallDetail));
        }
    }

    private async Task PublishSnapshotAsync(
        RagDataset dataset,
        List<RagChunk> chunks,
        IReadOnlyDictionary<string, RagSourceDescriptor> suppliedSources,
        IReadOnlyDictionary<string, RagSourceRevision> suppliedRevisions,
        IProgress<IngestProgress>? progress,
        int overallTotal,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        RagIngestBudget.ValidateCandidate(chunks, _limits.MaxStagingBytes);
        NormalizeWatchedSources(dataset);
        var existing = await _store.GetStoredChunksAsync(dataset.Id, includeEmbeddings: true, ct);
        AssignLineage(dataset, chunks, existing, RagSourceKind.LocalFile);

        var sources = suppliedSources.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        var revisions = suppliedRevisions.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        foreach (var group in chunks.GroupBy(c => c.SourceId, StringComparer.Ordinal))
        {
            var sample = group.First();
            var watched = FindWatchedSource(dataset, sample.SourcePath);
            var isWeb = sample.SourcePath.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || sample.SourcePath.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
            sources[group.Key] = new RagSourceDescriptor(
                group.Key, dataset.Id, isWeb ? null : watched?.WatchRootId,
                isWeb ? sample.SourcePath : RagSourceIdentity.RelativeLocator(watched, sample.SourcePath),
                isWeb ? RagSourceKind.WebUrl : RagSourceKind.LocalFile,
                isWeb ? null : watched?.LastConfirmedRootIdentity);

            var revision = group.First().SourceRevisionId;
            if (!revisions.ContainsKey(revision))
            {
                var previous = existing.FirstOrDefault(c => c.SourceId == group.Key)?.SourceRevisionId;
                revisions[revision] = new RagSourceRevision(
                    revision, group.Key, sample.SourceHash, "Indexed source content",
                    EmbeddingIdentity(dataset), RagSourceRevisionState.Staged, DateTime.UtcNow,
                    string.Equals(previous, revision, StringComparison.Ordinal) ? null : previous,
                    sample.SourceModifiedUtc);
            }
        }

        var prepared = CloneForGeneration(chunks);
        var embedded = prepared.Where(c => !c.IsParent).ToList();
        var dimensions = embedded.Count == 0 ? 0 : embedded[0].Embedding.Length;
        dataset.Config.EmbeddingDimensions = dimensions;
        var stats = Bm25Scorer.BuildStats(embedded);
        await ValidateStagedLocalSourcesAsync(dataset, chunks, ct);
        progress?.Report(new IngestProgress("Indexing", 0, 1,
            "Building BM25 stats and publishing atomically...", overallTotal - 1, overallTotal, "Atomic publication"));
        await _store.PublishGenerationAsync(
            dataset, prepared, stats, [.. sources.Values], [.. revisions.Values],
            EmbeddingIdentity(dataset), dimensions, ct);
    }

    private void AssignLineage(
        RagDataset dataset,
        IReadOnlyList<RagChunk> chunks,
        IReadOnlyList<RagChunk> existing,
        RagSourceKind sourceKind)
    {
        foreach (var chunk in chunks)
        {
            var existingForSource = existing.FirstOrDefault(c => PathsEqual(c.SourcePath, chunk.SourcePath));
            var watched = sourceKind == RagSourceKind.LocalFile
                ? FindWatchedSource(dataset, chunk.SourcePath)
                : null;
            if (string.IsNullOrWhiteSpace(chunk.SourceId))
            {
                chunk.SourceId = existingForSource is not null && !string.IsNullOrWhiteSpace(existingForSource.SourceId)
                    ? existingForSource.SourceId
                    : RagSourceIdentity.ForSource(dataset.Id, watched, chunk.SourcePath);
            }

            if (string.IsNullOrWhiteSpace(chunk.SourceRevisionId))
            {
                chunk.SourceRevisionId = existingForSource is not null
                    && string.Equals(existingForSource.SourceHash, chunk.SourceHash, StringComparison.Ordinal)
                    && !string.IsNullOrWhiteSpace(existingForSource.SourceRevisionId)
                    ? existingForSource.SourceRevisionId
                    : $"revision:{Guid.NewGuid():N}";
            }
        }
    }

    private static List<RagChunk> CloneForGeneration(IReadOnlyList<RagChunk> chunks)
    {
        var ids = chunks.ToDictionary(c => c.Id, _ => Guid.NewGuid().ToString(), StringComparer.Ordinal);
        return chunks.Select(chunk => new RagChunk
        {
            Id = ids[chunk.Id],
            DatasetId = chunk.DatasetId,
            SourceFile = chunk.SourceFile,
            SourcePath = chunk.SourcePath,
            SourceHash = chunk.SourceHash,
            SourceId = chunk.SourceId,
            SourceRevisionId = chunk.SourceRevisionId,
            GenerationId = string.Empty,
            SourceModifiedUtc = chunk.SourceModifiedUtc,
            SourceTitle = chunk.SourceTitle,
            Content = chunk.Content,
            ChunkIndex = chunk.ChunkIndex,
            ChunkTotal = chunk.ChunkTotal,
            ParentId = chunk.ParentId is not null && ids.TryGetValue(chunk.ParentId, out var parentId) ? parentId : null,
            IsParent = chunk.IsParent,
            TokenCount = chunk.TokenCount,
            Embedding = [.. chunk.Embedding],
            CreatedAt = chunk.CreatedAt,
            ChunkKind = chunk.ChunkKind,
            HeadingPath = chunk.HeadingPath,
            CodeSymbolInfo = chunk.CodeSymbolInfo,
            PageNumber = chunk.PageNumber,
            EventType = chunk.EventType,
            SourceUrl = chunk.SourceUrl
        }).ToList();
    }

    private static RagChunk CloneChunkForWorking(RagChunk chunk) => new()
    {
        Id = chunk.Id,
        DatasetId = chunk.DatasetId,
        SourceFile = chunk.SourceFile,
        SourcePath = chunk.SourcePath,
        SourceHash = chunk.SourceHash,
        SourceId = chunk.SourceId,
        SourceRevisionId = chunk.SourceRevisionId,
        GenerationId = chunk.GenerationId,
        SourceModifiedUtc = chunk.SourceModifiedUtc,
        SourceTitle = chunk.SourceTitle,
        Content = chunk.Content,
        ChunkIndex = chunk.ChunkIndex,
        ChunkTotal = chunk.ChunkTotal,
        ParentId = chunk.ParentId,
        IsParent = chunk.IsParent,
        TokenCount = chunk.TokenCount,
        Embedding = [],
        CreatedAt = chunk.CreatedAt,
        ChunkKind = chunk.ChunkKind,
        HeadingPath = chunk.HeadingPath,
        CodeSymbolInfo = chunk.CodeSymbolInfo,
        PageNumber = chunk.PageNumber,
        EventType = chunk.EventType,
        SourceUrl = chunk.SourceUrl
    };

    private static RagWatchedSource? FindWatchedSource(RagDataset dataset, string sourcePath)
    {
        foreach (var watched in dataset.Config.WatchedSources)
        {
            if (!PathRootValidator.TryValidate(watched.Root, out var root, out _))
                continue;
            var relative = Path.GetRelativePath(root, sourcePath);
            if (!relative.StartsWith("..", StringComparison.Ordinal)
                && !Path.IsPathRooted(relative))
                return watched;
        }

        return null;
    }

    private static bool PathsEqual(string left, string right) =>
        PathComparer.Equals(left, right);

    private async Task ValidateStagedLocalSourcesAsync(
        RagDataset dataset, IReadOnlyList<RagChunk> chunks, CancellationToken ct)
    {
        var staged = chunks
            .Where(chunk => string.IsNullOrWhiteSpace(chunk.GenerationId)
                && !chunk.SourcePath.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                && !chunk.SourcePath.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            .GroupBy(chunk => chunk.SourcePath, PathComparer);

        foreach (var group in staged)
        {
            ct.ThrowIfCancellationRequested();
            var sourcePath = group.Key;
            var watched = FindWatchedSource(dataset, sourcePath);
            if (watched is not null)
            {
                if (!PathRootValidator.TryValidate(watched.Root, out var root, out var rootError))
                    throw new InvalidOperationException($"Cannot publish {sourcePath}: {rootError}");
                var currentIdentity = RagSourceIdentity.TryGetRootIdentity(root);
                if (currentIdentity is null || string.IsNullOrWhiteSpace(watched.LastConfirmedRootIdentity))
                    throw new InvalidOperationException($"Cannot publish {sourcePath}: watched root identity is Unknown.");
                if (!string.Equals(currentIdentity, watched.LastConfirmedRootIdentity, StringComparison.Ordinal))
                    throw new InvalidOperationException($"Cannot publish {sourcePath}: watched root identity changed.");
                if (!IsSafeFileUnderRoot(root, sourcePath))
                    throw new InvalidOperationException($"Cannot publish {sourcePath}: symbolic-link or reparse ancestor rejected.");
            }

            var document = await LoadLocalDocumentAsync(sourcePath, new RagIngestHealth(), ct)
                ?? throw new InvalidOperationException($"Cannot publish {sourcePath}: source is no longer readable.");
            if (group.Any(chunk => !string.Equals(chunk.SourceHash, document.SourceHash, StringComparison.Ordinal)))
                throw new InvalidOperationException($"Cannot publish {sourcePath}: source content changed during ingest.");
        }
    }

    private static bool IsSafeFileUnderRoot(string root, string file)
    {
        var fullFile = Path.GetFullPath(file);
        var relative = Path.GetRelativePath(root, fullFile);
        if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
            return false;

        var current = root;
        foreach (var segment in relative.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            try
            {
                if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                    return false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        return true;
    }

    private static string EmbeddingIdentity(RagDataset dataset) =>
        string.IsNullOrWhiteSpace(dataset.Config.EmbeddingModel) ? "Unknown" : dataset.Config.EmbeddingModel.Trim();

    private static void NormalizeWatchedSources(RagDataset dataset)
    {
        foreach (var watched in dataset.Config.WatchedSources)
        {
            if (string.IsNullOrWhiteSpace(watched.WatchRootId))
                watched.WatchRootId = RagSourceIdentity.ForWatchedRoot(dataset.Id, watched.Root);
            if (string.IsNullOrWhiteSpace(watched.LastConfirmedRootIdentity))
                watched.LastConfirmedRootIdentity = RagSourceIdentity.TryGetRootIdentity(watched.Root);
        }
    }

    private async Task<LocalDocument?> LoadLocalDocumentAsync(string file, RagIngestHealth health, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var sourcePath = Path.GetFullPath(file);
        var title = Path.GetFileNameWithoutExtension(file);
        var extension = Path.GetExtension(file);
        var text = await ReadLocalSourceTextAsync(file, ct);

        if (string.IsNullOrWhiteSpace(text))
        {
            if (extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase))
            {
                health.UnsupportedFileCount++;
                health.Warnings.Add($"No extractable PDF text: {sourcePath}");
            }
            else
            {
                health.EmptyChunkCount++;
                health.Warnings.Add($"No readable text: {sourcePath}");
            }
            return null;
        }

        return new LocalDocument(
            Path.GetFileName(file),
            sourcePath,
            title,
            text,
            ComputeHash(text),
            File.GetLastWriteTimeUtc(file));
    }

    private async Task<string> ReadLocalSourceTextAsync(string file, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Path.GetExtension(file).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
            return (await PdfTextExtractor.ExtractAsync(file, _limits, null, ct)).Text;
        using var source = File.OpenRead(file);
        return await ReadLocalTextAsync(source, Path.GetFullPath(file), _limits, ct);
    }

    internal async Task<string> ComputeLocalSourceHashAsync(string file, CancellationToken ct)
    {
        var text = await ReadLocalSourceTextAsync(file, ct);
        // Watched scans historically hash untrimmed text, while an empty/scanned
        // PDF has no source hash. Share input policy without changing that identity.
        return Path.GetExtension(file).Equals(".pdf", StringComparison.OrdinalIgnoreCase)
            && string.IsNullOrWhiteSpace(text) ? string.Empty : ComputeHash(text);
    }

    internal static async Task<string> ReadLocalTextAsync(
        Stream source, string label, RagIngestLimits limits, CancellationToken ct = default)
    {
        limits.Validate();
        using var bounded = new LimitedSourceStream(source, limits.MaxSourceBytes, label, ct, leaveOpen: true);
        using var reader = new StreamReader(bounded, Encoding.UTF8, detectEncodingFromByteOrderMarks: true,
            bufferSize: 4096, leaveOpen: true);
        var text = new StringBuilder();
        var buffer = new char[4096];
        while (true)
        {
            var remaining = limits.MaxExtractedCharacters - text.Length;
            var read = await reader.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, (long)remaining + 1)), ct);
            if (read == 0)
                return text.ToString();
            if (read > remaining)
                throw new InvalidOperationException($"Extracted text exceeds the {limits.MaxExtractedCharacters} character ingest limit: {label}");
            text.Append(buffer, 0, read);
        }
    }

    private async Task<List<float[]>> EmbedBatchWithRetryAsync(IReadOnlyList<RagChunk> batch, RagDatasetConfig cfg, CancellationToken ct)
    {
        Exception? lastError = null;
        foreach (var tokenLimit in EmbeddingInputRetryTokenLimits)
        {
            var texts = batch.Select(c => BuildEmbeddingInput(c, cfg, tokenLimit)).ToList();
            try
            {
                var embeddings = await _embed.EmbedBatchAsync(texts, ct);
                if (embeddings.Count != batch.Count)
                    throw new InvalidOperationException($"Embedding service returned {embeddings.Count} vectors for {batch.Count} requested chunks.");
                if (embeddings.Any(vector => vector.Length == 0 || vector.Any(value => !float.IsFinite(value))))
                    throw new InvalidOperationException("Embedding service returned an empty or non-finite vector.");
                var dimensions = embeddings.Select(vector => vector.Length).Distinct().ToList();
                if (dimensions.Count != 1)
                    throw new InvalidOperationException("Embedding service returned mixed vector dimensions in one batch.");
                if (cfg.EmbeddingDimensions > 0 && cfg.EmbeddingDimensions != dimensions[0])
                    throw new InvalidOperationException($"Embedding service returned dimension {dimensions[0]}, expected {cfg.EmbeddingDimensions}.");
                return embeddings;
            }
            catch (InvalidOperationException ex) when (LooksLikeOversizedEmbeddingInput(ex))
            {
                lastError = ex;
            }
        }

        throw lastError ?? new InvalidOperationException("Embedding failed for an unknown reason.");
    }

    private static bool LooksLikeOversizedEmbeddingInput(Exception ex)
    {
        var message = ex.Message;
        return message.Contains("too large", StringComparison.OrdinalIgnoreCase)
            || message.Contains("physical batch size", StringComparison.OrdinalIgnoreCase)
            || message.Contains("context size", StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildEmbeddingInput(RagChunk chunk, RagDatasetConfig cfg, int maxTokens = MaxEmbeddingInputTokens)
    {
        var text = BuildEmbeddingText(chunk, cfg);
        return ClampEmbeddingInput(text, maxTokens);
    }

    private static string ClampEmbeddingInput(string text, int maxTokens)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        if (ParagraphChunker.EstimateTokens(text) <= maxTokens)
            return text;

        var maxChars = Math.Max(128, maxTokens * 4);
        if (text.Length <= maxChars)
            return text;

        var trimmed = text[..maxChars];
        var boundary = trimmed.LastIndexOfAny(['.', '!', '?', '\n', ' ']);
        if (boundary > maxChars / 2)
            trimmed = trimmed[..boundary];

        return trimmed.Trim();
    }

    private sealed record WebDocument(Uri Url, string Title, string Content);

    private sealed record LocalDocument(
        string SourceFile,
        string SourcePath,
        string Title,
        string Text,
        string SourceHash,
        DateTime ModifiedUtc);

    private static string ComputeHash(string text)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    private static string BuildHealthSummary(RagIngestHealth health)
    {
        if (health.Warnings.Count == 0) return "ok";
        return string.Join("; ", health.Warnings.Take(3));
    }
}
