using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Hermaeus.Agent.Models;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;

namespace Hermaeus.Agent.Services;

public sealed partial class AgentService
{
    private static bool IsPreparedMutationTool(string toolName) =>
        toolName.Equals("draft_patch", StringComparison.OrdinalIgnoreCase)
        ||
        toolName.Equals("edit_file", StringComparison.OrdinalIgnoreCase)
        || toolName.Equals("create_file", StringComparison.OrdinalIgnoreCase)
        || toolName.Equals("apply_draft_patch", StringComparison.OrdinalIgnoreCase)
        || toolName.Equals("run_command", StringComparison.OrdinalIgnoreCase);

    private async Task<string?> ValidatePreparedPlanAsync(
        AgentTaskState state,
        AgentPendingToolAction pending,
        AgentWorkspaceOptions? options,
        CancellationToken ct)
    {
        if (!pending.IsPrepared)
            return "This pending sub-task plan predates the prepared proposal contract and must be proposed again.";

        var root = state.WorkspaceRoot.Length > 0 ? state.WorkspaceRoot : options?.WorkspaceRoot ?? string.Empty;
        if (string.IsNullOrWhiteSpace(root))
            return "The pending sub-task plan has no persisted workspace identity.";
        try
        {
            root = AgentWorkspaceTools.ResolveWorkspaceRoot(root);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DirectoryNotFoundException or ArgumentException)
        {
            return $"The pending sub-task plan workspace is unavailable: {ex.Message}";
        }

        var policy = options?.Policy;
        if (_manifests is not null)
            policy = (await _manifests.LoadAsync(root, ct))?.Policy;
        if (!string.Equals(pending.WorkspaceRoot, root, StringComparison.OrdinalIgnoreCase))
            return "The pending sub-task plan workspace changed since review.";
        if (!string.Equals(pending.PolicyFingerprint, AgentMutationPreparation.ComputePolicyFingerprint(policy), StringComparison.Ordinal))
            return "Workspace policy changed since this sub-task plan was reviewed.";
        if (!TryParsePlanSubtasks(pending.Arguments, out var specs, out var parseError))
            return parseError;

        var proposed = JsonSerializer.Serialize(pending.Arguments, AgentJson.CompactOptions);
        if (!string.Equals(pending.ProposedContentSha256, AgentMutationPreparation.ComputeContentSha256(proposed), StringComparison.Ordinal))
            return "The pending sub-task plan payload changed since it was prepared.";

        var visibleModels = await GetVisibleModelsAsync(ct);
        var unavailable = specs.Select(s => s.ModelId).FirstOrDefault(modelId =>
            !string.IsNullOrWhiteSpace(modelId)
            && AgentModelIdentityResolver.Resolve(visibleModels, modelId) is null);
        return unavailable is null
            ? null
            : $"The pending sub-task plan references model '{unavailable}', which is no longer visible and available.";
    }

