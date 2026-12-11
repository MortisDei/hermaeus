using Hermaeus.Core.Models;

namespace Hermaeus.Agent.Models;

public enum AgentDraftPatchStatus
{
    Pending,
    Applied,
    Approved,
    Rejected,
    Blocked,
    Reverted,
    AlreadySatisfied
}

public sealed class AgentWorkspaceMemoryEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string WorkspaceRoot { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;
    public List<string> Tags { get; set; } = [];
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public sealed class AgentDraftPatch
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string RelativePath { get; set; } = string.Empty;
    public string Rationale { get; set; } = string.Empty;
    public string ProposedContent { get; set; } = string.Empty;
    public AgentDraftPatchStatus Status { get; set; } = AgentDraftPatchStatus.Pending;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? ApprovedAt { get; set; }
    public string? ApprovedBy { get; set; }
    public DateTime? BlockedAt { get; set; }
    public string? BlockedBy { get; set; }
    public string BlockReason { get; set; } = string.Empty;

    /// <summary>
    /// File content immediately before this patch was applied, captured at
    /// apply time; null means the file did not exist (revert deletes it).
    /// JSON-additive, so pre-r6 applied patches simply have no revert
    /// capability (r6 01-first-five-minutes.md 1.8).
    /// </summary>
    public string? PreImageContent { get; set; }
    public bool PreImageExisted { get; set; }

    /// <summary>
    /// Exact file content on disk immediately after this patch was applied.
    /// Revert compares the file's current content against this before
    /// restoring the pre-image, so a later edit is never silently clobbered.
    /// </summary>
    public string AppliedContent { get; set; } = string.Empty;
    /// <summary>Receipt that proved this patch's post-image, when available.</summary>
    public string? MutationReceiptId { get; set; }

    /// <summary>
    /// Prepared proposal facts captured when this patch entered the review
    /// queue. Empty on older manually queued patches, which retain the legacy
    /// apply path but are rechecked immediately before writing.
    /// </summary>
    public string ProposalId { get; set; } = string.Empty;
    public int ProposalRevision { get; set; }
    public string WorkspaceRoot { get; set; } = string.Empty;
    public string ExpectedPreImageSha256 { get; set; } = string.Empty;
    public bool ExpectedPreImageExisted { get; set; }
    public string ProposedContentSha256 { get; set; } = string.Empty;
    public string PolicyFingerprint { get; set; } = string.Empty;
    public DateTime PreparedAt { get; set; }
    /// <summary>
    /// Complete approval binding for the prepared proposal. Empty on older
    /// manually queued patches that do not have an Agent pending action.
    /// </summary>
    public string ApprovalFingerprint { get; set; } = string.Empty;

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsPrepared => ProposalId.Length > 0 && ProposalRevision > 0 && PreparedAt != default;

    public DateTime? RevertedAt { get; set; }
    public string? RevertedBy { get; set; }
}

/// <summary>One file's outcome within a whole-run Task Rewind (r23 1.3).</summary>
public sealed record AgentTaskRevertFileOutcome(string RelativePath, bool Reverted, string Message)
{
    public NormalizedToolOutcome NormalizedOutcome { get; init; } = new();
}

public enum AgentLedgerFileKind { Created, Edited }

/// <summary>
/// A file entry's current status in the ledger. The builder
/// (AgentRunLedgerBuilder) only ever produces Applied or Reverted, derived
/// from persisted patch state; Conflicted is set by a caller that has
/// workspace access, after comparing <see cref="AgentLedgerFileEntry.LatestAppliedContent"/>
/// against the file's live content (r23 1.1 - the builder never touches disk).
/// </summary>
public enum AgentLedgerFileStatus { Applied, Reverted, Conflicted }

/// <summary>One distinct file a run touched, folded across every applied/reverted patch for that path.</summary>
public sealed record AgentLedgerFileEntry(
    string RelativePath,
    AgentLedgerFileKind Kind,
    int AppliedPatchCount,
    AgentLedgerFileStatus Status,
    int LineDelta,
    /// <summary>Content before the run first touched the file; null for a created file. The "before" half of the ledger UI's before/after preview.</summary>
    string? EarliestPreImageContent,
    /// <summary>The most recent applied patch's content: the "after" half of the preview, and what a caller diffs against the live file to detect Conflicted.</summary>
    string LatestAppliedContent,
    /// <summary>The task this entry came from: the run's own id, or a child's when folded in from a sub-task (r23 1.1).</summary>
    string TaskId);

