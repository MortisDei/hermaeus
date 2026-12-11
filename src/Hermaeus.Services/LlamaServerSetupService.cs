using System.Runtime.InteropServices;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using System.Text.Json.Serialization;
using Hermaeus.Core.Models;
using Hermaeus.Services.ProcessManagement;

namespace Hermaeus.Services;

/// <summary>
/// Manages llama-server binary installation and detection.
///
/// r11 1.1/1.2: the previously pinned asset names (llama-server-b4341-*)
/// named files that do not exist in any llama.cpp release; every release
/// ships zip (Windows) / tar.gz (Linux/macOS) archives named
/// llama-&lt;tag&gt;-bin-&lt;os&gt;[-cpu]-&lt;arch&gt;.&lt;ext&gt;, verified against the live
/// GitHub API for tag b10034 on 2026-07-16. Both the pinned path
/// (InstallAsync) and the latest-release path (InstallLatestAsync) now
/// download the real archive and extract it through ArchiveExtractor
/// (zip-slip guarded) instead of moving a raw archive into place as if it
/// were the executable.
/// </summary>
public sealed partial class LlamaServerSetupService
{
    private static readonly TimeSpan SharedReleaseMetadataTtl = TimeSpan.FromHours(1);
    private static readonly object SharedReleaseMetadataLock = new();
    private static (LlamaServerLatestDownload Download, DateTimeOffset CachedAt)? _lastSuccessfulRelease;

    internal static (LlamaServerLatestDownload Download, DateTimeOffset CachedAt)? LastSuccessfulRelease
    {
        get
        {
            lock (SharedReleaseMetadataLock)
            {
                var cached = _lastSuccessfulRelease;
                return cached is { } value && DateTimeOffset.UtcNow - value.CachedAt < SharedReleaseMetadataTtl
                    ? value
                    : null;
            }
        }
    }

    /// <summary>
    /// llama.cpp release tag this pinned install downloads. Verified against
    /// the live GitHub releases API on 2026-07-16: tag b10034, published
    /// 2026-07-15, assets confirmed for every platform below. The pinned path
    /// verifies source-controlled SHA256 values captured from GitHub's release
    /// asset digests before extracting or executing an archive.
    /// </summary>
    public const string PinnedTag = "b10034";

    // The project moved from ggerganov/ to the ggml-org/ organisation. GitHub
    // still redirects the old slug, so this kept working, but a redirect is not
    // a guarantee and the API path is the one that matters for release lookups.
    private const string ReleaseRepo = "ggml-org/llama.cpp";
    private const string ReleaseBaseUrl = $"https://github.com/{ReleaseRepo}/releases/download";
    private const string ReleaseApiBaseUrl = $"https://api.github.com/repos/{ReleaseRepo}/releases";

    private readonly ModelDownloadService _downloader;
    private readonly HttpClient _http;
    private readonly Func<LlamaPlatform, string> _pinnedSha256;

    public LlamaServerSetupService(ModelDownloadService? downloader = null, HttpClient? http = null)
        : this(downloader, http, null)
    {
    }

    internal LlamaServerSetupService(
        ModelDownloadService? downloader,
        HttpClient? http,
        Func<LlamaPlatform, string>? pinnedSha256)
    {
        _downloader = downloader ?? new ModelDownloadService();
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        _pinnedSha256 = pinnedSha256 ?? PinnedSha256For;
        // Set once at construction (r11 1.2): GetLatestDownloadInfoAsync used to
        // call ParseAdd on every invocation, appending a duplicate UA product
        // to the shared client's DefaultRequestHeaders on each call.
        if (!_http.DefaultRequestHeaders.UserAgent.Any())
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("Hermaeus-Doctor/1.0");
    }

