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

public enum HfArtworkState
{
    Loading,
    Available,
    NoDeclaredArtwork,
    ExternalBlocked,
    Invalid,
    Unavailable
}

public enum HfArtworkSourceKind
{
    None,
    RepositoryFile,
    HuggingFaceSocialThumbnail,
    HuggingFaceAuthorAvatar
}

public enum HfArtworkFetchPolicy
{
    PinnedRepositoryRevision,
    HuggingFaceHostNoCredentials
}

public sealed record HfArtworkDescriptor(
    string RepoId,
    string RevisionSha,
    string DeclaredValue,
    string? RepositoryPath,
    HfArtworkSourceKind SourceKind,
    HfArtworkFetchPolicy FetchPolicy,
    string CacheKey);

public sealed record HfArtworkPlan(
    HfArtworkDescriptor? Descriptor,
    HfArtworkState State,
    string FailureCode,
    string Host);

public sealed record HfArtworkResult(
    HfArtworkState State,
    HfArtworkDescriptor? Descriptor,
    string? CachePath,
    string? MimeType,
    long ByteCount,
    int Width,
    int Height,
    string? ContentHash,
    string FailureCode,
    string Host,
    HfArtworkSourceKind SourceKind = HfArtworkSourceKind.None)
{
    public HfArtworkSourceKind EffectiveSourceKind => Descriptor?.SourceKind ?? SourceKind;

    public static HfArtworkResult Loading(HfArtworkDescriptor? descriptor = null) =>
        new(HfArtworkState.Loading, descriptor, null, null, 0, 0, 0, null, string.Empty, string.Empty);
}

public sealed record HfArtworkCacheInfo(long ByteCount, int EntryCount);