    private async Task<AgentApprovalResult> ExecutePreparedMutationAsync(
        AgentTaskState state,
        AgentPendingToolAction pending,
        AgentWorkspaceOptions options,
        string operationId,
        CancellationToken ct)
    {
        var targetRoot = pending.WorkspaceRoot.Length > 0 ? pending.WorkspaceRoot : options.WorkspaceRoot;
        var targetPath = pending.RelativePath;
        return await _commandOwner.ExecuteTargetAsync(targetRoot, targetPath,
            async executionToken =>
            {
                var effectivePending = pending;
                var preparationError = await ValidatePreparedMutationAsync(state, effectivePending, options, executionToken);
                if (preparationError is not null
                    && !effectivePending.IsPrepared
                    && !RequiresConcretePreparedProposal(effectivePending.ToolName))
                {
                    var legacyPreparation = await AgentMutationPreparation.PrepareAsync(
                        effectivePending.ToolName,
                        effectivePending.Arguments,
                        options,
                        options.Policy,
                        _workspaceTools,
                        executionToken);
                    if (legacyPreparation.IsValid)
                    {
                        effectivePending = legacyPreparation.Pending!;
                        preparationError = await ValidatePreparedMutationAsync(state, effectivePending, options, executionToken);
                    }
                    else
                    {
                        preparationError = legacyPreparation.Error;
                    }
                }

                if (preparationError is not null)
                {
                    state.Status = AgentTaskStatus.Blocked;
                    MarkDraftPatchBlocked(state, pending, preparationError, approved: true);
                    state.ToolResults.Add(BuildMutationRefusalResult(pending, preparationError));
                    await _store.AppendTraceAsync(state.TaskId, new
                    {
                        task_id = state.TaskId,
                        type = "mutation_refused_after_approval",
                        proposal_id = pending.ProposalId,
                        tool = pending.ToolName,
                        reason = preparationError,
                        logged_at = DateTime.UtcNow
                    }, executionToken);
                    return new AgentApprovalResult(false, preparationError)
                    {
                        Outcome = AgentMutationOutcome.Conflict
                    };
                }

                if (_workspaceTools is null && effectivePending.MutationKind != AgentMutationKind.Command)
                {
                    const string unavailable = "Workspace verification is unavailable, so the approved mutation was not executed.";
                    state.Status = AgentTaskStatus.Blocked;
                    MarkDraftPatchBlocked(state, effectivePending, unavailable, approved: true);
                    state.ToolResults.Add(BuildMutationRefusalResult(effectivePending, unavailable));
                    return new AgentApprovalResult(false, unavailable)
                    {
                        Outcome = AgentMutationOutcome.Unavailable
                    };
                }

                var receipt = new AgentMutationReceipt
                {
                    TaskId = state.TaskId,
                    ProposalId = effectivePending.ProposalId,
                    ProposalRevision = effectivePending.ProposalRevision,
                    ToolName = effectivePending.ToolName,
                    MutationKind = effectivePending.MutationKind,
                    WorkspaceRoot = effectivePending.WorkspaceRoot,
                    RelativePath = effectivePending.RelativePath,
                    ExpectedPreImageSha256 = effectivePending.ExpectedPreImageSha256,
                    ExpectedPreImageExisted = effectivePending.ExpectedPreImageExisted,
                    ProposedContentSha256 = effectivePending.ProposedContentSha256,
                    RequestedActionFingerprint = AgentApprovalFingerprint.ResolveRequestedAction(effectivePending),
                    ApprovalRecorded = true,
                    Outcome = AgentMutationOutcome.Pending,
                    StartedAt = DateTime.UtcNow
                };
                state.MutationReceipts.Add(receipt);
                await _store.SaveAsync(state, executionToken);

                string? preImage = null;
                if (effectivePending.MutationKind is AgentMutationKind.Create or AgentMutationKind.Edit or AgentMutationKind.Replace or AgentMutationKind.ApplyDraftPatch)
                    preImage = await _workspaceTools!.ReadFileForRevertAsync(options, effectivePending.RelativePath, executionToken);

                AgentToolResult result;
                try
                {
                    result = effectivePending.IsPrepared
                        ? await _toolExecutor.ExecuteApprovedPreparedMutationAsync(
                            effectivePending,
                            AgentApprovalFingerprint.Resolve(effectivePending),
                            options,
                            executionToken,
                            operationId)
                        : await _toolExecutor.ExecuteAsync(
                            effectivePending.ToolName,
                            effectivePending.Arguments,
                            options,
                            executionToken,
                            operationId);
                }
                catch (OperationCanceledException)
                {
                    receipt.Outcome = AgentMutationOutcome.Unknown;
                    receipt.CompletionReason = "Execution was cancelled before the outcome could be durably confirmed.";
                    receipt.FinishedAt = DateTime.UtcNow;
                    await ObserveReceiptAsync(receipt, effectivePending, options);
                    await _store.SaveAsync(state, CancellationToken.None);
                    throw;
                }
                catch (Exception ex)
                {
                    result = new AgentToolResult
                    {
                        Tool = effectivePending.ToolName,
                        Arguments = AgentMutationPreparation.CloneArguments(effectivePending.Arguments),
                        ResultSummary = ex.Message,
                        NormalizedOutcome = AgentToolOutcomeNormalizer.Normalize(
                            effectivePending.ToolName,
                            new AgentToolOutcomeEvidence(AgentToolOutcomeSignal.Failed, Detail: "The executor threw while applying the approved proposal."))
                    };
                }

                state.ToolResults.Add(result);
                await _store.AppendTranscriptEntryAsync(state.TaskId,
                    AgentTranscriptCompactor.FromToolResult(state.StepCount, result, DateTime.UtcNow) with { ModelId = state.ModelId }, executionToken);
                await ObserveReceiptAsync(receipt, effectivePending, options);

                var normalized = result.NormalizedOutcome.Outcome;
                if (effectivePending.MutationKind == AgentMutationKind.Command)
                {
                    receipt.Changed = normalized == NormalizedOutcome.Succeeded;
                    receipt.Verified = normalized == NormalizedOutcome.Succeeded;
                    receipt.Outcome = normalized == NormalizedOutcome.Succeeded
                        ? AgentMutationOutcome.Applied
                        : MapMutationOutcome(normalized);
                    receipt.CompletionReason = normalized == NormalizedOutcome.Succeeded
                        ? "The approved fixed command returned structured success evidence."
                        : result.ResultSummary;
                }
                else
                {
                    var postMatches = receipt.ObservedPostImageExisted
                        && string.Equals(receipt.ObservedPostImageSha256, effectivePending.ProposedContentSha256, StringComparison.Ordinal);
                    receipt.Changed = receipt.ObservedPostImageExisted != effectivePending.ExpectedPreImageExisted
                        || !string.Equals(receipt.ObservedPostImageSha256, effectivePending.ExpectedPreImageSha256, StringComparison.Ordinal);
                    receipt.Verified = postMatches;
                    receipt.Outcome = normalized switch
                    {
                        NormalizedOutcome.Succeeded when postMatches && receipt.Changed => AgentMutationOutcome.Applied,
                        NormalizedOutcome.NoEffect when postMatches && !receipt.Changed => AgentMutationOutcome.AlreadySatisfied,
                        NormalizedOutcome.Succeeded when postMatches => AgentMutationOutcome.AlreadySatisfied,
                        NormalizedOutcome.Blocked or NormalizedOutcome.Denied => AgentMutationOutcome.Blocked,
                        NormalizedOutcome.Unavailable => AgentMutationOutcome.Unavailable,
                        NormalizedOutcome.Failed or NormalizedOutcome.TimedOut => AgentMutationOutcome.Failed,
                        NormalizedOutcome.Cancelled => AgentMutationOutcome.Cancelled,
                        _ => AgentMutationOutcome.Unknown
                    };
                    receipt.CompletionReason = receipt.Verified
                        ? receipt.Outcome == AgentMutationOutcome.Applied
                            ? "The post-image matched the complete prepared output."
                            : "The complete prepared output was already present and was verified."
                        : "The executor result did not establish the expected post-image.";

                    var queuedDraft = FindPreparedDraftPatch(state, effectivePending);
                    if (receipt.Outcome is AgentMutationOutcome.Applied or AgentMutationOutcome.AlreadySatisfied
                        && _workspaceTools is not null)
                    {
                        var postContent = await _workspaceTools.ReadFileForRevertAsync(options, effectivePending.RelativePath, executionToken) ?? string.Empty;
                        if (queuedDraft is not null)
                        {
                            UpdateDraftPatchFromReceipt(queuedDraft, effectivePending, receipt, preImage, postContent);
                        }
                        else if (receipt.Outcome == AgentMutationOutcome.Applied)
                        {
                            state.DraftPatches.Add(new AgentDraftPatch
                            {
                                RelativePath = effectivePending.RelativePath,
                                Rationale = $"Applied via {effectivePending.ToolName}.",
                                ProposedContent = postContent,
                                Status = AgentDraftPatchStatus.Applied,
                                ApprovedAt = DateTime.UtcNow,
                                ApprovedBy = "User",
                                PreImageContent = preImage,
                                PreImageExisted = effectivePending.ExpectedPreImageExisted,
                                AppliedContent = postContent,
                                MutationReceiptId = receipt.ReceiptId,
                                ProposalId = effectivePending.ProposalId,
                                ProposalRevision = effectivePending.ProposalRevision,
                                WorkspaceRoot = effectivePending.WorkspaceRoot,
                                ExpectedPreImageSha256 = effectivePending.ExpectedPreImageSha256,
                                ExpectedPreImageExisted = effectivePending.ExpectedPreImageExisted,
                                ProposedContentSha256 = effectivePending.ProposedContentSha256,
                                PolicyFingerprint = effectivePending.PolicyFingerprint,
                                PreparedAt = effectivePending.PreparedAt,
                                ApprovalFingerprint = AgentApprovalFingerprint.Resolve(effectivePending)
                            });
                        }
                    }
                    else if (queuedDraft is not null)
                    {
                        MarkDraftPatchBlocked(state, queuedDraft, receipt.CompletionReason, approved: true);
                    }
                }

                receipt.FinishedAt = DateTime.UtcNow;
                AgentConvergencePolicy.ObserveMutationReceipt(state, receipt);
                await _store.AppendTraceAsync(state.TaskId, new
                {
                    task_id = state.TaskId,
                    type = "mutation_receipt",
                    receipt_id = receipt.ReceiptId,
                    attempt_id = receipt.AttemptId,
                    proposal_id = receipt.ProposalId,
                    tool = receipt.ToolName,
                    outcome = receipt.Outcome.ToString(),
                    verified = receipt.Verified,
                    changed = receipt.Changed,
                    logged_at = DateTime.UtcNow
                }, executionToken);
                await RecordLessonEvidenceForToolAsync(state, options, effectivePending.ToolName, effectivePending.Arguments,
                    result.ResultSummary, IsSuccessfulOutcome(result), executionToken, result.ExitCode, result.TimedOut);
                await RecordApprovalApprovedCounterEvidenceAsync(state, options, effectivePending.ToolName, executionToken);
                RememberCommandApprovalIfApplicable(state, effectivePending);

                state.PendingToolAction = null;
                state.Status = receipt.Outcome is AgentMutationOutcome.Applied or AgentMutationOutcome.AlreadySatisfied
                    ? AgentTaskStatus.Running
                    : AgentTaskStatus.Blocked;
                await _store.SaveAsync(state, executionToken);

                var applied = receipt.Outcome == AgentMutationOutcome.Applied;
                var message = applied ? string.Empty : receipt.CompletionReason;
                return new AgentApprovalResult(applied, message)
                {
                    Outcome = receipt.Outcome,
                    ReceiptId = receipt.ReceiptId
                };
            }, ct);
    }

