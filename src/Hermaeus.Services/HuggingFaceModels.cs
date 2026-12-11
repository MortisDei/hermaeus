using System.Security.Cryptography;
using System.Text.Json;
using System.Net.Http.Headers;

namespace Hermaeus.Services;

public sealed record HfModelCard(
    string Sha,
    DateTimeOffset? LastModified,
    string? License,
    long? Downloads,
    string? Thumbnail = null,
    string? Author = null);

public sealed record HfTreeEntry(string Path, long? SizeBytes, string? LfsSha256, string Revision = "");

/// <summary>Explicit source mapping between a model file and a compatible companion.</summary>
public sealed record HfCompanionDeclaration(
    string ModelPath,
    string CompanionPath,
    ModelFileRole Role,
    HfCompanionEvidence Evidence = HfCompanionEvidence.ExplicitManifest,
    string EvidenceDetail = "")
{
    public bool AutoSelect => Evidence != HfCompanionEvidence.ReviewRequired;
}

public enum HfCompanionEvidence
{
    ExplicitManifest,
    VerifiedGgufMetadata,
    ReviewRequired
}

public sealed record HfSearchResult(string RepoId, long Downloads);
