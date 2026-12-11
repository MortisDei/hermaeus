using Hermaeus.Core.Models;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using Hermaeus.Core.Services;
using Hermaeus.Services;
using Hermaeus.Services.ProcessManagement;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Hermaeus.ViewModels;

public partial class ModelProfileItemViewModel : ObservableObject
{
    public static IReadOnlyList<string> KvCacheTypeOptions { get; } =
        ["f16", "bf16", "q8_0", "q5_1", "q5_0", "q4_1", "q4_0", "iq4_nl"];
    private readonly string _originalDisplayName;
    private readonly string _originalDescription;
    private readonly string _originalTagsText;
    private readonly double? _originalTemperature;
    private readonly int? _originalContextSize;
    private readonly string? _originalKvCacheType;
    private readonly bool? _originalPreserveReasoning;
    private readonly int? _originalMaxTokens;
    private readonly double? _originalTopP;
    private readonly int? _originalTopK;
    private readonly double? _originalMinP;
    private readonly double? _originalRepeatPenalty;
    private readonly double? _originalFrequencyPenalty;
    private readonly double? _originalPresencePenalty;
    private readonly bool _originalIsVisible;
    private readonly string _originalAvatar;
    private readonly bool _originalAutoManageCompanionAssets;

    public string ModelId { get; }
    public string RawName { get; }
    public string Provider { get; }
    public string SizeDisplay { get; }
    public string ModifiedDisplay { get; }
    public int? ProbedContextLength { get; }
    public bool IsRunning { get; }
    public string RunningLabel => IsRunning ? "Running" : "Not running";
    public string ContextWatermark => ProbedContextLength is { } n ? $"Detected: {n}" : "Default context";

    [ObservableProperty] private string _displayName;
    [ObservableProperty] private string _description;
    [ObservableProperty] private string _tagsText;
    [ObservableProperty] private double? _defaultTemperature;
    [ObservableProperty] private int? _defaultContextSize;
    [ObservableProperty] private string? _defaultKvCacheType;
    [ObservableProperty] private bool? _defaultPreserveReasoning;
    [ObservableProperty] private int? _defaultMaxTokens;
    [ObservableProperty] private double? _defaultTopP;
    [ObservableProperty] private int? _defaultTopK;
    [ObservableProperty] private double? _defaultMinP;
    [ObservableProperty] private double? _defaultRepeatPenalty;
    [ObservableProperty] private double? _defaultFrequencyPenalty;
    [ObservableProperty] private double? _defaultPresencePenalty;
    [ObservableProperty] private bool _isVisible;
    [ObservableProperty] private string _avatar;
    [ObservableProperty] private bool _autoManageCompanionAssets;
    [ObservableProperty] private HfArtworkState _artworkState = HfArtworkState.Unavailable;
    [ObservableProperty] private string? _artworkPath;
    [ObservableProperty] private string _artworkFailureCode = string.Empty;
    [ObservableProperty] private HfArtworkSourceKind _artworkSource;

    private GgufModelInfo? _ggufInfo;
    private ModelCatalogRole _catalogRole = ModelCatalogRole.Unknown;
    public ModelCatalogRole CatalogRole => _catalogRole;
    public string RoleLabel => _catalogRole switch
    {
        ModelCatalogRole.ChatGeneration => "Chat & Generation",
        ModelCatalogRole.Embedding => "Embeddings",
        ModelCatalogRole.Reranker => "Reranker",
        ModelCatalogRole.Companion => "Companion",
        _ => "Unknown role"
    };
    [ObservableProperty] private string _capabilityBadges = string.Empty;
    public string CompanionSearchText => string.Join(" ", Companions.Select(companion =>
        $"{companion.FileName} {companion.RoleLabel} {companion.StateLabel}"));
    public UiBoundCollection<ModelCompanionViewModel> Companions { get; } = [];
    public bool HasCompanionDetails => Companions.Count > 0;
    public bool HasUnknownCompanions => Companions.Any(companion => companion.StateLabel == "Unknown");
    public bool HasReviewableCompanions => Companions.Any(companion => companion.StateLabel is "Missing" or "Stale" or "Unknown");
    public string CompanionSummary => !HasCompanionDetails
        ? string.Empty
        : $"Companions: {string.Join(", ", Companions.GroupBy(c => c.StateLabel).OrderBy(g => g.Key).Select(g => $"{g.Count()} {g.Key.ToLowerInvariant()}"))}";

