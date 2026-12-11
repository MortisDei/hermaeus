using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Hermaeus.Services.ProcessManagement;

namespace Hermaeus.Services;

public sealed class LabRecipeService : ILabRecipeService
{
    private readonly LocalModelCapabilityService _capabilities;
    private readonly LabRecipeRunner _runner;
    private readonly ModelManifestStore _manifest;

    public LabRecipeService(LocalModelCapabilityService capabilities, LabRecipeRunner runner,
        ModelManifestStore manifest)
    {
        _capabilities = capabilities;
        _runner = runner;
        _manifest = manifest;
    }

    public async Task<IReadOnlyList<LabRecipePlan>> InspectAsync(ServerConfig source, CancellationToken ct = default)
    {
        var sourceReadiness = ReadSourceReadiness(source);
        if (sourceReadiness is not null)
            return BuildUnavailablePlans(source, sourceReadiness);

        var capabilities = await _capabilities.ProbeAsync(source.ModelPath, source.ExecutablePath, ct: ct);
        var observations = capabilities.Observations ?? [];
        var gguf = GgufMetadataReader.TryRead(source.ModelPath);
        var draftPath = source.Speculative?.DraftModelPath ?? string.Empty;
        var draftGguf = GgufMetadataReader.TryRead(draftPath);
        var targetIdentity = await ProvenIdentityAsync(source.ModelPath, gguf, ct);
        var draftIdentity = await ProvenIdentityAsync(draftPath, draftGguf, ct);
        return Enum.GetValues<LabRecipeKind>()
            .Select(kind => LabRecipeCatalog.Build(kind, source, observations, gguf, draftGguf,
                targetIdentity, draftIdentity))
            .Select(plan => LabRecipeCatalog.ReconcileBaselineAvailability(plan, source, gguf))
            .ToArray();
    }

    private static IReadOnlyList<LabRecipePlan> BuildUnavailablePlans(ServerConfig source, string detail) =>
        Enum.GetValues<LabRecipeKind>()
            .Select(kind => BuildUnavailablePlan(kind, source, detail))
            .ToArray();

    private static LabRecipePlan BuildUnavailablePlan(LabRecipeKind kind, ServerConfig source, string detail)
    {
        var baseline = LabConfigurationMapper.FromServer(source, "baseline", "Baseline");
        var placeholder = baseline with { Id = "unavailable-placeholder", Label = "Unavailable placeholder" };
        return new LabRecipePlan(
            $"{kind.ToString().ToLowerInvariant()}-unavailable",
            kind.ToString(),
            kind,
            CapabilityState.Unavailable,
            detail,
            baseline,
            [placeholder],
            2,
            false,
            [],
            ["prompt.tokens_per_second", "decode.tokens_per_second", "ttft.milliseconds"],
            LabCorrectnessRequirement.ExactEquivalence);
    }

    /// <summary>
    /// Lab inspection is a production path, not a catalogue-only operation.
    /// Do this readiness check before capability, GGUF, or runtime identity
    /// services see a configured path so an empty or missing Services value is
    /// rendered as an actionable unavailable recipe instead of reaching
    /// <see cref="FileInfo"/> or process probing with an empty path.
    /// </summary>
    private static string? ReadSourceReadiness(ServerConfig source)
    {
        if (string.IsNullOrWhiteSpace(source.ModelPath))
            return "Select an existing Chat .gguf model in Services before inspecting Lab recipes.";

        if (!File.Exists(source.ModelPath.Trim()))
            return "The selected Chat model is missing. Choose an existing .gguf model in Services before inspecting Lab recipes.";

        if (string.IsNullOrWhiteSpace(source.ExecutablePath))
            return "Select a llama-server executable in Services before inspecting Lab recipes.";

        return ExecutableResolver.Resolve(source.ExecutablePath, "llama-server").Success
            ? null
            : "The selected llama-server executable is not resolvable. Configure or install llama.cpp in Services before inspecting Lab recipes.";
    }

    public async Task<LabRunSnapshot> RunAsync(LabRecipePlan plan, ServerConfig source,
        string prompt, CancellationToken ct = default, IProgress<LabRunProgress>? progress = null)
    {
        if (string.IsNullOrWhiteSpace(prompt) || prompt.Length > 4096)
            throw new InvalidOperationException("A Lab recipe prompt must contain 1 to 4,096 characters.");
        var currentPlan = (await InspectAsync(source, ct)).SingleOrDefault(item => item.Id == plan.Id)
            ?? throw new InvalidOperationException("The selected Lab recipe is no longer available.");
        if (currentPlan.Availability != CapabilityState.Available)
            throw new InvalidOperationException($"Recipe {currentPlan.Label} is {currentPlan.Availability}: {currentPlan.AvailabilityDetail}");
        if (LabCanonicalJson.Hash(LabCanonicalJson.Serialize(currentPlan))
            != LabCanonicalJson.Hash(LabCanonicalJson.Serialize(plan)))
            throw new InvalidOperationException("The recipe capability, asset identity, or baseline changed after inspection. Inspect it again.");
        var capabilities = await _capabilities.ProbeAsync(source.ModelPath, source.ExecutablePath, ct: ct);
        return await _runner.RunAsync(currentPlan, source, capabilities, prompt, ct, progress);
    }

    private async Task<ModelIdentityV2?> ProvenIdentityAsync(string path, GgufModelInfo? gguf, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var manifest = await _manifest.FindAsync(path, ct);
        if (manifest is null || string.IsNullOrWhiteSpace(manifest.Sha256)) return null;
        var manifestIdentity = string.Join(':', manifest.RepoId, manifest.RevisionSha, manifest.RepoFile);
        return RuntimeIdentityFactory.CreateModelIdentity(path, gguf, manifest.Sha256, manifestIdentity);
    }
}
