using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;

namespace Hermaeus.Services;

public static class HuggingFaceArtworkCache
{
    private const int MaximumEntries = 64;
    private const long MaximumBytes = 16 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly SemaphoreSlim Gate = new(1, 1);

    internal sealed record Metadata(
        string LookupKey,
        string CacheKey,
        string RepoId,
        string RevisionSha,
        string? RepositoryPath,
        HfArtworkSourceKind SourceKind,
        string MimeType,
        long ByteCount,
        int Width,
        int Height,
        string ContentHash,
        string FileName,
        string? ETag,
        DateTimeOffset FetchedAtUtc,
        DateTimeOffset LastAccessedUtc);

    public static string ResolveRoot(string dataRoot) =>
        Path.Combine(Path.GetFullPath(dataRoot), "cache", "huggingface-artwork");

    internal static async Task<HfArtworkResult?> TryGetAsync(
        HfArtworkDescriptor descriptor,
        string cacheRoot,
        CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            var metadata = await ReadMetadataAsync(descriptor, cacheRoot, ct);
            if (metadata is null)
                return null;
            var path = SafeChildPath(cacheRoot, metadata.FileName);
            if (path is null || !File.Exists(path) || new FileInfo(path).Length != metadata.ByteCount
                || IsReparsePoint(path))
                return null;

            var bytes = await File.ReadAllBytesAsync(path, ct);
            if (bytes.Length != metadata.ByteCount
                || !string.Equals(Convert.ToHexStringLower(SHA256.HashData(bytes)), metadata.ContentHash, StringComparison.OrdinalIgnoreCase)
                || !ArtworkImagePreflight.TryRead(bytes, metadata.MimeType, out var image, out _)
                || image.Width != metadata.Width || image.Height != metadata.Height)
                return null;

            var touched = metadata with { LastAccessedUtc = DateTimeOffset.UtcNow };
            try { await WriteMetadataAsync(cacheRoot, touched, ct); }
            catch (IOException) { }
            return new HfArtworkResult(HfArtworkState.Available, descriptor with { CacheKey = metadata.CacheKey }, path, metadata.MimeType,
                metadata.ByteCount, metadata.Width, metadata.Height, metadata.ContentHash, string.Empty,
                HuggingFaceArtworkService.HostFor(metadata.SourceKind), metadata.SourceKind);
        }
        finally
        {
            Gate.Release();
        }
    }

    internal static async Task<HfArtworkResult> StoreAsync(
        HfArtworkDescriptor descriptor,
        string cacheRoot,
        string mime,
        byte[] bytes,
        int width,
        int height,
        string contentHash,
        string? etag,
        CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            EnsureRoot(cacheRoot);
            var extension = mime switch
            {
                "image/png" => ".png",
                "image/jpeg" => ".jpg",
                _ => ".webp"
            };
            var cacheKey = $"{descriptor.CacheKey}-{contentHash}";
            // Keep lookup metadata repository/revision/source specific, but share
            // verified bytes when different records resolve to the same image.
            var fileName = $"{contentHash}{extension}";
            var filePath = SafeChildPath(cacheRoot, fileName)
                ?? throw new IOException("Artwork cache path was unsafe.");
            var metadata = new Metadata(
                descriptor.CacheKey, cacheKey, descriptor.RepoId, descriptor.RevisionSha, descriptor.RepositoryPath,
                descriptor.SourceKind, mime, bytes.LongLength, width, height, contentHash, fileName, etag,
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

            var tempFile = Path.Combine(cacheRoot, $".{Guid.NewGuid():N}.tmp");
            try
            {
                await File.WriteAllBytesAsync(tempFile, bytes, ct);
                File.Move(tempFile, filePath, overwrite: true);
                await WriteMetadataAsync(cacheRoot, metadata, ct);
            }
            finally
            {
                if (File.Exists(tempFile))
                {
                    try { File.Delete(tempFile); } catch { }
                }
            }

            await EvictAsync(cacheRoot, ct);
            return new HfArtworkResult(HfArtworkState.Available, descriptor with { CacheKey = cacheKey }, filePath, mime,
                bytes.LongLength, width, height, contentHash, string.Empty,
                HuggingFaceArtworkService.HostFor(descriptor.SourceKind), descriptor.SourceKind);
        }
        finally
        {
            Gate.Release();
        }
    }

    internal static async Task<HfArtworkResult?> FindVerifiedAsync(
        string repoId,
        string revisionSha,
        string cacheRoot,
        CancellationToken ct)
    {
        if (!HuggingFaceArtworkService.IsRepoId(repoId) || !HuggingFaceArtworkService.IsImmutableRevision(revisionSha))
            return null;

        await Gate.WaitAsync(ct);
        try
        {
            if (!Directory.Exists(cacheRoot) || IsReparsePoint(cacheRoot))
                return null;
            foreach (var metadataPath in Directory.EnumerateFiles(cacheRoot, "*.json", SearchOption.TopDirectoryOnly))
            {
                ct.ThrowIfCancellationRequested();
                Metadata? metadata;
                try { metadata = JsonSerializer.Deserialize<Metadata>(await File.ReadAllTextAsync(metadataPath, ct), JsonOptions); }
                catch { continue; }
                if (metadata is null || !string.Equals(metadata.RepoId, repoId, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(metadata.RevisionSha, revisionSha, StringComparison.OrdinalIgnoreCase)
                    || !HuggingFaceArtworkService.IsImmutableRevision(metadata.RevisionSha)
                    || !IsValidMetadata(metadata))
                    continue;
                var path = SafeChildPath(cacheRoot, metadata.FileName);
                if (path is null || !File.Exists(path) || IsReparsePoint(path)
                    || new FileInfo(path).Length != metadata.ByteCount)
                    continue;
                var bytes = await File.ReadAllBytesAsync(path, ct);
                if (bytes.LongLength != metadata.ByteCount
                    || !string.Equals(Convert.ToHexStringLower(SHA256.HashData(bytes)), metadata.ContentHash, StringComparison.OrdinalIgnoreCase)
                    || !ArtworkImagePreflight.TryRead(bytes, metadata.MimeType, out var image, out _)
                    || image.Width != metadata.Width || image.Height != metadata.Height)
                    continue;
                var touched = metadata with { LastAccessedUtc = DateTimeOffset.UtcNow };
                try { await WriteMetadataAsync(cacheRoot, touched, ct); }
                catch (IOException) { }
                return new HfArtworkResult(HfArtworkState.Available, null, path, metadata.MimeType,
                    metadata.ByteCount, metadata.Width, metadata.Height, metadata.ContentHash, string.Empty,
                    HuggingFaceArtworkService.HostFor(metadata.SourceKind), metadata.SourceKind);
            }
            return null;
        }
        finally
        {
            Gate.Release();
        }
    }

    public static async Task<HfArtworkCacheInfo> GetInfoAsync(string cacheRoot, CancellationToken ct = default)
    {
        await Gate.WaitAsync(ct);
        try { return await GetInfoUnlockedAsync(cacheRoot, ct); }
        finally { Gate.Release(); }
    }

    public static async Task<HfArtworkCacheInfo> ClearAsync(string cacheRoot, CancellationToken ct = default)
    {
        await Gate.WaitAsync(ct);
        try
        {
            if (!Directory.Exists(cacheRoot))
                return new HfArtworkCacheInfo(0, 0);
            if (IsReparsePoint(cacheRoot))
                throw new IOException("Artwork cache directory is a reparse point.");
            foreach (var file in Directory.EnumerateFiles(cacheRoot, "*", SearchOption.TopDirectoryOnly))
            {
                ct.ThrowIfCancellationRequested();
                if (IsReparsePoint(file))
                    throw new IOException("Artwork cache contains a reparse point.");
                File.Delete(file);
            }
            return new HfArtworkCacheInfo(0, 0);
        }
        finally { Gate.Release(); }
    }

    private static async Task EvictAsync(string cacheRoot, CancellationToken ct)
    {
        var rows = new List<(Metadata Metadata, string MetadataPath, string ImagePath)>();
        foreach (var metadataPath in Directory.EnumerateFiles(cacheRoot, "*.json", SearchOption.TopDirectoryOnly))
        {
            try
            {
                var metadata = JsonSerializer.Deserialize<Metadata>(await File.ReadAllTextAsync(metadataPath, ct), JsonOptions);
                var imagePath = metadata is null ? null : SafeChildPath(cacheRoot, metadata.FileName);
                if (metadata is not null && IsValidMetadata(metadata)
                    && imagePath is not null && File.Exists(imagePath) && !IsReparsePoint(imagePath))
                    rows.Add((metadata, metadataPath, imagePath));
            }
            catch { }
        }

        var imageLengths = rows
            .Select(row => row.ImagePath)
            .Distinct(StringComparer.Ordinal)
            .ToDictionary(path => path, path => new FileInfo(path).Length, StringComparer.Ordinal);
        var metadataLengths = rows.ToDictionary(
            row => row.MetadataPath,
            row => new FileInfo(row.MetadataPath).Length,
            StringComparer.Ordinal);
        long bytes = imageLengths.Values.Sum() + metadataLengths.Values.Sum();
        var owned = rows
            .SelectMany(row => new[] { row.ImagePath, row.MetadataPath })
            .ToHashSet(StringComparer.Ordinal);
        var remainingEntries = rows.Count;
        foreach (var orphan in Directory.EnumerateFiles(cacheRoot, "*", SearchOption.TopDirectoryOnly)
                     .Where(path => !owned.Contains(path)))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                bytes -= new FileInfo(orphan).Length;
                File.Delete(orphan);
            }
            catch { }
        }
        foreach (var row in rows.OrderBy(row => row.Metadata.LastAccessedUtc).ToList())
        {
            if (remainingEntries <= MaximumEntries && bytes <= MaximumBytes)
                break;
            if (metadataLengths.TryGetValue(row.MetadataPath, out var metadataLength))
            {
                try
                {
                    File.Delete(row.MetadataPath);
                    bytes -= metadataLength;
                }
                catch { }
            }
            rows.Remove(row);
            if (!rows.Any(other => string.Equals(other.ImagePath, row.ImagePath, StringComparison.Ordinal)))
            {
                if (imageLengths.TryGetValue(row.ImagePath, out var imageLength))
                {
                    try
                    {
                        File.Delete(row.ImagePath);
                        bytes -= imageLength;
                    }
                    catch { }
                }
            }
            remainingEntries--;
        }
    }

    private static async Task<HfArtworkCacheInfo> GetInfoUnlockedAsync(string cacheRoot, CancellationToken ct)
    {
        if (!Directory.Exists(cacheRoot) || IsReparsePoint(cacheRoot))
            return new HfArtworkCacheInfo(0, 0);
        long bytes = 0;
        var count = 0;
        foreach (var file in Directory.EnumerateFiles(cacheRoot, "*", SearchOption.TopDirectoryOnly))
        {
            ct.ThrowIfCancellationRequested();
            if (IsReparsePoint(file))
                continue;
            bytes += new FileInfo(file).Length;
            if (file.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                count++;
        }
        return new HfArtworkCacheInfo(bytes, count);
    }

    private static async Task<Metadata?> ReadMetadataAsync(HfArtworkDescriptor descriptor, string cacheRoot, CancellationToken ct)
    {
        if (!Directory.Exists(cacheRoot) || IsReparsePoint(cacheRoot))
            return null;
        var path = SafeChildPath(cacheRoot, descriptor.CacheKey + ".json");
        if (path is null || !File.Exists(path) || IsReparsePoint(path))
            return null;
        var metadata = JsonSerializer.Deserialize<Metadata>(await File.ReadAllTextAsync(path, ct), JsonOptions);
        return metadata is not null
            && string.Equals(metadata.LookupKey, descriptor.CacheKey, StringComparison.Ordinal)
            && string.Equals(metadata.RepoId, descriptor.RepoId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(metadata.RevisionSha, descriptor.RevisionSha, StringComparison.OrdinalIgnoreCase)
            && IsValidMetadata(metadata)
            ? metadata
            : null;
    }

    private static bool IsValidMetadata(Metadata metadata) =>
        IsSafeCacheKey(metadata.LookupKey)
        && IsSafeCacheKey(metadata.CacheKey)
        && metadata.CacheKey.StartsWith(metadata.LookupKey + "-", StringComparison.Ordinal)
        && metadata.ByteCount is > 0 and <= HuggingFaceArtworkService.MaxArtworkBytes
        && metadata.Width > 0
        && metadata.Height > 0
        && HuggingFaceArtworkService.IsSupportedMime(metadata.MimeType)
        && metadata.ContentHash is { Length: 64 } contentHash
        && contentHash.All(Uri.IsHexDigit)
        && string.Equals(metadata.FileName,
            metadata.ContentHash + ExtensionForMime(metadata.MimeType), StringComparison.OrdinalIgnoreCase);

    private static bool IsSafeCacheKey(string? value) =>
        value is { Length: > 0 } && value.All(character => Uri.IsHexDigit(character) || character == '-');

    private static string ExtensionForMime(string mime) => mime switch
    {
        "image/png" => ".png",
        "image/jpeg" => ".jpg",
        _ => ".webp"
    };

    private static async Task WriteMetadataAsync(string cacheRoot, Metadata metadata, CancellationToken ct)
    {
        EnsureRoot(cacheRoot);
        var path = SafeChildPath(cacheRoot, metadata.LookupKey + ".json")
            ?? throw new IOException("Artwork metadata path was unsafe.");
        var temp = Path.Combine(cacheRoot, $".{Guid.NewGuid():N}.json.tmp");
        try
        {
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(metadata, JsonOptions), ct);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                try { File.Delete(temp); } catch { }
            }
        }
    }

    private static void EnsureRoot(string cacheRoot)
    {
        var full = Path.GetFullPath(cacheRoot);
        if (Directory.Exists(full) && IsReparsePoint(full))
            throw new IOException("Artwork cache directory is a reparse point.");
        Directory.CreateDirectory(full);
    }

    private static string? SafeChildPath(string root, string child)
    {
        if (string.IsNullOrWhiteSpace(child) || child.Contains(Path.DirectorySeparatorChar)
            || child.Contains(Path.AltDirectorySeparatorChar) || child.Contains('\0'))
            return null;
        var fullRoot = Path.GetFullPath(root);
        var path = Path.GetFullPath(Path.Combine(fullRoot, child));
        return path.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            ? path
            : null;
    }

    private static bool IsReparsePoint(string path)
    {
        try { return File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint); }
        catch { return true; }
    }
}