    private async Task<string?> ValidatePreparedMutationAsync(
        AgentTaskState state,
        AgentPendingToolAction pending,
        AgentWorkspaceOptions options,
        CancellationToken ct)
    {
        if (!pending.IsPrepared)
            return "The pending mutation was not prepared under the current proposal contract.";
        if (pending.ToolName.Equals("draft_patch", StringComparison.OrdinalIgnoreCase))
        {
            var draftError = ValidatePreparedDraftPatch(state, pending);
            if (draftError is not null)
                return draftError;
        }
        string? persistedRoot = null;
        string? optionRoot = null;
        try
        {
            if (state.WorkspaceRoot.Length > 0)
                persistedRoot = AgentWorkspaceTools.ResolveWorkspaceRoot(state.WorkspaceRoot);
            optionRoot = AgentWorkspaceTools.ResolveWorkspaceRoot(options.WorkspaceRoot);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DirectoryNotFoundException or ArgumentException)
        {
            return $"The pending mutation workspace is unavailable: {ex.Message}";
        }

        if (persistedRoot is not null
            && !string.Equals(pending.WorkspaceRoot, persistedRoot, StringComparison.OrdinalIgnoreCase))
            return "The pending mutation workspace changed since review.";
        if (!string.Equals(pending.WorkspaceRoot, optionRoot, StringComparison.OrdinalIgnoreCase))
            return "The pending mutation target is not the task's persisted workspace.";
        if (!string.Equals(pending.PolicyFingerprint, AgentMutationPreparation.ComputePolicyFingerprint(options.Policy), StringComparison.Ordinal))
            return "Workspace policy changed since this mutation was reviewed.";

        var fresh = await AgentMutationPreparation.PrepareAsync(
            pending.ToolName,
            pending.Arguments,
            options,
            options.Policy,
            _workspaceTools,
            ct);
        if (!fresh.IsValid)
            return fresh.Error;
        var current = fresh.Pending!;
        if (current.MutationKind != pending.MutationKind
            || !string.Equals(current.RelativePath, pending.RelativePath, StringComparison.Ordinal)
            || current.ExpectedPreImageExisted != pending.ExpectedPreImageExisted
            || !string.Equals(current.ExpectedPreImageSha256, pending.ExpectedPreImageSha256, StringComparison.Ordinal)
            || (pending.MutationKind != AgentMutationKind.Command
                && !string.Equals(pending.ProposedContentSha256, AgentMutationPreparation.ComputeContentSha256(pending.ProposedContent), StringComparison.Ordinal))
            || !string.Equals(current.ProposedContentSha256, pending.ProposedContentSha256, StringComparison.Ordinal))
            return "The workspace target, pre-image or proposed output changed since review.";

        return null;
    }

