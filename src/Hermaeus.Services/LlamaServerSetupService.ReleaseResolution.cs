using System.Runtime.InteropServices;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using System.Text.Json.Serialization;
using Hermaeus.Core.Models;
using Hermaeus.Services.ProcessManagement;

namespace Hermaeus.Services;

public sealed partial class LlamaServerSetupService
{
    /// <summary>
    /// Resolves an installed managed executable. Versioned b-number directories
    /// are ordered numerically so discovery selects the newest installed build
    /// rather than filesystem enumeration order; unversioned files are fallback.
    /// </summary>
    public static string? ResolveInstalledExecutable(string installPath)
    {
        if (!Directory.Exists(installPath))
            return null;

        var matches = ExecutableResolver.FindAllInDirectory(installPath, "llama-server", SearchOption.AllDirectories);
        return matches
            .OrderByDescending(path => TryParseBuildTag(NearestTagDirectoryName(path)) ?? -1)
            .ThenByDescending(path => File.GetLastWriteTimeUtc(path))
            .FirstOrDefault();
    }

    public Task<LlamaServerLatestDownload> GetLatestDownloadInfoAsync(CancellationToken ct = default)
        => GetLatestDownloadInfoAsync(LlamaRuntimeVariant.Cpu, ct);

    public async Task<LlamaServerLatestDownload> GetLatestDownloadInfoAsync(LlamaRuntimeVariant variant, CancellationToken ct = default)
        => await GetLatestDownloadInfoAsync(variant, ct, allowAutoAcceleratedFallback: false);

    private async Task<LlamaServerLatestDownload> GetLatestDownloadInfoAsync(
        LlamaRuntimeVariant variant,
        CancellationToken ct,
        bool allowAutoAcceleratedFallback)
    {
        using var response = await _http.GetAsync($"{ReleaseApiBaseUrl}?per_page=30", ct);
        if (response.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.TooManyRequests)
        {
            var rateLimited = response.StatusCode == System.Net.HttpStatusCode.TooManyRequests
                || (response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining)
                    && remaining.FirstOrDefault() == "0");
            throw new InvalidOperationException(
                rateLimited
                    ? $"GitHub rate-limited the anonymous llama.cpp release request (HTTP {(int)response.StatusCode}). Wait for the limit to reset and try again."
                    : "GitHub rejected the anonymous llama.cpp release request (HTTP 403). A rate limit or access restriction may be responsible; try again later.");
        }
        response.EnsureSuccessStatusCode();
        var releases = await response.Content.ReadFromJsonAsync<List<GitHubRelease>>(ct);

        if (releases is null)
            throw new InvalidOperationException("GitHub did not return llama.cpp release metadata.");
        var platform = CurrentPlatform();
        var selection = SelectLatestCompatibleRelease(releases, platform, variant, allowAutoAcceleratedFallback)
            ?? throw new InvalidOperationException("No b-numbered llama.cpp release contained a supported llama-server asset for this platform.");
        var release = selection.Release;
        var asset = selection.Asset;
        var effectiveVariant = selection.Variant;

        string? companionName = null;
        string? companionUrl = null;
        string? companionSha256 = null;
        if (effectiveVariant == LlamaRuntimeVariant.Cuda)
        {
            var companion = SelectCudartAsset(release.Assets ?? [], asset.Name);
            companionName = companion?.Name;
            companionUrl = companion?.BrowserDownloadUrl;
            companionSha256 = companion is null ? null : RequireSha256Digest(companion);
        }

        var display = platform is null
            ? CurrentPlatformDisplayName()
            : DisplayNameFor(platform.Value, effectiveVariant);