public sealed record AgentWorkspaceOptions(
    string WorkspaceRoot,
    string? RagDatasetId = null,
    string ModelId = "",
    int MaxFileBytes = 128 * 1024,
    int MaxSearchResults = 20,
    /// <summary>
    /// Cap for a directory listing, which is a different job from a search hit
    /// list and needs a far bigger budget. Sharing MaxSearchResults meant
    /// list_files returned 20 entries for an entire workspace and said nothing
    /// about the rest, so a real run concluded a top-level folder did not exist
    /// when the listing had simply stopped before reaching it.
    /// </summary>
    int MaxListResults = 500,
    int MaxContextItems = 6,
    /// <summary>The active workspace's manifest policy, if any (r23 3.1); null means unrestricted. Set by the caller from a loaded WorkspaceManifest, never by AgentWorkspaceTools itself.</summary>
    WorkspacePolicy? Policy = null,
    /// <summary>Mutable read-count tracker shared by reference across a step's tool calls, so AgentWorkspaceTools can enforce and increment MaxFileReadsPerTask in one place (r23 3.1). Null disables the cap regardless of policy.</summary>
    AgentReadBudget? ReadBudget = null);

public sealed record AgentFileSearchResult(
    string RelativePath,
    string Snippet,
    DateTime? ModifiedUtc,
    /// <summary>True only for the explicit final row that says the result cap was reached.</summary>
    bool IsTruncationNotice = false);

public sealed record AgentWorkspaceFileEntry(
    string RelativePath,
    DateTime? ModifiedUtc,
    bool IsDirectory = false,
    bool IsTruncationNotice = false);

public sealed record AgentFileReadResult(
    string RelativePath,
    string Content,
    bool Truncated,
    /// <summary>Total lines in the file, when known (a line-ranged read always knows).</summary>
    int? TotalLines = null,
    /// <summary>First line index this result covers, 0-based.</summary>
    int? LineOffset = null,
    /// <summary>
    /// Lines returned in this result. With <see cref="LineOffset"/> this is
    /// exactly what the model needs to ask for the next slice.
    /// </summary>
    int? LineCount = null,
    /// <summary>Meaningful only for mutation tools; reads leave the default.</summary>
    bool Changed = true)
{
    /// <summary>
    /// What to do about a truncated read, in the result itself. A bare
    /// "truncated": true told the model only that content was missing, and a
    /// real run concluded "the tool cannot return the entire file content in
    /// one go" and gave up on the file entirely. It can: this says how.
    /// </summary>
    public string ContinuationHint => !Truncated
        ? string.Empty
        : LineOffset is { } offset && LineCount is { } count
            ? $"Truncated. This is lines {offset + 1} to {offset + count}"
                + (TotalLines is { } total ? $" of {total}" : string.Empty)
                + $". Call read_file again with line_offset={offset + count} to continue from where this stopped."
            : "Truncated: the file was too large to return whole. Call read_file again with line_offset and "
                + "line_limit (for example line_offset=0, line_limit=400, then line_offset=400) to read it in "
                + "slices, or use search_files to find a symbol without reading the whole file.";
}

/// <summary>
/// Result of the owner-driven Workspace save path. It is deliberately not an
/// Agent mutation receipt: the owner saved directly, while any already
/// prepared Agent proposal remains bound to the pre-save content hash and
/// will be rejected as stale if approved later.
/// </summary>
public sealed record AgentOwnerFileSaveResult(
    string RelativePath,
    string Content,
    string ContentSha256,
    bool Changed,
    bool Conflict,
    string Message);

public sealed record AgentFileSummaryResult(
    string RelativePath,
    string Summary,
    bool Truncated);

public sealed class WorkspaceProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string WorkspaceRoot { get; set; } = string.Empty;
    public string PreferredModelId { get; set; } = string.Empty;
    public string PreferredEmbeddingModelId { get; set; } = string.Empty;
    public string? LinkedRagDatasetId { get; set; }
    public int WorkspaceMemoryCount { get; set; }
    public int RecentChatCount { get; set; }
    public int BenchmarkRunCount { get; set; }
    public string TrustStatus { get; set; } = "unknown";
    public string LastSummary { get; set; } = string.Empty;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public sealed record ProjectInstructionFile(
    string RelativePath,
    string Summary,
    string Content,
    bool IsPrimary);