    /// <summary>
    /// Detects if llama-server binary is already installed and accessible.
    /// </summary>
    public bool IsInstalled(string? installPath = null)
    {
        try
        {
            var exeName = GetExecutableName();
            var searchPaths = new List<string>();

            if (!string.IsNullOrWhiteSpace(installPath))
            {
                if (File.Exists(installPath))
                    searchPaths.Add(installPath);

                var found = ResolveInstalledExecutable(installPath);
                if (found is not null)
                    searchPaths.Add(found);
            }

            var pathResult = ExecutableResolver.FindOnPath(exeName);
            if (pathResult != null)
                searchPaths.Add(pathResult);

            searchPaths.Add(Path.Combine(AppContext.BaseDirectory, exeName));

            return searchPaths.Where(p => !string.IsNullOrWhiteSpace(p)).Any(File.Exists);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Gets the default installation path for llama-server.
    /// </summary>
    public string GetDefaultInstallPath(string baseAssetsRoot)
    {
        return Path.Combine(baseAssetsRoot, "llama-server");
    }

    /// <summary>
    /// Gets the expected path to the llama-server executable directly inside
    /// installPath. Managed release extraction strips the archive's known
    /// top-level directory, while <see cref="ResolveInstalledExecutable"/>
    /// remains compatible with older nested installs.
    /// </summary>
    public string GetExecutablePath(string installPath)
    {
        return Path.Combine(installPath, GetExecutableName());
    }

    /// <summary>
    /// Generates setup actions for installing llama-server if needed.
    /// </summary>
    public List<LocalAiSetupAction> GetSetupActions(string installPath)
    {
        var actions = new List<LocalAiSetupAction>();

        if (IsInstalled(installPath))
            return actions;

        var platform = CurrentPlatform();
        if (platform is null)
            return actions;

        var displayName = DisplayNameFor(platform.Value);
        var downloadUrl = $"{ReleaseBaseUrl}/{PinnedTag}/{AssetNameFor(platform.Value, PinnedTag)}";
        var exePath = GetExecutablePath(installPath);

        actions.Add(new(
            "download-llama-server",
            LocalAiSetupActionKind.DownloadLlamaServer,
            $"Download llama-server ({displayName})",
            exePath,
            [downloadUrl],
            LocalAiSetupRiskLevel.Low,
            $"llama-server binary downloaded to {exePath}",
            RequiresNetwork: true,
            RequiresApproval: true,
            CanRun: true));

        return actions;
    }

    public IReadOnlyList<LlamaServerReleaseInfo> GetSupportedReleaseInfo()
    {
        return Enum.GetValues<LlamaPlatform>()
            .Select(platform => new LlamaServerReleaseInfo(
                DisplayNameFor(platform),
                $"{ReleaseBaseUrl}/{PinnedTag}/{AssetNameFor(platform, PinnedTag)}"))
            .ToList();
    }

    /// <summary>
    /// Downloads and installs llama-server binary at the pinned tag.
    /// </summary>
    public async Task<LocalAiSetupResult> InstallAsync(
        string installPath,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        try
        {
            progress?.Report("Preparing llama-server installation...");
            Directory.CreateDirectory(installPath);

            var existing = ResolveInstalledExecutable(installPath);
            if (existing is not null)
            {
                progress?.Report($"llama-server already exists at {existing}");
                return new LocalAiSetupResult(true, $"llama-server is ready at {existing}", existing);
            }

            var platform = CurrentPlatform();
            if (platform is null)
                return new LocalAiSetupResult(false, $"Unsupported platform: {CurrentPlatformDisplayName()}");

            var assetName = AssetNameFor(platform.Value, PinnedTag);
            var displayName = DisplayNameFor(platform.Value);
            var url = $"{ReleaseBaseUrl}/{PinnedTag}/{assetName}";

            return await DownloadExtractAndLocateAsync(
                installPath, url, assetName, _pinnedSha256(platform.Value),
                $"llama-server {PinnedTag} ({displayName})", progress, ct);
        }
        catch (OperationCanceledException)
        {
            return new LocalAiSetupResult(false, "Installation cancelled");
        }
        catch (Exception ex)
        {
            return new LocalAiSetupResult(false, $"Installation failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Downloads and installs the latest llama.cpp release for the current platform.
    /// Extracts into a tag-versioned subdirectory of installPath rather than
    /// installPath itself: installPath usually already holds a previous
    /// install whose exe/DLLs are memory-mapped by any llama-server process
    /// still running (e.g. a chat and an embeddings server sharing one
    /// binary), and overwriting those files in place fails on Windows with a
    /// file-in-use error. A fresh subdirectory never touches files a running
    /// process holds open; existing servers keep running unaffected until
    /// they're next restarted against the new path.
    /// </summary>
    public Task<LocalAiSetupResult> InstallLatestAsync(
        string installPath,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
        => InstallLatestAsync(installPath, LlamaRuntimeVariant.Cpu, progress, ct);

    public async Task<LocalAiSetupResult> InstallLatestAsync(
        string installPath,
        LlamaRuntimeVariant variant,
        IProgress<string>? progress = null,
        CancellationToken ct = default,
        bool allowAutoAcceleratedFallback = false)
    {
        try
        {
            progress?.Report("Checking latest llama.cpp release...");
            var release = await GetLatestDownloadInfoAsync(variant, ct, allowAutoAcceleratedFallback);
            var versionedInstallPath = Path.Combine(installPath, release.TagName);
            Directory.CreateDirectory(versionedInstallPath);

            var existing = ResolveInstalledExecutable(versionedInstallPath);
            if (existing is not null)
            {
                progress?.Report($"llama-server {release.TagName} is already installed at {existing}");
                return new LocalAiSetupResult(
                    true,
                    $"llama-server {release.TagName} is already installed at {existing}",
                    existing,
                    release.Variant);
            }

            // CUDA builds link against the toolkit runtime shipped separately
            // (r14 1.2): extract it into the same versioned directory first so
            // the DLLs sit beside llama-server.exe before it is located/started.
            // r19 2.3: the companion asset only changes when llama.cpp bumps its
            // CUDA toolkit version, so a previous version directory's identical,
            // verified copy is reused instead of re-downloading several hundred
            // MB on every single update.
            if (!string.IsNullOrWhiteSpace(release.CompanionAssetName) && !string.IsNullOrWhiteSpace(release.CompanionUrl))
            {
                var reusedFrom = CudaRuntimeReuse.TryReuse(installPath, versionedInstallPath, release.CompanionAssetName!);
                if (reusedFrom is not null)
                {
                    progress?.Report($"Reusing CUDA runtime from {reusedFrom}");
                }
                else
                {
                    var companion = await DownloadAndExtractArchiveAsync(
                        versionedInstallPath, release.CompanionUrl!, release.CompanionAssetName!, release.CompanionSha256!,
                        $"CUDA runtime ({release.CompanionAssetName})", progress, ct);
                    if (!companion.Success)
                        return companion;

                    var extractedFiles = Directory.Exists(versionedInstallPath)
                        ? Directory.EnumerateFiles(versionedInstallPath, "*", SearchOption.AllDirectories)
                        : [];
                    CudaRuntimeReuse.WriteMarker(versionedInstallPath, release.CompanionAssetName!, extractedFiles);
                }
            }

            var result = await DownloadExtractAndLocateAsync(
                versionedInstallPath, release.Url, release.AssetName, release.Sha256,
                $"llama-server {release.TagName} ({release.DisplayName})", progress, ct);
            return result with
            {
                SelectedVariant = release.Variant,
                VerifiedReleaseTag = result.Success ? release.TagName : null,
                VerifiedArtifactSha256 = result.Success ? release.Sha256 : null
            };
        }
        catch (OperationCanceledException)
        {
            return new LocalAiSetupResult(false, "Installation cancelled");
        }
        catch (Exception ex)
        {
            return new LocalAiSetupResult(false, $"Installation failed: {ex.Message}");
        }
    }

    private async Task<LocalAiSetupResult> DownloadAndExtractArchiveAsync(
        string installPath,
        string url,
        string assetName,
        string expectedSha256,
        string label,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        var archivePath = Path.Combine(installPath, assetName);
        progress?.Report($"Downloading {label}...");
        var lastPercent = -1;
        var downloadProgress = progress is null
            ? null
            : new Progress<DownloadProgress>(state =>
            {
                var percent = (int)Math.Floor(state.PercentComplete);
                if (percent <= lastPercent)
                    return;

                lastPercent = percent;
                progress.Report($"Downloading {label}... {percent}%");
            });

        var downloadResult = await _downloader.DownloadAsync(url, archivePath, progress: downloadProgress, ct: ct);
        if (!downloadResult.Success)
            return new LocalAiSetupResult(false, $"Failed to download: {downloadResult.Message}");

        var verified = await _downloader.VerifyHashAsync(archivePath, expectedSha256, progress, ct);
        if (!verified)
        {
            try { File.Delete(archivePath); }
            catch { }
            return new LocalAiSetupResult(false, $"{label} failed SHA256 verification and was not extracted.");
        }

        try
        {
            progress?.Report("Extracting archive...");
            await ArchiveExtractor.ExtractAsync(
                archivePath,
                installPath,
                stripTopLevelDirectory: TopLevelDirectoryFor(assetName),
                ct: ct);
        }
        finally
        {
            try { File.Delete(archivePath); }
            catch { }
        }

        return new LocalAiSetupResult(true, $"{label} extracted");
    }

    private async Task<LocalAiSetupResult> DownloadExtractAndLocateAsync(
        string installPath,
        string url,
        string assetName,
        string expectedSha256,
        string label,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        var extracted = await DownloadAndExtractArchiveAsync(installPath, url, assetName, expectedSha256, label, progress, ct);
        if (!extracted.Success)
            return extracted;

        var exePath = ResolveInstalledExecutable(installPath);
        if (exePath is null)
            return new LocalAiSetupResult(false, $"Archive extracted but no llama-server executable was found under {installPath}.");

        if (!OperatingSystem.IsWindows())
        {
            try
            {
                var fileInfo = new FileInfo(exePath);
                fileInfo.UnixFileMode |= UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
            }
            catch { }
        }

        progress?.Report($"{label} installed at {exePath}");
        return new LocalAiSetupResult(true, $"{label} installed at {exePath}", exePath);
    }

    /// <summary>
    /// Nearest ancestor directory whose leaf is a release tag ("bNNNNN"), or
    /// null when the path is not inside a versioned directory (r14 3.2). Pure.
    /// </summary>
    public static string? NearestTagDirectoryName(string? path)
    {
        var current = string.IsNullOrWhiteSpace(path) ? null : Path.TrimEndingDirectorySeparator(path);
        while (!string.IsNullOrEmpty(current))
        {
            var leaf = Path.GetFileName(current);
            if (TagDirectoryPattern.IsMatch(leaf))
                return leaf;
            current = Path.GetDirectoryName(current);
        }
        return null;
    }

    /// <summary>
    /// From a set of sibling directory paths, selects the tag-pattern
    /// directories that are safe to prune: everything named "bNNNNN" except
    /// the build identities to keep (the newly installed and the previously
    /// configured versions). The archive can add another tag-named directory
    /// below the version directory, so raw tag strings are deliberately not
    /// compared (for example, b10679 and llama-b10679 are one identity).
    /// Non-tag directories are always ignored (r14 3.2). Pure.
    /// </summary>
    public static IReadOnlyList<string> SelectPrunableVersionDirectories(IEnumerable<string> siblingDirectoryPaths, params string?[] keepTags)
    {
        var keep = keepTags
            .Select(TryParseBuildTag)
            .Where(build => build is not null)
            .Select(build => build!.Value)
            .ToHashSet();
        return siblingDirectoryPaths
            .Where(dir =>
            {
                var leaf = Path.GetFileName(Path.TrimEndingDirectorySeparator(dir));
                var build = TryParseBuildTag(leaf);
                return build is not null && !keep.Contains(build.Value);
            })
            .ToList();
    }

    /// <summary>
    /// Convenience overload that enumerates the install root and derives the
    /// keep set from the new and previous executable paths (r14 3.2). Returns
    /// an empty list when the root does not exist.
    /// </summary>
    public static IReadOnlyList<string> SelectPrunableVersionDirectories(string installRoot, string newExecutablePath, string? previousExecutablePath)
    {
        if (string.IsNullOrWhiteSpace(installRoot) || !Directory.Exists(installRoot))
            return [];
        var keepBuilds = new[] { newExecutablePath, previousExecutablePath }
            .Select(NearestTagDirectoryName)
            .Select(TryParseBuildTag)
            .Where(build => build is not null)
            .Select(build => build!.Value)
            .ToHashSet();

        // Only direct, non-symlink children of the managed root that contain a
        // llama-server whose nearest tag has the same build identity are owned
        // version directories. A tag-looking user directory without that
        // proof is not a deletion candidate.
        return Directory.EnumerateDirectories(installRoot)
            .Where(dir => IsOwnedVersionDirectory(installRoot, dir, out var build)
                          && !keepBuilds.Contains(build))
            .ToList();
    }

    /// <summary>
    /// Deletes the given version directories, returning bytes reclaimed. A
    /// directory whose files are still held open by a running server aborts
    /// only its own deletion (r14 3.2); it is offered again next time. Only
    /// direct, owned children of <paramref name="managedInstallRoot"/> are
    /// accepted, and protected executable paths are checked again immediately
    /// before deletion. This makes the deletion set inspectable and safe even
    /// if settings or the filesystem changed after candidate computation.
    /// </summary>
    public static long PruneVersionDirectories(
        string managedInstallRoot,
        IEnumerable<string> directories,
        params string?[] protectedExecutablePaths)
    {
        if (string.IsNullOrWhiteSpace(managedInstallRoot) || !Directory.Exists(managedInstallRoot))
            return 0;

        var protectedBuilds = protectedExecutablePaths
            .Select(NearestTagDirectoryName)
            .Select(TryParseBuildTag)
            .Where(build => build is not null)
            .Select(build => build!.Value)
            .ToHashSet();
        var root = Path.GetFullPath(Path.TrimEndingDirectorySeparator(managedInstallRoot));
        long reclaimed = 0;
        foreach (var dir in directories)
        {
            try
            {
                if (!Directory.Exists(dir)
                    || !IsOwnedVersionDirectory(root, dir, out var build)
                    || protectedBuilds.Contains(build))
                    continue;
                var size = DirectorySizeBytes(dir);
                Directory.Delete(dir, recursive: true);
                reclaimed += size;
            }
            catch
            {
                // Locked (server still running the old binary) or otherwise
                // undeletable: skip this directory without failing the rest.
            }
        }
        return reclaimed;
    }

    public static long DirectorySizeBytes(string directory)
    {
        try
        {
            return Directory.Exists(directory)
                ? Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length)
                : 0;
        }
        catch
        {
            return 0;
        }
    }
}
