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

public sealed partial class HfRepoResultViewModel : ObservableObject
{
    public string RepoId { get; }
    public long Downloads { get; }
    [ObservableProperty] private string _revisionSha = string.Empty;
    [ObservableProperty] private string _license = string.Empty;
    [ObservableProperty] private HfArtworkState _artworkState = HfArtworkState.NoDeclaredArtwork;
    [ObservableProperty] private string? _artworkPath;
    [ObservableProperty] private string _artworkFailureCode = string.Empty;
    [ObservableProperty] private HfArtworkSourceKind _artworkSource;

    public bool HasArtwork => !string.IsNullOrWhiteSpace(ArtworkPath);
    public string ArtworkSourceLabel => ArtworkSource switch
    {
        HfArtworkSourceKind.RepositoryFile or HfArtworkSourceKind.HuggingFaceSocialThumbnail => "Repository-declared artwork",
        HfArtworkSourceKind.HuggingFaceAuthorAvatar => "Publisher avatar fallback",
        _ => "No artwork available"
    };
    public string ArtworkTooltip =>
        HasArtwork
            ? $"{ArtworkSourceLabel} from Hugging Face: {RepoId}, revision {RevisionSha}."
            : $"{ArtworkSourceLabel}: {ArtworkState}.";

    public HfRepoResultViewModel(string repoId, long downloads)
    {
        RepoId = repoId;
        Downloads = downloads;
    }

    public void SetArtworkLoading()
    {
        ArtworkPath = null;
        ArtworkState = HfArtworkState.Loading;
        ArtworkFailureCode = string.Empty;
        ArtworkSource = HfArtworkSourceKind.None;
    }

    public void ApplyArtwork(HfArtworkResult result)
    {
        ArtworkPath = result.CachePath;
        ArtworkState = result.State;
        ArtworkFailureCode = result.FailureCode;
        ArtworkSource = result.EffectiveSourceKind;
        OnPropertyChanged(nameof(HasArtwork));
        OnPropertyChanged(nameof(ArtworkSourceLabel));
        OnPropertyChanged(nameof(ArtworkTooltip));
    }

    public void ApplyArtwork(string? path, HfArtworkState state, HfArtworkSourceKind source = HfArtworkSourceKind.None)
    {
        ArtworkPath = path;
        ArtworkState = state;
        ArtworkSource = source;
    }

    partial void OnArtworkPathChanged(string? value)
    {
        OnPropertyChanged(nameof(HasArtwork));
        OnPropertyChanged(nameof(ArtworkTooltip));
    }

    partial void OnArtworkStateChanged(HfArtworkState value) => OnPropertyChanged(nameof(ArtworkTooltip));
    partial void OnArtworkSourceChanged(HfArtworkSourceKind value)
    {
        OnPropertyChanged(nameof(ArtworkSourceLabel));
        OnPropertyChanged(nameof(ArtworkTooltip));
    }
}

public enum HfDownloadState { NotDownloaded, Partial, Downloaded, Downloading }

public sealed partial class HfFileResultViewModel : ObservableObject
{
    public string RepoId { get; }
    public string Path { get; }
    public string RevisionSha { get; private set; }
    public string FileName => System.IO.Path.GetFileName(Path);
    public long? SizeBytes { get; }
    public string? LfsSha256 { get; }
    public string SizeDisplay => SizeBytes is { } s ? SystemInfoService.FormatBytes(s) : string.Empty;
    [ObservableProperty] private ModelFitTier _fitTier;
    [ObservableProperty] private string _fitReason;
    public string FitLabel => ModelFitEstimator.Label(FitTier);

    [ObservableProperty] private bool _isChecking;
    public string CheckingLabel => IsChecking ? "Checking compatibility…" : string.Empty;
    public bool CanDownload => !IsChecking && DownloadState == HfDownloadState.NotDownloaded;