public sealed record WorkspaceCommandRecipe(
    string Command,
    string Why,
    AgentRiskLevel RiskLevel);

/// <summary>
/// Deterministic read/write/never glob policy, narrowing what the agent's
/// tools may touch inside a workspace (r23 3.1). Policy can only ever
/// narrow: absent or empty allow lists mean "allow all" (backwards
/// compatible with a workspace that has no policy), and <see cref="Never"/>
/// beats both allow lists for both reads and writes.
/// </summary>
public sealed class WorkspacePolicy
{
    public List<string> ReadAllow { get; set; } = [];
    public List<string> WriteAllow { get; set; } = [];
    public List<string> Never { get; set; } = [];
    /// <summary>0 or absent means unlimited; counted on <see cref="AgentTaskState.FileReadCount"/>, persisted so a restart does not reset it.</summary>
    public int MaxFileReadsPerTask { get; set; }
}

public sealed class WorkspaceManifest
{
    public int SchemaVersion { get; set; } = 1;
    public string PreferredModelId { get; set; } = string.Empty;
    public string PreferredEmbeddingModelId { get; set; } = string.Empty;
    public string? LinkedRagDatasetId { get; set; }
    public List<string> InstructionPaths { get; set; } = [];
    public List<WorkspaceCommandRecipe> AllowedCommands { get; set; } = [];
    /// <summary>
    /// Optional named <c>TtsSettings.Profiles</c> entry to narrate this
    /// workspace's agent milestones with, letting different projects have a
    /// recognizably different narrator. Unknown or blank falls back to the
    /// Agent channel's configured profile.
    /// </summary>
    public string VoiceProfileName { get; set; } = string.Empty;
    /// <summary>Null when absent (unrestricted) or when a present policy was malformed and rejected as a whole (r23 3.1); see <see cref="PolicyRejectionWarning"/>.</summary>
    public WorkspacePolicy? Policy { get; set; }
    /// <summary>
    /// Set only by WorkspaceManifestService.LoadAsync when a present
    /// <c>policy</c> object failed validation and was rejected as a whole
    /// (r23 3.1). Transient - never persisted back to workspace.json - so a
    /// re-save from a form that never touched policy cannot silently erase a
    /// user's hand-edited (if malformed) policy block.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? PolicyRejectionWarning { get; set; }
}

public sealed record WorkspaceActivation(
    string? PreferredModelId,
    string? PreferredEmbeddingModelId,
    string? LinkedRagDatasetId,
    IReadOnlyList<string> InstructionPaths,
    bool FromManifest,
    string? VoiceProfileName = null);

/// <summary>
/// Resolves a <see cref="WorkspaceActivation"/>'s preferred-id fields against
/// a ViewModel's already-loaded candidate list. Both Chat and Agent used to
/// duplicate this id-to-object lookup inline.
/// </summary>
public static class WorkspaceActivationSelection
{
    public static T? ResolvePreferredModel<T>(this WorkspaceActivation activation, IEnumerable<T> candidates, Func<T, string> id) =>
        string.IsNullOrWhiteSpace(activation.PreferredModelId)
            ? default
            : candidates.FirstOrDefault(c => id(c) == activation.PreferredModelId);

    public static T? ResolveLinkedDataset<T>(this WorkspaceActivation activation, IEnumerable<T> candidates, Func<T, string> id) =>
        string.IsNullOrWhiteSpace(activation.LinkedRagDatasetId)
            ? default
            : candidates.FirstOrDefault(c => id(c) == activation.LinkedRagDatasetId);
}

public sealed class WorkspaceAnalysisReport
{
    public WorkspaceProfile Profile { get; set; } = new();
    public string RepoType { get; set; } = "unknown";
    public List<string> Languages { get; set; } = [];
    public List<string> Frameworks { get; set; } = [];
    public List<string> ImportantFiles { get; set; } = [];
    public List<string> Risks { get; set; } = [];
    public List<ProjectInstructionFile> Instructions { get; set; } = [];
    public List<string> InstructionWarnings { get; set; } = [];
    public List<WorkspaceCommandRecipe> CommandRecipes { get; set; } = [];
    public string SuggestedAgentsMd { get; set; } = string.Empty;
    public string RagIngestPlan { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
}