    public bool HasCustomAvatar => !string.IsNullOrWhiteSpace(Avatar);
    public bool HasArtworkForDisplay => !HasCustomAvatar && !string.IsNullOrWhiteSpace(ArtworkPath);
    public bool ShowArtworkFallback => !HasCustomAvatar && !HasArtworkForDisplay;
    public string ArtworkFallbackGlyph => _catalogRole switch
    {
        ModelCatalogRole.Embedding => "E",
        ModelCatalogRole.Reranker => "R",
        ModelCatalogRole.Companion => "C",
        _ => "AI"
    };
    public string ArtworkSourceLabel => ArtworkSource switch
    {
        HfArtworkSourceKind.RepositoryFile or HfArtworkSourceKind.HuggingFaceSocialThumbnail => "Repository-declared artwork",
        HfArtworkSourceKind.HuggingFaceAuthorAvatar => "Publisher avatar fallback",
        _ => "No artwork available"
    };
    public string ArtworkTooltip =>
        HasArtworkForDisplay
            ? $"{ArtworkSourceLabel} from Hugging Face: {RepoId}, revision {ArtworkRevision}."
            : HasCustomAvatar ? "Custom model avatar."
            : ArtworkState == HfArtworkState.NoDeclaredArtwork && ArtworkSource == HfArtworkSourceKind.None
                ? "No artwork is available for this Hugging Face repository."
                : ArtworkState == HfArtworkState.Unavailable && !string.IsNullOrWhiteSpace(ArtworkFailureCode)
                    ? $"Hugging Face artwork is unavailable ({ArtworkFailureCode})."
                    : "No verified repository artwork cached.";
    private string ArtworkRevision { get; set; } = string.Empty;

    [ObservableProperty] private bool _hasMissingCompanions;
    [ObservableProperty] private bool _hasStaleCompanions;
    [ObservableProperty] private bool _hasVerifiedCompanionReplacement;
    [ObservableProperty] private string _companionStatus = string.Empty;
    [ObservableProperty] private string _manualCompanionRepairLabel = string.Empty;

    public bool HasCompanionRepair => HasMissingCompanions || HasStaleCompanions;
    public bool CanReacquireCompanions => HasCompanionRepair && HasVerifiedCompanionReplacement;
    public bool RequiresManualCompanionRepair => HasCompanionRepair && !string.IsNullOrWhiteSpace(ManualCompanionRepairLabel);

    partial void OnHasMissingCompanionsChanged(bool value) => NotifyCompanionRepairState();
    partial void OnHasStaleCompanionsChanged(bool value) => NotifyCompanionRepairState();
    partial void OnHasVerifiedCompanionReplacementChanged(bool value) => NotifyCompanionRepairState();
    partial void OnManualCompanionRepairLabelChanged(string value) => NotifyCompanionRepairState();

    private void NotifyCompanionRepairState()
    {
        OnPropertyChanged(nameof(HasCompanionRepair));
        OnPropertyChanged(nameof(CanReacquireCompanions));
        OnPropertyChanged(nameof(RequiresManualCompanionRepair));
    }

    /// <summary>Per-item UI expansion state, not persisted (r13 02-model-library.md 2.1).</summary>
    [ObservableProperty] private bool _isExpanded;

    /// <summary>Summary of the stored LlamaTuneProfile for this model, e.g. "24/32 GPU
    /// layers, 8 threads"; empty when never tuned (r13 02-model-library.md 2.3).</summary>
    [ObservableProperty] private string _tuneSummary = string.Empty;

    private LlamaTuneProfile? _tuneProfile;
    [ObservableProperty] private int _tunedGpuLayers;
    [ObservableProperty] private int _tunedThreads;
    [ObservableProperty] private int _tunedContextSize;

    public bool HasTuneProfile => _tuneProfile is not null;
    public string TunedGpuLayersDisplay => _tuneProfile?.TotalLayers is int total
        ? $"{TunedGpuLayers}/{total} GPU layers"
        : $"{TunedGpuLayers} GPU layers";
    public string TuneProfileContextWatermark => _tuneProfile is null
        ? "No saved tune"
        : "Saved context";