    [ObservableProperty] private bool _isDownloading;
    [ObservableProperty] private double _downloadPercent;
    [ObservableProperty] private HfDownloadState _downloadState = HfDownloadState.NotDownloaded;
    [ObservableProperty] private HfArtworkState _artworkState = HfArtworkState.NoDeclaredArtwork;
    [ObservableProperty] private string? _artworkPath;
    [ObservableProperty] private HfArtworkSourceKind _artworkSource;
    public string DownloadStateLabel => DownloadState switch
    {
        HfDownloadState.Downloaded => "On disk",
        HfDownloadState.Partial => "Complete set",
        HfDownloadState.Downloading => $"Downloading {DownloadPercent:F0}%",
        _ => "Download"
    };
    public bool HasArtwork => !string.IsNullOrWhiteSpace(ArtworkPath);
    public string ArtworkSourceLabel => ArtworkSource switch
    {
        HfArtworkSourceKind.RepositoryFile or HfArtworkSourceKind.HuggingFaceSocialThumbnail => "Repository-declared artwork",
        HfArtworkSourceKind.HuggingFaceAuthorAvatar => "Publisher avatar fallback",
        _ => "No artwork available"
    };
    public string ArtworkTooltip =>
        HasArtwork
            ? $"{ArtworkSourceLabel} from Hugging Face: {RepoId}, revision {RevisionSha}."
            : $"{ArtworkSourceLabel}: {ArtworkState}.";
    partial void OnDownloadStateChanged(HfDownloadState value)
    {
        OnPropertyChanged(nameof(DownloadStateLabel));
        OnPropertyChanged(nameof(CanDownload));
    }
    partial void OnDownloadPercentChanged(double value) => OnPropertyChanged(nameof(DownloadStateLabel));
    partial void OnIsCheckingChanged(bool value)
    {
        OnPropertyChanged(nameof(CheckingLabel));
        OnPropertyChanged(nameof(CanDownload));
    }

    // ── r27 04-models-arrive-complete.md 4.1: a model is a file set ─────────

    /// <summary>Every file this download will fetch, resolved from the repository tree.</summary>
    public ModelFileSet FileSet { get; private set; }

    /// <summary>Shards are not a checkbox: a partial shard set is a model that does not load.</summary>
    public bool IsSharded => FileSet.IsSharded;

    public bool HasProjector => FileSet.Entries.Any(e => e.Role == ModelFileRole.Projector);
    public bool HasDraftHead => FileSet.Entries.Any(e => e.Role == ModelFileRole.DraftHead);
    public bool HasCompanions => HasProjector || HasDraftHead;

    public string CompanionSizeDisplay
    {
        get
        {
            var bytes = FileSet.Optional.Sum(e => e.SizeBytes ?? 0);
            return bytes > 0 ? $"{SystemInfoService.FormatBytes(bytes)} additional" : "size unknown";
        }
    }

    public bool HasReviewRequiredCompanions => FileSet.Entries.Any(e =>
        (e.Role is ModelFileRole.Projector or ModelFileRole.DraftHead) && !e.SelectedByDefault);
    public string ProjectorSelectionLabel => $"Vision projector ({CompanionSize(ModelFileRole.Projector)})";
    public string DraftHeadSelectionLabel => $"MTP draft head ({CompanionSize(ModelFileRole.DraftHead)})";
    public string CompanionReviewLabel
    {
        get
        {
            if (!HasReviewRequiredCompanions)
                return string.Empty;

            var names = FileSet.Entries
                .Where(e => (e.Role is ModelFileRole.Projector or ModelFileRole.DraftHead) && !e.SelectedByDefault)
                .Select(e => e.FileName)
                .Distinct(StringComparer.OrdinalIgnoreCase);
            return $"Review required before selecting: {string.Join(", ", names)}";
        }
    }

    private string CompanionSize(ModelFileRole role)
    {
        var bytes = FileSet.Entries.Where(e => e.Role == role).Sum(e => e.SizeBytes ?? 0);
        return bytes > 0 ? SystemInfoService.FormatBytes(bytes) : "size unknown";
    }

    /// <summary>Offered, on by default. A multimodal model without its projector quietly cannot see.</summary>
    [ObservableProperty] private bool _includeProjector = true;

    /// <summary>Offered, on by default. This is the file doc 03's speculative decoding needs.</summary>
    [ObservableProperty] private bool _includeDraftHead = true;

    public string SetSummary
    {
        get
        {
            var parts = new List<string>();
            var modelFiles = FileSet.Entries.Count(e => e.Role is ModelFileRole.Model or ModelFileRole.Shard);
            if (modelFiles > 1)
                parts.Add($"{modelFiles} shards");
            if (HasProjector)
                parts.Add("projector");
            if (HasDraftHead)
                parts.Add("MTP draft head");
            if (HasCompanions)
                parts.Add($"companions {CompanionSizeDisplay}");
            return parts.Count == 0 ? string.Empty : $"Set: {string.Join(", ", parts)}, {SystemInfoService.FormatBytes(SelectedBytes)} selected";
        }
    }

