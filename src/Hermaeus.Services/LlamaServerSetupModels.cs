using System.Runtime.InteropServices;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using System.Text.Json.Serialization;
using Hermaeus.Core.Models;
using Hermaeus.Services.ProcessManagement;

namespace Hermaeus.Services;

/// <summary>
/// The supported llama.cpp release platforms. Kept independent of
/// OperatingSystem.Is*/RuntimeInformation.ProcessArchitecture so
/// SelectDownloadAsset can be exercised against every platform's asset
/// naming from a single test run instead of only whichever OS runs CI
/// (r11 1.2 acceptance).
/// </summary>
public enum LlamaPlatform { WinX64, WinArm64, LinuxX64, LinuxArm64, MacX64, MacArm64 }

/// <summary>GPU vendor inferred from an adapter name string (r14 1.1).</summary>
public enum GpuVendor { Unknown, Nvidia, Amd, Intel }

public sealed record LlamaServerReleaseInfo(string DisplayName, string Url);
public sealed record LlamaServerLatestDownload(
    string TagName,
    string AssetName,
    string Url,
    string DisplayName,
    string Sha256,
    string? CompanionAssetName = null,
    string? CompanionUrl = null,
    DateTimeOffset? PublishedAt = null,
    string? CompanionSha256 = null,
    LlamaRuntimeVariant Variant = LlamaRuntimeVariant.Cpu);
public sealed record GitHubRelease(
    [property: JsonPropertyName("tag_name")] string TagName,
    [property: JsonPropertyName("assets")] List<GitHubReleaseAsset>? Assets,
    [property: JsonPropertyName("published_at")] DateTimeOffset? PublishedAt = null);
public sealed record GitHubReleaseAsset(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("browser_download_url")] string BrowserDownloadUrl,
    [property: JsonPropertyName("digest")] string? Digest = null);
public sealed record LlamaReleaseSelection(
    GitHubRelease Release,
    GitHubReleaseAsset Asset,
    LlamaRuntimeVariant Variant,
    int BuildNumber);