        var download = new LlamaServerLatestDownload(
            release.TagName,
            asset.Name,
            asset.BrowserDownloadUrl,
            display,
            RequireSha256Digest(asset),
            companionName,
            companionUrl,
            release.PublishedAt,
            companionSha256,
            effectiveVariant);
        lock (SharedReleaseMetadataLock)
            _lastSuccessfulRelease = (download, DateTimeOffset.UtcNow);
        return download;
    }

    internal static string RequireSha256Digest(GitHubReleaseAsset asset)
    {
        const string prefix = "sha256:";
        var digest = asset.Digest;
        if (string.IsNullOrWhiteSpace(digest)
            || !digest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"GitHub did not publish a SHA256 digest for release asset '{asset.Name}'.");
        }

        var hash = digest[prefix.Length..];
        if (hash.Length != 64 || hash.Any(c => !Uri.IsHexDigit(c)))
            throw new InvalidOperationException($"GitHub published an invalid SHA256 digest for release asset '{asset.Name}'.");

        return hash.ToLowerInvariant();
    }

    /// <summary>
    /// Selects the highest b-numbered release that also contains a compatible
    /// asset. Unrelated semver releases and incomplete release objects are
    /// skipped instead of becoming a false "latest" answer.
    /// </summary>
    public static LlamaReleaseSelection? SelectLatestCompatibleRelease(
        IReadOnlyList<GitHubRelease> releases,
        LlamaPlatform? platform,
        LlamaRuntimeVariant variant,
        bool allowAutoAcceleratedFallback = false)
    {
        foreach (var release in releases
                     .Select(release => (Release: release, Build: TryParseBuildTag(release.TagName)))
                     .Where(candidate => candidate.Build is not null)
                     .OrderByDescending(candidate => candidate.Build))
        {
            var assets = release.Release.Assets ?? [];
            IReadOnlyList<LlamaRuntimeVariant> candidates = allowAutoAcceleratedFallback
                ? AutoAcceleratedCandidates(variant)
                : [variant];
            foreach (var candidate in candidates)
            {
                var asset = SelectDownloadAsset(assets, platform, candidate);
                if (asset is not null)
                    return new LlamaReleaseSelection(release.Release, asset, candidate, release.Build!.Value);
            }

        }

        return null;
    }

    private static IReadOnlyList<LlamaRuntimeVariant> AutoAcceleratedCandidates(LlamaRuntimeVariant preferred)
    {
        // These are the accelerated llama.cpp variants Hermaeus currently
        // models. Vulkan is the cross-vendor alternative; CPU is deliberately
        // excluded so an unavailable accelerated asset cannot become a silent
        // downgrade. Future supported accelerated variants belong in this
        // ordered capability list rather than in backend-specific exceptions.
        return preferred switch
        {
            LlamaRuntimeVariant.Cpu => [LlamaRuntimeVariant.Cpu],
            LlamaRuntimeVariant.Cuda => [LlamaRuntimeVariant.Cuda, LlamaRuntimeVariant.Vulkan],
            LlamaRuntimeVariant.Vulkan => [LlamaRuntimeVariant.Vulkan],
            _ => []
        };
    }

    public static int? TryParseBuildTag(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag))
            return null;
        var match = Regex.Match(tag, @"^(?:llama-)?b(?<build>\d{3,7})$", RegexOptions.IgnoreCase);
        return match.Success && int.TryParse(match.Groups["build"].Value, out var build) ? build : null;
    }

    private static readonly Regex TagDirectoryPattern = new(@"^(?:llama-)?b\d+$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex CudaVersionPattern = new(@"-cuda-(?<ver>\d+(?:\.\d+)?)-", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// Classifies a GPU adapter name into a vendor (r14 1.1). Pure string
    /// function so the Auto variant decision is unit-testable without a real
    /// adapter. Matching is case-insensitive substring; the first vendor whose
    /// marker appears wins.
    /// </summary>
    public static GpuVendor ClassifyGpuVendor(string? gpuName)
    {
        if (string.IsNullOrWhiteSpace(gpuName))
            return GpuVendor.Unknown;

        var name = gpuName.ToLowerInvariant();
        if (name.Contains("nvidia") || name.Contains("geforce") || name.Contains("rtx") ||
            name.Contains("gtx") || name.Contains("quadro") || name.Contains("tesla"))
            return GpuVendor.Nvidia;
        if (name.Contains("radeon") || name.Contains("amd") || name.Contains("firepro"))
            return GpuVendor.Amd;
        if (name.Contains("arc") || name.Contains("iris") || name.Contains("uhd") || name.Contains("intel"))
            return GpuVendor.Intel;
        return GpuVendor.Unknown;
    }

    /// <summary>
    /// Resolves a configured (possibly Auto) variant against the hardware
    /// snapshot into a concrete build to install (r14 1.1). Auto: an NVIDIA GPU
    /// picks Cuda, any other real GPU (with reported VRAM) picks Vulkan, and no
    /// GPU picks Cpu. An explicit non-Auto choice always wins.
    /// </summary>
    public static LlamaRuntimeVariant ResolveVariant(LlamaRuntimeVariant configured, HardwareProfile? profile)
    {
        if (configured != LlamaRuntimeVariant.Auto)
            return configured;

        var hasRealGpu = profile is { MaxGpuVramBytes: > 0 } || !string.IsNullOrWhiteSpace(profile?.GpuName);
        if (!hasRealGpu)
            return LlamaRuntimeVariant.Cpu;

        return ClassifyGpuVendor(profile?.GpuName) == GpuVendor.Nvidia
            ? LlamaRuntimeVariant.Cuda
            : LlamaRuntimeVariant.Vulkan;
    }

    /// <summary>
    /// Resolves the backend for an install or update. An explicit user choice
    /// wins. Auto is resolved from the current hardware every time an install
    /// is required; the installed variant is history and must not turn Auto
    /// into an implicit backend pin across machines or hardware changes.
    /// </summary>
    public static LlamaRuntimeVariant ResolveUpdateVariant(
        LlamaRuntimeVariant configured,
        LlamaRuntimeVariant installed,
        HardwareProfile? profile)
    {
        if (configured != LlamaRuntimeVariant.Auto)
            return configured;

        // Keep the parameter for compatibility with the existing update
        // boundary. It records the last selected backend, but it is not a
        // user preference and must not override Auto's current resolution.
        return ResolveVariant(configured, profile);
    }

    /// <summary>
    /// Walks up from a llama-server executable's directory to the install root
    /// (r14 3.1). Each successful update extracts into a new "bNNNNN" tag
    /// subdirectory, so the executable's own directory is usually a version
    /// directory; installing the next update there would nest one level deeper
    /// forever. This skips consecutive tag-pattern leaves and returns the first
    /// non-tag ancestor, but never crosses into a drive/filesystem root, so an
    /// install root that is itself legitimately named like a tag is preserved.
    /// Pure path arithmetic, no filesystem access.
    /// </summary>
    public static string ResolveInstallRoot(string executableDirectory)
    {
        if (string.IsNullOrWhiteSpace(executableDirectory))
            return executableDirectory;

        var current = Path.TrimEndingDirectorySeparator(executableDirectory.Trim());
        while (TagDirectoryPattern.IsMatch(Path.GetFileName(current)))
        {
            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent))
                break;
            // Do not walk a tag-named directory that sits directly under a
            // drive/filesystem root into that root: it is the install root.
            if (string.IsNullOrEmpty(Path.GetDirectoryName(parent)))
                break;
            current = parent;
        }

        return current;
    }

    private static bool IsOwnedVersionDirectory(string managedInstallRoot, string directory, out int build)
    {
        build = 0;
        try
        {
            var root = Path.GetFullPath(Path.TrimEndingDirectorySeparator(managedInstallRoot));
            var candidate = Path.GetFullPath(Path.TrimEndingDirectorySeparator(directory));
            if (!string.Equals(Path.GetDirectoryName(candidate), root, StringComparison.OrdinalIgnoreCase)
                || File.GetAttributes(candidate).HasFlag(FileAttributes.ReparsePoint))
                return false;

            var directoryBuild = TryParseBuildTag(Path.GetFileName(candidate));
            if (directoryBuild is null)
                return false;

            var executable = ResolveInstalledExecutable(candidate);
            if (executable is null
                || File.GetAttributes(executable).HasFlag(FileAttributes.ReparsePoint)
                || TryParseBuildTag(NearestTagDirectoryName(executable)) != directoryBuild)
                return false;

            build = directoryBuild.Value;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Selects the download asset for a platform and build variant (r14 1.1).
    /// CPU matches the exact platform suffix. Accelerator variants match their
    /// platform-specific upstream asset names. When a release ships more than
    /// one CUDA build (e.g. 12.4 and 13.3) the lowest version is chosen for the
    /// broadest driver compatibility. Returns null when the requested backend
    /// is absent. When the caller has resolved an Auto request, the optional
    /// fallback policy tries the ordered accelerated candidates for that
    /// request; CPU is never added to that fallback chain.
    /// </summary>
    public static GitHubReleaseAsset? SelectDownloadAsset(
        IReadOnlyList<GitHubReleaseAsset> assets,
        LlamaPlatform? platform = null,
        LlamaRuntimeVariant variant = LlamaRuntimeVariant.Cpu)
    {
        var resolvedPlatform = platform ?? CurrentPlatform();
        if (resolvedPlatform is null)
            return null;

        var p = resolvedPlatform.Value;
        if (variant is LlamaRuntimeVariant.Auto or LlamaRuntimeVariant.Cpu)
        {
            var suffix = SuffixFor(p);
            return assets.FirstOrDefault(asset =>
                asset.Name.StartsWith("llama-", StringComparison.OrdinalIgnoreCase) &&
                asset.Name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
        }

        var matches = assets.Where(asset =>
        {
            var name = asset.Name.ToLowerInvariant();
            return name.StartsWith("llama-", StringComparison.Ordinal)
                && IsVariantAsset(name, p, variant);
        }).ToList();

        if (matches.Count == 0)
            return null;
        if (variant == LlamaRuntimeVariant.Cuda && matches.Count > 1)
            return matches.OrderBy(a => ParseCudaVersion(a.Name)).First();
        return matches[0];
    }

    private static bool IsVariantAsset(string name, LlamaPlatform platform, LlamaRuntimeVariant variant)
    {
        var arch = ArchToken(platform);
        if (IsWindows(platform))
        {
            var token = variant == LlamaRuntimeVariant.Cuda ? "-cuda-" : "-vulkan-";
            return name.Contains("-bin-win-", StringComparison.Ordinal)
                && name.Contains(token, StringComparison.Ordinal)
                && name.EndsWith($"-{arch}.zip", StringComparison.Ordinal);
        }

        if (platform is not (LlamaPlatform.LinuxX64 or LlamaPlatform.LinuxArm64))
            return false;

        var linuxToken = variant == LlamaRuntimeVariant.Cuda ? "-bin-ubuntu-cuda-" : "-bin-ubuntu-vulkan-";
        return name.Contains(linuxToken, StringComparison.Ordinal)
            && name.EndsWith($"-{arch}.tar.gz", StringComparison.Ordinal);
    }

    /// <summary>
    /// Finds the CUDA runtime companion archive (cudart-...) that matches a
    /// chosen CUDA llama build (r14 1.2). CUDA builds link against the toolkit
    /// runtime shipped in a sibling asset of the same version and arch.
    /// </summary>
    public static GitHubReleaseAsset? SelectCudartAsset(IReadOnlyList<GitHubReleaseAsset> assets, string cudaAssetName)
    {
        var version = ParseCudaVersionString(cudaAssetName);
        if (version is null)
            return null;
        var arch = cudaAssetName.Contains("-arm64.", StringComparison.OrdinalIgnoreCase) ? "arm64" : "x64";
        return assets.FirstOrDefault(asset =>
        {
            var name = asset.Name.ToLowerInvariant();
            return name.StartsWith("cudart-", StringComparison.Ordinal)
                && name.Contains($"-cuda-{version}-", StringComparison.Ordinal)
                && name.EndsWith($"-{arch}.zip", StringComparison.Ordinal);
        });
    }

    private static (int Major, int Minor) ParseCudaVersion(string assetName)
    {
        var text = ParseCudaVersionString(assetName);
        if (text is null)
            return (int.MaxValue, int.MaxValue);
        var parts = text.Split('.');
        var major = int.TryParse(parts[0], out var m) ? m : int.MaxValue;
        var minor = parts.Length > 1 && int.TryParse(parts[1], out var n) ? n : 0;
        return (major, minor);
    }

    private static string? ParseCudaVersionString(string assetName)
    {
        var match = CudaVersionPattern.Match(assetName);
        return match.Success ? match.Groups["ver"].Value : null;
    }

    private static string AssetNameFor(LlamaPlatform platform, string tag) => $"llama-{tag}{SuffixFor(platform)}";

    private static string? TopLevelDirectoryFor(string assetName)
    {
        var match = Regex.Match(assetName, @"^(?<root>llama-b\d+)-bin-", RegexOptions.IgnoreCase);
        return match.Success ? match.Groups["root"].Value : null;
    }

    internal static string PinnedSha256For(LlamaPlatform platform) => platform switch
    {
        LlamaPlatform.WinX64 => "936539730059f642374c42d07eab51d974da3d0e50fcf59fd3b88d20293502e2",
        LlamaPlatform.WinArm64 => "7137bb4638ccd31555167c2c1c3e1b79d49745f5e8bfa54d7312660cdf7b1d42",
        LlamaPlatform.LinuxX64 => "5a6370a6d27e508e5efa0a348be8f52a4fbbc7f3d2403c1a22cadc41210792ca",
        LlamaPlatform.LinuxArm64 => "3e6df9bd6d956bd48e9d85903097d6e2d75c37f0a217aa1c341449d426a06276",
        LlamaPlatform.MacX64 => "54be7b368bcafcb7cd969834f802ac257001ee26cc90db598aef727ab2151fb7",
        LlamaPlatform.MacArm64 => "a57a68565bd68509d860bc3cef5bfce91d3e3c47360c10132eb078c5eb4cd4db",
        _ => throw new ArgumentOutOfRangeException(nameof(platform))
    };

    private static bool IsWindows(LlamaPlatform platform) => platform is LlamaPlatform.WinX64 or LlamaPlatform.WinArm64;

    private static string ArchToken(LlamaPlatform platform) => platform switch
    {
        LlamaPlatform.WinX64 or LlamaPlatform.LinuxX64 or LlamaPlatform.MacX64 => "x64",
        _ => "arm64"
    };

    private static string SuffixFor(LlamaPlatform platform) => platform switch
    {
        LlamaPlatform.WinX64 => "-bin-win-cpu-x64.zip",
        LlamaPlatform.WinArm64 => "-bin-win-cpu-arm64.zip",
        LlamaPlatform.LinuxX64 => "-bin-ubuntu-x64.tar.gz",
        LlamaPlatform.LinuxArm64 => "-bin-ubuntu-arm64.tar.gz",
        LlamaPlatform.MacX64 => "-bin-macos-x64.tar.gz",
        LlamaPlatform.MacArm64 => "-bin-macos-arm64.tar.gz",
        _ => throw new ArgumentOutOfRangeException(nameof(platform))
    };

    /// <summary>Human-readable variant label for install UI (r14 1.1).</summary>
    public static string VariantLabel(LlamaRuntimeVariant variant) => variant switch
    {
        LlamaRuntimeVariant.Cuda => "CUDA",
        LlamaRuntimeVariant.Vulkan => "Vulkan",
        LlamaRuntimeVariant.Cpu => "CPU",
        _ => "Auto"
    };

    private static string DisplayNameFor(LlamaPlatform platform) => platform switch
    {
        LlamaPlatform.WinX64 => "Windows x64 CPU",
        LlamaPlatform.WinArm64 => "Windows ARM64 CPU",
        LlamaPlatform.LinuxX64 => "Linux x64",
        LlamaPlatform.LinuxArm64 => "Linux ARM64",
        LlamaPlatform.MacX64 => "macOS x64",
        LlamaPlatform.MacArm64 => "macOS ARM64",
        _ => throw new ArgumentOutOfRangeException(nameof(platform))
    };

    private static string DisplayNameFor(LlamaPlatform platform, LlamaRuntimeVariant variant)
    {
        if (!IsWindows(platform) || variant is LlamaRuntimeVariant.Auto or LlamaRuntimeVariant.Cpu)
            return DisplayNameFor(platform);
        var arch = ArchToken(platform);
        return $"Windows {arch} {VariantLabel(variant)}";
    }

    public static LlamaPlatform? CurrentPlatform()
    {
        var arm = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
        if (OperatingSystem.IsWindows()) return arm ? LlamaPlatform.WinArm64 : LlamaPlatform.WinX64;
        if (OperatingSystem.IsLinux()) return arm ? LlamaPlatform.LinuxArm64 : LlamaPlatform.LinuxX64;
        if (OperatingSystem.IsMacOS()) return arm ? LlamaPlatform.MacArm64 : LlamaPlatform.MacX64;
        return null;
    }

    private static string GetExecutableName() => OperatingSystem.IsWindows() ? "llama-server.exe" : "llama-server";

    private static string CurrentPlatformDisplayName()
    {
        var os = OperatingSystem.IsWindows() ? "Windows"
            : OperatingSystem.IsLinux() ? "Linux"
            : OperatingSystem.IsMacOS() ? "macOS"
            : "Unknown";
        return $"{os} {RuntimeInformation.ProcessArchitecture}";
    }
}