    /// <summary>Total size of what is currently ticked, so the number on screen is the number that downloads.</summary>
    public long SelectedBytes => SelectedEntries().Sum(e => e.SizeBytes ?? 0);

    public void UpdateDownloadState(string modelsDirectory, IReadOnlyList<ModelManifestEntry> manifest)
    {
        if (IsDownloading) { DownloadState = HfDownloadState.Downloading; return; }
        var selected = SelectedEntries();
        var paths = selected.Select(e => HuggingFaceBrowserSupport.PlanDestination(modelsDirectory, e.RepoPath, RepoId).DestinationPath).ToList();
        var present = paths.Count(p => File.Exists(p));
        DownloadState = present == paths.Count
            ? HfDownloadState.Downloaded
            : present > 0 ? HfDownloadState.Partial : HfDownloadState.NotDownloaded;
    }

    public IReadOnlyList<ModelFileSetEntry> SelectedEntries() =>
    [
        .. FileSet.Entries.Where(e => e.Required
            || (e.Role == ModelFileRole.Projector && IncludeProjector)
            || (e.Role == ModelFileRole.DraftHead && IncludeDraftHead))
    ];

    partial void OnIncludeProjectorChanged(bool value) => OnPropertyChanged(nameof(SetSummary));
    partial void OnIncludeDraftHeadChanged(bool value) => OnPropertyChanged(nameof(SetSummary));

    public HfFileResultViewModel(
        string repoId,
        string path,
        long? sizeBytes,
        string? lfsSha256,
        ModelFitTier fitTier,
        string fitReason,
        ModelFileSet? fileSet = null,
        string revisionSha = "")
    {
        RepoId = repoId;
        Path = path;
        RevisionSha = revisionSha;
        SizeBytes = sizeBytes;
        LfsSha256 = lfsSha256;
        FitTier = fitTier;
        FitReason = fitReason;
        FileSet = fileSet ?? new ModelFileSet(repoId, [new ModelFileSetEntry(path, sizeBytes, lfsSha256, ModelFileRole.Model, true, true)]);
        IncludeProjector = FileSet.Entries.Any(e => e.Role == ModelFileRole.Projector)
            && FileSet.Entries.Where(e => e.Role == ModelFileRole.Projector).All(e => e.SelectedByDefault);
        IncludeDraftHead = FileSet.Entries.Any(e => e.Role == ModelFileRole.DraftHead)
            && FileSet.Entries.Where(e => e.Role == ModelFileRole.DraftHead).All(e => e.SelectedByDefault);
    }

    public void ApplyResolvedDetails(
        ModelFileSet fileSet,
        ModelFitTier fitTier,
        string fitReason,
        string revisionSha,
        string modelsDirectory,
        IReadOnlyList<ModelManifestEntry> manifest)
    {
        FileSet = fileSet;
        FitTier = fitTier;
        FitReason = fitReason;
        RevisionSha = revisionSha;
        IncludeProjector = FileSet.Entries.Any(e => e.Role == ModelFileRole.Projector)
            && FileSet.Entries.Where(e => e.Role == ModelFileRole.Projector).All(e => e.SelectedByDefault);
        IncludeDraftHead = FileSet.Entries.Any(e => e.Role == ModelFileRole.DraftHead)
            && FileSet.Entries.Where(e => e.Role == ModelFileRole.DraftHead).All(e => e.SelectedByDefault);
        IsChecking = false;
        OnPropertyChanged(nameof(FitLabel));
        NotifyResolvedSetChanged();
        UpdateDownloadState(modelsDirectory, manifest);
    }

    public void MarkCheckUnavailable(string? error)
    {
        FitTier = ModelFitTier.Unknown;
        FitReason = string.IsNullOrWhiteSpace(error)
            ? "Compatibility check unavailable."
            : $"Compatibility check unavailable: {error}";
        IsChecking = false;
        OnPropertyChanged(nameof(FitLabel));
    }

    public void ApplyArtwork(HfArtworkResult result)
    {
        ArtworkPath = result.CachePath;
        ArtworkState = result.State;
        ArtworkSource = result.EffectiveSourceKind;
        OnPropertyChanged(nameof(HasArtwork));
        OnPropertyChanged(nameof(ArtworkSourceLabel));
        OnPropertyChanged(nameof(ArtworkTooltip));
    }