    private async Task ObserveReceiptAsync(
        AgentMutationReceipt receipt,
        AgentPendingToolAction pending,
        AgentWorkspaceOptions options)
    {
        if (_workspaceTools is null || pending.MutationKind == AgentMutationKind.Command)
            return;

        try
        {
            var post = await _workspaceTools.ReadFileForRevertAsync(options, pending.RelativePath, CancellationToken.None);
            receipt.ObservedPostImageExisted = post is not null;
            receipt.ObservedPostImageSha256 = post is null ? string.Empty : AgentMutationPreparation.ComputeContentSha256(post);
        }
        catch (Exception ex)
        {
            receipt.CompletionReason = $"The post-image could not be read safely: {ex.Message}";
            receipt.Outcome = AgentMutationOutcome.Unknown;
        }
    }

    private static AgentToolResult BuildMutationRefusalResult(AgentPendingToolAction pending, string reason) => new()
    {
        Tool = pending.ToolName,
        Arguments = AgentMutationPreparation.CloneArguments(pending.Arguments),
        ResultSummary = reason,
        NormalizedOutcome = AgentToolOutcomeNormalizer.Normalize(pending.ToolName,
            new AgentToolOutcomeEvidence(AgentToolOutcomeSignal.PolicyBlocked,
                Detail: "The prepared mutation was refused before execution."))
    };