    internal void SetTuneProfile(LlamaTuneProfile? profile)
    {
        _tuneProfile = profile;
        TunedGpuLayers = profile?.GpuLayers ?? 0;
        TunedThreads = profile?.Threads ?? 0;
        TunedContextSize = profile?.ContextSize ?? 0;
        OnPropertyChanged(nameof(HasTuneProfile));
        OnPropertyChanged(nameof(TunedGpuLayersDisplay));
        OnPropertyChanged(nameof(TuneProfileContextWatermark));
    }

    internal void ApplyTuneProfileChanges()
    {
        if (_tuneProfile is null)
            return;
        if (TunedThreads < 1 || TunedContextSize < 128)
            throw new InvalidOperationException("A saved tune profile needs at least 1 thread and 128 context tokens.");

        _tuneProfile.GpuLayers = TunedGpuLayers;
        _tuneProfile.Threads = TunedThreads;
        _tuneProfile.ContextSize = TunedContextSize;
        _tuneProfile.TunedAtUtc = DateTime.UtcNow;
    }

    /// <summary>
    /// The card shows this summary directly so a tuned model's effective
    /// runtime profile is visible without opening the configuration flyout.
    /// </summary>
    public string AutoTuneTooltip => string.IsNullOrWhiteSpace(TuneSummary)
        ? AutoTuneExplanation
        : $"{AutoTuneExplanation}\n\nCurrent tune: {TuneSummary}";

    private const string AutoTuneExplanation =
        "Probes GPU layer counts against the first configured managed llama-server executable "
        + "and saves the result to the shared tune-profile store.";

    partial void OnTuneSummaryChanged(string value) => OnPropertyChanged(nameof(AutoTuneTooltip));

    [ObservableProperty] private bool _isTuning;

