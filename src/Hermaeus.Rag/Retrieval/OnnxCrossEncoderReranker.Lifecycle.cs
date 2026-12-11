using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Hermaeus.Rag.Models;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.ML.Tokenizers;
using System.Diagnostics;
using System.Security.Cryptography;

namespace Hermaeus.Rag.Retrieval;

public sealed partial class OnnxCrossEncoderReranker
{
    public static async Task<bool> VerifyFileSha256Async(string path, string expectedSha256, CancellationToken ct = default)
    {
        if (!File.Exists(path))
            return false;

        await using var stream = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        var actual = Convert.ToHexString(hash).ToLowerInvariant();
        return string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase);
    }

    public static string ResolveModelDirectory(AppSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.Rag.RerankerModelPath))
            return Path.GetFullPath(settings.Rag.RerankerModelPath);

        var configured = settings.DataManagement.LocalAiAssetsRoot?.Trim();
        var root = string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Hermaeus")
            : Path.GetFullPath(configured);
        var models = ResolveModelsDirectory(root);
        return Path.Combine(models, "rerank", "ms-marco-MiniLM-L6-v2");
    }

    private static string ResolveModelsDirectory(string root)
    {
        var candidates = new[]
        {
            Path.Combine(root, "Models"),
            Path.Combine(root, "models"),
            Path.Combine(root, "gguf")
        };

        var withGguf = candidates
            .Where(Directory.Exists)
            .Select(path => new { Path = path, Count = CountGgufFiles(path) })
            .Where(x => x.Count > 0)
            .OrderByDescending(x => x.Count)
            .ThenBy(x => string.Equals(Path.GetFileName(x.Path), "Models", StringComparison.Ordinal) ? 0 : 1)
            .FirstOrDefault();

        return withGguf?.Path
            ?? candidates.FirstOrDefault(Directory.Exists)
            ?? Path.Combine(root, "Models");
    }

    private static int CountGgufFiles(string path)
    {
        try
        {
            return Directory.EnumerateFiles(path, "*.gguf", SearchOption.AllDirectories).Count();
        }
        catch
        {
            return 0;
        }
    }

    private static float Sigmoid(float value)
    {
        if (value >= 0)
        {
            var z = MathF.Exp(-value);
            return 1f / (1f + z);
        }

        var neg = MathF.Exp(value);
        return neg / (1f + neg);
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            _disposed = true;
            ReleaseLoadedSession();
        }
        finally { _gate.Release(); }
        // Queued callers must still acquire the gate and observe disposal.
        // HttpClient is static and shared; do not dispose.
    }

    private void ReleaseLoadedSession()
    {
        _session?.Dispose();
        _session = null;
        _tokenizer = null;
        _loadedAssetKey = null;
        _resourceCoordinator?.ReleaseAllocation("inprocess-rag.reranker");
    }

    private sealed record EncodedPair(long[] InputIds, long[] AttentionMask, long[] TokenTypeIds);
}
