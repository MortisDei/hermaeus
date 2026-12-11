using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Hermaeus.Rag.Embeddings;
using Hermaeus.Rag.Storage;
using Hermaeus.Rag.Retrieval;
using Hermaeus.Voice;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Hermaeus.Services;

public sealed partial class DoctorService
{
    internal static async Task<LlamaReleaseLookup> FetchLatestLlamaReleaseAsync(LlamaServerSetupService setup, CancellationToken ct)
    {
        try
        {
            var release = await setup.GetLatestDownloadInfoAsync(ct);
            return new(new LlamaLatestRelease(
                release.TagName,
                TryParseLlamaBuild(release.TagName),
                release.PublishedAt ?? DateTimeOffset.MinValue,
                DateTimeOffset.UtcNow,
                false), string.Empty);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new(null, ex.Message);
        }
    }

    public static int? TryParseLlamaBuild(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        // GitHub release tags and older builds print "bNNNN" (e.g. "b4523").
        var match = Regex.Match(value, @"(?:^|[^a-zA-Z0-9])b(?<build>\d{3,6})(?:[^a-zA-Z0-9]|$)", RegexOptions.IgnoreCase);
        if (match.Success && int.TryParse(match.Groups["build"].Value, out var build))
            return build;

        // Current llama-server output uses both "build: 5750" and
        // "(build 10509, commit ...)" forms. The latter is what b10509 emits.
        match = Regex.Match(value, @"(?:version|build)\s*[:=]?\s*(?<build>\d{3,6})", RegexOptions.IgnoreCase);
        return match.Success && int.TryParse(match.Groups["build"].Value, out build) ? build : null;
    }

    private LlamaTuneProfile? FindTuneProfile(string modelPath)
    {
        if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath))
            return null;

        var normalized = Path.GetFullPath(modelPath);
        var file = new FileInfo(normalized);
        return _settings.Settings.LlamaTuneProfiles.FirstOrDefault(profile =>
            ModelPathSafety.AreSameLocalPath(profile.ModelPath, normalized)
            && profile.ModelSizeBytes == file.Length
            && profile.ModelModifiedAtUtc == file.LastWriteTimeUtc);
    }

    internal sealed record LlamaCommandResult(bool Started, int? ExitCode, string Stdout, string Stderr, string Error, long ElapsedMilliseconds)
    {
        public string Output => string.Join(Environment.NewLine,
            new[] { Stdout, Stderr }.Where(value => !string.IsNullOrWhiteSpace(value))).Trim();
        public bool Success => Started && ExitCode == 0;
    }

    private sealed record LlamaVersionInfo(
        string Label,
        int? BuildNumber,
        string Raw,
        bool Started,
        int? ExitCode,
        string Stdout,
        string Stderr,
        string Error,
        LlamaProbeFailureKind FailureKind,
        long ElapsedMilliseconds);
    internal sealed record LlamaReleaseLookup(LlamaLatestRelease? Release, string Error);
    internal sealed record LlamaLatestRelease(
        string TagName,
        int? BuildNumber,
        DateTimeOffset PublishedAt,
        DateTimeOffset MetadataObservedAt,
        bool FromSharedCache);
}
