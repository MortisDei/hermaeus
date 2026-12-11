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

/// <summary>
/// Strict, decoration-only artwork acquisition for selected Hugging Face repositories.
/// The service never sends credentials, never follows redirects implicitly, and never
/// constructs a bitmap. Bytes are independently preflighted before the desktop layer can
/// hand them to Avalonia.
/// </summary>
public sealed class HuggingFaceArtworkService
{
    public const int MaxDeclaredBytes = 2048;
    public const int MaxArtworkBytes = 2 * 1024 * 1024;
    public const int MaxRedirects = 5;
    public const int MaxDimension = 4096;
    public const long MaxDecodedPixels = 16_777_216;
    public const long MaxDecodedBytes = 64 * 1024 * 1024;

    private const string HubHost = "huggingface.co";
    private const string AvatarHost = "cdn-avatars.huggingface.co";
    private static readonly HashSet<string> DeliveryHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "cas-server.xethub.hf.co",
        "cas-server.xethub-eu.hf.co",
        "transfer.xethub.hf.co",
        "transfer.xethub-eu.hf.co",
        "us.aws.cdn.hf.co",
        "us.gcp.cdn.hf.co",
        "cdn-lfs-us-1.hf.co",
        "cdn-lfs-eu-1.hf.co",
        "cas-bridge.xethub.hf.co"
    };

    private static readonly HttpClient DefaultHttp = BuildDefaultClient();
    private readonly HttpClient _http;
    private readonly IRuntimeLogService? _runtimeLogs;

    public HuggingFaceArtworkService(HttpClient? http = null, IRuntimeLogService? runtimeLogs = null)
    {
        _http = http ?? DefaultHttp;
        _runtimeLogs = runtimeLogs;
        // This client is an anonymous decoration channel. A caller must not be able
        // to accidentally carry a provider or Hub token into an artwork request.
        _http.DefaultRequestHeaders.Remove("Authorization");
        _http.DefaultRequestHeaders.Remove("Cookie");
        if (!_http.DefaultRequestHeaders.UserAgent.Any())
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("Hermaeus/1.0");
    }

    public static HfArtworkPlan Describe(
        string repoId,
        HfModelCard card,
        IReadOnlyList<HfTreeEntry> tree)
    {
        if (!IsRepoId(repoId) || !IsImmutableRevision(card.Sha))
            return new HfArtworkPlan(null, HfArtworkState.Invalid, "missing_immutable_revision", string.Empty);

        var declared = card.Thumbnail;
        if (string.IsNullOrWhiteSpace(declared))
            return new HfArtworkPlan(null, HfArtworkState.NoDeclaredArtwork, "not_declared", string.Empty);
        if (Encoding.UTF8.GetByteCount(declared) > MaxDeclaredBytes)
            return new HfArtworkPlan(null, HfArtworkState.Invalid, "declared_value_too_large", string.Empty);
        if (declared.Any(char.IsControl))
            return new HfArtworkPlan(null, HfArtworkState.Invalid, "control_character", string.Empty);

        if (!Uri.TryCreate(declared, UriKind.RelativeOrAbsolute, out var uri))
            return new HfArtworkPlan(null, HfArtworkState.Invalid, "malformed_uri", string.Empty);

        if (!uri.IsAbsoluteUri)
        {
            if (TryResolveRepositoryPath(declared, repoId, card.Sha, tree, out var relativePath))
                return BuildDescriptor(repoId, card.Sha, declared, relativePath, HfArtworkSourceKind.RepositoryFile,
                    HfArtworkFetchPolicy.PinnedRepositoryRevision);
            return new HfArtworkPlan(null, HfArtworkState.Invalid, "repository_path_not_in_revision", HubHost);
        }

        var host = uri.Host;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !IsSafeAuthority(uri))
            return new HfArtworkPlan(null, HfArtworkState.Invalid, "unsafe_declared_url", host);
        if (!string.Equals(host, HubHost, StringComparison.OrdinalIgnoreCase))
            return new HfArtworkPlan(null, HfArtworkState.ExternalBlocked, "external_host", host);
        if (HasEncodedPathHazard(uri))
            return new HfArtworkPlan(null, HfArtworkState.Invalid, "encoded_path_hazard", host);
        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            return new HfArtworkPlan(null, HfArtworkState.Invalid, "declared_query_or_fragment", host);

        var path = uri.AbsolutePath.Trim('/');
        var parts = path.Split('/', StringSplitOptions.None);
        if (parts.Length >= 5
            && string.Equals(parts[0], repoId.Split('/')[0], StringComparison.OrdinalIgnoreCase)
            && string.Equals(parts[1], repoId.Split('/')[1], StringComparison.OrdinalIgnoreCase)
            && string.Equals(parts[2], "resolve", StringComparison.OrdinalIgnoreCase)
            && string.Equals(parts[3], card.Sha, StringComparison.OrdinalIgnoreCase))
        {
            var repositoryPath = string.Join('/', parts.Skip(4));
            if (TryResolveRepositoryPath(repositoryPath, repoId, card.Sha, tree, out var canonicalPath))
                return BuildDescriptor(repoId, card.Sha, declared, canonicalPath, HfArtworkSourceKind.RepositoryFile,
                    HfArtworkFetchPolicy.PinnedRepositoryRevision);
            return new HfArtworkPlan(null, HfArtworkState.Invalid, "repository_path_not_in_revision", host);
        }

        if (!TryValidateSocialPath(path))
            return new HfArtworkPlan(null, HfArtworkState.Invalid, "unsafe_hub_path", host);

        return BuildDescriptor(repoId, card.Sha, declared, null, HfArtworkSourceKind.HuggingFaceSocialThumbnail,
            HfArtworkFetchPolicy.HuggingFaceHostNoCredentials);
    }

    public static HfArtworkPlan DescribeAuthorAvatar(
        string repoId,
        HfModelCard card,
        string? authorAvatarUrl)
    {
        if (!IsRepoId(repoId) || !IsImmutableRevision(card.Sha))
            return new HfArtworkPlan(null, HfArtworkState.Invalid, "missing_immutable_revision", string.Empty);
        if (!TryValidateAuthorAvatarUrl(authorAvatarUrl, out var avatarUri))
            return new HfArtworkPlan(null, HfArtworkState.NoDeclaredArtwork, "author_avatar_unavailable", AvatarHost);

        return BuildDescriptor(repoId, card.Sha, avatarUri!.AbsoluteUri, null,
            HfArtworkSourceKind.HuggingFaceAuthorAvatar,
            HfArtworkFetchPolicy.HuggingFaceHostNoCredentials);
    }

    public async Task<HfArtworkResult> FetchAsync(
        string repoId,
        HfModelCard card,
        IReadOnlyList<HfTreeEntry> tree,
        string cacheRoot,
        string? authorAvatarUrl = null,
        CancellationToken ct = default)
    {
        var plan = Describe(repoId, card, tree);
        Log(RuntimeLogLevel.Info, $"Artwork declaration discovery completed: repo={repoId} state={plan.State} source={(plan.Descriptor?.SourceKind ?? HfArtworkSourceKind.None)}");
        if (plan.State == HfArtworkState.NoDeclaredArtwork && !string.IsNullOrWhiteSpace(authorAvatarUrl))
        {
            plan = DescribeAuthorAvatar(repoId, card, authorAvatarUrl);
            Log(RuntimeLogLevel.Info, $"Artwork fallback selected: repo={repoId} source={HfArtworkSourceKind.HuggingFaceAuthorAvatar} state={plan.State}");
        }
        if (plan.Descriptor is null)
        {
            Log(RuntimeLogLevel.Warning, $"Artwork acquisition stopped at declaration admission: repo={repoId} state={plan.State} failure={plan.FailureCode}");
            return new HfArtworkResult(plan.State, null, null, null, 0, 0, 0, null, plan.FailureCode, plan.Host);
        }

        try
        {
            Log(RuntimeLogLevel.Info, $"Artwork cache lookup started: repo={repoId} revision={plan.Descriptor.RevisionSha} source={plan.Descriptor.SourceKind} key={plan.Descriptor.CacheKey}");
            var cached = await HuggingFaceArtworkCache.TryGetAsync(plan.Descriptor, cacheRoot, ct);
            if (cached is not null)
            {
                Log(RuntimeLogLevel.Info, $"Artwork cache hit: repo={repoId} revision={plan.Descriptor.RevisionSha} source={cached.EffectiveSourceKind}");
                return cached;
            }
            Log(RuntimeLogLevel.Info, $"Artwork cache miss; remote fetch starting: repo={repoId} host={plan.Host} source={plan.Descriptor.SourceKind}");

            var current = BuildInitialUri(plan.Descriptor);
            for (var redirect = 0; ; redirect++)
            {
                ct.ThrowIfCancellationRequested();
                if (!IsFetchUriSafe(current, plan.Descriptor.SourceKind, isInitial: redirect == 0,
                        previousHost: null, out var requestHost, out var uriFailure))
                {
                    Log(RuntimeLogLevel.Warning, $"Artwork security admission rejected fetch URI: repo={repoId} host={requestHost} failure={uriFailure}");
                    return Failure(plan.Descriptor, HfArtworkState.Invalid, uriFailure, requestHost);
                }

                using var request = new HttpRequestMessage(HttpMethod.Get, current);
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                requestHost = current.Host;
                if (IsRedirect(response.StatusCode))
                {
                    if (redirect >= MaxRedirects)
                        return Failure(plan.Descriptor, HfArtworkState.Unavailable, "redirect_limit", requestHost);
                    if (response.Headers.Location is null)
                        return Failure(plan.Descriptor, HfArtworkState.Invalid, "redirect_without_location", requestHost);

                    var redirectFailure = string.Empty;
                    if (!Uri.TryCreate(current, response.Headers.Location, out var next)
                        || !IsFetchUriSafe(next, plan.Descriptor.SourceKind, isInitial: false,
                            previousHost: current.Host, out var nextHost, out redirectFailure))
                        return Failure(plan.Descriptor, HfArtworkState.Invalid, redirectFailure, next?.Host ?? requestHost);
                    current = next;
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                    return Failure(plan.Descriptor, HfArtworkState.Unavailable, $"http_{(int)response.StatusCode}", requestHost);
                if (response.Content.Headers.ContentEncoding.Count > 0)
                    return Failure(plan.Descriptor, HfArtworkState.Invalid, "content_encoding", requestHost);

                var mime = response.Content.Headers.ContentType?.MediaType?.Trim().ToLowerInvariant();
                if (!IsSupportedMime(mime))
                    return Failure(plan.Descriptor, HfArtworkState.Invalid, "mime_not_allowed", requestHost);
                if (response.Content.Headers.ContentLength is < 0 or > MaxArtworkBytes)
                    return Failure(plan.Descriptor, HfArtworkState.Invalid, "content_length_limit", requestHost);

                await using var stream = await response.Content.ReadAsStreamAsync(ct);
                var bytes = await ReadBoundedAsync(stream, MaxArtworkBytes, response.Content.Headers.ContentLength, ct);
                if (bytes is null)
                    return Failure(plan.Descriptor, HfArtworkState.Invalid, "body_limit_or_length", requestHost);
                if (!ArtworkImagePreflight.TryRead(bytes, mime!, out var image, out var imageFailure))
                    return Failure(plan.Descriptor, HfArtworkState.Invalid, imageFailure, requestHost);

                var contentHash = Convert.ToHexStringLower(SHA256.HashData(bytes));
                Log(RuntimeLogLevel.Info, $"Artwork remote fetch admitted after MIME, magic, dimension, and decode checks: repo={repoId} bytes={bytes.Length} source={plan.Descriptor.SourceKind}");
                var stored = await HuggingFaceArtworkCache.StoreAsync(
                    plan.Descriptor, cacheRoot, mime!, bytes, image.Width, image.Height, contentHash,
                    response.Headers.ETag?.Tag, ct);
                Log(RuntimeLogLevel.Info, $"Artwork cache write completed: repo={repoId} revision={plan.Descriptor.RevisionSha} source={stored.EffectiveSourceKind} hash={contentHash}");
                return stored;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (HttpRequestException)
        {
            return Failure(plan.Descriptor, HfArtworkState.Unavailable, "network_error", plan.Host);
        }
        catch (IOException)
        {
            return Failure(plan.Descriptor, HfArtworkState.Unavailable, "cache_io_error", plan.Host);
        }
        catch (JsonException)
        {
            return Failure(plan.Descriptor, HfArtworkState.Unavailable, "cache_metadata_error", plan.Host);
        }
    }

    public Task<HfArtworkResult?> TryGetCachedAsync(
        string repoId,
        string revisionSha,
        string cacheRoot,
        CancellationToken ct = default) =>
        HuggingFaceArtworkCache.FindVerifiedAsync(repoId, revisionSha, cacheRoot, ct);

    internal static bool IsSupportedMime(string? mime) =>
        mime is "image/png" or "image/jpeg" or "image/webp";

    public static bool IsImmutableRevision(string value) =>
        value is { Length: 40 } && value.All(Uri.IsHexDigit);

    public static bool IsRepoId(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;
        var parts = value.Split('/');
        return parts.Length == 2
            && parts.All(part => !string.IsNullOrWhiteSpace(part))
            && !value.Contains("..", StringComparison.Ordinal)
            && !value.Any(char.IsControl);
    }

    private static HttpClient BuildDefaultClient()
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
    }

    private static HfArtworkPlan BuildDescriptor(
        string repoId,
        string revision,
        string declared,
        string? repositoryPath,
        HfArtworkSourceKind sourceKind,
        HfArtworkFetchPolicy fetchPolicy)
    {
        var sourceIdentity = sourceKind == HfArtworkSourceKind.HuggingFaceAuthorAvatar
            ? "author:" + new Uri(declared).AbsolutePath
            : repositoryPath ?? "social:" + new Uri(declared).AbsolutePath;
        var identity = string.Join('|', repoId.ToLowerInvariant(), revision.ToLowerInvariant(), sourceKind,
            sourceIdentity.ToLowerInvariant());
        var cacheKey = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        return new HfArtworkPlan(
            new HfArtworkDescriptor(repoId, revision, declared, repositoryPath, sourceKind, fetchPolicy, cacheKey),
            HfArtworkState.Loading, string.Empty,
            sourceKind == HfArtworkSourceKind.HuggingFaceAuthorAvatar ? AvatarHost : HubHost);
    }

    private static bool TryResolveRepositoryPath(
        string value,
        string repoId,
        string revision,
        IReadOnlyList<HfTreeEntry> tree,
        out string normalized)
    {
        normalized = string.Empty;
        if (!IsSafeRepositoryPath(value))
            return false;

        var candidate = value.Trim('/');
        var entry = tree.FirstOrDefault(item =>
            string.Equals(item.Path.Replace('\\', '/').Trim('/'), candidate, StringComparison.OrdinalIgnoreCase));
        if (entry is null)
            return false;
        normalized = entry.Path.Replace('\\', '/').Trim('/');
        return normalized.Length > 0 && IsImmutableRevision(revision) && IsRepoId(repoId);
    }

    private static bool IsSafeRepositoryPath(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.StartsWith('/') || value.Contains('\\')
            || value.Any(char.IsControl) || value.Contains('?', StringComparison.Ordinal)
            || value.Contains('#', StringComparison.Ordinal) || HasEncodedPathHazard(value))
            return false;

        var parts = value.Split('/');
        return parts.Length > 0 && parts.All(part => part.Length > 0 && part is not "." and not "..");
    }

    private static bool TryValidateSocialPath(string path) =>
        path.Length > 0 && IsSafeRepositoryPath(path);

    private static bool IsSafeAuthority(Uri uri)
    {
        if (!string.IsNullOrEmpty(uri.UserInfo) || uri.Port != 443 || uri.IsLoopback)
            return false;
        if (IPAddress.TryParse(uri.Host, out _))
            return false;
        return uri.Host.All(ch => ch < 128 && (char.IsLetterOrDigit(ch) || ch is '.' or '-'))
            && string.Equals(uri.Host, uri.DnsSafeHost, StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasEncodedPathHazard(Uri uri) =>
        HasEncodedPathHazard(uri.GetComponents(UriComponents.Path, UriFormat.UriEscaped));

    private static bool HasEncodedPathHazard(string value) =>
        value.Contains("%2f", StringComparison.OrdinalIgnoreCase)
        || value.Contains("%5c", StringComparison.OrdinalIgnoreCase)
        || value.Contains("%2e", StringComparison.OrdinalIgnoreCase);

    private static Uri BuildInitialUri(HfArtworkDescriptor descriptor)
    {
        if (descriptor.SourceKind == HfArtworkSourceKind.RepositoryFile)
            return new Uri(HuggingFaceClient.ResolveDownloadUrl(descriptor.RepoId, descriptor.RepositoryPath!, descriptor.RevisionSha));

        if (descriptor.SourceKind == HfArtworkSourceKind.HuggingFaceAuthorAvatar)
            return new Uri(descriptor.DeclaredValue);

        var social = new Uri(descriptor.DeclaredValue);
        return new Uri($"https://{HubHost}{social.AbsolutePath}");
    }

    private static bool IsFetchUriSafe(
        Uri uri,
        HfArtworkSourceKind sourceKind,
        bool isInitial,
        string? previousHost,
        out string host,
        out string failure)
    {
        host = uri.Host;
        failure = "unsafe_redirect";
        if (!uri.IsAbsoluteUri || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !IsSafeAuthorityForHost(uri))
        {
            failure = "unsafe_scheme_or_authority";
            return false;
        }

        var isHub = string.Equals(host, HubHost, StringComparison.OrdinalIgnoreCase);
        var isAuthorAvatar = string.Equals(host, AvatarHost, StringComparison.OrdinalIgnoreCase);
        var isDelivery = DeliveryHosts.Contains(host);
        if (isInitial && sourceKind == HfArtworkSourceKind.HuggingFaceAuthorAvatar && !isAuthorAvatar)
        {
            failure = "initial_avatar_host_not_allowed";
            return false;
        }
        if (isInitial && sourceKind != HfArtworkSourceKind.HuggingFaceAuthorAvatar && !isHub)
        {
            failure = "initial_host_not_hub";
            return false;
        }
        if (!isInitial && sourceKind == HfArtworkSourceKind.HuggingFaceAuthorAvatar
            && (!isAuthorAvatar || previousHost is null
                || !string.Equals(previousHost, AvatarHost, StringComparison.OrdinalIgnoreCase)))
        {
            failure = "avatar_redirect_host_changed";
            return false;
        }
        if (!isInitial && previousHost is not null
            && DeliveryHosts.Contains(previousHost)
            && !string.Equals(previousHost, host, StringComparison.OrdinalIgnoreCase))
        {
            failure = "delivery_origin_changed";
            return false;
        }
        if (!isHub && !isDelivery && !isAuthorAvatar)
        {
            failure = "redirect_host_not_allowed";
            return false;
        }
        if ((isHub || isAuthorAvatar) && !string.IsNullOrEmpty(uri.Query))
        {
            failure = "hub_redirect_query";
            return false;
        }
        if (!string.IsNullOrEmpty(uri.Fragment) || HasEncodedPathHazard(uri))
        {
            failure = "redirect_path_hazard";
            return false;
        }
        return true;
    }

    private static bool IsSafeAuthorityForHost(Uri uri) =>
        !string.IsNullOrEmpty(uri.Host)
        && string.IsNullOrEmpty(uri.UserInfo)
        && uri.Port == 443
        && !uri.IsLoopback
        && !IPAddress.TryParse(uri.Host, out _)
        && uri.Host.All(ch => ch < 128 && (char.IsLetterOrDigit(ch) || ch is '.' or '-'));

    private static bool TryValidateAuthorAvatarUrl(string? value, out Uri? validated)
    {
        validated = null;
        if (string.IsNullOrWhiteSpace(value)
            || !Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(uri.Host, AvatarHost, StringComparison.OrdinalIgnoreCase)
            || !IsSafeAuthorityForHost(uri)
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment)
            || uri.AbsolutePath == "/"
            || HasEncodedPathHazard(uri))
            return false;

        validated = uri;
        return true;
    }

    internal static string HostFor(HfArtworkSourceKind sourceKind) =>
        sourceKind == HfArtworkSourceKind.HuggingFaceAuthorAvatar ? AvatarHost : HubHost;

    private static bool IsRedirect(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private static HfArtworkResult Failure(
        HfArtworkDescriptor descriptor,
        HfArtworkState state,
        string code,
        string host) =>
        new(state, descriptor, null, null, 0, 0, 0, null, code, host);

    private static async Task<byte[]?> ReadBoundedAsync(
        Stream stream,
        int maxBytes,
        long? declaredLength,
        CancellationToken ct)
    {
        var rented = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            using var output = new MemoryStream();
            while (true)
            {
                var read = await stream.ReadAsync(rented.AsMemory(0, rented.Length), ct);
                if (read == 0)
                    break;
                if (output.Length > maxBytes - read)
                    return null;
                await output.WriteAsync(rented.AsMemory(0, read), ct);
            }

            if (declaredLength is { } length && output.Length != length)
                return null;
            return output.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private void Log(RuntimeLogLevel level, string message) =>
        _runtimeLogs?.Add(new RuntimeLogEntry(DateTime.UtcNow, level, RuntimeLogCategory.Network, message));
}

internal sealed record ArtworkImageInfo(int Width, int Height);