    /// <summary>Only rows discovered from disk (not reported live by a running provider) can
    /// be probed by Auto tune (r13 02-model-library.md 2.3). A running
    /// llama-server can report the local GGUF by its path while retaining the
    /// llama.cpp provider tag, so the path is part of the identity check too.</summary>
    public bool IsLocalGguf => Provider == "local GGUF"
        || (ModelId.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) && File.Exists(ModelId));

    [ObservableProperty] private ModelFitTier _fitTier = ModelFitTier.Unknown;
    [ObservableProperty] private string _fitReason = string.Empty;

    /// <summary>Short chip text; empty for Unknown so the UI renders nothing rather than
    /// guessing (r13 02-model-library.md 2.5).</summary>
    public string FitLabel => ModelFitEstimator.Label(FitTier);

    partial void OnFitTierChanged(ModelFitTier value) => OnPropertyChanged(nameof(FitLabel));

    // ── r13 03-hugging-face.md: provenance/update state ───────────────────────────────────
    [ObservableProperty] private string _repoId = string.Empty;

    /// <summary>
    /// r29 doc 02 2.1: where this model came from, derived rather than bound
    /// straight to <see cref="RepoId"/>, so a second download provider is a new
    /// enum value instead of a new binding in the tile template.
    /// </summary>
    public ModelSourceKind SourceKind =>
        !string.IsNullOrWhiteSpace(RepoId) ? ModelSourceKind.HuggingFace
        : IsLocalGguf ? ModelSourceKind.LocalFile
        : ModelSourceKind.Unknown;

    /// <summary>Stable display text for the source badge. Never model-written.</summary>
    public string SourceLabel => SourceKind switch
    {
        ModelSourceKind.HuggingFace => "Hugging Face",
        ModelSourceKind.LocalFile => "Local file",
        _ => string.Empty
    };

    /// <summary>Short badge text; the tile has no room for the full label.</summary>
    public string SourceBadgeText => SourceKind switch
    {
        ModelSourceKind.HuggingFace => "HF",
        ModelSourceKind.LocalFile => "Local",
        _ => string.Empty
    };

    /// <summary>
    /// For Hugging Face the repo id itself is more useful than the words
    /// "Hugging Face", which the badge already carries.
    /// </summary>
    public string SourceTooltip =>
        SourceKind == ModelSourceKind.HuggingFace && !string.IsNullOrWhiteSpace(RepoId)
            ? $"Downloaded from Hugging Face: {RepoId}"
            : SourceLabel;

    public bool HasKnownSource => SourceKind != ModelSourceKind.Unknown;

    /// <summary>
    /// RepoId is populated by an async manifest refresh after the row already
    /// exists, and again after a repo link, so the badge has to be told.
    /// </summary>
    partial void OnRepoIdChanged(string value)
    {
        OnPropertyChanged(nameof(HasRepoLink));
        OnPropertyChanged(nameof(SourceKind));
        OnPropertyChanged(nameof(SourceLabel));
        OnPropertyChanged(nameof(SourceBadgeText));
        OnPropertyChanged(nameof(SourceTooltip));
        OnPropertyChanged(nameof(HasKnownSource));
    }
    partial void OnAvatarChanged(string value)
    {
        OnPropertyChanged(nameof(HasCustomAvatar));
        OnPropertyChanged(nameof(HasArtworkForDisplay));
        OnPropertyChanged(nameof(ShowArtworkFallback));
        OnPropertyChanged(nameof(ArtworkTooltip));
    }

    public void ApplyArtwork(
        string? path,
        HfArtworkState state,
        string failureCode,
        string revisionSha = "",
        HfArtworkSourceKind source = HfArtworkSourceKind.None)
    {
        ArtworkPath = path;
        ArtworkState = state;
        ArtworkFailureCode = failureCode;
        ArtworkRevision = revisionSha;
        ArtworkSource = source;
        OnPropertyChanged(nameof(HasArtworkForDisplay));
        OnPropertyChanged(nameof(ArtworkSourceLabel));
        OnPropertyChanged(nameof(ArtworkTooltip));
    }

    partial void OnArtworkPathChanged(string? value)
    {
        OnPropertyChanged(nameof(HasArtworkForDisplay));
        OnPropertyChanged(nameof(ShowArtworkFallback));
        OnPropertyChanged(nameof(ArtworkTooltip));
    }

    partial void OnArtworkStateChanged(HfArtworkState value) => OnPropertyChanged(nameof(ArtworkTooltip));
    partial void OnArtworkSourceChanged(HfArtworkSourceKind value)
    {
        OnPropertyChanged(nameof(ArtworkSourceLabel));
        OnPropertyChanged(nameof(ArtworkTooltip));
    }
    [ObservableProperty] private ModelUpdateStatus _updateStatus = ModelUpdateStatus.NotLinked;
    [ObservableProperty] private bool _isCheckingUpdate;
    [ObservableProperty] private bool _isUpdating;
    [ObservableProperty] private bool _retuneRecommended;

    public bool HasRepoLink => !string.IsNullOrWhiteSpace(RepoId);

    public string CatalogSearchText => $"{RoleLabel} {CapabilityBadges} {CompanionSearchText}";

    public void ApplyCatalogClassification(
        ModelCatalogRole role,
        GgufModelInfo? info,
        ModelManifestEntry? manifest)
    {
        _catalogRole = role;
        _ggufInfo = info;
        RebuildCapabilityBadges(manifest);
        ApplyCompanionDetails(manifest);
        OnPropertyChanged(nameof(CatalogRole));
        OnPropertyChanged(nameof(RoleLabel));
        OnPropertyChanged(nameof(ArtworkFallbackGlyph));
        OnPropertyChanged(nameof(CatalogSearchText));
    }

    public void ApplyCompanionDetails(ModelManifestEntry? manifest)
    {
        Companions.Clear();
        if (manifest is not null)
        {
            foreach (var companion in manifest.Companions.Where(c => !string.IsNullOrWhiteSpace(c.LocalFilePath)))
                Companions.Add(new ModelCompanionViewModel(companion, ModelId));
        }

        OnPropertyChanged(nameof(HasCompanionDetails));
        OnPropertyChanged(nameof(HasUnknownCompanions));
        OnPropertyChanged(nameof(HasReviewableCompanions));
        OnPropertyChanged(nameof(CompanionSummary));
        OnPropertyChanged(nameof(CompanionSearchText));
        OnPropertyChanged(nameof(CatalogSearchText));
    }

    private void RebuildCapabilityBadges(ModelManifestEntry? manifest)
    {
        var badges = new List<string>();
        if (_ggufInfo?.ExpertCount is > 0 || _ggufInfo?.GeneralType.Contains("moe", StringComparison.OrdinalIgnoreCase) == true)
            badges.Add("MoE");
        if (_ggufInfo?.NextnPredictLayers is > 0 || manifest?.Companions.Any(c =>
                string.Equals(c.Role, "draft_head", StringComparison.OrdinalIgnoreCase)) == true)
            badges.Add("MTP");
        if (_ggufInfo?.NextnPredictLayers is > 0)
            badges.Add("Draft");
        if (manifest?.Companions.Any(c => string.Equals(c.Role, "projector", StringComparison.OrdinalIgnoreCase)) == true
            || IsKnownVisionArchitecture(_ggufInfo?.Architecture))
            badges.Add("Vision / Projector");
        if (_catalogRole == ModelCatalogRole.Embedding)
            badges.Add("Embedding");
        if (_catalogRole == ModelCatalogRole.Reranker)
            badges.Add("Reranker");
        CapabilityBadges = string.Join(" · ", badges.Distinct(StringComparer.Ordinal));
    }

    private static bool IsKnownVisionArchitecture(string? architecture) =>
        architecture?.Trim().ToLowerInvariant() is
            "gemma3" or "gemma4" or "llama4" or "qwen2vl" or "qwen2_5_vl"
            or "qwen2.5_vl" or "mllama" or "pixtral" or "minicpmv"
            or "internvl" or "smolvlm" or "molmo" or "phi3v";

    /// <summary>Empty for NotLinked/CheckFailed so the UI shows nothing rather than a
    /// permanently-stuck error chip; CheckFailed is surfaced via the page-level status line
    /// instead (r13 03-hugging-face.md 3.2).</summary>
    public string UpdateLabel => UpdateStatus switch
    {
        ModelUpdateStatus.UpToDate => "Up to date",
        ModelUpdateStatus.UpdateAvailable => "Update available",
        ModelUpdateStatus.NoLongerPublished => "No longer published",
        _ => string.Empty
    };

    partial void OnUpdateStatusChanged(ModelUpdateStatus value) => OnPropertyChanged(nameof(UpdateLabel));

    public ModelProfileItemViewModel(LlmModel model, ModelProfile profile, bool isRunning = false)
    {
        ModelId = model.Id;
        RawName = model.Name;
        Provider = model.Provider;
        SizeDisplay = model.SizeDisplay;
        ModifiedDisplay = model.ModifiedAt?.ToString("d MMM yyyy") ?? string.Empty;
        ProbedContextLength = model.ProbedContextLength;
        IsRunning = isRunning;
        _displayName = profile.DisplayName;
        _description = profile.Description;
        _tagsText = string.Join(", ", profile.Tags);
        _defaultTemperature = profile.DefaultTemperature;
        _defaultContextSize = profile.DefaultContextSize;
        _defaultKvCacheType = profile.DefaultKvCacheType;
        _defaultPreserveReasoning = profile.DefaultPreserveReasoning;
        _defaultMaxTokens = profile.DefaultMaxTokens;
        _defaultTopP = profile.DefaultTopP;
        _defaultTopK = profile.DefaultTopK;
        _defaultMinP = profile.DefaultMinP;
        _defaultRepeatPenalty = profile.DefaultRepeatPenalty;
        _defaultFrequencyPenalty = profile.DefaultFrequencyPenalty;
        _defaultPresencePenalty = profile.DefaultPresencePenalty;
        _isVisible = profile.IsVisible;
        _avatar = profile.Avatar;
        _autoManageCompanionAssets = profile.AutoManageCompanionAssets;

        _originalDisplayName = DisplayName;
        _originalDescription = Description;
        _originalTagsText = TagsText;
        _originalTemperature = DefaultTemperature;
        _originalContextSize = DefaultContextSize;
        _originalKvCacheType = DefaultKvCacheType;
        _originalPreserveReasoning = DefaultPreserveReasoning;
        _originalMaxTokens = DefaultMaxTokens;
        _originalTopP = DefaultTopP;
        _originalTopK = DefaultTopK;
        _originalMinP = DefaultMinP;
        _originalRepeatPenalty = DefaultRepeatPenalty;
        _originalFrequencyPenalty = DefaultFrequencyPenalty;
        _originalPresencePenalty = DefaultPresencePenalty;
        _originalIsVisible = IsVisible;
        _originalAvatar = Avatar;
        _originalAutoManageCompanionAssets = AutoManageCompanionAssets;
    }

    public string EffectiveName
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(DisplayName))
                return DisplayName.Trim();
            if (!string.IsNullOrWhiteSpace(RawName))
                return RawName.Trim();
            try
            {
                var fileName = Path.GetFileNameWithoutExtension(ModelId);
                return string.IsNullOrWhiteSpace(fileName)
                    ? string.IsNullOrWhiteSpace(ModelId) ? "selected model" : ModelId
                    : fileName;
            }
            catch (ArgumentException)
            {
                return string.IsNullOrWhiteSpace(ModelId) ? "selected model" : ModelId;
            }
        }
    }
    public string TagsDisplay => string.Join("  ", Tags);

    public ModelProfile ToProfile() => new()
    {
        ModelId = ModelId,
        DisplayName = DisplayName,
        Description = Description,
        Tags = Tags,
        DefaultTemperature = DefaultTemperature,
        DefaultContextSize = DefaultContextSize,
        DefaultKvCacheType = DefaultKvCacheType,
        DefaultPreserveReasoning = DefaultPreserveReasoning,
        DefaultMaxTokens = DefaultMaxTokens,
        DefaultTopP = DefaultTopP,
        DefaultTopK = DefaultTopK,
        DefaultMinP = DefaultMinP,
        DefaultRepeatPenalty = DefaultRepeatPenalty,
        DefaultFrequencyPenalty = DefaultFrequencyPenalty,
        DefaultPresencePenalty = DefaultPresencePenalty,
        Backend = Provider,
        IsVisible = IsVisible,
        Avatar = Avatar,
        AutoManageCompanionAssets = AutoManageCompanionAssets
    };

    public void ApplySavedState()
    {
        OnPropertyChanged(nameof(EffectiveName));
        OnPropertyChanged(nameof(TagsDisplay));
    }

    public void Reset()
    {
        DisplayName = string.Empty;
        Description = string.Empty;
        TagsText = string.Empty;
        DefaultTemperature = null;
        DefaultContextSize = null;
        DefaultKvCacheType = null;
        DefaultPreserveReasoning = null;
        DefaultMaxTokens = null;
        DefaultTopP = null;
        DefaultTopK = null;
        DefaultMinP = null;
        DefaultRepeatPenalty = null;
        DefaultFrequencyPenalty = null;
        DefaultPresencePenalty = null;
        IsVisible = true;
        Avatar = string.Empty;
        AutoManageCompanionAssets = true;
        ApplySavedState();
    }

    public void Revert()
    {
        DisplayName = _originalDisplayName;
        Description = _originalDescription;
        TagsText = _originalTagsText;
        DefaultTemperature = _originalTemperature;
        DefaultContextSize = _originalContextSize;
        DefaultKvCacheType = _originalKvCacheType;
        DefaultPreserveReasoning = _originalPreserveReasoning;
        DefaultMaxTokens = _originalMaxTokens;
        DefaultTopP = _originalTopP;
        DefaultTopK = _originalTopK;
        DefaultMinP = _originalMinP;
        DefaultRepeatPenalty = _originalRepeatPenalty;
        DefaultFrequencyPenalty = _originalFrequencyPenalty;
        DefaultPresencePenalty = _originalPresencePenalty;
        IsVisible = _originalIsVisible;
        Avatar = _originalAvatar;
        AutoManageCompanionAssets = _originalAutoManageCompanionAssets;
        ApplySavedState();
    }

    private List<string> Tags => TagsText
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Where(t => t.Length > 0)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Order(StringComparer.OrdinalIgnoreCase)
        .ToList();

    partial void OnDisplayNameChanged(string value) => OnPropertyChanged(nameof(EffectiveName));
    partial void OnTagsTextChanged(string value) => OnPropertyChanged(nameof(TagsDisplay));
}