    private static AgentToolResult BuildPreparedDraftPatchResult(AgentDraftPatch patch) => new()
    {
        Tool = "draft_patch",
        Arguments = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["relative_path"] = patch.RelativePath,
            ["rationale"] = patch.Rationale,
            ["proposed_content"] = patch.ProposedContent,
            ["proposal_id"] = patch.ProposalId,
            ["proposal_revision"] = patch.ProposalRevision,
            ["proposed_content_sha256"] = patch.ProposedContentSha256
        },
        ResultSummary = BuildPendingMutationNarrative(patch),
        Source = new SourceReference(ProvenanceKind.Workspace, patch.RelativePath, Locator: patch.RelativePath),
        NormalizedOutcome = AgentToolOutcomeNormalizer.Normalize("draft_patch",
            new AgentToolOutcomeEvidence(AgentToolOutcomeSignal.Completed,
                Detail: "A concrete prepared mutation was persisted for review."))
    };

    private static AgentDraftPatch BuildPreparedDraftPatch(AgentPendingToolAction pending, string rationale) => new()
    {
        RelativePath = pending.RelativePath,
        Rationale = rationale,
        ProposedContent = pending.ProposedContent,
        Status = AgentDraftPatchStatus.Pending,
        CreatedAt = pending.PreparedAt,
        ProposalId = pending.ProposalId,
        ProposalRevision = pending.ProposalRevision,
        WorkspaceRoot = pending.WorkspaceRoot,
        ExpectedPreImageSha256 = pending.ExpectedPreImageSha256,
        ExpectedPreImageExisted = pending.ExpectedPreImageExisted,
        ProposedContentSha256 = pending.ProposedContentSha256,
        PolicyFingerprint = pending.PolicyFingerprint,
        PreparedAt = pending.PreparedAt,
        ApprovalFingerprint = AgentApprovalFingerprint.Resolve(pending)
    };

    private static string? ValidatePreparedDraftPatch(AgentTaskState state, AgentPendingToolAction pending)
    {
        var patch = FindPreparedDraftPatch(state, pending);
        if (patch is null)
            return "The prepared draft patch is missing from the authoritative Changes state.";
        if (patch.Status != AgentDraftPatchStatus.Approved)
            return $"The prepared draft patch is not approved in the authoritative Changes state (status: {patch.Status}).";
        if (!patch.IsPrepared
            || !string.Equals(patch.ApprovalFingerprint, AgentApprovalFingerprint.Resolve(pending), StringComparison.Ordinal)
            || !string.Equals(patch.WorkspaceRoot, pending.WorkspaceRoot, StringComparison.OrdinalIgnoreCase)
            || patch.ProposalRevision != pending.ProposalRevision
            || !string.Equals(patch.RelativePath, pending.RelativePath, StringComparison.Ordinal)
            || !string.Equals(patch.ProposedContent, pending.ProposedContent, StringComparison.Ordinal)
            || !string.Equals(patch.ExpectedPreImageSha256, pending.ExpectedPreImageSha256, StringComparison.Ordinal)
            || patch.ExpectedPreImageExisted != pending.ExpectedPreImageExisted
            || !string.Equals(patch.ProposedContentSha256, pending.ProposedContentSha256, StringComparison.Ordinal)
            || !string.Equals(patch.PolicyFingerprint, pending.PolicyFingerprint, StringComparison.Ordinal)
            || patch.PreparedAt != pending.PreparedAt)
            return "The prepared draft patch no longer matches the exact approved mutation identity or content.";

        return null;
    }

    private static AgentDraftPatch? FindPreparedDraftPatch(AgentTaskState state, AgentPendingToolAction pending) =>
        state.DraftPatches.FirstOrDefault(patch =>
            string.Equals(patch.ProposalId, pending.ProposalId, StringComparison.Ordinal)
            && patch.ProposalRevision == pending.ProposalRevision);

    private static AgentDraftPatch? FindLatestPreparedDraftPatch(AgentTaskState state) =>
        state.DraftPatches
            .Where(patch => patch.IsPrepared)
            .OrderByDescending(patch => patch.CreatedAt)
            .ThenByDescending(patch => patch.ProposalRevision)
            .FirstOrDefault();

    private static bool RequiresConcretePreparedProposal(string toolName) =>
        toolName.Equals("draft_patch", StringComparison.OrdinalIgnoreCase)
        || toolName.Equals("apply_draft_patch", StringComparison.OrdinalIgnoreCase);

    private static void MarkDraftPatchApproved(AgentTaskState state, AgentPendingToolAction pending)
    {
        var patch = FindPreparedDraftPatch(state, pending);
        if (patch is null)
            return;

        patch.Status = AgentDraftPatchStatus.Approved;
        patch.ApprovedAt = DateTime.UtcNow;
        patch.ApprovedBy = "User";
        patch.BlockedAt = null;
        patch.BlockedBy = null;
        patch.BlockReason = string.Empty;
    }

    private static void MarkDraftPatchRejected(AgentTaskState state, AgentPendingToolAction pending)
    {
        var patch = FindPreparedDraftPatch(state, pending);
        if (patch is null)
            return;

        patch.Status = AgentDraftPatchStatus.Rejected;
        patch.BlockedAt = DateTime.UtcNow;
        patch.BlockedBy = "User";
        patch.BlockReason = "Rejected during review.";
    }

    private static void MarkDraftPatchBlocked(
        AgentTaskState state,
        AgentPendingToolAction pending,
        string reason,
        bool approved)
    {
        var patch = FindPreparedDraftPatch(state, pending);
        if (patch is not null)
            MarkDraftPatchBlocked(state, patch, reason, approved);
    }

    private static void MarkDraftPatchBlocked(
        AgentTaskState state,
        AgentDraftPatch patch,
        string reason,
        bool approved)
    {
        _ = state;
        patch.Status = AgentDraftPatchStatus.Blocked;
        if (approved)
        {
            patch.ApprovedAt = DateTime.UtcNow;
            patch.ApprovedBy = "User";
        }
        patch.BlockedAt = DateTime.UtcNow;
        patch.BlockedBy = approved ? "System" : "User";
        patch.BlockReason = string.IsNullOrWhiteSpace(reason) ? "The patch was not applied." : reason;
    }
}