    public void ApplyArtwork(string? path, HfArtworkState state, HfArtworkSourceKind source = HfArtworkSourceKind.None)
    {
        ArtworkPath = path;
        ArtworkState = state;
        ArtworkSource = source;
    }

    partial void OnArtworkPathChanged(string? value)
    {
        OnPropertyChanged(nameof(HasArtwork));
        OnPropertyChanged(nameof(ArtworkTooltip));
    }

    partial void OnArtworkStateChanged(HfArtworkState value) => OnPropertyChanged(nameof(ArtworkTooltip));
    partial void OnArtworkSourceChanged(HfArtworkSourceKind value)
    {
        OnPropertyChanged(nameof(ArtworkSourceLabel));
        OnPropertyChanged(nameof(ArtworkTooltip));
    }

    private void NotifyResolvedSetChanged()
    {
        OnPropertyChanged(nameof(IsSharded));
        OnPropertyChanged(nameof(HasProjector));
        OnPropertyChanged(nameof(HasDraftHead));
        OnPropertyChanged(nameof(HasCompanions));
        OnPropertyChanged(nameof(CompanionSizeDisplay));
        OnPropertyChanged(nameof(HasReviewRequiredCompanions));
        OnPropertyChanged(nameof(ProjectorSelectionLabel));
        OnPropertyChanged(nameof(DraftHeadSelectionLabel));
        OnPropertyChanged(nameof(CompanionReviewLabel));
        OnPropertyChanged(nameof(SetSummary));
        OnPropertyChanged(nameof(SelectedBytes));
    }
}

public enum ModelCatalogRole
{
    Unknown,
    ChatGeneration,
    Embedding,
    Reranker,
    Companion
}

public sealed class ModelCatalogSectionViewModel(string title)
{
    public string Title { get; } = title;
    public UiBoundCollection<ModelProfileItemViewModel> Models { get; } = [];
}

public sealed class ModelCompanionViewModel
{
    public string ModelId { get; }
    public string LocalFilePath { get; }
    public string FileName { get; }
    public string Role { get; }
    public string RoleLabel { get; }
    public string StateLabel { get; }
    public string StateTooltip { get; }
    public bool CanClear => !string.IsNullOrWhiteSpace(LocalFilePath);
    public bool IsVerifiedDraftHead => string.Equals(Role, "draft_head", StringComparison.OrdinalIgnoreCase)
        && StateLabel == "Present"
        && !RequiresUserConfirmation;
    public bool IsVerifiedProjector => string.Equals(Role, "projector", StringComparison.OrdinalIgnoreCase)
        && StateLabel == "Present"
        && !RequiresUserConfirmation;
    private bool RequiresUserConfirmation { get; }

    public ModelCompanionViewModel(ModelCompanionManifestEntry companion, string modelId = "")
    {
        ModelId = modelId;
        LocalFilePath = companion.LocalFilePath;
        FileName = Path.GetFileName(LocalFilePath);
        Role = companion.Role;
        RequiresUserConfirmation = companion.RequiresUserConfirmation;
        RoleLabel = ModelManagementViewModel.CompanionRoleLabelForDisplay(companion.Role);
        var exists = false;
        var sizeMatches = false;
        try
        {
            var file = new FileInfo(companion.LocalFilePath);
            exists = file.Exists;
            sizeMatches = exists && companion.SizeBytes is > 0 && file.Length == companion.SizeBytes.Value;
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        if (!exists)
        {
            StateLabel = companion.RequiresUserConfirmation ? "Unknown" : "Missing";
            StateTooltip = companion.RequiresUserConfirmation
                ? "The companion mapping requires review, so absence is not classified as a confirmed missing asset."
                : "The linked companion file is not present at its recorded local path.";
        }
        else if (companion.SizeBytes is > 0 && !sizeMatches)
        {
            StateLabel = "Stale";
            StateTooltip = "The file exists, but its size differs from the trusted manifest. Its current content hash was not inferred.";
        }
        else if (companion.SizeBytes is > 0)
        {
            StateLabel = "Present";
            StateTooltip = companion.RequiresUserConfirmation
                ? "The file is present, but compatibility evidence still requires review."
                : "The file exists with the size recorded by the trusted manifest. Current content was not re-hashed during this refresh.";
        }
        else
        {
            StateLabel = "Unknown";
            StateTooltip = "The file exists, but the manifest has no usable size evidence for a stronger state.";
        }
    }
}
